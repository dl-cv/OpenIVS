using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace DlcvModules
{
    /// <summary>
    /// 模块名称：类别继承（post_process/result_category_override）
    /// 按唯一图像索引与同源关系将第二路结果的类别名覆盖到主结果，保持原有界面与历史连法兼容。
    /// </summary>
    public class ResultCategoryOverride : BaseModule
    {
        protected override bool PreserveInputImages { get { return true; } }

        static ResultCategoryOverride()
        {
            ModuleRegistry.Register("post_process/result_category_override", typeof(ResultCategoryOverride));
            ModuleRegistry.Register("features/result_category_override", typeof(ResultCategoryOverride));
        }

        public ResultCategoryOverride(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        private static string ValidCategoryName(JToken token)
        {
            if (token == null || token.Type != JTokenType.String) return null;
            string value = token.Value<string>();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string ExtractEntryCategoryName(JObject entry)
        {
            if (entry == null) return null;

            string entryName = ValidCategoryName(entry["category_name"]);
            if (entryName != null) return entryName;

            var dets = entry["sample_results"] as JArray;
            if (dets == null) return null;

            for (int i = 0; i < dets.Count; i++)
            {
                var det = dets[i] as JObject;
                if (det == null) continue;
                string detName = ValidCategoryName(det["category_name"]);
                if (detName != null) return detName;
            }
            return null;
        }

        private static List<JToken> OverrideSampleResults(List<JToken> sampleResults, string overrideName, out bool changed)
        {
            changed = false;
            var newSampleResults = new List<JToken>(sampleResults.Count);
            for (int i = 0; i < sampleResults.Count; i++)
            {
                var detToken = sampleResults[i];
                var det = detToken as JObject;
                if (det == null)
                {
                    newSampleResults.Add(detToken);
                    continue;
                }
                if (det["category_name"] != null && det["category_name"].Type == JTokenType.String)
                {
                    var detCopy = (JObject)det.DeepClone();
                    detCopy["category_name"] = overrideName;
                    newSampleResults.Add(detCopy);
                    changed = true;
                }
                else
                {
                    newSampleResults.Add(det);
                }
            }
            return newSampleResults;
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            var pair1 = (ExtraInputsIn != null && ExtraInputsIn.Count > 0) ? ExtraInputsIn[0] : null;
            var replaceResults = pair1?.ResultList;
            if (replaceResults == null || replaceResults.Count == 0)
            {
                return items;
            }

            var lookup = LookupResults(replaceResults, pair1.ImageList, allowParent: true);
            var outItems = new List<FlowItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!item.HasLocalEntry)
                {
                    outItems.Add(item);
                    continue;
                }

                string overrideName = null;
                var matchedList = lookup.MatchEntries(item);
                for (int mi = 0; mi < matchedList.Count; mi++)
                {
                    overrideName = ExtractEntryCategoryName(matchedList[mi]);
                    if (overrideName != null) break;
                }
                if (string.IsNullOrWhiteSpace(overrideName))
                {
                    outItems.Add(item);
                    continue;
                }

                bool changed = false;
                JObject metaUpdates = null;
                if (item.Meta["category_name"] != null && item.Meta["category_name"].Type == JTokenType.String)
                {
                    metaUpdates = new JObject { ["category_name"] = overrideName };
                    changed = true;
                }

                var newSamples = OverrideSampleResults(item.Results, overrideName, out bool sampleChanged);
                if (sampleChanged) changed = true;

                outItems.Add(changed ? item.WithResults(newSamples, metaUpdates) : item);
            }
            return outItems;
        }
    }
}
