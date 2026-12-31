using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.ExceptionServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using dlcv_infer_csharp;

namespace DlcvModules
{
	internal sealed class FixedStretchResizeSpec
	{
		internal static readonly FixedStretchResizeSpec Disabled = new FixedStretchResizeSpec();
		internal Size Target;
		internal int Channels, MaxN = int.MaxValue;
		internal bool AllowRotated;
		internal bool IsValid => Channels != 0;

		internal int ResolveBatch(int fallback, int configured = 0) =>
			configured > 0 ? Math.Max(1, Math.Min(Math.Min(fallback, MaxN), configured)) : Math.Max(1, Math.Min(fallback, MaxN));

		internal static bool IsUnsafeRawSample(JObject sample)
		{
			if (sample == null) return false;
			bool Poly(JObject e) => e != null && (e["polygon"] != null || e["poly"] != null || e["polyline"] != null);
			if (Poly(sample) || Poly(sample["extra_info"] as JObject)) return true;
			if (!(sample["results"] is JArray arr)) return false;
			foreach (var tok in arr)
			{
				if (!(tok is JObject o) || Poly(o) || Poly(o["extra_info"] as JObject) || !(o["bbox"] is JArray b) || b.Count < 4) return true;
				if (o["with_bbox"] != null && (o["with_bbox"].Type != JTokenType.Boolean || !o["with_bbox"].Value<bool>())) return true;
				var ang = o["angle"];
				if (!(o["with_angle"]?.Type == JTokenType.Boolean && o["with_angle"].Value<bool>()) && ang != null && ang.Type != JTokenType.Null &&
					((ang.Type == JTokenType.Float || ang.Type == JTokenType.Integer) ? ang.Value<double>() > -99 :
					 double.TryParse(ang.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double a) && a > -99)) return true;
			}
			return false;
		}

		internal static FixedStretchResizeSpec Parse(JObject root)
		{
			var spec = new FixedStretchResizeSpec();
			if (root == null) return spec;
			int Num(JToken t) => t?.Type == JTokenType.Integer && int.TryParse(t.ToString(), out int n) ? n : 0;
			var layers = new List<JObject>(); var tensors = new List<JObject>();
			JObject firstTensor = null; JToken pipeline = null, firstOpt = null;
			bool bad = false; int tensorMaxN = int.MaxValue;
			void RecordShape(JToken s)
			{
				if (!(s is JArray a) || a.Count != 4) { bad = true; spec.MaxN = 1; return; }
				int n = Num(a[0]);
				if (n < 1) { bad = true; spec.MaxN = 1; return; }
				spec.MaxN = Math.Min(spec.MaxN, n); tensorMaxN = Math.Min(tensorMaxN, n);
			}
			for (var node = root; node != null;)
			{
				if (layers.Count == 64) { bad = true; break; }
				layers.Add(node);
				if (node["max_shape"] != null && node["max_shape"].Type != JTokenType.Null) RecordShape(node["max_shape"]);
				if (node["pipeline"] != null && node["pipeline"].Type != JTokenType.Null)
					if (pipeline == null) pipeline = node["pipeline"]; else if (!JToken.DeepEquals(pipeline, node["pipeline"])) bad = true;
				var shapesTok = node["input_shapes"];
				if (shapesTok != null && shapesTok.Type != JTokenType.Null)
				{
					JObject tensor = null;
					if (shapesTok is JObject shapes && shapes["max_shape"] != null)
					{
						tensor = shapes; RecordShape(shapes["max_shape"]);
						foreach (var p in shapes.Properties())
							if (p.Name != "min_shape" && p.Name != "max_shape" && p.Name != "opt_shape" && p.Name != "in_channels" &&
								p.Name != "input_layout" && p.Name != "max_batch_size" && p.Name != "max_batch" && p.Name != "batch_size") { bad = true; spec.MaxN = 1; }
					}
					else if (shapesTok is JObject map)
					{
						foreach (var p in map.Properties()) if (p.Value is JObject sub) { tensors.Add(sub); if (sub["max_shape"] != null) RecordShape(sub["max_shape"]); }
						if (map.Count == 1 && map.First.First is JObject only && only["max_shape"] != null) tensor = only; else { bad = true; spec.MaxN = 1; }
					}
					else { bad = true; spec.MaxN = 1; }
					if (tensor != null)
					{
						if (ReferenceEquals(tensor, shapesTok)) tensors.Add(tensor);
						if (firstTensor == null) firstTensor = tensor;
						else if (!JToken.DeepEquals(tensor["max_shape"], firstTensor["max_shape"]) || !JToken.DeepEquals(tensor["min_shape"], firstTensor["min_shape"])) bad = true;
					}
				}
				var next = node["model_info"];
				if (next == null || next.Type == JTokenType.Null) break;
				if (!(next is JObject nextObj)) { bad = true; break; }
				node = nextObj;
			}
			layers.AddRange(tensors);
			foreach (var layer in layers)
			{
				var opt = layer["opt_shape"];
				if (opt != null && opt.Type != JTokenType.Null) if (firstOpt == null) firstOpt = opt; else if (!JToken.DeepEquals(opt, firstOpt)) bad = true;
				foreach (var key in new[] { "max_batch_size", "max_batch", "batch_size" }) if (layer[key] != null && layer[key].Type != JTokenType.Null)
				{ int v = Num(layer[key]); if (v < 1) { bad = true; spec.MaxN = 1; } else { if (tensorMaxN < int.MaxValue && v > tensorMaxN) bad = true; spec.MaxN = Math.Min(spec.MaxN, v); } }
			}
			if (bad || firstTensor == null || spec.MaxN <= 1 || !(firstTensor["max_shape"] is JArray hi) || hi.Count != 4) return spec;
			int c = Num(hi[1]), h = Num(hi[2]), w = Num(hi[3]);
			bool ShapeOk(JToken s) => s is JArray a && a.Count == 4 && Num(a[0]) >= 1 && Num(a[0]) <= tensorMaxN && Num(a[1]) == c && Num(a[2]) == h && Num(a[3]) == w;
			if ((c != 1 && c != 3) || h <= 0 || w <= 0 || !JToken.DeepEquals(firstTensor["min_shape"], new JArray(1, c, h, w)) || (firstOpt != null && !ShapeOk(firstOpt)) || !(pipeline is JArray ops)) return spec;
			bool hasHoriz = false, hasRot = false;
			foreach (var layer in layers)
			{
				if (layer["in_channels"] != null && layer["in_channels"].Type != JTokenType.Null && Num(layer["in_channels"]) != c ||
					layer["input_layout"] != null && layer["input_layout"].Type != JTokenType.Null && layer["input_layout"].ToString() != "NCHW" ||
					layer["input_shape"] != null && layer["input_shape"].Type != JTokenType.Null && !ShapeOk(layer["input_shape"]) ||
					layer["max_shape"] != null && layer["max_shape"].Type != JTokenType.Null && !JToken.DeepEquals(layer["max_shape"], firstTensor["max_shape"]) ||
					layer["min_shape"] != null && layer["min_shape"].Type != JTokenType.Null && !JToken.DeepEquals(layer["min_shape"], firstTensor["min_shape"])) return spec;
				var tt = layer["task_type"];
				if (tt != null && tt.Type != JTokenType.Null)
				{
					string t = tt.Type == JTokenType.String ? tt.ToString() : null;
					if (t == "目标检测" || t == "实例分割" || t == "det" || t == "detection" || t == "instance_seg") hasHoriz = true;
					else if (t == "旋转框检测" || t == "rotated_bbox" || t == "rotated_det") hasRot = true;
					else return spec;
				}
			}
			if (hasHoriz && hasRot) return spec;
			spec.AllowRotated = hasRot;
			var size = new JArray(w, h); int stage = 0, seen = 0;
			foreach (var token in ops)
			{
				if (!(token is JObject op) || stage == 2) return spec;
				string type = op["type"]?.ToString();
				if (stage == 0 && type == "LoadImageFromFile") { if ((seen & 1) != 0) return spec; seen |= 1; continue; }
				if (stage == 0 && type == "Resize")
				{
					if (!JToken.DeepEquals(op["keep_ratio"], new JValue(false)) || !JToken.DeepEquals(op["size"], size)) return spec;
					foreach (var key in new[] { "interpolation", "interp" }) if (op[key] != null && op[key].ToString() != "linear" && op[key].ToString() != "bilinear") return spec;
					foreach (var key in new[] { "ocr_mode", "antialias" }) if (op[key] != null && !JToken.DeepEquals(op[key], new JValue(false))) return spec;
					foreach (var key in new[] { "scale_factor", "ratio_range", "max_size", "short_edge", "long_edge", "pad", "multiscale_mode", "img_scale", "limited_max_width", "limited_min_width" }) if (op[key] != null) return spec;
					stage = 1;
				}
				else if (stage == 0) return spec;
				else if (type == "Pad")
				{
					string mode = op["mode"]?.ToString() ?? "size_divisor"; int d = Num(op["size_divisor"]);
					if ((seen & 8) != 0 || op["size"] != null || op["pad_to_square"] != null || (mode == "target" ? !JToken.DeepEquals(op["target_size"], size) : mode != "size_divisor" || d <= 0 || w % d != 0 || h % d != 0)) return spec;
					seen |= 8;
				}
				else if (type == "Collect" || type == "PackInputs") stage = 2;
				else
				{
					int bit = type == "Normalize" || type == "NormalizeMean" || type == "ToNHWCHalf" ? 2 : type == "ImageToTensor" ? 4 : type == "DefaultFormatBundle" ? 16 : 0;
					if (bit == 0 || (seen & bit) != 0) return spec; seen |= bit;
				}
			}
			if (stage >= 1) { spec.Target = new Size(w, h); spec.Channels = c; }
			return spec;
		}

