using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using dlcv_infer_csharp;

namespace DlcvModules
{
	/// <summary>
	/// 模型模块最小骨架：统一从输入 images 取 ModuleImage(Mat) 调用 DlcvCsharpApi.Model。
	/// 为兼容 .NET 4.7.2，仅用到必要 API。
	/// </summary>
	public abstract class BaseModelModule : BaseModule
	{
		protected string _modelPath;
		protected int _modelIndex = -1;
		protected int _deviceId;
		protected Model _model;
		protected JObject _modelInfo;
		protected JArray _maxShape;
		protected int _maxBatchSize = 0;

		// 按 (modelPath|deviceId|rpcMode) 缓存 Model 实例，避免 Flow 每次推理重复加载
		private static readonly Dictionary<string, Model> _modelCache = new Dictionary<string, Model>(StringComparer.OrdinalIgnoreCase);
		private static readonly object _modelCacheLock = new object();

		protected BaseModelModule(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
			_modelPath = ReadStringOrDefault("model_path", null);
			object modelIndexValue;
			_modelIndex = Properties != null && Properties.TryGetValue("model_index", out modelIndexValue)
				? ReadModelIndex(modelIndexValue)
				: -1;
			_deviceId = ReadInt("device_id", 0);
			// 简化：初始化在首次推理时完成
		}

		public void LoadModel()
		{
			if (_model == null)
			{
				// 从上下文/属性读取设备与模式
				int deviceId = _deviceId;
				try
				{
					if (Context != null)
					{
						deviceId = Context.Get<int>("device_id", deviceId);
					}
				}
				catch { }

				bool rpcMode = false;
				try
				{
					if (Properties != null && Properties.TryGetValue("rpc_mode", out object rv) && rv != null)
					{
						bool.TryParse(rv.ToString(), out rpcMode);
					}
					if (!rpcMode && Context != null)
					{
						rpcMode = Context.Get<bool>("rpc_mode", false);
					}
				}
				catch { }

				if (string.IsNullOrWhiteSpace(_modelPath) && Context != null)
				{
					try { _modelPath = Context.Get<string>("model_path", null); } catch { }
				}

				var boundModels = Context != null
					? Context.Get<Dictionary<int, Model>>("flow_models", null) : null;
				if (_modelIndex >= 0)
				{
					if (boundModels == null || !boundModels.TryGetValue(_modelIndex, out _model) || _model == null ||
						_model.modelIndex != _modelIndex)
						throw new InvalidOperationException("流程模型索引未加载: " + _modelIndex);
				}
				else
				{
					var loadedModelsByNode = Context != null
						? Context.Get<Dictionary<int, Model>>("flow_loaded_models_by_node", null) : null;
					if (loadedModelsByNode == null || !loadedModelsByNode.TryGetValue(NodeId, out _model) || _model == null)
					{
						FlowModelSource modelSource = null;
						var sources = Context != null
							? Context.Get<Dictionary<int, FlowModelSource>>("flow_model_sources", null) : null;
						if (sources != null && (!sources.TryGetValue(NodeId, out modelSource) || modelSource == null))
							throw new InvalidOperationException("流程模型节点缺少内存数据: " + NodeId);

						string normalizedPath = modelSource == null ? NormalizeModelPath(_modelPath) : null;
						string cacheKey = modelSource != null
							? BuildBinaryCacheKey(modelSource.CacheKey, deviceId)
							: (normalizedPath ?? "") + "|" + deviceId + "|" + rpcMode;
						lock (_modelCacheLock)
						{
							if (!_modelCache.TryGetValue(cacheKey, out _model) || _model == null)
							{
								_model = modelSource != null
									? new Model(modelSource.Data, modelSource.ModelName, deviceId)
									: new Model(normalizedPath ?? _modelPath, deviceId, rpcMode, true);
								_modelCache[cacheKey] = _model;
							}
						}
					}
				}
			}
			// 同一路径的模型和共享索引对象由所属流程或缓存释放，模块不单独释放。
			SyncModelMeta();
		}

		internal Model LoadedModel { get { return _model; } }

		public static void ClearModelCache()
		{
			lock (_modelCacheLock)
			{
				_modelCache.Clear();
			}
		}

