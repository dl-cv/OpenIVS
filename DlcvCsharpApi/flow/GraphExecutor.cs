using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Newtonsoft.Json.Linq;
using dlcv_infer_csharp;

namespace DlcvModules
{
	internal enum CompiledChannelKind : byte
	{
		Image = 0,
		Result = 1,
		Template = 2
	}

	internal enum CompiledScalarKind : byte
	{
		Bool = 0,
		Int = 1,
		String = 2
	}

	internal struct ChannelInputBinding
	{
		public int InputPairIdx;
		public CompiledChannelKind Kind;
		public int SrcNodeIndex;
		public int SrcOutPairIdx;
		public int SrcOutPairConsumerCount;
		public int SrcOutPairLastConsumer;
		public bool BlockTransfer;
	}

	internal struct ScalarInputBinding
	{
		public int InputPortIdx;
		public string InputName;
		public int SrcNodeIndex;
		public int SrcOutIdx;
	}

	internal struct ScalarOutputBinding
	{
		public int OutputPortIdx;
		public string OutputName;
		public CompiledScalarKind Kind;
	}

	internal sealed class CompiledNodePlan
	{
		public int Index;
		public int NodeId;
		public string Type;
		public string Title;
		public int Order;
		public Dictionary<string, object> BaseProperties;
		public Type ModuleType;
		public bool IsModelNode;
		public bool MultiInputEnabled;
		public string ModelPath;
		public string ModelPathOriginal;
		public string ModelName;
		public int MaxInputPairIdx;
		public ChannelInputBinding[] ChannelInputs;
		public ScalarInputBinding[] ScalarInputs;
		public ScalarOutputBinding[] ScalarOutputs;
		public bool DownstreamNeedsMaskAlways;
		public bool DownstreamReachesOutput;
		public bool DownstreamConsumersNeedMask;
		public bool HasResultOutputConsumer;
	}

	internal sealed class CompiledGraphPlan
	{
		public readonly CompiledNodePlan[] Nodes;

		public CompiledGraphPlan(CompiledNodePlan[] nodes)
		{
			Nodes = nodes ?? Array.Empty<CompiledNodePlan>();
		}
	}

	internal sealed class NodeExecOutput
	{
		public ModuleChannel Main;
		public bool CanTransferResults;
		public readonly List<ModuleChannel> Extra = new List<ModuleChannel>();

		// 计数等模块会把同一个数组同时发布到主输出和附加输出。
		internal bool SharesResults(int pair)
		{
			if (Extra.Count == 0 || pair > Extra.Count) return false;
			var value = (pair == 0 ? Main : Extra[pair - 1])?.ResultList;
			if (value == null) return false;
			if (pair != 0 && ReferenceEquals(Main?.ResultList, value)) return true;
			for (int i = 0; i < Extra.Count; i++)
				if (i + 1 != pair && ReferenceEquals(Extra[i]?.ResultList, value)) return true;
			return false;
		}
	}

	internal sealed class GraphExecutionSession
	{
		public readonly BaseModule[] Modules;
		public readonly NodeExecOutput[] NodeOutputs;
		public readonly Dictionary<int, object>[] NodeScalars;

		public GraphExecutionSession(CompiledGraphPlan plan)
		{
			int count = plan != null && plan.Nodes != null ? plan.Nodes.Length : 0;
			Modules = new BaseModule[count];
			NodeOutputs = new NodeExecOutput[count];
			NodeScalars = new Dictionary<int, object>[count];

			if (plan == null || plan.Nodes == null) return;
			for (int i = 0; i < count; i++)
			{
				var node = plan.Nodes[i];
				NodeOutputs[i] = new NodeExecOutput();
				if (node.ScalarOutputs != null && node.ScalarOutputs.Length > 0)
				{
					NodeScalars[i] = new Dictionary<int, object>(node.ScalarOutputs.Length);
				}
				if (node.ModuleType != null)
				{
					Modules[i] = ModuleRegistry.CreateInstance(
						node.ModuleType,
						node.NodeId,
						node.Title,
						node.BaseProperties,
						null);
				}
			}
		}

		public void Reset()
		{
			for (int i = 0; i < Modules.Length; i++)
			{
				if (Modules[i] != null)
				{
					Modules[i].ResetPerRequestState();
				}
				var outSlot = NodeOutputs[i];
				if (outSlot != null)
				{
					outSlot.Main = null;
					outSlot.CanTransferResults = false;
					outSlot.Extra.Clear();
				}
				if (NodeScalars[i] != null)
				{
					NodeScalars[i].Clear();
				}
			}
		}
	}

	/// <summary>
	/// GraphExecutor：支持按 nodes[*].inputs/outputs 的 link 进行最小路由，
	/// 将多路输入聚合为主对+额外对（ExtraInputsIn），并将模块的 ExtraOutputs 与 outputs[*] 对齐。
	/// </summary>
	public class GraphExecutor
	{
		private static readonly double TimestampToMs = 1000.0 / Stopwatch.Frequency;
		private static int _modulesRegistered = 0;
		private static readonly object _moduleRegisterLock = new object();

		private readonly List<Dictionary<string, object>> _nodes;
		private readonly ExecutionContext _context;
		private readonly CompiledGraphPlan _compiledPlan;
		private GraphExecutionSession _session;
		internal Dictionary<int, Model> LoadedModelsByNode { get; private set; } = new Dictionary<int, Model>();

		internal static void EnsureModulesRegistered()
		{
			if (Volatile.Read(ref _modulesRegistered) != 0) return;
			lock (_moduleRegisterLock)
			{
				if (_modulesRegistered != 0) return;
				try
				{
					var asm = typeof(BaseModule).Assembly;
					foreach (var t in asm.GetTypes())
					{
						if (t != null && t.IsClass && !t.IsAbstract && typeof(BaseModule).IsAssignableFrom(t))
						{
							RuntimeHelpers.RunClassConstructor(t.TypeHandle);
						}
					}
				}
				catch { }
				Volatile.Write(ref _modulesRegistered, 1);
			}
		}

