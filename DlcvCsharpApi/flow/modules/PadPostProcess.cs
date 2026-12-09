using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DlcvModules
{
    /// <summary>
    /// 模块名称：焊盘补全（post_process/pad_post_process）
    /// 对齐 Python: post_process/pad_post_process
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
            public double Cx, Cy, Len, Height, Ux, Uy, Vx, Vy;
            public bool IsRbox;
            public readonly List<PadProj> PosPads = new List<PadProj>();
            public readonly List<PadProj> NegPads = new List<PadProj>();
        }

        private sealed class PadItem
        {
            public JObject Det;
            public double Cx, Cy, W, H, Ang, Area, Score;
            public bool IsRbox;
        }

        private sealed class PadProj
        {
            public PadItem Pad;
            public double PcU, PcV, UMin, UMax, VMin, VMax;
        }

        public PadPostProcess(
            int nodeId,
            string title = null,
            Dictionary<string, object> properties = null,
            ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        private static bool SafeDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return false;
            try
            {
                double v = token.Value<double>();
                if (double.IsNaN(v) || double.IsInfinity(v)) return false;
                value = v;
                return true;
            }
            catch { return false; }
        }

        private static int SafeInt(JToken token, int def)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return def;
            try { return Convert.ToInt32(token.Value<double>()); }
            catch { return def; }
        }

        private static double SafeScore(JObject det, double def)
        {
            return det != null && SafeDouble(det["score"], out double v) ? v : def;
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
            if (raw == null) return set;
            if (raw is string str)
            {
                foreach (string s in str.Split(new[] { ',', ';', '，', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = s.Trim();
                    if (t.Length > 0) set.Add(t);
                }
                return set;
            }
            if (raw is IEnumerable seq)
            {
                foreach (object item in seq)
                {
                    string t = Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim();
                    if (!string.IsNullOrEmpty(t)) set.Add(t);
                }
            }
            return set;
        }

        private string ReadNonEmptyString(string key, string def)
        {
            if (Properties != null && Properties.TryGetValue(key, out object raw) && raw != null)
            {
                string s = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return def;
        }

        private double ReadPositiveDouble(string key, double def)
        {
            if (Properties != null && Properties.TryGetValue(key, out object raw) && raw != null && !(raw is bool))
            {
                try
                {
                    double v = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    if (!double.IsNaN(v) && !double.IsInfinity(v) && v > 0.0) return v;
                }
                catch { }
            }
            return def;
        }

        private sealed class ClsMaps
        {
            public readonly Dictionary<int, string> IndexMap = new Dictionary<int, string>();
            public readonly Dictionary<int, string> OriginMap = new Dictionary<int, string>();
            public readonly Dictionary<int, int> OriginCounts = new Dictionary<int, int>();
            public readonly Dictionary<int, bool> OriginHasCrop = new Dictionary<int, bool>();
            public readonly Dictionary<string, string> OriginTransformMap = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> AmbiguousOriginTransforms = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> TransformMap = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> AmbiguousTransforms = new HashSet<string>(StringComparer.Ordinal);
            public bool HasClsTransform;
        }

        private static string MakeOriginTransformKey(int originIndex, string transformSig)
        {
            return originIndex.ToString(CultureInfo.InvariantCulture) + "\u0000" + transformSig;
        }

        private static JToken NormalizeTransformJson(JToken token)
        {
            if (token is JObject obj)
            {
                var normalized = new JObject();
                foreach (var prop in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    normalized[prop.Name] = NormalizeTransformJson(prop.Value);
                }
                return normalized;
            }
            if (token is JArray arr)
            {
                var normalized = new JArray();
                foreach (var item in arr)
                {
                    normalized.Add(NormalizeTransformJson(item));
                }
                return normalized;
            }
            if (token != null && token.Type == JTokenType.Float)
            {
                double v = token.Value<double>();
                if (double.IsNaN(v) || double.IsInfinity(v)) return JValue.CreateNull();
                double r = Math.Round(v, 6, MidpointRounding.AwayFromZero);
                if (r == 0.0) r = 0.0;
                return new JValue(r);
            }
            return token != null ? token.DeepClone() : JValue.CreateNull();
        }

        private static string SerializeTransformKey(JToken token)
        {
            if (!(token is JObject obj) || !obj.HasValues) return null;
            try
            {
                return NormalizeTransformJson(obj).ToString(Formatting.None);
            }
            catch
            {
                return null;
            }
        }

        private static bool HasEffectiveCrop(JObject transformObj)
        {
            if (transformObj == null) return false;
            if (!(transformObj["crop_box"] is JArray cropBox) || cropBox.Count < 4) return false;
            if (!SafeDouble(cropBox[0], out double x) || !SafeDouble(cropBox[1], out double y) ||
                !SafeDouble(cropBox[2], out double w) || !SafeDouble(cropBox[3], out double h) ||
                w <= 0.0 || h <= 0.0)
            {
                return false;
            }
            double ow = 0.0, oh = 0.0;
            bool hasOrig = false;
            if (transformObj["original_size"] is JArray origSize && origSize.Count >= 2 &&
                SafeDouble(origSize[0], out ow) && SafeDouble(origSize[1], out oh) &&
                ow > 0.0 && oh > 0.0)
            {
                hasOrig = true;
            }
            else if (SafeDouble(transformObj["original_width"], out ow) &&
                     SafeDouble(transformObj["original_height"], out oh) &&
                     ow > 0.0 && oh > 0.0)
            {
                hasOrig = true;
            }
            if (hasOrig && Math.Abs(x) <= 1e-6 && Math.Abs(y) <= 1e-6 &&
                Math.Abs(w - ow) <= 1e-6 && Math.Abs(h - oh) <= 1e-6)
            {
                return false;
            }
            return true;
        }

        private static ClsMaps BuildClsMaps(JArray clsResults)
        {
            var maps = new ClsMaps();
            foreach (JToken t in clsResults)
            {
                if (!(t is JObject entry) || !(entry["sample_results"] is JArray sr) || sr.Count == 0) continue;
                string bestLabel = null;
                double bestScore = double.NegativeInfinity;
                foreach (JToken itemToken in sr)
                {
                    if (!(itemToken is JObject item)) continue;
                    string name = item["category_name"]?.Value<string>()?.Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    double sc = SafeScore(item, 0.0);
                    if (bestLabel == null || sc > bestScore) { bestScore = sc; bestLabel = name; }
                }
                if (bestLabel == null) continue;
                int idx = SafeInt(entry["index"], -1);
                int oidx = SafeInt(entry["origin_index"], -1);
                if (idx >= 0 && !maps.IndexMap.ContainsKey(idx)) maps.IndexMap[idx] = bestLabel;
                if (oidx >= 0)
                {
                    if (!maps.OriginMap.ContainsKey(oidx)) maps.OriginMap[oidx] = bestLabel;
                    maps.OriginCounts[oidx] = maps.OriginCounts.TryGetValue(oidx, out int c) ? (c + 1) : 1;
                }
                var transformObj = entry["transform"] as JObject;
                string tSig = SerializeTransformKey(transformObj);
                if (!string.IsNullOrEmpty(tSig))
                {
                    maps.HasClsTransform = true;
                    if (oidx >= 0)
                    {
                        if (HasEffectiveCrop(transformObj)) maps.OriginHasCrop[oidx] = true;
                        string otKey = MakeOriginTransformKey(oidx, tSig);
                        if (!maps.AmbiguousOriginTransforms.Contains(otKey))
                        {
                            if (maps.OriginTransformMap.ContainsKey(otKey))
                            {
                                maps.OriginTransformMap.Remove(otKey);
                                maps.AmbiguousOriginTransforms.Add(otKey);
                            }
                            else
                            {
                                maps.OriginTransformMap[otKey] = bestLabel;
                            }
                        }
                    }
                    if (!maps.AmbiguousTransforms.Contains(tSig))
                    {
                        if (maps.TransformMap.ContainsKey(tSig))
                        {
                            maps.TransformMap.Remove(tSig);
                            maps.AmbiguousTransforms.Add(tSig);
                        }
                        else
                        {
                            maps.TransformMap[tSig] = bestLabel;
                        }
                    }
                }
            }
            return maps;
        }

        private static string ResolveClsLabel(JObject entry, List<ModuleImage> images, ClsMaps maps)
        {
            int idx = SafeInt(entry["index"], -1);
            int oidx = SafeInt(entry["origin_index"], -1);
            string tSig = SerializeTransformKey(entry["transform"]);
            if (string.IsNullOrEmpty(tSig) && maps.HasClsTransform && idx >= 0 && idx < images.Count &&
                images[idx]?.TransformState != null)
            {
                try
                {
                    tSig = SerializeTransformKey(JObject.FromObject(images[idx].TransformState.ToDict()));
                }
                catch { }
            }

            if (maps.HasClsTransform && !string.IsNullOrEmpty(tSig))
            {
                if (oidx >= 0)
                {
                    string otKey = MakeOriginTransformKey(oidx, tSig);
                    if (maps.OriginTransformMap.TryGetValue(otKey, out string matchedOt)) return matchedOt;
                    if (!maps.AmbiguousOriginTransforms.Contains(otKey))
                    {
                        bool singleUnCropped = maps.OriginCounts.TryGetValue(oidx, out int cnt) && cnt == 1 &&
                                               (!maps.OriginHasCrop.TryGetValue(oidx, out bool hasCrop) || !hasCrop);
                        if (singleUnCropped && maps.OriginMap.TryGetValue(oidx, out string originLabel))
                        {
                            return originLabel;
                        }
                        return null;
                    }
                }
                else
                {
                    if (maps.TransformMap.TryGetValue(tSig, out string matchedT)) return matchedT;
                    if (!maps.AmbiguousTransforms.Contains(tSig)) return null;
                }
            }

            if (idx >= 0 && maps.IndexMap.TryGetValue(idx, out string s1)) return s1;
            if (oidx >= 0 && maps.OriginMap.TryGetValue(oidx, out string s2)) return s2;
            return null;
        }

        private static bool ResolveImageSize(JObject entry, List<ModuleImage> images, out int w, out int h)
        {
            w = 0; h = 0;
            foreach (string key in new[] { "index", "origin_index" })
            {
                int idx = SafeInt(entry[key], -1);
                if (idx >= 0 && idx < images.Count && images[idx] != null)
                {
                    var mat = images[idx].ImageObject;
                    if (mat != null && !mat.Empty() && mat.Width > 0 && mat.Height > 0)
                    {
                        w = mat.Width; h = mat.Height;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool ParseBox(JObject det, out double cx, out double cy, out double w, out double h, out double ang, out bool isRbox)
        {
            cx = cy = w = h = ang = 0.0;
            isRbox = false;
            if (det == null || !(det["bbox"] is JArray bbox)) return false;
            if (bbox.Count >= 5)
            {
                if (SafeDouble(bbox[0], out cx) && SafeDouble(bbox[1], out cy) && SafeDouble(bbox[2], out w) &&
                    SafeDouble(bbox[3], out h) && SafeDouble(bbox[4], out ang) && w > 0.0 && h > 0.0)
                {
                    isRbox = true;
                    return true;
                }
                return false;
            }
            if (bbox.Count == 4)
            {
                bool withAng = det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>();
                if (withAng && SafeDouble(det["angle"], out ang) && ang > -99.0)
                {
                    if (SafeDouble(bbox[0], out cx) && SafeDouble(bbox[1], out cy) &&
                        SafeDouble(bbox[2], out w) && SafeDouble(bbox[3], out h) && w > 0.0 && h > 0.0)
                    {
                        isRbox = true;
                        return true;
                    }
                    return false;
                }
                if (SafeDouble(bbox[0], out double bx) && SafeDouble(bbox[1], out double by) &&
                    SafeDouble(bbox[2], out w) && SafeDouble(bbox[3], out h) && w > 0.0 && h > 0.0)
                {
                    cx = bx + w * 0.5;
                    cy = by + h * 0.5;
                    return true;
                }
            }
            return false;
        }

        private static JObject BuildRboxDet(
            string padCategory, int cid, double score,
            double cx, double cy, double rw, double rh, double rawAng,
            bool hasSize, int imgW, int imgH)
        {
            if (hasSize)
            {
                cx = Math.Min(Math.Max(cx, 0.0), imgW);
                cy = Math.Min(Math.Max(cy, 0.0), imgH);
            }
            rw = Math.Max(1.0, rw);
            rh = Math.Max(1.0, rh);
            if (rw < rh) { double t = rw; rw = rh; rh = t; rawAng += Math.PI * 0.5; }
            double ang = (rawAng + Math.PI * 0.5) % Math.PI;
            if (ang < 0.0) ang += Math.PI;
            ang -= Math.PI * 0.5;
            return new JObject
            {
                ["category_id"] = cid,
                ["category_name"] = padCategory,
                ["score"] = score,
                ["area"] = rw * rh,
                ["bbox"] = new JArray(cx, cy, rw, rh, ang),
                ["with_bbox"] = true,
                ["with_angle"] = true,
                ["angle"] = ang,
                ["with_mask"] = false
            };
        }

        private static JObject BuildBboxDet(
            string padCategory, int cid, double score,
            double ncx, double ncy, double ux, double uy, double vx, double vy,
            double u0, double u1, double v0, double v1,
            bool hasSize, int imgW, int imgH)
        {
            double cu = (u0 + u1) * 0.5, cv = (v0 + v1) * 0.5;
            double hu = Math.Abs(u1 - u0) * 0.5, hv = Math.Abs(v1 - v0) * 0.5;
            double cx = ncx + cu * ux + cv * vx, cy = ncy + cu * uy + cv * vy;
            double hx = hu * Math.Abs(ux) + hv * Math.Abs(vx), hy = hu * Math.Abs(uy) + hv * Math.Abs(vy);
            int x1 = (int)Math.Floor(cx - hx), y1 = (int)Math.Floor(cy - hy);
            int x2 = (int)Math.Ceiling(cx + hx), y2 = (int)Math.Ceiling(cy + hy);
            if (hasSize)
            {
                x1 = Math.Max(0, x1); y1 = Math.Max(0, y1);
                x2 = Math.Min(imgW, x2); y2 = Math.Min(imgH, y2);
            }
            if (x2 <= x1 || y2 <= y1) return null;
            double bw = x2 - x1, bh = y2 - y1;
            return new JObject
            {
                ["category_id"] = cid,
                ["category_name"] = padCategory,
                ["score"] = score,
                ["area"] = bw * bh,
                ["bbox"] = new JArray((double)x1, (double)y1, bw, bh),
                ["with_bbox"] = true,
                ["with_angle"] = false,
                ["angle"] = -100.0,
                ["with_mask"] = false
            };
        }

        private static JArray ProcessSampleResults(
            JArray dets, string bodyCategory, string padCategory,
            double heightRatio, double widthRatio, bool hasSize, int imgW, int imgH, out bool changed)
        {
            changed = false;
            var bodies = new List<BodyInfo>();
            var pads = new List<PadItem>();
            int? fallbackCid = null;

            foreach (JToken t in dets)
            {
                if (!(t is JObject det) || !ParseBox(det, out double cx, out double cy, out double w, out double h, out double ang, out bool isRbox))
                    continue;
                string cname = det["category_name"]?.Value<string>()?.Trim();
                if (string.IsNullOrEmpty(cname)) continue;
                if (string.Equals(cname, bodyCategory, StringComparison.OrdinalIgnoreCase))
                {
                    double c = Math.Cos(ang), s = Math.Sin(ang);
                    double len = w >= h ? w : h, ht = w >= h ? h : w;
                    double ux = w >= h ? c : -s, uy = w >= h ? s : c;
                    if (ux < -1e-6 || (Math.Abs(ux) <= 1e-6 && uy < 0.0)) { ux = -ux; uy = -uy; }
                    bodies.Add(new BodyInfo
                    {
                        Det = det, Cx = cx, Cy = cy, Len = len, Height = ht,
                        Ux = ux, Uy = uy, Vx = -uy, Vy = ux, IsRbox = isRbox
                    });
                }
                else if (string.Equals(cname, padCategory, StringComparison.OrdinalIgnoreCase))
                {
                    int cid = SafeInt(det["category_id"], -1);
                    if (!fallbackCid.HasValue && cid >= 0) fallbackCid = cid;
                    pads.Add(new PadItem
                    {
                        Det = det, Cx = cx, Cy = cy, W = w, H = h, Ang = ang,
                        Area = w * h, Score = SafeScore(det, 0.0), IsRbox = isRbox
                    });
                }
            }

            if (bodies.Count == 0) return dets;

            if (pads.Count > 0)
            {
                foreach (BodyInfo b in bodies)
                {
                    if (b.Len / Math.Max(1e-3, b.Height) >= 1.15) continue;
                    double sDu = 0.0, sDv = 0.0;
                    foreach (PadItem p in pads)
                    {
                        double du = (p.Cx - b.Cx) * b.Ux + (p.Cy - b.Cy) * b.Uy;
                        double dv = (p.Cx - b.Cx) * b.Vx + (p.Cy - b.Cy) * b.Vy;
                        if (Math.Abs(du) <= b.Len * 1.5 && Math.Abs(dv) <= b.Height * 1.5)
                        {
                            sDu += Math.Abs(du);
                            sDv += Math.Abs(dv);
                        }
                    }
                    if (sDv > sDu)
                    {
                        bool pos = b.Vx > 1e-6 || (Math.Abs(b.Vx) <= 1e-6 && b.Vy >= 0.0);
                        double nux = pos ? b.Vx : -b.Vx, nuy = pos ? b.Vy : -b.Vy;
                        b.Ux = nux; b.Uy = nuy; b.Vx = -nuy; b.Vy = nux;
                        double tmp = b.Len; b.Len = b.Height; b.Height = tmp;
                    }
                }
            }

            foreach (PadItem p in pads)
            {
                double pcos = Math.Cos(p.Ang), psin = Math.Sin(p.Ang);
                int bestIdx = -1;
                double bestDist = double.PositiveInfinity;
                PadProj bestProj = null;
                for (int bi = 0; bi < bodies.Count; bi++)
                {
                    BodyInfo b = bodies[bi];
                    double pcU = (p.Cx - b.Cx) * b.Ux + (p.Cy - b.Cy) * b.Uy;
                    double pcV = (p.Cx - b.Cx) * b.Vx + (p.Cy - b.Cy) * b.Vy;
                    if (Math.Abs(pcU) > b.Len * 1.5 || Math.Abs(pcV) > b.Height * 1.2) continue;
                    double d = Math.Pow(pcU / Math.Max(1e-3, b.Len * 0.5), 2.0) + Math.Pow(pcV / Math.Max(1e-3, b.Height * 0.5), 2.0);
                    if (d < bestDist)
                    {
                        double hu = 0.5 * (p.W * Math.Abs(pcos * b.Ux + psin * b.Uy) + p.H * Math.Abs(-psin * b.Ux + pcos * b.Uy));
                        double hv = 0.5 * (p.W * Math.Abs(pcos * b.Vx + psin * b.Vy) + p.H * Math.Abs(-psin * b.Vx + pcos * b.Vy));
                        bestDist = d; bestIdx = bi;
                        bestProj = new PadProj { Pad = p, PcU = pcU, PcV = pcV, UMin = pcU - hu, UMax = pcU + hu, VMin = pcV - hv, VMax = pcV + hv };
                    }
                }
                if (bestIdx >= 0 && bestProj != null)
                {
                    if (bestProj.PcU >= 0.0) bodies[bestIdx].PosPads.Add(bestProj);
                    else bodies[bestIdx].NegPads.Add(bestProj);
                }
            }

            int padCid = fallbackCid ?? 0;
            var generated = new List<JObject>();
            foreach (BodyInfo b in bodies)
            {
                if (b.PosPads.Count > 0 && b.NegPads.Count > 0) continue;
                if (b.PosPads.Count > 0 || b.NegPads.Count > 0)
                {
                    bool hasPos = b.PosPads.Count > 0;
                    List<PadProj> refs = hasPos ? b.PosPads : b.NegPads;
                    PadProj refInfo = refs[0];
                    for (int ri = 1; ri < refs.Count; ri++)
                    {
                        PadProj cand = refs[ri];
                        if (cand.Pad.Score > refInfo.Pad.Score ||
                            (Math.Abs(cand.Pad.Score - refInfo.Pad.Score) <= 1e-12 && cand.Pad.Area > refInfo.Pad.Area))
                            refInfo = cand;
                    }
                    PadItem rp = refInfo.Pad;
                    int cid = SafeInt(rp.Det["category_id"], padCid);
                    if (cid < 0) cid = padCid;
                    double score = SafeScore(rp.Det, 1.0);
                    if (score <= 0.0) score = 1.0;

                    if (b.IsRbox || rp.IsRbox)
                    {
                        double overlap = hasPos ? Math.Max(0.0, b.Len * 0.5 - refInfo.UMin) : Math.Max(0.0, b.Len * 0.5 + refInfo.UMax);
                        double newU = hasPos ? -(refInfo.PcU + overlap) : (-refInfo.PcU + overlap);
                        double pcos = Math.Cos(rp.Ang), psin = Math.Sin(rp.Ang);
                        double du = pcos * b.Ux + psin * b.Uy, dv = pcos * b.Vx + psin * b.Vy;
                        double newAng = Math.Atan2(-du * b.Uy + dv * b.Vy, -du * b.Ux + dv * b.Vx);
                        generated.Add(BuildRboxDet(
                            padCategory, cid, score,
                            b.Cx + newU * b.Ux + refInfo.PcV * b.Vx, b.Cy + newU * b.Uy + refInfo.PcV * b.Vy,
                            rp.W, rp.H, newAng, hasSize, imgW, imgH));
                    }
                    else
                    {
                        double plen = Math.Max(1.0, refInfo.UMax - refInfo.UMin);
                        double inner = hasPos ? Math.Max(b.Len * 0.5, refInfo.UMin) : Math.Max(b.Len * 0.5, -refInfo.UMax);
                        double u0 = hasPos ? -(inner + plen) : inner;
                        double u1 = hasPos ? -inner : (inner + plen);
                        JObject g = BuildBboxDet(padCategory, cid, score, b.Cx, b.Cy, b.Ux, b.Uy, b.Vx, b.Vy,
                            u0, u1, refInfo.VMin, refInfo.VMax, hasSize, imgW, imgH);
                        if (g != null) generated.Add(g);
                    }
                }
                else
                {
                    double pw = Math.Max(1.0, b.Len * widthRatio), ph = Math.Max(1.0, b.Height * heightRatio);
                    int cid = (padCid == 0 && pads.Count == 0) ? Math.Max(0, SafeInt(b.Det["category_id"], padCid)) : padCid;
                    double score = SafeScore(b.Det, 1.0);
                    if (score <= 0.0) score = 1.0;
                    double baseAng = Math.Atan2(b.Uy, b.Ux);
                    for (int side = 0; side < 2; side++)
                    {
                        double sign = side == 0 ? 1.0 : -1.0;
                        if (b.IsRbox)
                        {
                            double cu = sign * (b.Len + pw) * 0.5;
                            generated.Add(BuildRboxDet(
                                padCategory, cid, score, b.Cx + cu * b.Ux, b.Cy + cu * b.Uy, pw, ph, baseAng, hasSize, imgW, imgH));
                        }
                        else
                        {
                            double u0 = sign > 0 ? b.Len * 0.5 : -b.Len * 0.5 - pw;
                            double u1 = sign > 0 ? b.Len * 0.5 + pw : -b.Len * 0.5;
                            JObject g = BuildBboxDet(padCategory, cid, score, b.Cx, b.Cy, b.Ux, b.Uy, b.Vx, b.Vy,
                                u0, u1, -ph * 0.5, ph * 0.5, hasSize, imgW, imgH);
                            if (g != null) generated.Add(g);
                        }
                    }
                }
            }

            if (generated.Count == 0) return dets;
            changed = true;
            var outDets = (JArray)dets.DeepClone();
            foreach (JObject g in generated) outDets.Add(g);
            return outDets;
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            HashSet<string> targetSet = ParseTargetCategories(Properties);
            string bodyCat = ReadNonEmptyString("body_category", "noumenon");
            string padCat = ReadNonEmptyString("pad_category", "pad");
            double heightRatio = ReadPositiveDouble("height_ratio", 1.1);
            double widthRatio = ReadPositiveDouble("width_ratio", 0.29);

            var pair1 = (ExtraInputsIn != null && ExtraInputsIn.Count > 0) ? ExtraInputsIn[0] : null;
            var clsResults = pair1?.ResultList ?? new JArray();
            bool hasCls = clsResults.Count > 0;
            ClsMaps clsMaps = hasCls ? BuildClsMaps(clsResults) : null;

            var outResults = new JArray();
            foreach (JToken token in results)
            {
                if (!(token is JObject entry) ||
                    !string.Equals(entry.Value<string>("type"), "local", StringComparison.OrdinalIgnoreCase) ||
                    !(entry["sample_results"] is JArray dets) || dets.Count == 0)
                {
                    outResults.Add(token);
                    continue;
                }
                if (targetSet.Count > 0 && clsMaps != null)
                {
                    string label = ResolveClsLabel(entry, images, clsMaps);
                    if (string.IsNullOrEmpty(label) || !targetSet.Contains(label.Trim()))
                    {
                        outResults.Add(entry);
                        continue;
                    }
                }
                bool hasSize = ResolveImageSize(entry, images, out int imgW, out int imgH);
                JArray newDets = ProcessSampleResults(dets, bodyCat, padCat, heightRatio, widthRatio, hasSize, imgW, imgH, out bool changed);
                if (!changed)
                {
                    outResults.Add(entry);
                    continue;
                }
                var copy = (JObject)entry.DeepClone();
                copy["sample_results"] = newDets;
                outResults.Add(copy);
            }
            return new ModuleIO(images, outResults);
        }
    }
}
