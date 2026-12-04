using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// pre_process/blob_analysis：在灰度图上执行阈值分割、可选形态学与填洞，输出连通区域及统计信息。
    /// </summary>
    public class BlobAnalysis : BaseModule
    {
        private struct CandidateBlob
        {
            public int Area;
            public int X1;
            public int Y1;
            public int Width;
            public int Height;
            public int LabelId;
            public double Cx;
            public double Cy;
        }

        static BlobAnalysis()
        {
            ModuleRegistry.Register("pre_process/blob_analysis", typeof(BlobAnalysis));
        }

        public BlobAnalysis(
            int nodeId,
            string title = null,
            Dictionary<string, object> properties = null,
            ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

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

            string polarity = NormalizeEnum(GetProperty("polarity"), new[] { "bright", "dark" }, "bright", "polarity");
            string thresholdMode = NormalizeEnum(GetProperty("threshold_mode"), new[] { "auto", "manual", "adaptive" }, "auto", "threshold_mode");
            int thresholdValue = ParseNonNegativeInt(GetProperty("threshold"), 128, "threshold");
            int adaptiveBlockSize = NormalizeAdaptiveBlockSize(GetProperty("adaptive_block_size"), 101);
            int adaptiveOffset = ParseNonNegativeInt(GetProperty("adaptive_offset"), 15, "adaptive_offset");
            double minArea = ParseNonNegativeDouble(GetProperty("min_area"), 10.0, "min_area");
            double maxArea = ParseNonNegativeDouble(GetProperty("max_area"), 100000000.0, "max_area");
            string holeMode = NormalizeEnum(GetProperty("hole_mode"), new[] { "fill", "retain" }, "fill", "hole_mode");
            string morphMode = NormalizeEnum(GetProperty("morph_mode"), new[] { "none", "open", "close" }, "none", "morph_mode");
            int kernelSize = NormalizeKernelSize(GetProperty("morph_kernel_size"), 3);
            int maxResults = ParseNonNegativeInt(GetProperty("max_results"), 0, "max_results");
            int connectivity = NormalizeConnectivity(GetProperty("connectivity"), 8);
            string categoryName = ReadCategoryName(GetProperty("category_name"));

            var outResults = new JArray();
            var binaryImages = new List<ModuleImage>(images.Count);
            int totalCount = 0;

            for (int idx = 0; idx < images.Count; idx++)
            {
                ModuleImage wrap = images[idx];
                int origIdx = wrap != null ? wrap.OriginalIndex : idx;
                Mat img = wrap != null ? wrap.GetImage() : null;
                JToken transformToken = wrap?.TransformState != null
                    ? JToken.FromObject(wrap.TransformState.ToDict())
                    : JValue.CreateNull();

                if (img == null || img.Empty() || img.Rows <= 0 || img.Cols <= 0)
                {
                    var emptyBin = new Mat(1, 1, MatType.CV_8UC3, Scalar.Black);
                    binaryImages.Add(new ModuleImage(emptyBin, emptyBin, new TransformationState(1, 1), origIdx));
                    outResults.Add(BuildLocalEntry(idx, origIdx, wrap, transformToken, new JArray()));
                    continue;
                }

                using (Mat gray = ConvertToGrayscale(img))
                using (Mat binarized = BinarizeGrayscale(gray, polarity, thresholdMode, thresholdValue, adaptiveBlockSize, adaptiveOffset))
                using (Mat morphed = ApplyMorphology(binarized, morphMode, kernelSize))
                using (Mat binary = holeMode == "fill" ? FillEnclosedHoles(morphed, connectivity) : NormalizeBinary(morphed))
                {
                    var binRgb = new Mat();
                    Cv2.CvtColor(binary, binRgb, ColorConversionCodes.GRAY2RGB);
                    binaryImages.Add(new ModuleImage(binRgb, binRgb, new TransformationState(binary.Cols, binary.Rows), origIdx));

                    using (var labels = new Mat())
                    using (var stats = new Mat())
                    using (var centroids = new Mat())
                    {
                        int numLabels = Cv2.ConnectedComponentsWithStats(
                            binary,
                            labels,
                            stats,
                            centroids,
                            connectivity == 4 ? PixelConnectivity.Connectivity4 : PixelConnectivity.Connectivity8);

                        var candidates = new List<CandidateBlob>(Math.Max(0, numLabels - 1));
                        for (int labelId = 1; labelId < numLabels; labelId++)
                        {
                            int area = stats.At<int>(labelId, (int)ConnectedComponentsTypes.Area);
                            if (area <= 0 || (double)area < minArea || (double)area > maxArea)
                            {
                                continue;
                            }

                            int x1 = stats.At<int>(labelId, (int)ConnectedComponentsTypes.Left);
                            int y1 = stats.At<int>(labelId, (int)ConnectedComponentsTypes.Top);
                            int w = stats.At<int>(labelId, (int)ConnectedComponentsTypes.Width);
                            int h = stats.At<int>(labelId, (int)ConnectedComponentsTypes.Height);
                            if (w <= 0 || h <= 0)
                            {
                                continue;
                            }

                            double cx = centroids.At<double>(labelId, 0);
                            double cy = centroids.At<double>(labelId, 1);
                            candidates.Add(new CandidateBlob
                            {
                                Area = area,
                                X1 = x1,
                                Y1 = y1,
                                Width = w,
                                Height = h,
                                LabelId = labelId,
                                Cx = cx,
                                Cy = cy
                            });
                        }

                        // 按面积从大到小排序，同等面积按位置从上到下、从左到右保持确定性
                        candidates.Sort((a, b) =>
                        {
                            int cmp = b.Area.CompareTo(a.Area);
                            if (cmp != 0) return cmp;
                            cmp = a.Y1.CompareTo(b.Y1);
                            if (cmp != 0) return cmp;
                            return a.X1.CompareTo(b.X1);
                        });

                        if (maxResults > 0 && candidates.Count > maxResults)
                        {
                            candidates.RemoveRange(maxResults, candidates.Count - maxResults);
                        }

                        var sampleResults = new JArray();
                        for (int ci = 0; ci < candidates.Count; ci++)
                        {
                            CandidateBlob blob = candidates[ci];
                            var roiRect = new Rect(blob.X1, blob.Y1, blob.Width, blob.Height);
                            using (var labelRoi = new Mat(labels, roiRect))
                            using (var localMask = new Mat())
                            {
                                Cv2.Compare(labelRoi, Scalar.All(blob.LabelId), localMask, CmpType.EQ);
                                JObject maskRle = MaskRleUtils.MatToMaskInfo(localMask);
                                sampleResults.Add(new JObject
                                {
                                    ["category_id"] = 0,
                                    ["category_name"] = categoryName,
                                    ["score"] = 1.0,
                                    ["with_score"] = false,
                                    ["bbox"] = new JArray(blob.X1, blob.Y1, blob.Width, blob.Height),
                                    ["area"] = blob.Area,
                                    ["centroid"] = new JArray(blob.Cx, blob.Cy),
                                    ["mask_rle"] = maskRle
                                });
                            }
                        }

                        totalCount += sampleResults.Count;
                        outResults.Add(BuildLocalEntry(idx, origIdx, wrap, transformToken, sampleResults));
                    }
                }
            }

            ExtraOutputs.Add(new ModuleChannel(binaryImages, new JArray()));
            ScalarOutputsByName["count"] = totalCount;
            return new ModuleIO(images, outResults);
        }

        private object GetProperty(string key)
        {
            if (Properties == null || !Properties.TryGetValue(key, out object value))
            {
                return null;
            }
            return value is JValue token ? token.Value : value;
        }

        private static JObject BuildLocalEntry(
            int index,
            int originIndex,
            ModuleImage wrap,
            JToken transformToken,
            JArray sampleResults)
        {
            var entry = new JObject
            {
                ["type"] = "local",
                ["index"] = index,
                ["origin_index"] = originIndex,
                ["sample_results"] = sampleResults,
                ["transform"] = transformToken != null ? transformToken.DeepClone() : JValue.CreateNull()
            };
            if (wrap != null && !string.IsNullOrEmpty(wrap.UniqueId))
            {
                entry["unique_id"] = wrap.UniqueId;
            }
            if (wrap != null && wrap.SlidingMeta != null)
            {
                entry["sliding_meta"] = wrap.SlidingMeta.DeepClone();
            }
            return entry;
        }

        private static string NormalizeEnum(object value, string[] validValues, string defaultValue, string fieldName)
        {
            if (value == null) return defaultValue;
            string raw = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
            raw = raw.Trim().ToLowerInvariant();
            for (int i = 0; i < validValues.Length; i++)
            {
                if (raw == validValues[i]) return raw;
            }
            throw new ArgumentException($"{fieldName} 参数无效: {value}");
        }

        private static double ParseNonNegativeDouble(object value, double defaultValue, string fieldName)
        {
            if (value == null) return defaultValue;
            if (value is string s && string.IsNullOrWhiteSpace(s)) return defaultValue;
            if (value is bool) throw new ArgumentException($"{fieldName} 参数不能为布尔值");

            double parsed;
            try
            {
                parsed = value is string text
                    ? double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)
                    : Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
            {
                throw new ArgumentException($"{fieldName} 参数无效: {value}", ex);
            }

            if (double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed < 0.0)
            {
                throw new ArgumentException($"{fieldName} 必须为非负数: {value}");
            }
            return parsed;
        }

        private static int ParseNonNegativeInt(object value, int defaultValue, string fieldName)
        {
            double parsed = ParseNonNegativeDouble(value, defaultValue, fieldName);
            double rounded = Math.Round(parsed);
            if (rounded <= 0.0) return 0;
            if (rounded >= int.MaxValue) return int.MaxValue;
            return (int)rounded;
        }

        private static int NormalizeConnectivity(object value, int defaultValue)
        {
            if (value == null) return defaultValue;
            if (value is string s && string.IsNullOrWhiteSpace(s)) return defaultValue;
            if (value is bool) throw new ArgumentException("connectivity 参数不能为布尔值");

            int conn;
            try
            {
                double d = value is string text
                    ? double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)
                    : Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d))
                {
                    throw new ArgumentException($"connectivity 必须为 4 或 8，实际为 {value}");
                }
                conn = (int)d;
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
            {
                throw new ArgumentException($"connectivity 必须为 4 或 8，实际为 {value}", ex);
            }

            if (conn != 4 && conn != 8)
            {
                throw new ArgumentException($"connectivity 必须为 4 或 8，实际为 {value}");
            }
            return conn;
        }

        private static int NormalizeKernelSize(object value, int defaultValue)
        {
            int raw = ParseNonNegativeInt(value, defaultValue, "morph_kernel_size");
            if (raw <= 1) return 1;
            return (raw % 2 == 1) ? raw : (raw + 1);
        }

        private static int NormalizeAdaptiveBlockSize(object value, int defaultValue)
        {
            int raw = ParseNonNegativeInt(value, defaultValue, "adaptive_block_size");
            int clamped = Math.Max(3, Math.Min(501, raw));
            if (clamped % 2 == 1) return clamped;
            return Math.Min(501, clamped + 1);
        }

        private static string ReadCategoryName(object value)
        {
            if (value == null) return "斑点";
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            text = text == null ? string.Empty : text.Trim();
            return string.IsNullOrEmpty(text) ? "斑点" : text;
        }

        private static Mat ConvertToGrayscale(Mat image)
        {
            int channels = image.Channels();
            Mat u8 = null;
            bool disposeU8 = false;
            try
            {
                if (image.Depth() == MatType.CV_8U)
                {
                    u8 = image;
                }
                else if (image.Depth() == MatType.CV_16U)
                {
                    u8 = Convert16UTo8U(image);
                    disposeU8 = true;
                }
                else
                {
                    using (var f32 = new Mat())
                    using (var clippedLow = new Mat())
                    using (var clipped = new Mat())
                    {
                        image.ConvertTo(f32, MatType.CV_32FC(channels));
                        Cv2.Max(f32, Scalar.All(0.0), clippedLow);
                        Cv2.Min(clippedLow, Scalar.All(255.0), clipped);
                        u8 = new Mat();
                        clipped.ConvertTo(u8, MatType.CV_8UC(channels));
                        disposeU8 = true;
                    }
                }

                if (channels == 1)
                {
                    return u8.Clone();
                }

                var gray = new Mat();
                if (channels == 3)
                {
                    // Flow 内部三通道约定为 RGB
                    Cv2.CvtColor(u8, gray, ColorConversionCodes.RGB2GRAY);
                    return gray;
                }
                if (channels == 4)
                {
                    Cv2.CvtColor(u8, gray, ColorConversionCodes.RGBA2GRAY);
                    return gray;
                }

                gray.Dispose();
                throw new ArgumentException($"不支持的图像通道数: {channels}");
            }
            finally
            {
                if (disposeU8 && u8 != null)
                {
                    u8.Dispose();
                }
            }
        }

        private static Mat Convert16UTo8U(Mat src16)
        {
            int rows = src16.Rows;
            int cols = src16.Cols;
            int ch = src16.Channels();
            var dst = new Mat(rows, cols, MatType.CV_8UC(ch));
            Mat srcCont = src16.IsContinuous() ? src16 : src16.Clone();
            try
            {
                int total = rows * cols * ch;
                var buf16 = new short[total];
                var buf8 = new byte[total];
                Marshal.Copy(srcCont.Data, buf16, 0, total);
                for (int i = 0; i < total; i++)
                {
                    ushort val = unchecked((ushort)buf16[i]);
                    buf8[i] = (byte)(val >> 8);
                }
                Marshal.Copy(buf8, 0, dst.Data, total);
                return dst;
            }
            finally
            {
                if (!ReferenceEquals(srcCont, src16))
                {
                    srcCont.Dispose();
                }
            }
        }

        private static Mat BinarizeGrayscale(
            Mat gray,
            string polarity,
            string thresholdMode,
            int thresholdValue,
            int adaptiveBlockSize,
            int adaptiveOffset)
        {
            ThresholdTypes threshFlag = polarity == "bright" ? ThresholdTypes.Binary : ThresholdTypes.BinaryInv;

            if (thresholdMode == "auto")
            {
                if (gray.Empty()) return new Mat(gray.Rows, gray.Cols, MatType.CV_8UC1, Scalar.Black);
                Cv2.MinMaxLoc(gray, out double minVal, out double maxVal);
                if (minVal == maxVal)
                {
                    return new Mat(gray.Rows, gray.Cols, MatType.CV_8UC1, Scalar.Black);
                }
                var binary = new Mat();
                Cv2.Threshold(gray, binary, 0, 255, threshFlag | ThresholdTypes.Otsu);
                return binary;
            }

            if (thresholdMode == "adaptive")
            {
                if (gray.Empty()) return new Mat(gray.Rows, gray.Cols, MatType.CV_8UC1, Scalar.Black);
                Cv2.MinMaxLoc(gray, out double minVal, out double maxVal);
                if (minVal == maxVal)
                {
                    return new Mat(gray.Rows, gray.Cols, MatType.CV_8UC1, Scalar.Black);
                }

                int blockSize = NormalizeAdaptiveBlockSize(adaptiveBlockSize, 101);
                double offset = Math.Max(0, Math.Min(255, adaptiveOffset));
                using (var grayF32 = new Mat())
                using (var localMean = new Mat())
                using (var diff = new Mat())
                {
                    gray.ConvertTo(grayF32, MatType.CV_32FC1);
                    Cv2.BoxFilter(
                        grayF32,
                        localMean,
                        MatType.CV_32FC1,
                        new Size(blockSize, blockSize),
                        new Point(-1, -1),
                        true,
                        BorderTypes.Replicate);

                    if (polarity == "bright")
                    {
                        Cv2.Subtract(grayF32, localMean, diff);
                    }
                    else
                    {
                        Cv2.Subtract(localMean, grayF32, diff);
                    }

                    var binary = new Mat();
                    Cv2.Compare(diff, Scalar.All(offset), binary, CmpType.GT);
                    return binary;
                }
            }

            int clampedThresh = Math.Max(0, Math.Min(255, thresholdValue));
            var manualBinary = new Mat();
            Cv2.Threshold(gray, manualBinary, clampedThresh, 255, threshFlag);
            return manualBinary;
        }

        private static Mat ApplyMorphology(Mat binary, string morphMode, int kernelSize)
        {
            if (morphMode == "none" || kernelSize <= 1)
            {
                return binary.Clone();
            }

            using (Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kernelSize, kernelSize)))
            {
                var dst = new Mat();
                MorphTypes op = morphMode == "open" ? MorphTypes.Open : MorphTypes.Close;
                Cv2.MorphologyEx(binary, dst, op, kernel);
                return dst;
            }
        }

        private static Mat NormalizeBinary(Mat binary)
        {
            var dst = new Mat();
            Cv2.Compare(binary, Scalar.All(0), dst, CmpType.GT);
            return dst;
        }

        private static Mat FillEnclosedHoles(Mat binary, int fgConnectivity)
        {
            int h = binary.Rows;
            int w = binary.Cols;
            int bgConnectivity = fgConnectivity == 8 ? 4 : 8;

            using (var paddedFg = new Mat(h + 2, w + 2, MatType.CV_8UC1, Scalar.Black))
            using (var fgCenter = new Mat(paddedFg, new Rect(1, 1, w, h)))
            using (var paddedBg = new Mat())
            using (var bgLabels = new Mat())
            {
                Cv2.Compare(binary, Scalar.All(0), fgCenter, CmpType.GT);
                Cv2.Compare(paddedFg, Scalar.All(0), paddedBg, CmpType.EQ);
                Cv2.ConnectedComponents(
                    paddedBg,
                    bgLabels,
                    bgConnectivity == 4 ? PixelConnectivity.Connectivity4 : PixelConnectivity.Connectivity8);

                int outsideLabel = bgLabels.At<int>(0, 0);
                using (var bgCenterLabels = new Mat(bgLabels, new Rect(1, 1, w, h)))
                using (var outsideMask = new Mat())
                {
                    // 所有与外边界背景连通标签不同的像素均为前景或封闭内部孔洞
                    Cv2.Compare(bgCenterLabels, Scalar.All(outsideLabel), outsideMask, CmpType.NE);
                    return outsideMask.Clone();
                }
            }
        }
    }
}