		public GraphExecutor(List<Dictionary<string, object>> nodes, ExecutionContext context = null)
		{
			_nodes = nodes ?? new List<Dictionary<string, object>>();
			_context = context ?? new ExecutionContext();
			_compiledPlan = Compile(_nodes);
		}

		internal static CompiledGraphPlan Compile(List<Dictionary<string, object>> nodes)
		{
			EnsureModulesRegistered();
			var sourceNodes = nodes ?? new List<Dictionary<string, object>>();

			// 按 order 排序（若缺失则回退到 id），加载期只排一次。
			var ordered = new List<Dictionary<string, object>>(sourceNodes);
			ordered.Sort((a, b) =>
			{
				int ao = a != null && a.TryGetValue("order", out object aov) ? SafeToInt(aov, int.MaxValue - 1) : int.MaxValue - 1;
				int bo = b != null && b.TryGetValue("order", out object bov) ? SafeToInt(bov, int.MaxValue - 1) : int.MaxValue - 1;
				if (ao != bo) return ao.CompareTo(bo);
				int aid = a != null && a.TryGetValue("id", out object aidv) ? SafeToInt(aidv, 0) : 0;
				int bid = b != null && b.TryGetValue("id", out object bidv) ? SafeToInt(bidv, 0) : 0;
				return aid.CompareTo(bid);
			});

			int count = ordered.Count;
			var nodeIndexById = new Dictionary<int, int>(count);
			var compiledNodes = new CompiledNodePlan[count];

			// 预构建 linkId -> (srcNodeIndex, srcOutIdx) 与输出对消费计数
			var linkToSource = new Dictionary<int, Tuple<int, int>>();
			var inputPortsPerNode = new List<Dictionary<string, object>>[count];

			for (int i = 0; i < count; i++)
			{
				var node = ordered[i];
				string type = node != null && node.TryGetValue("type", out object tv) && tv != null ? tv.ToString() : null;
				int nodeId = node != null && node.TryGetValue("id", out object iv) ? SafeToInt(iv, i) : i;
				string title = node != null && node.TryGetValue("title", out object tl) && tl != null ? tl.ToString() : null;
				int order = node != null && node.TryGetValue("order", out object ov) ? SafeToInt(ov, int.MaxValue - 1) : int.MaxValue - 1;

				Dictionary<string, object> props = null;
				if (node != null && node.TryGetValue("properties", out object pv) && pv != null)
				{
					props = pv as Dictionary<string, object>;
					if (props == null && pv is JObject jo)
					{
						try { props = jo.ToObject<Dictionary<string, object>>(); } catch { props = null; }
					}
					else if (props != null)
					{
						props = new Dictionary<string, object>(props, StringComparer.OrdinalIgnoreCase);
					}
				}
				if (props == null) props = new Dictionary<string, object>();
				try { NormalizeBboxProperties(props); } catch { }

				string modelPath = null;
				string modelPathOriginal = null;
				string modelName = null;
				try
				{
					if (props.TryGetValue("model_path", out object mp) && mp != null) modelPath = mp.ToString();
					if (props.TryGetValue("model_path_original", out object originalValue) && originalValue != null)
						modelPathOriginal = originalValue.ToString();
					if (props.TryGetValue("model_name", out object nameValue) && nameValue != null)
						modelName = nameValue.ToString();
				}
				catch { }
				if (string.IsNullOrWhiteSpace(modelPathOriginal)) modelPathOriginal = modelPath;
				if (string.IsNullOrWhiteSpace(modelName) && !string.IsNullOrWhiteSpace(modelPathOriginal))
				{
					try { modelName = Path.GetFileName(modelPathOriginal); } catch { }
				}

				var scalarOutputs = new List<ScalarOutputBinding>();
				if (node != null && node.TryGetValue("outputs", out object outv))
				{
					var outPorts = AsListOfDict(outv);
					for (int oi = 0; oi < outPorts.Count; oi++)
					{
						var o = outPorts[oi];
						if (o == null) continue;
						if (o.TryGetValue("links", out object lv) && lv != null)
						{
							if (lv is List<object> lobj)
							{
								foreach (var lidObj in lobj)
								{
									int lid = SafeToInt(lidObj, -1);
									if (lid >= 0 && !linkToSource.ContainsKey(lid))
									{
										linkToSource[lid] = Tuple.Create(i, oi);
									}
								}
							}
							else if (lv is JArray jarr)
							{
								for (int jj = 0; jj < jarr.Count; jj++)
								{
									int lid = SafeToInt(jarr[jj], -1);
									if (lid >= 0 && !linkToSource.ContainsKey(lid))
									{
										linkToSource[lid] = Tuple.Create(i, oi);
									}
								}
							}
						}

						string otype = o.TryGetValue("type", out object otv) && otv != null ? otv.ToString().Trim().ToLowerInvariant() : null;
						if (otype == "bool" || otype == "boolean" || otype == "int" || otype == "integer" || otype == "str" || otype == "string")
						{
							string oname = o.TryGetValue("name", out object nv) && nv != null ? nv.ToString() : null;
							CompiledScalarKind skind = (otype == "bool" || otype == "boolean")
								? CompiledScalarKind.Bool
								: ((otype == "int" || otype == "integer") ? CompiledScalarKind.Int : CompiledScalarKind.String);
							scalarOutputs.Add(new ScalarOutputBinding
							{
								OutputPortIdx = oi,
								OutputName = oname,
								Kind = skind
							});
						}
					}
				}

				if (node != null && node.TryGetValue("inputs", out object inv))
				{
					inputPortsPerNode[i] = AsListOfDict(inv);
				}

				if (!nodeIndexById.ContainsKey(nodeId))
				{
					nodeIndexById[nodeId] = i;
				}

				bool multiInputEnabled = props.TryGetValue("multi_input", out object miv) && miv != null
					&& (miv is bool mb ? mb : string.Equals(miv.ToString(), "true", StringComparison.OrdinalIgnoreCase));

				compiledNodes[i] = new CompiledNodePlan
				{
					Index = i,
					NodeId = nodeId,
					Type = type,
					Title = title,
					Order = order,
					BaseProperties = props,
					ModuleType = ModuleRegistry.Get(type),
					IsModelNode = !string.IsNullOrEmpty(type) && type.StartsWith("model/", StringComparison.OrdinalIgnoreCase),
					MultiInputEnabled = multiInputEnabled,
					ModelPath = modelPath,
					ModelPathOriginal = modelPathOriginal,
					ModelName = modelName,
					MaxInputPairIdx = -1,
					ScalarOutputs = scalarOutputs.ToArray()
				};
			}

			// 统计每个 (srcNodeIndex, srcOutPairIdx) 的下游消费次数，支持单消费者免拷贝共享 ImageList
			var resultConsumers = new Dictionary<long, (int Count, int Last, bool Retained, bool Repeated)>();
			var outPairConsumerCounts = new Dictionary<long, int>();
			for (int i = 0; i < count; i++)
			{
				var inMetaList = inputPortsPerNode[i];
				if (inMetaList == null) continue;
				for (int ii = 0; ii < inMetaList.Count; ii++)
				{
					var inp = inMetaList[ii];
					if (inp == null) continue;
					string dtype = inp.TryGetValue("type", out object tv2) && tv2 != null ? tv2.ToString() : null;
					if (ClassifyPort(dtype) == "scalar") continue;
					int linkId = inp.TryGetValue("link", out object lv) ? SafeToInt(lv, -1) : -1;
					if (linkId < 0 || !linkToSource.TryGetValue(linkId, out Tuple<int, int> src)) continue;
					if (src.Item1 >= i) continue;
					long key = ((long)src.Item1 << 32) | (uint)(src.Item2 / 2);
					if (string.Equals(dtype, "result_chan", StringComparison.OrdinalIgnoreCase))
					{
						compiledNodes[src.Item1].HasResultOutputConsumer = true;
						var node = compiledNodes[i];
						resultConsumers.TryGetValue(key, out var prior);
						bool retained = prior.Retained || GetMaskAccess(node.ModuleType, node.BaseProperties) == MaskAccess.Standard;
						resultConsumers[key] = (prior.Count + 1, i, retained, prior.Count > 0 && prior.Last == i);
					}
					if (!string.Equals(dtype, "image_chan", StringComparison.OrdinalIgnoreCase)) continue;
					outPairConsumerCounts.TryGetValue(key, out int c);
					outPairConsumerCounts[key] = c + 1;
				}
			}

			for (int i = 0; i < count; i++)
			{
				var chList = new List<ChannelInputBinding>();
				var scList = new List<ScalarInputBinding>();
				int maxPairIdx = -1;
				var inMetaList = inputPortsPerNode[i];
				if (inMetaList != null)
				{
					bool singleImageMultiLane = IsSingleImageMultiLaneModel(compiledNodes[i].Type, inMetaList);
					for (int ii = 0; ii < inMetaList.Count; ii++)
					{
						var inp = inMetaList[ii];
						if (inp == null) continue;
						int linkId = inp.TryGetValue("link", out object lv) ? SafeToInt(lv, -1) : -1;
						string dtype = inp.TryGetValue("type", out object tv2) && tv2 != null ? tv2.ToString() : null;
						if (linkId < 0 || !linkToSource.TryGetValue(linkId, out Tuple<int, int> src)) continue;
						if (src.Item1 >= i) continue;

						if (ClassifyPort(dtype) == "scalar")
						{
							string inName = inp.TryGetValue("name", out object nn) && nn != null ? nn.ToString() : null;
							scList.Add(new ScalarInputBinding
							{
								InputPortIdx = ii,
								InputName = inName,
								SrcNodeIndex = src.Item1,
								SrcOutIdx = src.Item2
							});
						}
						else
						{
							int pairIdx = (singleImageMultiLane && string.Equals(dtype, "image_chan", StringComparison.OrdinalIgnoreCase))
								? ii
								: (ii / 2);
							int srcOutPairIdx = src.Item2 / 2;
							if (string.Equals(dtype, "image_chan", StringComparison.OrdinalIgnoreCase))
							{
								long key = ((long)src.Item1 << 32) | (uint)srcOutPairIdx;
								outPairConsumerCounts.TryGetValue(key, out int consumerCount);
								chList.Add(new ChannelInputBinding
								{
									InputPairIdx = pairIdx,
									Kind = CompiledChannelKind.Image,
									SrcNodeIndex = src.Item1,
									SrcOutPairIdx = srcOutPairIdx,
									SrcOutPairConsumerCount = consumerCount
								});
								if (pairIdx > maxPairIdx) maxPairIdx = pairIdx;
							}
							else if (string.Equals(dtype, "result_chan", StringComparison.OrdinalIgnoreCase))
							{
								var readers = resultConsumers[((long)src.Item1 << 32) | (uint)srcOutPairIdx];
								chList.Add(new ChannelInputBinding
								{
									InputPairIdx = pairIdx,
									Kind = CompiledChannelKind.Result,
									SrcNodeIndex = src.Item1,
									SrcOutPairIdx = srcOutPairIdx,
									SrcOutPairConsumerCount = readers.Count,
									SrcOutPairLastConsumer = readers.Last,
									BlockTransfer = readers.Retained || readers.Repeated
								});
								if (pairIdx > maxPairIdx) maxPairIdx = pairIdx;
							}
							else if (string.Equals(dtype, "template_chan", StringComparison.OrdinalIgnoreCase)
								|| string.Equals(dtype, "template", StringComparison.OrdinalIgnoreCase))
							{
								chList.Add(new ChannelInputBinding
								{
									InputPairIdx = pairIdx,
									Kind = CompiledChannelKind.Template,
									SrcNodeIndex = src.Item1,
									SrcOutPairIdx = srcOutPairIdx,
									SrcOutPairConsumerCount = 1
								});
								if (pairIdx > maxPairIdx) maxPairIdx = pairIdx;
							}
						}
					}
				}

				compiledNodes[i].MaxInputPairIdx = maxPairIdx;
				compiledNodes[i].ChannelInputs = chList.ToArray();
				compiledNodes[i].ScalarInputs = scList.ToArray();
			}

			ComputeDownstreamMaskRequirements(compiledNodes);

			return new CompiledGraphPlan(compiledNodes);
		}

