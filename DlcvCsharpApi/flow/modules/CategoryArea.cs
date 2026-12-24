using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Newtonsoft.Json.Linq;

namespace DlcvModules
{
    /// <summary>
    /// post_process/category_area（别名 features/category_area）：
    /// 按原图汇总指定类别（留空表示全部类别）全部目标的总面积写入图级 extra_info；
    /// 未设置阈值时仅返回面积结果并保留上游失败状态，设置最小或最大阈值时同步输出 ok/reason。
    /// </summary>
    public class CategoryArea : BaseModule
    {
        static CategoryArea()
        {
            ModuleRegistry.Register("post_process/category_area", typeof(CategoryArea));
            ModuleRegistry.Register("features/category_area", typeof(CategoryArea));
        }

        public CategoryArea(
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
            string categoryName = ReadCategoryName();
            double? minArea = ParseOptionalThreshold("min_area");
            double? maxArea = ParseOptionalThreshold("max_area");
            if (minArea.HasValue && maxArea.HasValue && minArea.Value > maxArea.Value)
            {
                throw new ArgumentException("min_area 必须小于等于 max_area");
            }

            bool hasThreshold = minArea.HasValue || maxArea.HasValue;
            string areaKey = categoryName.Length > 0 ? categoryName : "*";
            string displayCat = categoryName.Length > 0 ? categoryName : "全部类别";

            var results = new JArray();
            if (resultList != null)
            {
                for (int i = 0; i < resultList.Count; i++)
                {
                    var token = resultList[i];
                    var obj = token as JObject;
                    if (obj != null && string.Equals(obj["type"]?.ToString(), "local", StringComparison.Ordinal))
                    {
                        results.Add(obj.DeepClone());
                    }
                    else
                    {
                        results.Add(token?.DeepClone() ?? JValue.CreateNull());
                    }
                }
            }

            var groups = new Dictionary<int, List<JObject>>();
            var groupOrder = new List<int>();
            for (int i = 0; i < results.Count; i++)
            {
                var entry = results[i] as JObject;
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

            for (int g = 0; g < groupOrder.Count; g++)
            {
                List<JObject> entries = groups[groupOrder[g]];
                double totalArea = 0.0;
                for (int i = 0; i < entries.Count; i++)
                {
                    var sampleResults = entries[i]["sample_results"] as JArray;
                    if (sampleResults == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < sampleResults.Count; j++)
                    {
                        var det = sampleResults[j] as JObject;
                        if (det != null && MatchesCategory(det, categoryName))
                        {
                            totalArea += ExtractDetArea(det);
                        }
                    }
                }

                var mergedExtra = MergeExtraInfo(entries, areaKey, totalArea);

                if (!hasThreshold)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        entries[i]["extra_info"] = (JObject)mergedExtra.DeepClone();
                    }
                    continue;
                }

                bool existingFailed;
                var combinedReasons = CollectExistingReasons(entries, out existingFailed);
                bool belowMin = minArea.HasValue && totalArea < minArea.Value;
                bool aboveMax = maxArea.HasValue && totalArea > maxArea.Value;
                bool moduleOk = !belowMin && !aboveMax;
                bool groupOk = moduleOk && !existingFailed;

                string fmtArea = FormatNumber(totalArea);
                if (belowMin && minArea.HasValue)
                {
                    AddUnique(combinedReasons, "类别" + displayCat + "总面积为 " + fmtArea + " < 最小阈值 " + FormatNumber(minArea.Value));
                }
                if (aboveMax && maxArea.HasValue)
                {
                    AddUnique(combinedReasons, "类别" + displayCat + "总面积为 " + fmtArea + " > 最大阈值 " + FormatNumber(maxArea.Value));
                }

                JToken reasonToken = combinedReasons.Count > 0
                    ? (JToken)new JArray(combinedReasons)
                    : JValue.CreateNull();

                for (int i = 0; i < entries.Count; i++)
                {
                    entries[i]["extra_info"] = (JObject)mergedExtra.DeepClone();
                    entries[i]["ok"] = groupOk;
                    entries[i]["reason"] = reasonToken.DeepClone();
                }

                if (!groupOk)
                {
                    allOk = false;
                }
                for (int r = 0; r < combinedReasons.Count; r++)
                {
                    AddUnique(allReasons, combinedReasons[r]);
                }
            }

            if (hasThreshold)
            {
                ScalarOutputsByName["ok"] = allOk;
                ScalarOutputsByName["reason"] = allReasons.Count > 0 ? string.Join("; ", allReasons) : string.Empty;
            }
            else
            {
                ScalarOutputsByName.Remove("ok");
                ScalarOutputsByName.Remove("reason");
            }

            return new ModuleIO(images, results);
        }

        private string ReadCategoryName()
        {
            if (Properties == null || !Properties.TryGetValue("category_name", out object raw) || raw == null)
            {
                return string.Empty;
            }
            var jt = raw as JToken;
            if (jt != null)
            {
                return jt.Type == JTokenType.Null ? string.Empty : (jt.ToString() ?? string.Empty).Trim();
            }
            return (raw.ToString() ?? string.Empty).Trim();
        }