		internal string BucketKey(Mat mat)
		{
			int c = mat.Channels();
			return IsValid && mat.Depth() == MatType.CV_8U && (c == Channels || c == 1 && Channels == 3)
				? "fix_" + c : mat.Height + "x" + mat.Width + "x" + c;
		}

		internal static void RunParallel(int count, Action<int> action)
		{
			var errors = new ExceptionDispatchInfo[count];
			Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = FlowParallel.Degree }, (i, state) =>
			{
				try { action(i); }
				catch (Exception ex)
				{
					errors[i] = ExceptionDispatchInfo.Capture(ex);
					state.Break();
				}
			});
			foreach (var error in errors) error?.Throw();
		}
		internal bool Prepare(List<Mat> chunk)
		{
			if (!IsValid || chunk.Count < 2 || chunk.TrueForAll(m => m.Size() == chunk[0].Size())) return false;
			var resize = new List<int>();
			for (int i = 0; i < chunk.Count; i++)
				if (chunk[i].Size() != Target) resize.Add(i);
			var resized = new Mat[resize.Count];
			try
			{
				void Resize(int i)
				{
					resized[i] = new Mat();
					Cv2.Resize(chunk[resize[i]], resized[i], Target, 0, 0, InterpolationFlags.Linear);
				}
				if (chunk.Count >= 4 && resize.Count > 1) RunParallel(resize.Count, Resize);
				else for (int i = 0; i < resize.Count; i++) Resize(i);
			}
			catch
			{
				foreach (var mat in resized) mat?.Dispose();
				throw;
			}
			for (int i = 0; i < resize.Count; i++) chunk[resize[i]] = resized[i];
			return true;
		}

		internal enum MaskValues { Binary, Unit, Gray }

		// 仅用于 CV_8UC1。混合 1 和 255 与其他灰度掩膜一样使用线性插值。
		internal static unsafe MaskValues ClassifyMask(Mat mask)
		{
			if (mask == null || mask.IsDisposed || mask.Empty() || mask.Type() != MatType.CV_8UC1)
				throw new ArgumentException("需要有效的单通道字节掩膜", nameof(mask));
			int width = mask.Cols, height = mask.Rows;
			long step = mask.Step();
			byte* data = (byte*)mask.Data;
			if (width <= 0 || height <= 0 || data == null || step < width ||
				(height > 1 && step > (long.MaxValue - width) / (height - 1)))
				throw new ArgumentException("掩膜尺寸或行步长无效", nameof(mask));
			try
			{
				bool one = false, full = false;
				for (int y = 0; y < height; y++)
				{
					var row = data + y * step;
					for (int x = 0; x < width; x++)
					{
						byte value = row[x];
						if (value == 0) continue;
						if (value == 255) full = true;
						else if (value == 1) one = true;
						else return MaskValues.Gray;
						if (one && full) return MaskValues.Gray;
					}
				}
				return one ? MaskValues.Unit : MaskValues.Binary;
			}
			finally { GC.KeepAlive(mask); }
		}
		internal bool TryRestoreSample(Utils.CSharpSampleResult sample, Size original, bool preserveMask = true)
		{
			double sx = (double)original.Width / Target.Width, sy = (double)original.Height / Target.Height;
			bool Polygon(JObject e) => e?["polygon"] != null || e?["poly"] != null || e?["polyline"] != null;
			double Snap(double v) { double r = Math.Round(v); return Math.Abs(v - r) <= 1e-9 ? r : v; }
			if (Polygon(sample.ExtraInfo)) return false;
			if (sample.Results == null) return true;
			for (int i = 0; i < sample.Results.Count; i++)
			{
				var o = sample.Results[i];
				var b = o.Bbox;
				if (!o.WithBbox || b == null || b.Count != 4 || Polygon(o.ExtraInfo) || (!o.WithAngle && o.Angle > -99) ||
					b.Exists(v => double.IsNaN(v) || double.IsInfinity(v)) || float.IsNaN(o.Angle) || float.IsInfinity(o.Angle)) return false;
				double x = b[0], y = b[1], w = b[2], h = b[3], angle = o.Angle;
				if (o.WithMask && o.Mask?.IsDisposed == true) return false;
				bool mask = o.WithMask && o.Mask != null && !o.Mask.Empty();
				double area = o.Area * sx * sy;
				if (o.WithAngle)
				{
					if (!AllowRotated || angle <= -99 || mask) return false;
					double nw = Math.Abs(w) * sx, nh = Math.Abs(h) * sy;
					if ((long)original.Width * Target.Height != (long)original.Height * Target.Width)
					{
						// 两组平行边中，沿较长边投影得到较小的外接矩形。
						double cos = Math.Cos(angle), sin = Math.Sin(angle);
						double ux = nw * cos, uy = Math.Abs(w) * sy * sin, vx = -Math.Abs(h) * sx * sin, vy = nh * cos;
						double u2 = ux * ux + uy * uy, v2 = vx * vx + vy * vy, len = Math.Sqrt(Math.Max(u2, v2));
						angle = u2 >= v2 ? Math.Atan2(uy, ux) : Math.Atan2(vy, vx);
						nw = len == 0 ? 0 : len + Math.Abs(ux * vx + uy * vy) / len;
						nh = len == 0 ? 0 : Math.Abs(ux * vy - uy * vx) / len;
						if (nw < nh) { double t = nw; nw = nh; nh = t; angle += Math.PI / 2; }
					}
					angle -= Math.PI * Math.Floor(angle / Math.PI + 0.5);
					float af = (float)angle;
					if ((double)af >= Math.PI / 2 || (double)af < -Math.PI / 2) af = -1.57079625f;
					o.Angle = af;
					o.Bbox = new List<double> { x * sx, y * sy, nw, nh };
				}
				else
				{
					double x1 = Snap(Math.Min(original.Width, Math.Max(0, x * sx))), y1 = Snap(Math.Min(original.Height, Math.Max(0, y * sy)));
					double x2 = Snap(Math.Min(original.Width, Math.Max(x1, (x + w) * sx))), y2 = Snap(Math.Min(original.Height, Math.Max(y1, (y + h) * sy)));
					o.Bbox = new List<double> { x1, y1, x2 - x1, y2 - y1 };
					if (!mask) area *= w > 0 && h > 0 ? (x2 - x1) * (y2 - y1) / (w * sx * h * sy) : 0;
					else
					{
						const double eps = 1e-4;
						int mw = (int)Math.Ceiling(x2) - (int)Math.Floor(x1), mh = (int)Math.Ceiling(y2) - (int)Math.Floor(y1);
						bool synthesized = x == Math.Floor(x) && y == Math.Floor(y) && w == Math.Floor(w) && h == Math.Floor(h) &&
							x >= 0 && y >= 0 && x + w <= o.Mask.Width && y + h <= o.Mask.Height;
						if (w <= 0 || h <= 0 || x2 <= x1 || y2 <= y1 || o.Mask.Type() != MatType.CV_8UC1 || x < -eps || y < -eps || x + w > Target.Width + eps ||
							y + h > Target.Height + eps || mw <= 0 || mh <= 0 ||
							(long)mw * mh > 16777216 || (long)o.Mask.Width * o.Mask.Height > 16777216 || synthesized ||
							o.Mask.Size() == Target && (Math.Abs(x) > eps || Math.Abs(y) > eps ||
							Math.Abs(w - Target.Width) > eps || Math.Abs(h - Target.Height) > eps)) return false;
						using (var tmp = new Mat())
						{
							var values = ClassifyMask(o.Mask);
							Cv2.Resize(o.Mask, tmp, new Size(mw, mh), 0, 0,
								values == MaskValues.Gray ? InterpolationFlags.Linear : InterpolationFlags.Nearest);
							if (values != MaskValues.Binary)
								Cv2.Threshold(tmp, tmp, values == MaskValues.Unit ? 0 : 127, 255, ThresholdTypes.Binary);
							area = Cv2.CountNonZero(tmp);
							if (preserveMask) tmp.CopyTo(o.Mask);
						}
					}
				}
				o.Area = (float)area;
				sample.Results[i] = o;
			}
			return true;
		}
	}

	/// <summary>
	/// 模型模块最小骨架：统一从输入 images 取 ModuleImage(Mat) 调用 DlcvCsharpApi.Model。
	/// 为兼容 .NET 4.7.2，仅用到必要 API。
	/// </summary>
	public abstract class BaseModelModule : BaseModule
	{
		protected string _modelPath;
		protected int _modelIndex = -1;
		protected int _deviceId;
		protected int _configuredBatchSize;
		protected Model _model;
		protected JObject _modelInfo;
		protected JArray _maxShape;
		protected int _maxBatchSize = 0;
		internal FixedStretchResizeSpec Stretch = new FixedStretchResizeSpec();
		private bool _hasDownstreamMaskPolicy = false;
		private bool _downstreamNeedsMaskAlways = true;
		private bool _downstreamReachesOutput = true;

		internal void SetDownstreamMaskPolicy(bool needsMaskAlways, bool reachesOutput)
		{
			_hasDownstreamMaskPolicy = true;
			_downstreamNeedsMaskAlways = needsMaskAlways;
			_downstreamReachesOutput = reachesOutput;
		}

		protected bool ShouldPreserveMaskInFlow()
		{
			// 强依赖优先于节点和入口开关。单独执行实例分割节点时，直接按输出节点处理。
			if (_hasDownstreamMaskPolicy && _downstreamNeedsMaskAlways) return true;
			if (!_hasDownstreamMaskPolicy && !(this is InstanceSegModel)) return true;
			if (this is InstanceSegModel instance && !instance.IncludeMask) return false;
			return _downstreamReachesOutput &&
				FlowGraphModel.ReadWithMaskFlag(Context?.Get<JObject>("infer_params", null));
		}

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
			try
			{
				if (Properties != null && Properties.TryGetValue("batch_size", out object bv) && bv != null)
				{
					_configuredBatchSize = Convert.ToInt32(bv);
				}
			}
			catch { _configuredBatchSize = 0; }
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
						// 缺少键表示归档缺失该节点模型；键存在但值为 null 表示由调用方显式排除，回退按 _modelPath 加载外部文件。
						if (sources != null && !sources.TryGetValue(NodeId, out modelSource))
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
				try
				{
					_modelInfo = _model.GetCachedModelInfo() ?? _model.GetModelInfo();
					Stretch = FixedStretchResizeSpec.Parse(_modelInfo);
					bool isPlain = false;
					try { _model.GetDvsModelInfo(); } catch (InvalidOperationException ex) when (ex.Message == "GetDvsModelInfo 仅支持 DVST 或 DVSO 模型") { isPlain = true; } catch { }
					if (!isPlain) Stretch.Channels = 0;
					_maxBatchSize = Stretch.ResolveBatch(_model.GetMaxBatchSize());
				}
				catch { _maxBatchSize = 1; }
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
			if (_configuredBatchSize <= 0) return modelLimit;
			return Math.Max(1, Math.Min(modelLimit, _configuredBatchSize));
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

	internal struct ClsRescalePadSpec
	{
		private static readonly HashSet<string> TailOps = new HashSet<string>(StringComparer.Ordinal)
			{ "Normalize", "NormalizeMean", "ToNHWCHalf", "ImageToTensor", "DefaultFormatBundle", "Collect", "PackInputs" };
		private static readonly char[] AsciiWs = { ' ', '\t', '\r', '\n', '\v', '\f' };
		private int[] lo, hi, min, max;
		private int divisor;
		private double pad;
		internal int MaxBatch => hi != null ? hi[0] : 0;

		internal static string ReadTaskType(JObject info)
		{
			bool hasTask = false; string task = null;
			for (int d = 0; info != null; d++)
			{
				if (d >= 3) return null;
				var tt = info["task_type"];
				if (tt != null && tt.Type != JTokenType.Null) { if (!(tt is JValue tv && tv.Value is string ts)) return null; ts = ts.Trim(AsciiWs); if (hasTask && !string.Equals(task, ts, StringComparison.OrdinalIgnoreCase)) return null; hasTask = true; task = ts; }
				var next = info["model_info"]; if (next == null || next.Type == JTokenType.Null) break; if (!(next is JObject nextObj)) return null; info = nextObj;
			}
			return hasTask ? task : null;
		}

		internal static ClsRescalePadSpec Parse(JObject info)
		{
			int Int(JToken x) => x?.Type == JTokenType.Integer && (double)x >= 0 && (double)x <= int.MaxValue ? (int)x : -1;
			int[] Sizes(JToken x, int n) => x is JArray arr && arr.Count == n ? arr.Select(Int).ToArray() : null;
			bool Valid(int[] a, int[] b) => a != null && b != null && !a.Where((n, k) => n <= 0 || n > b[k]).Any();
			bool Known(JObject o, params string[] ok) => o.Properties().All(pr => Array.IndexOf(ok, pr.Name) >= 0);
			bool CheckPipe(JArray st, out int[] mn, out int[] mx, out int dv, out double pd)
			{
				mn = mx = null; dv = 0; pd = 0;
				string Op(int idx) => ((st[idx] as JObject)?["type"] as JValue)?.Value as string;
				int i = st.Count > 0 && Op(0) == "LoadImageFromFile" ? 1 : 0;
				if (st.Count < i + 2 || Op(i) != "Rescale" || Op(i + 1) != "Padding") return false;
				var r = (JObject)st[i]; var p = (JObject)st[i + 1];
				for (i += 2; i < st.Count; i++) if (!TailOps.Contains(Op(i) ?? "")) return false;
				mn = Sizes(r["min_size"], 2); mx = Sizes(r["max_size"], 2); dv = Int(p["size_divisor"]);
				var sc = r["scale_factor"] ?? new JValue(1); var ip = r["interpolation"] ?? new JValue("bilinear"); var pv = p["pad_value"] ?? new JValue(0);
				if (!Valid(mn, mx) || r["keep_ratio"]?.Type != JTokenType.Boolean || !(bool)r["keep_ratio"] || !Known(r, "type", "min_size", "max_size", "keep_ratio", "scale_factor", "interpolation") ||
					(sc.Type != JTokenType.Float && sc.Type != JTokenType.Integer) || (double)sc != 1.0 || !((ip as JValue)?.Value is string md && (md == "linear" || md == "bilinear")) ||
					(pv.Type != JTokenType.Float && pv.Type != JTokenType.Integer) || !((double)pv >= 0 && (double)pv <= 255) || dv < 1 || !Known(p, "type", "size_divisor", "pad_value")) return false;
				pd = (double)pv; return true;
			}
			bool SameJson(JToken a, JToken b)
			{
				if (a.Type == JTokenType.Integer && b.Type == JTokenType.Integer) return JToken.DeepEquals(a, b);
				if (a.Type == JTokenType.Float && b.Type == JTokenType.Float) return (double)a == (double)b;
				if ((a.Type == JTokenType.Integer || a.Type == JTokenType.Float) && (b.Type == JTokenType.Integer || b.Type == JTokenType.Float))
				{
					var iv = a.Type == JTokenType.Integer ? a : b; double f = (double)(a.Type == JTokenType.Float ? a : b);
					if (double.IsNaN(f) || double.IsInfinity(f) || Math.Truncate(f) != f) return false;
					if (f >= -9223372036854775808.0 && f < 9223372036854775808.0) return JToken.DeepEquals(iv, new JValue((long)f));
					return f >= 0.0 && f < 18446744073709551616.0 && JToken.DeepEquals(iv, new JValue((ulong)f));
				}
				if (a.Type != b.Type) return false;
				if (a is JArray aa && b is JArray ba) return aa.Count == ba.Count && Enumerable.Range(0, aa.Count).All(k => SameJson(aa[k], ba[k]));
				if (a is JObject ao && b is JObject bo) return ao.Count == bo.Count && ao.Properties().All(pr => bo[pr.Name] != null && SameJson(pr.Value, bo[pr.Name]));
				return JToken.DeepEquals(a, b);
			}
			string task = ReadTaskType(info);
			if (task != "分类" && !string.Equals(task, "cls", StringComparison.OrdinalIgnoreCase)) return default;
			JArray steps = null; JObject shape = null; int[] lo = null, hi = null, min = null, max = null; int div = 0; double pad = 0;
			for (int d = 0; info != null; d++)
			{
				if (d >= 3) return default;
				var pt = info["pipeline"]; var sh = info["input_shapes"];
				if (pt != null && pt.Type != JTokenType.Null) { if (!(pt is JArray st) || !CheckPipe(st, out min, out max, out div, out pad) || (steps != null && !SameJson(steps, st))) return default; steps = st; }
				if (sh != null && sh.Type != JTokenType.Null)
				{
					var cand = !(sh is JObject o) ? null : (o["min_shape"] != null || o["max_shape"] != null ? o : (o.Count == 1 ? o.Properties().First().Value as JObject : null));
					if (cand == null || !Known(cand, "min_shape", "max_shape", "opt_shape")) return default;
					var clo = Sizes(cand["min_shape"], 4); var chi = Sizes(cand["max_shape"], 4); var copt = cand["opt_shape"] != null ? Sizes(cand["opt_shape"], 4) : null;
					if (!Valid(clo, chi) || clo[0] != 1 || chi[0] <= 1 || clo[1] != chi[1] || (clo[1] != 1 && clo[1] != 3) || chi[2] < 8 || chi[2] > 65536 || chi[3] < 8 || chi[3] > 65536 || (cand["opt_shape"] != null && (!Valid(clo, copt) || !Valid(copt, chi)))) return default;
					if (shape != null && !JToken.DeepEquals(shape, cand)) return default;
					shape = cand; lo = clo; hi = chi;
				}
				var next = info["model_info"]; if (next == null || next.Type == JTokenType.Null) break; if (!(next is JObject nextObj)) return default; info = nextObj;
			}
			return steps != null && shape != null ? new ClsRescalePadSpec { lo = lo, hi = hi, min = min, max = max, divisor = div, pad = pad } : default;
		}

		internal int ChunkLimit(int batch, long bytes) => bytes > 0 ? Math.Max(1, (int)Math.Min(batch, 268435456L / bytes)) : batch;
		internal bool TryPlan(Mat src, out int nw, out int nh, out int pw, out int ph, out long bytes)
		{
			nw = nh = pw = ph = 0; bytes = 0;
			int w = src.Width, h = src.Height, ch = Math.Max(1, src.Channels());
			if (lo == null || src.Depth() != MatType.CV_8U || (ch != lo[1] && ch != 1) || w <= 0 || h <= 0 || w > 16777216 || h > 16777216) return false;
			long Rd(float x) => (long)Math.Round(x, MidpointRounding.AwayFromZero);
			long rw = Math.Max(min[0], Math.Min(max[0], (long)w)), rh = Math.Max(min[1], Math.Min(max[1], (long)h));
			float sc = Math.Min((float)rw / w, (float)rh / h); rw = Rd(w * sc); rh = Rd(h * sc);
			if (rw < min[0]) { rw = min[0]; rh = Rd(h * rw / (float)w); } if (rh < min[1]) { rh = min[1]; rw = Rd(w * rh / (float)h); }
			if (rw > max[0]) { rw = max[0]; rh = Rd(h * rw / (float)w); } if (rh > max[1]) { rh = max[1]; rw = Rd(w * rh / (float)h); }
			long ow = (rw + divisor - 1) / divisor * divisor, oh = (rh + divisor - 1) / divisor * divisor, maxCh = Math.Max(ch, lo[1]);
			if (rw < 1 || rh < 1 || ow > 16777216 || oh > 16777216 || ow * oh > 268435456L / maxCh || ow < Math.Max(lo[3], min[0]) || oh < Math.Max(lo[2], min[1]) || ow > Math.Min(hi[3], max[0]) || oh > Math.Min(hi[2], max[1])) return false;
			nw = (int)rw; nh = (int)rh; pw = (int)ow; ph = (int)oh; bytes = ow * oh * maxCh; return true;
		}
		internal Mat Apply(Mat src, List<Mat> owned)
		{
			if (!TryPlan(src, out int nw, out int nh, out int pw, out int ph, out _) || (nw == src.Width && nh == src.Height && nw == pw && nh == ph)) return src;
			var dst = new Mat(ph, pw, src.Type());
			try
			{
				using (var body = dst.SubMat(0, nh, 0, nw))
				{
					if (nw != src.Width || nh != src.Height) Cv2.Resize(src, body, new Size(nw, nh), 0, 0, InterpolationFlags.Linear);
					else src.CopyTo(body);
				}
				if (pw > nw) using (var r = dst.SubMat(0, nh, nw, pw)) r.SetTo(Scalar.All(pad));
				if (ph > nh) using (var b = dst.SubMat(nh, ph, 0, pw)) b.SetTo(Scalar.All(pad));
				owned.Add(dst); var outMat = dst; dst = null; return outMat;
			}
			finally { dst?.Dispose(); }
		}
	}

	/// <summary>
	/// model/det：检测/旋转框检测/实例分割等均可通过参数配置；此处最小实现做直通调用。
	/// </summary>
	public class DetModel : BaseModelModule
	{
		private readonly JObject _baseInferParams;
		private JObject _cachedInferParams;
		private int _cachedInferParamsBatch = -1;
		private volatile bool forceInferMask;
		private readonly object _inferParamsCacheLock = new object();

		static DetModel()
		{
			ModuleRegistry.Register("model/det", typeof(DetModel));
		}

		public DetModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
			_baseInferParams = BuildInferParams();
		}

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			var images = imageList ?? new List<ModuleImage>();
			var outImages = new List<ModuleImage>();
			var outResults = new JArray();
			if (images.Count == 0)
			{
				return new ModuleIO(outImages, outResults);
			}
			LoadModel();

			// 回退只改变底层请求。即使旧模型必须借掩膜恢复边界框，仍按原计划决定是否输出掩膜。
			int effectiveBatch = ResolveEffectiveBatchLimit();
			bool preserveMask = ShouldPreserveMaskInFlow();
			bool inferWithMask = preserveMask || forceInferMask || !CanOmitInferMask();
			bool allValid = images.Count >= 2;
			for (int i = 0; allValid && i < images.Count; i++) allValid = Unwrap(images[i]).Item2 is Mat vm && !vm.Empty();
			var spec = this is ClsModel && effectiveBatch > 1 && allValid ? ClsRescalePadSpec.Parse(SafeModelInfo()) : default;
			if (spec.MaxBatch > 0) effectiveBatch = Math.Min(effectiveBatch, spec.MaxBatch);
			JObject p = GetInferParams(effectiveBatch, inferWithMask);
			bool allowStretch = effectiveBatch > 1 && !(this is SemanticSegModel) && !(this is ClsModel) && !(this is OCRModel) &&
				!(p["return_polygon"]?.Type == JTokenType.Boolean && p["return_polygon"].Value<bool>());
			var activeStretch = allowStretch ? Stretch : FixedStretchResizeSpec.Disabled;
			if (this is InstanceSegModel && activeStretch.IsValid) activeStretch.AllowRotated = false;
			var rgbInputs = new List<Mat>();
			var wraps = new List<ModuleImage>();
			var sourceIndices = new List<int>();
			var buckets = new Dictionary<string, List<int>>();
			var bucketAreas = new Dictionary<string, long>();
			var bucketBytes = new Dictionary<string, long>();
			var sampleByLocal = new List<Utils.CSharpSampleResult>();
			var restored = activeStretch.IsValid && preserveMask && Context?.Masks != null ? new bool[images.Count] : null;
			int inferCallCount = 0;
			int maxActualBatch = 0;

			try
			{
				// 1) 收集可用输入并仅按目标 shape 分桶，零临时矩阵预分配。
				for (int i = 0; i < images.Count; i++)
				{
					var tup = Unwrap(images[i]);
					var wrap = tup.Item1;
					var mat = tup.Item2;
					if (mat == null || mat.Empty()) continue;

					long bytes = 0;
					string key;
					long area;
					if (activeStretch.IsValid)
					{
						key = activeStretch.BucketKey(mat);
						area = (long)mat.Height * mat.Width;
					}
					else
					{
						bool planned = spec.TryPlan(mat, out _, out _, out int pw, out int ph, out bytes);
						int h = planned ? ph : Math.Max(0, mat.Height);
						int w = planned ? pw : Math.Max(0, mat.Width);
						int c = Math.Max(1, mat.Channels());
						key = h.ToString() + "x" + w.ToString() + "x" + c.ToString();
						area = (long)h * w;
					}
					int localIdx = rgbInputs.Count;
					rgbInputs.Add(mat);
					wraps.Add(wrap);
					sourceIndices.Add(i);

					if (!buckets.ContainsKey(key))
					{
						buckets[key] = new List<int>();
						bucketAreas[key] = area;
						bucketBytes[key] = 0;
					}
					if (bytes > bucketBytes[key]) bucketBytes[key] = bytes;
					buckets[key].Add(localIdx);
				}

				for (int i = 0; i < rgbInputs.Count; i++)
				{
					sampleByLocal.Add(new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>()));
				}

				// 2) 按桶面积从大到小执行 batch，按实际批次生成并立即释放预缩放临时图像（峰值 <= min(batch*img, 256 MiB)）。
				var bucketKeys = new List<string>(buckets.Keys);
				bucketKeys.Sort((a, b) => bucketAreas[b].CompareTo(bucketAreas[a]));
				foreach (var key in bucketKeys)
				{
					if (activeStretch.IsValid)
					{
						Utils.CSharpResult lastRes = default; bool hasLastRes = false; JArray rawSamples = null;
						RunBucket(activeStretch, rgbInputs, buckets[key], effectiveBatch, preserveMask, (chunkMats, retry) =>
						{
							inferCallCount++; maxActualBatch = Math.Max(maxActualBatch, chunkMats.Count);
							var args = retry ? (JObject)p.DeepClone() : p;
							if (retry) args["batch_size"] = 1;
							var inferSw = Stopwatch.StartNew();
							var res = _model.InferBatchPreservingOriginalMask(chunkMats, args.Count > 0 ? args : null);
							if (!inferWithMask && NeedsMaskFallback(res.SampleResults))
							{
								if (res.SampleResults != null) foreach (var sr in res.SampleResults) DisposeSampleMasks(sr);
								forceInferMask = true; inferWithMask = true; p = GetInferParams(effectiveBatch, true);
								args = retry ? (JObject)p.DeepClone() : p;
								if (retry) args["batch_size"] = 1;
								inferCallCount++;
								res = _model.InferBatchPreservingOriginalMask(chunkMats, args.Count > 0 ? args : null);
							}
							inferSw.Stop();
							InferTiming.AddDlcvInferMs(inferSw.Elapsed.TotalMilliseconds);
							if (!retry) { lastRes = res; hasLastRes = true; rawSamples = null; }
							return res.SampleResults;
						}, sampleByLocal, k =>
						{
							if (rawSamples == null && hasLastRes)
							{
								string rawJson = lastRes.JsonText;
								if (!string.IsNullOrEmpty(rawJson)) try { rawSamples = JObject.Parse(rawJson)["sample_results"] as JArray; } catch { rawSamples = new JArray(); }
							}
							return rawSamples != null && k < rawSamples.Count && FixedStretchResizeSpec.IsUnsafeRawSample(rawSamples[k] as JObject);
						}, restored);
						continue;
					}
					var localIndices = buckets[key];
					int chunkStep = spec.ChunkLimit(effectiveBatch, bucketBytes[key]);
					for (int start = 0; start < localIndices.Count; start += chunkStep)
					{
						int take = Math.Min(chunkStep, localIndices.Count - start);
						var chunkLocals = localIndices.GetRange(start, take);
						var chunkMats = new List<Mat>(chunkLocals.Count);
						var chunkOwned = new List<Mat>();
						try
						{
							for (int k = 0; k < chunkLocals.Count; k++) chunkMats.Add(spec.Apply(rgbInputs[chunkLocals[k]], chunkOwned));
							inferCallCount += 1;
							maxActualBatch = Math.Max(maxActualBatch, chunkMats.Count);

							var inferSw = Stopwatch.StartNew();
							Utils.CSharpResult res = _model.InferBatchPreservingOriginalMask(chunkMats, p.Count > 0 ? p : null);
							if (!inferWithMask && NeedsMaskFallback(res.SampleResults))
							{
								if (res.SampleResults != null) foreach (var sr in res.SampleResults) DisposeSampleMasks(sr);
								forceInferMask = true; inferWithMask = true; p = GetInferParams(effectiveBatch, true); inferCallCount += 1;
								res = _model.InferBatchPreservingOriginalMask(chunkMats, p.Count > 0 ? p : null);
							}
							inferSw.Stop();
							InferTiming.AddDlcvInferMs(inferSw.Elapsed.TotalMilliseconds);
							var batchSamples = res.SampleResults ?? new List<Utils.CSharpSampleResult>();
							for (int k = 0; k < chunkLocals.Count; k++)
								sampleByLocal[chunkLocals[k]] = k < batchSamples.Count ? batchSamples[k] : new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>());
							for (int k = chunkLocals.Count; k < batchSamples.Count; k++) DisposeSampleMasks(batchSamples[k]);
							for (int k = 0; k < chunkLocals.Count; k++)
							{
								int localIdx = chunkLocals[k];
								// 分类预缩放结果若包含任何框/角度/掩膜/折线/正面积，先释放再以原图单张回退，确保坐标与掩膜不污染存储。
								if (!ReferenceEquals(chunkMats[k], rgbInputs[localIdx]) && HasSpatialOutput(sampleByLocal[localIdx]))
								{
									DisposeSampleMasks(sampleByLocal[localIdx]);
									sampleByLocal[localIdx] = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>());
									var fbSw = Stopwatch.StartNew();
									var fb = _model.InferBatchPreservingOriginalMask(new List<Mat> { rgbInputs[localIdx] }, p.Count > 0 ? p : null);
									fbSw.Stop(); InferTiming.AddDlcvInferMs(fbSw.Elapsed.TotalMilliseconds); inferCallCount += 1;
									if (fb.SampleResults != null) for (int m = 1; m < fb.SampleResults.Count; m++) DisposeSampleMasks(fb.SampleResults[m]);
									if (fb.SampleResults != null && fb.SampleResults.Count > 0) sampleByLocal[localIdx] = fb.SampleResults[0];
								}
							}
						}
						finally { for (int m = 0; m < chunkOwned.Count; m++) try { chunkOwned[m].Dispose(); } catch { } }
					}
				}

				// 3) 按原输入顺序回填结果
				int outIndex = 0;
				for (int localIdx = 0; localIdx < rgbInputs.Count; localIdx++)
				{
					int srcIdx = sourceIndices[localIdx];
					var wrap = wraps[localIdx];
					outImages.Add(images[srcIdx]);
					var entry = MakeLocalResult(
						wrap,
						ConvertToLocalSamplesInternal(sampleByLocal[localIdx], preserveMask, Context?.Masks, restored?[localIdx] == true),
						index: outIndex,
						originIndex: wrap != null ? wrap.OriginalIndex : srcIdx);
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
				for (int i = 0; i < sampleByLocal.Count; i++) DisposeSampleMasks(sampleByLocal[i]);
			}
		}

		internal static void RunBucket(FixedStretchResizeSpec spec, List<Mat> inputs, List<int> indices, int limit, bool preserveMask,
			Func<List<Mat>, bool, List<Utils.CSharpSampleResult>> infer, List<Utils.CSharpSampleResult> output, Func<int, bool> rawUnsafe = null,
			bool[] restored = null)
		{
			void Store(List<int> ids, List<Utils.CSharpSampleResult> samples)
			{
				if (samples == null) return;
				// 重复返回同一列表或矩阵时，在恢复、重试和释放多余样本前分离所有权。
				var seen = new HashSet<object>(ReferenceEqualityComparer<object>.Instance);
				for (int i = 0; i < samples.Count; i++)
				{
					var sample = samples[i];
					var rows = sample.Results;
					if (rows != null)
					{
						if (!seen.Add(rows)) sample.Results = rows = new List<Utils.CSharpObjectResult>(rows);
						for (int j = 0; j < rows.Count; j++)
						{
							var obj = rows[j];
							if (obj.Mask == null || obj.Mask.IsDisposed || seen.Add(obj.Mask)) continue;
							obj.Mask = obj.Mask.Clone();
							rows[j] = obj;
						}
					}
					if (i < ids.Count) output[ids[i]] = sample;
					else DisposeSampleMasks(sample);
				}
			}
			for (int start = 0; start < indices.Count; start += limit)
			{
				var ids = indices.GetRange(start, Math.Min(limit, indices.Count - start));
				var chunk = ids.ConvertAll(i => inputs[i]);
				try
				{
					bool mixed = spec.Prepare(chunk);
					Store(ids, infer(chunk, false));
					if (!mixed) continue;
					// 原始 JSON 解析和重试会访问同一个模型，统一留在调用线程。
					var retry = new bool[ids.Count];
					var pending = new List<int>();
					int masked = 0;
					for (int k = 0; k < ids.Count; k++)
					{
						int id = ids[k];
						if (inputs[id].Size() == spec.Target) continue;
						if (rawUnsafe?.Invoke(k) == true) { retry[k] = true; continue; }
						pending.Add(k);
						if (output[id].Results?.Exists(o => o.WithMask && o.Mask != null) == true) masked++;
					}
					void Restore(int i)
					{
						int k = pending[i], id = ids[k];
						retry[k] = !spec.TryRestoreSample(output[id], inputs[id].Size(), preserveMask);
						if (restored != null) restored[id] = !retry[k] && preserveMask;
					}
					if (masked > 1) FixedStretchResizeSpec.RunParallel(pending.Count, Restore);
					else for (int i = 0; i < pending.Count; i++) Restore(i);
					for (int k = 0; k < ids.Count; k++)
					{
						if (!retry[k]) continue;
						int id = ids[k];
						DisposeSampleMasks(output[id]);
						output[id] = default;
						Store(new List<int> { id }, infer(new List<Mat> { inputs[id] }, true));
					}
				}
				finally
				{
					for (int k = 0; k < chunk.Count; k++)
						if (!ReferenceEquals(chunk[k], inputs[ids[k]])) chunk[k].Dispose();
				}
			}
		}

		internal static void DisposeSampleMasks(Utils.CSharpSampleResult sr)
		{
			if (sr.Results == null) return;
			for (int i = 0; i < sr.Results.Count; i++)
			{
				var m = sr.Results[i].Mask;
				if (m != null && !m.IsDisposed)
				{
					try { m.Dispose(); } catch { }
				}
			}
		}

		internal static JArray ConvertToLocalSamples(Utils.CSharpSampleResult sr)
		{
			return ConvertToLocalSamplesInternal(sr, preserveMask: true);
		}

		internal static JArray ConvertToLocalSamplesInternal(Utils.CSharpSampleResult sr, bool preserveMask, FlowMaskStore store = null, bool restored = false)
		{
			var list = new JArray();
			if (sr.Results == null) return list;
			for (int i = 0; i < sr.Results.Count; i++)
			{
				var obj = sr.Results[i];
				JArray bboxJa = null;
				if (obj.Bbox != null)
				{
					bboxJa = new JArray();
					for (int bi = 0; bi < obj.Bbox.Count; bi++) bboxJa.Add(obj.Bbox[bi]);
				}
				var o = new JObject
				{
					["category_id"] = obj.CategoryId,
					["category_name"] = obj.CategoryName,
					["score"] = obj.Score,
					["area"] = obj.Area,
					["bbox"] = bboxJa,
					["with_bbox"] = obj.WithBbox,
					["with_mask"] = preserveMask && obj.WithMask,
					["with_angle"] = obj.WithAngle,
					["angle"] = obj.Angle
				};
				if (preserveMask && obj.WithMask && obj.Mask != null && !obj.Mask.Empty())
				{
					if (store != null && obj.Mask.Type() == MatType.CV_8UC1)
					{
						int id = restored ? store.AddBinary(obj.Mask) : store.Add(obj.Mask);
						obj.Mask = null;
						sr.Results[i] = obj;
						o["_mask_id"] = id;
					}
					else
					{
						try { o["mask_rle"] = MaskRleUtils.MatToMaskInfo(obj.Mask); }
						catch { }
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

		// 节点资源、图像和批次由流程管理，with_mask 结合下游需求单独设置。
		private static readonly HashSet<string> FlowProperties = new HashSet<string>(StringComparer.Ordinal)
		{
			"model_path", "model_path_original", "model_index", "model_name", "model_buffer_key",
			"model_bytes", "model_data", "device_id", "rpc_mode", "use_affine_img", "frontend_preview",
			"img", "ref_img_path", "image", "results", "node_id", "max_shape", "max_batch_size", "batch_size",
			"with_mask"
		};

		private static readonly HashSet<string> BoxTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
			{ "目标检测", "旋转框检测", "det", "detection", "rotated_bbox", "rotated_det" };
		private JObject SafeModelInfo() { if (_modelInfo != null) return _modelInfo; try { return _modelInfo = _model?.GetCachedModelInfo(); } catch { return null; } }
		private JObject GetInferParams(int batch, bool withMask) { lock (_inferParamsCacheLock) { if (_cachedInferParams == null || _cachedInferParamsBatch != batch || (bool)_cachedInferParams["with_mask"] != withMask) { var b = _baseInferParams != null ? (JObject)_baseInferParams.DeepClone() : new JObject(); b["batch_size"] = batch; b["with_mask"] = withMask; _cachedInferParams = b; _cachedInferParamsBatch = batch; } return _cachedInferParams; } }
		internal static bool HasSpatialOutput(Utils.CSharpSampleResult sr) => sr.Results != null &&
			sr.Results.Any(o => o.WithMask || (o.Mask != null && !o.Mask.Empty()) || o.WithBbox || o.WithAngle || o.Area > 0f || (o.ExtraInfo?["polyline"] is JArray pl && pl.Count > 0));
		internal static bool NeedsMaskFallback(List<Utils.CSharpSampleResult> samples) => samples != null && samples.Any(s => s.Results != null && s.Results.Any(o => o.Area <= 0f || !o.WithBbox || o.Bbox == null || o.Bbox.Count < 4 || o.Bbox[2] <= 0 || o.Bbox[3] <= 0));
		private bool CanOmitInferMask()
		{
			var type = GetType();
			if (type == typeof(InstanceSegModel)) return true;
			return (type == typeof(DetModel) || type == typeof(RotatedBBoxModel)) &&
				ClsRescalePadSpec.ReadTaskType(SafeModelInfo()) is string task && BoxTasks.Contains(task);
		}

		private JObject BuildInferParams()
		{
			var p = new JObject();
			if (Properties != null)
			{
				foreach (var pair in Properties)
				{
					if (pair.Key.StartsWith("_", StringComparison.Ordinal) || FlowProperties.Contains(pair.Key) || pair.Value == null) continue;
					var value = pair.Value is JToken token ? token.DeepClone() : JToken.FromObject(pair.Value);
					if (value.Type != JTokenType.Null) p[pair.Key] = value;
				}
			}
			// 只转换旧流程中允许写成字符串的字段，保留其他字符串（如 "001"）。
			foreach (string key in new[] { "threshold", "iou_threshold", "epsilon" })
			{
				if (p[key]?.Type == JTokenType.String && double.TryParse((string)p[key],
					System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double number))
					p[key] = number;
			}
			if (p["top_k"]?.Type == JTokenType.String && int.TryParse((string)p["top_k"], out int topK)) p["top_k"] = topK;
			if (p["return_polygon"]?.Type == JTokenType.String && bool.TryParse((string)p["return_polygon"], out bool polygon))
				p["return_polygon"] = polygon;
			if (this is ClsModel && p["threshold"] == null) p["threshold"] = 0.0;
			if (this is OCRModel ocr && p["character_mode"] != null) p["character_mode"] = ocr.CharacterMode;
			return p;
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
		internal bool IncludeMask { get; }

		public InstanceSegModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
			IncludeMask = Properties == null || !Properties.TryGetValue("with_mask", out object value) ||
				GraphExecutor.ParseModuleBool(value, true);
		}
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
		private readonly bool _useAffineImg;
		private readonly int _topK;

		static ClsModel()
		{
			ModuleRegistry.Register("model/cls", typeof(ClsModel));
		}
		public ClsModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
			_useAffineImg = ReadBoolProperty("use_affine_img", true);
			_topK = Math.Max(0, ReadInt("top_k", 1));
		}

		public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			var sourceImages = imageList ?? new List<ModuleImage>();
			if (sourceImages.Count == 0)
			{
				return new ModuleIO(new List<ModuleImage>(), CloneResultList(resultList));
			}
			Dictionary<ModuleImage, ModuleImage> sourceByInferImage;
			var inferImages = PrepareInferenceImages(
				sourceImages,
				_useAffineImg,
				out sourceByInferImage);
			var baseIo = base.Process(inferImages, resultList);
			var imagesOut = baseIo != null ? (baseIo.ImageList ?? new List<ModuleImage>()) : new List<ModuleImage>();
			var resultsOut = baseIo != null ? (baseIo.ResultList ?? new JArray()) : new JArray();

			if (sourceByInferImage != null)
			{
				for (int i = 0; i < imagesOut.Count; i++)
				{
					ModuleImage sourceImage;
					if (imagesOut[i] != null && sourceByInferImage.TryGetValue(imagesOut[i], out sourceImage))
					{
						imagesOut[i] = sourceImage;
					}
				}
			}
			int topK = _topK;

			int n = Math.Min(resultsOut.Count, imagesOut.Count);
			for (int i = 0; i < n; i++)
			{
				var entry = resultsOut[i] as JObject;
				if (entry == null) continue;
				var samples = entry["sample_results"] as JArray;
				if (samples == null) continue;
				KeepTopKByScore(samples, topK);

				var imgMat = imagesOut[i] != null ? imagesOut[i].ImageObject : null;
				int iw = imgMat != null ? Math.Max(1, imgMat.Width) : 1;
				int ih = imgMat != null ? Math.Max(1, imgMat.Height) : 1;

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
							double bw = bboxArr[2].Value<double>();
							double bh = bboxArr[3].Value<double>();
							validDims = (bw > 0.0 && bh > 0.0);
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

			if (resultList != null && resultList.Count > 0)
			{
				var clsLookup = LookupResults(resultsOut, imagesOut, allowParent: true);
				var overlaidResults = new JArray();
				foreach (var token in resultList)
				{
					var sourceEntry = token as JObject;
					var overlaidEntry = sourceEntry != null ? (JObject)sourceEntry.DeepClone() : null;
					string categoryName = (overlaidEntry != null && FlowIndex.IsLocalEntry(sourceEntry))
						? clsLookup.Top1Label(sourceEntry, imagesOut)
						: null;
					if (overlaidEntry != null && categoryName != null)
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
				return new ModuleIO(imagesOut, overlaidResults);
			}

			return new ModuleIO(imagesOut, resultsOut);
		}

		private static List<ModuleImage> PrepareInferenceImages(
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
					sourceImage.OriginalIndex,
					imageId: sourceImage.ImageId,
					parentImageId: sourceImage.ParentImageId,
					targetId: sourceImage.TargetId)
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

	public class OCRModel : DetModel
	{
		private readonly bool _useAffineImg;

		internal bool CharacterMode => ReadBoolProperty("character_mode", false);

		static OCRModel()
		{
			ModuleRegistry.Register("model/ocr", typeof(OCRModel));
		}
		public OCRModel(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
			_useAffineImg = ReadBoolProperty("use_affine_img", true);
		}

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var sourceImages = imageList ?? new List<ModuleImage>();
            if (sourceImages.Count == 0)
            {
                return new ModuleIO(new List<ModuleImage>(), CharacterMode ? new JArray() : CloneResultList(resultList));
            }
            var inferImages = sourceImages;
            Dictionary<ModuleImage, ModuleImage> sourceByInferImage = null;
            if (_useAffineImg)
            {
                inferImages = new List<ModuleImage>(sourceImages.Count);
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
                        sourceImage.OriginalIndex,
                        imageId: sourceImage.ImageId,
                        parentImageId: sourceImage.ParentImageId,
                        targetId: sourceImage.TargetId)
                    {
                        AffineImage = sourceImage.AffineImage,
                        UniqueId = sourceImage.UniqueId,
                        SlidingMeta = sourceImage.SlidingMeta != null ? (JObject)sourceImage.SlidingMeta.DeepClone() : null
                    };
                    inferImages.Add(inferImage);
                    sourceByInferImage[inferImage] = sourceImage;
                }
            }

            var baseIo = base.Process(inferImages, resultList);
            var imagesOut = baseIo != null ? (baseIo.ImageList ?? new List<ModuleImage>()) : new List<ModuleImage>();
            var resultsOut = baseIo != null ? (baseIo.ResultList ?? new JArray()) : new JArray();
            bool characterMode = CharacterMode;

            int n = Math.Min(resultsOut.Count, imagesOut.Count);
            for (int i = 0; i < n; i++)
            {
                var entry = resultsOut[i] as JObject;
                if (entry == null) continue;
                var samples = entry["sample_results"] as JArray;
                if (samples == null) continue;

                var source = imagesOut[i];
                if (characterMode && source != null && sourceByInferImage != null &&
                    sourceByInferImage.TryGetValue(source, out var original)) source = original;
                var imgMat = source?.ImageObject;
                int iw = imgMat != null ? Math.Max(1, imgMat.Width) : 1;
                int ih = imgMat != null ? Math.Max(1, imgMat.Height) : 1;

                int index = 0;
                foreach (var s in samples)
                {
                    var so = s as JObject;
                    if (so == null) continue;
                    if (characterMode)
                    {
                        if (so.Value<bool?>("with_bbox") != true)
                            throw new InvalidOperationException("OCR 逐字符输出需要支持 character_mode 的推理库");
                        double width = (double)iw / samples.Count;
                        so["bbox"] = new JArray(index++ * width, 0, width, ih);
                        so["area"] = width * ih;
                        continue;
                    }
                    var bboxArr = so["bbox"] as JArray;
                    bool withBbox = so.Value<bool?>("with_bbox") ?? false;
                    bool validDims = false;
                    if (bboxArr != null && bboxArr.Count >= 4)
                    {
                        try
                        {
                            double bw = bboxArr[2].Value<double>();
                            double bh = bboxArr[3].Value<double>();
                            validDims = (bw > 0.0 && bh > 0.0);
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

            if (sourceByInferImage != null)
            {
                for (int i = 0; i < imagesOut.Count; i++)
                {
                    ModuleImage sourceImage;
                    if (imagesOut[i] != null && sourceByInferImage.TryGetValue(imagesOut[i], out sourceImage))
                    {
                        imagesOut[i] = sourceImage;
                    }
                }
            }

            if (!characterMode && resultList != null && resultList.Count > 0)
            {
                var ocrLookup = LookupResults(resultsOut, imagesOut, allowParent: true);
                var overlaidResults = new JArray();
                foreach (var token in resultList)
                {
                    var sourceEntry = token as JObject;
                    var overlaidEntry = sourceEntry != null ? (JObject)sourceEntry.DeepClone() : null;
                    string ocrText = (overlaidEntry != null && FlowIndex.IsLocalEntry(sourceEntry))
                        ? ocrLookup.Top1Label(sourceEntry, imagesOut)
                        : null;
                    if (overlaidEntry != null && ocrText != null)
                    {
                        var samples = overlaidEntry["sample_results"] as JArray;
                        if (samples != null)
                        {
                            foreach (var sample in samples)
                            {
                                var sampleObject = sample as JObject;
                                if (sampleObject != null) sampleObject["category_name"] = ocrText;
                            }
                        }
                    }
                    overlaidResults.Add(overlaidEntry != null ? (JToken)overlaidEntry : token.DeepClone());
                }
                return new ModuleIO(imagesOut, overlaidResults);
            }

            return new ModuleIO(imagesOut, resultsOut);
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
}