		private enum MaskAccess { Standard, Native, Output, PassThrough }

		private static readonly HashSet<Type> MaskPassThrough = new HashSet<Type>
		{
			typeof(SaveImage), typeof(Preview), typeof(MergeResults), typeof(BBoxIoUDedup),
			typeof(ImageAngle), typeof(CrossModelLabelMerge),
			typeof(TextReplacement), typeof(ResultFilter), typeof(MultiCategoryFilter), typeof(PadPostProcess),
			typeof(CountResults), typeof(CategoryBlock), typeof(CategoryCountCheck), typeof(DefectCheck), typeof(OffsetDistance), typeof(RegionCategoryCheck),
			typeof(SequenceCheck), typeof(SlidingWindow), typeof(InputImage), typeof(DetModel), typeof(RotatedBBoxModel),
			typeof(InstanceSegModel), typeof(SemanticSegModel), typeof(ClsModel), typeof(OCRModel)
		};

		// 只信任精确的内置实现。相同注册名的替代类和派生类都需要标准掩膜。
		private static MaskAccess GetMaskAccess(Type type, Dictionary<string, object> props)
		{
			if (type == typeof(ReturnJson)) return MaskAccess.Output;
			if (type == typeof(ContourSmooth) || type == typeof(MaskToRBox) || type == typeof(SlidingMergeResults) || type == typeof(ForegroundBackgroundStatistics)) return MaskAccess.Native;
			if (MaskPassThrough.Contains(type)) return MaskAccess.PassThrough;
			if (type == typeof(ImageGeneration) && !ParseModuleBoolProperty(props, "mask_mode", false))
				return MaskAccess.PassThrough;
			if (type == typeof(ResultFilterAdvanced) && !ParseModuleBoolProperty(props, "enable_mask_area", false))
				return MaskAccess.PassThrough;
			return MaskAccess.Standard;
		}