		internal static void ReleaseBinaryModels(
			Dictionary<int, FlowModelSource> modelSources,
			int deviceId,
			Dictionary<int, Model> loadedModelsByNode)
		{
			if (modelSources == null || modelSources.Count == 0)
				return;

			lock (_modelCacheLock)
			{
				var modelsToRelease = new HashSet<Model>();
				if (loadedModelsByNode != null)
				{
					foreach (Model model in loadedModelsByNode.Values)
						if (model != null) modelsToRelease.Add(model);
				}
				foreach (FlowModelSource source in modelSources.Values)
				{
					if (source == null) continue;
					string cacheKey = BuildBinaryCacheKey(source.CacheKey, deviceId);
					if (_modelCache.TryGetValue(cacheKey, out Model model) && model != null)
						modelsToRelease.Add(model);
					_modelCache.Remove(cacheKey);
				}

				foreach (Model model in modelsToRelease)
				{
					try
					{
						model.Dispose();
					}
					catch (Exception ex)
					{
						if (Model.EnableConsoleLog)
							Console.WriteLine("释放流程内存模型失败: " + ex);
					}
				}
				loadedModelsByNode?.Clear();
			}
		}

		private static string BuildBinaryCacheKey(string sourceKey, int deviceId)
		{
			return "binary|" + sourceKey + "|" + deviceId;
		}

		private static string NormalizeModelPath(string modelPath)
		{
			if (string.IsNullOrWhiteSpace(modelPath))
				return modelPath;
			try
			{
				return Path.GetFullPath(modelPath.Trim());
			}
			catch
			{
				return modelPath.Trim();
			}
		}

		protected void SyncModelMeta()
		{
			if (_model == null) return;
			if (_maxBatchSize <= 0)
			{
				try { _maxBatchSize = _model.GetMaxBatchSize(); } catch { _maxBatchSize = 1; }
			}
		}

		protected static JArray CloneResultList(JArray resultList)
		{
			return resultList != null && resultList.Count > 0 ? (JArray)resultList.DeepClone() : new JArray();
		}

		/// <summary>
		/// 返回加载期保存的普通模型信息副本，供流程模型记录每个模型节点的详细信息。
		/// </summary>
		public JObject GetLoadedModelInfo()
		{
			LoadModel();
			if (_model != null && _modelInfo == null)
			{
				try
				{
					_modelInfo = _model.GetCachedModelInfo() ?? _model.GetModelInfo();
				}
				catch { }
			}
			return _modelInfo != null ? (JObject)_modelInfo.DeepClone() : null;
		}

		protected int ResolveEffectiveBatchLimit()
		{
			int modelLimit = Math.Max(1, _maxBatchSize);
			int cfg = 0;
			try
			{
				if (Properties != null && Properties.TryGetValue("batch_size", out object bv) && bv != null)
				{
					cfg = Convert.ToInt32(bv);
				}
			}
			catch { cfg = 0; }
			if (cfg <= 0) return modelLimit;
			return Math.Max(1, Math.Min(modelLimit, cfg));
		}

		internal static int ReadModelIndex(object value)
		{
			if (value is JToken token)
			{
				if (token.Type != JTokenType.Integer || !(token is JValue integerValue))
					throw new InvalidDataException("model_index 必须是 int 范围内的非负 JSON 整数");
				value = integerValue.Value;
			}

			long modelIndex;
			if (value is long longValue)
				modelIndex = longValue;
			else if (value is int intValue)
				modelIndex = intValue;
			else
				throw new InvalidDataException("model_index 必须是 int 范围内的非负 JSON 整数");

			if (modelIndex < 0 || modelIndex > int.MaxValue)
				throw new InvalidDataException("model_index 必须是 int 范围内的非负 JSON 整数");
			return (int)modelIndex;
		}

		protected int ReadInt(string key, int dv)
		{
			if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
			{
				try { return Convert.ToInt32(v); } catch { return dv; }
			}
			return dv;
		}

		protected static Tuple<ModuleImage, Mat> Unwrap(object obj)
		{
			if (obj is ModuleImage mi)
			{
				return Tuple.Create(mi, mi.ImageObject);
			}
			return Tuple.Create<ModuleImage, Mat>(null, obj as Mat);
		}

	}

