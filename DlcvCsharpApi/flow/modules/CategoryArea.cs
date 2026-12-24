using System;
using System.Collections.Generic;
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
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.String)
            {
                string text = ((string)token).Trim();
                if (text.Length == 0) return null;
                // .NET Framework 的浮点解析允许末尾空字符。
                if (text.Any(c => c == '\0' || c > 127 || c == '_'))
                    throw new ArgumentException(name + " 必须为非负有限数值或留空");
                token = text;
            }
            double value = FlowIndex.ParseDouble(token, -1);
            if (value < 0) throw new ArgumentException(name + " 必须为非负有限数值或留空");
            return value;
        }

        private static string FormatNumber(double value)
        {
            if (value == 0) return "0";
            string text = CategoryBlock.PythonFloat(value);
            return text.EndsWith(".0", StringComparison.Ordinal) ? text.Substring(0, text.Length - 2) : text;
        }

        private static string Category(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "";
            return token.Type == JTokenType.Float ? FormatNumber((double)token) : token.ToString().Trim();
        }

        private static double BoxArea(JToken box)
        {
            double width, height;
            if (box is JArray array && (array.Count == 4 || array.Count == 5))
            {
                // OpenIVS 普通框和旋转框的第 3、4 个分量均为宽高。
                width = FlowIndex.ParseDouble(array[2]);
                height = FlowIndex.ParseDouble(array[3]);
            }
            else if (box is JObject obj)
            {
                if (obj["x1"] != null && obj["y1"] != null && obj["x2"] != null && obj["y2"] != null)
                {
                    width = FlowIndex.ParseDouble(obj["x2"], double.NaN) - FlowIndex.ParseDouble(obj["x1"], double.NaN);
                    height = FlowIndex.ParseDouble(obj["y2"], double.NaN) - FlowIndex.ParseDouble(obj["y1"], double.NaN);
                }
                else
                {
                    width = FlowIndex.ParseDouble(obj["w"]);
                    height = FlowIndex.ParseDouble(obj["h"]);
                }
            }
            else return 0;
            return width > 0 && height > 0 && OriginalImageClassification.Finite(width * height) ? width * height : 0;
        }

        // 无效掩膜和合法的全背景掩膜必须区分，后者直接贡献 0。
        private static double? MaskArea(JObject det)
        {
            if (det["mask_array"] is JToken mask && mask.Type != JTokenType.Null)
            {
                if (!(mask is JArray rows) || !(rows.First is JArray first) || first.Count == 0) return null;
                long pixels = 0;
                foreach (var item in rows)
                {
                    if (!(item is JArray row) || row.Count != first.Count) return null;
                    foreach (var pixel in row)
                    {
                        if (pixel.Type != JTokenType.Integer) return null;
                        int value = FlowIndex.ParseInt(pixel);
                        if (value < 0 || value > 255) return null;
                        if (value > 127) pixels++;
                    }
                }
                double box = BoxArea(det["bbox"]);
                return box > 0 ? pixels * (box / ((long)rows.Count * first.Count)) : pixels;
            }

            if (!(det["mask_rle"] is JObject rle) || !(rle["runs"] is JArray runs) ||
                rle["width"]?.Type != JTokenType.Integer || rle["height"]?.Type != JTokenType.Integer) return null;
            int w = FlowIndex.ParseInt(rle["width"]), h = FlowIndex.ParseInt(rle["height"]);
            if (w <= 0 || h <= 0 || w > 32766 || h > 32766 || w * h > 16 * 1024 * 1024) return null;
            int remaining = w * h, area = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                if (runs[i].Type != JTokenType.Integer) return null;
                int n = FlowIndex.ParseInt(runs[i]);
                if (n < 0 || n > remaining || (i > 0 && n == 0)) return null;
                remaining -= n;
                if (i % 2 == 1) area += n;
            }
            return remaining == 0 ? (double?)area : null;
        }

        private static double DetectionArea(JObject det)
        {
            double area = FlowIndex.ParseDouble(det["area"], -1);
            if (area > 0) return area;
            double mask = FlowIndex.ParseDouble(det["mask_area"]);
            if (mask > 0) return mask;
            return MaskArea(det) ?? (area == 0 ? 0 : BoxArea(det["bbox"]));
        }

        private static bool NonFinite(JToken value)
        {
            return value?.Type == JTokenType.Float && !OriginalImageClassification.Finite((double)value);
        }

        private List<List<JObject>> GroupByOrigin(List<ModuleImage> images, JArray results)
        {
            var matcher = MatchChannel(images);
            var sources = new Dictionary<object, List<JObject>>(ReferenceEqualityComparer<object>.Instance);
            var unbound = new Dictionary<(bool byId, long key), List<JObject>>();
            var ordered = new List<List<JObject>>();
            object Source(ModuleImage image) => (object)image.OriginalImage ?? image;

            foreach (var entry in results.OfType<JObject>())
            {
                if (entry["type"]?.Type != JTokenType.String || (string)entry["type"] != "local") continue;
                int pos = matcher.BindOriginalPosition(entry);
                List<JObject> group;
                if (pos >= 0)
                {
                    var source = Source(matcher.Wrappers[pos]);
                    if (!sources.TryGetValue(source, out group)) sources[source] = group = new List<JObject>();
                }
                else
                {
                    int origin = FlowIndex.ParseInt(entry["origin_index"]);
                    long id = FlowIndex.ParsePositiveImageId(entry["image_id"]);
                    bool byId = origin < 0 && id > 0;
                    var key = (byId, byId ? id : origin >= 0 ? origin : Math.Max(-1, FlowIndex.ParseInt(entry["index"])));
                    if (!unbound.TryGetValue(key, out group)) unbound[key] = group = new List<JObject>();
                }
                if (group.Count == 0) ordered.Add(group);
                group.Add(entry);
            }

            for (int pos = 0; pos < matcher.Wrappers.Count; pos++)
            {
                var image = matcher.Wrappers[pos];
                var source = Source(image);
                if (sources.ContainsKey(source)) continue;
                int index = matcher.SourcePositions[pos];
                var empty = FlowIndex.MakeLocalResult(image, new JArray(), index,
                    originIndex: image.OriginalIndex >= 0 ? image.OriginalIndex : index);
                results.Add(empty);
                sources[source] = new List<JObject> { empty };
                ordered.Add(sources[source]);
            }
            return ordered;
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            ScalarOutputsByName.Clear();
            string category = Category(OriginalImageClassification.Property(Properties, "category_name", null));
            double? min = Threshold("min_area"), max = Threshold("max_area");
            if (min > max) throw new ArgumentException("min_area 必须小于等于 max_area");
            bool check = min.HasValue || max.HasValue;
            string label = category == "" ? "全部类别" : "类别" + category;
            bool allOk = true;
            var allReasons = new List<string>();
            var results = resultList ?? new JArray();
            if (resultList != null && Context?.OwnsResults != true) results = (JArray)resultList.DeepClone();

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
                    for (int i = 0; i < samples.Count;)
                    {
                        if (!(samples[i] is JObject det)) { samples.RemoveAt(i); continue; }
                        i++;
                        if (NonFinite(det["area"])) det.Remove("area");
                        var box = det["bbox"];
                        if ((box is JArray coords && coords.Any(NonFinite)) ||
                            (box is JObject rect && rect.Properties().Any(p => NonFinite(p.Value)))) det.Remove("bbox");
                        if (category == "" || Category(det["category_name"]) == category) total += DetectionArea(det);
                    }
                }

                if (!OriginalImageClassification.Finite(total)) throw new ArgumentException("类别总面积超出有限数值范围");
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