		private static bool ParseModuleBoolProperty(Dictionary<string, object> props, string key, bool defaultValue)
		{
			return props != null && props.TryGetValue(key, out object value)
				? ParseModuleBool(value, defaultValue) : defaultValue;
		}

		internal static bool ParseModuleBool(object v, bool defaultValue)
		{
			if (v == null || v == DBNull.Value)
			{
				return defaultValue;
			}
			if (v is bool b) return b;
			if (v is JValue jv)
			{
				if (jv.Type == JTokenType.Null) return defaultValue;
				try { return Convert.ToBoolean(jv.Value); } catch { }
			}
			try
			{
				return Convert.ToBoolean(v);
			}
			catch
			{
				string s = (v.ToString() ?? string.Empty).Trim().ToLowerInvariant();
				if (s == "1" || s == "true" || s == "yes" || s == "y" || s == "on") return true;
				if (s == "0" || s == "false" || s == "no" || s == "n" || s == "off") return false;
				// 非空且无法解析时按保守策略返回 true，避免静态分析漏判下游掩膜需求
				return !string.IsNullOrEmpty(s) || defaultValue;
			}
		}

		private static bool IsPureDetectionModel(string type)
		{
			if (string.IsNullOrWhiteSpace(type)) return false;
			string t = type.Trim().ToLowerInvariant();
			return t == "model/det" || t == "model/rotated_bbox" || t == "model/instance_seg" || t == "model/semantic_seg";
		}

		private static bool HasResultInputBinding(ChannelInputBinding[] chInputs)
		{
			if (chInputs == null || chInputs.Length == 0) return false;
			for (int i = 0; i < chInputs.Length; i++)
			{
				if (chInputs[i].Kind == CompiledChannelKind.Result) return true;
			}
			return false;
		}

		private static void ComputeDownstreamMaskRequirements(CompiledNodePlan[] nodes)
		{
			if (nodes == null || nodes.Length == 0) return;
			int n = nodes.Length;
			var reqAlways = new bool[n];
			var reachesOut = new bool[n];

			for (int i = n - 1; i >= 0; i--)
			{
				nodes[i].DownstreamConsumersNeedMask = reqAlways[i] || reachesOut[i];
				var access = GetMaskAccess(nodes[i].ModuleType, nodes[i].BaseProperties);
				bool selfAlways = reqAlways[i] || access == MaskAccess.Native || access == MaskAccess.Standard;
				bool selfOut = reachesOut[i] || access == MaskAccess.Output;
				nodes[i].DownstreamNeedsMaskAlways = selfAlways;
				nodes[i].DownstreamReachesOutput = selfOut;

				var chInputs = nodes[i].ChannelInputs;
				if ((!selfAlways && !selfOut) || (IsPureDetectionModel(nodes[i].Type) && !HasResultInputBinding(chInputs)))
				{
					continue;
				}

				if (chInputs == null) continue;
				for (int ci = 0; ci < chInputs.Length; ci++)
				{
					ref readonly var binding = ref chInputs[ci];
					if (binding.Kind != CompiledChannelKind.Result) continue;
					int src = binding.SrcNodeIndex;
					if (src >= 0 && src < i)
					{
						if (selfAlways) reqAlways[src] = true;
						if (selfOut) reachesOut[src] = true;
					}
				}
			}
		}

		public Dictionary<int, Dictionary<string, object>> Run()
		{
			if (_session == null)
			{
				_session = new GraphExecutionSession(_compiledPlan);
			}
			try
			{
				return RunCompiled(_compiledPlan, _session, _context, buildPublicOutputs: true);
			}
			finally
			{
				_session.Reset();
			}
		}

