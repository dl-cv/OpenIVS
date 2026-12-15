using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    public sealed class ShapeFit : ContourSmooth
    {
        static ShapeFit() => ModuleRegistry.Register("other/shape_fit", typeof(ShapeFit));

        public ShapeFit(int nodeId, string title = null, Dictionary<string, object> properties = null,
            ExecutionContext context = null) : base(nodeId, title, properties, context) { }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string key, params string[] defaults)
            {
                IEnumerable<string> labels = Properties != null && Properties.ContainsKey(key)
                    ? (IEnumerable<string>)ParseTargetCategories(key) : defaults;
                foreach (string label in labels)
                    if (!map.ContainsKey(label)) map.Add(label, key);
            }
            Add("rectangle", "矩形");
            Add("octagon", "8边形", "八边形");
            Add("circle", "圆形");
            Add("ellipse", "椭圆");
            double threshold = 0.8;
            if (Properties != null && Properties.TryGetValue("min_iou", out object raw) && raw != null &&
                SafeDouble(JToken.FromObject(raw), out double value))
                threshold = Math.Max(0, Math.Min(1, value));

            var output = new List<FlowItem>();
            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Results == null || item.Results.Count == 0)
                {
                    output.Add(item);
                    continue;
                }
                bool sized = item.TryGetSize(out int w, out int h);
                var results = new List<JToken>();
                foreach (var token in item.Results)
                {
                    if (token is JObject det && map.TryGetValue(det["category_name"]?.ToString().Trim() ?? "", out string shape))
                        results.Add(Fit(det, shape, sized, w, h, threshold));
                    else results.Add(token);
                }
                output.Add(item.WithResults(results));
            }
            return output;
        }

        private static List<Point2d> ReadRing(JObject det)
        {
            if (TryParseRing(det["polygon"], out var ring)) return ring;
            var poly = det["poly"] as JArray;
            if (TryParseRing(poly?.Count == 1 ? poly[0] : poly, out ring)) return ring;
            if (!(det["mask_rle"] is JObject info) || !TryBboxToXyxy(det, out double x, out double y,
                out double right, out double bottom)) return null;
            using (var mask = MaskRleUtils.MaskInfoToMat(info))
            {
                if (mask == null || mask.Empty()) return null;
                Cv2.Threshold(mask, mask, 127, 255, ThresholdTypes.Binary);
                Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
                if (contours.Length != 1) return null;
                return contours[0].Select(p => new Point2d(x + p.X * (right - x) / mask.Cols,
                    y + p.Y * (bottom - y) / mask.Rows)).ToList();
            }
        }

        // 八倍角消除方向差异，按支撑线交点构造倒角。
        private static List<Point2d> Octagon(List<Point2d> p)
        {
            double x = 0, y = 0;
            int step = Math.Max(1, p.Count / 40);
            for (int i = 0; i < p.Count; i++)
            {
                var q = p[(i + step) % p.Count];
                double dx = q.X - p[i].X, dy = q.Y - p[i].Y;
                double length = Math.Sqrt(dx * dx + dy * dy), phase = 8 * Math.Atan2(dy, dx);
                x += length * Math.Cos(phase);
                y += length * Math.Sin(phase);
            }
            var normals = new Point2d[8];
            var offsets = new double[8];
            double Dot(Point2d a, Point2d b) => a.X * b.X + a.Y * b.Y;
            for (int i = 0; i < 8; i++)
            {
                double angle = Math.Atan2(y, x) / 8 + i * Math.PI / 4;
                normals[i] = new Point2d(Math.Cos(angle), Math.Sin(angle));
                offsets[i] = p.Select(q => Dot(q, normals[i])).OrderByDescending(d => d).ElementAt(p.Count / 50);
            }
            var result = new List<Point2d>();
            for (int i = 0; i < 8; i++)
            {
                int j = (i + 1) % 8;
                var a = normals[i];
                var b = normals[j];
                double det = a.X * b.Y - b.X * a.Y;
                var v = new Point2d((offsets[i] * b.Y - offsets[j] * a.Y) / det,
                    (offsets[j] * a.X - offsets[i] * b.X) / det);
                for (int k = 0; k < 8; k++)
                    if (Dot(v, normals[k]) > offsets[k] + 1e-5) return null;
                result.Add(v);
            }
            return result;
        }

        private static List<Point2d> FitCurve(Point2f[] points, bool circle)
        {
            var ellipse = Cv2.FitEllipse(points);
            double a = ellipse.Size.Width / 2, b = ellipse.Size.Height / 2;
            if (circle) a = b = (a + b) / 2;
            double angle = ellipse.Angle * Math.PI / 180;
            double c = Math.Cos(angle), s = Math.Sin(angle);
            var ring = new List<Point2d>();
            for (int i = 0; i < 64; i++)
            {
                double x = a * Math.Cos(i * Math.PI / 32), y = b * Math.Sin(i * Math.PI / 32);
                ring.Add(new Point2d(ellipse.Center.X + x * c - y * s, ellipse.Center.Y + x * s + y * c));
            }
            return ring;
        }

        private static JObject Fit(JObject det, string shape, bool sized, int w, int h, double threshold)
        {
            var ring = ReadRing(det);
            if (ring == null || ring.Count < (shape == "rectangle" ? 4 : shape == "octagon" ? 8 : 5)) return det;
            Point2f[] FloatPoints(List<Point2d> r) => r.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
            var points = FloatPoints(ring);
            if (Cv2.ContourArea(points) < 4) return det;
            var fit = shape == "rectangle" ? Cv2.MinAreaRect(points).Points().Select(p => new Point2d(p.X, p.Y)).ToList()
                : shape == "octagon" ? Octagon(ring) : FitCurve(points, shape == "circle");
            if (fit == null || fit.Any(p => !Finite(p.X) || !Finite(p.Y)) || !Cv2.IsContourConvex(FloatPoints(fit))) return det;
            var all = ring.Concat(fit).ToList();
            double left = all.Min(p => p.X), top = all.Min(p => p.Y);
            double right = all.Max(p => p.X), bottom = all.Max(p => p.Y);
            if (sized && (left <= 0 || top <= 0 || right >= w - 1 || bottom >= h - 1)) return det;
            double scale = Math.Min(1, 254 / Math.Max(1, Math.Max(right - left, bottom - top)));
            Point[] Raster(List<Point2d> r) => r.Select(p => new Point((int)Math.Round((p.X - left) * scale),
                (int)Math.Round((p.Y - top) * scale))).ToArray();
            var size = new Size((int)Math.Ceiling((right - left) * scale) + 1, (int)Math.Ceiling((bottom - top) * scale) + 1);
            using (var a = new Mat(size, MatType.CV_8UC1, Scalar.Black))
            using (var b = new Mat(size, MatType.CV_8UC1, Scalar.Black))
            using (var common = new Mat())
            {
                Cv2.FillPoly(a, new[] { Raster(ring) }, Scalar.White);
                Cv2.FillPoly(b, new[] { Raster(fit) }, Scalar.White);
                Cv2.BitwiseAnd(a, b, common);
                int count = Cv2.CountNonZero(common);
                if (count == 0 || count < threshold * (Cv2.CountNonZero(a) + Cv2.CountNonZero(b) - count)) return det;
            }
            var result = (JObject)det.DeepClone();
            foreach (string key in new[] { "mask", "mask_array", "mask_rle", "mask_area", "mask_min_area_rect", "poly", "angle" })
                result.Remove(key);
            left = fit.Min(p => p.X);
            top = fit.Min(p => p.Y);
            result["bbox"] = new JArray(left, top, fit.Max(p => p.X) - left, fit.Max(p => p.Y) - top);
            result["polygon"] = RingToJson(fit);
            result["area"] = Cv2.ContourArea(FloatPoints(fit));
            result["with_angle"] = false;
            result["with_bbox"] = true;
            result["with_mask"] = false;
            return result;
        }

        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }
}