	/// <summary>
	/// model/det：检测/旋转框检测/实例分割等均可通过参数配置；此处最小实现做直通调用。
	/// </summary>
	public class DetModel : BaseModelModule
	{
		static DetModel()
		{
			ModuleRegistry.Register("model/det", typeof(DetModel));
		}

		public DetModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
		}

		protected bool ReadBoolProperty(string key, bool defaultValue)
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

		protected ModuleIO RunMultiLane(
			List<ModuleImage> imageList,
			JArray resultList,
			bool swapAffineImage,
			Func<List<ModuleImage>, JArray, JArray, ModuleIO> finalizeLane = null)
		{
			bool hasExtraIn = ExtraInputsIn != null && ExtraInputsIn.Count > 0;
			bool multiEnabled = ReadBoolProperty("multi_input", false);
			if (!hasExtraIn && !multiEnabled)
			{
				ExtraOutputs.Clear();
				var sourceImages = imageList ?? new List<ModuleImage>();
				if (finalizeLane != null && sourceImages.Count == 0)
				{
					return new ModuleIO(new List<ModuleImage>(), CloneResultList(resultList));
				}
				Dictionary<ModuleImage, ModuleImage> sourceByInferImage = null;
				var inferImages = swapAffineImage
					? ClsModel.PrepareInferenceImages(sourceImages, true, out sourceByInferImage)
					: sourceImages;
				var io = ProcessSingleLane(inferImages, finalizeLane != null ? null : resultList);
				var outImgs = RestoreSourceImages(io != null ? io.ImageList : null, sourceByInferImage);
				var outRes = io != null ? (io.ResultList ?? new JArray()) : new JArray();
				return finalizeLane != null ? finalizeLane(outImgs, outRes, resultList) : new ModuleIO(outImgs, outRes);
			}

			var laneInputs = new Dictionary<int, ModuleChannel>
			{
				[0] = new ModuleChannel(
					imageList != null ? new List<ModuleImage>(imageList) : new List<ModuleImage>(),
					resultList != null ? (JArray)resultList.DeepClone() : new JArray())
			};
			int maxLane = 0;
			if (ExtraInputsIn != null)
			{
				for (int i = 0; i < ExtraInputsIn.Count; i++)
				{
					int laneIdx = (ExtraInputPairIndices != null && i < ExtraInputPairIndices.Count && ExtraInputPairIndices[i] > 0)
						? ExtraInputPairIndices[i]
						: (i + 1);
					if (laneIdx > maxLane) maxLane = laneIdx;
					laneInputs[laneIdx] = ExtraInputsIn[i] ?? new ModuleChannel(new List<ModuleImage>(), new JArray());
				}
			}
			int targetMaxLane = Math.Max(maxLane, multiEnabled ? 1 : 0);

			var combinedSource = new List<ModuleImage>();
			var combinedInfer = new List<ModuleImage>();
			var sourceByInfer = swapAffineImage ? new Dictionary<ModuleImage, ModuleImage>() : null;
			var flatToLaneLocal = new List<Tuple<int, int>>();

			for (int laneId = 0; laneId <= targetMaxLane; laneId++)
			{
				ModuleChannel ch;
				if (!laneInputs.TryGetValue(laneId, out ch) || ch == null || ch.ImageList == null) continue;
				int localValidIdx = 0;
				for (int j = 0; j < ch.ImageList.Count; j++)
				{
					var srcWrap = ch.ImageList[j];
					ModuleImage inferWrap = srcWrap;
					if (swapAffineImage && srcWrap != null && srcWrap.AffineImage != null && !srcWrap.AffineImage.Empty())
					{
						inferWrap = new ModuleImage(srcWrap.AffineImage, srcWrap.OriginalImage, srcWrap.TransformState, srcWrap.OriginalIndex);
						sourceByInfer[inferWrap] = srcWrap;
					}
					var tup = Unwrap(inferWrap);
					if (tup.Item2 == null || tup.Item2.Empty()) continue;
					combinedSource.Add(srcWrap);
					combinedInfer.Add(inferWrap);
					flatToLaneLocal.Add(Tuple.Create(laneId, localValidIdx));
					localValidIdx += 1;
				}
			}

			ModuleIO combinedIo = combinedInfer.Count > 0
				? ProcessSingleLane(combinedInfer, null)
				: new ModuleIO(new List<ModuleImage>(), new JArray());
			var combinedImgs = RestoreSourceImages(combinedIo != null ? combinedIo.ImageList : null, sourceByInfer);
			var combinedRes = combinedIo != null ? (combinedIo.ResultList ?? new JArray()) : new JArray();

			var laneOutImages = new Dictionary<int, List<ModuleImage>>();
			var laneGenResults = new Dictionary<int, JArray>();
			for (int laneId = 0; laneId <= targetMaxLane; laneId++)
			{
				laneOutImages[laneId] = new List<ModuleImage>();
				laneGenResults[laneId] = new JArray();
			}
			for (int flatIdx = 0; flatIdx < combinedImgs.Count && flatIdx < flatToLaneLocal.Count; flatIdx++)
			{
				laneOutImages[flatToLaneLocal[flatIdx].Item1].Add(combinedImgs[flatIdx]);
			}
			for (int rIdx = 0; rIdx < combinedRes.Count; rIdx++)
			{
				var entry = combinedRes[rIdx] as JObject;
				if (entry == null) continue;
				int flatIdx = entry.Value<int?>("index") ?? rIdx;
				if (flatIdx < 0 || flatIdx >= flatToLaneLocal.Count) continue;
				var map = flatToLaneLocal[flatIdx];
				var cloned = (JObject)entry.DeepClone();
				cloned["index"] = map.Item2;
				laneGenResults[map.Item1].Add(cloned);
			}

			ExtraOutputs.Clear();
			ModuleIO mainIo = null;
			for (int laneId = 0; laneId <= targetMaxLane; laneId++)
			{
				ModuleIO laneIo;
				if (finalizeLane != null)
				{
					var inCh = laneInputs.ContainsKey(laneId) ? laneInputs[laneId] : null;
					laneIo = finalizeLane(laneOutImages[laneId], laneGenResults[laneId], inCh != null ? inCh.ResultList : null);
				}
				else
				{
					laneIo = new ModuleIO(laneOutImages[laneId], laneGenResults[laneId]);
				}
				if (laneId == 0) mainIo = laneIo;
				else ExtraOutputs.Add(new ModuleChannel(laneIo.ImageList, laneIo.ResultList));
			}
			return mainIo ?? new ModuleIO(new List<ModuleImage>(), new JArray());
		}