        private double? ParseOptionalThreshold(string name)
        {
            if (Properties == null || !Properties.TryGetValue(name, out object raw) || raw == null)
            {
                return null;
            }

            const NumberStyles strictFloatStyle =
                NumberStyles.AllowLeadingWhite |
                NumberStyles.AllowTrailingWhite |
                NumberStyles.AllowLeadingSign |
                NumberStyles.AllowDecimalPoint |
                NumberStyles.AllowExponent;

            if (raw is bool)
            {
                throw new ArgumentException(name + " 必须为非负有限数值或留空");
            }

            var jt = raw as JToken;
            if (jt != null)
            {
                if (jt.Type == JTokenType.Null) return null;
                if (jt.Type == JTokenType.Boolean) throw new ArgumentException(name + " 必须为非负有限数值或留空");
                if (jt.Type == JTokenType.String)
                {
                    string s = (jt.Value<string>() ?? string.Empty).Trim();
                    if (s.Length == 0) return null;
                    if (!double.TryParse(s, strictFloatStyle, CultureInfo.InvariantCulture, out double parsed) ||
                        !OriginalImageClassification.Finite(parsed) || parsed < 0.0)
                    {
                        throw new ArgumentException(name + " 必须为非负有限数值或留空");
                    }
                    return parsed;
                }
                if (jt.Type == JTokenType.Integer || jt.Type == JTokenType.Float)
                {
                    double dv = jt.Value<double>();
                    if (!OriginalImageClassification.Finite(dv) || dv < 0.0)
                    {
                        throw new ArgumentException(name + " 必须为非负有限数值或留空");
                    }
                    return dv;
                }
                throw new ArgumentException(name + " 必须为非负有限数值或留空");
            }

            var strVal = raw as string;
            if (strVal != null)
            {
                string s = strVal.Trim();
                if (s.Length == 0) return null;
                if (!double.TryParse(s, strictFloatStyle, CultureInfo.InvariantCulture, out double parsed) ||
                    !OriginalImageClassification.Finite(parsed) || parsed < 0.0)
                {
                    throw new ArgumentException(name + " 必须为非负有限数值或留空");
                }
                return parsed;
            }

            if (raw is sbyte || raw is byte || raw is short || raw is ushort ||
                raw is int || raw is uint || raw is long || raw is ulong ||
                raw is float || raw is double || raw is decimal)
            {
                double dv;
                try
                {
                    dv = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                }
                catch
                {
                    throw new ArgumentException(name + " 必须为非负有限数值或留空");
                }
                if (!OriginalImageClassification.Finite(dv) || dv < 0.0)
                {
                    throw new ArgumentException(name + " 必须为非负有限数值或留空");
                }
                return dv;
            }

            throw new ArgumentException(name + " 必须为非负有限数值或留空");
        }

        private static bool MatchesCategory(JObject det, string targetCategory)
        {
            if (string.IsNullOrEmpty(targetCategory))
            {
                return true;
            }
            var rawCat = det["category_name"];
            if (rawCat == null || rawCat.Type == JTokenType.Null)
            {
                return false;
            }
            return string.Equals((rawCat.ToString() ?? string.Empty).Trim(), targetCategory, StringComparison.Ordinal);
        }

