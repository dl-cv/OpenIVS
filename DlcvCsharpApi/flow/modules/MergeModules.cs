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
    /// 模块名称：结果合并
    /// 合并多路图像与结果（简化逻辑，避免重复/串结果）：
    /// - 图像：按输入顺序拼接输出（主输入在前，其后按 ExtraInputsIn 顺序追加）
    /// - 结果：按输入顺序拼接输出；对 local 条目做 index/origin_index 的 offset 修正，
    ///         保证结果严格绑定到对应图像，且顺序与图像顺序一致
    ///
    /// 说明：
    /// - 不再按 transform 聚合/重建“每图一个 local 条目”。transform 在“整图单位变换”等场景下极易相同，
    ///   会导致跨图串结果/重复结果（典型现象：两个1、两个2）。
    /// - 同一源图对象在多路中出现时复用首次分配的全局编号；不同源图仍分别编号。
    /// </summary>
    public class MergeResults : BaseModule
    {
        static MergeResults()
        {
            ModuleRegistry.Register("post_process/merge_results", typeof(MergeResults));
            ModuleRegistry.Register("features/merge_results", typeof(MergeResults));
        }

        public MergeResults(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            int estimatedImageCount = imageList != null ? imageList.Count : 0;
            if (ExtraInputsIn != null)
            {
                foreach (var ch in ExtraInputsIn)
                {
                    if (ch == null || ch.ImageList == null) continue;
                    estimatedImageCount += ch.ImageList.Count;
                }
            }
            var mergedImages = new List<ModuleImage>(Math.Max(0, estimatedImageCount));
            var mergedResults = new JArray();

            var globalIndexByImageId = new Dictionary<long, int>();
            var globalIndexByRef = new Dictionary<ModuleImage, int>(ReferenceEqualityComparer<ModuleImage>.Instance);
            int lane = 0;
            MergeGroup(imageList, resultList, lane, mergedImages, mergedResults, globalIndexByImageId, globalIndexByRef);
            if (ExtraInputsIn != null)
            {
                foreach (var ch in ExtraInputsIn)
                {
                    if (ch == null) continue;
                    MergeGroup(ch.ImageList, ch.ResultList, ++lane, mergedImages, mergedResults, globalIndexByImageId, globalIndexByRef);
                }
            }

            GetFlowRelations().RegisterImages(mergedImages);
            return new ModuleIO(mergedImages, mergedResults);
        }

        private void MergeGroup(
            List<ModuleImage> imageList,
            JArray resultList, int lane,
            List<ModuleImage> mergedImages,
            JArray mergedResults,
            Dictionary<long, int> globalIndexByImageId,
            Dictionary<ModuleImage, int> globalIndexByRef)
        {
            bool owned = Context.OwnedInputs?[lane] ?? Context.OwnsResults;
            int[] localToGlobal = null;
            if (imageList != null && imageList.Count > 0)
            {
                localToGlobal = new int[imageList.Count];
                for (int i = 0; i < localToGlobal.Length; i++) localToGlobal[i] = -1;

                for (int i = 0; i < imageList.Count; i++)
                {
                    var im = imageList[i];
                    if (im == null) continue;

                    int globalIdx;
                    if (im.ImageId > 0 && globalIndexByImageId.TryGetValue(im.ImageId, out globalIdx))
                    {
                    }
                    else if (!globalIndexByRef.TryGetValue(im, out globalIdx))
                    {
                        globalIdx = mergedImages.Count;
                        if (im.ImageId > 0) globalIndexByImageId[im.ImageId] = globalIdx;
                        globalIndexByRef[im] = globalIdx;
                        mergedImages.Add(im);
                    }
                    localToGlobal[i] = globalIdx;
                }
            }

            if (resultList == null || resultList.Count == 0) return;
            var matcher = (imageList != null && imageList.Count > 0) ? MatchChannel(imageList) : null;

            for (int i = 0; i < resultList.Count; i++)
            {
                var token = resultList[i];
                if (!(token is JObject r)) continue;

                if (owned) resultList[i] = null;
                if (!FlowIndex.IsLocalEntry(r))
                {
                    mergedResults.Add(r.Parent != null ? r.DeepClone() : r);
                    continue;
                }

                var outEntry = owned ? r : (JObject)r.DeepClone();
                long eid = FlowIndex.ParsePositiveImageId(outEntry["image_id"]);
                int globalIdx = -1;
                long matchedImageId = eid;
                ModuleImage matchedImage = null;

                if (matcher != null)
                {
                    int pos = matcher.MatchPos(outEntry, strictId: eid > 0, foldIndices: true);
                    if (pos >= 0 && localToGlobal != null)
                    {
                        int srcPos = matcher.SourcePositions[pos];
                        if (srcPos >= 0 && srcPos < localToGlobal.Length && localToGlobal[srcPos] >= 0)
                        {
                            globalIdx = localToGlobal[srcPos];
                            matchedImage = imageList[srcPos];
                            if (matchedImageId <= 0 && matchedImage != null && matchedImage.ImageId > 0)
                            {
                                matchedImageId = matchedImage.ImageId;
                            }
                        }
                    }
                }
                if (globalIdx < 0 && eid > 0 && globalIndexByImageId.TryGetValue(eid, out int mappedById))
                {
                    globalIdx = mappedById;
                    matchedImage = mergedImages[globalIdx];
                }
                if (globalIdx < 0 && eid <= 0 && imageList != null && imageList.Count == 1 &&
                    localToGlobal != null && localToGlobal.Length == 1 && localToGlobal[0] >= 0)
                {
                    globalIdx = localToGlobal[0];
                    matchedImage = imageList[0];
                    if (matchedImage != null && matchedImage.ImageId > 0)
                    {
                        matchedImageId = matchedImage.ImageId;
                    }
                }

                if (globalIdx >= 0)
                {
                    outEntry["index"] = globalIdx;
                }
                if (matchedImageId > 0)
                {
                    outEntry["image_id"] = matchedImageId;
                }
                if (outEntry["origin_index"] == null || outEntry["origin_index"].Type == JTokenType.Null)
                {
                    if (matchedImage != null)
                    {
                        outEntry["origin_index"] = matchedImage.OriginalIndex;
                    }
                    else if (outEntry["index"] != null)
                    {
                        outEntry["origin_index"] = FlowIndex.ParseInt(outEntry["index"], 0);
                    }
                }

                mergedResults.Add(outEntry);
            }
        }
    }

    /// <summary>
    /// 模块名称：结果标签合并
    /// 对齐 Python: post_process/result_label_merge
    /// - 输入两路 (image, results)，要求是同一组图像
    /// - 输出 image 透传第 2 路；results 以第 2 路为基准
    /// - 将第 2 路 local 条目中的 category_name 改为：
    ///   first_label + fixed_text + second_label
    /// </summary>
    public class ResultLabelMerge : BaseModule
    {
        static ResultLabelMerge()
        {
            ModuleRegistry.Register("post_process/result_label_merge", typeof(ResultLabelMerge));
            ModuleRegistry.Register("features/result_label_merge", typeof(ResultLabelMerge));
        }

        public ResultLabelMerge(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var imagesA = imageList ?? new List<ModuleImage>();
            var resultsA = resultList ?? new JArray();

            // Python 侧第二路来自 extra_inputs_in[1]；C# 执行器中的扩展路仅包含“额外输入”，
            // 因此这里取 ExtraInputsIn[0] 作为第二路。
            var pair1 = (ExtraInputsIn != null && ExtraInputsIn.Count > 0) ? ExtraInputsIn[0] : null;
            var imagesB = pair1 != null ? (pair1.ImageList ?? new List<ModuleImage>()) : new List<ModuleImage>();
            var resultsB = pair1 != null ? (pair1.ResultList ?? new JArray()) : new JArray();

            if (imagesA.Count == 0 && resultsA.Count == 0 && imagesB.Count == 0 && resultsB.Count == 0)
            {
                return new ModuleIO(new List<ModuleImage>(), new JArray());
            }

            if (imagesB.Count == 0)
            {
                throw new InvalidOperationException("结果标签合并需要第2路输入（image_2/results_2）。");
            }

            var relations = GetFlowRelations();
            relations.RegisterImages(imagesA);
            relations.RegisterImages(imagesB);

            if (imagesA.Count > 0 && !relations.AreGroupsRelated(imagesA, imagesB))
            {
                if (imagesA.Count != imagesB.Count)
                {
                    throw new InvalidOperationException(
                        string.Format("两路输入图像数量不一致: {0} vs {1}", imagesA.Count, imagesB.Count)
                    );
                }
                for (int i = 0; i < imagesA.Count; i++)
                {
                    if (!ImageSignature(imagesA[i]).Equals(ImageSignature(imagesB[i])))
                    {
                        throw new InvalidOperationException(string.Format("两路输入图像来源不一致，index={0}", i));
                    }
                }
            }

            string fixedText = GetPropertyString("fixed_text", string.Empty);
            bool useTop1 = GetPropertyBool("use_first_score_top1", true);

            var lookupA = LookupResults(resultsA, imagesA, allowParent: true);
            var outResults = new JArray();
            foreach (var token in resultsB)
            {
                var entry = token as JObject;
                if (entry == null || !FlowIndex.IsLocalEntry(entry))
                {
                    outResults.Add(token);
                    continue;
                }

                string prefix = string.Empty;
                var matchedA = lookupA.MatchEntries(entry, images: imagesB);
                for (int mi = 0; mi < matchedA.Count; mi++)
                {
                    string candidate = PickFirstLabel(matchedA[mi]["sample_results"] as JArray, useTop1);
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        prefix = candidate;
                        break;
                    }
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null || string.IsNullOrEmpty(prefix))
                {
                    outResults.Add(entry);
                    continue;
                }

                var newDets = new JArray();
                foreach (var dToken in dets)
                {
                    var d = dToken as JObject;
                    if (d == null)
                    {
                        newDets.Add(dToken);
                        continue;
                    }

                    var cat = d["category_name"]?.ToString();
                    if (cat == null)
                    {
                        newDets.Add(d);
                        continue;
                    }

                    var d2 = (JObject)d.DeepClone();
                    d2["category_name"] = prefix + fixedText + cat;
                    newDets.Add(d2);
                }

                var e2 = (JObject)entry.DeepClone();
                e2["sample_results"] = newDets;
                outResults.Add(e2);
            }

            return new ModuleIO(imagesB, outResults);
        }

        private string GetPropertyString(string key, string defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                return v.ToString();
            }
            return defaultValue;
        }

        private bool GetPropertyBool(string key, bool defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b) return b;
                if (bool.TryParse(v.ToString(), out bool pb)) return pb;
            }
            return defaultValue;
        }

        private static int SafeInt(JToken token, int defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try { return token.Value<int>(); } catch { return defaultValue; }
        }

        private static double SafeScore(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0.0;
            try { return token.Value<double>(); } catch { return 0.0; }
        }

        private static string PickFirstLabel(JArray dets, bool useTop1)
        {
            if (dets == null || dets.Count == 0) return null;
            var candidates = new List<JObject>();
            foreach (var dToken in dets)
            {
                var d = dToken as JObject;
                if (d == null) continue;
                if (d["category_name"] == null || d["category_name"].Type != JTokenType.String) continue;
                candidates.Add(d);
            }
            if (candidates.Count == 0) return null;

            if (!useTop1)
            {
                return candidates[0].Value<string>("category_name");
            }

            JObject top = candidates[0];
            double topScore = SafeScore(top["score"]);
            for (int i = 1; i < candidates.Count; i++)
            {
                var cur = candidates[i];
                double curScore = SafeScore(cur["score"]);
                if (curScore > topScore)
                {
                    top = cur;
                    topScore = curScore;
                }
            }
            return top.Value<string>("category_name");
        }

        private static string ImageSignature(ModuleImage im)
        {
            if (im == null) return "null";
            string ts = string.Empty;
            try
            {
                ts = im.TransformState != null ? JObject.FromObject(im.TransformState.ToDict()).ToString(Newtonsoft.Json.Formatting.None) : string.Empty;
            }
            catch
            {
                ts = string.Empty;
            }
            return string.Format("module|{0}|{1}", im.OriginalIndex, ts);
        }
    }

    /// <summary>
    /// 模块名称：跨模型标签合并
    /// 对齐 Python: post_process/cross_model_label_merge
    /// </summary>
    public class CrossModelLabelMerge : BaseModule
    {
        static CrossModelLabelMerge()
        {
            ModuleRegistry.Register("post_process/cross_model_label_merge", typeof(CrossModelLabelMerge));
            ModuleRegistry.Register("features/cross_model_label_merge", typeof(CrossModelLabelMerge));
        }

        public CrossModelLabelMerge(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        protected override bool PreserveInputImages { get { return true; } }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            if (items == null || items.Count == 0 || ExtraInputsIn == null || ExtraInputsIn.Count == 0)
            {
                return items ?? new List<FlowItem>();
            }

            string fixedText = "";
            if (Properties != null && Properties.TryGetValue("fixed_text", out object ftObj) && ftObj != null)
            {
                fixedText = ftObj.ToString() ?? "";
            }

            var otherLookups = new List<FlowResultLookup>();
            foreach (var ch in ExtraInputsIn)
            {
                if (ch == null) continue;
                otherLookups.Add(LookupResults(
                    ch.ResultList ?? new JArray(),
                    ch.ImageList ?? new List<ModuleImage>(),
                    allowParent: false,
                    allowLegacyFallback: false));
            }
            if (otherLookups.Count == 0) return items;

            var outItems = new List<FlowItem>(items.Count);
            foreach (var item in items)
            {
                if (!item.HasLocalEntry)
                {
                    outItems.Add(item);
                    continue;
                }

                string baseLabel = ExtractFirstCategoryName(item.RawEntry);
                if (string.IsNullOrEmpty(baseLabel))
                {
                    outItems.Add(item);
                    continue;
                }

                var suffixes = new List<string>();
                double? snapDeltaRad = null;
                bool hasSnapDelta = item.RawEntry != null && item.RawEntry.Property("angle_snap_delta_rad") != null;
                for (int i = 0; i < otherLookups.Count; i++)
                {
                    var matched = otherLookups[i].MatchEntries(item);
                    for (int mi = 0; mi < matched.Count; mi++)
                    {
                        if (!hasSnapDelta && !snapDeltaRad.HasValue)
                        {
                            var deltaTok = matched[mi]?["angle_snap_delta_rad"];
                            if (deltaTok != null && (deltaTok.Type == JTokenType.Integer || deltaTok.Type == JTokenType.Float))
                            {
                                double v = deltaTok.Value<double>();
                                if (!double.IsNaN(v) && !double.IsInfinity(v) && v != 0.0)
                                    snapDeltaRad = v;
                            }
                        }
                        string suffix = ExtractFirstCategoryName(matched[mi]);
                        if (!string.IsNullOrEmpty(suffix))
                        {
                            suffixes.Add(suffix);
                            break;
                        }
                    }
                }

                if (suffixes.Count == 0 && !snapDeltaRad.HasValue)
                {
                    outItems.Add(item);
                    continue;
                }

                string mergedLabel = suffixes.Count > 0 ? MergeCategoryNames(baseLabel, suffixes, fixedText) : baseLabel;
                bool changed = false;
                JObject metaUpdates = null;
                if (suffixes.Count > 0 && item.RawEntry != null && item.RawEntry["category_name"] != null &&
                    item.RawEntry["category_name"].Type == JTokenType.String)
                {
                    metaUpdates = new JObject { ["category_name"] = mergedLabel };
                    changed = true;
                }
                if (snapDeltaRad.HasValue)
                {
                    if (metaUpdates == null) metaUpdates = new JObject();
                    metaUpdates["angle_snap_delta_rad"] = snapDeltaRad.Value;
                    changed = true;
                }

                var newDets = new List<JToken>(item.Results.Count);
                for (int di = 0; di < item.Results.Count; di++)
                {
                    var det = item.Results[di] as JObject;
                    if (det != null)
                    {
                        bool needLabel = suffixes.Count > 0 && det["category_name"] != null && det["category_name"].Type == JTokenType.String;
                        if (needLabel || snapDeltaRad.HasValue)
                        {
                            var detCopy = (JObject)det.DeepClone();
                            bool detChanged = false;
                            if (needLabel)
                            {
                                detCopy["category_name"] = mergedLabel;
                                detChanged = true;
                            }
                            if (snapDeltaRad.HasValue && ImageAngle.SnapRotatedBbox(detCopy, snapDeltaRad.Value, Context?.Masks))
                                detChanged = true;
                            if (detChanged)
                            {
                                newDets.Add(detCopy);
                                changed = true;
                            }
                            else
                            {
                                newDets.Add(item.Results[di]);
                            }
                        }
                        else
                        {
                            newDets.Add(item.Results[di]);
                        }
                    }
                    else
                    {
                        newDets.Add(item.Results[di]);
                    }
                }

                outItems.Add(changed ? item.WithResults(newDets, metaUpdates) : item);
            }

            return outItems;
        }

        private static string ExtractFirstCategoryName(JObject entry)
        {
            if (entry == null) return null;

            string entryName = ValidCategoryName(entry["category_name"]);
            if (entryName != null) return entryName;

            var dets = entry["sample_results"] as JArray;
            if (dets == null) return null;

            foreach (var detToken in dets)
            {
                var det = detToken as JObject;
                if (det == null) continue;

                string detName = ValidCategoryName(det["category_name"]);
                if (detName != null) return detName;
            }

            return null;
        }

        private static string ValidCategoryName(JToken token)
        {
            if (token == null || token.Type != JTokenType.String) return null;
            string value = token.Value<string>();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string MergeCategoryNames(string baseName, List<string> suffixes, string fixedText)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(baseName);
            foreach (var s in suffixes)
            {
                if (!string.IsNullOrEmpty(s))
                {
                    sb.Append(fixedText);
                    sb.Append(s);
                }
            }
            return sb.ToString();
        }
    }
}