		private static List<ModuleImage> RestoreSourceImages(List<ModuleImage> imagesOut, Dictionary<ModuleImage, ModuleImage> sourceByInfer)
		{
			var list = imagesOut ?? new List<ModuleImage>();
			if (sourceByInfer != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					ModuleImage srcImg;
					if (list[i] != null && sourceByInfer.TryGetValue(list[i], out srcImg))
					{
						list[i] = srcImg;
					}
				}
			}
			return list;
		}

		protected static void EnsureFullImageBbox(JArray samples, int iw, int ih)
		{
			if (samples == null) return;
			foreach (var s in samples)
			{
				var so = s as JObject;
				if (so == null) continue;
				var bboxArr = so["bbox"] as JArray;
				bool withBbox = so.Value<bool?>("with_bbox") ?? false;
				bool validDims = false;
				if (bboxArr != null && bboxArr.Count >= 4)
				{
					try
					{
						validDims = (bboxArr[2].Value<double>() > 0.0 && bboxArr[3].Value<double>() > 0.0);
					}
					catch { validDims = false; }
				}
				if (!withBbox || !validDims)
				{
					so["bbox"] = new JArray(0, 0, iw, ih);
					so["with_bbox"] = true;
					so["with_angle"] = false;
					so["angle"] = -100.0;
				}
			}
		}

		protected static ModuleIO OverlayCategoryByIndex(
			List<ModuleImage> safeImages,
			JArray safeResults,
			JArray inResultList,
			Dictionary<int, string> categoryByIndex)
		{
			if (inResultList != null && inResultList.Count > 0)
			{
				var overlaidResults = new JArray();
				foreach (var token in inResultList)
				{
					var sourceEntry = token as JObject;
					var overlaidEntry = sourceEntry != null ? (JObject)sourceEntry.DeepClone() : null;
					int index = sourceEntry != null ? (sourceEntry.Value<int?>("index") ?? -1) : -1;
					string categoryName;
					if (overlaidEntry != null
						&& string.Equals(sourceEntry.Value<string>("type"), "local", StringComparison.Ordinal)
						&& categoryByIndex.TryGetValue(index, out categoryName))
					{
						var samples = overlaidEntry["sample_results"] as JArray;
						if (samples != null)
						{
							foreach (var sample in samples)
							{
								var sampleObject = sample as JObject;
								if (sampleObject != null) sampleObject["category_name"] = categoryName;
							}
						}
					}
					overlaidResults.Add(overlaidEntry != null ? (JToken)overlaidEntry : token.DeepClone());
				}
				return new ModuleIO(safeImages, overlaidResults);
			}
			return new ModuleIO(safeImages, safeResults);
		}

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			return RunMultiLane(imageList, resultList, false, null);
		}

        protected ModuleIO ProcessSingleLane(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			var images = imageList ?? new List<ModuleImage>();
			var outImages = new List<ModuleImage>();
			var outResults = new JArray();
			if (images.Count == 0)
			{
				return new ModuleIO(outImages, outResults);
			}
			LoadModel();

			// 入口阈值在最终结果层处理。
			var p = BuildInferParams();
			// 注意：with_mask 仅控制最终返回格式，不在这里传给子模型。
			// 流程内部需要始终保留 mask_rle，否则 mask_to_rbox 等后处理节点会丢失结果。
			// output/return_json 会根据 infer_params.with_mask 决定是否把 mask 暴露给前端/JSON。

			int effectiveBatch = ResolveEffectiveBatchLimit();
			p["batch_size"] = effectiveBatch;

			var rgbInputs = new List<Mat>();
			var convertedRgbToDispose = new List<Mat>();
			var wraps = new List<ModuleImage>();
			var sourceIndices = new List<int>();
			var buckets = new Dictionary<string, List<int>>();
			var bucketAreas = new Dictionary<string, int>();
			int inferCallCount = 0;
			int maxActualBatch = 0;

			try
			{
				// 1) 收集可用输入并按 shape 分桶
				for (int i = 0; i < images.Count; i++)
				{
					var tup = Unwrap(images[i]);
					var wrap = tup.Item1;
					var mat = tup.Item2;
					if (mat == null || mat.Empty()) continue;

					// 调用方负责准备通道顺序；流程模型节点直接透传输入 Mat。
					Mat rgbMat = mat;

					int localIdx = rgbInputs.Count;
					rgbInputs.Add(rgbMat);
					wraps.Add(wrap);
					sourceIndices.Add(i);

					int h = Math.Max(0, rgbMat.Height);
					int w = Math.Max(0, rgbMat.Width);
					int c = Math.Max(1, rgbMat.Channels());
					string key = h.ToString() + "x" + w.ToString() + "x" + c.ToString();
					if (!buckets.ContainsKey(key))
					{
						buckets[key] = new List<int>();
						bucketAreas[key] = h * w;
					}
					buckets[key].Add(localIdx);
				}

				var sampleByLocal = new List<Utils.CSharpSampleResult>();
				for (int i = 0; i < rgbInputs.Count; i++)
				{
					sampleByLocal.Add(new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>()));
				}

				// 2) 按桶面积从大到小执行 batch，并回填到 local 下标
				var bucketKeys = new List<string>(buckets.Keys);
				bucketKeys.Sort((a, b) => bucketAreas[b].CompareTo(bucketAreas[a]));
				foreach (var key in bucketKeys)
				{
					var localIndices = buckets[key];
					for (int start = 0; start < localIndices.Count; start += effectiveBatch)
					{
						int take = Math.Min(effectiveBatch, localIndices.Count - start);
						var chunkLocals = localIndices.GetRange(start, take);
						var chunkMats = new List<Mat>(chunkLocals.Count);
						for (int k = 0; k < chunkLocals.Count; k++)
						{
							chunkMats.Add(rgbInputs[chunkLocals[k]]);
						}
						inferCallCount += 1;
						maxActualBatch = Math.Max(maxActualBatch, chunkMats.Count);

                        var inferSw = Stopwatch.StartNew();
                        Utils.CSharpResult res = p.Count > 0 ? _model.InferBatch(chunkMats, p) : _model.InferBatch(chunkMats, null);
                        inferSw.Stop();
                        InferTiming.AddDlcvInferMs(inferSw.Elapsed.TotalMilliseconds);
						var batchSamples = res.SampleResults ?? new List<Utils.CSharpSampleResult>();
						for (int k = 0; k < chunkLocals.Count; k++)
						{
							int localIdx = chunkLocals[k];
							if (k < batchSamples.Count)
							{
								sampleByLocal[localIdx] = batchSamples[k];
							}
							else
							{
								sampleByLocal[localIdx] = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>());
							}
						}
					}
				}

				// 3) 按原输入顺序回填结果
				int outIndex = 0;
				for (int localIdx = 0; localIdx < rgbInputs.Count; localIdx++)
				{
					int srcIdx = sourceIndices[localIdx];
					var wrap = wraps[localIdx];
					outImages.Add(images[srcIdx]);

					var entry = new JObject
					{
						["type"] = "local",
						["index"] = outIndex,
						["origin_index"] = wrap != null ? wrap.OriginalIndex : srcIdx,
						["transform"] = wrap != null && wrap.TransformState != null ? JObject.FromObject(wrap.TransformState.ToDict()) : null,
						["sample_results"] = ConvertToLocalSamples(sampleByLocal[localIdx])
					};
					outResults.Add(entry);
					outIndex += 1;
				}

				InferTiming.AddFlowModelBatchInfo(
					NodeId,
					ReadStringOrDefault("model_path_original", _modelPath),
					rgbInputs.Count,
					effectiveBatch,
					inferCallCount,
					maxActualBatch);

				return new ModuleIO(outImages, outResults);
			}
			finally
			{
				for (int i = 0; i < convertedRgbToDispose.Count; i++)
				{
					try { convertedRgbToDispose[i].Dispose(); } catch { }
				}
			}
		}

		private static JArray ConvertToLocalSamples(Utils.CSharpSampleResult sr)
		{
			var list = new JArray();
			if (sr.Results == null) return list;
			foreach (var obj in sr.Results)
			{
				var o = new JObject
				{
					["category_id"] = obj.CategoryId,
					["category_name"] = obj.CategoryName,
					["score"] = obj.Score,
					["area"] = obj.Area,
					["bbox"] = obj.Bbox != null ? JArray.FromObject(obj.Bbox) : null,
					["with_bbox"] = obj.WithBbox,
					["with_mask"] = obj.WithMask,
					["with_angle"] = obj.WithAngle,
					["angle"] = obj.Angle
				};
				// 将 mask 以 RLE 的形式存储到 JSON（mask_rle），避免直接写入原始像素或多边形点集
				if (obj.WithMask && obj.Mask != null && !obj.Mask.Empty())
				{
					try
					{
						var maskInfo = MaskRleUtils.MatToMaskInfo(obj.Mask);
						o["mask_rle"] = maskInfo;
					}
					catch
					{
					}
				}
				var extraInfo = obj.ExtraInfo;
				if (extraInfo != null && extraInfo.HasValues)
				{
					o["extra_info"] = extraInfo;
				}
				list.Add(o);
			}
			return list;
		}

		private static double ReadScoreForSort(JToken token)
		{
			var obj = token as JObject;
			if (obj == null) return 0.0;
			try
			{
				return obj.Value<double?>("score") ?? 0.0;
			}
			catch
			{
				double score;
				return double.TryParse(obj["score"] != null ? obj["score"].ToString() : null, out score) ? score : 0.0;
			}
		}

		protected static void KeepTopKByScore(JArray samples, int topK)
		{
			if (samples == null || topK <= 0 || samples.Count <= topK) return;

			var ordered = new List<JToken>();
			foreach (var sample in samples)
			{
				ordered.Add(sample);
			}

			ordered.Sort((a, b) => ReadScoreForSort(b).CompareTo(ReadScoreForSort(a)));

			samples.Clear();
			for (int i = 0; i < topK && i < ordered.Count; i++)
			{
				samples.Add(ordered[i]);
			}
		}

		private JObject BuildInferParams()
		{
			var p = new JObject();
			TryAddParam(p, "threshold");
			// 省略参数会启用 SDK 模型内阈值；分类默认显式关闭分数过滤。
			if (this is ClsModel && p["threshold"] == null) p["threshold"] = 0.0;
			TryAddParam(p, "iou_threshold");
			TryAddParam(p, "top_k");
			TryAddParam(p, "return_polygon");
			TryAddParam(p, "epsilon");
			TryAddParam(p, "batch_size");
			return p;
		}

		private void TryAddParam(JObject p, string key)
		{
			if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
			{
				try
				{
					// JSON 整数反序列化后通常为 Int64，保留数值类型传给底层推理库。
					if (v is JToken token)
					{
						p[key] = token.DeepClone();
					}
					else if (v is bool ||
						v is sbyte || v is byte || v is short || v is ushort ||
						v is int || v is uint || v is long || v is ulong ||
						v is float || v is double || v is decimal)
					{
						p[key] = JToken.FromObject(v);
					}
					else if (v is string)
					{
						// 优先识别整数，避免 top_k 等参数被转为浮点数。
						if (long.TryParse((string)v, out long iv)) p[key] = iv;
						else if (double.TryParse((string)v, out double dv)) p[key] = dv;
						else if (bool.TryParse((string)v, out bool bv)) p[key] = bv;
						else p[key] = (string)v;
					}
					else
					{
						p[key] = v.ToString();
					}
				}
				catch { }
			}
		}
	}

	/// <summary>
	/// 其他模型类型以 DetModel 的骨架实现复用，后续可细化参数处理。
	/// </summary>
	public class RotatedBBoxModel : DetModel
	{
		static RotatedBBoxModel()
		{
			ModuleRegistry.Register("model/rotated_bbox", typeof(RotatedBBoxModel));
		}
		public RotatedBBoxModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }
	}

	public class InstanceSegModel : DetModel
	{
		static InstanceSegModel()
		{
			ModuleRegistry.Register("model/instance_seg", typeof(InstanceSegModel));
		}
		public InstanceSegModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }
	}

	public class SemanticSegModel : DetModel
	{
		static SemanticSegModel()
		{
			ModuleRegistry.Register("model/semantic_seg", typeof(SemanticSegModel));
		}
		public SemanticSegModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }
	}

	public class ClsModel : DetModel
	{
		static ClsModel()
		{
			ModuleRegistry.Register("model/cls", typeof(ClsModel));
		}
		public ClsModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }

		public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			return RunMultiLane(imageList, resultList, ReadBoolProperty("use_affine_img", true), FinalizeClsLane);
		}

		private ModuleIO FinalizeClsLane(List<ModuleImage> imagesOut, JArray resultsOut, JArray inResultList)
		{
			var safeImages = imagesOut ?? new List<ModuleImage>();
			var safeResults = resultsOut ?? new JArray();
			if (safeImages.Count == 0 && (inResultList == null || inResultList.Count == 0))
			{
				return new ModuleIO(safeImages, safeResults);
			}
			int topK = Math.Max(0, ReadInt("top_k", 1));
			var categoryByIndex = new Dictionary<int, string>();

			int n = Math.Min(safeResults.Count, safeImages.Count);
			for (int i = 0; i < n; i++)
			{
				var entry = safeResults[i] as JObject;
				var samples = entry != null ? entry["sample_results"] as JArray : null;
				if (entry == null || samples == null) continue;
				KeepTopKByScore(samples, topK);

				var imgMat = safeImages[i] != null ? safeImages[i].ImageObject : null;
				int iw = imgMat != null ? Math.Max(1, imgMat.Width) : 1;
				int ih = imgMat != null ? Math.Max(1, imgMat.Height) : 1;
				JObject top1 = null;
				double top1Score = double.MinValue;
				foreach (var s in samples)
				{
					var so = s as JObject;
					if (so == null) continue;
					double score = so.Value<double?>("score") ?? 0.0;
					if (top1 == null || score > top1Score)
					{
						top1 = so;
						top1Score = score;
					}
				}
				EnsureFullImageBbox(samples, iw, ih);

				int index = entry.Value<int?>("index") ?? i;
				string categoryName = top1 != null ? top1.Value<string>("category_name") : null;
				if (categoryName != null) categoryByIndex[index] = categoryName;
			}

			return OverlayCategoryByIndex(safeImages, safeResults, inResultList, categoryByIndex);
		}

		internal static List<ModuleImage> PrepareInferenceImages(
			List<ModuleImage> sourceImages,
			bool useAffineImage,
			out Dictionary<ModuleImage, ModuleImage> sourceByInferImage)
		{
			sourceByInferImage = null;
			if (!useAffineImage) return sourceImages;

			var inferImages = new List<ModuleImage>(sourceImages.Count);
			sourceByInferImage = new Dictionary<ModuleImage, ModuleImage>();
			foreach (var sourceImage in sourceImages)
			{
				if (sourceImage == null || sourceImage.AffineImage == null || sourceImage.AffineImage.Empty())
				{
					inferImages.Add(sourceImage);
					continue;
				}

				var inferImage = new ModuleImage(
					sourceImage.AffineImage,
					sourceImage.OriginalImage,
					sourceImage.TransformState,
					sourceImage.OriginalIndex)
				{
					AffineImage = sourceImage.AffineImage,
					UniqueId = sourceImage.UniqueId,
					SlidingMeta = sourceImage.SlidingMeta != null ? (JObject)sourceImage.SlidingMeta.DeepClone() : null
				};
				inferImages.Add(inferImage);
				sourceByInferImage[inferImage] = sourceImage;
			}
			return inferImages;
		}
	}

	public class OCRModel : DetModel
	{
		static OCRModel()
		{
			ModuleRegistry.Register("model/ocr", typeof(OCRModel));
		}
		public OCRModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context) { }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            return RunMultiLane(imageList, resultList, ReadBoolProperty("use_affine_img", true), FinalizeOcrLane);
        }

        private ModuleIO FinalizeOcrLane(List<ModuleImage> imagesOut, JArray resultsOut, JArray inResultList)
        {
            var safeImages = imagesOut ?? new List<ModuleImage>();
            var safeResults = resultsOut ?? new JArray();
            if (safeImages.Count == 0 && (inResultList == null || inResultList.Count == 0))
            {
                return new ModuleIO(safeImages, safeResults);
            }

            int n = Math.Min(safeResults.Count, safeImages.Count);
            for (int i = 0; i < n; i++)
            {
                var entry = safeResults[i] as JObject;
                var samples = entry != null ? entry["sample_results"] as JArray : null;
                if (entry == null || samples == null) continue;
                var imgMat = safeImages[i] != null ? safeImages[i].ImageObject : null;
                EnsureFullImageBbox(samples, imgMat != null ? Math.Max(1, imgMat.Width) : 1, imgMat != null ? Math.Max(1, imgMat.Height) : 1);
            }

            var ocrTextByIndex = new Dictionary<int, string>();
            foreach (var token in safeResults)
            {
                var entry = token as JObject;
                var samples = entry != null ? entry["sample_results"] as JArray : null;
                if (entry == null || samples == null) continue;

                JObject best = null;
                double bestScore = double.MinValue;
                foreach (var sample in samples)
                {
                    var sampleObject = sample as JObject;
                    string text = sampleObject != null ? sampleObject.Value<string>("category_name") : null;
                    if (string.IsNullOrEmpty(text)) continue;
                    double score = sampleObject.Value<double?>("score") ?? 0.0;
                    if (best == null || score > bestScore)
                    {
                        best = sampleObject;
                        bestScore = score;
                    }
                }
                if (best != null)
                {
                    ocrTextByIndex[entry.Value<int?>("index") ?? -1] = best.Value<string>("category_name");
                }
            }

            return OverlayCategoryByIndex(safeImages, safeResults, inResultList, ocrTextByIndex);
        }
	}
}