		internal static Dictionary<int, Dictionary<string, object>> RunCompiled(
			CompiledGraphPlan plan,
			GraphExecutionSession session,
			ExecutionContext context,
			bool buildPublicOutputs,
			FlowMaskStore outputMasks = null)
		{
			// 公开执行会保留所有中间通道，直接沿用标准掩膜格式。
			context = context ?? new ExecutionContext();
			using (var store = buildPublicOutputs || outputMasks != null ? null : new FlowMaskStore())
			{
				context.Masks = buildPublicOutputs ? null : outputMasks ?? store;
				context.KeepNativeOutputMasks = !buildPublicOutputs && outputMasks != null;
				context.DetachPublishedMasks = true;
				try { return RunNodes(plan, session, context, buildPublicOutputs); }
				finally
				{
					context.Masks = null;
					context.KeepNativeOutputMasks = false;
					context.OwnsResults = false;
					context.OwnedInputs = null;
					context.DetachPublishedMasks = false;
				}
			}
		}

		private static Dictionary<int, Dictionary<string, object>> RunNodes(
			CompiledGraphPlan plan, GraphExecutionSession session, ExecutionContext context, bool buildPublicOutputs)
		{
			if (plan == null) throw new ArgumentNullException(nameof(plan));
			if (session == null) throw new ArgumentNullException(nameof(session));

			long setupStart = Stopwatch.GetTimestamp();
			var outputs = buildPublicOutputs ? new Dictionary<int, Dictionary<string, object>>(plan.Nodes.Length) : null;
			var flowRelations = FlowIndex.GetFlowRelations(context);
			InferTiming.AddFlowNodeMs(-1, "graph/setup", "compiled_plan", (Stopwatch.GetTimestamp() - setupStart) * TimestampToMs);

			var nodes = plan.Nodes;
			for (int i = 0; i < nodes.Length; i++)
			{
				var node = nodes[i];
				var module = session.Modules[i];
				if (module == null) continue;

				long nodeSetupStart = Stopwatch.GetTimestamp();
				module.BindExecutionContext(context);
				if (module is SlidingMergeResults slidingMerge && module.GetType() == typeof(SlidingMergeResults))
					slidingMerge.SetDownstreamNeedsMask(buildPublicOutputs || node.DownstreamConsumersNeedMask);
				if (module is ImageGeneration imgGen && module.GetType() == typeof(ImageGeneration))
					imgGen.SetResultOutputConsumed(buildPublicOutputs || node.HasResultOutputConsumer);
				if (module is BaseModelModule modelModule)
				{
					if (buildPublicOutputs && !(modelModule is InstanceSegModel))
					{
						modelModule.SetDownstreamMaskPolicy(true, true);
					}
					else
					{
						modelModule.SetDownstreamMaskPolicy(node.DownstreamNeedsMaskAlways, node.DownstreamReachesOutput);
					}
				}

				// 聚合并注入当前节点输入（主对 + 额外对）
				List<ModuleImage> mainImages = null;
				JArray mainResults = null;
				List<SimpleTemplate> mainTemplates = null;
				ModuleChannel[] extraPairs = null;

				if (node.MaxInputPairIdx > 0)
				{
					extraPairs = new ModuleChannel[node.MaxInputPairIdx];
				}

				var chInputs = node.ChannelInputs;
				var owned = extraPairs == null ? null : new bool[extraPairs.Length + 1];
				context.OwnedInputs = owned;
				context.OwnsResults = !buildPublicOutputs;
				foreach (var binding in chInputs)
				{
					if (binding.Kind != CompiledChannelKind.Result) continue;
					var srcOut = session.NodeOutputs[binding.SrcNodeIndex];
					bool transfer = !buildPublicOutputs && !binding.BlockTransfer && binding.SrcOutPairLastConsumer == i &&
						srcOut.CanTransferResults && !srcOut.SharesResults(binding.SrcOutPairIdx);
					context.OwnsResults &= transfer;
					if (owned != null) owned[binding.InputPairIdx] = transfer;
				}

				bool materialize = GetMaskAccess(module.GetType(), node.BaseProperties) == MaskAccess.Standard;
				// 只读共享输入。透传的 ReturnJson 另在发布时禁止所有权转移。
				// 有下游的 ReturnJson 透传输入，与兄弟分支共享时沿用拷贝隔离。
				bool sharedOutput = module.GetType() == typeof(ReturnJson) && !node.HasResultOutputConsumer &&
					!buildPublicOutputs && !context.OwnsResults;
				bool readsShared = !materialize && (module is BBoxIoUDedup || module is MaskToRBox ||
					module is MergeResults || module is PadPostProcess || module is TextReplacement ||
					module is ResultFilter || module is MultiCategoryFilter || module is SlidingMergeResults ||
					module is ForegroundBackgroundStatistics || module.GetType() == typeof(ContourSmooth) ||
					sharedOutput || (module.GetType() == typeof(ImageGeneration) && !node.HasResultOutputConsumer));
				JArray ReadResults(JArray input)
				{
					if (input == null) return new JArray();
					// 隔离共享通道，包括后续可能原样透传此数组的模块。
					var value = context.OwnsResults || readsShared ? input : (JArray)input.DeepClone();
					if (materialize) FlowMaskStore.Normalize(value, context.Masks);
					return value;
				}
				for (int ci = 0; ci < chInputs.Length; ci++)
				{
					ref readonly var binding = ref chInputs[ci];
					var srcOut = session.NodeOutputs[binding.SrcNodeIndex];
					if (srcOut == null) continue;

					ModuleChannel picked = null;
					if (binding.SrcOutPairIdx == 0)
					{
						picked = srcOut.Main;
					}
					else
					{
						int ei = binding.SrcOutPairIdx - 1;
						if (ei >= 0 && ei < srcOut.Extra.Count)
						{
							picked = srcOut.Extra[ei];
						}
					}
					if (picked == null) continue;

					if (binding.InputPairIdx == 0)
					{
						if (binding.Kind == CompiledChannelKind.Image)
						{
							var imgs = picked.ImageList ?? new List<ModuleImage>();
							mainImages = binding.SrcOutPairConsumerCount <= 1 ? imgs : new List<ModuleImage>(imgs);
						}
						else if (binding.Kind == CompiledChannelKind.Result)
						{
							mainResults = ReadResults(picked.ResultList);
						}
						else
						{
							mainTemplates = new List<SimpleTemplate>(picked.TemplateList ?? new List<SimpleTemplate>());
						}
					}
					else if (extraPairs != null)
					{
						int slot = binding.InputPairIdx - 1;
						var cur = extraPairs[slot];
						var curImgs = cur != null ? cur.ImageList : null;
						var curRes = cur != null ? cur.ResultList : null;
						var curTpl = cur != null ? cur.TemplateList : null;

						if (binding.Kind == CompiledChannelKind.Image)
						{
							var imgs = picked.ImageList ?? new List<ModuleImage>();
							curImgs = binding.SrcOutPairConsumerCount <= 1 ? imgs : new List<ModuleImage>(imgs);
						}
						else if (binding.Kind == CompiledChannelKind.Result)
						{
							curRes = ReadResults(picked.ResultList);
						}
						else
						{
							curTpl = new List<SimpleTemplate>(picked.TemplateList ?? new List<SimpleTemplate>());
						}
						extraPairs[slot] = new ModuleChannel(curImgs ?? new List<ModuleImage>(), curRes ?? new JArray(), curTpl);
					}
				}

				if (mainImages == null) mainImages = new List<ModuleImage>();
				if (mainResults == null) mainResults = new JArray();
				if (mainTemplates == null) mainTemplates = new List<SimpleTemplate>();
				flowRelations.RegisterImages(mainImages);
				if (extraPairs != null)
				{
					for (int ei = 0; ei < extraPairs.Length; ei++)
					{
						if (extraPairs[ei] != null)
						{
							flowRelations.RegisterImages(extraPairs[ei].ImageList);
						}
					}
				}

				bool runMultiLaneModel = node.IsModelNode && (node.MultiInputEnabled || node.MaxInputPairIdx > 0);
				module.ExtraInputsIn.Clear();
				if (!runMultiLaneModel && extraPairs != null)
				{
					for (int ei = 0; ei < extraPairs.Length; ei++)
					{
						if (extraPairs[ei] != null)
						{
							owned[module.ExtraInputsIn.Count + 1] = owned[ei + 1];
							module.ExtraInputsIn.Add(extraPairs[ei]);
						}
					}
				}
				module.MainTemplateList = mainTemplates;

				// 标量输入注入
				var scInputs = node.ScalarInputs;
				if (scInputs != null && scInputs.Length > 0)
				{
					for (int si = 0; si < scInputs.Length; si++)
					{
						ref readonly var sb = ref scInputs[si];
						var srcScalars = session.NodeScalars[sb.SrcNodeIndex];
						if (srcScalars != null && srcScalars.TryGetValue(sb.SrcOutIdx, out object val))
						{
							module.ScalarInputsByIndex[sb.InputPortIdx] = val;
							if (!string.IsNullOrEmpty(sb.InputName))
							{
								module.ScalarInputsByName[sb.InputName] = val;
							}
						}
					}
				}

				InferTiming.AddFlowNodeMs(
					node.NodeId,
					"graph/setup",
					node.Title ?? node.Type,
					(Stopwatch.GetTimestamp() - nodeSetupStart) * TimestampToMs);

				// 执行当前节点
				ModuleIO io = null;
				List<ModuleChannel> extraLanes = null;
				long nodeStart = Stopwatch.GetTimestamp();
				// 派生模块调用基类时也只能生成标准掩膜。
				var store = context.Masks;
				if (materialize) context.Masks = null;
				try
				{
					if (runMultiLaneModel)
					{
						int laneEnd = Math.Max(Math.Max(node.MaxInputPairIdx, 0), node.MultiInputEnabled ? 1 : 0);
						extraLanes = new List<ModuleChannel>(laneEnd);
						for (int lane = 0; lane <= laneEnd; lane++)
						{
							List<ModuleImage> laneImgs;
							JArray laneRes;
							List<SimpleTemplate> laneTpls;
							if (lane == 0)
							{
								laneImgs = mainImages;
								laneRes = mainResults;
								laneTpls = mainTemplates;
							}
							else
							{
								var laneCh = (extraPairs != null && (lane - 1) < extraPairs.Length) ? extraPairs[lane - 1] : null;
								laneImgs = laneCh?.ImageList ?? new List<ModuleImage>();
								laneRes = laneCh?.ResultList ?? new JArray();
								laneTpls = laneCh?.TemplateList ?? new List<SimpleTemplate>();
							}
							module.MainTemplateList = laneTpls;
							ModuleIO laneIo = laneImgs.Count > 0
								? module.Process(laneImgs, laneRes)
								: new ModuleIO(laneImgs, laneRes, laneTpls);
							if (lane == 0) io = laneIo;
							else extraLanes.Add(new ModuleChannel(laneIo.ImageList, laneIo.ResultList, laneIo.TemplateList));
						}
					}
					else
					{
						io = module.Process(mainImages, mainResults);
					}
				}
				finally
				{
					context.Masks = store;
					context.OwnedInputs = null;
					InferTiming.AddFlowNodeMs(
						node.NodeId,
						node.Type,
						node.Title,
						(Stopwatch.GetTimestamp() - nodeStart) * TimestampToMs);
				}

				long publishStart = Stopwatch.GetTimestamp();
				var nodeOut = session.NodeOutputs[i];
				// 白名单外的生产者可能在图外保留主通道或附加通道的结果引用。
				nodeOut.CanTransferResults = !materialize && !buildPublicOutputs && !sharedOutput;
				var publishedMainResults = materialize && io.ResultList != null ? (JArray)io.ResultList.DeepClone() : io.ResultList;
				nodeOut.Main = new ModuleChannel(io.ImageList, publishedMainResults, io.TemplateList);
				nodeOut.Extra.Clear();
				if (runMultiLaneModel)
				{
					if (extraLanes != null && extraLanes.Count > 0)
					{
						nodeOut.Extra.AddRange(extraLanes);
					}
				}
				else if (module.ExtraOutputs != null && module.ExtraOutputs.Count > 0)
				{
					nodeOut.Extra.AddRange(module.ExtraOutputs);
				}

				// 扩展模块返回的编号不可信，不能用于读取本次请求的掩膜；先复制再清理，避免修改扩展模块保留的原始对象。
				if (materialize || buildPublicOutputs) FlowMaskStore.Normalize(nodeOut.Main.ResultList);
				if (!sharedOutput)
					flowRelations.StampChannelOutputs(nodeOut.Main.ImageList, nodeOut.Main.ResultList, syncIndex: false);
				for (int ei = 0; ei < nodeOut.Extra.Count; ei++)
				{
					var extraCh = nodeOut.Extra[ei];
					if (extraCh != null)
					{
						if (materialize && extraCh.ResultList != null)
						{
							extraCh = new ModuleChannel(extraCh.ImageList, (JArray)extraCh.ResultList.DeepClone(), extraCh.TemplateList);
							nodeOut.Extra[ei] = extraCh;
						}
						if (materialize || buildPublicOutputs) FlowMaskStore.Normalize(extraCh.ResultList);
						flowRelations.StampChannelOutputs(extraCh.ImageList, extraCh.ResultList, syncIndex: false);
					}
				}

				Dictionary<int, object> scalarsByIdx = null;
				var scOutputs = node.ScalarOutputs;
				if (scOutputs != null && scOutputs.Length > 0)
				{
					scalarsByIdx = session.NodeScalars[i];
					scalarsByIdx.Clear();
					var scalarMap = module.ScalarOutputsByName;
					for (int oi = 0; oi < scOutputs.Length; oi++)
					{
						ref readonly var so = ref scOutputs[oi];
						object val = null;
						if (scalarMap != null)
						{
							if (!string.IsNullOrEmpty(so.OutputName) && scalarMap.TryGetValue(so.OutputName, out object v1)) val = v1;
							else if (scalarMap.TryGetValue(so.OutputPortIdx.ToString(), out object v2)) val = v2;
						}
						if (so.Kind == CompiledScalarKind.Bool)
						{
							try { val = val is bool b ? b : (val != null ? Convert.ToBoolean(val) : false); }
							catch { val = false; }
						}
						else if (so.Kind == CompiledScalarKind.Int)
						{
							try { val = Convert.ToInt32(val); } catch { val = 0; }
						}
						else
						{
							val = val == null ? "" : val.ToString();
						}
						scalarsByIdx[so.OutputPortIdx] = val;
					}
				}

				if (buildPublicOutputs)
				{
					var pub = new Dictionary<string, object>
					{
						{ "image_list", nodeOut.Main.ImageList ?? new List<ModuleImage>() },
						{ "result_list", nodeOut.Main.ResultList ?? new JArray() },
						{ "template_list", nodeOut.Main.TemplateList ?? new List<SimpleTemplate>() }
					};
					if (scalarsByIdx != null && scalarsByIdx.Count > 0)
					{
						pub["scalars"] = new Dictionary<int, object>(scalarsByIdx);
					}
					outputs[node.NodeId] = pub;
				}

				InferTiming.AddFlowNodeMs(
					node.NodeId,
					"graph/publish",
					node.Title ?? node.Type,
					(Stopwatch.GetTimestamp() - publishStart) * TimestampToMs);
			}

			return outputs;
		}

