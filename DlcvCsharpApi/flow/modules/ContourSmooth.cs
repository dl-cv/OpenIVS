using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 通用傅里叶轮廓平滑后处理模块（对应 Python: post_process/contour_smooth）。
    /// 基于弧长均匀重采样 + 高斯窗一维复数傅里叶描述子低通滤波，
    /// 统一支持多边形与 mask_rle 闭合轮廓平滑，并同步更新 mask_rle、polygon/poly 与 bbox。
    /// </summary>
    public class ContourSmooth : BaseModule
    {
        static ContourSmooth()
        {
            ModuleRegistry.Register("post_process/contour_smooth", typeof(ContourSmooth));
            ModuleRegistry.Register("features/contour_smooth", typeof(ContourSmooth));
        }

        protected override bool PreserveInputImages { get { return true; } }

        public ContourSmooth(
            int nodeId,
            string title = null,
            Dictionary<string, object> properties = null,
            ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public static List<Point2d> FourierSmoothContour(
            IReadOnlyList<Point2d> inputPts,
            int samplePoints = 256,
            double cutoff = 16.0,
            bool hasImageSize = false,
            int imgW = 0,
            int imgH = 0)
        {
            var weights = BuildWeights(samplePoints, cutoff);
            using (var buffers = new Buffers(weights.Length))
                return FourierSmoothContour(inputPts, weights, buffers, hasImageSize, imgW, imgH);
        }

        private sealed class Buffers : IDisposable
        {
            internal readonly Vec2d[] Values;
            internal readonly Mat Signal;
            internal readonly Mat Padded = new Mat();

            internal Buffers(int n)
            {
                Values = new Vec2d[n];
                Signal = Mat.FromPixelData(1, n, MatType.CV_64FC2, Values);
            }

            public void Dispose()
            {
                Signal.Dispose();
                Padded.Dispose();
            }
        }

        private static double[] BuildWeights(int samplePoints, double cutoff)
        {
            int n = Math.Max(32, Math.Min(1024, samplePoints));
            double effCutoff = Math.Max(1.0, Math.Min(cutoff, n * 0.5));
            var weights = new double[n];
            for (int k = 0; k < n; k++)
            {
                int freq = k <= n / 2 ? k : k - n;
                double ratio = freq / effCutoff;
                weights[k] = Math.Abs(freq) <= 1 ? 1.0 : Math.Exp(-0.5 * ratio * ratio);
            }
            return weights;
        }

        private static List<Point2d> FourierSmoothContour(IReadOnlyList<Point2d> inputPts,
            double[] weights, Buffers buffers, bool hasImageSize, int imgW, int imgH)
        {
            var result = new List<Point2d>();
            if (inputPts == null || inputPts.Count < 3)
            {
                if (inputPts != null) result.AddRange(inputPts);
                return result;
            }

            var pts = new List<Point2d>(inputPts.Count);
            for (int i = 0; i < inputPts.Count; i++)
            {
                var pt = inputPts[i];
                if (double.IsNaN(pt.X) || double.IsInfinity(pt.X) || double.IsNaN(pt.Y) || double.IsInfinity(pt.Y))
                    continue;
                if (pts.Count == 0)
                {
                    pts.Add(pt);
                }
                else
                {
                    var prev = pts[pts.Count - 1];
                    double dx = pt.X - prev.X;
                    double dy = pt.Y - prev.Y;
                    if (Math.Sqrt(dx * dx + dy * dy) > 1e-9)
                    {
                        pts.Add(pt);
                    }
                }
            }
            if (pts.Count >= 4)
            {
                double dx = pts[0].X - pts[pts.Count - 1].X;
                double dy = pts[0].Y - pts[pts.Count - 1].Y;
                if (Math.Sqrt(dx * dx + dy * dy) <= 1e-9)
                {
                    pts.RemoveAt(pts.Count - 1);
                }
            }
            if (pts.Count < 3)
            {
                result.AddRange(inputPts);
                return result;
            }

            int m = pts.Count;
            var cum = new double[m + 1];
            cum[0] = 0.0;
            for (int i = 0; i < m; i++)
            {
                var p0 = pts[i];
                var p1 = pts[(i + 1) % m];
                double seg = Math.Sqrt((p1.X - p0.X) * (p1.X - p0.X) + (p1.Y - p0.Y) * (p1.Y - p0.Y));
                cum[i + 1] = cum[i] + seg;
            }
            double totalLen = cum[m];
            if (totalLen <= 1e-6)
            {
                return pts;
            }

            int n = weights.Length;
            var values = buffers.Values;
            var signal = buffers.Signal;
            int segIdx = 0;
            for (int i = 0; i < n; i++)
            {
                double s = totalLen * i / n;
                while (segIdx + 1 < m && cum[segIdx + 1] < s)
                {
                    segIdx++;
                }
                double segStart = cum[segIdx];
                double segLen = cum[segIdx + 1] - segStart;
                double alpha = segLen > 1e-12 ? Math.Max(0.0, Math.Min(1.0, (s - segStart) / segLen)) : 0.0;
                var p0 = pts[segIdx];
                var p1 = pts[(segIdx + 1) % m];
                values[i] = new Vec2d(
                    p0.X + (p1.X - p0.X) * alpha,
                    p0.Y + (p1.Y - p0.Y) * alpha);
            }

            Cv2.Dft(signal, signal, DftFlags.ComplexOutput);
            for (int k = 0; k < n; k++)
            {
                values[k].Item0 *= weights[k];
                values[k].Item1 *= weights[k];
            }
            Cv2.Dft(signal, signal, DftFlags.Inverse | DftFlags.Scale | DftFlags.ComplexOutput);
            result.Capacity = n;
            for (int i = 0; i < n; i++)
            {
                var val = values[i];
                double x = val.Item0;
                double y = val.Item1;
                if (hasImageSize && imgW > 0 && imgH > 0)
                {
                    x = Math.Max(0.0, Math.Min((double)imgW, x));
                    y = Math.Max(0.0, Math.Min((double)imgH, y));
                }
                result.Add(new Point2d(x, y));
            }

            return result;
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            var store = GetType() == typeof(ContourSmooth) ? Context?.Masks : null;
            bool owns = GetType() == typeof(ContourSmooth) && Context?.OwnsResults == true;
            var targets = ParseTargetCategories();
            var jobs = new List<(JObject Detection, int Width, int Height)>();
            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Results.Count == 0) continue;
                item.TryGetSize(out int width, out int height);
                for (int i = 0; i < item.Results.Count; i++)
                {
                    if (!(item.Results[i] is JObject det) || (targets.Count > 0 &&
                        !targets.Contains(det["category_name"]?.ToString().Trim() ?? string.Empty))) continue;
                    // 并行区只修改已经从父数组解绑、且不与其他分支共享的检测项。
                    if (!owns) item.Results[i] = det = (JObject)det.DeepClone();
                    jobs.Add((det, width, height));
                }
            }

            if (jobs.Count == 0) return items;
            var weights = BuildWeights(ReadSamplePoints(), ReadCutoff());
            int threshold = ReadMaskThreshold();
            void Run(int i, Buffers buffers)
            {
                var job = jobs[i];
                SmoothDetection(job.Detection, job.Width, job.Height, weights, threshold, buffers, store);
            }
            if (jobs.Count < 32)
            {
                using (var buffers = new Buffers(weights.Length))
                    for (int i = 0; i < jobs.Count; i++) Run(i, buffers);
            }
            else
            {
                Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = FlowParallel.Degree },
                    () => new Buffers(weights.Length),
                    (i, state, buffers) => { Run(i, buffers); return buffers; },
                    buffers => buffers.Dispose());
            }
            return items;
        }

        protected static bool SafeDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return false;
            try
            {
                double v = token.Value<double>();
                if (double.IsNaN(v) || double.IsInfinity(v)) return false;
                value = v;
                return true;
            }
            catch { return false; }
        }

        private double ReadCutoff()
        {
            if (Properties != null && Properties.TryGetValue("cutoff", out object raw) && raw != null && !(raw is bool))
            {
                try
                {
                    double d = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    if (!double.IsNaN(d) && !double.IsInfinity(d))
                        return Math.Max(1.0, Math.Min(128.0, d));
                }
                catch { }
            }
            return 16.0;
        }

        private int ReadSamplePoints()
        {
            if (Properties != null && Properties.TryGetValue("sample_points", out object raw) && raw != null && !(raw is bool))
            {
                try
                {
                    double d = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    if (!double.IsNaN(d) && !double.IsInfinity(d))
                        return Math.Max(32, Math.Min(1024, (int)Math.Round(d)));
                }
                catch { }
            }
            return 256;
        }

        private int ReadMaskThreshold()
        {
            if (Properties != null && Properties.TryGetValue("mask_threshold", out object raw) && raw != null && !(raw is bool))
            {
                try
                {
                    double d = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    if (!double.IsNaN(d) && !double.IsInfinity(d))
                        return Math.Max(0, Math.Min(255, (int)Math.Round(d)));
                }
                catch { }
            }
            return 127;
        }

        protected HashSet<string> ParseTargetCategories(string key = "target_categories")
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Properties == null || !Properties.TryGetValue(key, out object raw) || raw == null)
                return set;

            if (raw is string str)
            {
                foreach (string part in str.Split(new[] { ',', ';', '，', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = part.Trim();
                    if (t.Length > 0) set.Add(t);
                }
                return set;
            }
            if (raw is IEnumerable seq)
            {
                foreach (object item in seq)
                {
                    string t = Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim();
                    if (!string.IsNullOrEmpty(t)) set.Add(t);
                }
            }
            return set;
        }

        protected static bool TryParseRing(JToken token, out List<Point2d> ring)
        {
            ring = null;
            if (!(token is JArray arr) || arr.Count < 3) return false;
            var pts = new List<Point2d>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
            {
                double x = 0.0, y = 0.0;
                bool ok = false;
                if (arr[i] is JArray pa && pa.Count >= 2)
                {
                    ok = SafeDouble(pa[0], out x) && SafeDouble(pa[1], out y);
                }
                else if (arr[i] is JObject po)
                {
                    ok = SafeDouble(po["x"], out x) && SafeDouble(po["y"], out y);
                }
                if (ok && !double.IsNaN(x) && !double.IsInfinity(x) && !double.IsNaN(y) && !double.IsInfinity(y))
                {
                    pts.Add(new Point2d(x, y));
                }
            }
            if (pts.Count < 3) return false;
            ring = pts;
            return true;
        }

        protected static JArray RingToJson(IReadOnlyList<Point2d> ring)
        {
            var arr = new JArray();
            for (int i = 0; i < ring.Count; i++)
            {
                arr.Add(new JArray(ring[i].X, ring[i].Y));
            }
            return arr;
        }

        private static double RingArea(IReadOnlyList<Point2d> ring)
        {
            if (ring == null || ring.Count < 3) return 0.0;
            var fpts = new List<Point2f>(ring.Count);
            for (int i = 0; i < ring.Count; i++)
            {
                fpts.Add(new Point2f((float)ring[i].X, (float)ring[i].Y));
            }
            return Math.Abs(Cv2.ContourArea(fpts));
        }

        protected static bool TryBboxToXyxy(JObject det, out double x1, out double y1, out double x2, out double y2)
        {
            x1 = y1 = x2 = y2 = 0.0;
            if (det == null || !(det["bbox"] is JArray bbox)) return false;
            if (bbox.Count == 4)
            {
                if (!SafeDouble(bbox[0], out double bx) || !SafeDouble(bbox[1], out double by) ||
                    !SafeDouble(bbox[2], out double bw) || !SafeDouble(bbox[3], out double bh))
                    return false;
                if (bw <= 0.0 || bh <= 0.0) return false;
                bool withAngle = det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>();
                if (withAngle && SafeDouble(det["angle"], out double ang) && ang > -99.0)
                {
                    var rr = new RotatedRect(new Point2f((float)bx, (float)by), new Size2f((float)bw, (float)bh), (float)(ang * 180.0 / Math.PI));
                    var rpts = rr.Points();
                    x1 = rpts[0].X; y1 = rpts[0].Y; x2 = rpts[0].X; y2 = rpts[0].Y;
                    for (int i = 1; i < rpts.Length; i++)
                    {
                        if (rpts[i].X < x1) x1 = rpts[i].X;
                        if (rpts[i].Y < y1) y1 = rpts[i].Y;
                        if (rpts[i].X > x2) x2 = rpts[i].X;
                        if (rpts[i].Y > y2) y2 = rpts[i].Y;
                    }
                    return true;
                }
                x1 = bx; y1 = by; x2 = bx + bw; y2 = by + bh;
                return true;
            }
            if (bbox.Count >= 5)
            {
                if (!SafeDouble(bbox[0], out double cx) || !SafeDouble(bbox[1], out double cy) ||
                    !SafeDouble(bbox[2], out double bw) || !SafeDouble(bbox[3], out double bh) ||
                    !SafeDouble(bbox[4], out double ang))
                    return false;
                if (bw <= 0.0 || bh <= 0.0) return false;
                var rr = new RotatedRect(new Point2f((float)cx, (float)cy), new Size2f((float)bw, (float)bh), (float)(ang * 180.0 / Math.PI));
                var rpts = rr.Points();
                x1 = rpts[0].X; y1 = rpts[0].Y; x2 = rpts[0].X; y2 = rpts[0].Y;
                for (int i = 1; i < rpts.Length; i++)
                {
                    if (rpts[i].X < x1) x1 = rpts[i].X;
                    if (rpts[i].Y < y1) y1 = rpts[i].Y;
                    if (rpts[i].X > x2) x2 = rpts[i].X;
                    if (rpts[i].Y > y2) y2 = rpts[i].Y;
                }
                return true;
            }
            return false;
        }

        private static bool TryRasterizeRings(
            IReadOnlyList<List<Point2d>> outerRings,
            IReadOnlyList<List<Point2d>> holeRings,
            bool hasSize,
            int imgW,
            int imgH,
            out Mat outMask,
            out double[] outBboxXywh)
        {
            outMask = null;
            outBboxXywh = null;
            if (outerRings == null || outerRings.Count == 0) return false;

            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            for (int r = 0; r < outerRings.Count; r++)
            {
                var ring = outerRings[r];
                for (int i = 0; i < ring.Count; i++)
                {
                    if (ring[i].X < minX) minX = ring[i].X;
                    if (ring[i].Y < minY) minY = ring[i].Y;
                    if (ring[i].X > maxX) maxX = ring[i].X;
                    if (ring[i].Y > maxY) maxY = ring[i].Y;
                }
            }
            if (minX > maxX || minY > maxY) return false;

            int xMin = (int)Math.Floor(minX);
            int yMin = (int)Math.Floor(minY);
            int xMaxEnd = (int)Math.Ceiling(maxX) + 1;
            int yMaxEnd = (int)Math.Ceiling(maxY) + 1;
            if (hasSize && imgW > 0 && imgH > 0)
            {
                xMin = Math.Max(0, Math.Min(imgW - 1, xMin));
                yMin = Math.Max(0, Math.Min(imgH - 1, yMin));
                xMaxEnd = Math.Max(xMin + 1, Math.Min(imgW, xMaxEnd));
                yMaxEnd = Math.Max(yMin + 1, Math.Min(imgH, yMaxEnd));
            }

            int wNew = Math.Max(1, xMaxEnd - xMin);
            int hNew = Math.Max(1, yMaxEnd - yMin);
            var maskMat = new Mat(hNew, wNew, MatType.CV_8UC1, Scalar.Black);
            try
            {
                const int shift = 4;
                const int scale = 1 << shift;
                void DrawRings(IReadOnlyList<List<Point2d>> rings, Scalar color)
                {
                    if (rings == null) return;
                    for (int r = 0; r < rings.Count; r++)
                    {
                        var ring = rings[r];
                        if (ring == null || ring.Count < 3) continue;
                        var ipts = new List<Point>(ring.Count);
                        for (int i = 0; i < ring.Count; i++)
                        {
                            ipts.Add(new Point((int)Math.Round((ring[i].X - xMin) * scale),
                                               (int)Math.Round((ring[i].Y - yMin) * scale)));
                        }
                        Cv2.FillPoly(maskMat, new[] { ipts }, color, LineTypes.Link8, shift);
                    }
                }

                DrawRings(outerRings, Scalar.White);
                DrawRings(holeRings, Scalar.Black);
                outMask = maskMat;
                outBboxXywh = new[] { (double)xMin, (double)yMin, (double)wNew, (double)hNew };
                return true;
            }
            catch
            {
                maskMat.Dispose();
                throw;
            }
        }

        private static void SmoothDetection(JObject det, int width, int height, double[] weights,
            int threshold, Buffers buffers, FlowMaskStore store)
        {
            bool hasSize = width > 0 && height > 0;
            List<Point2d> Filter(List<Point2d> ring) =>
                FourierSmoothContour(ring, weights, buffers, hasSize, width, height);

            if (TryParseRing(det["polygon"], out var polygon)) polygon = Filter(polygon);
            var rings = new List<List<Point2d>>();
            bool multi = false;
            if (det["poly"] is JArray poly)
            {
                if (TryParseRing(poly, out var single)) rings.Add(Filter(single));
                else
                {
                    multi = true;
                    foreach (var token in poly)
                        if (TryParseRing(token, out var ring)) rings.Add(Filter(ring));
                }
            }

            var outer = polygon == null ? rings : new List<List<Point2d>> { polygon };
            List<List<Point2d>> holes = null;
            var borrowed = store?.Read(det);
            bool hasMask;
            using (var decoded = borrowed == null && det["mask_rle"] is JObject info
                ? MaskRleUtils.MaskInfoToMat(info) : null)
            {
                var raw = borrowed ?? decoded;
                hasMask = raw != null && !raw.Empty();
                if (outer.Count == 0)
                {
                    if (!hasMask || threshold == 255) return;
                    double xOff = 0, yOff = 0, sx = 1, sy = 1;
                    if (TryBboxToXyxy(det, out double x1, out double y1, out double x2, out double y2))
                    {
                        xOff = Math.Floor(x1);
                        yOff = Math.Floor(y1);
                        if (raw.Cols != Math.Ceiling(x2) - xOff || raw.Rows != Math.Ceiling(y2) - yOff)
                        {
                            xOff = x1;
                            yOff = y1;
                            sx = (x2 - xOff) / raw.Cols;
                            sy = (y2 - yOff) / raw.Rows;
                        }
                    }
                    // 借用的掩膜可以是子矩阵，边框不能读取父图像像素。
                    Cv2.CopyMakeBorder(raw, buffers.Padded, 2, 2, 2, 2,
                        BorderTypes.Constant | BorderTypes.Isolated, Scalar.Black);
                    Cv2.FindContours(buffers.Padded, out Point[][] contours, out HierarchyIndex[] hierarchy,
                        RetrievalModes.CComp, ContourApproximationModes.ApproxNone);
                    if (contours == null || contours.Length == 0 || hierarchy == null) return;
                    outer = new List<List<Point2d>>();
                    holes = new List<List<Point2d>>();
                    for (int i = 0; i < contours.Length; i++)
                    {
                        var cnt = contours[i];
                        if (cnt == null || cnt.Length < 3) continue;
                        var points = new List<Point2d>(cnt.Length);
                        foreach (var p in cnt)
                            points.Add(new Point2d(xOff + (p.X - 2.0) * sx, yOff + (p.Y - 2.0) * sy));
                        (hierarchy[i].Parent < 0 ? outer : holes).Add(RingArea(points) >= 4 ? Filter(points) : points);
                    }
                }
            }

            double[] box;
            double area = 0;
            if (hasMask)
            {
                if (!TryRasterizeRings(outer, holes, hasSize, width, height, out var mask, out box)) return;
                try
                {
                    area = Cv2.CountNonZero(mask);
                    if (store == null) det["mask_rle"] = MaskRleUtils.MatToMaskInfo(mask);
                    else
                    {
                        int id = store.Add(mask, binary: true);
                        mask = null;
                        det["_mask_id"] = id;
                        det.Remove("mask_rle");
                        det.Remove("mask_array");
                    }
                }
                finally { mask?.Dispose(); }
                det["with_mask"] = true;
                if (det["mask_area"] != null) det["mask_area"] = area;
            }
            else
            {
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                foreach (var ring in outer)
                {
                    area = Math.Max(area, RingArea(ring));
                    foreach (var pt in ring)
                    {
                        minX = Math.Min(minX, pt.X);
                        minY = Math.Min(minY, pt.Y);
                        maxX = Math.Max(maxX, pt.X);
                        maxY = Math.Max(maxY, pt.Y);
                    }
                }
                box = new[] { minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY) };
            }

            det.Remove("mask");
            det.Remove("mask_min_area_rect");
            if (polygon != null) det["polygon"] = RingToJson(polygon);
            if (rings.Count > 0)
                det["poly"] = multi ? new JArray(rings.ConvertAll(r => RingToJson(r))) : RingToJson(rings[0]);
            if ((det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>()) ||
                (det["bbox"] is JArray origBox && origBox.Count >= 5))
            {
                det["with_angle"] = false;
                det.Remove("angle");
            }
            det["bbox"] = new JArray(box);
            if (det["with_bbox"] != null) det["with_bbox"] = true;
            if (det["area"] != null) det["area"] = area;
        }
    }
}
