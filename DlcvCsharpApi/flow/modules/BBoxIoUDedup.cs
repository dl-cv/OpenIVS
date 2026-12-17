using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 模块名称：BBox 重叠去重
    /// 对齐 Python: post_process/bbox_iou_dedup
    /// - 仅处理 type == "local" 的条目
    /// - 支持普通框 bbox=[x,y,w,h]（内部转为 xyxy）、5 元素旋转框 [cx,cy,w,h,angle_rad]、
    ///   带 with_angle/angle 的 4 元素旋转框及字典 {cx,cy,w,h,angle/theta}，按分组与保留策略（keep_strategy）排序去重
    /// - keep_strategy 支持 large_area（默认，面积大优先）/ small_area（面积小优先）/ high_confidence（置信度高优先）
    /// - metric 支持 iou / ios；per_category 控制是否按类别分别去重
    /// - cross_model 默认 true：跨不同模型分支按原图指纹分组，并将框几何映射到原图坐标比较；false 时按 index/origin_index/transform 严格分组
    /// </summary>
    public class BBoxIoUDedup : BaseModule
    {
        private sealed class BoxGeometry
        {
            public bool IsRotated;
            public double[] Xyxy;
            public Point2f[] Polygon;
            public double[] Aabb;
            public double Area;
        }

        private sealed class Candidate
        {
            public int EntryIndex;
            public int DetIndex;
            public bool IsRotated;
            public double[] Xyxy;
            public Point2f[] Polygon;
            public double[] Aabb;
            public double Area;
            public bool HasScore;
            public double Score;
        }

        static BBoxIoUDedup()
        {
            ModuleRegistry.Register("post_process/bbox_iou_dedup", typeof(BBoxIoUDedup));
            ModuleRegistry.Register("features/bbox_iou_dedup", typeof(BBoxIoUDedup));
        }

        public BBoxIoUDedup(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            string metric = NormalizeMetric(GetPropertyString("metric", "iou"));
            double threshold = Clamp01(GetPropertyDouble("iou_threshold", 0.2));
            string keepStrategy = NormalizeKeepStrategy(GetPropertyString("keep_strategy", "large_area"));
            bool perCategory = GetPropertyBool("per_category", true);
            bool crossModel = GetPropertyBool("cross_model", true);
            var imageGroups = crossModel ? BuildImageGroupsByIndex(images) : new Dictionary<int, string>();
            string singleImageGroup = null;
            if (imageGroups.Count > 0)
            {
                var uniqueGroups = new List<string>();
                foreach (string group in imageGroups.Values)
                {
                    if (!uniqueGroups.Contains(group)) uniqueGroups.Add(group);
                }
                if (uniqueGroups.Count == 1) singleImageGroup = uniqueGroups[0];
            }

            var keepFlags = new Dictionary<int, List<bool>>();
            var grouped = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);

            for (int entryIdx = 0; entryIdx < results.Count; entryIdx++)
            {
                var entry = results[entryIdx] as JObject;
                if (entry == null) continue;
                if (!string.Equals(entry.Value<string>("type"), "local", StringComparison.OrdinalIgnoreCase)) continue;

                var dets = entry["sample_results"] as JArray;
                if (dets == null) continue;

                var flags = new List<bool>(dets.Count);
                for (int i = 0; i < dets.Count; i++) flags.Add(true);
                keepFlags[entryIdx] = flags;

                int idx = SafeInt(entry["index"], -1);
                int originIdx = SafeInt(entry["origin_index"], idx);
                string transformSig = TransformGroupKey(entry["transform"]);
                string entryGroupKey = crossModel
                    ? BuildCrossModelGroupKey(entry, imageGroups, singleImageGroup)
                    : BuildStrictGroupKey(idx, originIdx, transformSig);

                for (int detIdx = 0; detIdx < dets.Count; detIdx++)
                {
                    var det = dets[detIdx] as JObject;
                    if (det == null) continue;

                    if (!TryExtractBoxGeometry(det, out BoxGeometry geom)) continue;
                    if (crossModel)
                    {
                        geom = TransformGeometryToGlobal(geom, entry["transform"]);
                    }

                    double area = geom.Area;
                    if (area <= 0.0 || double.IsNaN(area) || double.IsInfinity(area)) continue;

                    string groupKey;
                    if (perCategory)
                    {
                        string catId = SerializeTokenCompact(det["category_id"]);
                        string catName = SerializeTokenCompact(det["category_name"]);
                        groupKey = string.Format("{0}|{1}|{2}", entryGroupKey, catId, catName);
                    }
                    else
                    {
                        groupKey = entryGroupKey + "|__all__";
                    }

                    if (!grouped.TryGetValue(groupKey, out List<Candidate> list))
                    {
                        list = new List<Candidate>();
                        grouped[groupKey] = list;
                    }
                    bool hasScore = TryExtractScore(det, out double score);
                    list.Add(new Candidate
                    {
                        EntryIndex = entryIdx,
                        DetIndex = detIdx,
                        IsRotated = geom.IsRotated,
                        Xyxy = geom.Xyxy,
                        Polygon = geom.Polygon,
                        Aabb = geom.Aabb,
                        Area = area,
                        HasScore = hasScore,
                        Score = score
                    });
                }
            }

            int removedCount = 0;
            foreach (var kv in grouped)
            {
                var items = kv.Value;
                items.Sort((a, b) =>
                {
                    int cmpPrimary;
                    if (keepStrategy == "small_area")
                    {
                        cmpPrimary = a.Area.CompareTo(b.Area);
                    }
                    else if (keepStrategy == "high_confidence")
                    {
                        cmpPrimary = b.HasScore.CompareTo(a.HasScore);
                        if (cmpPrimary == 0 && a.HasScore)
                        {
                            cmpPrimary = b.Score.CompareTo(a.Score);
                        }
                    }
                    else
                    {
                        cmpPrimary = b.Area.CompareTo(a.Area);
                    }
                    if (cmpPrimary != 0) return cmpPrimary;
                    int cmpEntry = a.EntryIndex.CompareTo(b.EntryIndex);
                    if (cmpEntry != 0) return cmpEntry;
                    return a.DetIndex.CompareTo(b.DetIndex);
                });

                var keptItems = new List<Candidate>(items.Count);
                if (items.Count < 64)
                {
                    foreach (var item in items)
                    {
                        bool shouldDrop = false;
                        for (int i = 0; i < keptItems.Count; i++)
                        {
                            if (IsCandidateOverlapExceeded(item, keptItems[i], threshold, metric))
                            {
                                shouldDrop = true;
                                break;
                            }
                        }

                        if (shouldDrop)
                        {
                            if (keepFlags.TryGetValue(item.EntryIndex, out List<bool> flags) &&
                                item.DetIndex >= 0 &&
                                item.DetIndex < flags.Count)
                            {
                                flags[item.DetIndex] = false;
                            }
                            removedCount++;
                            continue;
                        }

                        keptItems.Add(item);
                    }
                }
                else
                {
                    double sumW = 0.0;
                    double sumH = 0.0;
                    for (int i = 0; i < items.Count; i++)
                    {
                        var aabb = items[i].Aabb;
                        sumW += Math.Max(1.0, aabb[2] - aabb[0]);
                        sumH += Math.Max(1.0, aabb[3] - aabb[1]);
                    }
                    double cellSize = Math.Max(32.0, Math.Max(sumW / items.Count, sumH / items.Count) * 1.5);
                    double invCell = 1.0 / cellSize;

                    var grid = new Dictionary<long, List<int>>(items.Count * 2);
                    var largeKept = new List<int>();
                    var seenStamp = new int[items.Count];
                    int stamp = 0;

                    for (int ii = 0; ii < items.Count; ii++)
                    {
                        var item = items[ii];
                        stamp++;
                        bool shouldDrop = false;

                        for (int li = 0; li < largeKept.Count; li++)
                        {
                            int kIdx = largeKept[li];
                            seenStamp[kIdx] = stamp;
                            if (IsCandidateOverlapExceeded(item, keptItems[kIdx], threshold, metric))
                            {
                                shouldDrop = true;
                                break;
                            }
                        }

                        int gx0 = (int)Math.Floor(item.Aabb[0] * invCell);
                        int gy0 = (int)Math.Floor(item.Aabb[1] * invCell);
                        int gx1 = (int)Math.Floor(item.Aabb[2] * invCell);
                        int gy1 = (int)Math.Floor(item.Aabb[3] * invCell);
                        long cellCount = (long)(gx1 - gx0 + 1) * (gy1 - gy0 + 1);

                        if (!shouldDrop)
                        {
                            if (cellCount > 64)
                            {
                                for (int kIdx = 0; kIdx < keptItems.Count; kIdx++)
                                {
                                    if (seenStamp[kIdx] == stamp) continue;
                                    if (IsCandidateOverlapExceeded(item, keptItems[kIdx], threshold, metric))
                                    {
                                        shouldDrop = true;
                                        break;
                                    }
                                }
                            }
                            else
                            {
                                for (int gy = gy0; gy <= gy1 && !shouldDrop; gy++)
                                {
                                    for (int gx = gx0; gx <= gx1; gx++)
                                    {
                                        long key = ((long)gx << 32) | (uint)gy;
                                        if (!grid.TryGetValue(key, out List<int> bucket)) continue;
                                        for (int bi = 0; bi < bucket.Count; bi++)
                                        {
                                            int kIdx = bucket[bi];
                                            if (seenStamp[kIdx] == stamp) continue;
                                            seenStamp[kIdx] = stamp;
                                            if (IsCandidateOverlapExceeded(item, keptItems[kIdx], threshold, metric))
                                            {
                                                shouldDrop = true;
                                                break;
                                            }
                                        }
                                        if (shouldDrop) break;
                                    }
                                }
                            }
                        }

                        if (shouldDrop)
                        {
                            if (keepFlags.TryGetValue(item.EntryIndex, out List<bool> flags) &&
                                item.DetIndex >= 0 &&
                                item.DetIndex < flags.Count)
                            {
                                flags[item.DetIndex] = false;
                            }
                            removedCount++;
                            continue;
                        }

                        int newKIdx = keptItems.Count;
                        keptItems.Add(item);
                        if (cellCount > 64)
                        {
                            largeKept.Add(newKIdx);
                        }
                        else
                        {
                            for (int gy = gy0; gy <= gy1; gy++)
                            {
                                for (int gx = gx0; gx <= gx1; gx++)
                                {
                                    long key = ((long)gx << 32) | (uint)gy;
                                    if (!grid.TryGetValue(key, out List<int> bucket))
                                    {
                                        bucket = new List<int>(4);
                                        grid[key] = bucket;
                                    }
                                    bucket.Add(newKIdx);
                                }
                            }
                        }
                    }
                }
            }

            int keptCount = 0;
            var outResults = new JArray();
            for (int entryIdx = 0; entryIdx < results.Count; entryIdx++)
            {
                var entry = results[entryIdx] as JObject;
                if (entry == null || !string.Equals(entry.Value<string>("type"), "local", StringComparison.OrdinalIgnoreCase))
                {
                    outResults.Add(results[entryIdx]);
                    continue;
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null)
                {
                    outResults.Add(entry);
                    continue;
                }

                if (!keepFlags.TryGetValue(entryIdx, out List<bool> flags) || flags == null)
                {
                    keptCount += dets.Count;
                    outResults.Add(entry);
                    continue;
                }

                var newDets = new JArray();
                for (int detIdx = 0; detIdx < dets.Count; detIdx++)
                {
                    if (detIdx < flags.Count && flags[detIdx])
                    {
                        newDets.Add(dets[detIdx]);
                    }
                }
                keptCount += newDets.Count;

                if (newDets.Count == dets.Count)
                {
                    outResults.Add(entry);
                    continue;
                }

                var newEntry = new JObject();
                foreach (var prop in entry.Properties())
                {
                    if (string.Equals(prop.Name, "sample_results", StringComparison.Ordinal)) continue;
                    newEntry[prop.Name] = prop.Value.DeepClone();
                }
                newEntry["sample_results"] = newDets;
                outResults.Add(newEntry);
            }

            ScalarOutputsByName["kept_count"] = keptCount;
            ScalarOutputsByName["removed_count"] = removedCount;

            return new ModuleIO(images, outResults);
        }

        private string GetPropertyString(string key, string defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                string s = v.ToString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            return defaultValue;
        }

        private static Dictionary<int, string> BuildImageGroupsByIndex(List<ModuleImage> images)
        {
            var groups = new Dictionary<int, string>();
            if (images == null) return groups;

            var byMatPtr = new Dictionary<IntPtr, string>();
            for (int i = 0; i < images.Count; i++)
            {
                var img = images[i];
                if (img == null) continue;
                Mat mat = img.OriginalImage;
                if (mat == null || mat.Empty()) mat = img.ImageObject;
                if (mat == null || mat.Empty()) continue;

                IntPtr ptr = mat.CvPtr;
                if (!byMatPtr.TryGetValue(ptr, out string fingerprint))
                {
                    fingerprint = ImageFingerprint(img);
                    if (!string.IsNullOrEmpty(fingerprint))
                    {
                        byMatPtr[ptr] = fingerprint;
                    }
                }
                if (!string.IsNullOrEmpty(fingerprint))
                {
                    groups[i] = fingerprint;
                }
            }
            return groups;
        }

        private static string BuildCrossModelGroupKey(JObject entry, Dictionary<int, string> imageGroups, string singleImageGroup)
        {
            int idx = SafeInt(entry["index"], -1);
            int originIdx = SafeInt(entry["origin_index"], idx);

            string group;
            if (imageGroups != null)
            {
                if (imageGroups.TryGetValue(originIdx, out group)) return "image|" + group;
                if (imageGroups.TryGetValue(idx, out group)) return "image|" + group;
            }

            if (!string.IsNullOrEmpty(singleImageGroup)) return "image|" + singleImageGroup;
            string transformSig = TransformGroupKey(entry["transform"]);
            return BuildStrictGroupKey(idx, originIdx, transformSig);
        }

        private static string BuildStrictGroupKey(int idx, int originIdx, string transformSig)
        {
            return string.Format("{0}|{1}|{2}", idx, originIdx, transformSig);
        }

        private static string ImageFingerprint(ModuleImage image)
        {
            try
            {
                if (image == null) return null;
                Mat mat = image.OriginalImage;
                if (mat == null || mat.Empty()) mat = image.ImageObject;
                if (mat == null || mat.Empty()) return null;

                using (var md5 = MD5.Create())
                {
                    string header = string.Format(
                        "{0}x{1}x{2}:{3}",
                        mat.Rows,
                        mat.Cols,
                        mat.Channels(),
                        mat.Type());
                    AppendBytes(md5, Encoding.UTF8.GetBytes(header));

                    const int patchHeight = 8;
                    const int patchWidth = 8;
                    var coords = new[]
                    {
                        Tuple.Create(0, 0),
                        Tuple.Create(0, Math.Max(0, mat.Cols - patchWidth)),
                        Tuple.Create(Math.Max(0, mat.Rows - patchHeight), 0),
                        Tuple.Create(Math.Max(0, mat.Rows - patchHeight), Math.Max(0, mat.Cols - patchWidth)),
                        Tuple.Create(Math.Max(0, mat.Rows / 2 - patchHeight / 2), Math.Max(0, mat.Cols / 2 - patchWidth / 2))
                    };

                    foreach (var coord in coords)
                    {
                        int yy = coord.Item1;
                        int xx = coord.Item2;
                        int width = Math.Min(patchWidth, mat.Cols - xx);
                        int height = Math.Min(patchHeight, mat.Rows - yy);
                        if (width <= 0 || height <= 0) continue;

                        using (var patch = new Mat(mat, new Rect(xx, yy, width, height)))
                        using (var contiguous = patch.Clone())
                        {
                            long byteCountLong = contiguous.Total() * contiguous.ElemSize();
                            if (byteCountLong <= 0 || byteCountLong > int.MaxValue) continue;
                            var bytes = new byte[(int)byteCountLong];
                            Marshal.Copy(contiguous.Data, bytes, 0, bytes.Length);
                            AppendBytes(md5, bytes);
                        }
                    }

                    md5.TransformFinalBlock(new byte[0], 0, 0);
                    return BitConverter.ToString(md5.Hash).Replace("-", "").ToLowerInvariant();
                }
            }
            catch
            {
                return null;
            }
        }

        private static void AppendBytes(HashAlgorithm hash, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return;
            hash.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        private double GetPropertyDouble(string key, double defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                try { return Convert.ToDouble(v); } catch { }
            }
            return defaultValue;
        }

        private bool GetPropertyBool(string key, bool defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b) return b;
                string s = v.ToString();
                if (bool.TryParse(s, out bool pb)) return pb;
                if (int.TryParse(s, out int pi)) return pi != 0;
                s = (s ?? string.Empty).Trim().ToLowerInvariant();
                if (s == "yes" || s == "y" || s == "on") return true;
                if (s == "no" || s == "n" || s == "off") return false;
            }
            return defaultValue;
        }

        private static int SafeInt(JToken token, int defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try { return token.Value<int>(); } catch { return defaultValue; }
        }

        private static double SafeDouble(JToken token, double defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try { return token.Value<double>(); } catch { return defaultValue; }
        }

        private static string SerializeTokenCompact(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "null";
            try { return token.ToString(Newtonsoft.Json.Formatting.None); } catch { return token.ToString(); }
        }

        private static string TransformGroupKey(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "__global__";
            if (IsIdentityTransform(token as JObject)) return "__global__";
            return SerializeTokenCompact(token);
        }

        private static bool IsIdentityTransform(JObject transform)
        {
            if (transform == null) return false;

            bool hasOriginalSize = TryReadOriginalSize(transform, out int originalW, out int originalH);
            bool hasCrop = TryReadCropBox(transform, out int cropX, out int cropY, out int cropW, out int cropH);
            bool hasOutput = TryReadOutputSize(transform, out int outputW, out int outputH);
            bool hasAffine = TryReadAffine(transform, out double[] affine);

            if (!hasCrop && !hasAffine)
            {
                return hasOriginalSize;
            }

            if (hasCrop)
            {
                if (cropX != 0 || cropY != 0) return false;
                if (hasOutput && (outputW != cropW || outputH != cropH)) return false;
                if (hasOriginalSize && (cropW != originalW || cropH != originalH)) return false;
            }
            else if (hasOutput && hasOriginalSize && (outputW != originalW || outputH != originalH))
            {
                return false;
            }

            if (hasAffine && !IsIdentityAffine(affine)) return false;
            return hasAffine || hasCrop;
        }

        private static bool TryReadOriginalSize(JObject transform, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (transform == null) return false;

            var originalSize = transform["original_size"] as JArray;
            if (originalSize != null && originalSize.Count >= 2)
            {
                width = SafeInt(originalSize[0], 0);
                height = SafeInt(originalSize[1], 0);
                return width > 0 && height > 0;
            }

            width = SafeInt(transform["original_width"], 0);
            height = SafeInt(transform["original_height"], 0);
            return width > 0 && height > 0;
        }

        private static bool TryReadCropBox(JObject transform, out int x, out int y, out int width, out int height)
        {
            x = 0;
            y = 0;
            width = 0;
            height = 0;
            var crop = transform?["crop_box"] as JArray;
            if (crop == null || crop.Count < 4) return false;
            x = SafeInt(crop[0], 0);
            y = SafeInt(crop[1], 0);
            width = SafeInt(crop[2], 0);
            height = SafeInt(crop[3], 0);
            return width > 0 && height > 0;
        }

        private static bool TryReadOutputSize(JObject transform, out int width, out int height)
        {
            width = 0;
            height = 0;
            var output = transform?["output_size"] as JArray;
            if (output == null || output.Count < 2) return false;
            width = SafeInt(output[0], 0);
            height = SafeInt(output[1], 0);
            return width > 0 && height > 0;
        }

        private static bool TryReadAffine(JObject transform, out double[] affine)
        {
            affine = null;
            var flat = transform?["affine_2x3"] as JArray;
            if (flat != null && flat.Count >= 6)
            {
                affine = new[]
                {
                    SafeDouble(flat[0], 0.0),
                    SafeDouble(flat[1], 0.0),
                    SafeDouble(flat[2], 0.0),
                    SafeDouble(flat[3], 0.0),
                    SafeDouble(flat[4], 0.0),
                    SafeDouble(flat[5], 0.0)
                };
                return true;
            }

            var matrix = transform?["affine_matrix"] as JArray;
            if (matrix == null || matrix.Count < 2) return false;
            var row0 = matrix[0] as JArray;
            var row1 = matrix[1] as JArray;
            if (row0 == null || row1 == null || row0.Count < 3 || row1.Count < 3) return false;

            affine = new[]
            {
                SafeDouble(row0[0], 0.0),
                SafeDouble(row0[1], 0.0),
                SafeDouble(row0[2], 0.0),
                SafeDouble(row1[0], 0.0),
                SafeDouble(row1[1], 0.0),
                SafeDouble(row1[2], 0.0)
            };
            return true;
        }

        private static bool IsIdentityAffine(double[] affine)
        {
            if (affine == null || affine.Length < 6) return false;
            const double eps = 1e-6;
            return Math.Abs(affine[0] - 1.0) < eps
                && Math.Abs(affine[1]) < eps
                && Math.Abs(affine[2]) < eps
                && Math.Abs(affine[3]) < eps
                && Math.Abs(affine[4] - 1.0) < eps
                && Math.Abs(affine[5]) < eps;
        }

        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        private static bool TryReadFiniteDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return false;
            try
            {
                value = token.Value<double>();
                return IsFinite(value);
            }
            catch
            {
                return false;
            }
        }

        private static Point2f[] EnsureClockwise(Point2f[] pts)
        {
            if (pts == null || pts.Length != 4) return pts;
            double signedArea2 = 0.0;
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                signedArea2 += (double)pts[i].X * pts[j].Y - (double)pts[j].X * pts[i].Y;
            }
            if (signedArea2 < 0.0)
            {
                return new[] { pts[3], pts[2], pts[1], pts[0] };
            }
            return pts;
        }

        private static Point2f[] RBoxToPolygon(double cx, double cy, double w, double h, double angleRad)
        {
            double cosA = Math.Cos(angleRad);
            double sinA = Math.Sin(angleRad);
            double hw = w * 0.5;
            double hh = h * 0.5;
            var pts = new[]
            {
                new Point2f((float)(cx - hw * cosA + hh * sinA), (float)(cy - hw * sinA - hh * cosA)),
                new Point2f((float)(cx + hw * cosA + hh * sinA), (float)(cy + hw * sinA - hh * cosA)),
                new Point2f((float)(cx + hw * cosA - hh * sinA), (float)(cy + hw * sinA + hh * cosA)),
                new Point2f((float)(cx - hw * cosA - hh * sinA), (float)(cy - hw * sinA + hh * cosA))
            };
            return EnsureClockwise(pts);
        }

        private static Point2f[] XyxyToPolygon(double[] xyxy)
        {
            return new[]
            {
                new Point2f((float)xyxy[0], (float)xyxy[1]),
                new Point2f((float)xyxy[2], (float)xyxy[1]),
                new Point2f((float)xyxy[2], (float)xyxy[3]),
                new Point2f((float)xyxy[0], (float)xyxy[3])
            };
        }

        private static double[] PolygonAabb(Point2f[] pts)
        {
            double minX = pts[0].X;
            double minY = pts[0].Y;
            double maxX = pts[0].X;
            double maxY = pts[0].Y;
            for (int i = 1; i < pts.Length; i++)
            {
                minX = Math.Min(minX, pts[i].X);
                minY = Math.Min(minY, pts[i].Y);
                maxX = Math.Max(maxX, pts[i].X);
                maxY = Math.Max(maxY, pts[i].Y);
            }
            return new[] { minX, minY, maxX, maxY };
        }

        private static bool TryExtractBoxGeometry(JObject det, out BoxGeometry geom)
        {
            geom = null;
            if (det == null) return false;
            JToken bboxToken = det["bbox"];
            if (bboxToken is JArray arr)
            {
                if (arr.Count == 5)
                {
                    if (!TryReadFiniteDouble(arr[0], out double cx) ||
                        !TryReadFiniteDouble(arr[1], out double cy) ||
                        !TryReadFiniteDouble(arr[2], out double w) ||
                        !TryReadFiniteDouble(arr[3], out double h) ||
                        !TryReadFiniteDouble(arr[4], out double angleRad))
                    {
                        return false;
                    }
                    if (w <= 0.0 || h <= 0.0) return false;
                    Point2f[] poly = RBoxToPolygon(cx, cy, w, h, angleRad);
                    geom = new BoxGeometry
                    {
                        IsRotated = true,
                        Xyxy = null,
                        Polygon = poly,
                        Aabb = PolygonAabb(poly),
                        Area = w * h
                    };
                    return true;
                }
                if (arr.Count == 4)
                {
                    bool withAngle = det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>();
                    if (withAngle && TryReadFiniteDouble(det["angle"], out double angleRad) && angleRad > -99.0)
                    {
                        if (!TryReadFiniteDouble(arr[0], out double cx) ||
                            !TryReadFiniteDouble(arr[1], out double cy) ||
                            !TryReadFiniteDouble(arr[2], out double w) ||
                            !TryReadFiniteDouble(arr[3], out double h))
                        {
                            return false;
                        }
                        if (w <= 0.0 || h <= 0.0) return false;
                        Point2f[] poly = RBoxToPolygon(cx, cy, w, h, angleRad);
                        geom = new BoxGeometry
                        {
                            IsRotated = true,
                            Xyxy = null,
                            Polygon = poly,
                            Aabb = PolygonAabb(poly),
                            Area = w * h
                        };
                        return true;
                    }
                    if (!TryExtractBboxXyxy(det, out double[] xyxy)) return false;
                    geom = new BoxGeometry
                    {
                        IsRotated = false,
                        Xyxy = xyxy,
                        Polygon = null,
                        Aabb = xyxy,
                        Area = BBoxArea(xyxy)
                    };
                    return true;
                }
                return false;
            }
            if (bboxToken is JObject obj &&
                obj["cx"] != null && obj["cy"] != null && obj["w"] != null && obj["h"] != null)
            {
                if (!TryReadFiniteDouble(obj["cx"], out double cx) ||
                    !TryReadFiniteDouble(obj["cy"], out double cy) ||
                    !TryReadFiniteDouble(obj["w"], out double w) ||
                    !TryReadFiniteDouble(obj["h"], out double h))
                {
                    return false;
                }
                double angleRad = 0.0;
                JToken angTok = obj["angle"] ?? obj["theta"];
                if (angTok != null && angTok.Type != JTokenType.Null)
                {
                    if (!TryReadFiniteDouble(angTok, out angleRad)) return false;
                }
                if (w <= 0.0 || h <= 0.0) return false;
                Point2f[] poly = RBoxToPolygon(cx, cy, w, h, angleRad);
                geom = new BoxGeometry
                {
                    IsRotated = true,
                    Xyxy = null,
                    Polygon = poly,
                    Aabb = PolygonAabb(poly),
                    Area = w * h
                };
                return true;
            }
            return false;
        }

        private static bool TryExtractBboxXyxy(JObject det, out double[] bbox)
        {
            bbox = null;
            var arr = det["bbox"] as JArray;
            if (arr == null || arr.Count != 4) return false;

            if (!TryReadFiniteDouble(arr[0], out double x) ||
                !TryReadFiniteDouble(arr[1], out double y) ||
                !TryReadFiniteDouble(arr[2], out double w) ||
                !TryReadFiniteDouble(arr[3], out double h))
            {
                return false;
            }

            double x1 = x;
            double y1 = y;
            double x2 = x + w;
            double y2 = y + h;

            if (x2 < x1)
            {
                double t = x1;
                x1 = x2;
                x2 = t;
            }
            if (y2 < y1)
            {
                double t = y1;
                y1 = y2;
                y2 = t;
            }
            if (x2 <= x1 || y2 <= y1) return false;

            bbox = new[] { x1, y1, x2, y2 };
            return true;
        }

        private static BoxGeometry TransformGeometryToGlobal(BoxGeometry geom, JToken transformToken)
        {
            if (geom == null) return null;
            var transform = transformToken as JObject;
            if (transform == null || IsIdentityTransform(transform)) return geom;
            if (!TryBuildCurrentToOriginal(transform, out double[] t)) return geom;

            bool hasRotOrShear = Math.Abs(t[1]) > 1e-6 || Math.Abs(t[3]) > 1e-6;
            if (geom.IsRotated || hasRotOrShear)
            {
                Point2f[] srcPoly = geom.Polygon ?? XyxyToPolygon(geom.Xyxy);
                var dstPoly = new Point2f[4];
                for (int i = 0; i < 4; i++)
                {
                    var p = TransformPoint(t, srcPoly[i].X, srcPoly[i].Y);
                    dstPoly[i] = new Point2f((float)p.Item1, (float)p.Item2);
                }
                dstPoly = EnsureClockwise(dstPoly);
                double area = Cv2.ContourArea(dstPoly);
                if (area <= 0.0 || !IsFinite(area)) return geom;
                return new BoxGeometry
                {
                    IsRotated = true,
                    Xyxy = null,
                    Polygon = dstPoly,
                    Aabb = PolygonAabb(dstPoly),
                    Area = area
                };
            }

            var points = new[]
            {
                TransformPoint(t, geom.Xyxy[0], geom.Xyxy[1]),
                TransformPoint(t, geom.Xyxy[2], geom.Xyxy[1]),
                TransformPoint(t, geom.Xyxy[2], geom.Xyxy[3]),
                TransformPoint(t, geom.Xyxy[0], geom.Xyxy[3])
            };
            double minX = points[0].Item1;
            double minY = points[0].Item2;
            double maxX = points[0].Item1;
            double maxY = points[0].Item2;
            for (int i = 1; i < points.Length; i++)
            {
                minX = Math.Min(minX, points[i].Item1);
                minY = Math.Min(minY, points[i].Item2);
                maxX = Math.Max(maxX, points[i].Item1);
                maxY = Math.Max(maxY, points[i].Item2);
            }
            var globalXyxy = new[] { minX, minY, maxX, maxY };
            return new BoxGeometry
            {
                IsRotated = false,
                Xyxy = globalXyxy,
                Polygon = null,
                Aabb = globalXyxy,
                Area = BBoxArea(globalXyxy)
            };
        }

        private static bool IsCandidateOverlapExceeded(Candidate cand, Candidate kept, double threshold, string metric)
        {
            double[] a1 = cand.Aabb;
            double[] a2 = kept.Aabb;
            if (a1[2] <= a2[0] || a2[2] <= a1[0] || a1[3] <= a2[1] || a2[3] <= a1[1])
            {
                return false;
            }

            if (!cand.IsRotated && !kept.IsRotated)
            {
                return IsOverlapExceeded(cand.Xyxy, kept.Xyxy, threshold, metric);
            }

            Point2f[] poly1 = cand.Polygon ?? XyxyToPolygon(cand.Xyxy);
            Point2f[] poly2 = kept.Polygon ?? XyxyToPolygon(kept.Xyxy);
            double area1 = cand.Area;
            double area2 = kept.Area;
            double minArea = Math.Min(area1, area2);
            if (minArea <= 0.0) return false;

            double interArea;
            try
            {
                interArea = Cv2.IntersectConvexConvex(poly1, poly2, out Point2f[] _);
                if (!IsFinite(interArea)) interArea = 0.0;
                interArea = Math.Max(0.0, Math.Min(interArea, minArea));
            }
            catch
            {
                return IsOverlapExceeded(a1, a2, threshold, metric);
            }

            if (metric == "ios")
            {
                return (interArea / minArea) > threshold;
            }
            double union = area1 + area2 - interArea;
            if (union <= 0.0) return false;
            return (interArea / union) > threshold;
        }

        private static bool TryBuildCurrentToOriginal(JObject transform, out double[] currentToOriginal)
        {
            currentToOriginal = null;
            if (transform == null) return false;

            double[] originalToCurrent;
            var flat = transform["affine_2x3"] as JArray;
            if (flat != null && flat.Count >= 6)
            {
                originalToCurrent = new[]
                {
                    SafeDouble(flat[0], 0.0),
                    SafeDouble(flat[1], 0.0),
                    SafeDouble(flat[2], 0.0),
                    SafeDouble(flat[3], 0.0),
                    SafeDouble(flat[4], 0.0),
                    SafeDouble(flat[5], 0.0)
                };
            }
            else
            {
                if (!TryReadCropBox(transform, out int cropX, out int cropY, out _, out _)) return false;
                var matrix = transform["affine_matrix"] as JArray;
                if (matrix == null || matrix.Count < 2) return false;
                var row0 = matrix[0] as JArray;
                var row1 = matrix[1] as JArray;
                if (row0 == null || row1 == null || row0.Count < 3 || row1.Count < 3) return false;

                double a00 = SafeDouble(row0[0], 0.0);
                double a01 = SafeDouble(row0[1], 0.0);
                double a02 = SafeDouble(row0[2], 0.0);
                double a10 = SafeDouble(row1[0], 0.0);
                double a11 = SafeDouble(row1[1], 0.0);
                double a12 = SafeDouble(row1[2], 0.0);
                originalToCurrent = new[]
                {
                    a00,
                    a01,
                    a02 - a00 * cropX - a01 * cropY,
                    a10,
                    a11,
                    a12 - a10 * cropX - a11 * cropY
                };
            }

            try
            {
                currentToOriginal = TransformationState.Inverse2x3(originalToCurrent);
                return true;
            }
            catch
            {
                currentToOriginal = null;
                return false;
            }
        }

        private static Tuple<double, double> TransformPoint(double[] t, double x, double y)
        {
            if (t == null || t.Length < 6) return Tuple.Create(x, y);
            return Tuple.Create(t[0] * x + t[1] * y + t[2], t[3] * x + t[4] * y + t[5]);
        }

        private static double BBoxArea(double[] bbox)
        {
            if (bbox == null || bbox.Length < 4) return 0.0;
            return Math.Max(0.0, bbox[2] - bbox[0]) * Math.Max(0.0, bbox[3] - bbox[1]);
        }

        private static string NormalizeMetric(string metricRaw)
        {
            string m = (metricRaw ?? "iou").Trim().ToLowerInvariant();
            if (m == "ios") return "ios";
            return "iou";
        }

        private static string NormalizeKeepStrategy(string strategyRaw)
        {
            string strategy = (strategyRaw ?? "large_area").Trim().ToLowerInvariant();
            if (strategy == "small_area" || strategy == "high_confidence") return strategy;
            return "large_area";
        }

        private static bool TryExtractScore(JObject det, out double score)
        {
            score = 0.0;
            if (det == null) return false;
            JToken token = det["score"];
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return false;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                score = token.Value<double>();
            }
            else if (token.Type == JTokenType.String)
            {
                if (!double.TryParse(
                    token.Value<string>(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out score))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
            if (double.IsNaN(score) || double.IsInfinity(score))
            {
                score = 0.0;
                return false;
            }
            return true;
        }

        private static double Clamp01(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0.0;
            if (v < 0.0) return 0.0;
            if (v > 1.0) return 1.0;
            return v;
        }

        private static bool IsOverlapExceeded(double[] bbox, double[] keptBbox, double threshold, string metric)
        {
            if (string.Equals(metric, "ios", StringComparison.OrdinalIgnoreCase))
            {
                return ComputeIoS(bbox, keptBbox) > threshold;
            }
            return ComputeIoU(bbox, keptBbox) > threshold;
        }

        private static double ComputeIoU(double[] a, double[] b)
        {
            double inter = IntersectionArea(a, b);
            if (inter <= 0.0) return 0.0;
            double areaA = BBoxArea(a);
            double areaB = BBoxArea(b);
            double union = areaA + areaB - inter;
            if (union <= 0.0) return 0.0;
            return inter / union;
        }

        private static double ComputeIoS(double[] a, double[] b)
        {
            double inter = IntersectionArea(a, b);
            if (inter <= 0.0) return 0.0;
            double areaA = BBoxArea(a);
            double areaB = BBoxArea(b);
            double smaller = Math.Min(areaA, areaB);
            if (smaller <= 0.0) return 0.0;
            return inter / smaller;
        }

        private static double IntersectionArea(double[] a, double[] b)
        {
            if (a == null || b == null || a.Length < 4 || b.Length < 4) return 0.0;
            double x1 = Math.Max(a[0], b[0]);
            double y1 = Math.Max(a[1], b[1]);
            double x2 = Math.Min(a[2], b[2]);
            double y2 = Math.Min(a[3], b[3]);
            double w = Math.Max(0.0, x2 - x1);
            double h = Math.Max(0.0, y2 - y1);
            return w * h;
        }
    }
}
