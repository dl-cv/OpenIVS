using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace DlcvModules
{
    /// <summary>按原图汇总类别面积，指定阈值时附加判定。</summary>
    public class CategoryArea : BaseModule
    {
        static CategoryArea()
        {
            ModuleRegistry.Register("post_process/category_area", typeof(CategoryArea));
        }

        public CategoryArea(int nodeId, string title = null, Dictionary<string, object> properties = null,
            ExecutionContext context = null) : base(nodeId, title, properties, context) { }

        private double? Threshold(string name)
        {
            var token = OriginalImageClassification.Property(Properties, name, null);
            if (token == null || token.Type == JTokenType.Null ||
                (token.Type == JTokenType.String && string.IsNullOrWhiteSpace((string)token))) return null;
            if (!OriginalImageClassification.TryNumber(token, out double value) || value < 0)
                throw new ArgumentException(name + " 必须为非负有限数值或留空");
            return value;
        }

        private static string FormatNumber(double value)
        {
            return value == 0 ? "0" : value.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');
        }

        private static string Category(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "";
            return token.Type == JTokenType.Float ? FormatNumber((double)token) : token.ToString().Trim();
        }

        private static double DetectionArea(JObject det)
        {
            double area = FlowIndex.ParseDouble(det["area"], -1);
            if (area > 0) return area;
            double mask = FlowIndex.ParseDouble(det["mask_area"]);
            if (mask > 0) return mask;
            if (det["mask_rle"] is JObject rle)
            {
                mask = MaskRleUtils.CalculateMaskArea(rle);
                if (mask > 0 && OriginalImageClassification.Finite(mask)) return mask;
            }
            if (area == 0) return 0;

            var box = det["bbox"];
            if (box is JArray array && (array.Count == 4 || array.Count == 5))
                return Math.Max(0, FlowIndex.ParseDouble(array[2])) * Math.Max(0, FlowIndex.ParseDouble(array[3]));
            if (!(box is JObject obj)) return 0;
            if (OriginalImageClassification.TryNumber(obj["x1"], out double x1) &&
                OriginalImageClassification.TryNumber(obj["y1"], out double y1) &&
                OriginalImageClassification.TryNumber(obj["x2"], out double x2) &&
                OriginalImageClassification.TryNumber(obj["y2"], out double y2))
                return Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
            return Math.Max(0, FlowIndex.ParseDouble(obj["w"])) * Math.Max(0, FlowIndex.ParseDouble(obj["h"]));
        }

        private static IEnumerable<List<JObject>> GroupByOrigin(List<ModuleImage> images, JArray results)
        {
            var groups = new Dictionary<int, List<JObject>>();
            var ordered = new List<List<JObject>>();
            int Origin(int i) => images[i]?.OriginalIndex >= 0 ? images[i].OriginalIndex : i;

            foreach (var entry in results.OfType<JObject>().Where(FlowIndex.IsLocalEntry))
            {
                var origin = entry["origin_index"];
                int key = FlowIndex.ParseInt(origin);
                if (key < 0)
                {
                    key = FlowIndex.ParseInt(entry["index"]);
                    if ((origin == null || origin.Type == JTokenType.Null) && key >= 0 && key < images.Count)
                        key = Origin(key);
                }
                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = group = new List<JObject>();
                    ordered.Add(group);
                }
                group.Add(entry);
            }

            for (int i = 0; i < images.Count; i++)
            {
                int key = Origin(i);
                if (groups.ContainsKey(key)) continue;
                var empty = FlowIndex.MakeLocalResult(images[i], new JArray(), i, originIndex: key);
                results.Add(empty);
                groups[key] = new List<JObject> { empty };
                ordered.Add(groups[key]);
            }
            return ordered;
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = (JArray)resultList?.DeepClone() ?? new JArray();
            string category = Category(OriginalImageClassification.Property(Properties, "category_name", null));
            double? min = Threshold("min_area"), max = Threshold("max_area");
            if (min > max) throw new ArgumentException("min_area 必须小于等于 max_area");
            bool check = min.HasValue || max.HasValue;
            string label = category == "" ? "全部类别" : "类别" + category;
            bool allOk = true;
            var allReasons = new List<string>();
            ScalarOutputsByName.Clear();

            foreach (var group in GroupByOrigin(images, results))
            {
                double total = 0;
                var areas = new JObject();
                foreach (var entry in group)
                {
                    var extra = entry["extra_info"];
                    if (extra == null || extra.Type == JTokenType.Null) entry["extra_info"] = new JObject();
                    else if (!(extra is JObject)) throw new ArgumentException("extra_info 必须为对象");
                    else if (extra["category_areas"] is JObject previous)
                        foreach (var item in previous.Properties()) areas[item.Name] = item.Value;

                    if (!(entry["sample_results"] is JArray samples)) continue;
                    foreach (var det in samples.OfType<JObject>())
                        if (category == "" || Category(det["category_name"]) == category)
                            total += DetectionArea(det);
                }

                areas[category == "" ? "*" : category] = total;
                foreach (var entry in group)
                {
                    entry["extra_info"]["category_area"] = total;
                    entry["extra_info"]["category_areas"] = areas.DeepClone();
                }
                if (!check) continue;

                bool ok = !group.Any(entry => entry["ok"]?.Type == JTokenType.Boolean && !(bool)entry["ok"]);
                var reasons = group.SelectMany(entry => entry["reason"] as JArray ?? new JArray(entry["reason"]))
                    .Select(item => item.ToString()).Where(text => text.Length > 0).Distinct().ToList();
                if (total < min || total > max)
                {
                    ok = false;
                    string limit = total < min ? " < 最小阈值 " + FormatNumber(min.Value) : " > 最大阈值 " + FormatNumber(max.Value);
                    string reason = label + "总面积为 " + FormatNumber(total) + limit;
                    if (!reasons.Contains(reason)) reasons.Add(reason);
                }
                foreach (var entry in group)
                {
                    entry["ok"] = ok;
                    entry["reason"] = reasons.Count == 0 ? (JToken)JValue.CreateNull() : new JArray(reasons);
                }
                allOk &= ok;
                allReasons.AddRange(reasons);
            }

            if (check)
            {
                ScalarOutputsByName["ok"] = allOk;
                ScalarOutputsByName["reason"] = string.Join("; ", allReasons.Distinct());
            }
            return new ModuleIO(images, results);
        }
    }
}