		public JObject LoadModels()
		{
			if (_session == null)
			{
				_session = new GraphExecutionSession(_compiledPlan);
			}
			Dictionary<int, Model> loaded;
			var report = LoadModels(_compiledPlan, _session, _context, out loaded);
			LoadedModelsByNode = loaded;
			return report;
		}

		internal static JObject LoadModels(
			CompiledGraphPlan plan,
			GraphExecutionSession session,
			ExecutionContext context,
			out Dictionary<int, Model> loadedModelsByNode)
		{
			loadedModelsByNode = new Dictionary<int, Model>();
			var report = new JObject();
			var items = new JArray();
			var loadedMeta = new List<Dictionary<string, object>>();
			int failCount = 0;

			var nodes = plan != null ? plan.Nodes : Array.Empty<CompiledNodePlan>();
			for (int i = 0; i < nodes.Length; i++)
			{
				var node = nodes[i];
				if (node.ModuleType == null) continue;
				var module = session.Modules[i];
				if (module == null) continue;
				var modelModule = module as BaseModelModule;
				if (modelModule == null) continue;

				modelModule.BindExecutionContext(context);

				var item = new JObject();
				item["node_id"] = node.NodeId;
				item["type"] = node.Type ?? string.Empty;
				item["title"] = node.Title ?? string.Empty;
				item["order"] = node.Order;
				item["model_path"] = node.ModelPath ?? string.Empty;
				item["model_path_original"] = node.ModelPathOriginal ?? string.Empty;
				item["model_name"] = node.ModelName ?? string.Empty;

				try
				{
					modelModule.LoadModel();
					loadedModelsByNode[node.NodeId] = modelModule.LoadedModel;
					item["model_index"] = modelModule.LoadedModel.modelIndex;
					var modelInfo = modelModule.GetLoadedModelInfo();
					if (modelInfo != null)
					{
						item["model_info"] = modelInfo;
						var maxShape = FindMaxShape(modelInfo);
						if (maxShape != null)
						{
							item["max_shape"] = maxShape.DeepClone();
							int maxBatchSize = maxShape.Count > 0 ? SafeToInt(maxShape[0], 1) : 1;
							item["max_batch_size"] = Math.Max(1, maxBatchSize);
						}
					}
					item["status_code"] = 0;
					item["status_message"] = "ok";
				}
				catch (Exception ex)
				{
					failCount++;
					item["status_code"] = 1;
					item["status_message"] = ex.Message ?? string.Empty;
					try { item["exception"] = ex.ToString(); } catch { }
				}
				items.Add(item);
				try
				{
					var metaItem = item.ToObject<Dictionary<string, object>>();
					if (metaItem != null) loadedMeta.Add(metaItem);
				}
				catch { }
			}

			if (context != null)
			{
				context.Set("loaded_model_meta", loadedMeta);
			}

			report["code"] = failCount == 0 ? 0 : 1;
			report["message"] = failCount == 0 ? "all models loaded" : ("models loaded with " + failCount + " error(s)");
			report["models"] = items;
			return report;
		}

