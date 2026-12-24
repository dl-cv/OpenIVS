using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>前景背景统计：将结果选区映射回原图，取原图全部通道像素，图像保持不变。</summary>
    public class ForegroundBackgroundStatistics : BaseModule
    {
        static ForegroundBackgroundStatistics()
        {
            ModuleRegistry.Register("post_process/foreground_background_statistics", typeof(ForegroundBackgroundStatistics));
        }

        public ForegroundBackgroundStatistics(int nodeId, string title = null,
            Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context) { }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            bool mean = ReadOption("mean", true), median = ReadOption("median", false);
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList == null ? new JArray() :
                Context?.OwnsResults == true ? resultList : (JArray)resultList.DeepClone();
            foreach (JToken token in results)
            {
                if (!(token is JObject entry)) throw new ArgumentException("结果必须为对象");
                if (entry.Value<string>("type") != "local") continue;
                JToken detections = entry["sample_results"];
                if (detections == null) detections = entry["sample_results"] = new JArray();
                if (!(detections is JArray samples)) throw new ArgumentException("local.sample_results 必须为数组");
                ModuleImage selected = null;
                foreach (JToken sample in samples)
                {
                    if (!(sample is JObject det)) throw new ArgumentException("sample_results 中的目标必须为对象");
                    JToken extraToken = det["extra_info"];
                    if (extraToken != null && extraToken.Type != JTokenType.Null && !(extraToken is JObject))
                        throw new ArgumentException("extra_info 必须为对象");
                    var extraInfo = extraToken as JObject ?? new JObject();
                    foreach (string name in new[] { "mean", "median" })
                    foreach (string prefix in new[] { "with_", "foreground_", "background_" })
                    {
                        det.Remove(prefix + name);
                        extraInfo.Remove(prefix + name);
                    }
                    double?[] values = null;
                    bool sampled = false;
                    if (mean || median)
                    {
                        // 与先调用 FlowMaskStore.Normalize 再解码的顺序一致，显式数组优先于内存掩码和旧的游程编码。
                        var borrowed = det["mask_array"] == null ? Context?.Masks?.Read(det) : null;
                        using (Mat decoded = borrowed == null ? DecodeMask(det) : null)
                        {
                            var mask = borrowed ?? decoded;
                            if (!mask.Empty())
                            {
                                if (selected == null) selected = SelectImage(images, entry);
                                values = Measure(selected, entry, det, mask, mean, median, out sampled);
                            }
                        }
                    }
                    if (mean) SetStatistic(extraInfo, "mean", sampled, values?[0], values?[1]);
                    if (median) SetStatistic(extraInfo, "median", sampled, values?[2], values?[3]);
                    if (extraInfo.HasValues) det["extra_info"] = extraInfo;
                    else det.Remove("extra_info");
                }
            }
            return new ModuleIO(images, results);
        }

        private bool ReadOption(string key, bool defaultValue)
        {
            if (!Properties.TryGetValue(key, out object value)) return defaultValue;
            if (value is bool boolean) return boolean;
            if (value is JToken token && token.Type == JTokenType.Boolean) return token.Value<bool>();
            throw new ArgumentException(key + " 必须为 bool");
        }

        private static void SetStatistic(JObject det, string name, bool sampled, double? foreground, double? background)
        {
            det["with_" + name] = sampled;
            det["foreground_" + name] = foreground.HasValue ? new JValue(foreground.Value) : JValue.CreateNull();
            det["background_" + name] = background.HasValue ? new JValue(background.Value) : JValue.CreateNull();
        }

        private static Mat DecodeMask(JObject det)
        {
            if (det["mask_array"] != null)
            {
                if (!(det["mask_array"] is JArray rows) || rows.Count == 0 ||
                    !(rows[0] is JArray first) || first.Count == 0 || (long)rows.Count * first.Count > int.MaxValue)
                    return new Mat();
                var bytes = new byte[rows.Count * first.Count];
                for (int y = 0; y < rows.Count; y++)
                {
                    if (!(rows[y] is JArray row) || row.Count != first.Count) return new Mat();
                    for (int x = 0; x < row.Count; x++)
                    {
                        if (row[x].Type != JTokenType.Integer) return new Mat();
                        long value = row[x].Value<long>();
                        if (value < 0 || value > 255) return new Mat();
                        bytes[y * first.Count + x] = (byte)value;
                    }
                }
                var raw = new Mat(rows.Count, first.Count, MatType.CV_8UC1);
                Marshal.Copy(bytes, 0, raw.Data, bytes.Length);
                return raw;
            }
            if (!(det["mask_rle"] is JObject mask) || !(mask["runs"] is JArray runs)) return new Mat();
            if (mask["width"]?.Type != JTokenType.Integer || mask["height"]?.Type != JTokenType.Integer) return new Mat();
            long width = mask.Value<long>("width"), height = mask.Value<long>("height");
            if (width <= 0 || height <= 0 || width > int.MaxValue || height > int.MaxValue || width * height > int.MaxValue)
                return new Mat();
            long total = 0;
            foreach (JToken run in runs)
            {
                if (run.Type != JTokenType.Integer) return new Mat();
                long count = run.Value<long>();
                if (count < 0 || count > width * height - total) return new Mat();
                total += count;
            }
            return total == width * height ? MaskRleUtils.MaskInfoToMat(mask) : new Mat();
        }

        private static int? ReadIndex(JToken token, string name)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type != JTokenType.Integer) throw new ArgumentException(name + " 必须为非负整数");
            long value = token.Value<long>();
            if (value < 0 || value > int.MaxValue) throw new ArgumentException(name + " 必须为非负整数");
            return (int)value;
        }

        private static ModuleImage SelectImage(List<ModuleImage> images, JObject entry)
        {
            long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
            if (eid > 0)
            {
                for (int i = 0; i < images.Count; i++)
                {
                    if (images[i] != null && images[i].ImageId == eid) return images[i];
                }
                ModuleImage targetMatch = null;
                int targetCount = 0;
                for (int i = 0; i < images.Count; i++)
                {
                    if (images[i] != null && images[i].TargetId == eid)
                    {
                        targetMatch = images[i];
                        targetCount++;
                    }
                }
                if (targetCount == 1 && targetMatch != null) return targetMatch;
            }
            int? origin = ReadIndex(entry["origin_index"], "origin_index"), index = ReadIndex(entry["index"], "index");
            var candidates = new List<int>();
            var matching = new List<int>();
            for (int i = 0; i < images.Count; i++)
            {
                ModuleImage wrap = images[i];
                if (wrap == null || (origin.HasValue && wrap.OriginalIndex != origin.Value)) continue;
                candidates.Add(i);
                if (entry["transform"] is JObject transform && wrap.TransformState != null &&
                    JToken.DeepEquals(transform, JObject.FromObject(wrap.TransformState.ToDict()))) matching.Add(i);
            }
            if (origin.HasValue)
            {
                if (index.HasValue && matching.Contains(index.Value)) return images[index.Value];
                if (matching.Count == 1) return images[matching[0]];
            }
            if (index.HasValue && candidates.Contains(index.Value)) return images[index.Value];
            if (candidates.Count == 1 && (origin.HasValue || !index.HasValue)) return images[candidates[0]];
            throw new ArgumentException("无法确定结果所属图像，请提供有效 index、origin_index 与 transform");
        }

        private static double[] Matrix(TransformationState state)
        {
            double[] matrix = state?.AffineMatrix2x3 ?? new double[] { 1, 0, 0, 0, 1, 0 };
            if (matrix.Length != 6) throw new ArgumentException("transform.affine_2x3 必须含 6 个数值");
            foreach (double value in matrix)
                if (!Finite(value)) throw new ArgumentException("transform.affine_2x3 必须为有限数值");
            double determinant = matrix[0] * matrix[4] - matrix[1] * matrix[3];
            if (!Finite(determinant)) throw new ArgumentException("transform.affine_2x3 行列式超出有限数值范围");
            TransformationState.Inverse2x3(matrix);
            return matrix;
        }

        private static TransformationState ReadSource(JObject entry, int originalWidth, int originalHeight)
        {
            if (entry["transform"] == null || entry["transform"].Type == JTokenType.Null)
                return new TransformationState(originalWidth, originalHeight);
            if (!(entry["transform"] is JObject transform)) throw new ArgumentException("transform 必须为对象");
            int? width = ReadIndex(transform["original_width"], "transform.original_width");
            int? height = ReadIndex(transform["original_height"], "transform.original_height");
            if (width != originalWidth || height != originalHeight) throw new ArgumentException("结果与图像的原图尺寸不一致");
            double[] affine = null;
            if (transform["affine_2x3"] != null)
            {
                if (!(transform["affine_2x3"] is JArray array) || array.Count != 6)
                    throw new ArgumentException("transform.affine_2x3 必须含 6 个数值");
                affine = new double[6];
                for (int i = 0; i < 6; i++)
                {
                    if (array[i].Type != JTokenType.Integer && array[i].Type != JTokenType.Float)
                        throw new ArgumentException("transform.affine_2x3 必须为数值数组");
                    affine[i] = array[i].Value<double>();
                }
            }
            int[] output = null;
            if (transform["output_size"] != null)
            {
                if (!(transform["output_size"] is JArray size) || size.Count != 2)
                    throw new ArgumentException("transform.output_size 必须含 2 个正整数");
                int? w = ReadIndex(size[0], "transform.output_size"), h = ReadIndex(size[1], "transform.output_size");
                if (!w.HasValue || !h.HasValue || w <= 0 || h <= 0) throw new ArgumentException("transform.output_size 必须含 2 个正整数");
                output = new[] { w.Value, h.Value };
            }
            return new TransformationState(originalWidth, originalHeight, affine2x3: affine, outputSize: output);
        }

        private static unsafe double?[] Measure(ModuleImage wrap, JObject entry, JObject det, Mat mask,
            bool mean, bool median, out bool sampled)
        {
            sampled = false;
            Mat image = wrap.OriginalImage;
            if (image == null || image.Empty()) throw new ArgumentException("统计需要有效原图");
            TransformationState current = wrap.TransformState ?? new TransformationState(image.Width, image.Height);
            if (current.OriginalWidth != image.Width || current.OriginalHeight != image.Height)
                throw new ArgumentException("原图尺寸与 transform 不一致");
            Matrix(current);
            if (current.OutputSize != null && (current.OutputSize.Length != 2 || current.OutputSize[0] <= 0 || current.OutputSize[1] <= 0))
                throw new ArgumentException("transform.output_size 必须含 2 个正整数");
            TransformationState source = ReadSource(entry, image.Width, image.Height);
            // 选区来自结果坐标；仅逆变换回原图，不采样前置处理或插值后的图像。
            double[] mapping = TransformationState.Inverse2x3(Matrix(source));
            foreach (double value in mapping)
                if (!Finite(value)) throw new ArgumentException("统计坐标转换超出有限数值范围");
            int[] sourceSize = source.OutputSize ?? new[] { image.Width, image.Height };
            if (!(det["bbox"] is JArray bbox) || (bbox.Count != 4 && bbox.Count != 5))
                throw new ArgumentException("bbox 必须为 XYWH 或含弧度角的旋转框");
            var box = new double[bbox.Count];
            for (int i = 0; i < box.Length; i++)
            {
                if (bbox[i].Type != JTokenType.Float && bbox[i].Type != JTokenType.Integer)
                    throw new ArgumentException("bbox 必须为数值数组");
                box[i] = bbox[i].Value<double>();
                if (!Finite(box[i])) throw new ArgumentException("bbox 必须为有限数值");
            }
            if (box[2] <= 0 || box[3] <= 0) return null;
            bool hasRotation = box.Length == 5;
            double left = box[0], top = box[1], right = box[0] + box[2], bottom = box[1] + box[3];
            double cos = 1, sin = 0;
            if (hasRotation)
            {
                cos = Cardinal(Math.Cos(box[4])); sin = Cardinal(Math.Sin(box[4]));
                double halfWidth = Math.Abs(cos) * box[2] / 2 + Math.Abs(sin) * box[3] / 2;
                double halfHeight = Math.Abs(sin) * box[2] / 2 + Math.Abs(cos) * box[3] / 2;
                left = box[0] - halfWidth; right = box[0] + halfWidth;
                top = box[1] - halfHeight; bottom = box[1] + halfHeight;
            }
            // 旋转选区的最大整数坐标仍可能在框内；候选范围多包含一个像素，不改变 mask 缩放范围。
            double candidateRight = hasRotation ? Math.Floor(right) + 1 : Math.Ceiling(right);
            double candidateBottom = hasRotation ? Math.Floor(bottom) + 1 : Math.Ceiling(bottom);
            left = Math.Floor(left); top = Math.Floor(top); right = Math.Ceiling(right); bottom = Math.Ceiling(bottom);
            if (!Finite(left) || !Finite(top) || !Finite(right) || !Finite(bottom)) throw new ArgumentException("bbox 尺寸超出数值范围");
            int x1 = Clip(left, sourceSize[0]), y1 = Clip(top, sourceSize[1]);
            int x2 = Clip(candidateRight, sourceSize[0]), y2 = Clip(candidateBottom, sourceSize[1]);
            if (x2 <= x1 || y2 <= y1) return null;
            // 整数平移和仿射变换共用原图边界，裁剪偏移已包含在逆矩阵中。
            int width = x2 - x1, height = y2 - y1;
            bool direct = !hasRotation && mapping[0] == 1 && mapping[1] == 0 && mapping[3] == 0 && mapping[4] == 1
                && mapping[2] == Math.Floor(mapping[2]) && mapping[5] == Math.Floor(mapping[5]);
            mapping[2] += mapping[0] * x1 + mapping[1] * y1;
            mapping[5] += mapping[3] * x1 + mapping[4] * y1;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (double y in new[] { -0.5, height - 0.5 })
                foreach (double x in new[] { -0.5, width - 0.5 })
                {
                    double dx = mapping[0] * x + mapping[1] * y + mapping[2];
                    double dy = mapping[3] * x + mapping[4] * y + mapping[5];
                    minX = Math.Min(minX, dx); maxX = Math.Max(maxX, dx);
                    minY = Math.Min(minY, dy); maxY = Math.Max(maxY, dy);
                }
            int dx1 = Clip(Math.Floor(minX + 0.5), image.Width), dy1 = Clip(Math.Floor(minY + 0.5), image.Height);
            int dx2 = Clip(Math.Ceiling(maxX + 0.5), image.Width), dy2 = Clip(Math.Ceiling(maxY + 0.5), image.Height);
            if (dx2 <= dx1 || dy2 <= dy1) return null;
            mapping[2] -= dx1; mapping[5] -= dy1;
            var target = new Rect(dx1, dy1, dx2 - dx1, dy2 - dy1);
            int maskWidth = mask.Width, maskHeight = mask.Height;
            bool fullMask = maskWidth == sourceSize[0] && maskHeight == sourceSize[1];
            if (direct)
            {
                x1 -= (int)mapping[2];
                y1 -= (int)mapping[5];
                width = target.Width;
                height = target.Height;
                if (fullMask || (right - left == maskWidth && bottom - top == maskHeight))
                {
                    int mx = fullMask ? x1 : (int)(x1 - left), my = fullMask ? y1 : (int)(y1 - top);
                    using (var roi = new Mat(image, target))
                    using (var raw = new Mat(mask, new Rect(mx, my, width, height)))
                        return MeasurePixels(roi, raw, true, mean, median, out sampled);
                }
            }

            // 按完整框计算最近邻索引，裁剪只移动采样起点。
            if (!fullMask && (right <= left || bottom <= top)) return null;
            double scaleX = 1.0 / ((right - left) / maskWidth), scaleY = 1.0 / ((bottom - top) / maskHeight);
            var columns = new int[width];
            for (int x = 0; x < width; x++)
                columns[x] = fullMask ? x1 + x : Clip(Math.Floor((x1 + x - left) * scaleX), maskWidth - 1);

            // 0 表示域外，1 表示背景，255 表示前景。最近邻变换一次即可保留三种状态。
            using (var labels = new Mat(height, width, MatType.CV_8UC1))
            using (var roi = new Mat(image, target))
            {
                for (int y = 0; y < height; y++)
                {
                    int my = fullMask ? y1 + y : Clip(Math.Floor((y1 + y - top) * scaleY), maskHeight - 1);
                    byte* maskRow = (byte*)mask.Ptr(my);
                    byte* row = (byte*)labels.Ptr(y);
                    double dy = y1 + y - box[1];
                    for (int x = 0; x < width; x++)
                    {
                        if (hasRotation)
                        {
                            double dx = x1 + x - box[0];
                            double u = dx * cos + dy * sin, v = -dx * sin + dy * cos;
                            if (u < -box[2] / 2 || u >= box[2] / 2 || v < -box[3] / 2 || v >= box[3] / 2)
                            {
                                row[x] = 0;
                                continue;
                            }
                        }
                        row[x] = maskRow[columns[x]] > 127 ? (byte)255 : (byte)1;
                    }
                }
                if (direct) return MeasurePixels(roi, labels, true, mean, median, out sampled);
                using (var matrix = new Mat(2, 3, MatType.CV_64FC1))
                using (var warped = new Mat())
                {
                    for (int i = 0; i < 6; i++) matrix.Set(i / 3, i % 3, mapping[i]);
                    Cv2.WarpAffine(labels, warped, matrix, roi.Size(), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.Black);
                    return MeasurePixels(roi, warped, false, mean, median, out sampled);
                }
            }
        }

        private static unsafe double?[] MeasurePixels(Mat roi, Mat labels, bool direct, bool mean, bool median, out bool sampled)
        {
            if (roi.Depth() == MatType.CV_8U)
                return MeasureBytes(roi, labels, direct, mean, median, out sampled);

            int width = roi.Width, height = roi.Height, channels = roi.Channels();
            var counts = new long[2];
            var scales = new double[2];
            var sums = new double[2];
            var values = median ? new[] { new List<double>(), new List<double>() } : null;
            using (var pixels = new Mat())
            {
                roi.ConvertTo(pixels, MatType.CV_64F);
                // 第一遍检查采样值并求缩放因子，第二遍按原顺序累加，避免有限大数溢出。
                for (int pass = 0; pass < (mean ? 2 : 1); pass++)
                for (int y = 0; y < height; y++)
                {
                    byte* row = (byte*)labels.Ptr(y);
                    double* p = (double*)pixels.Ptr(y);
                    for (int x = 0; x < width; x++, p += channels)
                    {
                        if (!direct && row[x] == 0) continue;
                        int group = row[x] > 127 ? 0 : 1;
                        if (pass == 0)
                        {
                            counts[group] += channels;
                            for (int c = 0; c < channels; c++)
                            {
                                double value = p[c];
                                if (!Finite(value)) throw new ArgumentException("统计区域图像包含非有限数值");
                                if (mean) scales[group] = Math.Max(scales[group], Math.Abs(value));
                                if (median) values[group].Add(value);
                            }
                        }
                        else if (scales[group] > 0)
                        {
                            for (int c = 0; c < channels; c++) sums[group] += p[c] / scales[group];
                        }
                    }
                }
            }
            sampled = counts[0] + counts[1] > 0;
            var statistics = new double?[4];
            for (int group = 0; group < 2; group++)
            {
                if (counts[group] == 0) continue;
                if (mean) statistics[group] = Math.Max(-1, Math.Min(1, sums[group] / counts[group])) * scales[group];
                if (median)
                {
                    values[group].Sort();
                    int middle = values[group].Count / 2;
                    statistics[2 + group] = values[group][middle];
                    if (values[group].Count % 2 == 0)
                    {
                        double leftValue = values[group][middle - 1], rightValue = values[group][middle];
                        double scale = Math.Max(Math.Abs(leftValue), Math.Abs(rightValue));
                        statistics[2 + group] = scale == 0 ? 0 : (leftValue / scale + rightValue / scale) / 2 * scale;
                    }
                }
                if ((mean && !Finite(statistics[group].Value)) || (median && !Finite(statistics[2 + group].Value)))
                    throw new ArgumentException("统计结果超出有限数值范围");
            }
            return statistics;
        }

        private static unsafe double?[] MeasureBytes(Mat roi, Mat labels, bool direct, bool mean, bool median, out bool sampled)
        {
            int width = roi.Width, height = roi.Height, channels = roi.Channels();
            byte* labelBase = (byte*)labels.Data;
            byte* imageBase = (byte*)roi.Data;
            long labelStep = labels.Step(), imageStep = roi.Step();
            long* bins = stackalloc long[512];
            for (int i = 0; i < 512; i++) bins[i] = 0;
            for (int y = 0; y < height; y++)
            {
                byte* row = labelBase + y * labelStep;
                byte* p = imageBase + y * imageStep;
                for (int x = 0; x < width; x++, p += channels)
                {
                    if (!direct && row[x] == 0) continue;
                    long* hist = row[x] > 127 ? bins : bins + 256;
                    if (channels == 3)
                    {
                        hist[p[0]]++;
                        hist[p[1]]++;
                        hist[p[2]]++;
                    }
                    else
                    {
                        for (int c = 0; c < channels; c++) hist[p[c]]++;
                    }
                }
            }
            sampled = false;
            var statistics = new double?[4];
            for (int group = 0; group < 2; group++)
            {
                long* hist = bins + group * 256;
                long count = 0, sum = 0;
                for (int i = 0; i < 256; i++)
                {
                    count += hist[i];
                    sum += i * hist[i];
                }
                if (count == 0) continue;
                sampled = true;
                if (mean) statistics[group] = (double)sum / count;
                if (median)
                {
                    long cumulative = 0;
                    int i = 0;
                    while (cumulative + hist[i] <= (count - 1) / 2) cumulative += hist[i++];
                    int lower = i;
                    while (cumulative + hist[i] <= count / 2) cumulative += hist[i++];
                    statistics[2 + group] = (lower + i) * 0.5;
                }
            }
            return statistics;
        }

        private static double Cardinal(double value) => Math.Abs(value) < 1e-12 ? 0 :
            Math.Abs(Math.Abs(value) - 1) < 1e-12 ? Math.Sign(value) : value;
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static int Clip(double value, int limit) => (int)Math.Max(0, Math.Min(limit, value));
    }
}
