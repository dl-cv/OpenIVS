using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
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

            int n = Math.Max(32, Math.Min(1024, samplePoints));
            double effCutoff = Math.Max(1.0, Math.Min(cutoff, n * 0.5));

            using (var complexIn = new Mat(1, n, MatType.CV_64FC2))
            using (var spectrum = new Mat())
            using (var smoothed = new Mat())
            {
                var inIndexer = complexIn.GetGenericIndexer<Vec2d>();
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
                    inIndexer[0, i] = new Vec2d(
                        p0.X + (p1.X - p0.X) * alpha,
                        p0.Y + (p1.Y - p0.Y) * alpha);
                }

                Cv2.Dft(complexIn, spectrum, DftFlags.ComplexOutput);
                var specIndexer = spectrum.GetGenericIndexer<Vec2d>();
                for (int k = 0; k < n; k++)
                {
                    int signedFreq = (k <= n / 2) ? k : (k - n);
                    double ratio = signedFreq / effCutoff;
                    double weight = Math.Abs(signedFreq) <= 1 ? 1.0 : Math.Exp(-0.5 * ratio * ratio);
                    var val = specIndexer[0, k];
                    specIndexer[0, k] = new Vec2d(val.Item0 * weight, val.Item1 * weight);
                }

                Cv2.Dft(spectrum, smoothed, DftFlags.Inverse | DftFlags.Scale | DftFlags.ComplexOutput);
                var outIndexer = smoothed.GetGenericIndexer<Vec2d>();
                result.Capacity = n;
                for (int i = 0; i < n; i++)
                {
                    var val = outIndexer[0, i];
                    double x = val.Item0;
                    double y = val.Item1;
                    if (hasImageSize && imgW > 0 && imgH > 0)
                    {
                        x = Math.Max(0.0, Math.Min((double)imgW, x));
                        y = Math.Max(0.0, Math.Min((double)imgH, y));
                    }
                    result.Add(new Point2d(x, y));
                }
            }

            return result;
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            double cutoff = ReadCutoff();
            int samplePoints = ReadSamplePoints();
            int maskThreshold = ReadMaskThreshold();
            var targetSet = ParseTargetCategories();

            var outItems = new List<FlowItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!item.HasLocalEntry || item.Results == null || item.Results.Count == 0)
                {
                    outItems.Add(item);
                    continue;
                }

                bool hasSize = item.TryGetSize(out int imgW, out int imgH);

                bool anyChanged = false;
                var newDets = new List<JToken>(item.Results.Count);
                for (int di = 0; di < item.Results.Count; di++)
                {
                    var detObj = item.Results[di] as JObject;
                    if (detObj == null)
                    {
                        newDets.Add(item.Results[di]);
                        continue;
                    }
                    if (targetSet.Count > 0)
                    {
                        string cat = detObj["category_name"]?.ToString()?.Trim() ?? string.Empty;
                        if (cat.Length == 0 || !targetSet.Contains(cat))
                        {
                            newDets.Add(detObj);
                            continue;
                        }
                    }

                    if (TrySmoothDetection(detObj, cutoff, samplePoints, maskThreshold, hasSize, imgW, imgH, out JObject outDet))
                    {
                        anyChanged = true;
                        newDets.Add(outDet);
                    }
                    else
                    {
                        newDets.Add(detObj);
                    }
                }

                outItems.Add(anyChanged ? item.WithResults(newDets) : item);
            }

            return outItems;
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

        private static bool TrySmoothDetection(
            JObject det,
            double cutoff,
            int samplePoints,
            int maskThreshold,
            bool hasSize,
            int imgW,
            int imgH,
            out JObject outDet)
        {
            outDet = null;
            bool hasPolygon = false;
            List<Point2d> smoothedPolygon = null;
            if (det["polygon"] is JArray polyToken && TryParseRing(polyToken, out List<Point2d> pRing))
            {
                hasPolygon = true;
                smoothedPolygon = FourierSmoothContour(pRing, samplePoints, cutoff, hasSize, imgW, imgH);
            }

            bool hasPoly = false;
            bool polyIsMulti = false;
            var smoothedPolyRings = new List<List<Point2d>>();
            if (det["poly"] is JArray polyArr && polyArr.Count > 0)
            {
                if (TryParseRing(polyArr, out List<Point2d> singleRing))
                {
                    hasPoly = true;
                    smoothedPolyRings.Add(FourierSmoothContour(singleRing, samplePoints, cutoff, hasSize, imgW, imgH));
                }
                else
                {
                    for (int i = 0; i < polyArr.Count; i++)
                    {
                        if (TryParseRing(polyArr[i], out List<Point2d> r))
                        {
                            smoothedPolyRings.Add(FourierSmoothContour(r, samplePoints, cutoff, hasSize, imgW, imgH));
                        }
                    }
                    if (smoothedPolyRings.Count > 0)
                    {
                        hasPoly = true;
                        polyIsMulti = true;
                    }
                }
            }

            Mat rawMask = null;
            var maskInfo = det["mask_rle"] as JObject;
            bool hasMaskRle = maskInfo != null;
            if (hasMaskRle)
            {
                rawMask = MaskRleUtils.MaskInfoToMat(maskInfo);
                if (rawMask == null || rawMask.Empty())
                {
                    rawMask?.Dispose();
                    rawMask = null;
                    hasMaskRle = false;
                }
            }

            if (!hasPolygon && !hasPoly && !hasMaskRle)
            {
                return false;
            }

            try
            {
                outDet = (JObject)det.DeepClone();
                outDet.Remove("mask");
                outDet.Remove("mask_min_area_rect");

                var outerForRaster = new List<List<Point2d>>();
                var holesForRaster = new List<List<Point2d>>();

                if (hasPolygon)
                {
                    outDet["polygon"] = RingToJson(smoothedPolygon);
                    outerForRaster.Add(smoothedPolygon);
                }
                if (hasPoly)
                {
                    if (polyIsMulti)
                    {
                        var arr = new JArray();
                        for (int i = 0; i < smoothedPolyRings.Count; i++) arr.Add(RingToJson(smoothedPolyRings[i]));
                        outDet["poly"] = arr;
                        if (outerForRaster.Count == 0) outerForRaster.AddRange(smoothedPolyRings);
                    }
                    else
                    {
                        outDet["poly"] = RingToJson(smoothedPolyRings[0]);
                        if (outerForRaster.Count == 0) outerForRaster.Add(smoothedPolyRings[0]);
                    }
                }

                if (hasMaskRle)
                {
                    Mat newMask = null;
                    double[] newBboxXywh = null;
                    try
                    {
                        if (outerForRaster.Count > 0)
                        {
                            if (!TryRasterizeRings(outerForRaster, holesForRaster, hasSize, imgW, imgH, out newMask, out newBboxXywh))
                                return false;
                        }
                        else
                        {
                            double xOff = 0.0, yOff = 0.0, sx = 1.0, sy = 1.0;
                            if (TryBboxToXyxy(det, out double bx1, out double by1, out double bx2, out double by2))
                            {
                                xOff = Math.Floor(bx1);
                                yOff = Math.Floor(by1);
                                if (rawMask.Cols != Math.Ceiling(bx2) - xOff ||
                                    rawMask.Rows != Math.Ceiling(by2) - yOff)
                                {
                                    xOff = bx1;
                                    yOff = by1;
                                    sx = (bx2 - bx1) / rawMask.Cols;
                                    sy = (by2 - by1) / rawMask.Rows;
                                }
                            }

                            using (var binMask = new Mat())
                            using (var padded = new Mat())
                            {
                                Cv2.Compare(rawMask, Scalar.All(maskThreshold), binMask, CmpType.GT);
                                Cv2.CopyMakeBorder(binMask, padded, 2, 2, 2, 2, BorderTypes.Constant, Scalar.Black);

                                Cv2.FindContours(padded, out Point[][] contours, out HierarchyIndex[] hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxNone);
                                if (contours == null || contours.Length == 0 || hierarchy == null)
                                    return false;

                                var extRings = new List<List<Point2d>>();
                                var holeRings = new List<List<Point2d>>();
                                for (int i = 0; i < contours.Length; i++)
                                {
                                    var cnt = contours[i];
                                    if (cnt == null || cnt.Length < 3) continue;
                                    var globalPts = new List<Point2d>(cnt.Length);
                                    for (int j = 0; j < cnt.Length; j++)
                                    {
                                        double lx = cnt[j].X - 2.0;
                                        double ly = cnt[j].Y - 2.0;
                                        globalPts.Add(new Point2d(xOff + lx * sx, yOff + ly * sy));
                                    }
                                    double areaVal = RingArea(globalPts);
                                    var smoothedPts = areaVal >= 4.0
                                        ? FourierSmoothContour(globalPts, samplePoints, cutoff, hasSize, imgW, imgH)
                                        : globalPts;
                                    if (hierarchy[i].Parent < 0)
                                        extRings.Add(smoothedPts);
                                    else
                                        holeRings.Add(smoothedPts);
                                }
                                if (extRings.Count == 0) return false;
                                if (!TryRasterizeRings(extRings, holeRings, hasSize, imgW, imgH, out newMask, out newBboxXywh))
                                    return false;
                            }
                        }

                        outDet["mask_rle"] = MaskRleUtils.MatToMaskInfo(newMask);
                        outDet["bbox"] = new JArray(newBboxXywh[0], newBboxXywh[1], newBboxXywh[2], newBboxXywh[3]);
                        outDet["with_mask"] = true;
                        if (outDet["with_bbox"] != null) outDet["with_bbox"] = true;
                        if ((det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>()) ||
                            (det["bbox"] is JArray origBox && origBox.Count >= 5))
                        {
                            outDet["with_angle"] = false;
                            outDet.Remove("angle");
                        }
                        double nz = Cv2.CountNonZero(newMask);
                        if (outDet["mask_area"] != null) outDet["mask_area"] = nz;
                        if (outDet["area"] != null) outDet["area"] = nz;
                        return true;
                    }
                    finally
                    {
                        newMask?.Dispose();
                    }
                }

                if (outerForRaster.Count > 0)
                {
                    double minX = double.MaxValue, minY = double.MaxValue;
                    double maxX = double.MinValue, maxY = double.MinValue;
                    double maxArea = 0.0;
                    for (int r = 0; r < outerForRaster.Count; r++)
                    {
                        var ring = outerForRaster[r];
                        double a = RingArea(ring);
                        if (a > maxArea) maxArea = a;
                        for (int i = 0; i < ring.Count; i++)
                        {
                            if (ring[i].X < minX) minX = ring[i].X;
                            if (ring[i].Y < minY) minY = ring[i].Y;
                            if (ring[i].X > maxX) maxX = ring[i].X;
                            if (ring[i].Y > maxY) maxY = ring[i].Y;
                        }
                    }
                    outDet["bbox"] = new JArray(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));
                    if (outDet["with_bbox"] != null) outDet["with_bbox"] = true;
                    if ((det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>()) ||
                        (det["bbox"] is JArray origBox && origBox.Count >= 5))
                    {
                        outDet["with_angle"] = false;
                        outDet.Remove("angle");
                    }
                    if (outDet["area"] != null) outDet["area"] = maxArea;
                }
                return true;
            }
            finally
            {
                rawMask?.Dispose();
            }
        }
    }
}
