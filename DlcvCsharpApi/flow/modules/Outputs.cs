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
				var derived = image.DeriveTransform(image.AffineImage, copyAffine: true, copySlidingMeta: true);
				previewImages.Add(derived);
			}
			GetFlowRelations().RegisterImages(previewImages);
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

        static ReturnJson()
        {
            ModuleRegistry.Register("output/return_json", typeof(ReturnJson));
        }

        public ReturnJson(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _propEmitPoly = ReadBoolProperty("emit_poly", false) || ReadBoolProperty("return_poly", false);
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            bool includeMask = ShouldIncludeMask();
            bool emitPoly = includeMask && ShouldEmitPoly();
            List<Dictionary<string, object>> byImage = CanUseAlignedFastPath(images, results)
                ? BuildByImageAligned(images, results, emitPoly, includeMask)
                : BuildByImageMapped(images, results, emitPoly, includeMask);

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

        private bool ShouldIncludeMask() =>
            FlowGraphModel.ReadWithMaskFlag(Context?.Get<JObject>("infer_params", null));

        // 调用方已检查 includeMask，关闭掩膜时也不输出轮廓。
        private bool ShouldEmitPoly() =>
            _propEmitPoly || (Context?.Get<bool>("return_json_emit_poly", false) ?? false);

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

        private static bool CanUseAlignedFastPath(List<ModuleImage> images, JArray results)
        {
            if (images == null || results == null) return false;
            if (images.Count == 0 || images.Count != results.Count) return false;
            for (int i = 0; i < results.Count; i++)
            {
                var wrap = images[i];
                var entry = results[i] as JObject;
                if (wrap == null || entry == null) return false;
                if (!FlowIndex.IsLocalEntry(entry)) return false;
                long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
                if (eid > 0 && wrap.ImageId > 0 && eid != wrap.ImageId) return false;
                int idx = entry["index"]?.Value<int?>() ?? i;
                if (idx != i) return false;
            }
            return true;
        }

        private List<Dictionary<string, object>> BuildByImageAligned(List<ModuleImage> images, JArray results, bool emitPoly, bool includeMask)
        {
            var byImage = new List<Dictionary<string, object>>(images != null ? images.Count : 0);
            if (images == null || results == null) return byImage;

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null) continue;

                var entry = results[i] as JObject;
                var dets = entry != null ? entry["sample_results"] as JArray : null;
                var outResults = BuildOutResults(wrap, dets, emitPoly, includeMask);
                byImage.Add(BuildImageEntry(wrap, outResults, entry));
            }
            return byImage;
        }

        private List<Dictionary<string, object>> BuildByImageMapped(List<ModuleImage> images, JArray results, bool emitPoly, bool includeMask)
        {
            var byImage = new List<Dictionary<string, object>>(images != null ? images.Count : 0);
            if (images == null || results == null) return byImage;

            var matcher = MatchChannel(images);
            bool anyId = matcher.HasAnyIdMatch(results);
            var posToDets = new Dictionary<int, List<JObject>>(Math.Max(1, results.Count));
            var posToMeta = new Dictionary<int, JObject>(Math.Max(1, results.Count));

            foreach (var entryToken in results)
            {
                var entry = entryToken as JObject;
                if (entry == null || !FlowIndex.IsLocalEntry(entry)) continue;

                var positions = matcher.MatchPositions(
                    entry,
                    strictId: matcher.IsFilteredOther(entry, anyId),
                    foldIndices: false,
                    allowOriginFallback: !anyId);
                var dets = entry["sample_results"] as JArray;
                for (int pi = 0; pi < positions.Count; pi++)
                {
                    int srcPos = matcher.SourcePositions[positions[pi]];
                    MergeMetadata(posToMeta, srcPos, entry);
                    if (dets == null || dets.Count == 0) continue;
                    var bucket = GetOrCreateDetBucket(posToDets, srcPos);
                    foreach (var d in dets)
                    {
                        if (d is JObject detObj) bucket.Add(detObj);
                    }
                }
            }

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null) continue;

                posToDets.TryGetValue(i, out List<JObject> dets);
                posToMeta.TryGetValue(i, out JObject metadata);
                var outResults = BuildOutResults(wrap, dets, emitPoly, includeMask);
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

        private List<Dictionary<string, object>> BuildOutResults(ModuleImage wrap, JArray dets, bool emitPoly, bool includeMask)
        {
            var outResults = new List<Dictionary<string, object>>(dets != null ? dets.Count : 0);
            if (wrap == null || dets == null || dets.Count == 0) return outResults;

            var tC2O = BuildTC2O(wrap.TransformState);
            bool isAxisAlignedTransform = IsAxisAlignedTransform(tC2O);
            foreach (var d in dets)
            {
                if (d is JObject detObj)
                {
                    AppendOutResult(detObj, tC2O, isAxisAlignedTransform, emitPoly, includeMask, outResults);
                }
            }
            return outResults;
        }

        private List<Dictionary<string, object>> BuildOutResults(ModuleImage wrap, List<JObject> dets, bool emitPoly, bool includeMask)
        {
            var outResults = new List<Dictionary<string, object>>(dets != null ? dets.Count : 0);
            if (wrap == null || dets == null || dets.Count == 0) return outResults;

            var tC2O = BuildTC2O(wrap.TransformState);
            bool isAxisAlignedTransform = IsAxisAlignedTransform(tC2O);
            for (int i = 0; i < dets.Count; i++)
            {
                var detObj = dets[i];
                if (detObj == null) continue;
                AppendOutResult(detObj, tC2O, isAxisAlignedTransform, emitPoly, includeMask, outResults);
            }
            return outResults;
        }

        private void AppendOutResult(
            JObject detObj,
            double[] tC2O,
            bool isAxisAlignedTransform,
            bool emitPoly,
            bool includeMask,
            List<Dictionary<string, object>> outResults)
        {
            // 输出节点仍会透传原始检测，隐藏掩膜不能影响后续节点。
            var nativeMask = Context?.Masks?.Read(detObj);
            var item = new Dictionary<string, object>(9)
            {
                ["category_id"] = detObj["category_id"]?.Value<int>() ?? 0,
                ["category_name"] = detObj["category_name"]?.ToString(),
                ["score"] = detObj["score"]?.Value<double>() ?? 0.0
            };

            if (detObj["area"] is JValue area) item["area"] = area.Value;

            var polygon = nativeMask == null && ResultFilterRegion.HasPolygon(detObj) && !ResultFilterRegion.HasMask(detObj)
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

            var maskInfo = includeMask && nativeMask != null ? MaskRleUtils.MatToMaskInfo(nativeMask) : detObj["mask_rle"];
            if (includeMask && (maskInfo == null || maskInfo.Type == JTokenType.Null))
            {
                maskInfo = MaskArrayToMaskInfo(detObj["mask_array"]);
            }
            if (includeMask && maskInfo != null && maskInfo.Type != JTokenType.Null)
            {
                var mappedMask = isRot
                    ? MapRotatedMaskToOriginal(maskInfo, tC2O)
                    : (item.TryGetValue("bbox", out object globalBox)
                        ? MapMaskToOriginal(maskInfo, bboxLocal, tC2O, (List<int>)globalBox)
                        : maskInfo);
                // 混合通道中，已有的标准掩膜也可能通过父节点关联到同组的内部编号。
                item["mask_rle"] = (Context?.DetachPublishedMasks == true || Context?.Masks != null) && mappedMask.Parent != null
                    ? mappedMask.DeepClone() : mappedMask;
                if (emitPoly && TryBuildMaskPoly(maskInfo, bboxLocal, tC2O, out List<object> poly))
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
                var extraInfoOut = (JObject)extraInfoSource.DeepClone();
                var localPolyline = Utils.GetExtraInfoPolyline(extraInfoOut);
                if (TryMapLocalPolyline(localPolyline, tC2O, out List<Point2d> polylineOut))
                    Utils.SetExtraInfoPolyline(extraInfoOut, polylineOut);
                if (extraInfoOut.HasValues) item["extra_info"] = extraInfoOut;
            }

            outResults.Add(item);
        }

        // 局部掩膜数组（mask_array，与 bbox 同尺寸）缺少 RLE 时转成 RLE，
        // 让只有 mask_array 的节点在最终输出也携带掩码，供界面按 bbox 还原显示。
        internal static JToken MaskArrayToMaskInfo(JToken maskArray)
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

        private static JToken MapRotatedMaskToOriginal(JToken maskInfo, double[] t)
        {
            if (maskInfo == null || t == null || t.Length < 6) return maskInfo;
            // RBoxLocalToGlobal 将局部 +X 映为右手角 atan2(tux_y, tux_x)；
            // 行列式为负（镜像翻转）时局部 +Y 与右手垂向相反，沿 Y 轴翻转即可对齐。
            double det = t[0] * t[4] - t[1] * t[3];
            if (det >= 0.0) return maskInfo;

            using (var local = MaskRleUtils.MaskInfoToMat(maskInfo))
            using (var flipped = new Mat())
            {
                if (local == null || local.Empty()) return maskInfo;
                Cv2.Flip(local, flipped, FlipMode.X);
                return MaskRleUtils.MatToMaskInfo(flipped);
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

        private static bool TryBuildMaskPoly(JToken maskInfo, JArray bboxLocal, double[] t, out List<object> poly)
        {
            poly = null;
            if (maskInfo == null || t == null || t.Length < 6) return false;

            try
            {
                using (var localMask = MaskRleUtils.MaskInfoToMat(maskInfo))
                {
                    if (localMask == null || localMask.Empty()) return false;

                    bool isRot = bboxLocal != null && bboxLocal.Count == 5;
                    double b0 = 0.0, b1 = 0.0, bw = localMask.Width, bh = localMask.Height, ang = 0.0;
                    if (bboxLocal != null && bboxLocal.Count >= 4)
                    {
                        try
                        {
                            b0 = bboxLocal[0].Value<double>();
                            b1 = bboxLocal[1].Value<double>();
                            double parsedW = bboxLocal[2].Value<double>();
                            double parsedH = bboxLocal[3].Value<double>();
                            if (parsedW > 0.0) bw = parsedW;
                            if (parsedH > 0.0) bh = parsedH;
                            if (isRot) ang = bboxLocal[4].Value<double>();
                        }
                        catch
                        {
                            b0 = 0.0; b1 = 0.0; bw = localMask.Width; bh = localMask.Height; ang = 0.0;
                            isRot = false;
                        }
                    }

                    double sx = bw / Math.Max(1, localMask.Width);
                    double sy = bh / Math.Max(1, localMask.Height);
                    double hw = bw * 0.5;
                    double hh = bh * 0.5;
                    double cosA = isRot ? Math.Cos(ang) : 1.0;
                    double sinA = isRot ? Math.Sin(ang) : 0.0;

                    Cv2.FindContours(localMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                    if (contours == null || contours.Length == 0) return false;

                    var rings = new List<object>(contours.Length);
                    for (int ci = 0; ci < contours.Length; ci++)
                    {
                        var contour = contours[ci];
                        if (contour == null || contour.Length == 0) continue;

                        var ring = new List<List<float>>(contour.Length);
                        for (int i = 0; i < contour.Length; i++)
                        {
                            double lx = contour[i].X * sx;
                            double ly = contour[i].Y * sy;
                            double cx, cy;
                            if (isRot)
                            {
                                double dx = lx - hw;
                                double dy = ly - hh;
                                cx = b0 + dx * cosA - dy * sinA;
                                cy = b1 + dx * sinA + dy * cosA;
                            }
                            else
                            {
                                cx = b0 + lx;
                                cy = b1 + ly;
                            }
                            float gx = (float)(t[0] * cx + t[1] * cy + t[2]);
                            float gy = (float)(t[3] * cx + t[4] * cy + t[5]);
                            ring.Add(new List<float> { gx, gy });
                        }
                        if (ring.Count > 0) rings.Add(ring);
                    }

                    if (rings.Count == 0) return false;
                    poly = rings;
                    return true;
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
    }
}
