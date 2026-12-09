using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>pre_process/blob_analysis：灰度阈值分割、可选形态学与填洞，输出连通区域及统计信息。</summary>
    public class BlobAnalysis : BaseModule
    {
        static BlobAnalysis() => ModuleRegistry.Register("pre_process/blob_analysis", typeof(BlobAnalysis));

        public BlobAnalysis(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context) { }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            ExtraOutputs.Clear();
            ScalarOutputsByName.Clear();
            if (images.Count == 0)
            {
                ExtraOutputs.Add(new ModuleChannel(new List<ModuleImage>(), new JArray()));
                ScalarOutputsByName["count"] = 0;
                return new ModuleIO(new List<ModuleImage>(), new JArray());
            }

            string polarity = EnumProp("polarity", "bright", "bright", "dark");
            string mode = EnumProp("threshold_mode", "auto", "auto", "manual", "adaptive");
            int thresh = NonNegInt("threshold", 128);
            int blockSize = Math.Max(3, Math.Min(501, NonNegInt("adaptive_block_size", 101)));
            if (blockSize % 2 == 0) blockSize = Math.Min(501, blockSize + 1);
            int offset = NonNegInt("adaptive_offset", 15);
            double minArea = NonNegDouble("min_area", 10.0), maxArea = NonNegDouble("max_area", 100000000.0);
            string holeMode = EnumProp("hole_mode", "fill", "fill", "retain");
            string morphMode = EnumProp("morph_mode", "none", "none", "open", "close");
            int kernel = NonNegInt("morph_kernel_size", 3);
            kernel = kernel <= 1 ? 1 : (kernel % 2 == 1 ? kernel : kernel + 1);
            int maxResults = NonNegInt("max_results", 0);
            int conn = ConnectivityProp("connectivity", 8);
            string category = Convert.ToString(Prop("category_name"), CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(category)) category = "斑点";

            var outResults = new JArray();
            var binaryImages = new List<ModuleImage>(images.Count);
            int totalCount = 0;

            for (int idx = 0; idx < images.Count; idx++)
            {
                ModuleImage wrap = images[idx];
                int origIdx = wrap?.OriginalIndex ?? idx;
                Mat img = wrap?.GetImage();
                JToken tf = wrap?.TransformState != null ? JToken.FromObject(wrap.TransformState.ToDict()) : JValue.CreateNull();
                if (img == null || img.Empty() || img.Rows <= 0 || img.Cols <= 0)
                {
                    var empty = new Mat(1, 1, MatType.CV_8UC3, Scalar.Black);
                    binaryImages.Add(new ModuleImage(empty, empty, new TransformationState(1, 1), origIdx));
                    outResults.Add(MakeEntry(idx, origIdx, wrap, tf, new JArray()));
                    continue;
                }

                using (Mat gray = ToGray(img))
                using (Mat bin0 = Binarize(gray, polarity, mode, thresh, blockSize, offset))
                using (Mat morphed = Morph(bin0, morphMode, kernel))
                using (Mat binary = holeMode == "fill" ? FillHoles(morphed, conn) : CompareGt0(morphed))
                {
                    var binRgb = new Mat();
                    Cv2.CvtColor(binary, binRgb, ColorConversionCodes.GRAY2RGB);
                    binaryImages.Add(new ModuleImage(binRgb, binRgb, new TransformationState(binary.Cols, binary.Rows), origIdx));

                    using (var labels = new Mat())
                    using (var stats = new Mat())
                    using (var centroids = new Mat())
                    {
                        int n = Cv2.ConnectedComponentsWithStats(binary, labels, stats, centroids, conn == 4 ? PixelConnectivity.Connectivity4 : PixelConnectivity.Connectivity8);
                        var cands = new List<(int area, int x, int y, int w, int h, int id, double cx, double cy)>();
                        for (int id = 1; id < n; id++)
                        {
                            int area = stats.At<int>(id, (int)ConnectedComponentsTypes.Area);
                            int w = stats.At<int>(id, (int)ConnectedComponentsTypes.Width), h = stats.At<int>(id, (int)ConnectedComponentsTypes.Height);
                            if (area <= 0 || w <= 0 || h <= 0 || area < minArea || area > maxArea) continue;
                            cands.Add((area, stats.At<int>(id, (int)ConnectedComponentsTypes.Left), stats.At<int>(id, (int)ConnectedComponentsTypes.Top), w, h, id, centroids.At<double>(id, 0), centroids.At<double>(id, 1)));
                        }
                        cands.Sort((a, b) => a.area != b.area ? b.area.CompareTo(a.area) : (a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x)));
                        if (maxResults > 0 && cands.Count > maxResults) cands.RemoveRange(maxResults, cands.Count - maxResults);

                        var samples = new JArray();
                        foreach (var b in cands)
                        {
                            using (var roi = new Mat(labels, new Rect(b.x, b.y, b.w, b.h)))
                            using (var mask = new Mat())
                            {
                                Cv2.Compare(roi, Scalar.All(b.id), mask, CmpType.EQ);
                                samples.Add(new JObject
                                {
                                    ["category_id"] = 0, ["category_name"] = category, ["score"] = 1.0, ["with_score"] = false,
                                    ["bbox"] = new JArray(b.x, b.y, b.w, b.h), ["area"] = b.area,
                                    ["centroid"] = new JArray(b.cx, b.cy), ["mask_rle"] = MaskRleUtils.MatToMaskInfo(mask),
                                    ["extra_info"] = new JObject { ["with_score"] = false }
                                });
                            }
                        }
                        totalCount += samples.Count;
                        outResults.Add(MakeEntry(idx, origIdx, wrap, tf, samples));
                    }
                }
            }

            ExtraOutputs.Add(new ModuleChannel(binaryImages, new JArray()));
            ScalarOutputsByName["count"] = totalCount;
            return new ModuleIO(images, outResults);
        }

        private object Prop(string key) => Properties != null && Properties.TryGetValue(key, out object v) ? (v is JValue t ? t.Value : v) : null;

        private string EnumProp(string key, string def, params string[] valid)
        {
            object v = Prop(key);
            if (v == null) return def;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(s)) return def;
            if (Array.IndexOf(valid, s) >= 0) return s;
            throw new ArgumentException($"{key} 参数无效: {v}");
        }

        private double NonNegDouble(string key, double def)
        {
            object v = Prop(key);
            if (v == null || (v is string s && string.IsNullOrWhiteSpace(s))) return def;
            if (v is bool) throw new ArgumentException($"{key} 不能为布尔值");
            double d;
            try { d = v is string ts ? double.Parse(ts.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture) : Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch (Exception ex) { throw new ArgumentException($"{key} 参数无效: {v}", ex); }
            if (double.IsNaN(d) || double.IsInfinity(d) || d < 0) throw new ArgumentException($"{key} 必须为非负数: {v}");
            return d;
        }

        private int NonNegInt(string key, int def)
        {
            double r = Math.Round(NonNegDouble(key, def));
            return r <= 0 ? 0 : (r >= int.MaxValue ? int.MaxValue : (int)r);
        }

        private int ConnectivityProp(string key, int def)
        {
            object v = Prop(key);
            if (v == null || (v is string s && string.IsNullOrWhiteSpace(s))) return def;
            if (v is bool) throw new ArgumentException("connectivity 不能为布尔值");
            double d;
            try { d = v is string ts ? double.Parse(ts.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture) : Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch (Exception ex) { throw new ArgumentException($"connectivity 无效: {v}", ex); }
            if (d != 4.0 && d != 8.0) throw new ArgumentException($"connectivity 必须为 4 或 8: {v}");
            return (int)d;
        }

        private static JObject MakeEntry(int idx, int origIdx, ModuleImage wrap, JToken tf, JArray samples)
        {
            var e = new JObject { ["type"] = "local", ["index"] = idx, ["origin_index"] = origIdx, ["sample_results"] = samples, ["transform"] = tf.DeepClone() };
            if (wrap != null && wrap.ImageId > 0) e["image_id"] = wrap.ImageId;
            if (!string.IsNullOrEmpty(wrap?.UniqueId)) e["unique_id"] = wrap.UniqueId;
            if (wrap?.SlidingMeta != null) e["sliding_meta"] = wrap.SlidingMeta.DeepClone();
            return e;
        }

        private static Mat ToGray(Mat img)
        {
            int ch = img.Channels();
            Mat u8 = img;
            bool owned = false;
            if (img.Depth() == MatType.CV_16U)
            {
                u8 = new Mat(img.Rows, img.Cols, MatType.CV_8UC(ch));
                owned = true;
                Mat cont = img.IsContinuous() ? img : img.Clone();
                int total = img.Rows * img.Cols * ch;
                var b16 = new short[total];
                var b8 = new byte[total];
                Marshal.Copy(cont.Data, b16, 0, total);
                for (int i = 0; i < total; i++) b8[i] = (byte)(unchecked((ushort)b16[i]) >> 8);
                Marshal.Copy(b8, 0, u8.Data, total);
                if (!ReferenceEquals(cont, img)) cont.Dispose();
            }
            else if (img.Depth() != MatType.CV_8U)
            {
                u8 = new Mat();
                owned = true;
                using (var f = new Mat()) { img.ConvertTo(f, MatType.CV_32FC(ch)); Cv2.Max(f, 0, f); Cv2.Min(f, 255, f); f.ConvertTo(u8, MatType.CV_8UC(ch)); }
            }
            try
            {
                if (ch == 1) return u8.Clone();
                var gray = new Mat();
                if (ch == 3 || ch == 4) { Cv2.CvtColor(u8, gray, ch == 3 ? ColorConversionCodes.RGB2GRAY : ColorConversionCodes.RGBA2GRAY); return gray; }
                gray.Dispose();
                throw new ArgumentException($"不支持的图像通道数: {ch}");
            }
            finally { if (owned) u8.Dispose(); }
        }

        private static Mat Binarize(Mat gray, string polarity, string mode, int thresh, int blockSize, int offset)
        {
            ThresholdTypes flag = polarity == "bright" ? ThresholdTypes.Binary : ThresholdTypes.BinaryInv;
            var dst = new Mat();
            if (mode == "manual") { Cv2.Threshold(gray, dst, Math.Max(0, Math.Min(255, thresh)), 255, flag); return dst; }
            Cv2.MinMaxLoc(gray, out double minV, out double maxV);
            if (gray.Empty() || minV == maxV) return new Mat(gray.Rows, gray.Cols, MatType.CV_8UC1, Scalar.Black);
            if (mode == "auto") { Cv2.Threshold(gray, dst, 0, 255, flag | ThresholdTypes.Otsu); return dst; }
            using (var f32 = new Mat()) using (var mean = new Mat()) using (var diff = new Mat())
            {
                gray.ConvertTo(f32, MatType.CV_32FC1);
                Cv2.BoxFilter(f32, mean, MatType.CV_32FC1, new Size(blockSize, blockSize), new Point(-1, -1), true, BorderTypes.Replicate);
                if (polarity == "bright") Cv2.Subtract(f32, mean, diff); else Cv2.Subtract(mean, f32, diff);
                Cv2.Compare(diff, Scalar.All(Math.Max(0, Math.Min(255, offset))), dst, CmpType.GT);
                return dst;
            }
        }

        private static Mat Morph(Mat bin, string mode, int k)
        {
            if (mode == "none" || k <= 1) return bin.Clone();
            var dst = new Mat();
            using (var se = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k)))
                Cv2.MorphologyEx(bin, dst, mode == "open" ? MorphTypes.Open : MorphTypes.Close, se);
            return dst;
        }

        private static Mat CompareGt0(Mat bin) { var dst = new Mat(); Cv2.Compare(bin, Scalar.All(0), dst, CmpType.GT); return dst; }

        private static Mat FillHoles(Mat bin, int fgConn)
        {
            int h = bin.Rows, w = bin.Cols;
            using (var padFg = new Mat(h + 2, w + 2, MatType.CV_8UC1, Scalar.Black))
            using (var padBg = new Mat())
            using (var labels = new Mat())
            {
                Cv2.Compare(bin, Scalar.All(0), new Mat(padFg, new Rect(1, 1, w, h)), CmpType.GT);
                Cv2.Compare(padFg, Scalar.All(0), padBg, CmpType.EQ);
                Cv2.ConnectedComponents(padBg, labels, fgConn == 8 ? PixelConnectivity.Connectivity4 : PixelConnectivity.Connectivity8);
                var dst = new Mat();
                Cv2.Compare(new Mat(labels, new Rect(1, 1, w, h)), Scalar.All(labels.At<int>(0, 0)), dst, CmpType.NE);
                return dst;
            }
        }
    }
}
