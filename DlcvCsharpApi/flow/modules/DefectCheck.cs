using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace DlcvModules
{
    /// <summary>
    /// post_process/defect_check：仅判定是否存在检出结果，有结果即 NG，无结果即 OK。
    /// </summary>
    public class DefectCheck : BaseModule
    {
        static DefectCheck()
        {
            ModuleRegistry.Register("post_process/defect_check", typeof(DefectCheck));
        }

        public DefectCheck(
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
            var results = resultList ?? new JArray();

            var groups = new Dictionary<int, List<JObject>>();
            var groupOrder = new List<int>();

            foreach (JToken token in results)
            {
                var entry = token as JObject;
                if (entry == null || !string.Equals(entry["type"]?.ToString(), "local", StringComparison.Ordinal))
                {
                    continue;
                }

                int key = ResolveGroupKey(entry);
                if (!groups.TryGetValue(key, out List<JObject> entries))
                {
                    entries = new List<JObject>();
                    groups[key] = entries;
                    groupOrder.Add(key);
                }
                entries.Add(entry);
            }

            if (images.Count > 0)
            {
                EnsureMissingImageEntries(images, results, groups, groupOrder);
            }

            bool allOk = true;
            var allReasons = new List<string>();

            for (int groupIndex = 0; groupIndex < groupOrder.Count; groupIndex++)
            {
                List<JObject> entries = groups[groupOrder[groupIndex]];
                int detCount = CountDetections(entries);
                bool existingFailed = false;
                var combinedReasons = CollectExistingReasons(entries, out existingFailed);

                bool moduleOk = detCount == 0;
                bool groupOk = moduleOk && !existingFailed;
                if (!moduleOk)
                {
                    AddUnique(combinedReasons, "检测到 " + detCount + " 个缺陷");
                }

                for (int i = 0; i < entries.Count; i++)
                {
                    JObject entry = entries[i];
                    entry["ok"] = groupOk;
                    entry["reason"] = combinedReasons.Count > 0
                        ? (JToken)new JArray(combinedReasons)
                        : JValue.CreateNull();
                }

                if (!groupOk)
                {
                    allOk = false;
                }
                for (int reasonIndex = 0; reasonIndex < combinedReasons.Count; reasonIndex++)
                {
                    AddUnique(allReasons, combinedReasons[reasonIndex]);
                }
            }

            ScalarOutputsByName["ok"] = allOk;
            ScalarOutputsByName["reason"] = allReasons.Count > 0
                ? string.Join("; ", allReasons)
                : string.Empty;

            return new ModuleIO(images, results);
        }

        private static void EnsureMissingImageEntries(
            List<ModuleImage> images,
            JArray results,
            Dictionary<int, List<JObject>> groups,
            List<int> groupOrder)
        {
            for (int i = 0; i < images.Count; i++)
            {
                ModuleImage wrap = images[i];
                int originIndex = wrap != null && wrap.OriginalIndex >= 0 ? wrap.OriginalIndex : i;
                if (groups.ContainsKey(originIndex) || groups.ContainsKey(i))
                {
                    continue;
                }

                var emptyEntry = new JObject
                {
                    ["type"] = "local",
                    ["index"] = i,
                    ["origin_index"] = originIndex,
                    ["transform"] = wrap != null && wrap.TransformState != null
                        ? JObject.FromObject(wrap.TransformState.ToDict())
                        : (JToken)JValue.CreateNull(),
                    ["sample_results"] = new JArray(),
                    ["ok"] = JValue.CreateNull(),
                    ["reason"] = JValue.CreateNull()
                };
                results.Add(emptyEntry);
                var list = new List<JObject> { emptyEntry };
                groups[originIndex] = list;
                groupOrder.Add(originIndex);
            }
        }

        private static int CountDetections(List<JObject> entries)
        {
            int count = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var sampleResults = entries[i]["sample_results"] as JArray;
                if (sampleResults == null)
                {
                    continue;
                }
                for (int j = 0; j < sampleResults.Count; j++)
                {
                    if (sampleResults[j] is JObject)
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        private static List<string> CollectExistingReasons(List<JObject> entries, out bool existingFailed)
        {
            existingFailed = false;
            var reasons = new List<string>();
            for (int i = 0; i < entries.Count; i++)
            {
                JObject entry = entries[i];
                bool? okValue = ReadNullableBool(entry["ok"]);
                if (okValue.HasValue && !okValue.Value)
                {
                    existingFailed = true;
                }

                JToken reasonToken = entry["reason"];
                if (reasonToken == null || reasonToken.Type == JTokenType.Null)
                {
                    continue;
                }

                var array = reasonToken as JArray;
                if (array != null)
                {
                    for (int j = 0; j < array.Count; j++)
                    {
                        JToken item = array[j];
                        if (item != null && item.Type != JTokenType.Null)
                        {
                            string text = item.ToString();
                            if (!string.IsNullOrEmpty(text))
                            {
                                AddUnique(reasons, text);
                            }
                        }
                    }
                }
                else
                {
                    string text = reasonToken.ToString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        AddUnique(reasons, text);
                    }
                }
            }
            return reasons;
        }

        private static int ResolveGroupKey(JObject entry)
        {
            int originIndex = ReadNonNegativeInt(entry["origin_index"]);
            if (originIndex >= 0) return originIndex;
            int index = ReadNonNegativeInt(entry["index"]);
            return index >= 0 ? index : -1;
        }

        private static int ReadNonNegativeInt(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                return -1;
            }
            try
            {
                int value = token.Value<int>();
                return value >= 0 ? value : -1;
            }
            catch
            {
                return -1;
            }
        }

        private static bool? ReadNullableBool(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            try { return token.Value<bool>(); } catch { return null; }
        }

        private static void AddUnique(List<string> values, string value)
        {
            if (!values.Contains(value)) values.Add(value);
        }
    }
}
