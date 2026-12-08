using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 模块名称：焊盘补全（post_process/pad_post_process）
    /// 对齐 Python: post_process/pad_post_process
    ///
    /// 行为：
    /// - 针对分类结果为 target_categories（默认 ["电容", "电阻"]）的图像结果：
    ///   - 统计每个元器件主体（默认 "noumenon"）最小外接矩形长轴两侧的焊盘（默认 "pad"）；
    ///   - 两侧均有焊盘：保持不变；
    ///   - 仅一侧有焊盘：沿主体长轴对称镜像补全对侧焊盘；
    ///   - 两侧均无焊盘：按 height_ratio（默认 1.1）与 width_ratio（默认 0.29）生成两侧对称焊盘。
    /// - 第二路分类结果通过 ExtraInputsIn[0].ResultList 读取（对应输入端口 cls_results）。
    /// </summary>
    public class PadPostProcess : BaseModule
    {
        static PadPostProcess()
        {
            ModuleRegistry.Register("post_process/pad_post_process", typeof(PadPostProcess));
        }

        private sealed class BodyInfo
        {
            public JObject Det;
            public Point2d Center;
            public double Length;
            public double Height;
            public Point2d UAxis;
            public Point2d VAxis;
            public readonly List<AttachedPadInfo> PosPads = new List<AttachedPadInfo>();
            public readonly List<AttachedPadInfo> NegPads = new List<AttachedPadInfo>();
        }

        private sealed class PadCandidate
        {
            public JObject Det;
            public RotatedRect Rect;
            public Point2d[] BoxPts;
            public Point2d Center;
            public double Area;
            public double Score;
        }

        private sealed class AttachedPadInfo
        {
            public PadCandidate Pad;
            public double UMin;
            public double UMax;
            public double VMin;
            public double VMax;
        }

        public PadPostProcess(
            int nodeId,
            string title = null,
            Dictionary<string, object> properties = null,
            ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        private static HashSet<string> ParseTargetCategories(Dictionary<string, object> props)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (props == null || !props.TryGetValue("target_categories", out object raw))
            {
                set.Add("电容");
                set.Add("电阻");
                return set;
            }

            if (raw == null)
            {
                return set;
            }

            if (raw is string singleText)
            {
                string trimmed = singleText.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    set.Add(trimmed);
                }
                return set;
            }

            if (raw is JArray jArr)
            {
                foreach (JToken token in jArr)
                {
                    if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
                    {
                        continue;
                    }
                    string text = token.ToString().Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        set.Add(text);
                    }
                }
                return set;
            }

            if (raw is IEnumerable enumerable)
            {
                foreach (object item in enumerable)
                {
                    if (item == null || item is bool)
                    {
                        continue;
                    }
                    string text = Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        set.Add(text);
                    }
                }
            }

            return set;
        }

        private string ReadNonEmptyString(string key, string defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object raw) && raw is string s)
            {
                string trimmed = s.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    return trimmed;
                }
            }
            return defaultValue;
        }

        private double ReadPositiveDouble(string key, double defaultValue)
        {
            if (Properties == null || !Properties.TryGetValue(key, out object raw) || raw == null || raw is bool)
            {
                return defaultValue;
            }
            try
            {
                double val = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (double.IsNaN(val) || double.IsInfinity(val) || val <= 0.0)
                {
                    return defaultValue;
                }
                return val;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static int SafeInt(JToken token, int defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                return defaultValue;
            }
            try
            {
                return token.Value<int>();
            }
            catch
            {
                return defaultValue;
            }
        }

        private static double SafeScore(JObject det, double defaultValue)
        {
            if (det == null) return defaultValue;
            JToken token = det["score"];
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                return defaultValue;
            }
            try
            {
                double val = token.Value<double>();
                return (double.IsNaN(val) || double.IsInfinity(val)) ? defaultValue : val;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static bool SafeBool(JToken token, bool defaultValue)
        {
            if (token != null && token.Type == JTokenType.Boolean)
            {
                return token.Value<bool>();
            }
            return defaultValue;
        }

        private static string SafeString(JToken token)
        {
            if (token != null && token.Type == JTokenType.String)
            {
                return token.Value<string>()?.Trim();
            }
            return null;
        }

        private static bool IsFinite(double val)
        {
            return !double.IsNaN(val) && !double.IsInfinity(val);
        }

        private static bool SafeDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                return false;
            }
            if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer && token.Type != JTokenType.String)
            {
                return false;
            }
            try
            {
                value = Convert.ToDouble(((JValue)token).Value, CultureInfo.InvariantCulture);
                return IsFinite(value);
            }
            catch
            {
                return false;
            }
        }

        private static bool HasValidPolygon(JObject det)
        {
            if (det == null) return false;
            return TryExtractPolygonPoints(det["polygon"], out _) ||
                   TryExtractPolygonPoints(det["poly"], out _);
        }

        private static JToken CanonicalizeToken(JToken token)
        {
            if (token is JObject obj)
            {
                var ordered = new JObject();
                foreach (JProperty prop in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    ordered.Add(new JProperty(prop.Name, CanonicalizeToken(prop.Value)));
                }
                return ordered;
            }
            if (token is JArray arr)
            {
                var copy = new JArray();
                for (int i = 0; i < arr.Count; i++)
                {
                    copy.Add(CanonicalizeToken(arr[i]));
                }
                return copy;
            }
            if (token != null && (token.Type == JTokenType.Float || token.Type == JTokenType.Integer))
            {
                if (SafeDouble(token, out double num))
                {
                    return new JValue(Math.Round(num, 6, MidpointRounding.AwayFromZero));
                }
            }
            return token?.DeepClone() ?? JValue.CreateNull();
        }

        private static string SerializeTransform(JToken transform)
        {
            if (!(transform is JObject)) return null;
            return CanonicalizeToken(transform).ToString(Formatting.None);
        }

        private static string ExtractTop1CategoryName(JObject entry)
        {
            if (entry == null) return null;
            JToken entryCat = entry["category_name"];
            if (entryCat != null && entryCat.Type == JTokenType.String)
            {
                string text = entryCat.Value<string>()?.Trim();
                if (!string.IsNullOrEmpty(text)) return text;
            }

            var dets = entry["sample_results"] as JArray;
            if (dets == null || dets.Count == 0) return null;

            string bestName = null;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < dets.Count; i++)
            {
                if (!(dets[i] is JObject det)) continue;
                JToken catToken = det["category_name"];
                if (catToken == null || catToken.Type != JTokenType.String) continue;
                string name = catToken.Value<string>()?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                double sc = SafeScore(det, 0.0);
                if (bestName == null || sc > bestScore)
                {
                    bestScore = sc;
                    bestName = name;
                }
            }
            return bestName;
        }

        private static void BuildClsMaps(
            JArray clsResults,
            out Dictionary<int, string> indexMap,
            out Dictionary<int, string> originMap,
            out Dictionary<string, string> transformMap)
        {
            indexMap = new Dictionary<int, string>();
            originMap = new Dictionary<int, string>();
            transformMap = new Dictionary<string, string>();
            if (clsResults == null) return;

            for (int i = 0; i < clsResults.Count; i++)
            {
                if (!(clsResults[i] is JObject entry)) continue;
                if (!string.Equals(SafeString(entry["type"]), "local", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string label = ExtractTop1CategoryName(entry);
                if (string.IsNullOrEmpty(label)) continue;

                int idx = SafeInt(entry["index"], -1);
                if (idx >= 0 && !indexMap.ContainsKey(idx))
                {
                    indexMap[idx] = label;
                }

                int oidx = SafeInt(entry["origin_index"], -1);
                if (oidx >= 0 && !originMap.ContainsKey(oidx))
                {
                    originMap[oidx] = label;
                }

                string sig = SerializeTransform(entry["transform"]);
                if (!string.IsNullOrEmpty(sig) && !transformMap.ContainsKey(sig))
                {
                    transformMap[sig] = label;
                }
            }
        }

        private static string ResolveClsLabel(
            JObject entry,
            Dictionary<int, string> indexMap,
            Dictionary<int, string> originMap,
            Dictionary<string, string> transformMap)
        {
            if (entry == null) return null;
            string sig = SerializeTransform(entry["transform"]);
            if (!string.IsNullOrEmpty(sig) && transformMap.TryGetValue(sig, out string byTransform))
            {
                return byTransform;
            }

            int idx = SafeInt(entry["index"], -1);
            if (idx >= 0 && indexMap.TryGetValue(idx, out string byIdx)) return byIdx;

            int oidx = SafeInt(entry["origin_index"], -1);
            if (oidx >= 0 && originMap.TryGetValue(oidx, out string byOrigin)) return byOrigin;

            return null;
        }

        private static bool ResolveImageSize(JObject entry, List<ModuleImage> images, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (images == null || images.Count == 0 || entry == null) return false;

            ModuleImage matched = null;
            int idx = SafeInt(entry["index"], -1);
            if (idx >= 0 && idx < images.Count)
            {
                matched = images[idx];
            }
            else
            {
                int oidx = SafeInt(entry["origin_index"], -1);
                if (oidx >= 0)
                {
                    for (int i = 0; i < images.Count; i++)
                    {
                        if (images[i] != null && images[i].OriginalIndex == oidx)
                        {
                            matched = images[i];
                            break;
                        }
                    }
                    if (matched == null && oidx < images.Count)
                    {
                        matched = images[oidx];
                    }
                }
            }

            if (matched == null || matched.ImageObject == null || matched.ImageObject.Empty())
            {
                return false;
            }

            width = matched.ImageObject.Width;
            height = matched.ImageObject.Height;
            return width > 0 && height > 0;
        }

        private static bool IsClassificationItem(
            JObject det,
            string bodyCategory,
            string padCategory,
            bool hasImageSize,
            int imgW,
            int imgH)
        {
            if (det == null) return false;
            JToken catToken = det["category_name"];
            if (catToken == null || catToken.Type != JTokenType.String) return false;
            string cname = catToken.Value<string>()?.Trim();
            if (string.IsNullOrEmpty(cname)) return false;

            if (string.Equals(cname, bodyCategory, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cname, padCategory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (SafeBool(det["with_mask"], false)) return false;
            if (det["mask_rle"] is JObject || (det["mask_array"] != null && det["mask_array"].Type != JTokenType.Null))
            {
                return false;
            }
            if ((det["polygon"] != null && det["polygon"].Type != JTokenType.Null) ||
                (det["poly"] != null && det["poly"].Type != JTokenType.Null))
            {
                return false;
            }

            var bbox = det["bbox"] as JArray;
            if (bbox == null || bbox.Count == 0)
            {
                return true;
            }

            if (hasImageSize && bbox.Count >= 4 && !SafeBool(det["with_angle"], false))
            {
                double ang = 0.0;
                if (SafeDouble(bbox[0], out double x) &&
                    SafeDouble(bbox[1], out double y) &&
                    SafeDouble(bbox[2], out double w) &&
                    SafeDouble(bbox[3], out double h) &&
                    (bbox.Count < 5 || SafeDouble(bbox[4], out ang)))
                {
                    bool fullCenter = Math.Abs(x - imgW * 0.5) <= 2.0 && Math.Abs(y - imgH * 0.5) <= 2.0;
                    bool fullOrigin = Math.Abs(x) <= 2.0 && Math.Abs(y) <= 2.0;
                    if ((fullCenter || fullOrigin) &&
                        Math.Abs(w - imgW) <= 2.0 &&
                        Math.Abs(h - imgH) <= 2.0 &&
                        Math.Abs(ang) <= 1e-3)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool ShouldProcessEntry(
            JObject entry,
            HashSet<string> targetSet,
            bool hasClsStream,
            Dictionary<int, string> indexMap,
            Dictionary<int, string> originMap,
            Dictionary<string, string> transformMap,
            string bodyCategory,
            string padCategory,
            bool hasImageSize,
            int imgW,
            int imgH)
        {
            if (targetSet == null || targetSet.Count == 0) return true;

            if (hasClsStream)
            {
                string label = ResolveClsLabel(entry, indexMap, originMap, transformMap);
                return !string.IsNullOrEmpty(label) && targetSet.Contains(label.Trim());
            }

            var dets = entry["sample_results"] as JArray;
            if (dets == null) return true;

            string bestClsLabel = null;
            double bestClsScore = double.NegativeInfinity;
            for (int i = 0; i < dets.Count; i++)
            {
                if (!(dets[i] is JObject det)) continue;
                if (IsClassificationItem(det, bodyCategory, padCategory, hasImageSize, imgW, imgH))
                {
                    double sc = SafeScore(det, 0.0);
                    if (bestClsLabel == null || sc > bestClsScore)
                    {
                        bestClsScore = sc;
                        bestClsLabel = SafeString(det["category_name"]);
                    }
                }
            }

            if (!string.IsNullOrEmpty(bestClsLabel))
            {
                return targetSet.Contains(bestClsLabel);
            }
            return true;
        }

        private static bool TryExtractPolygonPoints(JToken raw, out List<Point2f> points)
        {
            points = null;
            if (!(raw is JArray arr) || arr.Count == 0) return false;

            // 支持 [[x,y],...] 与 [[[x,y],...]]
            JArray targetRing = arr;
            if (arr[0] is JArray firstItem && firstItem.Count > 0 && firstItem[0] is JArray)
            {
                JArray bestRing = null;
                foreach (JToken token in arr)
                {
                    if (token is JArray ring && ring.Count >= 3 && (bestRing == null || ring.Count > bestRing.Count))
                    {
                        bestRing = ring;
                    }
                }
                if (bestRing == null) return false;
                targetRing = bestRing;
            }

            if (targetRing.Count < 3) return false;
            var pts = new List<Point2f>(targetRing.Count);
            foreach (JToken ptToken in targetRing)
            {
                if (!(ptToken is JArray ptArr) || ptArr.Count < 2) return false;
                try
                {
                    float px = ptArr[0].Value<float>();
                    float py = ptArr[1].Value<float>();
                    if (float.IsNaN(px) || float.IsInfinity(px) || float.IsNaN(py) || float.IsInfinity(py))
                    {
                        return false;
                    }
                    pts.Add(new Point2f(px, py));
                }
                catch
                {
                    return false;
                }
            }

            if (pts.Count < 3) return false;
            points = pts;
            return true;
        }

        private static bool TryExtractMinAreaRect(JObject det, out RotatedRect rect)
        {
            rect = default(RotatedRect);
            if (det == null) return false;

            var bbox = det["bbox"] as JArray;
            JToken maskRle = det["mask_rle"];
            if (maskRle != null && maskRle.Type == JTokenType.Object && bbox != null && bbox.Count == 4 && !SafeBool(det["with_angle"], false))
            {
                if (SafeDouble(bbox[0], out double bx) &&
                    SafeDouble(bbox[1], out double by) &&
                    SafeDouble(bbox[2], out double bwRaw) &&
                    SafeDouble(bbox[3], out double bhRaw) &&
                    bwRaw > 0.0 && bhRaw > 0.0)
                {
                    try
                    {
                        using (Mat decoded = MaskRleUtils.MaskInfoToMat(maskRle))
                        {
                            if (!decoded.Empty())
                            {
                                using (var bin = new Mat())
                                {
                                    Cv2.Threshold(decoded, bin, 127.0, 255.0, ThresholdTypes.Binary);
                                    Cv2.FindContours(bin, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
                                    if (contours != null && contours.Length > 0)
                                    {
                                        Point[] largest = contours[0];
                                        double bestArea = Cv2.ContourArea(largest);
                                        for (int i = 1; i < contours.Length; i++)
                                        {
                                            double area = Cv2.ContourArea(contours[i]);
                                            if (area > bestArea)
                                            {
                                                bestArea = area;
                                                largest = contours[i];
                                            }
                                        }
                                        if (largest.Length > 0)
                                        {
                                            int mw = Math.Max(1, decoded.Width);
                                            int mh = Math.Max(1, decoded.Height);
                                            double fx1 = Math.Floor(bx);
                                            double fy1 = Math.Floor(by);
                                            double cx2 = Math.Ceiling(bx + bwRaw);
                                            double cy2 = Math.Ceiling(by + bhRaw);
                                            double ox, oy, sx, sy;
                                            if (mw == Math.Max(1, (int)(cx2 - fx1)) && mh == Math.Max(1, (int)(cy2 - fy1)))
                                            {
                                                ox = fx1;
                                                oy = fy1;
                                                sx = 1.0;
                                                sy = 1.0;
                                            }
                                            else
                                            {
                                                ox = bx;
                                                oy = by;
                                                sx = bwRaw / mw;
                                                sy = bhRaw / mh;
                                            }

                                            var pts = new Point2f[largest.Length];
                                            for (int i = 0; i < largest.Length; i++)
                                            {
                                                pts[i] = new Point2f(
                                                    (float)(ox + (largest[i].X + 0.5) * sx),
                                                    (float)(oy + (largest[i].Y + 0.5) * sy));
                                            }
                                            RotatedRect rr = Cv2.MinAreaRect(pts);
                                            double rad = rr.Angle * Math.PI / 180.0;
                                            double stepW = Math.Sqrt(Math.Pow(sx * Math.Cos(rad), 2.0) + Math.Pow(sy * Math.Sin(rad), 2.0));
                                            double stepH = Math.Sqrt(Math.Pow(sx * Math.Sin(rad), 2.0) + Math.Pow(sy * Math.Cos(rad), 2.0));
                                            float rwAdj = (float)(rr.Size.Width + stepW);
                                            float rhAdj = (float)(rr.Size.Height + stepH);
                                            if (rwAdj > 0.0f && rhAdj > 0.0f)
                                            {
                                                rect = new RotatedRect(rr.Center, new Size2f(rwAdj, rhAdj), rr.Angle);
                                                return true;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (TryExtractPolygonPoints(det["polygon"], out List<Point2f> polyPts) ||
                TryExtractPolygonPoints(det["poly"], out polyPts))
            {
                RotatedRect rr = Cv2.MinAreaRect(polyPts);
                if (rr.Size.Width > 0.0f && rr.Size.Height > 0.0f)
                {
                    rect = rr;
                    return true;
                }
            }

            if (bbox != null && bbox.Count >= 5)
            {
                if (SafeDouble(bbox[0], out double cx) &&
                    SafeDouble(bbox[1], out double cy) &&
                    SafeDouble(bbox[2], out double w) &&
                    SafeDouble(bbox[3], out double h) &&
                    SafeDouble(bbox[4], out double angRad) &&
                    w > 0.0 && h > 0.0)
                {
                    rect = new RotatedRect(new Point2f((float)cx, (float)cy), new Size2f((float)w, (float)h), (float)(angRad * 180.0 / Math.PI));
                    return true;
                }
            }

            bool withAngle = SafeBool(det["with_angle"], false);
            if (bbox != null && bbox.Count == 4 && withAngle)
            {
                if (SafeDouble(bbox[0], out double cx) &&
                    SafeDouble(bbox[1], out double cy) &&
                    SafeDouble(bbox[2], out double w) &&
                    SafeDouble(bbox[3], out double h) &&
                    SafeDouble(det["angle"], out double angRad) &&
                    w > 0.0 && h > 0.0 && angRad > -99.0)
                {
                    rect = new RotatedRect(new Point2f((float)cx, (float)cy), new Size2f((float)w, (float)h), (float)(angRad * 180.0 / Math.PI));
                    return true;
                }
            }

            if (bbox != null && bbox.Count == 4)
            {
                if (SafeDouble(bbox[0], out double bx) &&
                    SafeDouble(bbox[1], out double by) &&
                    SafeDouble(bbox[2], out double bw) &&
                    SafeDouble(bbox[3], out double bh) &&
                    bw > 0.0 && bh > 0.0)
                {
                    rect = new RotatedRect(new Point2f((float)(bx + bw * 0.5), (float)(by + bh * 0.5)), new Size2f((float)bw, (float)bh), 0.0f);
                    return true;
                }
            }

            return false;
        }

        private static void CanonicalAxes(
            RotatedRect rect,
            out Point2d center,
            out double length,
            out double height,
            out Point2d uAxis,
            out Point2d vAxis)
        {
            double ang = rect.Angle * Math.PI / 180.0;
            var axW = new Point2d(Math.Cos(ang), Math.Sin(ang));
            var axH = new Point2d(-Math.Sin(ang), Math.Cos(ang));

            double w = rect.Size.Width;
            double h = rect.Size.Height;
            if (w >= h)
            {
                length = w;
                height = h;
                uAxis = axW;
                vAxis = axH;
            }
            else
            {
                length = h;
                height = w;
                uAxis = axH;
                vAxis = new Point2d(-axW.X, -axW.Y);
            }

            if (uAxis.X < -1e-6 || (Math.Abs(uAxis.X) <= 1e-6 && uAxis.Y < 0.0))
            {
                uAxis = new Point2d(-uAxis.X, -uAxis.Y);
                vAxis = new Point2d(-vAxis.X, -vAxis.Y);
            }

            center = new Point2d(rect.Center.X, rect.Center.Y);
            length = Math.Max(1e-3, length);
            height = Math.Max(1e-3, height);
        }

        private static double Dot(Point2d a, Point2d b) => a.X * b.X + a.Y * b.Y;

        private static bool HasValidMask(JObject det)
        {
            return det != null && det["mask_rle"] is JObject maskObj && maskObj["runs"] is JArray;
        }

        private static bool IsRotatedBoxDet(JObject det)
        {
            if (det == null) return false;
            var bbox = det["bbox"] as JArray;
            if (bbox != null && bbox.Count >= 5) return true;
            return SafeBool(det["with_angle"], false) &&
                   SafeDouble(det["angle"], out double ang) &&
                   ang > -99.0;
        }

        private static double NormalizeAngleLe90Rad(double angRad)
        {
            double x = (angRad + Math.PI * 0.5) % Math.PI;
            if (x < 0.0) x += Math.PI;
            return x - Math.PI * 0.5;
        }

        private static Point2d[] MakeQuadFromUv(
            Point2d center,
            Point2d uAxis,
            Point2d vAxis,
            double u0,
            double u1,
            double v0,
            double v1)
        {
            return new[]
            {
                new Point2d(center.X + u0 * uAxis.X + v0 * vAxis.X, center.Y + u0 * uAxis.Y + v0 * vAxis.Y),
                new Point2d(center.X + u1 * uAxis.X + v0 * vAxis.X, center.Y + u1 * uAxis.Y + v0 * vAxis.Y),
                new Point2d(center.X + u1 * uAxis.X + v1 * vAxis.X, center.Y + u1 * uAxis.Y + v1 * vAxis.Y),
                new Point2d(center.X + u0 * uAxis.X + v1 * vAxis.X, center.Y + u0 * uAxis.Y + v1 * vAxis.Y)
            };
        }

        private static JObject BuildPadDetection(
            Point2d[] quad,
            Point2d uAxis,
            double uLen,
            double vLen,
            string padCategory,
            int padCategoryId,
            double padScore,
            bool useMask,
            bool useRbox,
            bool usePolygon,
            bool hasImageSize,
            int imgW,
            int imgH,
            Point2d nc,
            Point2d vAxis,
            double u0,
            double u1,
            double v0,
            double v1,
            bool hasRboxOverride = false,
            Point2d rboxCenter = default(Point2d),
            double rboxAngleRad = 0.0)
        {
            double minX = quad[0].X, maxX = quad[0].X;
            double minY = quad[0].Y, maxY = quad[0].Y;
            for (int i = 1; i < 4; i++)
            {
                if (quad[i].X < minX) minX = quad[i].X;
                if (quad[i].X > maxX) maxX = quad[i].X;
                if (quad[i].Y < minY) minY = quad[i].Y;
                if (quad[i].Y > maxY) maxY = quad[i].Y;
            }

            int x1 = (int)Math.Floor(minX);
            int y1 = (int)Math.Floor(minY);
            int x2 = (int)Math.Ceiling(maxX);
            int y2 = (int)Math.Ceiling(maxY);

            if (hasImageSize)
            {
                x1 = Math.Max(0, x1);
                y1 = Math.Max(0, y1);
                x2 = Math.Min(imgW, x2);
                y2 = Math.Min(imgH, y2);
            }

            if (x2 <= x1 || y2 <= y1)
            {
                return null;
            }

            if (useMask)
            {
                int bw = x2 - x1;
                int bh = y2 - y1;
                double uLo = Math.Min(u0, u1);
                double uHi = Math.Max(u0, u1);
                double vLo = Math.Min(v0, v1);
                double vHi = Math.Max(v0, v1);
                using (var mask = new Mat(bh, bw, MatType.CV_8UC1, Scalar.Black))
                {
                    int minRx = bw, maxRx = -1, minRy = bh, maxRy = -1;
                    var indexer = mask.GetGenericIndexer<byte>();
                    for (int py = 0; py < bh; py++)
                    {
                        double dy = y1 + py + 0.5 - nc.Y;
                        for (int px = 0; px < bw; px++)
                        {
                            double dx = x1 + px + 0.5 - nc.X;
                            double u = dx * uAxis.X + dy * uAxis.Y;
                            double v = dx * vAxis.X + dy * vAxis.Y;
                            if (u >= uLo - 1e-9 && u <= uHi + 1e-9 && v >= vLo - 1e-9 && v <= vHi + 1e-9)
                            {
                                indexer[py, px] = 255;
                                if (px < minRx) minRx = px;
                                if (px > maxRx) maxRx = px;
                                if (py < minRy) minRy = py;
                                if (py > maxRy) maxRy = py;
                            }
                        }
                    }

                    if (maxRx < minRx || maxRy < minRy) return null;
                    int tightW = maxRx - minRx + 1;
                    int tightH = maxRy - minRy + 1;
                    using (var roi = new Mat(mask, new Rect(minRx, minRy, tightW, tightH)))
                    using (var tightMask = roi.Clone())
                    {
                        int area = Cv2.CountNonZero(tightMask);
                        if (area <= 0) return null;

                        int outX1 = x1 + minRx;
                        int outY1 = y1 + minRy;
                        JObject maskRle = MaskRleUtils.MatToMaskInfo(tightMask);
                        return new JObject
                        {
                            ["category_id"] = padCategoryId,
                            ["category_name"] = padCategory,
                            ["score"] = padScore,
                            ["area"] = area,
                            ["bbox"] = new JArray((double)outX1, (double)outY1, (double)tightW, (double)tightH),
                            ["with_bbox"] = true,
                            ["with_angle"] = false,
                            ["angle"] = -100.0,
                            ["with_mask"] = true,
                            ["mask_rle"] = maskRle
                        };
                    }
                }
            }

            if (useRbox)
            {
                double cx, cy;
                if (hasRboxOverride)
                {
                    cx = rboxCenter.X;
                    cy = rboxCenter.Y;
                }
                else
                {
                    cx = 0.0;
                    cy = 0.0;
                    for (int i = 0; i < 4; i++)
                    {
                        cx += quad[i].X;
                        cy += quad[i].Y;
                    }
                    cx *= 0.25;
                    cy *= 0.25;
                }
                if (hasImageSize)
                {
                    cx = Math.Min(Math.Max(cx, 0.0), imgW);
                    cy = Math.Min(Math.Max(cy, 0.0), imgH);
                }
                double rw = Math.Max(1.0, uLen);
                double rh = Math.Max(1.0, vLen);
                double rawAng = hasRboxOverride ? rboxAngleRad : Math.Atan2(uAxis.Y, uAxis.X);
                if (rw < rh)
                {
                    double tmp = rw;
                    rw = rh;
                    rh = tmp;
                    rawAng += Math.PI * 0.5;
                }
                double angRad = NormalizeAngleLe90Rad(rawAng);
                return new JObject
                {
                    ["category_id"] = padCategoryId,
                    ["category_name"] = padCategory,
                    ["score"] = padScore,
                    ["area"] = rw * rh,
                    ["bbox"] = new JArray(cx, cy, rw, rh, angRad),
                    ["with_bbox"] = true,
                    ["with_angle"] = true,
                    ["angle"] = angRad,
                    ["with_mask"] = false
                };
            }

            if (usePolygon)
            {
                var contour = new Point2f[4];
                var polyArr = new JArray();
                for (int i = 0; i < 4; i++)
                {
                    double px = quad[i].X;
                    double py = quad[i].Y;
                    if (hasImageSize)
                    {
                        px = Math.Min(Math.Max(px, 0.0), imgW);
                        py = Math.Min(Math.Max(py, 0.0), imgH);
                    }
                    contour[i] = new Point2f((float)px, (float)py);
                    polyArr.Add(new JArray(px, py));
                }
                double polyArea = Cv2.ContourArea(contour);
                double boxWPoly = x2 - x1;
                double boxHPoly = y2 - y1;
                return new JObject
                {
                    ["category_id"] = padCategoryId,
                    ["category_name"] = padCategory,
                    ["score"] = padScore,
                    ["area"] = polyArea > 0.0 ? polyArea : boxWPoly * boxHPoly,
                    ["bbox"] = new JArray((double)x1, (double)y1, boxWPoly, boxHPoly),
                    ["with_bbox"] = true,
                    ["with_angle"] = false,
                    ["angle"] = -100.0,
                    ["with_mask"] = false,
                    ["polygon"] = polyArr
                };
            }

            double boxW = x2 - x1;
            double boxH = y2 - y1;
            return new JObject
            {
                ["category_id"] = padCategoryId,
                ["category_name"] = padCategory,
                ["score"] = padScore,
                ["area"] = boxW * boxH,
                ["bbox"] = new JArray((double)x1, (double)y1, boxW, boxH),
                ["with_bbox"] = true,
                ["with_angle"] = false,
                ["angle"] = -100.0,
                ["with_mask"] = false
            };
        }

        private static JArray ProcessSampleResults(
            JArray dets,
            string bodyCategory,
            string padCategory,
            double heightRatio,
            double widthRatio,
            bool hasImageSize,
            int imgW,
            int imgH,
            out bool changed)
        {
            changed = false;
            var bodies = new List<BodyInfo>();
            var pads = new List<PadCandidate>();

            for (int i = 0; i < dets.Count; i++)
            {
                if (!(dets[i] is JObject det)) continue;
                string cname = SafeString(det["category_name"]);
                if (string.IsNullOrEmpty(cname)) continue;

                if (string.Equals(cname, bodyCategory, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractMinAreaRect(det, out RotatedRect rect))
                    {
                        CanonicalAxes(rect, out Point2d nc, out double nLen, out double nHeight, out Point2d uAxis, out Point2d vAxis);
                        bodies.Add(new BodyInfo
                        {
                            Det = det,
                            Center = nc,
                            Length = nLen,
                            Height = nHeight,
                            UAxis = uAxis,
                            VAxis = vAxis
                        });
                    }
                }
                else if (string.Equals(cname, padCategory, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractMinAreaRect(det, out RotatedRect rect))
                    {
                        Point2f[] fPts = Cv2.BoxPoints(rect);
                        var dPts = new Point2d[4];
                        for (int k = 0; k < 4; k++)
                        {
                            dPts[k] = new Point2d(fPts[k].X, fPts[k].Y);
                        }
                        pads.Add(new PadCandidate
                        {
                            Det = det,
                            Rect = rect,
                            BoxPts = dPts,
                            Center = new Point2d(rect.Center.X, rect.Center.Y),
                            Area = (double)rect.Size.Width * rect.Size.Height,
                            Score = SafeScore(det, 0.0)
                        });
                    }
                }
            }

            if (bodies.Count == 0)
            {
                return dets;
            }

            if (pads.Count > 0)
            {
                for (int bi = 0; bi < bodies.Count; bi++)
                {
                    BodyInfo body = bodies[bi];
                    if (body.Length / Math.Max(1e-3, body.Height) >= 1.15) continue;

                    int nearbyCount = 0;
                    double sumDu = 0.0;
                    double sumDv = 0.0;
                    for (int pi = 0; pi < pads.Count; pi++)
                    {
                        var rel = new Point2d(pads[pi].Center.X - body.Center.X, pads[pi].Center.Y - body.Center.Y);
                        double du = Dot(rel, body.UAxis);
                        double dv = Dot(rel, body.VAxis);
                        if (Math.Abs(du) <= body.Length * 1.5 && Math.Abs(dv) <= body.Height * 1.5)
                        {
                            nearbyCount++;
                            sumDu += Math.Abs(du);
                            sumDv += Math.Abs(dv);
                        }
                    }

                    if (nearbyCount > 0 && sumDv > sumDu)
                    {
                        Point2d newU = body.VAxis;
                        var newV = new Point2d(-body.UAxis.X, -body.UAxis.Y);
                        if (newU.X < -1e-6 || (Math.Abs(newU.X) <= 1e-6 && newU.Y < 0.0))
                        {
                            newU = new Point2d(-newU.X, -newU.Y);
                            newV = new Point2d(-newV.X, -newV.Y);
                        }
                        body.UAxis = newU;
                        body.VAxis = newV;
                        double tmp = body.Length;
                        body.Length = body.Height;
                        body.Height = tmp;
                    }
                }
            }

            for (int pi = 0; pi < pads.Count; pi++)
            {
                PadCandidate pad = pads[pi];
                int bestBodyIdx = -1;
                double bestDist = double.PositiveInfinity;
                double bestPcU = 0.0, bestUMin = 0.0, bestUMax = 0.0, bestVMin = 0.0, bestVMax = 0.0;

                for (int bi = 0; bi < bodies.Count; bi++)
                {
                    BodyInfo body = bodies[bi];
                    var relC = new Point2d(pad.Center.X - body.Center.X, pad.Center.Y - body.Center.Y);
                    double pcU = Dot(relC, body.UAxis);
                    double pcV = Dot(relC, body.VAxis);
                    if (Math.Abs(pcU) > body.Length * 1.5 || Math.Abs(pcV) > body.Height * 1.2)
                    {
                        continue;
                    }

                    double uHalf = Math.Max(1e-3, body.Length * 0.5);
                    double vHalf = Math.Max(1e-3, body.Height * 0.5);
                    double normDist = (pcU / uHalf) * (pcU / uHalf) + (pcV / vHalf) * (pcV / vHalf);
                    if (normDist < bestDist)
                    {
                        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
                        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
                        for (int k = 0; k < 4; k++)
                        {
                            var relP = new Point2d(pad.BoxPts[k].X - body.Center.X, pad.BoxPts[k].Y - body.Center.Y);
                            double u = Dot(relP, body.UAxis);
                            double v = Dot(relP, body.VAxis);
                            if (u < uMin) uMin = u;
                            if (u > uMax) uMax = u;
                            if (v < vMin) vMin = v;
                            if (v > vMax) vMax = v;
                        }
                        bestDist = normDist;
                        bestBodyIdx = bi;
                        bestPcU = pcU;
                        bestUMin = uMin;
                        bestUMax = uMax;
                        bestVMin = vMin;
                        bestVMax = vMax;
                    }
                }

                if (bestBodyIdx >= 0)
                {
                    var attached = new AttachedPadInfo
                    {
                        Pad = pad,
                        UMin = bestUMin,
                        UMax = bestUMax,
                        VMin = bestVMin,
                        VMax = bestVMax
                    };
                    if (bestPcU >= 0.0)
                    {
                        bodies[bestBodyIdx].PosPads.Add(attached);
                    }
                    else
                    {
                        bodies[bestBodyIdx].NegPads.Add(attached);
                    }
                }
            }

            int fallbackPadCatId = 0;
            for (int i = 0; i < pads.Count; i++)
            {
                int cid = SafeInt(pads[i].Det["category_id"], -1);
                if (cid >= 0)
                {
                    fallbackPadCatId = cid;
                    break;
                }
            }

            bool anyMaskInEntry = false;
            for (int i = 0; i < bodies.Count && !anyMaskInEntry; i++)
            {
                if (HasValidMask(bodies[i].Det)) anyMaskInEntry = true;
            }
            for (int i = 0; i < pads.Count && !anyMaskInEntry; i++)
            {
                if (HasValidMask(pads[i].Det)) anyMaskInEntry = true;
            }

            var generated = new List<JObject>();
            for (int bi = 0; bi < bodies.Count; bi++)
            {
                BodyInfo body = bodies[bi];
                if (body.PosPads.Count > 0 && body.NegPads.Count > 0) continue;

                bool useMask = anyMaskInEntry || HasValidMask(body.Det);
                bool useRbox = !useMask && IsRotatedBoxDet(body.Det);
                bool usePolygon = !useMask && !useRbox && HasValidPolygon(body.Det);

                if (body.PosPads.Count > 0 || body.NegPads.Count > 0)
                {
                    List<AttachedPadInfo> refList = body.PosPads.Count > 0 ? body.PosPads : body.NegPads;
                    AttachedPadInfo refInfo = refList[0];
                    for (int ri = 1; ri < refList.Count; ri++)
                    {
                        AttachedPadInfo cand = refList[ri];
                        if (cand.Pad.Score > refInfo.Pad.Score ||
                            (Math.Abs(cand.Pad.Score - refInfo.Pad.Score) <= 1e-12 && cand.Pad.Area > refInfo.Pad.Area))
                        {
                            refInfo = cand;
                        }
                    }

                    bool refUseMask = useMask || HasValidMask(refInfo.Pad.Det);
                    bool refUseRbox = !refUseMask && (useRbox || IsRotatedBoxDet(refInfo.Pad.Det));
                    bool refUsePolygon = !refUseMask && !refUseRbox && (usePolygon || HasValidPolygon(refInfo.Pad.Det));

                    double padULen = Math.Max(1.0, refInfo.UMax - refInfo.UMin);
                    double u0, u1;
                    if (body.PosPads.Count > 0)
                    {
                        double innerMag = Math.Max(body.Length * 0.5, refInfo.UMin);
                        double outerMag = innerMag + padULen;
                        u0 = -outerMag;
                        u1 = -innerMag;
                    }
                    else
                    {
                        double innerMag = Math.Max(body.Length * 0.5, -refInfo.UMax);
                        double outerMag = innerMag + padULen;
                        u0 = innerMag;
                        u1 = outerMag;
                    }

                    Point2d[] quad = MakeQuadFromUv(body.Center, body.UAxis, body.VAxis, u0, u1, refInfo.VMin, refInfo.VMax);
                    int cid = SafeInt(refInfo.Pad.Det["category_id"], fallbackPadCatId);
                    if (cid < 0) cid = fallbackPadCatId;
                    double padScore = SafeScore(refInfo.Pad.Det, 1.0);
                    if (padScore <= 0.0) padScore = 1.0;

                    double outULen = Math.Abs(u1 - u0);
                    double outVLen = Math.Max(1.0, Math.Abs(refInfo.VMax - refInfo.VMin));
                    bool hasRboxOverride = false;
                    Point2d rboxCenter = default(Point2d);
                    double rboxAngleRad = 0.0;
                    if (refUseRbox)
                    {
                        RotatedRect refRect = refInfo.Pad.Rect;
                        double prw = Math.Max(1.0, (double)refRect.Size.Width);
                        double prh = Math.Max(1.0, (double)refRect.Size.Height);
                        double pangRad = refRect.Angle * Math.PI / 180.0;
                        var relPc = new Point2d(refInfo.Pad.Center.X - body.Center.X, refInfo.Pad.Center.Y - body.Center.Y);
                        double pcU = Dot(relPc, body.UAxis);
                        double pcV = Dot(relPc, body.VAxis);
                        double newU;
                        if (body.PosPads.Count > 0)
                        {
                            double overlap = Math.Max(0.0, body.Length * 0.5 - refInfo.UMin);
                            newU = -(pcU + overlap);
                        }
                        else
                        {
                            double overlap = Math.Max(0.0, body.Length * 0.5 - (-refInfo.UMax));
                            newU = (-pcU) + overlap;
                        }
                        rboxCenter = new Point2d(
                            body.Center.X + newU * body.UAxis.X + pcV * body.VAxis.X,
                            body.Center.Y + newU * body.UAxis.Y + pcV * body.VAxis.Y);
                        var refDir = new Point2d(Math.Cos(pangRad), Math.Sin(pangRad));
                        double duDir = Dot(refDir, body.UAxis);
                        double dvDir = Dot(refDir, body.VAxis);
                        var reflDir = new Point2d(
                            (-duDir) * body.UAxis.X + dvDir * body.VAxis.X,
                            (-duDir) * body.UAxis.Y + dvDir * body.VAxis.Y);
                        rboxAngleRad = Math.Atan2(reflDir.Y, reflDir.X);
                        outULen = prw;
                        outVLen = prh;
                        hasRboxOverride = true;
                    }

                    JObject newDet = BuildPadDetection(
                        quad,
                        body.UAxis,
                        outULen,
                        outVLen,
                        padCategory,
                        cid,
                        padScore,
                        refUseMask,
                        refUseRbox,
                        refUsePolygon,
                        hasImageSize,
                        imgW,
                        imgH,
                        body.Center,
                        body.VAxis,
                        u0,
                        u1,
                        refInfo.VMin,
                        refInfo.VMax,
                        hasRboxOverride,
                        rboxCenter,
                        rboxAngleRad);
                    if (newDet != null) generated.Add(newDet);
                }
                else
                {
                    double pw = Math.Max(1.0, body.Length * widthRatio);
                    double ph = Math.Max(1.0, body.Height * heightRatio);
                    int cid = fallbackPadCatId;
                    if (cid == 0 && pads.Count == 0)
                    {
                        int bodyCid = SafeInt(body.Det["category_id"], -1);
                        if (bodyCid >= 0) cid = bodyCid;
                    }
                    double padScore = SafeScore(body.Det, 1.0);
                    if (padScore <= 0.0) padScore = 1.0;

                    for (int side = 0; side < 2; side++)
                    {
                        double u0 = side == 0 ? body.Length * 0.5 : -body.Length * 0.5 - pw;
                        double u1 = side == 0 ? body.Length * 0.5 + pw : -body.Length * 0.5;
                        Point2d[] quad = MakeQuadFromUv(body.Center, body.UAxis, body.VAxis, u0, u1, -ph * 0.5, ph * 0.5);
                        JObject newDet = BuildPadDetection(
                            quad,
                            body.UAxis,
                            pw,
                            ph,
                            padCategory,
                            cid,
                            padScore,
                            useMask,
                            useRbox,
                            usePolygon,
                            hasImageSize,
                            imgW,
                            imgH,
                            body.Center,
                            body.VAxis,
                            u0,
                            u1,
                            -ph * 0.5,
                            ph * 0.5);
                        if (newDet != null) generated.Add(newDet);
                    }
                }
            }

            if (generated.Count == 0)
            {
                return dets;
            }

            changed = true;
            var outDets = new JArray(dets);
            for (int i = 0; i < generated.Count; i++)
            {
                outDets.Add(generated[i]);
            }
            return outDets;
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            HashSet<string> targetSet = ParseTargetCategories(Properties);
            string bodyCategory = ReadNonEmptyString("body_category", "noumenon");
            string padCategory = ReadNonEmptyString("pad_category", "pad");
            double heightRatio = ReadPositiveDouble("height_ratio", 1.1);
            double widthRatio = ReadPositiveDouble("width_ratio", 0.29);

            var pair1 = (ExtraInputsIn != null && ExtraInputsIn.Count > 0) ? ExtraInputsIn[0] : null;
            var clsResults = pair1 != null ? (pair1.ResultList ?? new JArray()) : new JArray();
            bool hasClsStream = clsResults.Count > 0;

            Dictionary<int, string> indexMap;
            Dictionary<int, string> originMap;
            Dictionary<string, string> transformMap;
            if (hasClsStream)
            {
                BuildClsMaps(clsResults, out indexMap, out originMap, out transformMap);
            }
            else
            {
                indexMap = new Dictionary<int, string>();
                originMap = new Dictionary<int, string>();
                transformMap = new Dictionary<string, string>();
            }

            var outResults = new JArray();
            for (int i = 0; i < results.Count; i++)
            {
                JToken token = results[i];
                if (!(token is JObject entry) ||
                    !string.Equals(entry.Value<string>("type"), "local", StringComparison.OrdinalIgnoreCase))
                {
                    outResults.Add(token);
                    continue;
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null || dets.Count == 0)
                {
                    outResults.Add(entry);
                    continue;
                }

                bool hasImageSize = ResolveImageSize(entry, images, out int imgW, out int imgH);
                if (!ShouldProcessEntry(
                    entry,
                    targetSet,
                    hasClsStream,
                    indexMap,
                    originMap,
                    transformMap,
                    bodyCategory,
                    padCategory,
                    hasImageSize,
                    imgW,
                    imgH))
                {
                    outResults.Add(entry);
                    continue;
                }

                JArray newDets = ProcessSampleResults(
                    dets,
                    bodyCategory,
                    padCategory,
                    heightRatio,
                    widthRatio,
                    hasImageSize,
                    imgW,
                    imgH,
                    out bool changed);

                if (!changed)
                {
                    outResults.Add(entry);
                    continue;
                }

                var entryCopy = (JObject)entry.DeepClone();
                entryCopy["sample_results"] = newDets;
                outResults.Add(entryCopy);
            }

            return new ModuleIO(images, outResults);
        }
    }
}
