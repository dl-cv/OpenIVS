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
    /// 模块名称：结果筛选
    /// 结果过滤：按 categories 将结果与图像分流为两路；第二路通过 ExtraOutputs[0] 暴露
    /// </summary>
    public class ResultFilter : BaseModule
    {
        private readonly HashSet<string> _keepSet;

        static ResultFilter()
        {
            ModuleRegistry.Register("post_process/result_filter", typeof(ResultFilter));
            ModuleRegistry.Register("features/result_filter", typeof(ResultFilter));
        }

        public ResultFilter(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _keepSet = new HashSet<string>(ReadCategories(), StringComparer.OrdinalIgnoreCase);
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            var mainItems = new List<FlowItem>();
            var altItems = new List<FlowItem>();
            bool hasPositive = false;

            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Image == null) continue;
                bool hadNullSamples = item.RawEntry != null &&
                    (item.RawEntry["sample_results"] == null || item.RawEntry["sample_results"].Type == JTokenType.Null);
                var sKeep = new List<JToken>();
                var sAlt = new List<JToken>();
                foreach (var sToken in item.Results)
                {
                    if (!(sToken is JObject s)) continue;
                    string cat = s["category_name"]?.ToString() ?? "";
                    if (_keepSet.Count == 0 || _keepSet.Contains(cat)) sKeep.Add(s);
                    else sAlt.Add(s);
                }

                if (sKeep.Count > 0 || hadNullSamples)
                {
                    mainItems.Add(item.WithResults(sKeep));
                    if (sKeep.Count > 0) hasPositive = true;
                }
                if (sAlt.Count > 0)
                {
                    altItems.Add(item.WithResults(sAlt));
                }
            }

            SetExtraItems(0, altItems, passthroughResults: new List<JToken>());
            ScalarOutputsByName["has_positive"] = hasPositive;
            return mainItems;
        }

        private List<string> ReadCategories()
        {
            var cats = new List<string>();
            if (Properties != null && Properties.TryGetValue("categories", out object v) && v is IEnumerable<object> objs)
            {
                foreach (var o in objs)
                {
                    if (o == null) continue;
                    var s = o.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) cats.Add(s);
                }
            }
            return cats;
        }
    }

    /// <summary>
    /// 模块名称：多类别筛选
    /// 按多个类别名将结果分流到多路输出，每路对应一个类别，最后一路输出“其他”。
    /// </summary>
    public class MultiCategoryFilter : BaseModule
    {
        private readonly List<string> _categories;
        private readonly Dictionary<string, int> _catLowerMap;

        static MultiCategoryFilter()
        {
            ModuleRegistry.Register("post_process/multi_category_filter", typeof(MultiCategoryFilter));
            ModuleRegistry.Register("features/multi_category_filter", typeof(MultiCategoryFilter));
        }

        public MultiCategoryFilter(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _categories = ReadCategories();
            _catLowerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _categories.Count; i++)
                _catLowerMap[_categories[i].ToLowerInvariant()] = i;
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            if (_categories.Count == 0)
            {
                ScalarOutputsByName["has_positive"] = false;
                SetExtraItems(0, new List<FlowItem>(), passthroughResults: new List<JToken>());
                return items;
            }

            var buckets = new List<FlowItem>[_categories.Count];
            for (int i = 0; i < _categories.Count; i++) buckets[i] = new List<FlowItem>();
            var othersBucket = new List<FlowItem>();

            foreach (var item in items)
            {
                if (!item.HasLocalEntry) continue;
                if (item.RawEntry != null &&
                    (item.RawEntry["sample_results"] == null || item.RawEntry["sample_results"].Type == JTokenType.Null))
                {
                    ActivePassthroughResults.Add(item.RawEntry);
                    continue;
                }

                var catDets = new Dictionary<int, List<JToken>>();
                var uncategorizedDets = new List<JToken>();
                foreach (var dToken in item.Results)
                {
                    if (!(dToken is JObject d)) continue;
                    var cn = d["category_name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(cn) || !_catLowerMap.TryGetValue(cn, out int catIdx))
                    {
                        uncategorizedDets.Add(d);
                        continue;
                    }
                    if (!catDets.TryGetValue(catIdx, out var list))
                    {
                        list = new List<JToken>();
                        catDets[catIdx] = list;
                    }
                    list.Add(d);
                }

                foreach (var kv in catDets)
                {
                    buckets[kv.Key].Add(item.WithResults(kv.Value));
                }
                if (uncategorizedDets.Count > 0)
                {
                    othersBucket.Add(item.WithResults(uncategorizedDets));
                }
            }

            for (int i = 1; i < _categories.Count; i++)
            {
                SetExtraItems(i - 1, buckets[i]);
            }
            SetExtraItems(_categories.Count - 1, othersBucket);

            bool hasAny = ActivePassthroughResults.Count > 0;
            for (int i = 0; i < buckets.Length && !hasAny; i++)
            {
                if (buckets[i].Count > 0) hasAny = true;
            }
            ScalarOutputsByName["has_positive"] = hasAny;
            return buckets[0];
        }

        private List<string> ReadCategories()
        {
            var cats = new List<string>();
            if (Properties != null && Properties.TryGetValue("categories", out object v) && v != null)
            {
                JArray ja = v as JArray;
                if (ja == null && !(v is string))
                {
                    try { ja = JArray.FromObject(v); } catch { }
                }
                if (ja != null)
                {
                    foreach (var o in ja)
                    {
                        if (o == null) continue;
                        var s = o.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(s)) cats.Add(s);
                    }
                }
            }
            return cats;
        }
    }

    /// <summary>
    /// 模块名称：结果过滤（高级）
    /// 高级结果过滤：支持按 bbox/rbox 的 w/h、bbox 面积、mask 面积过滤。
    /// 通过主通道输出通过项；通过 ExtraOutputs[0] 输出未通过项；同时保持图像一致。
    /// </summary>
    public class ResultFilterAdvanced : BaseModule
    {
        static ResultFilterAdvanced()
        {
            ModuleRegistry.Register("post_process/result_filter_advanced", typeof(ResultFilterAdvanced));
            ModuleRegistry.Register("features/result_filter_advanced", typeof(ResultFilterAdvanced));
        }

        public ResultFilterAdvanced(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            bool enableBBoxWh = ReadBool("enable_bbox_wh", false);
            bool enableRBoxWh = ReadBool("enable_rbox_wh", false);
            bool enableBBoxArea = ReadBool("enable_bbox_area", false);
            bool enableMaskArea = ReadBool("enable_mask_area", false);

            double? bboxWMin = ReadNullableDouble("bbox_w_min");
            double? bboxWMax = ReadNullableDouble("bbox_w_max");
            double? bboxHMin = ReadNullableDouble("bbox_h_min");
            double? bboxHMax = ReadNullableDouble("bbox_h_max");

            double? rboxWMin = ReadNullableDouble("rbox_w_min");
            double? rboxWMax = ReadNullableDouble("rbox_w_max");
            double? rboxHMin = ReadNullableDouble("rbox_h_min");
            double? rboxHMax = ReadNullableDouble("rbox_h_max");

            double? bboxAreaMin = ReadNullableDouble("bbox_area_min");
            double? bboxAreaMax = ReadNullableDouble("bbox_area_max");
            double? maskAreaMin = ReadNullableDouble("mask_area_min");
            double? maskAreaMax = ReadNullableDouble("mask_area_max");
            bool noFilter = !enableBBoxWh && !enableRBoxWh && !enableBBoxArea && !enableMaskArea;
            var maskAreaCache = enableMaskArea ? new Dictionary<JToken, double>(new JTokenEqualityComparer()) : null;

            var passItems = new List<FlowItem>();
            var failItems = new List<FlowItem>();

            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Image == null) continue;
                bool hadNullSamples = item.RawEntry != null &&
                    (item.RawEntry["sample_results"] == null || item.RawEntry["sample_results"].Type == JTokenType.Null);

                if (noFilter)
                {
                    if (item.Results.Count > 0 || hadNullSamples)
                    {
                        passItems.Add(item);
                    }
                    continue;
                }

                var passList = new List<JToken>();
                var failList = new List<JToken>();
                foreach (var token in item.Results)
                {
                    if (!(token is JObject s)) continue;
                    if (EvaluateAdvancedFilterPass(
                        s,
                        enableBBoxWh,
                        enableRBoxWh,
                        enableBBoxArea,
                        enableMaskArea,
                        bboxWMin,
                        bboxWMax,
                        bboxHMin,
                        bboxHMax,
                        rboxWMin,
                        rboxWMax,
                        rboxHMin,
                        rboxHMax,
                        bboxAreaMin,
                        bboxAreaMax,
                        maskAreaMin,
                        maskAreaMax,
                        maskAreaCache))
                    {
                        passList.Add(s);
                    }
                    else
                    {
                        failList.Add(s);
                    }
                }

                if (passList.Count > 0 || hadNullSamples)
                {
                    passItems.Add(item.WithResults(passList));
                }
                if (failList.Count > 0)
                {
                    failItems.Add(item.WithResults(failList));
                }
            }

            SetExtraItems(0, failItems, passthroughResults: new List<JToken>());
            return passItems;
        }

        private static bool EvaluateAdvancedFilterPass(
            JObject s,
            bool enableBBoxWh,
            bool enableRBoxWh,
            bool enableBBoxArea,
            bool enableMaskArea,
            double? bboxWMin,
            double? bboxWMax,
            double? bboxHMin,
            double? bboxHMax,
            double? rboxWMin,
            double? rboxWMax,
            double? rboxHMin,
            double? rboxHMax,
            double? bboxAreaMin,
            double? bboxAreaMax,
            double? maskAreaMin,
            double? maskAreaMax,
            Dictionary<JToken, double> maskAreaCache)
        {
            if (s == null) return false;

            bool withAngle = s.Value<bool?>("with_angle") ?? false;
            var bbox = s["bbox"] as JArray;
            double w = 0.0, h = 0.0;
            bool hasWH = false;
            if (bbox != null && bbox.Count >= 4)
            {
                try
                {
                    w = Math.Abs(bbox[2].Value<double>());
                    h = Math.Abs(bbox[3].Value<double>());
                    hasWH = true;
                }
                catch { hasWH = false; }
            }

            double bboxArea = hasWH ? (w * h) : 0.0;

            bool pass = true;
            if (enableBBoxWh && hasWH)
            {
                pass = pass && InRange(w, bboxWMin, bboxWMax) && InRange(h, bboxHMin, bboxHMax);
            }
            if (enableRBoxWh && hasWH && withAngle)
            {
                pass = pass && InRange(w, rboxWMin, rboxWMax) && InRange(h, rboxHMin, rboxHMax);
            }
            if (enableBBoxArea && hasWH)
            {
                pass = pass && InRange(bboxArea, bboxAreaMin, bboxAreaMax);
            }
            if (pass && enableMaskArea)
            {
                var maskToken = s["mask_rle"];
                double maskArea = 0.0;
                if (maskAreaCache != null && maskToken != null)
                {
                    if (!maskAreaCache.TryGetValue(maskToken, out maskArea))
                    {
                        maskArea = MaskRleUtils.CalculateMaskArea(maskToken);
                        maskAreaCache[maskToken] = maskArea;
                    }
                }
                else
                {
                    maskArea = MaskRleUtils.CalculateMaskArea(maskToken);
                }
                if (maskArea > 0)
                {
                    pass = pass && InRange(maskArea, maskAreaMin, maskAreaMax);
                }
            }

            return pass;
        }

        private static bool InRange(double v, double? minV, double? maxV)
        {
            if (minV.HasValue && v < minV.Value) return false;
            if (maxV.HasValue && v > maxV.Value) return false;
            return true;
        }

        private bool ReadBool(string key, bool dv)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                try { return Convert.ToBoolean(v); } catch { return dv; }
            }
            return dv;
        }

        private double? ReadNullableDouble(string key)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                double x;
                if (double.TryParse(v.ToString(), out x)) return x;
            }
            return null;
        }
    }

    /// <summary>
    /// 统计结果个数，并将完整输入分别输出到全部、通过、排除三组端口。
    /// 新配置使用 min_count/max_count 闭区间；旧配置存在 count_type/only_count 时保留原逻辑。
    /// </summary>
    public class CountResults : BaseModule
    {
        static CountResults()
        {
            ModuleRegistry.Register("post_process/count_results", typeof(CountResults));
            ModuleRegistry.Register("features/count_results", typeof(CountResults));
        }

        public CountResults(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            bool onlyLocal = ReadBoolValue("only_local", true);
            bool legacyConfig = Properties.ContainsKey("count_type") || Properties.ContainsKey("only_count");
            int defaultCount = legacyConfig ? 0 : 1;
            int minCount = ReadNonNegativeInt("min_count", defaultCount);
            int maxCount = ReadNonNegativeInt("max_count", defaultCount);

            if (!legacyConfig && minCount > maxCount)
            {
                throw new ArgumentException("min_count 必须小于等于 max_count");
            }

            int total = 0;
            foreach (JToken token in results)
            {
                var entry = token as JObject;
                if (entry == null) continue;
                bool isLocal = string.Equals((string)entry["type"], "local", StringComparison.Ordinal);
                if (onlyLocal && !isLocal) continue;

                if (isLocal)
                {
                    var detections = entry["sample_results"] as JArray;
                    if (detections != null)
                    {
                        total += detections.OfType<JObject>().Count();
                    }
                }
                else
                {
                    total++;
                }
            }

            bool ok;
            if (legacyConfig)
            {
                string countType = ReadText("count_type", "greater").Trim().ToLowerInvariant();
                int onlyCount = ReadNonNegativeInt("only_count", 0);
                if (countType == "equal") ok = total == onlyCount;
                else if (countType == "greater") ok = total > minCount;
                else if (countType == "less") ok = total < maxCount;
                else ok = total >= minCount;
            }
            else
            {
                ok = minCount <= total && total <= maxCount;
            }

            ScalarOutputsByName["count"] = total;
            ScalarOutputsByName["ok"] = ok;
            ExtraOutputs.Add(new ModuleChannel(
                ok ? images : new List<ModuleImage>(),
                ok ? results : new JArray()));
            ExtraOutputs.Add(new ModuleChannel(
                ok ? new List<ModuleImage>() : images,
                ok ? new JArray() : results));
            return new ModuleIO(images, results);
        }

        private bool ReadBoolValue(string key, bool defaultValue)
        {
            if (Properties.TryGetValue(key, out object value) && value != null)
            {
                try { return Convert.ToBoolean(value); } catch { }
            }
            return defaultValue;
        }

        private int ReadNonNegativeInt(string key, int defaultValue)
        {
            if (Properties.TryGetValue(key, out object value) && value != null)
            {
                try { return Math.Max(0, (int)Convert.ToDouble(value)); } catch { }
            }
            return Math.Max(0, defaultValue);
        }

        private string ReadText(string key, string defaultValue)
        {
            if (Properties.TryGetValue(key, out object value) && value != null)
            {
                return value.ToString();
            }
            return defaultValue;
        }
    }

    /// <summary>
    /// 模块名称：文本替换
    /// 特征/文本替换：根据映射表替换识别结果（category_name）中的字符或子串。
    /// 注册名：features/text_replacement
    /// properties:
    /// - mapping: Dict[string, string] 或 JSON 字符串，按 key->value 执行 str.Replace
    ///
    /// 行为：
    /// - 仅处理 type == "local" 的结果；图像透传不变；未配置或无效映射时直接透传。
    /// - 对每个 sample_result 的 category_name（字符串）进行多轮替换；若修改则写回。
    /// </summary>
    public class TextReplacement : BaseModule
    {
        private readonly Dictionary<string, string> _mapping;

        static TextReplacement()
        {
            ModuleRegistry.Register("post_process/text_replacement", typeof(TextReplacement));
            ModuleRegistry.Register("features/text_replacement", typeof(TextReplacement));
        }

        public TextReplacement(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _mapping = ReadMapping(Properties);
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            var mapping = _mapping;
            if (mapping == null || mapping.Count == 0)
            {
                // 无有效映射，直接透传
                return new ModuleIO(images, results);
            }

            var outResults = new JArray();

            foreach (var token in results)
            {
                var entry = token as JObject;
                if (entry == null)
                {
                    outResults.Add(token);
                    continue;
                }

                var typeStr = entry.Value<string>("type") ?? string.Empty;
                if (!string.Equals(typeStr, "local", StringComparison.OrdinalIgnoreCase))
                {
                    outResults.Add(entry);
                    continue;
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null)
                {
                    outResults.Add(entry);
                    continue;
                }

                bool entryModified = false;
                var newDets = new JArray();
                foreach (var dToken in dets)
                {
                    var d = dToken as JObject;
                    if (d == null)
                    {
                        newDets.Add(dToken);
                        continue;
                    }

                    var catToken = d["category_name"];
                    if (catToken != null && catToken.Type == JTokenType.String)
                    {
                        string cat = catToken.ToString();
                        string newCat = ApplyMapping(cat, mapping);
                        if (!string.Equals(cat, newCat, StringComparison.Ordinal))
                        {
                            var d2 = (JObject)d.DeepClone();
                            d2["category_name"] = newCat;
                            newDets.Add(d2);
                            entryModified = true;
                        }
                        else
                        {
                            newDets.Add(d);
                        }
                    }
                    else
                    {
                        newDets.Add(d);
                    }
                }

                if (!entryModified)
                {
                    outResults.Add(entry);
                    continue;
                }

                var entryNew = new JObject();
                foreach (var prop in entry.Properties())
                {
                    if (string.Equals(prop.Name, "sample_results", StringComparison.Ordinal)) continue;
                    entryNew[prop.Name] = prop.Value.DeepClone();
                }
                entryNew["sample_results"] = newDets;
                outResults.Add(entryNew);
            }

            return new ModuleIO(images, outResults);
        }

        private static string ApplyMapping(string input, Dictionary<string, string> mapping)
        {
            if (string.IsNullOrEmpty(input) || mapping == null || mapping.Count == 0) return input;
            string s = input;
            foreach (var kv in mapping)
            {
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null && s.IndexOf(kv.Key, StringComparison.Ordinal) >= 0)
                {
                    s = s.Replace(kv.Key, kv.Value);
                }
            }
            return s;
        }

        private static Dictionary<string, string> ReadMapping(Dictionary<string, object> props)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (props == null) return dict;

            if (!props.TryGetValue("mapping", out object v) || v == null) return dict;

            try
            {
                // 1) JObject
                var jobj = v as JObject;
                if (jobj != null)
                {
                    foreach (var p in jobj)
                    {
                        var key = p.Key;
                        if (string.IsNullOrEmpty(key)) continue;
                        var val = p.Value != null ? p.Value.ToString() : "";
                        dict[key] = val ?? "";
                    }
                    return dict;
                }

                // 2) Dictionary<string, object>
                var dso = v as Dictionary<string, object>;
                if (dso != null)
                {
                    foreach (var kv in dso)
                    {
                        if (string.IsNullOrEmpty(kv.Key)) continue;
                        dict[kv.Key] = kv.Value != null ? kv.Value.ToString() : "";
                    }
                    return dict;
                }

                // 3) JSON 字符串
                var str = v as string;
                if (str == null && v is JValue jv && jv.Type == JTokenType.String)
                {
                    str = jv.ToString();
                }
                if (!string.IsNullOrEmpty(str))
                {
                    try
                    {
                        var parsed = JObject.Parse(str);
                        foreach (var p in parsed)
                        {
                            var key = p.Key;
                            if (string.IsNullOrEmpty(key)) continue;
                            var val = p.Value != null ? p.Value.ToString() : "";
                            dict[key] = val ?? "";
                        }
                        return dict;
                    }
                    catch
                    {
                        // 非 JSON 字符串则忽略
                    }
                }

                // 4) 其它 IDictionary 兼容
                var idict = v as System.Collections.IDictionary;
                if (idict != null)
                {
                    foreach (var keyObj in idict.Keys)
                    {
                        var key = keyObj != null ? keyObj.ToString() : null;
                        if (string.IsNullOrEmpty(key)) continue;
                        var valObj = idict[keyObj];
                        dict[key] = valObj != null ? valObj.ToString() : "";
                    }
                }
            }
            catch
            {
                // 任何解析异常，按空映射处理
            }

            return dict;
        }
    }
}
