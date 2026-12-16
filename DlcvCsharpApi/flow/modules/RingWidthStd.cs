using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 圆环宽度标准差后处理模块（post_process/ring_width_std, features/ring_width_std）。
    /// 对每张图分割结果取有效掩码或多边形中置信度最高（score top1）的目标，
    /// 在原图坐标系下提取圆弧内圆边界点并拟合内圆圆心与半径，从内圆圆心均匀发射射线，
    /// 测量各射线穿过掩码的径向线段长度并计算总体标准差（ddof=0），写入 top1 目标的 extra_info。
    /// </summary>
    public class RingWidthStd : BaseModule
    {
        static RingWidthStd()
        {
            ModuleRegistry.Register("post_process/ring_width_std", typeof(RingWidthStd));
            ModuleRegistry.Register("features/ring_width_std", typeof(RingWidthStd));
        }

        protected override bool PreserveInputImages { get { return true; } }

        public RingWidthStd(
            int nodeId,
            string title = null,
            Dictionary<string, object> properties = null,
            ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            int numRays = ParseNumRays();
            string targetCat = ParseCategoryName();
            bool includeMissed = ParseBoolProp("include_missed_rays", true);
            bool hasStdThreshold = TryParseStdThreshold(out double stdThreshold);

            if (items == null) return new List<FlowItem>();

            var outItems = new List<FlowItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null)
                {
                    outItems.Add(null);
                    continue;
                }
                if (!item.HasLocalEntry)
                {
                    if (!hasStdThreshold)
                    {
                        outItems.Add(item);
                    }
                    else
                    {
                        var missMeta = new JObject
                        {
                            ["ok"] = false,
                            ["reason"] = new JArray("未检测到有效圆环目标")
                        };
                        outItems.Add(item.WithResults(new List<JToken>(), missMeta));
                    }
                    continue;
                }
                if (item.Results == null || item.Results.Count == 0)
                {
                    if (!hasStdThreshold)
                    {
                        outItems.Add(item.WithResults(new List<JToken>()));
                    }
                    else
                    {
                        outItems.Add(item.WithResults(
                            new List<JToken>(),
                            BuildStickyJudgmentMeta(item, false, "未检测到有效圆环目标")));
                    }
                    continue;
                }

                ResolveGeometryContext(
                    item,
                    out double[] c2o,
                    out bool hasLocalSize,
                    out int localW,
                    out int localH,
                    out bool hasOrigSize,
                    out int origW,
                    out int origH);

                JObject bestDet = null;
                double bestScore = double.NegativeInfinity;
                byte[] bestMask = null;
                int bestMw = 0;
                int bestMh = 0;
                int bestGx1 = 0;
                int bestGy1 = 0;

                for (int di = 0; di < item.Results.Count; di++)
                {
                    if (!(item.Results[di] is JObject det)) continue;

                    if (targetCat.Length > 0)
                    {
                        string cat = ReadDetectionCategory(det);
                        if (!string.Equals(cat, targetCat, StringComparison.Ordinal))
                            continue;
                    }

                    if (!TryReadDetectionScore(det, out double score))
                        continue;

                    JToken extraToken = det["extra_info"];
                    if (extraToken != null && extraToken.Type != JTokenType.Null && extraToken.Type != JTokenType.Object)
                    {
                        throw new ArgumentException("extra_info 必须为对象");
                    }

                    if (!TryExtractOriginalBinaryMask(
                        det, c2o,
                        hasLocalSize, localW, localH,
                        hasOrigSize, origW, origH,
                        out byte[] oriMask, out int mw, out int mh, out int gx1, out int gy1))
                    {
                        continue;
                    }

                    if (bestDet == null || score > bestScore)
                    {
                        bestDet = det;
                        bestScore = score;
                        bestMask = oriMask;
                        bestMw = mw;
                        bestMh = mh;
                        bestGx1 = gx1;
                        bestGy1 = gy1;
                    }
                }

                if (bestDet == null || bestMask == null)
                {
                    if (!hasStdThreshold)
                    {
                        outItems.Add(item.WithResults(new List<JToken>()));
                    }
                    else
                    {
                        outItems.Add(item.WithResults(
                            new List<JToken>(),
                            BuildStickyJudgmentMeta(item, false, "未检测到有效圆环目标")));
                    }
                    continue;
                }

                FitInnerCircle(bestMask, bestMw, bestMh, bestGx1, bestGy1, out double cx, out double cy, out _);
                MeasureRayWidths(
                    bestMask, bestMw, bestMh, bestGx1, bestGy1,
                    cx, cy, numRays, includeMissed,
                    out double stdVal, out _, out _);

                var outDet = (JObject)bestDet.DeepClone();
                var extraInfo = outDet["extra_info"] is JObject existingExtra
                    ? (JObject)existingExtra.DeepClone()
                    : new JObject();
                extraInfo["ring_width_std"] = stdVal;
                outDet["extra_info"] = extraInfo;

                if (!hasStdThreshold)
                {
                    outItems.Add(item.WithResults(new List<JToken> { outDet }));
                }
                else
                {
                    JObject judgmentMeta;
                    if (stdVal <= stdThreshold)
                    {
                        judgmentMeta = BuildStickyJudgmentMeta(item, true, null);
                    }
                    else
                    {
                        FormatStdThresholdPair(stdVal, stdThreshold, out string fmtStd, out string fmtThr);
                        string ngReason = "标准差为 " + fmtStd + " > 阈值 " + fmtThr;
                        judgmentMeta = BuildStickyJudgmentMeta(item, false, ngReason);
                    }
                    outItems.Add(item.WithResults(new List<JToken> { outDet }, judgmentMeta));
                }
            }

            return outItems;
        }

        private bool TryParseStdThreshold(out double threshold)
        {
            threshold = 0.0;
            if (Properties == null || !Properties.TryGetValue("std_threshold", out object raw) || raw == null)
                return false;

            const NumberStyles strictFloatStyle =
                NumberStyles.AllowLeadingWhite |
                NumberStyles.AllowTrailingWhite |
                NumberStyles.AllowLeadingSign |
                NumberStyles.AllowDecimalPoint |
                NumberStyles.AllowExponent;

            if (raw is bool)
                throw new ArgumentException("std_threshold 必须为非负有限数值或留空");

            if (raw is JToken jt)
            {
                if (jt.Type == JTokenType.Null)
                    return false;
                if (jt.Type == JTokenType.Boolean)
                    throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
                if (jt.Type == JTokenType.String)
                {
                    string s = (jt.Value<string>() ?? string.Empty).Trim();
                    if (s.Length == 0)
                        return false;
                    if (!double.TryParse(s, strictFloatStyle, CultureInfo.InvariantCulture, out double parsed) ||
                        !IsFinite(parsed) || parsed < 0.0)
                    {
                        throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
                    }
                    threshold = parsed;
                    return true;
                }
                if (jt.Type == JTokenType.Integer || jt.Type == JTokenType.Float)
                {
                    double dv = jt.Value<double>();
                    if (!IsFinite(dv) || dv < 0.0)
                        throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
                    threshold = dv;
                    return true;
                }
                throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
            }

            if (raw is string strVal)
            {
                string s = strVal.Trim();
                if (s.Length == 0)
                    return false;
                if (!double.TryParse(s, strictFloatStyle, CultureInfo.InvariantCulture, out double parsed) ||
                    !IsFinite(parsed) || parsed < 0.0)
                {
                    throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
                }
                threshold = parsed;
                return true;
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
                    throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
                }
                if (!IsFinite(dv) || dv < 0.0)
                    throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
                threshold = dv;
                return true;
            }

            throw new ArgumentException("std_threshold 必须为非负有限数值或留空");
        }

        private static string FormatScaled4(long scaled)
        {
            long intPart = scaled / 10000L;
            long fracPart = scaled % 10000L;
            if (fracPart == 0L)
                return intPart.ToString(CultureInfo.InvariantCulture);
            string fracStr = fracPart.ToString("D4", CultureInfo.InvariantCulture).TrimEnd('0');
            return intPart.ToString(CultureInfo.InvariantCulture) + "." + fracStr;
        }

        private static void FormatStdThresholdPair(double stdVal, double thrVal, out string fmtStd, out string fmtThr)
        {
            if (!IsFinite(stdVal) || !IsFinite(thrVal))
            {
                fmtStd = "NaN";
                fmtThr = "NaN";
                return;
            }
            double stdPos = Math.Max(0.0, stdVal);
            double thrPos = Math.Max(0.0, thrVal);
            if (stdPos >= 1e12 || thrPos >= 1e12)
            {
                string s0 = stdPos.ToString("F4", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
                string t0 = thrPos.ToString("F4", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
                fmtStd = s0.Length > 0 ? s0 : "0";
                fmtThr = t0.Length > 0 ? t0 : "0";
                return;
            }
            long scaledStd = (long)Math.Floor(stdPos * 10000.0 + 0.5);
            long scaledThr = (long)Math.Floor(thrPos * 10000.0 + 0.5);
            if (stdPos > thrPos && scaledStd <= scaledThr)
                scaledStd = scaledThr + 1L;
            fmtStd = FormatScaled4(scaledStd);
            fmtThr = FormatScaled4(scaledThr);
        }

        private static JObject BuildStickyJudgmentMeta(FlowItem item, bool moduleOk, string newReason)
        {
            JToken okTok = (item.Meta != null && item.Meta.Property("ok") != null)
                ? item.Meta["ok"]
                : (item.RawEntry != null ? item.RawEntry["ok"] : null);
            bool hasExistingOk = okTok != null && okTok.Type == JTokenType.Boolean;
            bool existingOk = hasExistingOk && okTok.Value<bool>();

            JToken reasonTok = (item.Meta != null && item.Meta.Property("reason") != null)
                ? item.Meta["reason"]
                : (item.RawEntry != null ? item.RawEntry["reason"] : null);

            var reasons = new List<string>();
            if (reasonTok is JArray rArr)
            {
                for (int i = 0; i < rArr.Count; i++)
                {
                    JToken elem = rArr[i];
                    if (elem == null || elem.Type == JTokenType.Null) continue;
                    string text = (elem.Type == JTokenType.String ? elem.Value<string>() : elem.ToString()) ?? string.Empty;
                    text = text.Trim();
                    if (text.Length > 0 && !reasons.Contains(text))
                        reasons.Add(text);
                }
            }
            else if (reasonTok != null && reasonTok.Type != JTokenType.Null)
            {
                string text = (reasonTok.Type == JTokenType.String ? reasonTok.Value<string>() : reasonTok.ToString()) ?? string.Empty;
                text = text.Trim();
                if (text.Length > 0)
                    reasons.Add(text);
            }

            bool entryOk = hasExistingOk ? (existingOk && moduleOk) : moduleOk;
            if (!moduleOk && !string.IsNullOrEmpty(newReason) && !reasons.Contains(newReason))
            {
                reasons.Add(newReason);
            }

            return new JObject
            {
                ["ok"] = entryOk,
                ["reason"] = reasons.Count > 0 ? (JToken)new JArray(reasons) : JValue.CreateNull()
            };
        }

        private int ParseNumRays()
        {
            if (Properties == null || !Properties.TryGetValue("num_rays", out object raw) || raw == null)
                return 36;
            if (raw is bool) return 36;
            if (raw is JToken jt)
            {
                if (jt.Type == JTokenType.Boolean || jt.Type == JTokenType.Null)
                    return 36;
            }
            try
            {
                double d = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (!IsFinite(d)) return 36;
                int val = (int)Math.Round(d, MidpointRounding.ToEven);
                return Math.Max(4, Math.Min(720, val));
            }
            catch
            {
                return 36;
            }
        }

        private string ParseCategoryName()
        {
            if (Properties == null || !Properties.TryGetValue("category_name", out object raw) || raw == null)
                return string.Empty;
            if (raw is JToken jt && jt.Type == JTokenType.Null)
                return string.Empty;
            return (raw.ToString() ?? string.Empty).Trim();
        }

        private bool ParseBoolProp(string key, bool defaultValue)
        {
            if (Properties == null || !Properties.TryGetValue(key, out object raw) || raw == null)
                return defaultValue;
            if (raw is bool b) return b;
            if (raw is JToken jt)
            {
                if (jt.Type == JTokenType.Boolean) return jt.Value<bool>();
                if (jt.Type == JTokenType.Null) return defaultValue;
                if (jt.Type == JTokenType.Integer || jt.Type == JTokenType.Float)
                {
                    double dv = jt.Value<double>();
                    return !double.IsNaN(dv) ? (dv != 0.0) : defaultValue;
                }
                if (jt.Type == JTokenType.String)
                {
                    raw = jt.Value<string>();
                }
            }
            if (raw is sbyte || raw is byte || raw is short || raw is ushort ||
                raw is int || raw is uint || raw is long || raw is ulong ||
                raw is float || raw is double || raw is decimal)
            {
                try
                {
                    double dv = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    if (!double.IsNaN(dv)) return dv != 0.0;
                }
                catch { }
                return defaultValue;
            }
            if (raw is string str)
            {
                string lowered = str.Trim().ToLowerInvariant();
                if (lowered == "true" || lowered == "1" || lowered == "yes" || lowered == "on")
                    return true;
                if (lowered == "false" || lowered == "0" || lowered == "no" || lowered == "off")
                    return false;
            }
            return defaultValue;
        }

        private static string ReadDetectionCategory(JObject det)
        {
            JToken tok = det["category_name"];
            if (tok == null || tok.Type == JTokenType.Null) return string.Empty;
            return (tok.ToString() ?? string.Empty).Trim();
        }

        private static bool TryReadDetectionScore(JObject det, out double score)
        {
            score = 0.0;
            if (!det.TryGetValue("score", out JToken tok) || tok == null || tok.Type == JTokenType.Null)
            {
                score = 0.0;
                return true;
            }
            if (tok.Type == JTokenType.Boolean) return false;
            if (TryReadFiniteDouble(tok, out double val))
            {
                score = val;
                return true;
            }
            return false;
        }

        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        private static bool TryReadFiniteDouble(JToken tok, out double value)
        {
            value = 0.0;
            if (tok == null || tok.Type == JTokenType.Null || tok.Type == JTokenType.Boolean)
                return false;
            try
            {
                if (tok.Type == JTokenType.Integer || tok.Type == JTokenType.Float)
                {
                    value = tok.Value<double>();
                    return IsFinite(value);
                }
                if (tok.Type == JTokenType.String)
                {
                    if (double.TryParse(tok.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        value = parsed;
                        return IsFinite(value);
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TryReadInt(JToken tok, out int value)
        {
            value = 0;
            if (tok == null || tok.Type == JTokenType.Null || tok.Type == JTokenType.Boolean)
                return false;
            try
            {
                if (tok.Type == JTokenType.Integer)
                {
                    long lv = tok.Value<long>();
                    if (lv < int.MinValue || lv > int.MaxValue) return false;
                    value = (int)lv;
                    return true;
                }
                if (tok.Type == JTokenType.Float)
                {
                    double dv = tok.Value<double>();
                    if (!IsFinite(dv)) return false;
                    value = (int)dv;
                    return true;
                }
                if (tok.Type == JTokenType.String)
                {
                    return int.TryParse(tok.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
                }
            }
            catch { }
            return false;
        }

        private static void ResolveGeometryContext(
            FlowItem item,
            out double[] c2o,
            out bool hasLocalSize,
            out int localW,
            out int localH,
            out bool hasOrigSize,
            out int origW,
            out int origH)
        {
            c2o = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            hasLocalSize = false;
            localW = 0;
            localH = 0;
            hasOrigSize = false;
            origW = 0;
            origH = 0;

            JObject transformObj = null;
            if (item.HasTransformOverride && item.TransformOverride is JObject overrideObj)
                transformObj = overrideObj;
            else if (item.RawEntry != null && item.RawEntry["transform"] is JObject rawTransformObj)
                transformObj = rawTransformObj;
            else if (item.Meta != null && item.Meta["transform"] is JObject metaTransformObj)
                transformObj = metaTransformObj;

            bool parsedTransform = false;
            if (transformObj != null)
            {
                parsedTransform = TryParseTransformObject(
                    transformObj,
                    out c2o,
                    out hasLocalSize, out localW, out localH,
                    out hasOrigSize, out origW, out origH);
            }

            ModuleImage wrap = item.Image;
            if (!parsedTransform && wrap != null && wrap.TransformState != null)
            {
                var st = wrap.TransformState;
                if (st.OriginalWidth > 0 && st.OriginalHeight > 0)
                {
                    hasOrigSize = true;
                    origW = st.OriginalWidth;
                    origH = st.OriginalHeight;
                }
                if (st.OutputSize != null && st.OutputSize.Length >= 2 && st.OutputSize[0] > 0 && st.OutputSize[1] > 0)
                {
                    hasLocalSize = true;
                    localW = st.OutputSize[0];
                    localH = st.OutputSize[1];
                }
                else if (hasOrigSize)
                {
                    hasLocalSize = true;
                    localW = origW;
                    localH = origH;
                }
                c2o = BuildC2OFromAffine2x3(st.AffineMatrix2x3);
            }

            if (wrap != null)
            {
                if (!hasLocalSize && wrap.ImageObject != null && !wrap.ImageObject.Empty() && wrap.ImageObject.Cols > 0 && wrap.ImageObject.Rows > 0)
                {
                    hasLocalSize = true;
                    localW = wrap.ImageObject.Cols;
                    localH = wrap.ImageObject.Rows;
                }
                if (!hasOrigSize && wrap.OriginalImage != null && !wrap.OriginalImage.Empty() && wrap.OriginalImage.Cols > 0 && wrap.OriginalImage.Rows > 0)
                {
                    hasOrigSize = true;
                    origW = wrap.OriginalImage.Cols;
                    origH = wrap.OriginalImage.Rows;
                }
            }
        }

        private static double[] BuildC2OFromAffine2x3(double[] a23)
        {
            if (a23 == null || a23.Length < 6)
                return new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            for (int i = 0; i < 6; i++)
            {
                if (!IsFinite(a23[i]))
                    return new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            }
            double det = a23[0] * a23[4] - a23[1] * a23[3];
            if (!IsFinite(det) || Math.Abs(det) <= 1e-12)
                return new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            double[] inv = TransformationState.Inverse2x3(a23);
            return new double[] { inv[0], inv[1], inv[2], inv[3], inv[4], inv[5], 0.0, 0.0, 1.0 };
        }

        private static bool TryParseTransformObject(
            JObject tf,
            out double[] c2o,
            out bool hasLocalSize,
            out int localW,
            out int localH,
            out bool hasOrigSize,
            out int origW,
            out int origH)
        {
            c2o = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            hasLocalSize = false;
            localW = 0;
            localH = 0;
            hasOrigSize = false;
            origW = 0;
            origH = 0;

            if (tf == null) return false;

            if (tf["original_size"] is JArray origArr && origArr.Count >= 2 &&
                TryReadInt(origArr[0], out int ow0) && TryReadInt(origArr[1], out int oh0) && ow0 > 0 && oh0 > 0)
            {
                hasOrigSize = true;
                origW = ow0;
                origH = oh0;
            }
            else if (TryReadInt(tf["original_width"], out int ow1) && TryReadInt(tf["original_height"], out int oh1) && ow1 > 0 && oh1 > 0)
            {
                hasOrigSize = true;
                origW = ow1;
                origH = oh1;
            }

            int cropX = 0, cropY = 0, cropW = 0, cropH = 0;
            bool hasCrop = false;
            if (tf["crop_box"] is JArray cropArr && cropArr.Count >= 4 &&
                TryReadInt(cropArr[0], out cropX) && TryReadInt(cropArr[1], out cropY) &&
                TryReadInt(cropArr[2], out cropW) && TryReadInt(cropArr[3], out cropH) &&
                cropW > 0 && cropH > 0)
            {
                hasCrop = true;
            }

            if (tf["output_size"] is JArray outArr && outArr.Count >= 2 &&
                TryReadInt(outArr[0], out int lw0) && TryReadInt(outArr[1], out int lh0) && lw0 > 0 && lh0 > 0)
            {
                hasLocalSize = true;
                localW = lw0;
                localH = lh0;
            }
            else if (hasCrop)
            {
                hasLocalSize = true;
                localW = cropW;
                localH = cropH;
            }
            else if (hasOrigSize)
            {
                hasLocalSize = true;
                localW = origW;
                localH = origH;
            }

            if (tf["affine_2x3"] is JArray a23Arr && a23Arr.Count >= 6)
            {
                var a23 = new double[6];
                for (int i = 0; i < 6; i++)
                {
                    if (!TryReadFiniteDouble(a23Arr[i], out a23[i]))
                        return false;
                }
                c2o = BuildC2OFromAffine2x3(a23);
                return true;
            }

            if (tf["affine_matrix"] is JArray matArr && matArr.Count >= 2 &&
                matArr[0] is JArray r0 && r0.Count >= 3 &&
                matArr[1] is JArray r1 && r1.Count >= 3)
            {
                if (!TryReadFiniteDouble(r0[0], out double m00) ||
                    !TryReadFiniteDouble(r0[1], out double m01) ||
                    !TryReadFiniteDouble(r0[2], out double m02) ||
                    !TryReadFiniteDouble(r1[0], out double m10) ||
                    !TryReadFiniteDouble(r1[1], out double m11) ||
                    !TryReadFiniteDouble(r1[2], out double m12))
                {
                    return false;
                }
                double cx0 = hasCrop ? cropX : 0.0;
                double cy0 = hasCrop ? cropY : 0.0;
                double o2c02 = m02 - m00 * cx0 - m01 * cy0;
                double o2c12 = m12 - m10 * cx0 - m11 * cy0;
                c2o = BuildC2OFromAffine2x3(new double[] { m00, m01, o2c02, m10, m11, o2c12 });
                return true;
            }

            if (hasCrop)
            {
                c2o = new double[] { 1, 0, cropX, 0, 1, cropY, 0, 0, 1 };
                return true;
            }

            return hasOrigSize || hasLocalSize;
        }

        private static bool TryInvert3x3(double[] m, out double[] inv)
        {
            inv = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            if (m == null || m.Length < 9) return false;
            for (int i = 0; i < 9; i++)
            {
                if (!IsFinite(m[i])) return false;
            }

            double a = m[0], b = m[1], c = m[2];
            double d = m[3], e = m[4], f = m[5];
            double g = m[6], h = m[7], k = m[8];

            double A = e * k - f * h;
            double B = -(d * k - f * g);
            double C = d * h - e * g;
            double D = -(b * k - c * h);
            double E = a * k - c * g;
            double F = -(a * h - b * g);
            double G = b * f - c * e;
            double H = -(a * f - c * d);
            double K = a * e - b * d;

            double det = a * A + b * B + c * C;
            if (!IsFinite(det) || Math.Abs(det) <= 1e-12) return false;
            double invDet = 1.0 / det;
            inv = new double[]
            {
                A * invDet, D * invDet, G * invDet,
                B * invDet, E * invDet, H * invDet,
                C * invDet, F * invDet, K * invDet
            };
            return true;
        }

        private static Point2d TransformPoint2D(double[] m3x3, double x, double y)
        {
            double ox = m3x3[0] * x + m3x3[1] * y + m3x3[2];
            double oy = m3x3[3] * x + m3x3[4] * y + m3x3[5];
            double ow = m3x3[6] * x + m3x3[7] * y + m3x3[8];
            double denom = Math.Abs(ow) > 1e-12 ? ow : 1e-12;
            return new Point2d(ox / denom, oy / denom);
        }

        private static void RotatedBoxAabb(double cx, double cy, double wv, double hv, double angleRad,
            out double minX, out double minY, out double maxX, out double maxY)
        {
            var rr = new RotatedRect(
                new Point2f((float)cx, (float)cy),
                new Size2f((float)wv, (float)hv),
                (float)(angleRad * 180.0 / Math.PI));
            Point2f[] pts = rr.Points();
            minX = pts[0].X;
            minY = pts[0].Y;
            maxX = pts[0].X;
            maxY = pts[0].Y;
            for (int i = 1; i < pts.Length; i++)
            {
                if (pts[i].X < minX) minX = pts[i].X;
                if (pts[i].Y < minY) minY = pts[i].Y;
                if (pts[i].X > maxX) maxX = pts[i].X;
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }
        }

        private static bool TryParseLocalAabb(JObject det, out double x1, out double y1, out double x2, out double y2)
        {
            x1 = y1 = x2 = y2 = 0.0;
            JToken bboxTok = det["bbox"] ?? det["rbox"];
            if (bboxTok == null || bboxTok.Type == JTokenType.Null) return false;

            if (bboxTok is JObject bObj)
            {
                if (bObj["x1"] != null && bObj["y1"] != null && bObj["x2"] != null && bObj["y2"] != null)
                {
                    if (TryReadFiniteDouble(bObj["x1"], out double bx1) &&
                        TryReadFiniteDouble(bObj["y1"], out double by1) &&
                        TryReadFiniteDouble(bObj["x2"], out double bx2) &&
                        TryReadFiniteDouble(bObj["y2"], out double by2) &&
                        bx2 > bx1 && by2 > by1)
                    {
                        x1 = bx1; y1 = by1; x2 = bx2; y2 = by2;
                        return true;
                    }
                    return false;
                }
                if (bObj["x"] != null && bObj["y"] != null && bObj["w"] != null && bObj["h"] != null)
                {
                    if (TryReadFiniteDouble(bObj["x"], out double bx) &&
                        TryReadFiniteDouble(bObj["y"], out double by) &&
                        TryReadFiniteDouble(bObj["w"], out double bw) &&
                        TryReadFiniteDouble(bObj["h"], out double bh) &&
                        bw > 0.0 && bh > 0.0)
                    {
                        x1 = bx; y1 = by; x2 = bx + bw; y2 = by + bh;
                        return true;
                    }
                    return false;
                }
                if (bObj["cx"] != null && bObj["cy"] != null && bObj["w"] != null && bObj["h"] != null)
                {
                    if (TryReadFiniteDouble(bObj["cx"], out double cx) &&
                        TryReadFiniteDouble(bObj["cy"], out double cy) &&
                        TryReadFiniteDouble(bObj["w"], out double wv) &&
                        TryReadFiniteDouble(bObj["h"], out double hv) &&
                        wv > 0.0 && hv > 0.0)
                    {
                        double ang = 0.0;
                        JToken angTok = bObj["angle"] ?? bObj["theta"];
                        if (angTok != null && angTok.Type != JTokenType.Null && !TryReadFiniteDouble(angTok, out ang))
                            return false;
                        RotatedBoxAabb(cx, cy, wv, hv, ang, out x1, out y1, out x2, out y2);
                        return true;
                    }
                    return false;
                }
                return false;
            }

            if (bboxTok is JArray bArr)
            {
                if (bArr.Count == 4)
                {
                    if (!TryReadFiniteDouble(bArr[0], out double v0) ||
                        !TryReadFiniteDouble(bArr[1], out double v1) ||
                        !TryReadFiniteDouble(bArr[2], out double v2) ||
                        !TryReadFiniteDouble(bArr[3], out double v3))
                    {
                        return false;
                    }
                    bool withAngle = det["with_angle"] != null &&
                                     det["with_angle"].Type == JTokenType.Boolean &&
                                     det["with_angle"].Value<bool>();
                    if (withAngle && det["angle"] != null && det["angle"].Type != JTokenType.Null &&
                        TryReadFiniteDouble(det["angle"], out double ang) && ang > -99.0 &&
                        v2 > 0.0 && v3 > 0.0)
                    {
                        RotatedBoxAabb(v0, v1, v2, v3, ang, out x1, out y1, out x2, out y2);
                        return true;
                    }
                    // OpenIVS Flow 内部 4 元素普通框语义为 [x, y, w, h]
                    if (v2 > 0.0 && v3 > 0.0)
                    {
                        x1 = v0;
                        y1 = v1;
                        x2 = v0 + v2;
                        y2 = v1 + v3;
                        return true;
                    }
                    return false;
                }
                if (bArr.Count >= 5)
                {
                    if (TryReadFiniteDouble(bArr[0], out double cx) &&
                        TryReadFiniteDouble(bArr[1], out double cy) &&
                        TryReadFiniteDouble(bArr[2], out double wv) &&
                        TryReadFiniteDouble(bArr[3], out double hv) &&
                        TryReadFiniteDouble(bArr[4], out double ang) &&
                        wv > 0.0 && hv > 0.0)
                    {
                        RotatedBoxAabb(cx, cy, wv, hv, ang, out x1, out y1, out x2, out y2);
                        return true;
                    }
                    return false;
                }
            }
            return false;
        }

        private static bool TryDecodeMaskArray(JToken maskArrTok, out byte[] rawBin, out int mw, out int mh)
        {
            rawBin = null;
            mw = 0;
            mh = 0;
            if (!(maskArrTok is JArray rows) || rows.Count == 0) return false;
            mh = rows.Count;
            if (!(rows[0] is JArray firstRow) || firstRow.Count == 0) return false;
            mw = firstRow.Count;
            if ((long)mh * mw > int.MaxValue) return false;

            var buf = new byte[mh * mw];
            for (int y = 0; y < mh; y++)
            {
                if (!(rows[y] is JArray row) || row.Count != mw) return false;
                int rowBase = y * mw;
                for (int x = 0; x < mw; x++)
                {
                    JToken cell = row[x];
                    if (cell == null) return false;
                    if (cell.Type == JTokenType.Boolean)
                    {
                        buf[rowBase + x] = cell.Value<bool>() ? (byte)1 : (byte)0;
                    }
                    else if (TryReadFiniteDouble(cell, out double dv))
                    {
                        buf[rowBase + x] = dv > 127.0 ? (byte)1 : (byte)0;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
            rawBin = buf;
            return true;
        }

        private static bool TryDecodeRleToBinary(JToken rleTok, out byte[] rawBin, out int mw, out int mh)
        {
            rawBin = null;
            mw = 0;
            mh = 0;
            if (!(rleTok is JObject rleObj)) return false;
            if (!(rleObj["runs"] is JArray runs)) return false;
            if (!TryReadInt(rleObj["width"], out mw) || !TryReadInt(rleObj["height"], out mh)) return false;
            if (mw <= 0 || mh <= 0 || (long)mw * mh > int.MaxValue) return false;

            int total = mw * mh;
            var flat = new byte[total];
            int idx = 0;
            int val = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                if (idx >= total) break;
                if (!TryReadInt(runs[i], out int count)) return false;
                if (count <= 0)
                {
                    val ^= 1;
                    continue;
                }
                int writeCount = Math.Min(count, total - idx);
                if (val == 1 && writeCount > 0)
                {
                    for (int k = 0; k < writeCount; k++)
                    {
                        flat[idx + k] = 1;
                    }
                }
                idx += writeCount;
                val ^= 1;
            }
            rawBin = flat;
            return true;
        }

        private static bool HasAnyNonZero(byte[] mask)
        {
            if (mask == null) return false;
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i] != 0) return true;
            }
            return false;
        }

        private static List<List<Point2d>> NormalizePolygonRings(JObject det)
        {
            List<Point2d> ParseSingleRing(JToken obj)
            {
                if (!(obj is JArray arr) || arr.Count < 3) return null;
                var coords = new List<Point2d>(arr.Count);
                for (int i = 0; i < arr.Count; i++)
                {
                    JToken pt = arr[i];
                    double px, py;
                    if (pt is JArray pa && pa.Count >= 2)
                    {
                        if (!TryReadFiniteDouble(pa[0], out px) || !TryReadFiniteDouble(pa[1], out py))
                            return null;
                    }
                    else if (pt is JObject po && po["x"] != null && po["y"] != null)
                    {
                        if (!TryReadFiniteDouble(po["x"], out px) || !TryReadFiniteDouble(po["y"], out py))
                            return null;
                    }
                    else
                    {
                        return null;
                    }
                    coords.Add(new Point2d(px, py));
                }
                return coords.Count >= 3 ? coords : null;
            }

            string[] keys = { "polygon", "poly" };
            for (int ki = 0; ki < keys.Length; ki++)
            {
                if (!(det[keys[ki]] is JArray raw) || raw.Count == 0) continue;
                var single = ParseSingleRing(raw);
                if (single != null)
                {
                    return new List<List<Point2d>> { single };
                }
                var rings = new List<List<Point2d>>();
                for (int i = 0; i < raw.Count; i++)
                {
                    var parsed = ParseSingleRing(raw[i]);
                    if (parsed != null) rings.Add(parsed);
                }
                if (rings.Count > 0) return rings;
            }
            return new List<List<Point2d>>();
        }

        private static bool TryExtractOriginalBinaryMask(
            JObject det,
            double[] c2o,
            bool hasLocalSize,
            int localW,
            int localH,
            bool hasOrigSize,
            int origW,
            int origH,
            out byte[] outMask,
            out int outW,
            out int outH,
            out int outGx1,
            out int outGy1)
        {
            outMask = null;
            outW = 0;
            outH = 0;
            outGx1 = 0;
            outGy1 = 0;

            byte[] rawBin = null;
            int mw = 0, mh = 0;
            if (det["mask_array"] != null && det["mask_array"].Type != JTokenType.Null)
            {
                if (!TryDecodeMaskArray(det["mask_array"], out rawBin, out mw, out mh))
                    rawBin = null;
            }
            if (rawBin == null && det["mask_rle"] is JObject)
            {
                if (!TryDecodeRleToBinary(det["mask_rle"], out rawBin, out mw, out mh))
                    rawBin = null;
            }

            int effOrigW = (hasOrigSize && origW > 0 && origH > 0) ? origW : 0;
            int effOrigH = (hasOrigSize && origW > 0 && origH > 0) ? origH : 0;

            if (rawBin != null)
            {
                if (mh <= 0 || mw <= 0 || !HasAnyNonZero(rawBin))
                    return false;

                int ix1, iy1, ix2, iy2;
                if (hasLocalSize && localW > 0 && localH > 0 && mw == localW && mh == localH)
                {
                    ix1 = 0; iy1 = 0; ix2 = mw; iy2 = mh;
                }
                else if (TryParseLocalAabb(det, out double ax1, out double ay1, out double ax2, out double ay2))
                {
                    ix1 = (int)Math.Floor(ax1);
                    iy1 = (int)Math.Floor(ay1);
                    ix2 = (int)Math.Ceiling(ax2);
                    iy2 = (int)Math.Ceiling(ay2);
                }
                else
                {
                    ix1 = 0; iy1 = 0; ix2 = mw; iy2 = mh;
                }

                int tgtW = ix2 - ix1;
                int tgtH = iy2 - iy1;
                if (tgtW <= 0 || tgtH <= 0 || (long)tgtW * tgtH > int.MaxValue)
                    return false;

                byte[] mBin;
                int curW, curH;
                if (mh == tgtH && mw == tgtW)
                {
                    mBin = rawBin;
                    curW = mw;
                    curH = mh;
                }
                else
                {
                    var tyMap = new int[tgtH];
                    for (int ty = 0; ty < tgtH; ty++)
                    {
                        int sy = (int)Math.Floor((ty + 0.5) * mh / tgtH);
                        tyMap[ty] = sy < mh - 1 ? (sy < 0 ? 0 : sy) : (mh - 1);
                    }
                    var txMap = new int[tgtW];
                    for (int tx = 0; tx < tgtW; tx++)
                    {
                        int sx = (int)Math.Floor((tx + 0.5) * mw / tgtW);
                        txMap[tx] = sx < mw - 1 ? (sx < 0 ? 0 : sx) : (mw - 1);
                    }
                    mBin = new byte[tgtH * tgtW];
                    for (int ty = 0; ty < tgtH; ty++)
                    {
                        int srcRow = tyMap[ty] * mw;
                        int dstRow = ty * tgtW;
                        for (int tx = 0; tx < tgtW; tx++)
                        {
                            mBin[dstRow + tx] = rawBin[srcRow + txMap[tx]];
                        }
                    }
                    curW = tgtW;
                    curH = tgtH;
                }

                int left = ix1;
                int top = iy1;
                if (hasLocalSize && localW > 0 && localH > 0)
                {
                    int cLeft = Math.Max(0, ix1);
                    int cTop = Math.Max(0, iy1);
                    int cRight = Math.Min(localW, ix2);
                    int cBottom = Math.Min(localH, iy2);
                    if (cLeft >= cRight || cTop >= cBottom)
                        return false;
                    if (cLeft != ix1 || cTop != iy1 || cRight != ix2 || cBottom != iy2)
                    {
                        int nw = cRight - cLeft;
                        int nh = cBottom - cTop;
                        var sliced = new byte[nh * nw];
                        int offX = cLeft - ix1;
                        int offY = cTop - iy1;
                        for (int y = 0; y < nh; y++)
                        {
                            Buffer.BlockCopy(mBin, (offY + y) * curW + offX, sliced, y * nw, nw);
                        }
                        mBin = sliced;
                        curW = nw;
                        curH = nh;
                        left = cLeft;
                        top = cTop;
                    }
                }

                if (curH <= 0 || curW <= 0 || !HasAnyNonZero(mBin))
                    return false;

                double dxRaw = c2o[2];
                double dyRaw = c2o[5];
                double dxRound = Math.Round(dxRaw, MidpointRounding.ToEven);
                double dyRound = Math.Round(dyRaw, MidpointRounding.ToEven);
                bool isIntShift =
                    Math.Abs(c2o[0] - 1.0) <= 1e-6 &&
                    Math.Abs(c2o[1]) <= 1e-6 &&
                    Math.Abs(c2o[3]) <= 1e-6 &&
                    Math.Abs(c2o[4] - 1.0) <= 1e-6 &&
                    Math.Abs(c2o[6]) <= 1e-6 &&
                    Math.Abs(c2o[7]) <= 1e-6 &&
                    Math.Abs(c2o[8] - 1.0) <= 1e-6 &&
                    Math.Abs(dxRaw - dxRound) <= 1e-6 &&
                    Math.Abs(dyRaw - dyRound) <= 1e-6;

                byte[] oriMask;
                int gx1, gy1, finalW, finalH;
                if (isIntShift)
                {
                    int dx = (int)dxRound;
                    int dy = (int)dyRound;
                    int rawGx1 = left + dx;
                    int rawGy1 = top + dy;
                    int rawGx2 = rawGx1 + curW;
                    int rawGy2 = rawGy1 + curH;
                    if (effOrigW > 0 && effOrigH > 0)
                    {
                        gx1 = Math.Max(0, rawGx1);
                        gy1 = Math.Max(0, rawGy1);
                        int gx2 = Math.Min(effOrigW, rawGx2);
                        int gy2 = Math.Min(effOrigH, rawGy2);
                        if (gx1 >= gx2 || gy1 >= gy2) return false;
                        finalW = gx2 - gx1;
                        finalH = gy2 - gy1;
                        if (finalW == curW && finalH == curH)
                        {
                            oriMask = mBin;
                        }
                        else
                        {
                            oriMask = new byte[finalH * finalW];
                            int offX = gx1 - rawGx1;
                            int offY = gy1 - rawGy1;
                            for (int y = 0; y < finalH; y++)
                            {
                                Buffer.BlockCopy(mBin, (offY + y) * curW + offX, oriMask, y * finalW, finalW);
                            }
                        }
                    }
                    else
                    {
                        gx1 = rawGx1;
                        gy1 = rawGy1;
                        finalW = curW;
                        finalH = curH;
                        oriMask = mBin;
                    }
                }
                else
                {
                    Point2d c0 = TransformPoint2D(c2o, left, top);
                    Point2d c1 = TransformPoint2D(c2o, left + curW, top);
                    Point2d c2 = TransformPoint2D(c2o, left + curW, top + curH);
                    Point2d c3 = TransformPoint2D(c2o, left, top + curH);
                    double minCx = Math.Min(Math.Min(c0.X, c1.X), Math.Min(c2.X, c3.X));
                    double minCy = Math.Min(Math.Min(c0.Y, c1.Y), Math.Min(c2.Y, c3.Y));
                    double maxCx = Math.Max(Math.Max(c0.X, c1.X), Math.Max(c2.X, c3.X));
                    double maxCy = Math.Max(Math.Max(c0.Y, c1.Y), Math.Max(c2.Y, c3.Y));
                    if (!IsFinite(minCx) || !IsFinite(minCy) || !IsFinite(maxCx) || !IsFinite(maxCy))
                        return false;

                    gx1 = (int)Math.Floor(minCx);
                    gy1 = (int)Math.Floor(minCy);
                    int gx2 = (int)Math.Ceiling(maxCx);
                    int gy2 = (int)Math.Ceiling(maxCy);
                    if (effOrigW > 0 && effOrigH > 0)
                    {
                        gx1 = Math.Max(0, gx1);
                        gy1 = Math.Max(0, gy1);
                        gx2 = Math.Min(effOrigW, gx2);
                        gy2 = Math.Min(effOrigH, gy2);
                    }
                    finalW = gx2 - gx1;
                    finalH = gy2 - gy1;
                    if (finalW <= 0 || finalH <= 0 || (long)finalW * finalH > int.MaxValue)
                        return false;
                    if (!TryInvert3x3(c2o, out double[] o2c))
                        return false;

                    oriMask = new byte[finalH * finalW];
                    for (int oy = 0; oy < finalH; oy++)
                    {
                        double py = gy1 + oy + 0.5;
                        int rowOffset = oy * finalW;
                        for (int ox = 0; ox < finalW; ox++)
                        {
                            double px = gx1 + ox + 0.5;
                            double lx = o2c[0] * px + o2c[1] * py + o2c[2];
                            double ly = o2c[3] * px + o2c[4] * py + o2c[5];
                            int mx = (int)Math.Floor(lx) - left;
                            int my = (int)Math.Floor(ly) - top;
                            if (mx >= 0 && mx < curW && my >= 0 && my < curH)
                            {
                                oriMask[rowOffset + ox] = mBin[my * curW + mx];
                            }
                        }
                    }
                }

                if (!HasAnyNonZero(oriMask)) return false;
                outMask = oriMask;
                outW = finalW;
                outH = finalH;
                outGx1 = gx1;
                outGy1 = gy1;
                return true;
            }

            var rings = NormalizePolygonRings(det);
            if (rings.Count == 0) return false;

            var oriRings = new List<List<Point2d>>(rings.Count);
            double pMinX = double.PositiveInfinity, pMinY = double.PositiveInfinity;
            double pMaxX = double.NegativeInfinity, pMaxY = double.NegativeInfinity;
            for (int ri = 0; ri < rings.Count; ri++)
            {
                var ring = rings[ri];
                var tRing = new List<Point2d>(ring.Count);
                for (int pi = 0; pi < ring.Count; pi++)
                {
                    Point2d tp = TransformPoint2D(c2o, ring[pi].X, ring[pi].Y);
                    if (!IsFinite(tp.X) || !IsFinite(tp.Y)) return false;
                    if (tp.X < pMinX) pMinX = tp.X;
                    if (tp.Y < pMinY) pMinY = tp.Y;
                    if (tp.X > pMaxX) pMaxX = tp.X;
                    if (tp.Y > pMaxY) pMaxY = tp.Y;
                    tRing.Add(tp);
                }
                oriRings.Add(tRing);
            }
            if (!IsFinite(pMinX) || !IsFinite(pMinY) || !IsFinite(pMaxX) || !IsFinite(pMaxY))
                return false;

            int pgx1 = (int)Math.Floor(pMinX);
            int pgy1 = (int)Math.Floor(pMinY);
            int pgx2 = (int)Math.Ceiling(pMaxX) + 1;
            int pgy2 = (int)Math.Ceiling(pMaxY) + 1;
            if (effOrigW > 0 && effOrigH > 0)
            {
                pgx1 = Math.Max(0, Math.Min(effOrigW - 1, pgx1));
                pgy1 = Math.Max(0, Math.Min(effOrigH - 1, pgy1));
                pgx2 = Math.Max(pgx1 + 1, Math.Min(effOrigW, pgx2));
                pgy2 = Math.Max(pgy1 + 1, Math.Min(effOrigH, pgy2));
            }
            int pOutW = Math.Max(1, pgx2 - pgx1);
            int pOutH = Math.Max(1, pgy2 - pgy1);
            if ((long)pOutW * pOutH > int.MaxValue) return false;

            var shiftedPolys = new Point[oriRings.Count][];
            for (int ri = 0; ri < oriRings.Count; ri++)
            {
                var tRing = oriRings[ri];
                var arr = new Point[tRing.Count];
                for (int pi = 0; pi < tRing.Count; pi++)
                {
                    int sx = (int)Math.Round(tRing[pi].X - pgx1, MidpointRounding.ToEven);
                    int sy = (int)Math.Round(tRing[pi].Y - pgy1, MidpointRounding.ToEven);
                    arr[pi] = new Point(sx, sy);
                }
                shiftedPolys[ri] = arr;
            }

            using (var canvas = new Mat(pOutH, pOutW, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.FillPoly(canvas, shiftedPolys, new Scalar(1));
                var polyBytes = new byte[pOutH * pOutW];
                System.Runtime.InteropServices.Marshal.Copy(canvas.Data, polyBytes, 0, polyBytes.Length);
                if (!HasAnyNonZero(polyBytes)) return false;
                outMask = polyBytes;
                outW = pOutW;
                outH = pOutH;
                outGx1 = pgx1;
                outGy1 = pgy1;
                return true;
            }
        }

        private static double Hypot(double dx, double dy)
        {
            double ax = Math.Abs(dx);
            double ay = Math.Abs(dy);
            if (ax < ay)
            {
                double t = ax;
                ax = ay;
                ay = t;
            }
            if (ax == 0.0) return 0.0;
            double r = ay / ax;
            return ax * Math.Sqrt(1.0 + r * r);
        }

        private static bool KasaCircleFit(IList<Point2d> pts, out double cx, out double cy, out double r)
        {
            cx = cy = r = 0.0;
            int n = pts != null ? pts.Count : 0;
            if (n < 3) return false;

            double sumX = 0.0, sumY = 0.0;
            for (int i = 0; i < n; i++)
            {
                sumX += pts[i].X;
                sumY += pts[i].Y;
            }
            double meanX = sumX / n;
            double meanY = sumY / n;

            double suu = 0.0, suv = 0.0, svv = 0.0, suz = 0.0, svz = 0.0, szz = 0.0;
            for (int i = 0; i < n; i++)
            {
                double u = pts[i].X - meanX;
                double v = pts[i].Y - meanY;
                double z = u * u + v * v;
                suu += u * u;
                suv += u * v;
                svv += v * v;
                suz += u * z;
                svz += v * z;
                szz += z;
            }
            double det = suu * svv - suv * suv;
            if (Math.Abs(det) <= 1e-12) return false;
            double uc = 0.5 * (svv * suz - suv * svz) / det;
            double vc = 0.5 * (suu * svz - suv * suz) / det;
            double rSq = uc * uc + vc * vc + szz / n;
            if (!IsFinite(rSq) || rSq <= 1e-12) return false;
            cx = meanX + uc;
            cy = meanY + vc;
            r = Math.Sqrt(rSq);
            return IsFinite(cx) && IsFinite(cy) && IsFinite(r);
        }

        private static bool TaubinCircleFit(IList<Point2d> pts, out double cx, out double cy, out double r)
        {
            cx = cy = r = 0.0;
            int n = pts != null ? pts.Count : 0;
            if (n < 3) return false;

            double sumX = 0.0, sumY = 0.0;
            for (int i = 0; i < n; i++)
            {
                sumX += pts[i].X;
                sumY += pts[i].Y;
            }
            double meanX = sumX / n;
            double meanY = sumY / n;

            var xArr = new double[n];
            var yArr = new double[n];
            double sumZ = 0.0;
            for (int i = 0; i < n; i++)
            {
                double dx = pts[i].X - meanX;
                double dy = pts[i].Y - meanY;
                xArr[i] = dx;
                yArr[i] = dy;
                sumZ += dx * dx + dy * dy;
            }
            double zMean = sumZ / n;
            if (!IsFinite(zMean) || zMean <= 1e-12) return false;
            double scale = Math.Sqrt(zMean);

            double sxx = 0.0, sxy = 0.0, syy = 0.0, sxz = 0.0, syz = 0.0, szz = 0.0;
            for (int i = 0; i < n; i++)
            {
                double xn = xArr[i] / scale;
                double yn = yArr[i] / scale;
                double zn = xn * xn + yn * yn;
                sxx += xn * xn;
                sxy += xn * yn;
                syy += yn * yn;
                sxz += xn * zn;
                syz += yn * zn;
                szz += zn * zn;
            }
            double mxx = sxx / n;
            double mxy = sxy / n;
            double myy = syy / n;
            double mxz = sxz / n;
            double myz = syz / n;
            double mzz = szz / n;

            double mz = mxx + myy;
            double covXy = mxx * myy - mxy * mxy;
            double varZ = mzz - mz * mz;
            double a3 = 4.0 * mz;
            double a2 = -3.0 * mz * mz - mzz;
            double a1 = varZ * mz + 4.0 * covXy * mz - mxz * mxz - myz * myz;
            double a0 = mxz * (mxz * myy - myz * mxy) + myz * (myz * mxx - mxz * mxy) - varZ * covXy;
            double a22 = a2 + a2;
            double a33 = a3 + a3 + a3;

            double eta = 0.0;
            double yVal = a0;
            for (int iter = 0; iter < 20; iter++)
            {
                double dy = a1 + eta * (a22 + eta * a33);
                if (Math.Abs(dy) <= 1e-15) break;
                double etaNew = eta - yVal / dy;
                if (!IsFinite(etaNew) || etaNew < 0.0) etaNew = 0.0;
                double yNew = a0 + etaNew * (a1 + etaNew * (a2 + etaNew * a3));
                if (Math.Abs(etaNew - eta) <= 1e-12)
                {
                    eta = etaNew;
                    break;
                }
                eta = etaNew;
                yVal = yNew;
            }

            double g11 = mxx - eta;
            double g12 = mxy;
            double g22 = myy - eta;
            double det = g11 * g22 - g12 * g12;
            if (Math.Abs(det) <= 1e-15)
                return KasaCircleFit(pts, out cx, out cy, out r);

            double ucN = 0.5 * (mxz * g22 - myz * g12) / det;
            double vcN = 0.5 * (myz * g11 - mxz * g12) / det;
            double rSqN = ucN * ucN + vcN * vcN + mz + 2.0 * eta;
            if (!IsFinite(rSqN) || rSqN <= 1e-12)
                return KasaCircleFit(pts, out cx, out cy, out r);

            cx = meanX + ucN * scale;
            cy = meanY + vcN * scale;
            r = Math.Sqrt(rSqN) * scale;
            if (!IsFinite(cx) || !IsFinite(cy) || !IsFinite(r))
                return KasaCircleFit(pts, out cx, out cy, out r);
            return true;
        }

        private static double DeterministicMedian(double[] values)
        {
            if (values == null || values.Length == 0) return 0.0;
            var sorted = (double[])values.Clone();
            Array.Sort(sorted);
            int mid = sorted.Length / 2;
            if ((sorted.Length & 1) == 1)
                return sorted[mid];
            return 0.5 * (sorted[mid - 1] + sorted[mid]);
        }

        private static bool RobustCircleFit(IList<Point2d> pts, int maxIters, out double cx, out double cy, out double r)
        {
            if (!TaubinCircleFit(pts, out cx, out cy, out r))
                return false;

            int n = pts.Count;
            int minKeep = Math.Max(8, n / 3);
            var residuals = new double[n];

            for (int iter = 0; iter < maxIters; iter++)
            {
                for (int i = 0; i < n; i++)
                {
                    residuals[i] = Math.Abs(Hypot(pts[i].X - cx, pts[i].Y - cy) - r);
                }
                double med = DeterministicMedian(residuals);
                double thr = Math.Max(1.5, 2.5 * 1.4826 * med);
                var inliers = new List<Point2d>(n);
                for (int i = 0; i < n; i++)
                {
                    if (residuals[i] <= thr)
                        inliers.Add(pts[i]);
                }
                if (inliers.Count < minKeep) break;
                if (!TaubinCircleFit(inliers, out double ncx, out double ncy, out double nr))
                    break;
                cx = ncx;
                cy = ncy;
                r = nr;
            }
            return true;
        }

        private static void ExtractInnerOrBoundaryPoints(
            byte[] binMask,
            int mw,
            int mh,
            int gx1,
            int gy1,
            out bool isHoleMode,
            out List<Point2d> outPts)
        {
            int ph = mh + 2;
            int pw = mw + 2;
            var grid = new byte[ph * pw];
            for (int y = 0; y < mh; y++)
            {
                int srcRow = y * mw;
                int dstRow = (y + 1) * pw + 1;
                for (int x = 0; x < mw; x++)
                {
                    grid[dstRow + x] = binMask[srcRow + x] > 0 ? (byte)1 : (byte)0;
                }
            }

            // 1) 从 (0, 0) 做 4-连通背景 BFS，将外部背景标记为 2
            var queue = new int[ph * pw];
            int qHead = 0, qTail = 0;
            grid[0] = 2;
            queue[qTail++] = 0;
            while (qHead < qTail)
            {
                int cur = queue[qHead++];
                int r = cur / pw;
                int c = cur - r * pw;
                if (r > 0 && grid[cur - pw] == 0)
                {
                    grid[cur - pw] = 2;
                    queue[qTail++] = cur - pw;
                }
                if (r + 1 < ph && grid[cur + pw] == 0)
                {
                    grid[cur + pw] = 2;
                    queue[qTail++] = cur + pw;
                }
                if (c > 0 && grid[cur - 1] == 0)
                {
                    grid[cur - 1] = 2;
                    queue[qTail++] = cur - 1;
                }
                if (c + 1 < pw && grid[cur + 1] == 0)
                {
                    grid[cur + 1] = 2;
                    queue[qTail++] = cur + 1;
                }
            }

            // 2) 检查内部未访问背景像素总数是否 >= 16，并按行优先取严格最大孔洞
            int interiorZeros = 0;
            for (int r = 1; r <= mh; r++)
            {
                int rowBase = r * pw;
                for (int c = 1; c <= mw; c++)
                {
                    if (grid[rowBase + c] == 0) interiorZeros++;
                }
            }

            if (interiorZeros >= 16)
            {
                List<int> bestHole = null;
                for (int r = 1; r <= mh; r++)
                {
                    int rowBase = r * pw;
                    for (int c = 1; c <= mw; c++)
                    {
                        int start = rowBase + c;
                        if (grid[start] != 0) continue;

                        var comp = new List<int>();
                        qHead = 0;
                        qTail = 0;
                        grid[start] = 3;
                        comp.Add(start);
                        queue[qTail++] = start;
                        while (qHead < qTail)
                        {
                            int cur = queue[qHead++];
                            int cr = cur / pw;
                            int cc = cur - cr * pw;
                            if (cr > 0 && grid[cur - pw] == 0)
                            {
                                grid[cur - pw] = 3;
                                comp.Add(cur - pw);
                                queue[qTail++] = cur - pw;
                            }
                            if (cr + 1 < ph && grid[cur + pw] == 0)
                            {
                                grid[cur + pw] = 3;
                                comp.Add(cur + pw);
                                queue[qTail++] = cur + pw;
                            }
                            if (cc > 0 && grid[cur - 1] == 0)
                            {
                                grid[cur - 1] = 3;
                                comp.Add(cur - 1);
                                queue[qTail++] = cur - 1;
                            }
                            if (cc + 1 < pw && grid[cur + 1] == 0)
                            {
                                grid[cur + 1] = 3;
                                comp.Add(cur + 1);
                                queue[qTail++] = cur + 1;
                            }
                        }
                        if (bestHole == null || comp.Count > bestHole.Count)
                        {
                            bestHole = comp;
                        }
                    }
                }

                if (bestHole != null && bestHole.Count >= 16)
                {
                    var holeGrid = new bool[ph * pw];
                    for (int i = 0; i < bestHole.Count; i++)
                    {
                        holeGrid[bestHole[i]] = true;
                    }

                    var holePts = new List<Point2d>();
                    for (int y = 0; y < mh; y++)
                    {
                        int maskRow = y * mw;
                        int padRow = (y + 1) * pw;
                        for (int x = 0; x < mw; x++)
                        {
                            if (binMask[maskRow + x] == 0) continue;
                            int pIdx = padRow + (x + 1);
                            if (holeGrid[pIdx - pw] || holeGrid[pIdx + pw] || holeGrid[pIdx - 1] || holeGrid[pIdx + 1])
                            {
                                holePts.Add(new Point2d(x + (double)gx1 + 0.5, y + (double)gy1 + 0.5));
                            }
                        }
                    }
                    if (holePts.Count >= 8)
                    {
                        isHoleMode = true;
                        outPts = holePts;
                        return;
                    }
                }
            }

            // 3) 无拓扑内孔（非闭合 C 形圆弧）：按行优先提取全体 4-邻域前景边界像素中心
            var fgPad = new bool[ph * pw];
            for (int y = 0; y < mh; y++)
            {
                int maskRow = y * mw;
                int padRow = (y + 1) * pw + 1;
                for (int x = 0; x < mw; x++)
                {
                    fgPad[padRow + x] = binMask[maskRow + x] > 0;
                }
            }

            var arcPts = new List<Point2d>();
            for (int y = 0; y < mh; y++)
            {
                int padRow = (y + 1) * pw;
                for (int x = 0; x < mw; x++)
                {
                    int pIdx = padRow + (x + 1);
                    if (!fgPad[pIdx]) continue;
                    if (!fgPad[pIdx - pw] || !fgPad[pIdx + pw] || !fgPad[pIdx - 1] || !fgPad[pIdx + 1])
                    {
                        arcPts.Add(new Point2d(x + (double)gx1 + 0.5, y + (double)gy1 + 0.5));
                    }
                }
            }
            isHoleMode = false;
            outPts = arcPts;
        }

        private static void FitInnerCircle(
            byte[] binMask,
            int mw,
            int mh,
            int gx1,
            int gy1,
            out double cx,
            out double cy,
            out double rInner)
        {
            ExtractInnerOrBoundaryPoints(binMask, mw, mh, gx1, gy1, out bool isHoleMode, out List<Point2d> bndPts);
            if (bndPts.Count < 6)
            {
                if (bndPts.Count == 0)
                {
                    cx = gx1 + mw * 0.5;
                    cy = gy1 + mh * 0.5;
                    rInner = 0.0;
                    return;
                }
                double sx = 0.0, sy = 0.0;
                for (int i = 0; i < bndPts.Count; i++)
                {
                    sx += bndPts[i].X;
                    sy += bndPts[i].Y;
                }
                cx = sx / bndPts.Count;
                cy = sy / bndPts.Count;
                rInner = 0.0;
                return;
            }

            if (isHoleMode)
            {
                if (RobustCircleFit(bndPts, 4, out cx, out cy, out rInner))
                    return;
            }

            if (!TaubinCircleFit(bndPts, out cx, out cy, out double rCur))
            {
                double sx = 0.0, sy = 0.0;
                for (int i = 0; i < bndPts.Count; i++)
                {
                    sx += bndPts[i].X;
                    sy += bndPts[i].Y;
                }
                cx = sx / bndPts.Count;
                cy = sy / bndPts.Count;
                rInner = 0.0;
                return;
            }

            const int numBins = 360;
            double twoPi = 2.0 * Math.PI;
            double scaleBin = numBins / twoPi;
            IList<Point2d> innerPts = bndPts;

            var minDist = new double[numBins];
            var minIdx = new int[numBins];
            var occMask = new bool[numBins];

            for (int iter = 0; iter < 5; iter++)
            {
                for (int b = 0; b < numBins; b++)
                {
                    minDist[b] = double.PositiveInfinity;
                    minIdx[b] = -1;
                    occMask[b] = false;
                }

                for (int idx = 0; idx < bndPts.Count; idx++)
                {
                    double dx = bndPts[idx].X - cx;
                    double dy = bndPts[idx].Y - cy;
                    double d = Hypot(dx, dy);
                    double angle = Math.Atan2(dy, dx);
                    if (angle < 0.0) angle += twoPi;
                    int b = (int)Math.Floor(angle * scaleBin);
                    if (b < 0) b = 0;
                    else if (b >= numBins) b = numBins - 1;
                    if (d < minDist[b])
                    {
                        minDist[b] = d;
                        minIdx[b] = idx;
                    }
                }

                int occupiedCount = 0;
                for (int b = 0; b < numBins; b++)
                {
                    if (minIdx[b] >= 0)
                    {
                        occMask[b] = true;
                        occupiedCount++;
                    }
                }
                if (occupiedCount < 6) break;

                var eroded = (bool[])occMask.Clone();
                for (int eStep = 0; eStep < 2; eStep++)
                {
                    var next = new bool[numBins];
                    for (int b = 0; b < numBins; b++)
                    {
                        next[b] = eroded[(b + numBins - 1) % numBins] && eroded[b] && eroded[(b + 1) % numBins];
                    }
                    eroded = next;
                }

                int erodedCount = 0;
                for (int b = 0; b < numBins; b++)
                {
                    if (eroded[b]) erodedCount++;
                }
                bool[] useMask = erodedCount >= 6 ? eroded : occMask;

                var candPts = new List<Point2d>(erodedCount >= 6 ? erodedCount : occupiedCount);
                for (int b = 0; b < numBins; b++)
                {
                    if (useMask[b])
                        candPts.Add(bndPts[minIdx[b]]);
                }

                if (!RobustCircleFit(candPts, 4, out double ncx, out double ncy, out double nr))
                    break;
                innerPts = candPts;
                cx = ncx;
                cy = ncy;
                rCur = nr;
            }

            if (RobustCircleFit(innerPts, 4, out double fcx, out double fcy, out double fr))
            {
                cx = fcx;
                cy = fcy;
                rInner = fr;
                return;
            }
            rInner = rCur;
        }

        private static bool TryRayBoxStepRange(
            double cxLocal,
            double cyLocal,
            double cosT,
            double sinT,
            int mw,
            int mh,
            double step,
            out long sStart,
            out long sEnd)
        {
            sStart = 0;
            sEnd = 0;
            if (!IsFinite(cxLocal) || !IsFinite(cyLocal))
                return false;

            double tMin = 0.0;
            double tMax = double.PositiveInfinity;

            for (int axis = 0; axis < 2; axis++)
            {
                double origin = axis == 0 ? cxLocal : cyLocal;
                double dir = axis == 0 ? cosT : sinT;
                double low = -0.5;
                double high = (axis == 0 ? mw : mh) + 0.5;
                if (Math.Abs(dir) <= 1e-12)
                {
                    if (origin < low || origin > high)
                        return false;
                }
                else
                {
                    double t1 = (low - origin) / dir;
                    double t2 = (high - origin) / dir;
                    double nearT = Math.Min(t1, t2);
                    double farT = Math.Max(t1, t2);
                    if (nearT > tMin) tMin = nearT;
                    if (farT < tMax) tMax = farT;
                    if (tMin > tMax)
                        return false;
                }
            }

            if (!IsFinite(tMin) || !IsFinite(tMax) || tMax < 0.0)
                return false;

            double rawStart = Math.Floor(tMin / step);
            double rawEnd = Math.Ceiling(tMax / step);
            if (!IsFinite(rawStart) || !IsFinite(rawEnd) || Math.Abs(rawEnd) > 1e15)
                return false;

            sStart = Math.Max(0L, (long)rawStart);
            sEnd = (long)rawEnd + 1L;
            return sEnd > sStart;
        }

        private static void MeasureRayWidths(
            byte[] binMask,
            int mw,
            int mh,
            int gx1,
            int gy1,
            double cx,
            double cy,
            int numRays,
            bool includeMissedRays,
            out double stdVal,
            out double meanVal,
            out int hitRays)
        {
            const double step = 0.25;
            double cxLocal = cx - gx1;
            double cyLocal = cy - gy1;

            var measured = new List<double>(numRays);
            hitRays = 0;
            double twoPi = 2.0 * Math.PI;

            for (int k = 0; k < numRays; k++)
            {
                double theta = twoPi * k / numRays;
                double cosT = Math.Cos(theta);
                double sinT = Math.Sin(theta);
                int fgSteps = 0;

                if (TryRayBoxStepRange(cxLocal, cyLocal, cosT, sinT, mw, mh, step, out long sStart, out long sEnd))
                {
                    for (long s = sStart; s < sEnd; s++)
                    {
                        double t = s * step;
                        int ix = (int)Math.Floor(cxLocal + t * cosT);
                        int iy = (int)Math.Floor(cyLocal + t * sinT);
                        if (ix >= 0 && ix < mw && iy >= 0 && iy < mh)
                        {
                            if (binMask[iy * mw + ix] > 0)
                                fgSteps++;
                        }
                    }
                }

                if (fgSteps > 0)
                {
                    hitRays++;
                    measured.Add(fgSteps * step);
                }
                else if (includeMissedRays)
                {
                    measured.Add(0.0);
                }
            }

            if (measured.Count == 0)
            {
                stdVal = 0.0;
                meanVal = 0.0;
                return;
            }

            double sum = 0.0;
            for (int i = 0; i < measured.Count; i++)
            {
                sum += measured[i];
            }
            meanVal = sum / measured.Count;

            double sumSq = 0.0;
            for (int i = 0; i < measured.Count; i++)
            {
                double diff = measured[i] - meanVal;
                sumSq += diff * diff;
            }
            double variance = sumSq / measured.Count;
            stdVal = Math.Sqrt(Math.Max(0.0, variance));
        }
    }
}
