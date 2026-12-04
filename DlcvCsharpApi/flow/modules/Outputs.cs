using System;
using System.Collections.Generic;
using System.IO;
using dlcv_infer_csharp;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
	/// <summary>
	/// output/save_image：将输入图像按同序 result_list 的 filename 或时间戳保存到磁盘。
	/// properties:
	/// - save_path(string)
	/// - suffix(string, default "_out")
	/// - format(string, default "png")
	/// - save_affine_img(bool, default true)
	/// </summary>
	public class SaveImage : BaseModule
	{
		static SaveImage()
		{
			ModuleRegistry.Register("output/save_image", typeof(SaveImage));
		}

		public SaveImage(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			var images = imageList ?? new List<ModuleImage>();
			var results = resultList ?? new JArray();

			string saveDir = ReadStringOrDefault("save_path", null);
			string suffix = ReadStringOrDefault("suffix", "_out");
			string fmt = ReadStringOrDefault("format", "png");
			bool saveAffineImage = ReadBoolProperty("save_affine_img", true);
			if (!string.IsNullOrWhiteSpace(saveDir))
			{
				try { Directory.CreateDirectory(saveDir); } catch { }
			}

            for (int i = 0; i < images.Count; i++)
			{
				var (wrap, matRgb) = Unwrap(images[i], saveAffineImage);
                if (matRgb == null || matRgb.Empty()) continue;
				string baseName = null;
				if (i < results.Count && results[i] != null && ((JObject)results[i])["filename"] != null && !string.IsNullOrWhiteSpace(((JObject)results[i])["filename"].ToString()))
				{
					baseName = Path.GetFileNameWithoutExtension(((JObject)results[i])["filename"].ToString());
				}
				if (string.IsNullOrWhiteSpace(baseName)) baseName = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
				string fileName = baseName + suffix + "." + (string.IsNullOrWhiteSpace(fmt) ? "png" : fmt);
                if (!string.IsNullOrWhiteSpace(saveDir))
                {
                    string full = Path.Combine(saveDir, fileName);
                    try
                    {
                        // 写盘统一使用 OpenCV BGR 语义：
                        // Flow 内部三通道当前约定为 RGB，因此三通道需要先 RGB2BGR 再写盘。
                        int ch = matRgb.Channels();
                        if (ch == 4)
                        {
                            using (var matBgr = new Mat())
                            {
                                Cv2.CvtColor(matRgb, matBgr, ColorConversionCodes.RGBA2BGR);
                                Cv2.ImWrite(full, matBgr);
                            }
                        }
                        else if (ch == 1)
                        {
                            using (var matBgr = new Mat())
                            {
                                Cv2.CvtColor(matRgb, matBgr, ColorConversionCodes.GRAY2BGR);
                                Cv2.ImWrite(full, matBgr);
                            }
                        }
                        else
                        {
                            using (var matBgr = new Mat())
                            {
                                Cv2.CvtColor(matRgb, matBgr, ColorConversionCodes.RGB2BGR);
                                Cv2.ImWrite(full, matBgr);
                            }
                        }
                    } catch { }
                }
			}

			// 透传
			return new ModuleIO(images, results);
		}

        private static Tuple<ModuleImage, Mat> Unwrap(ModuleImage obj, bool saveAffineImage)
		{
			if (obj == null) return Tuple.Create<ModuleImage, Mat>(null, null);
			Mat image = saveAffineImage && obj.AffineImage != null && !obj.AffineImage.Empty()
				? obj.AffineImage
				: obj.ImageObject;
			return Tuple.Create(obj, image);
		}

		private bool ReadBoolProperty(string key, bool defaultValue)
		{
			if (Properties == null || !Properties.TryGetValue(key, out object raw) || raw == null) return defaultValue;
			try
			{
				if (raw is bool value) return value;
				if (raw is string text)
				{
					if (bool.TryParse(text, out bool parsedBool)) return parsedBool;
					if (int.TryParse(text, out int parsedInt)) return parsedInt != 0;
				}
				return Convert.ToBoolean(raw);
			}
			catch
			{
				return defaultValue;
			}
		}
	}

	/// <summary>
	/// output/preview：按配置预览拉直图，否则透传。
	/// </summary>
	public class Preview : BaseModule
	{
		static Preview()
		{
			ModuleRegistry.Register("output/preview", typeof(Preview));
		}
		public Preview(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }

		public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			var images = imageList ?? new List<ModuleImage>();
			if (!ReadBoolProperty("show_affine_img", true))
			{
				return new ModuleIO(images, resultList ?? new JArray());
			}

			var previewImages = new List<ModuleImage>(images.Count);
			foreach (var image in images)
			{
				if (image == null || image.AffineImage == null || image.AffineImage.Empty())
				{
					previewImages.Add(image);
					continue;
				}
				previewImages.Add(new ModuleImage(image.AffineImage, image.OriginalImage, image.TransformState, image.OriginalIndex)
				{
					AffineImage = image.AffineImage,
					UniqueId = image.UniqueId,
					SlidingMeta = image.SlidingMeta != null ? (JObject)image.SlidingMeta.DeepClone() : null
				});
			}
			return new ModuleIO(previewImages, resultList ?? new JArray());
		}

		private bool ReadBoolProperty(string key, bool defaultValue)
		{
			if (Properties == null || !Properties.TryGetValue(key, out object raw) || raw == null) return defaultValue;
			try
			{
				if (raw is bool value) return value;
				if (raw is string text)
				{
					if (bool.TryParse(text, out bool parsedBool)) return parsedBool;
					if (int.TryParse(text, out int parsedInt)) return parsedInt != 0;
				}
				return Convert.ToBoolean(raw);
			}
			catch
			{
				return defaultValue;
			}
		}
	}

    /// <summary>
    /// output/return_json：将检测结果还原到原图坐标系并组织为 JSON，发送给前端显示。
    /// </summary>
    public class ReturnJson : BaseModule
    {
        private readonly bool _propEmitPoly;
        private readonly double _polyEpsilon;
        private readonly double _minContourArea;

        static ReturnJson()
        {
            ModuleRegistry.Register("output/return_json", typeof(ReturnJson));
        }

        public ReturnJson(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _propEmitPoly = ReadBoolProperty("emit_poly", false) || ReadBoolProperty("return_poly", false);
            _polyEpsilon = ReadDoubleProperty("poly_epsilon", 1.5);
            _minContourArea = ReadDoubleProperty("min_contour_area", 4.0);
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            bool includeMask = ShouldIncludeMask();
            bool emitPoly = includeMask && ShouldEmitPoly();
            List<Dictionary<string, object>> byImage = CanUseAlignedFastPath(images, results)
                ? BuildByImageAligned(images, results, emitPoly, includeMask, _polyEpsilon, _minContourArea)
                : BuildByImageMapped(images, results, emitPoly, includeMask, _polyEpsilon, _minContourArea);

            var payload = new Dictionary<string, object> { { "by_image", byImage } };
            var okValues = new List<bool>();
            for (int i = 0; i < byImage.Count; i++)
            {
                if (byImage[i] != null && byImage[i].TryGetValue("ok", out object okValue) && okValue != null)
                {
                    try { okValues.Add(Convert.ToBoolean(okValue)); } catch { }
                }
            }
            if (okValues.Count > 0)
            {
                payload["okng"] = okValues.TrueForAll(x => x) ? "OK" : "NG";
            }

            // 写入 Context
            if (Context != null)
            {
                var existing = Context.Get<Dictionary<string, object>>("frontend_json", null) ?? new Dictionary<string, object>();
                var byNode = Context.Get<Dictionary<string, object>>("frontend_json_by_node", null) ?? new Dictionary<string, object>();
                
                byNode[NodeId.ToString()] = payload;
                
                existing["last"] = payload;
                existing["by_node"] = byNode;
                
                Context.Set("frontend_json_by_node", byNode);
                Context.Set("frontend_json", existing);
            }

            return new ModuleIO(images, results);
        }

        private bool ShouldIncludeMask()
        {
            try
            {
                return Context?.Get<JObject>("infer_params", null)?["with_mask"]?.Value<bool>() ?? true;
            }
            catch { return true; } // Same default as FlowGraphModel.ReadWithMaskFlag.
        }

        private bool ShouldEmitPoly()
        {
            // 默认关闭 poly 输出，避免在批量汇总链路中放大 JSON 体积。
            // 仅在明确请求（节点属性或上下文开关）时输出 poly。
            bool emitPoly = _propEmitPoly;
            if (Context != null)
            {
                emitPoly = emitPoly || Context.Get<bool>("return_json_emit_poly", false);

                // 即使上下文要求输出 poly，如果用户显式传了 with_mask=false，
                // 也不应把 mask 暴露给最终 JSON（与 C++ 流程行为对齐）。
                try
                {
                    var inferParams = Context.Get<JObject>("infer_params", null);
                    if (inferParams != null && inferParams["with_mask"] != null)
                    {
                        bool userWithMask = inferParams["with_mask"].Value<bool>();
                        if (!userWithMask)
                        {
                            emitPoly = false;
                        }
                    }
                }
                catch { }
            }
            return emitPoly;
        }

        private bool ReadBoolProperty(string key, bool defaultValue)
        {
            if (Properties == null || string.IsNullOrWhiteSpace(key)) return defaultValue;
            if (!Properties.TryGetValue(key, out object raw) || raw == null) return defaultValue;
            try
            {
                if (raw is bool b) return b;
                if (raw is string s)
                {
                    if (bool.TryParse(s, out bool parsedBool)) return parsedBool;
                    if (int.TryParse(s, out int parsedInt)) return parsedInt != 0;
                }
                return Convert.ToBoolean(raw);
            }
            catch
            {
                return defaultValue;
            }
        }

        private double ReadDoubleProperty(string key, double defaultValue)
        {
            if (Properties == null || string.IsNullOrWhiteSpace(key)) return defaultValue;
            if (!Properties.TryGetValue(key, out object raw) || raw == null) return defaultValue;
            try
            {
                if (raw is JValue token) raw = token.Value;
                if (raw == null || raw is bool) return defaultValue;
                double parsed = raw is string s
                    ? double.Parse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)
                    : Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
                return double.IsNaN(parsed) || double.IsInfinity(parsed) ? defaultValue : parsed;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static bool CanUseAlignedFastPath(List<ModuleImage> images, JArray results)
        {
            if (images == null || results == null) return false;
            if (images.Count == 0 || images.Count != results.Count) return false;
            for (int i = 0; i < results.Count; i++)
            {
                var entry = results[i] as JObject;
                if (entry == null) return false;
                if (!string.Equals(entry["type"]?.ToString(), "local", StringComparison.OrdinalIgnoreCase)) return false;
                int idx = entry["index"]?.Value<int?>() ?? i;
                if (idx != i) return false;
            }
            return true;
        }

        private static List<Dictionary<string, object>> BuildByImageAligned(
            List<ModuleImage> images,
            JArray results,
            bool emitPoly,
            bool includeMask,
            double polyEpsilon = 1.5,
            double minContourArea = 4.0)
        {
            var byImage = new List<Dictionary<string, object>>(images != null ? images.Count : 0);
            if (images == null || results == null) return byImage;

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null) continue;

                var entry = results[i] as JObject;
                var dets = entry != null ? entry["sample_results"] as JArray : null;
                var outResults = BuildOutResults(wrap, dets, emitPoly, includeMask, polyEpsilon, minContourArea);
                byImage.Add(BuildImageEntry(wrap, outResults, entry));
            }
            return byImage;
        }

        private static List<Dictionary<string, object>> BuildByImageMapped(
            List<ModuleImage> images,
            JArray results,
            bool emitPoly,
            bool includeMask,
            double polyEpsilon = 1.5,
            double minContourArea = 4.0)
        {
            var byImage = new List<Dictionary<string, object>>(images != null ? images.Count : 0);
            if (images == null || results == null) return byImage;

            // 建立 index/origin_index/transform -> dets 映射
            // 说明：
            // - transform 在“整图单位变换”等场景下很容易相同，若优先按 transform 匹配会导致跨图串结果/重复结果。
            // - 因此这里优先使用 index（其次 origin_index），transform 仅作为兜底兼容旧流程。
            var transToDets = new Dictionary<string, List<JObject>>(Math.Max(1, results.Count));
            var indexToDets = new Dictionary<int, List<JObject>>(Math.Max(1, results.Count));
            var originToDets = new Dictionary<int, List<JObject>>(Math.Max(1, results.Count));
            var indexToMeta = new Dictionary<int, JObject>(Math.Max(1, results.Count));
            var originToMeta = new Dictionary<int, JObject>(Math.Max(1, results.Count));
            var transToMeta = new Dictionary<string, JObject>(Math.Max(1, results.Count));

            foreach (var entryToken in results)
            {
                var entry = entryToken as JObject;
                if (entry == null || !string.Equals(entry["type"]?.ToString(), "local", StringComparison.OrdinalIgnoreCase)) continue;

                var dets = entry["sample_results"] as JArray ?? new JArray();
                int idx = entry["index"]?.Value<int?>() ?? -1;
                int oidx = entry["origin_index"]?.Value<int?>() ?? -1;
                string tSig = SerializeTransformKey(entry["transform"] as JObject);
                if (idx >= 0) MergeMetadata(indexToMeta, idx, entry);
                if (oidx >= 0) MergeMetadata(originToMeta, oidx, entry);
                if (!string.IsNullOrEmpty(tSig)) MergeMetadata(transToMeta, tSig, entry);
                List<JObject> idxBucket = idx >= 0 ? GetOrCreateDetBucket(indexToDets, idx) : null;
                List<JObject> orgBucket = oidx >= 0 ? GetOrCreateDetBucket(originToDets, oidx) : null;
                if (dets.Count == 0) continue;
                List<JObject> transBucket = !string.IsNullOrEmpty(tSig) ? GetOrCreateDetBucket(transToDets, tSig) : null;

                foreach (var d in dets)
                {
                    var detObj = d as JObject;
                    if (detObj == null) continue;
                    idxBucket?.Add(detObj);
                    orgBucket?.Add(detObj);
                    transBucket?.Add(detObj);
                }
            }

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null) continue;

                List<JObject> dets = null;
                JObject metadata = null;
                if (!indexToDets.TryGetValue(i, out dets))
                {
                    if (!originToDets.TryGetValue(wrap.OriginalIndex, out dets))
                    {
                        string sig = SerializeTransformKey(wrap.TransformState);
                        if (sig != null) transToDets.TryGetValue(sig, out dets);
                    }
                }
                if (!indexToMeta.TryGetValue(i, out metadata))
                {
                    if (!originToMeta.TryGetValue(wrap.OriginalIndex, out metadata))
                    {
                        string sig = SerializeTransformKey(wrap.TransformState);
                        if (sig != null) transToMeta.TryGetValue(sig, out metadata);
                    }
                }

                var outResults = BuildOutResults(wrap, dets, emitPoly, includeMask, polyEpsilon, minContourArea);
                byImage.Add(BuildImageEntry(wrap, outResults, metadata));
            }

            return byImage;
        }

        private static List<JObject> GetOrCreateDetBucket<TKey>(Dictionary<TKey, List<JObject>> map, TKey key)
        {
            if (!map.TryGetValue(key, out List<JObject> list))
            {
                list = new List<JObject>();
                map[key] = list;
            }
            return list;
        }

        private static void MergeMetadata<TKey>(Dictionary<TKey, JObject> map, TKey key, JObject source)
        {
            if (map == null || source == null)
            {
                return;
            }

            if (!map.TryGetValue(key, out JObject target))
            {
                target = new JObject();
                map[key] = target;
            }

            if (source.ContainsKey("ok") && bool.TryParse(source["ok"]?.ToString(), out bool incomingOk))
            {
                target["ok"] = bool.TryParse(target["ok"]?.ToString(), out bool existingOk)
                    ? existingOk && incomingOk
                    : incomingOk;
            }

            if (source.ContainsKey("reason"))
            {
                var reasons = new JArray();
                AppendUniqueReasons(reasons, target["reason"]);
                AppendUniqueReasons(reasons, source["reason"]);
                target["reason"] = reasons.Count > 0 ? (JToken)reasons : JValue.CreateNull();
            }
            if (source["extra_info"] is JObject extraInfo)
            {
                var merged = target["extra_info"] as JObject ?? new JObject();
                foreach (var property in extraInfo.Properties()) merged[property.Name] = property.Value.DeepClone();
                target["extra_info"] = merged;
            }
        }

        private static void AppendUniqueReasons(JArray target, JToken value)
        {
            if (target == null || value == null || value.Type == JTokenType.Null) return;
            var values = value as JArray ?? new JArray(value);
            foreach (var item in values)
            {
                string reason = item?.ToString();
                if (string.IsNullOrWhiteSpace(reason)) continue;
                bool exists = false;
                foreach (var existing in target)
                {
                    if (string.Equals(existing?.ToString(), reason, StringComparison.Ordinal))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) target.Add(reason);
            }
        }

        private static Dictionary<string, object> BuildImageEntry(
            ModuleImage wrap,
            List<Dictionary<string, object>> outResults,
            JObject metadata)
        {
            var ori = wrap.OriginalImage ?? wrap.ImageObject;
            int w0 = ori != null ? ori.Width : 0;
            int h0 = ori != null ? ori.Height : 0;
            var item = new Dictionary<string, object>
            {
                ["origin_index"] = wrap.OriginalIndex,
                ["original_size"] = new int[] { w0, h0 },
                ["results"] = outResults ?? new List<Dictionary<string, object>>()
            };
            if (metadata != null && metadata.ContainsKey("ok"))
            {
                item["ok"] = metadata["ok"] != null ? metadata["ok"].ToObject<object>() : null;
            }
            if (metadata != null && metadata.ContainsKey("reason"))
            {
                item["reason"] = metadata["reason"] != null
                    ? metadata["reason"].DeepClone()
                    : JValue.CreateNull();
            }
            if (metadata?["extra_info"] is JObject extraInfo) item["extra_info"] = extraInfo.DeepClone();
            return item;
        }

        private static List<Dictionary<string, object>> BuildOutResults(
            ModuleImage wrap,
            JArray dets,
            bool emitPoly,
            bool includeMask,
            double polyEpsilon = 1.5,
            double minContourArea = 4.0)
        {
            var outResults = new List<Dictionary<string, object>>(dets != null ? dets.Count : 0);
            if (wrap == null || dets == null || dets.Count == 0) return outResults;

            var tC2O = BuildTC2O(wrap.TransformState);
            bool isAxisAlignedTransform = IsAxisAlignedTransform(tC2O);
            foreach (var d in dets)
            {
                if (d is JObject detObj)
                {
                    AppendOutResult(detObj, tC2O, isAxisAlignedTransform, emitPoly, includeMask, polyEpsilon, minContourArea, outResults);
                }
            }
            return outResults;
        }

        private static List<Dictionary<string, object>> BuildOutResults(
            ModuleImage wrap,
            List<JObject> dets,
            bool emitPoly,
            bool includeMask,
            double polyEpsilon = 1.5,
            double minContourArea = 4.0)
        {
            var outResults = new List<Dictionary<string, object>>(dets != null ? dets.Count : 0);
            if (wrap == null || dets == null || dets.Count == 0) return outResults;

            var tC2O = BuildTC2O(wrap.TransformState);
            bool isAxisAlignedTransform = IsAxisAlignedTransform(tC2O);
            for (int i = 0; i < dets.Count; i++)
            {
                var detObj = dets[i];
                if (detObj == null) continue;
                AppendOutResult(detObj, tC2O, isAxisAlignedTransform, emitPoly, includeMask, polyEpsilon, minContourArea, outResults);
            }
            return outResults;
        }

        private static void AppendOutResult(
            JObject detObj,
            double[] tC2O,
            bool isAxisAlignedTransform,
            bool emitPoly,
            bool includeMask,
            double polyEpsilon,
            double minContourArea,
            List<Dictionary<string, object>> outResults)
        {
            var item = new Dictionary<string, object>(11)
            {
                ["category_id"] = detObj["category_id"]?.Value<int>() ?? 0,
                ["category_name"] = detObj["category_name"]?.ToString(),
                ["score"] = detObj["score"]?.Value<double>() ?? 0.0
            };

            if (detObj["area"] != null)
            {
                item["area"] = detObj["area"];
            }

            bool withScore = true;
            if (detObj["with_score"]?.Type == JTokenType.Boolean)
            {
                withScore = detObj["with_score"].Value<bool>();
                item["with_score"] = withScore;
            }

            if (detObj["centroid"] is JArray centroidArr && centroidArr.Count >= 2)
            {
                try
                {
                    double cx = centroidArr[0].Value<double>();
                    double cy = centroidArr[1].Value<double>();
                    double gx = tC2O[0] * cx + tC2O[1] * cy + tC2O[2];
                    double gy = tC2O[3] * cx + tC2O[4] * cy + tC2O[5];
                    item["centroid"] = new List<double> { gx, gy };
                }
                catch { }
            }

            var polygon = ResultFilterRegion.HasPolygon(detObj) && !ResultFilterRegion.HasMask(detObj)
                ? ResultFilterRegion.ReadPolygon(detObj["polygon"]) : null;
            var geometryTransform = tC2O;
            if (polygon != null && detObj.Parent?.Parent?.Parent is JObject entry && entry.Property("transform") != null)
            {
                geometryTransform = ResultFilterRegion.PolygonToOriginalTransform(entry["transform"]);
                isAxisAlignedTransform = IsAxisAlignedTransform(geometryTransform);
            }
            var bboxLocal = detObj["bbox"] as JArray;
            // 裁图等模块输出 [cx,cy,w,h] + angle；按水平框处理会把中心当左上角。
            if (bboxLocal != null && bboxLocal.Count == 4 &&
                detObj["with_angle"]?.Type == JTokenType.Boolean && detObj["with_angle"].Value<bool>())
            {
                var angleToken = detObj["angle"];
                double angle = (angleToken?.Type == JTokenType.Float || angleToken?.Type == JTokenType.Integer)
                    ? angleToken.Value<double>()
                    : -100.0;
                if (angle != -100.0)
                    bboxLocal = new JArray(bboxLocal[0], bboxLocal[1], bboxLocal[2], bboxLocal[3], angle);
            }
            bool isRot = bboxLocal != null && bboxLocal.Count == 5;

            if (isRot)
            {
                var rboxG = RBoxLocalToGlobal(bboxLocal, geometryTransform);
                if (rboxG != null)
                {
                    item["bbox"] = rboxG;
                    item["metadata"] = new Dictionary<string, object> { { "is_rotated", true } };
                }
            }
            else if (bboxLocal != null && bboxLocal.Count >= 4)
            {
                if (TryMapLocalBboxToAabb(bboxLocal, geometryTransform, isAxisAlignedTransform, out List<int> aabb))
                {
                    item["bbox"] = aabb;
                    item["metadata"] = new Dictionary<string, object> { { "is_rotated", false } };
                }
            }

            var maskInfo = detObj["mask_rle"];
            if (includeMask && (maskInfo == null || maskInfo.Type == JTokenType.Null))
            {
                maskInfo = MaskArrayToMaskInfo(detObj["mask_array"]);
            }
            if (includeMask && maskInfo != null && maskInfo.Type != JTokenType.Null)
            {
                item["mask_rle"] = !isRot && item.TryGetValue("bbox", out object globalBox)
                    ? MapMaskToOriginal(maskInfo, bboxLocal, tC2O, (List<int>)globalBox)
                    : maskInfo;
                bool includeHoles = !withScore;
                if (emitPoly && TryBuildMaskPoly(maskInfo, bboxLocal, tC2O, includeHoles, polyEpsilon, minContourArea, out List<object> poly))
                {
                    item["poly"] = poly;
                }
            }

            else if (includeMask && polygon != null)
            {
                item["poly"] = new JArray { ResultFilterRegion.MapPolygon(polygon, geometryTransform) };
            }

            var extraInfoSource = detObj["extra_info"] as JObject;
            if (extraInfoSource != null && extraInfoSource.HasValues)
            {
                var localPolyline = Utils.GetExtraInfoPolyline(extraInfoSource);
                if (TryMapLocalPolyline(localPolyline, tC2O, out List<Point2d> polylineOut))
                {
                    var extraInfoOut = (JObject)extraInfoSource.DeepClone();
                    Utils.SetExtraInfoPolyline(extraInfoOut, polylineOut);
                    if (extraInfoOut.HasValues)
                    {
                        item["extra_info"] = extraInfoOut;
                    }
                }
                else
                {
                    item["extra_info"] = extraInfoSource;
                }
            }

            outResults.Add(item);
        }

        // 局部掩膜数组（mask_array，与 bbox 同尺寸）缺少 RLE 时转成 RLE，
        // 让只有 mask_array 的节点在最终输出也携带掩码，供界面按 bbox 还原显示。
        private static JToken MaskArrayToMaskInfo(JToken maskArray)
        {
            if (!(maskArray is JArray rows) || rows.Count == 0) return null;
            int height = rows.Count;
            int width = -1;
            for (int y = 0; y < height; y++)
            {
                if (!(rows[y] is JArray row)) return null;
                if (width < 0) width = row.Count;
                else if (row.Count != width) return null;
            }
            if (width <= 0) return null;

            using (var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.Black))
            {
                for (int y = 0; y < height; y++)
                {
                    var row = (JArray)rows[y];
                    for (int x = 0; x < width; x++)
                    {
                        int value;
                        try { value = row[x].Value<int>(); }
                        catch { return null; }
                        if (value < 0) value = 0;
                        else if (value > 255) value = 255;
                        mask.At<byte>(y, x) = (byte)value;
                    }
                }
                return MaskRleUtils.MatToMaskInfo(mask);
            }
        }

        // Mask remains bbox-relative; only its axes must follow the original image.
        // Axis permutations use native transpose/flip without resizing or a full-image canvas.
        private static JToken MapMaskToOriginal(JToken maskInfo, JArray bbox, double[] t, List<int> globalBox)
        {
            bool diagonal = Math.Abs(t[1]) < 1e-8 && Math.Abs(t[3]) < 1e-8;
            bool swapped = Math.Abs(t[0]) < 1e-8 && Math.Abs(t[4]) < 1e-8;
            // Positive axis scaling and translation are already handled by the output bbox.
            if (diagonal && t[0] > 0 && t[4] > 0) return maskInfo;
            int width = globalBox[2] - globalBox[0];
            int height = globalBox[3] - globalBox[1];
            if (width <= 0 || height <= 0) return maskInfo;

            using (var local = MaskRleUtils.MaskInfoToMat(maskInfo))
            using (var mapped = new Mat())
            {
                if (local.Empty()) return maskInfo;
                if (diagonal || swapped)
                {
                    bool flipX = (swapped ? t[1] : t[0]) < 0;
                    bool flipY = (swapped ? t[3] : t[4]) < 0;
                    if (swapped) Cv2.Transpose(local, mapped);
                    if (flipX || flipY)
                        Cv2.Flip(swapped ? mapped : local, mapped, flipX && flipY ? FlipMode.XY : flipX ? FlipMode.Y : FlipMode.X);
                }
                else
                {
                    // Pixel centres -> local bbox -> original bbox ROI. Nearest-neighbour
                    // preserves the binary mask; memory is proportional to the result bbox.
                    double sx = bbox[2].Value<double>() / local.Width;
                    double sy = bbox[3].Value<double>() / local.Height;
                    double x = bbox[0].Value<double>() + sx * 0.5;
                    double y = bbox[1].Value<double>() + sy * 0.5;
                    using (var matrix = new Mat(2, 3, MatType.CV_64FC1))
                    {
                        matrix.Set(0, 0, t[0] * sx); matrix.Set(0, 1, t[1] * sy);
                        matrix.Set(1, 0, t[3] * sx); matrix.Set(1, 1, t[4] * sy);
                        matrix.Set(0, 2, t[0] * x + t[1] * y + t[2] - globalBox[0] - 0.5);
                        matrix.Set(1, 2, t[3] * x + t[4] * y + t[5] - globalBox[1] - 0.5);
                        Cv2.WarpAffine(local, mapped, matrix, new Size(width, height), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.Black);
                    }
                }
                return MaskRleUtils.MatToMaskInfo(mapped);
            }
        }

        private static bool TryMapLocalBboxToAabb(JArray bboxLocal, double[] t, bool isAxisAlignedTransform, out List<int> aabb)
        {
            aabb = null;
            if (bboxLocal == null || bboxLocal.Count < 4 || t == null || t.Length < 6) return false;

            try
            {
                double bx = bboxLocal[0].Value<double>();
                double by = bboxLocal[1].Value<double>();
                double bw = bboxLocal[2].Value<double>();
                double bh = bboxLocal[3].Value<double>();

                double x1 = bx;
                double y1 = by;
                double x2 = bx + bw;
                double y2 = by + bh;

                double minx, miny, maxx, maxy;
                if (isAxisAlignedTransform)
                {
                    double gx1 = t[0] * x1 + t[2];
                    double gx2 = t[0] * x2 + t[2];
                    double gy1 = t[4] * y1 + t[5];
                    double gy2 = t[4] * y2 + t[5];

                    minx = Math.Min(gx1, gx2);
                    maxx = Math.Max(gx1, gx2);
                    miny = Math.Min(gy1, gy2);
                    maxy = Math.Max(gy1, gy2);
                }
                else
                {
                    double p1x = t[0] * x1 + t[1] * y1 + t[2];
                    double p1y = t[3] * x1 + t[4] * y1 + t[5];
                    double p2x = t[0] * x2 + t[1] * y1 + t[2];
                    double p2y = t[3] * x2 + t[4] * y1 + t[5];
                    double p3x = t[0] * x2 + t[1] * y2 + t[2];
                    double p3y = t[3] * x2 + t[4] * y2 + t[5];
                    double p4x = t[0] * x1 + t[1] * y2 + t[2];
                    double p4y = t[3] * x1 + t[4] * y2 + t[5];

                    minx = Math.Min(Math.Min(p1x, p2x), Math.Min(p3x, p4x));
                    maxx = Math.Max(Math.Max(p1x, p2x), Math.Max(p3x, p4x));
                    miny = Math.Min(Math.Min(p1y, p2y), Math.Min(p3y, p4y));
                    maxy = Math.Max(Math.Max(p1y, p2y), Math.Max(p3y, p4y));
                }

                aabb = new List<int>
                {
                    (int)Math.Floor(minx),
                    (int)Math.Floor(miny),
                    (int)Math.Ceiling(maxx),
                    (int)Math.Ceiling(maxy)
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryBuildMaskPoly(
            JToken maskInfo,
            JArray bboxLocal,
            double[] t,
            bool includeHoles,
            double polyEpsilon,
            double minContourArea,
            out List<object> poly)
        {
            poly = null;
            if (maskInfo == null || t == null || t.Length < 6) return false;

            try
            {
                using (var localMask = MaskRleUtils.MaskInfoToMat(maskInfo))
                {
                    if (localMask == null || localMask.Empty()) return false;

                    double x0 = 0.0;
                    double y0 = 0.0;
                    double bw = localMask.Width;
                    double bh = localMask.Height;
                    if (bboxLocal != null && bboxLocal.Count >= 4)
                    {
                        try
                        {
                            x0 = bboxLocal[0].Value<double>();
                            y0 = bboxLocal[1].Value<double>();
                            bw = bboxLocal[2].Value<double>();
                            bh = bboxLocal[3].Value<double>();
                        }
                        catch
                        {
                            x0 = 0.0;
                            y0 = 0.0;
                            bw = localMask.Width;
                            bh = localMask.Height;
                        }
                    }

                    if (includeHoles)
                    {
                        int tgtW = Math.Max(1, (int)Math.Round(bw));
                        int tgtH = Math.Max(1, (int)Math.Round(bh));
                        Mat contourSource = localMask;
                        Mat resizedBin = null;
                        try
                        {
                            if (localMask.Width != tgtW || localMask.Height != tgtH)
                            {
                                using (var mFloat = new Mat())
                                using (var mResized = new Mat())
                                {
                                    localMask.ConvertTo(mFloat, MatType.CV_32FC1);
                                    Cv2.Resize(mFloat, mResized, new Size(tgtW, tgtH), 0, 0, InterpolationFlags.Linear);
                                    resizedBin = new Mat();
                                    Cv2.Compare(mResized, Scalar.All(127.0), resizedBin, CmpType.GT);
                                    contourSource = resizedBin;
                                }
                            }

                            Cv2.FindContours(
                                contourSource,
                                out Point[][] contours,
                                out HierarchyIndex[] _,
                                RetrievalModes.CComp,
                                ContourApproximationModes.ApproxSimple);
                            if (contours == null || contours.Length == 0) return false;

                            var polys = new List<object>(contours.Length);
                            for (int ci = 0; ci < contours.Length; ci++)
                            {
                                Point[] cnt = contours[ci];
                                if (cnt == null || cnt.Length < 3) continue;
                                double area = Cv2.ContourArea(cnt);
                                if (area < minContourArea) continue;

                                Point[] approx = Cv2.ApproxPolyDP(cnt, polyEpsilon, true);
                                if (approx == null || approx.Length < 3) continue;

                                var ring = new List<List<float>>(approx.Length);
                                for (int pi = 0; pi < approx.Length; pi++)
                                {
                                    double cx = x0 + approx[pi].X;
                                    double cy = y0 + approx[pi].Y;
                                    float gx = (float)(t[0] * cx + t[1] * cy + t[2]);
                                    float gy = (float)(t[3] * cx + t[4] * cy + t[5]);
                                    ring.Add(new List<float> { gx, gy });
                                }
                                if (ring.Count >= 3) polys.Add(ring);
                            }
                            if (polys.Count == 0) return false;
                            poly = polys;
                            return true;
                        }
                        finally
                        {
                            resizedBin?.Dispose();
                        }
                    }

                    using (var nz = new Mat())
                    {
                        Cv2.FindNonZero(localMask, nz);
                        if (nz == null || nz.Empty()) return false;

                        Mat nzReadable = nz;
                        Mat nzClone = null;
                        if (!nzReadable.IsContinuous())
                        {
                            nzClone = nzReadable.Clone();
                            nzReadable = nzClone;
                        }

                        try
                        {
                            int nPts = nzReadable.Rows;
                            if (nPts <= 0) return false;

                            var raw = new int[nPts * 2]; // CV_32SC2: x,y 交错
                            System.Runtime.InteropServices.Marshal.Copy(nzReadable.Data, raw, 0, raw.Length);

                            var polyList = new List<List<float>>(nPts);
                            for (int i = 0; i < nPts; i++)
                            {
                                int baseIndex = i * 2;
                                int lx = raw[baseIndex];
                                int ly = raw[baseIndex + 1];

                                double cx = x0 + lx;
                                double cy = y0 + ly;
                                float gx = (float)(t[0] * cx + t[1] * cy + t[2]);
                                float gy = (float)(t[3] * cx + t[4] * cy + t[5]);
                                polyList.Add(new List<float> { gx, gy });
                            }

                            if (polyList.Count == 0) return false;
                            poly = new List<object>(1) { polyList };
                            return true;
                        }
                        finally
                        {
                            if (nzClone != null) nzClone.Dispose();
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAxisAlignedTransform(double[] t)
        {
            if (t == null || t.Length < 6) return false;
            return Math.Abs(t[1]) < 1e-8 && Math.Abs(t[3]) < 1e-8;
        }

        private static string SerializeTransformKey(JObject stObj)
        {
            if (stObj == null) return null;
            var affine = stObj["affine_2x3"] as JArray;
            if (affine == null || affine.Count < 6) return null;

            try
            {
                return string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "T:{0:F4},{1:F4},{2:F2},{3:F4},{4:F4},{5:F2}",
                    affine[0].Value<double>(),
                    affine[1].Value<double>(),
                    affine[2].Value<double>(),
                    affine[3].Value<double>(),
                    affine[4].Value<double>(),
                    affine[5].Value<double>());
            }
            catch
            {
                return null;
            }
        }

        private static string SerializeTransformKey(TransformationState st)
        {
            if (st == null || st.AffineMatrix2x3 == null || st.AffineMatrix2x3.Length < 6) return null;
            var a = st.AffineMatrix2x3;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "T:{0:F4},{1:F4},{2:F2},{3:F4},{4:F4},{5:F2}", a[0], a[1], a[2], a[3], a[4], a[5]);
        }

        private static double[] BuildTC2O(TransformationState st)
        {
            // T_c2o = Inverse(AffineMatrix2x3)
            // AffineMatrix2x3 is Original -> Current
            if (st == null || st.AffineMatrix2x3 == null) return new double[] { 1, 0, 0, 0, 1, 0 };
            try
            {
                return TransformationState.Inverse2x3(st.AffineMatrix2x3);
            }
            catch
            {
                return new double[] { 1, 0, 0, 0, 1, 0 };
            }
        }

        private static Point2f[] TransformPoints(double[] T, Point2f[] pts)
        {
            // T is 2x3
            var res = new Point2f[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                double x = pts[i].X;
                double y = pts[i].Y;
                double nx = T[0] * x + T[1] * y + T[2];
                double ny = T[3] * x + T[4] * y + T[5];
                res[i] = new Point2f((float)nx, (float)ny);
            }
            return res;
        }

        private static bool TryMapLocalPolyline(List<Point2d> localPolyline, double[] tC2O, out List<Point2d> mapped)
        {
            mapped = null;
            if (localPolyline == null || localPolyline.Count < 2 || tC2O == null || tC2O.Length < 6) return false;

            var points = new List<Point2d>(localPolyline.Count);
            for (int i = 0; i < localPolyline.Count; i++)
            {
                var p = localPolyline[i];
                double x = p.X;
                double y = p.Y;
                double gx = tC2O[0] * x + tC2O[1] * y + tC2O[2];
                double gy = tC2O[3] * x + tC2O[4] * y + tC2O[5];
                points.Add(new Point2d(gx, gy));
            }

            if (points.Count < 2) return false;
            mapped = points;
            return true;
        }

        private static List<double> RBoxLocalToGlobal(JArray rbox, double[] T)
        {
            // rbox: [cx, cy, w, h, angle(rad)]
            double cx = rbox[0].Value<double>();
            double cy = rbox[1].Value<double>();
            double w = rbox[2].Value<double>();
            double h = rbox[3].Value<double>();
            double ang = rbox[4].Value<double>();

            // Transform center
            double ncx = T[0] * cx + T[1] * cy + T[2];
            double ncy = T[3] * cx + T[4] * cy + T[5];

            // Transform size & angle
            // Linear part L
            double l00 = T[0], l01 = T[1];
            double l10 = T[3], l11 = T[4];

            double c = Math.Cos(ang), s = Math.Sin(ang);
            // Unit vectors of box axes
            double ux = c, uy = s;
            double vx = -s, vy = c;

            // Transformed axes
            double tux_x = l00 * ux + l01 * uy;
            double tux_y = l10 * ux + l11 * uy;
            double tvx_x = l00 * vx + l01 * vy;
            double tvx_y = l10 * vx + l11 * vy;

            double scale_w = Math.Sqrt(tux_x * tux_x + tux_y * tux_y);
            double scale_h = Math.Sqrt(tvx_x * tvx_x + tvx_y * tvx_y);

            double nw = w * scale_w;
            double nh = h * scale_h;
            double nang = Math.Atan2(tux_y, tux_x);

            return new List<double> { ncx, ncy, nw, nh, nang };
        }

        private static Point2f[] BBoxPolyInOriginal(JArray bbox, double[] T)
        {
            // bbox: [x1, y1, x2, y2]
            float x1 = bbox[0].Value<float>();
            float y1 = bbox[1].Value<float>();
            float x2 = bbox[2].Value<float>();
            float y2 = bbox[3].Value<float>();

            var pts = new Point2f[]
            {
                new Point2f(x1, y1), new Point2f(x2, y1),
                new Point2f(x2, y2), new Point2f(x1, y2)
            };
            return TransformPoints(T, pts);
        }

        private static List<int> AABBFromPoly(Point2f[] poly)
        {
            float minx = float.MaxValue, miny = float.MaxValue;
            float maxx = float.MinValue, maxy = float.MinValue;
            foreach (var p in poly)
            {
                if (p.X < minx) minx = p.X;
                if (p.X > maxx) maxx = p.X;
                if (p.Y < miny) miny = p.Y;
                if (p.Y > maxy) maxy = p.Y;
            }
            return new List<int> { (int)Math.Floor(minx), (int)Math.Floor(miny), (int)Math.Ceiling(maxx), (int)Math.Ceiling(maxy) };
        }
    }
}