		private static readonly HashSet<string> SingleImageMultiLaneModelTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"model/det",
			"model/rotated_bbox",
			"model/instance_seg",
			"model/semantic_seg",
		};

		private static bool IsSingleImageMultiLaneModel(string nodeType, List<Dictionary<string, object>> inMetaList)
		{
			string trimmed = nodeType != null ? nodeType.Trim() : "";
			if (!SingleImageMultiLaneModelTypes.Contains(trimmed)) return false;
			if (inMetaList == null) return true;
			for (int i = 0; i < inMetaList.Count; i++)
			{
				var p = inMetaList[i];
				if (p == null) continue;
				string pt = p.TryGetValue("type", out object ptv) && ptv != null ? ptv.ToString().Trim() : "";
				if (string.Equals(pt, "result_chan", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(pt, "list", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
			}
			return true;
		}

		private static int SafeToInt(object v, int dv)
		{
			if (v == null || v == DBNull.Value) return dv;
			if (v is JValue jv && jv.Type == JTokenType.Null) return dv;
			try { return Convert.ToInt32(v); } catch { return dv; }
		}

		private static JArray FindMaxShape(JObject root)
		{
			if (root == null) return null;
			var candidates = new List<JObject>();
			if (root["input_shapes"] is JObject rootShapes) candidates.Add(rootShapes);
			if (root["model_info"] is JObject modelInfo && modelInfo["input_shapes"] is JObject modelShapes)
				candidates.Add(modelShapes);
			foreach (var shapes in candidates)
			{
				if (shapes["max_shape"] is JArray direct && direct.Count > 0) return direct;
				if (shapes["input"] is JObject input && input["max_shape"] is JArray preferred && preferred.Count > 0)
					return preferred;
				foreach (var property in shapes.Properties())
				{
					if (property.Value is JObject value && value["max_shape"] is JArray fallback && fallback.Count > 0)
						return fallback;
				}
			}
			return null;
		}

		private static List<Dictionary<string, object>> AsListOfDict(object obj)
		{
			var list = new List<Dictionary<string, object>>();
			if (obj == null) return list;
			if (obj is List<object> lo)
			{
				for (int i = 0; i < lo.Count; i++)
				{
					var d = lo[i] as Dictionary<string, object>;
					if (d != null) { list.Add(d); continue; }
					var jo = lo[i] as JObject;
					if (jo != null)
					{
						try { list.Add(jo.ToObject<Dictionary<string, object>>()); } catch { }
					}
				}
				return list;
			}
			var ja = obj as JArray;
			if (ja != null)
			{
				for (int i = 0; i < ja.Count; i++)
				{
					var jo = ja[i] as JObject;
					if (jo != null)
					{
						try { list.Add(jo.ToObject<Dictionary<string, object>>()); } catch { }
					}
				}
			}
			return list;
		}

		private static string ClassifyPort(string dtype)
		{
			if (string.IsNullOrWhiteSpace(dtype)) return "unknown";
			var t = dtype.Trim().ToLowerInvariant();
			if (t == "bool" || t == "boolean" || t == "int" || t == "integer" || t == "str" || t == "string" || t == "scalar")
				return "scalar";
			// 其余类型均视作非标量通道
			return "channel";
		}

		/// <summary>
		/// 将常见的 bbox_xyxy 属性形式补齐为 bbox_xywh，便于模块侧统一按 XYWH 读取。
		/// 当前仅处理：
		/// - bbox_x1/bbox_y1/bbox_x2/bbox_y2  -> bbox_x/bbox_y/bbox_w/bbox_h
		/// </summary>
		private static void NormalizeBboxProperties(Dictionary<string, object> props)
		{
			if (props == null) return;

			bool hasX1 = props.TryGetValue("bbox_x1", out object vx1) && vx1 != null;
			bool hasY1 = props.TryGetValue("bbox_y1", out object vy1) && vy1 != null;
			bool hasX2 = props.TryGetValue("bbox_x2", out object vx2) && vx2 != null;
			bool hasY2 = props.TryGetValue("bbox_y2", out object vy2) && vy2 != null;
			if (!(hasX1 && hasY1 && hasX2 && hasY2)) return;

			double x1, y1, x2, y2;
			try { x1 = Convert.ToDouble(vx1); } catch { return; }
			try { y1 = Convert.ToDouble(vy1); } catch { return; }
			try { x2 = Convert.ToDouble(vx2); } catch { return; }
			try { y2 = Convert.ToDouble(vy2); } catch { return; }

			// 顺序修正
			double bx = Math.Min(x1, x2);
			double by = Math.Min(y1, y2);
			double bw = Math.Abs(x2 - x1);
			double bh = Math.Abs(y2 - y1);

			// 仅在未显式提供 bbox_w/bbox_h 时覆盖，避免用户明确给了 XYWH 还被改写
			if (!props.ContainsKey("bbox_x")) props["bbox_x"] = bx;
			if (!props.ContainsKey("bbox_y")) props["bbox_y"] = by;
			if (!props.ContainsKey("bbox_w")) props["bbox_w"] = bw;
			if (!props.ContainsKey("bbox_h")) props["bbox_h"] = bh;
		}
	}
}




