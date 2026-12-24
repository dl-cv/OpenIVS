using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DlcvModules
{
    internal sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Instance = new ReferenceEqualityComparer<T>();
        public bool Equals(T x, T y) { return ReferenceEquals(x, y); }
        public int GetHashCode(T obj) { return obj == null ? 0 : RuntimeHelpers.GetHashCode(obj); }
    }

    /// <summary>
    /// 流程图像唯一索引、FlowItem 封装、通道绑定与跨分支结果查找公共层。
    /// </summary>
    public static class FlowIndex
    {
        public const string FlowRelationsContextKey = "flow_relations";

        private static long imageIdCounter = 0;

        private static readonly HashSet<string> ReservedEntryKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "type", "sample_results", "index", "origin_index", "image_id", "transform"
        };

        /// <summary>
        /// 分配进程内线程安全、单调递增的正整数图像唯一编号。
        /// </summary>
        public static long AllocateImageId()
        {
            return Interlocked.Increment(ref imageIdCounter);
        }

        public static int ParseInt(JToken value, int defaultValue = -1)
        {
            if (value == null || value.Type == JTokenType.Null || value.Type == JTokenType.Boolean) return defaultValue;
            try
            {
                if (value.Type == JTokenType.Integer)
                {
                    long raw = value.Value<long>();
                    return (raw >= int.MinValue && raw <= int.MaxValue) ? (int)raw : defaultValue;
                }
                if (value.Type == JTokenType.Float)
                {
                    double d = value.Value<double>();
                    return (!double.IsNaN(d) && !double.IsInfinity(d)) ? (int)d : defaultValue;
                }
                string text = value.ToString();
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) return parsed;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dParsed)
                    && !double.IsNaN(dParsed) && !double.IsInfinity(dParsed))
                    return (int)dParsed;
            }
            catch { }
            return defaultValue;
        }

        public static long ParseLong(JToken value, long defaultValue = 0)
        {
            if (value == null || value.Type == JTokenType.Null || value.Type == JTokenType.Boolean) return defaultValue;
            try
            {
                if (value.Type == JTokenType.Integer) return value.Value<long>();
                if (value.Type == JTokenType.Float)
                {
                    double d = value.Value<double>();
                    return (!double.IsNaN(d) && !double.IsInfinity(d)) ? (long)d : defaultValue;
                }
                if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                    return parsed;
            }
            catch { }
            return defaultValue;
        }

        public static double ParseDouble(JToken value, double defaultValue = 0.0)
        {
            if (value == null || value.Type == JTokenType.Null || value.Type == JTokenType.Boolean) return defaultValue;
            try
            {
                double parsed;
                if (value.Type == JTokenType.Integer || value.Type == JTokenType.Float)
                    parsed = value.Value<double>();
                else if (!double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                    return defaultValue;
                return (!double.IsNaN(parsed) && !double.IsInfinity(parsed)) ? parsed : defaultValue;
            }
            catch { return defaultValue; }
        }

        public static long ParsePositiveImageId(JToken value)
        {
            long parsed = ParseLong(value, 0);
            return parsed > 0 ? parsed : 0;
        }

        public static int FoldIndex(JToken value, int imageCount)
        {
            if (imageCount <= 0 || value == null || value.Type == JTokenType.Boolean) return -1;
            int parsed = ParseInt(value, -1);
            return parsed >= 0 ? (parsed % imageCount) : -1;
        }

        public static int FoldIntIndex(int value, int imageCount)
        {
            return (imageCount > 0 && value >= 0) ? (value % imageCount) : -1;
        }

        public static bool IsLocalEntry(JObject entry)
        {
            if (entry == null) return false;
            return string.Equals(entry["type"]?.ToString(), "local", StringComparison.OrdinalIgnoreCase);
        }

        public static JObject TransformStateToJObject(TransformationState state)
        {
            if (state == null) return null;
            var obj = new JObject
            {
                ["original_width"] = state.OriginalWidth,
                ["original_height"] = state.OriginalHeight
            };
            if (state.CropBox != null && state.CropBox.Length >= 4)
                obj["crop_box"] = new JArray(state.CropBox[0], state.CropBox[1], state.CropBox[2], state.CropBox[3]);
            if (state.AffineMatrix2x3 != null && state.AffineMatrix2x3.Length >= 6)
            {
                double[] a = state.AffineMatrix2x3;
                obj["affine_2x3"] = new JArray(a[0], a[1], a[2], a[3], a[4], a[5]);
            }
            if (state.OutputSize != null && state.OutputSize.Length >= 2)
                obj["output_size"] = new JArray(state.OutputSize[0], state.OutputSize[1]);
            return obj;
        }

        public static JToken NormalizeTransformToken(JToken token)
        {
            if (token is JObject obj)
            {
                var normalized = new JObject();
                foreach (var prop in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    normalized[prop.Name] = NormalizeTransformToken(prop.Value);
                return normalized;
            }
            if (token is JArray arr)
            {
                var normalized = new JArray();
                for (int i = 0; i < arr.Count; i++) normalized.Add(NormalizeTransformToken(arr[i]));
                return normalized;
            }
            if (token != null && token.Type == JTokenType.Float)
            {
                double v = token.Value<double>();
                if (double.IsNaN(v) || double.IsInfinity(v)) return JValue.CreateNull();
                double rounded = Math.Round(v, 6, MidpointRounding.AwayFromZero);
                return new JValue(rounded == 0.0 ? 0.0 : rounded);
            }
            return token != null ? token.DeepClone() : JValue.CreateNull();
        }

        public static string SerializeTransform(JToken transform)
        {
            if (!(transform is JObject obj) || !obj.HasValues) return null;
            try { return NormalizeTransformToken(obj).ToString(Formatting.None); }
            catch { return null; }
        }

        public static string SerializeTransform(TransformationState state)
        {
            return state == null ? null : SerializeTransform(TransformStateToJObject(state));
        }

        public static bool HasEffectiveCrop(JToken transform)
        {
            if (!(transform is JObject obj)) return false;
            double ow = double.NaN;
            double oh = double.NaN;
            if (obj["original_size"] is JArray origSize && origSize.Count >= 2)
            {
                ow = ParseDouble(origSize[0], double.NaN);
                oh = ParseDouble(origSize[1], double.NaN);
            }
            else
            {
                ow = ParseDouble(obj["original_width"], double.NaN);
                oh = ParseDouble(obj["original_height"], double.NaN);
            }
            bool hasOrig = !double.IsNaN(ow) && !double.IsNaN(oh) && ow > 0.0 && oh > 0.0;

            if (obj["crop_box"] is JArray cropBox && cropBox.Count >= 4)
            {
                double x = ParseDouble(cropBox[0], double.NaN);
                double y = ParseDouble(cropBox[1], double.NaN);
                double w = ParseDouble(cropBox[2], double.NaN);
                double h = ParseDouble(cropBox[3], double.NaN);
                if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(w) || double.IsNaN(h) || w <= 0.0 || h <= 0.0)
                    return false;
                if (hasOrig && Math.Abs(x) <= 1e-6 && Math.Abs(y) <= 1e-6 &&
                    Math.Abs(w - ow) <= 1e-6 && Math.Abs(h - oh) <= 1e-6)
                    return false;
                return true;
            }
            if (hasOrig && obj["output_size"] is JArray outSize && outSize.Count >= 2)
            {
                double outW = ParseDouble(outSize[0], double.NaN);
                double outH = ParseDouble(outSize[1], double.NaN);
                if (!double.IsNaN(outW) && !double.IsNaN(outH) &&
                    (Math.Abs(outW - ow) > 1e-6 || Math.Abs(outH - oh) > 1e-6))
                    return true;
            }
            if (obj["affine_2x3"] is JArray affine && affine.Count >= 6)
            {
                double a0 = ParseDouble(affine[0], 1.0), a1 = ParseDouble(affine[1], 0.0), a2 = ParseDouble(affine[2], 0.0);
                double a3 = ParseDouble(affine[3], 0.0), a4 = ParseDouble(affine[4], 1.0), a5 = ParseDouble(affine[5], 0.0);
                if (Math.Abs(a0 - 1.0) > 1e-6 || Math.Abs(a1) > 1e-6 || Math.Abs(a2) > 1e-6 ||
                    Math.Abs(a3) > 1e-6 || Math.Abs(a4 - 1.0) > 1e-6 || Math.Abs(a5) > 1e-6)
                    return true;
            }
            return false;
        }

        public static bool TryGetImageSize(ModuleImage image, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (image == null) return false;
            var mat = image.ImageObject ?? image.OriginalImage;
            if (mat != null && !mat.Empty() && mat.Width > 0 && mat.Height > 0)
            {
                width = mat.Width;
                height = mat.Height;
                return true;
            }
            if (image.TransformState?.OutputSize != null && image.TransformState.OutputSize.Length >= 2)
            {
                int w = image.TransformState.OutputSize[0];
                int h = image.TransformState.OutputSize[1];
                if (w > 0 && h > 0) { width = w; height = h; return true; }
            }
            return false;
        }

        public static FlowRelations GetFlowRelations(ExecutionContext context)
        {
            if (context == null) return new FlowRelations();
            var existing = context.Get<FlowRelations>(FlowRelationsContextKey, null);
            if (existing != null) return existing;
            var created = new FlowRelations();
            context.Set(FlowRelationsContextKey, created);
            return created;
        }

        public static JObject MakeLocalResult(
            ModuleImage image,
            JArray sampleResults,
            int index = 0,
            string originatingModule = null,
            int? originIndex = null,
            JToken transform = null,
            bool hasTransformOverride = false,
            bool includeUniqueId = false)
        {
            int resolvedOrigin = originIndex ?? (image != null ? image.OriginalIndex : index);
            JToken resolvedTransform = hasTransformOverride
                ? (transform != null ? transform.DeepClone() : JValue.CreateNull())
                : (image?.TransformState != null ? (JToken)TransformStateToJObject(image.TransformState) : JValue.CreateNull());

            var entry = new JObject
            {
                ["type"] = "local",
                ["index"] = index,
                ["origin_index"] = resolvedOrigin,
                ["transform"] = resolvedTransform,
                ["sample_results"] = sampleResults ?? new JArray()
            };
            if (!string.IsNullOrEmpty(originatingModule)) entry["originating_module"] = originatingModule;
            if (image != null && image.ImageId > 0) entry["image_id"] = image.ImageId;
            if (includeUniqueId && image != null && !string.IsNullOrEmpty(image.UniqueId)) entry["unique_id"] = image.UniqueId;
            return entry;
        }

        public static PackedFlowChannel PackFlowItems(
            IList<ModuleImage> images,
            JArray results,
            FlowRelations relations = null,
            bool includeUnmatchedImages = true)
        {
            var matcher = new ChannelMatcher(images, relations);
            var wrappers = matcher.Wrappers;
            bool anyId = matcher.HasAnyIdMatch(results);
            var matchedPositions = new HashSet<int>();
            var items = new List<FlowItem>();
            var passthrough = new List<JToken>();

            if (results != null)
            {
                for (int i = 0; i < results.Count; i++)
                {
                    JToken token = results[i];
                    if (!(token is JObject entry)) { if (token != null) passthrough.Add(token); continue; }
                    JToken rawSamples = entry["sample_results"];
                    if (!IsLocalEntry(entry) || (rawSamples != null && rawSamples.Type != JTokenType.Null && !(rawSamples is JArray)))
                    {
                        passthrough.Add(entry);
                        continue;
                    }

                    int pos = matcher.MatchPos(entry, strictId: matcher.IsFilteredOther(entry, anyId), foldIndices: true);
                    ModuleImage boundWrap = pos >= 0 ? wrappers[pos] : null;
                    if (pos >= 0) matchedPositions.Add(pos);

                    var detList = new List<JToken>();
                    if (rawSamples is JArray srArr)
                        for (int di = 0; di < srArr.Count; di++) detList.Add(srArr[di]);

                    var meta = new JObject();
                    foreach (var prop in entry.Properties())
                        if (!ReservedEntryKeys.Contains(prop.Name)) meta[prop.Name] = prop.Value.DeepClone();

                    bool hasTransform = entry.Property("transform") != null;
                    int parsedOrigin = entry.Property("origin_index") != null ? ParseInt(entry["origin_index"], -1) : -1;
                    items.Add(new FlowItem(
                        boundWrap, detList, meta, entry, hasLocalEntry: true,
                        transformOverride: hasTransform ? entry["transform"] : null,
                        hasTransformOverride: hasTransform,
                        explicitImageId: ParsePositiveImageId(entry["image_id"]),
                        explicitOriginIndex: parsedOrigin >= 0 ? (int?)parsedOrigin : null));
                }
            }

            if (includeUnmatchedImages)
            {
                for (int pos = 0; pos < wrappers.Count; pos++)
                {
                    if (!matchedPositions.Contains(pos))
                    {
                        var wrap = wrappers[pos];
                        items.Add(new FlowItem(
                            wrap, null, null, null, hasLocalEntry: false,
                            explicitImageId: wrap.ImageId, explicitOriginIndex: wrap.OriginalIndex));
                    }
                }
            }

            return new PackedFlowChannel(items, passthrough, wrappers);
        }

        public static ModuleIO UnpackFlowItems(
            IList<FlowItem> items,
            IList<JToken> passthroughResults = null,
            IList<ModuleImage> preserveImages = null)
        {
            var outImages = preserveImages != null ? new List<ModuleImage>(preserveImages) : new List<ModuleImage>();
            var idToPos = new Dictionary<long, int>();
            var objToPos = new Dictionary<ModuleImage, int>(ReferenceEqualityComparer<ModuleImage>.Instance);

            if (preserveImages != null)
            {
                for (int pos = 0; pos < outImages.Count; pos++)
                {
                    var im = outImages[pos];
                    if (im == null) continue;
                    if (im.ImageId > 0 && !idToPos.ContainsKey(im.ImageId)) idToPos[im.ImageId] = pos;
                    if (!objToPos.ContainsKey(im)) objToPos[im] = pos;
                }
            }
            else if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var im = items[i]?.Image;
                    if (im == null) continue;
                    if (im.ImageId > 0)
                    {
                        if (!idToPos.ContainsKey(im.ImageId)) { idToPos[im.ImageId] = outImages.Count; outImages.Add(im); }
                    }
                    else if (!objToPos.ContainsKey(im))
                    {
                        objToPos[im] = outImages.Count;
                        outImages.Add(im);
                    }
                }
            }

            var outResults = new JArray();
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item == null || !item.HasLocalEntry) continue;
                    int outIdx = item.EntryIndex;
                    if ((preserveImages == null || outIdx < 0) && item.Image != null)
                    {
                        if (item.Image.ImageId > 0 && idToPos.TryGetValue(item.Image.ImageId, out int byId)) outIdx = byId;
                        else if (objToPos.TryGetValue(item.Image, out int byObj)) outIdx = byObj;
                    }
                    outResults.Add(item.ToLocalEntry(outIdx >= 0 ? outIdx : outResults.Count));
                }
            }

            if (passthroughResults != null)
            {
                for (int i = 0; i < passthroughResults.Count; i++)
                {
                    var token = passthroughResults[i];
                    if (token != null) outResults.Add(token.Parent != null ? token.DeepClone() : token);
                }
            }

            return new ModuleIO(outImages, outResults);
        }

        public static string ExtractTop1Category(JObject entry)
        {
            if (entry == null) return null;
            string bestLabel = null;
            double bestScore = double.NegativeInfinity;

            if (entry["sample_results"] is JArray sampleResults)
            {
                for (int i = 0; i < sampleResults.Count; i++)
                {
                    if (!(sampleResults[i] is JObject item)) continue;
                    if (item["results"] is JArray nested)
                        for (int j = 0; j < nested.Count; j++) ConsiderCategory(nested[j] as JObject, ref bestLabel, ref bestScore);
                    else
                        ConsiderCategory(item, ref bestLabel, ref bestScore);
                }
            }
            if (bestLabel != null) return bestLabel;

            JToken topToken = entry["category_name"];
            if (topToken != null && topToken.Type == JTokenType.String)
            {
                string trimmed = topToken.Value<string>()?.Trim();
                if (!string.IsNullOrEmpty(trimmed)) return trimmed;
            }
            return null;
        }

        private static void ConsiderCategory(JObject det, ref string bestLabel, ref double bestScore)
        {
            if (det == null) return;
            JToken nameToken = det["category_name"];
            if (nameToken == null || nameToken.Type != JTokenType.String) return;
            string name = nameToken.Value<string>()?.Trim();
            if (string.IsNullOrEmpty(name)) return;
            double score = ParseDouble(det["score"], 0.0);
            if (bestLabel == null || score > bestScore) { bestScore = score; bestLabel = name; }
        }
    }

    /// <summary>
    /// 单次流程执行内的轻量图像关系表（仅存整型映射，不写入结果 JSON）。
    /// </summary>
    public sealed class FlowRelations
    {
        public Dictionary<long, long> ParentOf { get; } = new Dictionary<long, long>();
        public Dictionary<long, long> TargetOf { get; } = new Dictionary<long, long>();

        public void RegisterImage(ModuleImage image)
        {
            if (image == null || image.ImageId <= 0) return;
            long imageId = image.ImageId;
            if (image.ParentImageId > 0 && image.ParentImageId != imageId) ParentOf[imageId] = image.ParentImageId;
            if (image.TargetId > 0 && image.TargetId != imageId) TargetOf[imageId] = image.TargetId;
        }

        public void RegisterImages(IEnumerable<ModuleImage> images)
        {
            if (images == null) return;
            foreach (var image in images) RegisterImage(image);
        }

        public long ResolveTargetId(long imageId)
        {
            if (imageId <= 0) return 0;
            long cur = imageId;
            HashSet<long> seen = null;
            while (TargetOf.TryGetValue(cur, out long next) && next > 0 && next != cur)
            {
                if (seen == null) seen = new HashSet<long>();
                if (!seen.Add(cur)) break;
                cur = next;
            }
            return cur;
        }

        public List<long> IterAncestorIds(long imageId, long fallbackParentId = 0)
        {
            var ancestors = new List<long>();
            var visited = new HashSet<long>();
            long cur = imageId;
            bool first = true;
            while (cur > 0 && visited.Add(cur))
            {
                long parent = ParentOf.TryGetValue(cur, out long pVal) ? pVal : 0;
                if (parent <= 0 && first && fallbackParentId > 0) parent = fallbackParentId;
                if (parent <= 0)
                {
                    long canonical = ResolveTargetId(cur);
                    if (canonical > 0 && canonical != cur && ParentOf.TryGetValue(canonical, out long cpVal))
                        parent = cpVal;
                }
                first = false;
                if (parent <= 0 || visited.Contains(parent)) break;
                ancestors.Add(parent);
                long parentTarget = ResolveTargetId(parent);
                if (parentTarget > 0 && parentTarget != parent && !visited.Contains(parentTarget))
                    ancestors.Add(parentTarget);
                cur = parent;
            }
            return ancestors;
        }

        public bool SharesLineageWithAny(long imageId, HashSet<long> otherIds)
        {
            if (imageId <= 0 || otherIds == null || otherIds.Count == 0) return false;
            var lineage = new HashSet<long>(IterAncestorIds(imageId)) { imageId };
            long canonical = ResolveTargetId(imageId);
            if (canonical > 0) lineage.Add(canonical);
            foreach (long oid in otherIds)
            {
                if (lineage.Contains(oid)) return true;
                long otherCanonical = ResolveTargetId(oid);
                if (otherCanonical > 0 && lineage.Contains(otherCanonical)) return true;
                var otherAncestors = IterAncestorIds(oid);
                for (int i = 0; i < otherAncestors.Count; i++)
                    if (lineage.Contains(otherAncestors[i])) return true;
            }
            return false;
        }

        public bool AreGroupsRelated(IList<ModuleImage> imagesA, IList<ModuleImage> imagesB)
        {
            if (imagesA == null || imagesB == null || imagesA.Count == 0 || imagesB.Count == 0) return false;
            var aTargets = new HashSet<long>();
            var bTargets = new HashSet<long>();
            var aOrigins = new HashSet<OpenCvSharp.Mat>(ReferenceEqualityComparer<OpenCvSharp.Mat>.Instance);

            for (int i = 0; i < imagesA.Count; i++)
            {
                var im = imagesA[i];
                if (im == null) return false;
                aTargets.Add(ResolveTargetId(im.ImageId));
                if (im.OriginalImage != null) aOrigins.Add(im.OriginalImage);
            }
            for (int i = 0; i < imagesB.Count; i++)
            {
                var im = imagesB[i];
                if (im == null) return false;
                long tid = ResolveTargetId(im.ImageId);
                if (aTargets.Contains(tid)) return true;
                bTargets.Add(tid);
                if (im.OriginalImage != null && aOrigins.Contains(im.OriginalImage)) return true;
            }
            for (int i = 0; i < imagesB.Count; i++)
                foreach (long aid in IterAncestorIds(imagesB[i].ImageId, imagesB[i].ParentImageId))
                    if (aTargets.Contains(aid)) return true;
            for (int i = 0; i < imagesA.Count; i++)
                foreach (long aid in IterAncestorIds(imagesA[i].ImageId, imagesA[i].ParentImageId))
                    if (bTargets.Contains(aid)) return true;
            return false;
        }

        public void StampChannelOutputs(IList<ModuleImage> images, JArray results, bool syncIndex = false)
        {
            if ((images == null || images.Count == 0) && (results == null || results.Count == 0)) return;
            RegisterImages(images);
            if (images == null || images.Count == 0 || results == null || results.Count == 0) return;

            bool hasRealIds = false;
            for (int i = 0; i < images.Count; i++)
                if (images[i] != null && images[i].ImageId > 0) { hasRealIds = true; break; }
            if (!hasRealIds) return;

            bool needsStamp = false;
            for (int i = 0; i < results.Count; i++)
                if (results[i] is JObject e && FlowIndex.IsLocalEntry(e) && FlowIndex.ParsePositiveImageId(e["image_id"]) <= 0)
                { needsStamp = true; break; }
            if (!syncIndex && !needsStamp) return;

            var matcher = new ChannelMatcher(images, this);
            bool foldIndices = matcher.Wrappers.Count == images.Count;
            for (int i = 0; i < results.Count; i++)
            {
                if (!(results[i] is JObject entry) || !FlowIndex.IsLocalEntry(entry)) continue;
                long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
                if (eid > 0)
                {
                    if (syncIndex && matcher.IdToPos.TryGetValue(eid, out int idPos))
                        entry["index"] = matcher.SourcePositions[idPos];
                    continue;
                }
                int pos = matcher.MatchPos(entry, foldIndices: foldIndices);
                if (pos >= 0)
                {
                    int origPos = matcher.SourcePositions[pos];
                    long matchedId = images[origPos] != null ? images[origPos].ImageId : 0;
                    if (matchedId > 0) entry["image_id"] = matchedId;
                    if (syncIndex) entry["index"] = origPos;
                }
            }
        }
    }

    /// <summary>
    /// 单通道图像索引器：按 image_id -> target_id -> unique_id -> 历史回退定位结果所属图像。
    /// </summary>
    public sealed class ChannelMatcher
    {
        public bool AllNative { get; private set; }
        public List<ModuleImage> Wrappers { get; private set; }
        public List<int> SourcePositions { get; private set; }
        public Dictionary<int, int> SourceIdxToPos { get; private set; }
        public FlowRelations Relations { get; private set; }
        public Dictionary<long, int> IdToPos { get; private set; }
        public Dictionary<long, List<int>> TargetToPos { get; private set; }
        public Dictionary<string, int> UidToPos { get; private set; }
        public Dictionary<int, List<int>> OriginToPos { get; private set; }
        public HashSet<long> WrapperIds { get; private set; }

        private Dictionary<string, List<int>> sigToPosCache;
        private Dictionary<string, HashSet<int>> sigToPosSetCache;

        public ChannelMatcher(
            IList<ModuleImage> images,
            FlowRelations relations = null,
            bool? allNative = null,
            IList<int> sourceIndices = null)
        {
            Wrappers = new List<ModuleImage>();
            SourcePositions = new List<int>();
            SourceIdxToPos = new Dictionary<int, int>();
            Relations = relations;
            IdToPos = new Dictionary<long, int>();
            TargetToPos = new Dictionary<long, List<int>>();
            UidToPos = new Dictionary<string, int>(StringComparer.Ordinal);
            OriginToPos = new Dictionary<int, List<int>>();

            bool computedAllNative = images != null && images.Count > 0;
            if (images != null)
            {
                for (int idx = 0; idx < images.Count; idx++)
                {
                    int srcPos = (sourceIndices != null && idx < sourceIndices.Count) ? sourceIndices[idx] : idx;
                    var im = images[idx];
                    if (im == null) { computedAllNative = false; continue; }
                    if (im.ImageId <= 0) computedAllNative = false;
                    int pos = Wrappers.Count;
                    Wrappers.Add(im);
                    SourcePositions.Add(srcPos);
                    SourceIdxToPos[srcPos] = pos;
                }
            }
            AllNative = allNative ?? computedAllNative;
            relations?.RegisterImages(Wrappers);

            for (int pos = 0; pos < Wrappers.Count; pos++)
            {
                var w = Wrappers[pos];
                if (w.ImageId > 0 && !IdToPos.ContainsKey(w.ImageId)) IdToPos[w.ImageId] = pos;
                long tid = relations != null ? relations.ResolveTargetId(w.ImageId) : w.TargetId;
                if (tid > 0) AddPos(TargetToPos, tid, pos);
                if (!string.IsNullOrEmpty(w.UniqueId) && !UidToPos.ContainsKey(w.UniqueId)) UidToPos[w.UniqueId] = pos;
                if (w.OriginalIndex >= 0) AddPos(OriginToPos, w.OriginalIndex, pos);
            }
            WrapperIds = new HashSet<long>(IdToPos.Keys);
        }

        private static void AddPos<TKey>(Dictionary<TKey, List<int>> map, TKey key, int pos)
        {
            if (!map.TryGetValue(key, out var list)) { list = new List<int>(); map[key] = list; }
            list.Add(pos);
        }

        public Dictionary<string, List<int>> GetSigToPos()
        {
            if (sigToPosCache == null)
            {
                var built = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (int pos = 0; pos < Wrappers.Count; pos++)
                {
                    string sig = FlowIndex.SerializeTransform(Wrappers[pos].TransformState);
                    if (sig != null) AddPos(built, sig, pos);
                }
                sigToPosCache = built;
            }
            return sigToPosCache;
        }

        public Dictionary<string, HashSet<int>> GetSigToPosSet()
        {
            if (sigToPosSetCache == null)
            {
                sigToPosSetCache = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
                foreach (var kv in GetSigToPos()) sigToPosSetCache[kv.Key] = new HashSet<int>(kv.Value);
            }
            return sigToPosSetCache;
        }

        public int MatchIdPos(JObject entry)
        {
            if (entry == null) return -1;
            long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
            if (eid > 0)
            {
                if (IdToPos.TryGetValue(eid, out int pos)) return pos;
                long tid = Relations != null ? Relations.ResolveTargetId(eid) : eid;
                if (TargetToPos.TryGetValue(tid, out var cands) && cands.Count == 1) return cands[0];
            }
            JToken uidToken = entry["unique_id"];
            if (uidToken != null && uidToken.Type == JTokenType.String)
            {
                string rawUid = uidToken.Value<string>();
                if (!string.IsNullOrEmpty(rawUid) && UidToPos.TryGetValue(rawUid, out int uidPos)) return uidPos;
            }
            return -1;
        }

        // 汇总原图时，旧位置只能在同一原图的候选窗口内消歧。已按标识绑定的记录保留原字段。
        internal int BindOriginalPosition(JObject entry)
        {
            int pos = MatchIdPos(entry);
            if (pos >= 0) return pos;
            if (OriginToPos.TryGetValue(FlowIndex.ParseInt(entry["origin_index"]), out var candidates))
            {
                if (candidates.Count > 1 && FlowIndex.SerializeTransform(entry["transform"]) is string sig &&
                    GetSigToPosSet().TryGetValue(sig, out var matches))
                {
                    var windows = candidates.FindAll(matches.Contains);
                    if (windows.Count > 0) candidates = windows;
                }
                if (!SourceIdxToPos.TryGetValue(FlowIndex.ParseInt(entry["index"]), out pos) || !candidates.Contains(pos))
                    pos = candidates[0];
            }
            else pos = MatchPos(entry);
            if (pos >= 0) entry["index"] = SourcePositions[pos];
            return pos;
        }

        public bool HasAnyIdMatch(JArray entries)
        {
            if ((IdToPos.Count == 0 && TargetToPos.Count == 0) || entries == null) return false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (!(entries[i] is JObject entry) || !FlowIndex.IsLocalEntry(entry)) continue;
                long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
                if (eid <= 0) continue;
                if (IdToPos.ContainsKey(eid)) return true;
                long tid = Relations != null ? Relations.ResolveTargetId(eid) : eid;
                if (TargetToPos.TryGetValue(tid, out var cands) && cands.Count == 1) return true;
            }
            return false;
        }

        public bool IsFilteredOther(JObject entry, bool anyIdMatched)
        {
            if (entry == null) return false;
            long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
            return eid > 0 && (anyIdMatched || (AllNative && Relations != null && Relations.SharesLineageWithAny(eid, WrapperIds)));
        }

        public List<int> MatchPositions(
            JObject entry,
            bool strictId = false,
            bool preferTransform = false,
            bool transformExclusive = false,
            bool indexExclusive = false,
            bool foldIndices = false,
            bool allowOriginFallback = true)
        {
            int total = Wrappers.Count;
            if (total <= 0 || entry == null) return new List<int>();

            int idPos = MatchIdPos(entry);
            if (idPos >= 0) return new List<int> { idPos };
            if (strictId && FlowIndex.ParsePositiveImageId(entry["image_id"]) > 0) return new List<int>();

            if (preferTransform)
            {
                string tSig = FlowIndex.SerializeTransform(entry["transform"]);
                if (tSig != null)
                {
                    if (GetSigToPos().TryGetValue(tSig, out var tCands) && tCands.Count > 0) return new List<int>(tCands);
                    if (transformExclusive) return new List<int>();
                }
            }

            JToken rawIdx = entry["index"];
            int parsedIdx = FlowIndex.ParseInt(rawIdx, -1);
            if (SourceIdxToPos.TryGetValue(parsedIdx, out int srcMappedPos)) return new List<int> { srcMappedPos };
            if (foldIndices)
            {
                int folded = FlowIndex.FoldIndex(rawIdx, total);
                if (folded >= 0) return new List<int> { folded };
            }
            else if (indexExclusive && parsedIdx >= 0) return new List<int>();

            if (!allowOriginFallback) return new List<int>();

            JToken rawOidx = entry["origin_index"];
            int oidx = FlowIndex.ParseInt(rawOidx, -1);
            List<int> cands = null;
            if (oidx >= 0) OriginToPos.TryGetValue(oidx, out cands);
            if ((cands == null || cands.Count == 0) && foldIndices)
            {
                int fOidx = FlowIndex.FoldIndex(rawOidx, total);
                if (fOidx >= 0)
                {
                    cands = new List<int>();
                    for (int p = 0; p < Wrappers.Count; p++)
                        if (FlowIndex.FoldIntIndex(Wrappers[p].OriginalIndex, total) == fOidx) cands.Add(p);
                }
            }
            if (cands != null && cands.Count > 0)
            {
                if (!foldIndices || cands.Count == 1) return new List<int>(cands);
                string tSig = FlowIndex.SerializeTransform(entry["transform"]);
                if (tSig != null && GetSigToPosSet().TryGetValue(tSig, out var sigSet))
                    for (int i = 0; i < cands.Count; i++)
                        if (sigSet.Contains(cands[i])) return new List<int> { cands[i] };
                return new List<int> { cands[cands.Count - 1] };
            }

            if (!preferTransform)
            {
                string tSig = FlowIndex.SerializeTransform(entry["transform"]);
                if (tSig != null && GetSigToPos().TryGetValue(tSig, out var tCands) &&
                    tCands.Count > 0 && (!foldIndices || tCands.Count == 1))
                    return new List<int>(tCands);
            }
            return new List<int>();
        }

        public int MatchPos(
            JObject entry,
            bool strictId = false,
            bool preferTransform = false,
            bool transformExclusive = false,
            bool indexExclusive = false,
            bool foldIndices = false,
            bool allowOriginFallback = true)
        {
            var positions = MatchPositions(entry, strictId, preferTransform, transformExclusive, indexExclusive, foldIndices, allowOriginFallback);
            return positions.Count > 0 ? positions[0] : -1;
        }
    }

    /// <summary>
    /// 将图像与绑定的结果记录合二为一的内部执行对象。
    /// </summary>
    public sealed class FlowItem
    {
        public ModuleImage Image { get; private set; }
        public List<JToken> Results { get; private set; }
        public JObject Meta { get; private set; }
        public JObject RawEntry { get; private set; }
        public bool HasLocalEntry { get; private set; }
        public JToken TransformOverride { get; private set; }
        public bool HasTransformOverride { get; private set; }
        public long ExplicitImageId { get; private set; }
        public int? ExplicitOriginIndex { get; private set; }

        public FlowItem(
            ModuleImage image,
            List<JToken> results = null,
            JObject meta = null,
            JObject rawEntry = null,
            bool hasLocalEntry = true,
            JToken transformOverride = null,
            bool hasTransformOverride = false,
            long explicitImageId = 0,
            int? explicitOriginIndex = null)
        {
            Image = image;
            Results = results ?? new List<JToken>();
            Meta = meta ?? new JObject();
            RawEntry = rawEntry;
            HasLocalEntry = hasLocalEntry;
            TransformOverride = transformOverride;
            HasTransformOverride = hasTransformOverride;
            ExplicitImageId = explicitImageId > 0 ? explicitImageId : 0;
            ExplicitOriginIndex = explicitOriginIndex;
        }

        public long ImageId => ExplicitImageId > 0 ? ExplicitImageId : (Image != null && Image.ImageId > 0 ? Image.ImageId : 0);
        public int OriginIndex => ExplicitOriginIndex ?? (Image != null ? Image.OriginalIndex : 0);
        public int EntryIndex => RawEntry != null ? FlowIndex.ParseInt(RawEntry["index"], -1) : -1;
        public JToken Transform => HasTransformOverride ? TransformOverride : (Image != null ? (JToken)FlowIndex.TransformStateToJObject(Image.TransformState) : null);

        public string UniqueId
        {
            get
            {
                JToken rawUid = Meta?["unique_id"];
                if (rawUid != null && rawUid.Type == JTokenType.String)
                {
                    string s = rawUid.Value<string>();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
                return !string.IsNullOrEmpty(Image?.UniqueId) ? Image.UniqueId : "";
            }
        }

        public bool TryGetSize(out int width, out int height) => FlowIndex.TryGetImageSize(Image, out width, out height);

        public FlowItem WithResults(IEnumerable<JToken> newResults, JObject metaUpdates = null)
        {
            var mergedMeta = Meta != null ? (JObject)Meta.DeepClone() : new JObject();
            if (metaUpdates != null)
                foreach (var prop in metaUpdates.Properties()) mergedMeta[prop.Name] = prop.Value.DeepClone();
            return new FlowItem(
                Image, newResults != null ? new List<JToken>(newResults) : new List<JToken>(),
                mergedMeta, RawEntry, hasLocalEntry: true,
                transformOverride: TransformOverride, hasTransformOverride: HasTransformOverride,
                explicitImageId: ExplicitImageId, explicitOriginIndex: ExplicitOriginIndex);
        }

        public JObject ToLocalEntry(int index)
        {
            var entry = new JObject();
            if (RawEntry != null)
                foreach (var prop in RawEntry.Properties())
                    entry[prop.Name] = prop.Name == "sample_results" ? JValue.CreateNull() : prop.Value;
            if (Meta != null)
                foreach (var prop in Meta.Properties()) entry[prop.Name] = prop.Value.DeepClone();
            entry["type"] = "local";
            if (Results.Count > 0 || RawEntry == null || RawEntry.Property("sample_results") != null)
            {
                var arr = new JArray();
                for (int i = 0; i < Results.Count; i++)
                    if (Results[i] != null) arr.Add(Results[i]);
                entry["sample_results"] = arr;
            }
            entry["index"] = index;
            entry["origin_index"] = OriginIndex;
            if (HasTransformOverride)
                entry["transform"] = TransformOverride != null ? TransformOverride.DeepClone() : JValue.CreateNull();
            else if (Image != null)
                entry["transform"] = Image.TransformState != null ? (JToken)FlowIndex.TransformStateToJObject(Image.TransformState) : JValue.CreateNull();
            else if (entry.Property("transform") == null)
                entry["transform"] = JValue.CreateNull();
            long iid = ImageId;
            if (iid > 0) entry["image_id"] = iid;
            return entry;
        }
    }

    public sealed class PackedFlowChannel
    {
        public List<FlowItem> Items { get; private set; }
        public List<JToken> PassthroughResults { get; private set; }
        public List<ModuleImage> Wrappers { get; private set; }

        public PackedFlowChannel(List<FlowItem> items, List<JToken> passthroughResults, List<ModuleImage> wrappers)
        {
            Items = items ?? new List<FlowItem>();
            PassthroughResults = passthroughResults ?? new List<JToken>();
            Wrappers = wrappers ?? new List<ModuleImage>();
        }
    }

    /// <summary>
    /// 跨分支结果统一查找器：优先按 image_id / 同目标 / 父图精确匹配，无 ID 时延迟回退历史连法。
    /// </summary>
    public sealed class FlowResultLookup
    {
        private readonly FlowRelations relations;
        private readonly bool allowParent;
        private readonly bool allowLegacyFallback;
        private readonly Dictionary<long, List<JObject>> byImageId = new Dictionary<long, List<JObject>>();
        private readonly Dictionary<long, List<JObject>> byTargetId = new Dictionary<long, List<JObject>>();
        private readonly Dictionary<string, List<JObject>> byUniqueId = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
        private readonly Dictionary<int, List<JObject>> byIndex = new Dictionary<int, List<JObject>>();
        private readonly Dictionary<int, List<JObject>> byOrigin = new Dictionary<int, List<JObject>>();
        private readonly Dictionary<int, int> originCounts = new Dictionary<int, int>();
        private readonly Dictionary<int, bool> originHasCrop = new Dictionary<int, bool>();
        private readonly Dictionary<string, List<JObject>> byOriginTransform = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
        private readonly HashSet<string> ambiguousOriginTransforms = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<JObject>> byTransform = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
        private readonly HashSet<string> ambiguousTransforms = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<JObject> orderedEntries = new List<JObject>();
        private readonly Dictionary<Tuple<int, int>, Dictionary<long, ModuleImage>> queryImageMaps =
            new Dictionary<Tuple<int, int>, Dictionary<long, ModuleImage>>();

        private bool hasSourceTransform;
        private bool legacyIndexesBuilt;

        public bool HasExplicitImageIds { get; private set; }

        public FlowResultLookup(
            JArray sourceResults,
            IList<ModuleImage> sourceImages = null,
            FlowRelations relations = null,
            bool allowParent = true,
            bool allowLegacyFallback = true)
        {
            this.relations = relations;
            this.allowParent = allowParent;
            this.allowLegacyFallback = allowLegacyFallback;

            ChannelMatcher matcher = (sourceImages != null && sourceImages.Count > 0)
                ? new ChannelMatcher(sourceImages, relations)
                : null;
            if (sourceResults == null) return;

            for (int i = 0; i < sourceResults.Count; i++)
            {
                if (!(sourceResults[i] is JObject entry) || !FlowIndex.IsLocalEntry(entry)) continue;
                orderedEntries.Add(entry);
                long explicitEid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
                ModuleImage matchedWrap = null;
                if (matcher != null)
                {
                    int pos = matcher.MatchPos(entry, strictId: explicitEid > 0, foldIndices: true);
                    if (pos >= 0) matchedWrap = matcher.Wrappers[pos];
                }
                if (explicitEid > 0)
                {
                    HasExplicitImageIds = true;
                    AddBucket(byImageId, explicitEid, entry);
                    long tid = ResolveCanonicalTarget(explicitEid, matchedWrap);
                    if (tid > 0) AddBucket(byTargetId, tid, entry);
                }
                string uid = entry["unique_id"]?.Type == JTokenType.String ? entry["unique_id"].Value<string>() : null;
                if (string.IsNullOrEmpty(uid) && matchedWrap != null) uid = matchedWrap.UniqueId;
                if (!string.IsNullOrEmpty(uid)) AddBucket(byUniqueId, uid, entry);
            }
        }

        private long ResolveCanonicalTarget(long imageId, ModuleImage wrap = null)
        {
            if (wrap != null && (imageId <= 0 || wrap.ImageId == imageId) && wrap.TargetId > 0)
            {
                if (relations != null)
                {
                    long resolved = relations.ResolveTargetId(wrap.TargetId);
                    return resolved > 0 ? resolved : wrap.TargetId;
                }
                return wrap.TargetId;
            }
            return (relations != null && imageId > 0) ? relations.ResolveTargetId(imageId) : imageId;
        }

        private static string MakeOriginTransformKey(int originIndex, string transformSig) =>
            originIndex.ToString(CultureInfo.InvariantCulture) + "\u0000" + transformSig;

        private static void AddBucket<TKey>(Dictionary<TKey, List<JObject>> map, TKey key, JObject entry)
        {
            if (!map.TryGetValue(key, out var list)) { list = new List<JObject>(); map[key] = list; }
            list.Add(entry);
        }

        private void EnsureLegacyIndexes()
        {
            if (legacyIndexesBuilt) return;
            legacyIndexesBuilt = true;
            for (int i = 0; i < orderedEntries.Count; i++)
            {
                var entry = orderedEntries[i];
                int idx = FlowIndex.ParseInt(entry["index"], -1);
                if (idx >= 0) AddBucket(byIndex, idx, entry);
                int oidx = FlowIndex.ParseInt(entry["origin_index"], -1);
                if (oidx >= 0)
                {
                    AddBucket(byOrigin, oidx, entry);
                    originCounts[oidx] = originCounts.TryGetValue(oidx, out int cnt) ? (cnt + 1) : 1;
                }
                JToken tf = entry["transform"];
                string tSig = FlowIndex.SerializeTransform(tf);
                if (tSig != null)
                {
                    hasSourceTransform = true;
                    if (oidx >= 0)
                    {
                        if (FlowIndex.HasEffectiveCrop(tf)) originHasCrop[oidx] = true;
                        RegisterUnique(byOriginTransform, ambiguousOriginTransforms, MakeOriginTransformKey(oidx, tSig), entry);
                    }
                    RegisterUnique(byTransform, ambiguousTransforms, tSig, entry);
                }
            }
        }

        private static void RegisterUnique(
            Dictionary<string, List<JObject>> map,
            HashSet<string> ambiguous,
            string key,
            JObject entry)
        {
            if (ambiguous.Contains(key)) return;
            if (map.ContainsKey(key)) { map.Remove(key); ambiguous.Add(key); }
            else map[key] = new List<JObject> { entry };
        }

        public List<JObject> MatchEntries(FlowItem target, int targetIndex = -1, bool? targetHasExplicitId = null)
        {
            if (target == null || orderedEntries.Count == 0) return new List<JObject>();
            var wrap = target.Image;
            long imageId = target.ImageId;
            return MatchCore(
                imageId, ResolveCanonicalTarget(imageId, wrap), wrap != null ? wrap.ParentImageId : 0,
                target.UniqueId, target.EntryIndex >= 0 ? target.EntryIndex : targetIndex,
                (target.ExplicitOriginIndex.HasValue || wrap != null) ? target.OriginIndex : -1,
                targetHasExplicitId ?? (target.ExplicitImageId > 0), target.Transform, wrap);
        }

        public List<JObject> MatchEntries(ModuleImage target, int targetIndex = -1, bool? targetHasExplicitId = null)
        {
            if (target == null || orderedEntries.Count == 0) return new List<JObject>();
            long imageId = target.ImageId;
            return MatchCore(
                imageId, ResolveCanonicalTarget(imageId, target), target.ParentImageId,
                target.UniqueId ?? "", targetIndex, target.OriginalIndex,
                targetHasExplicitId ?? (imageId > 0), null, target);
        }

        public List<JObject> MatchEntries(JObject target, IList<ModuleImage> images = null, int targetIndex = -1, bool? targetHasExplicitId = null)
        {
            if (target == null || orderedEntries.Count == 0) return new List<JObject>();
            long explicitId = FlowIndex.ParsePositiveImageId(target["image_id"]);
            int idx = FlowIndex.ParseInt(target["index"], targetIndex);
            int oidx = FlowIndex.ParseInt(target["origin_index"], -1);
            ModuleImage wrap = null;
            if (images != null && images.Count > 0)
            {
                if (explicitId > 0)
                {
                    var cacheKey = Tuple.Create(RuntimeHelpers.GetHashCode(images), images.Count);
                    if (!queryImageMaps.TryGetValue(cacheKey, out var idMap))
                    {
                        idMap = new Dictionary<long, ModuleImage>();
                        for (int i = 0; i < images.Count; i++)
                        {
                            var im = images[i];
                            if (im != null && im.ImageId > 0 && !idMap.ContainsKey(im.ImageId)) idMap[im.ImageId] = im;
                        }
                        queryImageMaps[cacheKey] = idMap;
                    }
                    idMap.TryGetValue(explicitId, out wrap);
                }
                else if (idx >= 0 && idx < images.Count) wrap = images[idx];
            }
            long imageId = explicitId > 0 ? explicitId : (wrap != null ? wrap.ImageId : 0);
            string uid = target["unique_id"]?.Type == JTokenType.String ? target["unique_id"].Value<string>() : "";
            if (string.IsNullOrEmpty(uid) && wrap != null) uid = wrap.UniqueId ?? "";
            return MatchCore(
                imageId, ResolveCanonicalTarget(imageId, wrap), wrap != null ? wrap.ParentImageId : 0,
                uid, idx, oidx, targetHasExplicitId ?? (explicitId > 0), target["transform"], wrap);
        }

        private List<JObject> MatchCore(
            long imageId, long targetId, long parentId, string uid,
            int idx, int oidx, bool effectiveId, JToken rawTransform, ModuleImage wrap)
        {
            if (imageId > 0 && byImageId.TryGetValue(imageId, out var direct)) return new List<JObject>(direct);
            if (targetId > 0 && byTargetId.TryGetValue(targetId, out var byTarget)) return new List<JObject>(byTarget);
            if (allowParent && imageId > 0)
            {
                List<long> ancestors = relations != null
                    ? relations.IterAncestorIds(imageId, parentId)
                    : (parentId > 0 ? new List<long> { parentId } : new List<long>());
                for (int i = 0; i < ancestors.Count; i++)
                {
                    long aid = ancestors[i];
                    if (byImageId.TryGetValue(aid, out var byAncImg)) return new List<JObject>(byAncImg);
                    if (byTargetId.TryGetValue(aid, out var byAncTarget)) return new List<JObject>(byAncTarget);
                }
            }
            if (!string.IsNullOrEmpty(uid) && byUniqueId.TryGetValue(uid, out var byUid)) return new List<JObject>(byUid);
            if ((HasExplicitImageIds && effectiveId) || !allowLegacyFallback) return new List<JObject>();

            EnsureLegacyIndexes();
            if (hasSourceTransform)
            {
                string tSig = FlowIndex.SerializeTransform(rawTransform) ?? (wrap != null ? FlowIndex.SerializeTransform(wrap.TransformState) : null);
                if (tSig != null)
                {
                    if (oidx >= 0)
                    {
                        string otKey = MakeOriginTransformKey(oidx, tSig);
                        if (byOriginTransform.TryGetValue(otKey, out var otMatches)) return new List<JObject>(otMatches);
                        if (!ambiguousOriginTransforms.Contains(otKey))
                        {
                            bool singleUnCropped = allowParent
                                && originCounts.TryGetValue(oidx, out int cnt) && cnt == 1
                                && (!originHasCrop.TryGetValue(oidx, out bool hasCrop) || !hasCrop);
                            return (singleUnCropped && byOrigin.TryGetValue(oidx, out var oBroadcast))
                                ? new List<JObject>(oBroadcast)
                                : new List<JObject>();
                        }
                    }
                    else
                    {
                        if (byTransform.TryGetValue(tSig, out var tMatches)) return new List<JObject>(tMatches);
                        if (!ambiguousTransforms.Contains(tSig)) return new List<JObject>();
                    }
                }
            }
            if (idx >= 0 && byIndex.TryGetValue(idx, out var idxMatches)) return new List<JObject>(idxMatches);
            if (oidx >= 0 && byOrigin.TryGetValue(oidx, out var oMatches)) return new List<JObject>(oMatches);
            return new List<JObject>();
        }

        public string Top1Label(FlowItem target, int targetIndex = -1, bool? targetHasExplicitId = null) =>
            FirstTop1Label(MatchEntries(target, targetIndex, targetHasExplicitId));

        public string Top1Label(ModuleImage target, int targetIndex = -1, bool? targetHasExplicitId = null) =>
            FirstTop1Label(MatchEntries(target, targetIndex, targetHasExplicitId));

        public string Top1Label(JObject target, IList<ModuleImage> images = null, int targetIndex = -1, bool? targetHasExplicitId = null) =>
            FirstTop1Label(MatchEntries(target, images, targetIndex, targetHasExplicitId));

        private static string FirstTop1Label(List<JObject> entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                string label = FlowIndex.ExtractTop1Category(entries[i]);
                if (label != null) return label;
            }
            return null;
        }
    }
}