        private static bool TryNonNegativeDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                return false;
            }
            if (!OriginalImageClassification.TryNumber(token, out double parsed) || parsed < 0.0)
            {
                return false;
            }
            value = parsed;
            return true;
        }

        private static bool TryFiniteDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                return false;
            }
            return OriginalImageClassification.TryNumber(token, out value);
        }

        private static double ExtractDetArea(JObject det)
        {
            bool hasZeroExplicit = false;
            if (TryNonNegativeDouble(det["area"], out double explicitArea))
            {
                if (explicitArea > 0.0)
                {
                    return explicitArea;
                }
                hasZeroExplicit = true;
            }

            if (TryNonNegativeDouble(det["mask_area"], out double maskAreaField) && maskAreaField > 0.0)
            {
                return maskAreaField;
            }

            var maskRle = det["mask_rle"];
            if (maskRle != null && maskRle.Type == JTokenType.Object)
            {
                double rleArea = MaskRleUtils.CalculateMaskArea(maskRle);
                if (OriginalImageClassification.Finite(rleArea) && rleArea > 0.0)
                {
                    return rleArea;
                }
            }

            if (hasZeroExplicit)
            {
                return 0.0;
            }

            var bbox = det["bbox"];
            var bboxObj = bbox as JObject;
            if (bboxObj != null)
            {
                if (TryFiniteDouble(bboxObj["x1"], out double x1) &&
                    TryFiniteDouble(bboxObj["y1"], out double y1) &&
                    TryFiniteDouble(bboxObj["x2"], out double x2) &&
                    TryFiniteDouble(bboxObj["y2"], out double y2))
                {
                    return Math.Max(0.0, x2 - x1) * Math.Max(0.0, y2 - y1);
                }
                if (TryFiniteDouble(bboxObj["w"], out double bw) &&
                    TryFiniteDouble(bboxObj["h"], out double bh))
                {
                    return Math.Max(0.0, bw) * Math.Max(0.0, bh);
                }
                return 0.0;
            }

            var bboxArr = bbox as JArray;
            if (bboxArr != null && bboxArr.Count == 5)
            {
                if (TryFiniteDouble(bboxArr[2], out double w) &&
                    TryFiniteDouble(bboxArr[3], out double h))
                {
                    return Math.Max(0.0, w) * Math.Max(0.0, h);
                }
                return 0.0;
            }
            if (bboxArr != null && bboxArr.Count == 4)
            {
                // OpenIVS 内部 Flow 约定 4 元素 bbox 为 [x, y, w, h]
                if (TryFiniteDouble(bboxArr[2], out double w) &&
                    TryFiniteDouble(bboxArr[3], out double h))
                {
                    return Math.Max(0.0, w) * Math.Max(0.0, h);
                }
                return 0.0;
            }

            return 0.0;
        }

        private static JObject MergeExtraInfo(List<JObject> entries, string areaKey, double totalArea)
        {
            var merged = new JObject();
            var categoryAreas = new JObject();
            for (int i = 0; i < entries.Count; i++)
            {
                var rawExtra = entries[i]["extra_info"];
                if (rawExtra == null || rawExtra.Type == JTokenType.Null)
                {
                    continue;
                }
                var extraObj = rawExtra as JObject;
                if (extraObj == null)
                {
                    throw new ArgumentException("extra_info 必须为对象");
                }
                foreach (var prop in extraObj.Properties())
                {
                    if (string.Equals(prop.Name, "category_areas", StringComparison.Ordinal) && prop.Value is JObject areasObj)
                    {
                        foreach (var areaProp in areasObj.Properties())
                        {
                            categoryAreas[areaProp.Name] = areaProp.Value.DeepClone();
                        }
                    }
                    else
                    {
                        merged[prop.Name] = prop.Value.DeepClone();
                    }
                }
            }
            categoryAreas[areaKey] = totalArea;
            merged["category_area"] = totalArea;
            merged["category_areas"] = categoryAreas;
            return merged;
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
                    ["sample_results"] = new JArray()
                };
                if (wrap != null && wrap.ImageId > 0)
                {
                    emptyEntry["image_id"] = wrap.ImageId;
                }
                results.Add(emptyEntry);
                groups[originIndex] = new List<JObject> { emptyEntry };
                groupOrder.Add(originIndex);
            }
        }

        private static int ResolveGroupKey(JObject entry)
        {
            foreach (string field in new[] { "origin_index", "index" })
            {
                var token = entry[field];
                if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
                {
                    continue;
                }
                if (OriginalImageClassification.TryNumber(token, out double val) && val >= 0 && val <= int.MaxValue)
                {
                    return (int)val;
                }
            }
            return -1;
        }

        private static List<string> CollectExistingReasons(List<JObject> entries, out bool existingFailed)
        {
            existingFailed = false;
            var reasons = new List<string>();
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry["ok"]?.Type == JTokenType.Boolean && !entry["ok"].Value<bool>())
                {
                    existingFailed = true;
                }
                var rawReason = entry["reason"];
                if (rawReason == null || rawReason.Type == JTokenType.Null)
                {
                    continue;
                }
                var arr = rawReason as JArray;
                if (arr != null)
                {
                    for (int j = 0; j < arr.Count; j++)
                    {
                        if (arr[j] != null && arr[j].Type != JTokenType.Null)
                        {
                            AddUnique(reasons, arr[j].ToString());
                        }
                    }
                }
                else
                {
                    AddUnique(reasons, rawReason.ToString());
                }
            }
            return reasons;
        }

        private static void AddUnique(List<string> items, string value)
        {
            if (!string.IsNullOrEmpty(value) && !items.Contains(value))
            {
                items.Add(value);
            }
        }

        private static string FormatNumber(double value)
        {
            if (value == 0.0)
            {
                return "0";
            }
            long bits = BitConverter.DoubleToInt64Bits(Math.Abs(value));
            int exponent = (int)((bits >> 52) & 0x7ff);
            long significand = bits & 0x000fffffffffffffL;
            if (exponent != 0) significand |= 1L << 52;
            int shift = exponent == 0 ? -1074 : exponent - 1023 - 52;
            BigInteger scaled = new BigInteger(significand) * 1000000;
            if (shift >= 0) scaled <<= shift;
            else
            {
                BigInteger divisor = BigInteger.One << -shift;
                scaled = BigInteger.DivRem(scaled, divisor, out BigInteger remainder);
                int comparison = (remainder * 2).CompareTo(divisor);
                if (comparison > 0 || (comparison == 0 && !scaled.IsEven)) scaled++;
            }
            string digits = scaled.ToString(CultureInfo.InvariantCulture).PadLeft(7, '0');
            string text = digits.Insert(digits.Length - 6, ".").TrimEnd('0').TrimEnd('.');
            return string.IsNullOrEmpty(text) ? "0" : text;
        }
    }
}
