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
            internal readonly Mat ComplexIn;
            internal readonly Mat Spectrum = new Mat(), Smoothed = new Mat();
            internal readonly Mat Padded = new Mat();

            internal Buffers(int n) => ComplexIn = new Mat(1, n, MatType.CV_64FC2);

            public void Dispose()
            {
                ComplexIn.Dispose();
                Spectrum.Dispose();
                Smoothed.Dispose();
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

        private static unsafe Vec2d* ComplexRow(Mat mat, int length)
        {
            if (mat.IsDisposed || mat.Empty() || mat.Type() != MatType.CV_64FC2 ||
                mat.Rows != 1 || mat.Cols != length || !mat.IsContinuous() || mat.Data == IntPtr.Zero)
                throw new InvalidOperationException("傅里叶变换缓冲区无效");
            return (Vec2d*)mat.Data;
        }

        private static unsafe List<Point2d> FourierSmoothContour(IReadOnlyList<Point2d> inputPts,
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
            var complexIn = buffers.ComplexIn;
            var spectrum = buffers.Spectrum;
            var smoothed = buffers.Smoothed;
            var input = ComplexRow(complexIn, n);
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
                input[i] = new Vec2d(
                    p0.X + (p1.X - p0.X) * alpha,
                    p0.Y + (p1.Y - p0.Y) * alpha);
            }

            Cv2.Dft(complexIn, spectrum, DftFlags.ComplexOutput);
            var spec = ComplexRow(spectrum, n);
            for (int k = 0; k < n; k++)
            {
                spec[k].Item0 *= weights[k];
                spec[k].Item1 *= weights[k];
            }

            Cv2.Dft(spectrum, smoothed, DftFlags.Inverse | DftFlags.Scale | DftFlags.ComplexOutput);
            var output = ComplexRow(smoothed, n);
            result.Capacity = n;
            for (int i = 0; i < n; i++)
            {
                var val = output[i];
                double x = val.Item0;
                double y = val.Item1;
                if (hasImageSize && imgW > 0 && imgH > 0)
                {
                    x = Math.Max(0.0, Math.Min((double)imgW, x));
                    y = Math.Max(0.0, Math.Min((double)imgH, y));
                }
                result.Add(new Point2d(x, y));
            }

            GC.KeepAlive(buffers);
            return result;
        }

        private sealed class SmoothJob
        {
            internal int Width, Height, MaskWidth, MaskHeight;
            internal bool HasBox, Multi, Changed;
            internal double X1, Y1, X2, Y2, Area;
            internal List<Point2d> Polygon;
            internal List<List<Point2d>> Poly;
            internal Mat Borrowed, Output;
            internal int[] Runs;
            internal double[] Box;
            internal JObject Encoded;
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            bool native = GetType() == typeof(ContourSmooth);
            var store = native ? Context?.Masks : null;
            bool owns = native && Context?.OwnsResults == true;
            var targets = ParseTargetCategories();
            var jobs = new List<SmoothJob>();
            var destinations = new List<(List<JToken> Samples, int Index)>();
            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Results.Count == 0) continue;
                // PackItems 已保存引用。只在独占时解绑，避免输出再次复制检测项。
                if (owns) (item.RawEntry?["sample_results"] as JArray)?.Clear();
                item.TryGetSize(out int width, out int height);
                for (int i = 0; i < item.Results.Count; i++)
                {
                    if (!(item.Results[i] is JObject det) || (targets.Count > 0 &&
                        !targets.Contains(det["category_name"]?.ToString().Trim() ?? string.Empty))) continue;
                    var job = ReadJob(det, store, width, height);
                    if (job == null) continue;
                    jobs.Add(job);
                    destinations.Add((item.Results, i));
                }
            }
            if (jobs.Count > 0)
            {
                var weights = BuildWeights(ReadSamplePoints(), ReadCutoff());
                int threshold = ReadMaskThreshold();
                try
                {
                    if (jobs.Count >= 32)
                    {
                        Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = FlowParallel.Degree },
                            () => new Buffers(weights.Length),
                            (i, state, buffers) =>
                            {
                                Smooth(jobs[i], weights, threshold, buffers, store == null);
                                return buffers;
                            }, buffers => buffers.Dispose());
                    }
                    else
                    {
                        using (var buffers = new Buffers(weights.Length))
                            foreach (var job in jobs) Smooth(job, weights, threshold, buffers, store == null);
                    }
                    for (int i = 0; i < jobs.Count; i++)
                    {
                        var job = jobs[i];
                        var dest = destinations[i];
                        if (!job.Changed) continue;
                        var det = (JObject)dest.Samples[dest.Index];
                        if (!owns)
                        {
                            if (job.Output != null && det["mask_rle"] != null)
                            {
                                var source = det;
                                det = new JObject();
                                foreach (var prop in source.Properties())
                                    if (prop.Name != "mask_rle") det[prop.Name] = prop.Value;
                            }
                            else det = (JObject)det.DeepClone();
                            dest.Samples[dest.Index] = det;
                        }
                        Apply(det, job, store);
                    }
                }
                finally
                {
                    foreach (var job in jobs) job.Output?.Dispose();
                }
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
            // OpenCV contourArea 接受 Point2f，先收窄坐标再以 double 累加。
            double x = (float)ring[ring.Count - 1].X, y = (float)ring[ring.Count - 1].Y, sum = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                double nx = (float)ring[i].X, ny = (float)ring[i].Y;
                sum += x * ny - y * nx;
                x = nx;
                y = ny;
            }
            return Math.Abs(sum * 0.5);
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

        private static SmoothJob ReadJob(JObject det, FlowMaskStore store, int width, int height)
        {
            var job = new SmoothJob { Width = width, Height = height };
            TryParseRing(det["polygon"], out job.Polygon);
            if (det["poly"] is JArray poly && poly.Count > 0)
            {
                if (TryParseRing(poly, out var single))
                    job.Poly = new List<List<Point2d>> { single };
                else
                {
                    job.Multi = true;
                    foreach (var token in poly)
                    {
                        if (!TryParseRing(token, out var ring)) continue;
                        if (job.Poly == null) job.Poly = new List<List<Point2d>>();
                        job.Poly.Add(ring);
                    }
                }
            }
            if (det["mask_array"] == null) job.Borrowed = store?.Read(det);
            if (job.Borrowed == null)
                MaskRleUtils.TryGetMaskRuns(det["mask_rle"], out job.MaskWidth, out job.MaskHeight, out job.Runs);
            if (job.Borrowed == null && job.Runs == null && job.Polygon == null && job.Poly == null) return null;
            if (job.Polygon == null && job.Poly == null)
                job.HasBox = TryBboxToXyxy(det, out job.X1, out job.Y1, out job.X2, out job.Y2);
            return job;
        }

        private static void Smooth(SmoothJob job, double[] weights, int threshold, Buffers buffers, bool encode)
        {
            bool hasSize = job.Width > 0 && job.Height > 0;
            List<Point2d> Filter(List<Point2d> ring) =>
                FourierSmoothContour(ring, weights, buffers, hasSize, job.Width, job.Height);

            if (job.Polygon != null) job.Polygon = Filter(job.Polygon);
            if (job.Poly != null)
                for (int i = 0; i < job.Poly.Count; i++) job.Poly[i] = Filter(job.Poly[i]);
            var outer = job.Polygon != null ? new List<List<Point2d>> { job.Polygon } : job.Poly;
            List<List<Point2d>> holes = null;
            bool hasMask = job.Borrowed != null || (job.Runs != null && (long)job.MaskWidth * job.MaskHeight <= int.MaxValue);
            if (outer == null)
            {
                if (!hasMask) return;
                using (var decoded = job.Borrowed == null
                    ? MaskRleUtils.MaskRunsToMat(job.MaskWidth, job.MaskHeight, job.Runs) : null)
                {
                    var raw = job.Borrowed ?? decoded;
                    double xOff = 0, yOff = 0, sx = 1, sy = 1;
                    if (job.HasBox)
                    {
                        xOff = Math.Floor(job.X1);
                        yOff = Math.Floor(job.Y1);
                        if (raw.Cols != Math.Ceiling(job.X2) - xOff || raw.Rows != Math.Ceiling(job.Y2) - yOff)
                        {
                            xOff = job.X1;
                            yOff = job.Y1;
                            sx = (job.X2 - xOff) / raw.Cols;
                            sy = (job.Y2 - yOff) / raw.Rows;
                        }
                    }
                    // 参数已限制在 [0, 255]，二值掩膜仅在阈值为 255 时没有前景。
                    if (threshold == 255) return;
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
            if (hasMask)
            {
                if (!TryRasterizeRings(outer, holes, hasSize, job.Width, job.Height, out job.Output, out job.Box)) return;
                job.Area = Cv2.CountNonZero(job.Output);
                if (encode)
                {
                    job.Encoded = MaskRleUtils.MatToMaskInfo(job.Output);
                    job.Output.Dispose();
                    job.Output = null;
                }
            }
            else
            {
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                foreach (var ring in outer)
                {
                    job.Area = Math.Max(job.Area, RingArea(ring));
                    foreach (var pt in ring)
                    {
                        minX = Math.Min(minX, pt.X);
                        minY = Math.Min(minY, pt.Y);
                        maxX = Math.Max(maxX, pt.X);
                        maxY = Math.Max(maxY, pt.Y);
                    }
                }
                job.Box = new[] { minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY) };
            }
            job.Changed = true;
        }

        private static void Apply(JObject det, SmoothJob job, FlowMaskStore store)
        {
            det.Remove("mask");
            det.Remove("mask_min_area_rect");
            if (job.Polygon != null) det["polygon"] = RingToJson(job.Polygon);
            if (job.Poly != null)
                det["poly"] = job.Multi ? new JArray(job.Poly.ConvertAll(r => RingToJson(r))) : RingToJson(job.Poly[0]);
            if (job.Output != null || job.Encoded != null)
            {
                if (store != null)
                {
                    int id = store.AddBinary(job.Output);
                    job.Output = null;
                    det["_mask_id"] = id;
                    det.Remove("mask_rle");
                    det.Remove("mask_array");
                }
                else det["mask_rle"] = job.Encoded;
                det["with_mask"] = true;
                if (det["mask_area"] != null) det["mask_area"] = job.Area;
            }
            if ((det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>()) ||
                (det["bbox"] is JArray box && box.Count >= 5))
            {
                det["with_angle"] = false;
                det.Remove("angle");
            }
            det["bbox"] = new JArray(job.Box);
            if (det["with_bbox"] != null) det["with_bbox"] = true;
            if (det["area"] != null) det["area"] = job.Area;
        }
    }
}
