using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using dlcv_infer_csharp;

namespace DlcvModules
{
    internal sealed class FlowModelSource
    {
        public string CacheKey { get; private set; }
        public string ModelName { get; private set; }
        public byte[] Data { get; private set; }

        public FlowModelSource(string cacheKey, string modelName, byte[] data)
        {
            CacheKey = cacheKey;
            ModelName = modelName;
            Data = data;
        }
    }

    /// <summary>
    /// 流程图推理模型封装：与普通模型一致的调用方式（先加载，再推理/测速）。
    /// 强类型直连 ExecutionContext/GraphExecutor，便于调试与维护。
    /// </summary>
    public class FlowGraphModel : IDisposable
    {
        private List<Dictionary<string, object>> _nodes;
        private JObject _root;
        private bool _loaded = false;
        private bool _disposed = false;
        private int _deviceId = 0;
        private string _flowJsonPath;
        private JArray _loadedModelMeta = new JArray();
        private Dictionary<int, Model> _boundModelsByIndex;
        private Dictionary<int, Model> _loadedModelsByNode = new Dictionary<int, Model>();
        private JObject _registrationPipeline = new JObject();
        private Dictionary<int, FlowModelSource> _modelSources = new Dictionary<int, FlowModelSource>();
        private CompiledGraphPlan _compiledPlan;
        private ConcurrentBag<GraphExecutionSession> _sessionPool = new ConcurrentBag<GraphExecutionSession>();
        private readonly object _stateLock = new object();

        public bool IsLoaded { get { return _loaded; } }

        /// <summary>
        /// 从流程 JSON 文件加载流程图。
        /// </summary>
        public JObject Load(string flowJsonPath, int deviceId = 0)
        {
            if (string.IsNullOrWhiteSpace(flowJsonPath)) throw new ArgumentException("流程 JSON 路径为空", nameof(flowJsonPath));
            if (!File.Exists(flowJsonPath)) throw new FileNotFoundException("流程 JSON 不存在", flowJsonPath);

            string text = File.ReadAllText(flowJsonPath);
            var root = JObject.Parse(text);
            _flowJsonPath = flowJsonPath;
            return LoadFromRoot(root, deviceId);
        }

        /// <summary>
        /// 给继承类复用的核心加载逻辑：从已经解析好的 root（包含 nodes 数组）初始化并加载模型。
        /// </summary>
        /// <param name="root">包含 nodes 的流程配置根 JSON 对象</param>
        /// <param name="deviceId">设备 ID</param>
        /// <returns>模型加载报告</returns>
        protected JObject LoadFromRoot(JObject root, int deviceId)
        {
            return LoadFromRootInternal(root, deviceId, null, null, null);
        }

        protected JObject LoadFromRoot(
            JObject root,
            int deviceId,
            Dictionary<int, Model> modelsByIndex,
            JObject registrationPipeline)
        {
            return LoadFromRootInternal(root, deviceId, modelsByIndex, registrationPipeline, null);
        }

        internal JObject LoadFromRoot(JObject root, int deviceId, Dictionary<int, FlowModelSource> modelSources)
        {
            return LoadFromRootInternal(root, deviceId, null, null, modelSources);
        }

        private JObject LoadFromRootInternal(
            JObject root,
            int deviceId,
            Dictionary<int, Model> modelsByIndex,
            JObject registrationPipeline,
            Dictionary<int, FlowModelSource> modelSources)
        {
            if (_disposed) throw new ObjectDisposedException(GetType().Name);
            if (root == null) throw new ArgumentNullException("root");

            var nodesToken = root["nodes"] as JArray;
            if (nodesToken == null) throw new InvalidOperationException("流程 JSON 缺少 nodes 数组");
            ValidateModelIndexes(nodesToken);
            var nodes = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(nodesToken.ToString());

            ReleaseLoadedModels();
            _nodes = nodes;
            _root = root;
            _registrationPipeline = (JObject)(registrationPipeline ?? root).DeepClone();
            _deviceId = deviceId;
            // 接管恢复流程使用的借用对象；本地加载只使用归档内存或原有路径缓存。
            _boundModelsByIndex = modelsByIndex;
            _modelSources = modelSources != null
                ? new Dictionary<int, FlowModelSource>(modelSources)
                : new Dictionary<int, FlowModelSource>();

            JObject report;
            int code;
            try
            {
                var plan = GraphExecutor.Compile(nodes);
                var session = new GraphExecutionSession(plan);
                var ctx = CreateExecutionContext();
                ctx.Set("device_id", deviceId);
                SetModelSources(ctx);
                report = GraphExecutor.LoadModels(plan, session, ctx, out Dictionary<int, Model> loadedByNode);
                var loadedModelsByNode = loadedByNode ?? new Dictionary<int, Model>();
                try
                {
                    var loadedMeta = ctx.Get<List<Dictionary<string, object>>>("loaded_model_meta", null);
                    if (loadedMeta != null && loadedMeta.Count > 0)
                    {
                        _loadedModelMeta = JArray.FromObject(loadedMeta);
                    }
                    else
                    {
                        _loadedModelMeta = new JArray();
                    }
                }
                catch
                {
                    _loadedModelMeta = new JArray();
                }
                code = report != null && report["code"] != null ? (int)report["code"] : 1;
                if (code == 0)
                {
                    session.Reset();
                    var pool = new ConcurrentBag<GraphExecutionSession>();
                    pool.Add(session);
                    lock (_stateLock)
                    {
                        _loadedModelsByNode = loadedModelsByNode;
                        _compiledPlan = plan;
                        _sessionPool = pool;
                        _loaded = true;
                    }
                }
                else
                {
                    session.Reset();
                    lock (_stateLock)
                    {
                        _loadedModelsByNode = loadedModelsByNode;
                    }
                    string simpleMessage = null;
                    JToken modelsToken = report != null ? report["models"] : null;
                    var models = modelsToken as JArray;
                    if (models != null)
                    {
                        for (int mi = 0; mi < models.Count; mi++)
                        {
                            var m = models[mi] as JObject;
                            if (m == null) continue;
                            int sc = m["status_code"] != null ? (int)m["status_code"] : 0;
                            if (sc != 0)
                            {
                                string statusMsg = m["status_message"] != null ? m["status_message"].ToString() : null;
                                if (!string.IsNullOrEmpty(statusMsg))
                                {
                                    int jsonStart = statusMsg.IndexOf('{');
                                    if (jsonStart >= 0)
                                    {
                                        string innerJson = statusMsg.Substring(jsonStart);
                                        try
                                        {
                                            var innerObj = JObject.Parse(innerJson);
                                            string innerMsg = innerObj["message"] != null ? innerObj["message"].ToString() : null;
                                            if (!string.IsNullOrEmpty(innerMsg))
                                            {
                                                simpleMessage = innerMsg;
                                                break;
                                            }
                                        }
                                        catch { }
                                    }
                                    else
                                    {
                                        simpleMessage = statusMsg;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(simpleMessage))
                    {
                        simpleMessage = report != null && report["message"] != null ? report["message"].ToString() : "unknown error";
                    }

                    var simpleObj = new JObject();
                    simpleObj["code"] = 1;
                    simpleObj["message"] = simpleMessage;
                    report = simpleObj;
                }
            }
            catch
            {
                ReleaseLoadedModels();
                throw;
            }
            lock (_stateLock)
            {
                if (code != 0 || !_loaded) _loaded = false;
            }
            if (code != 0) ReleaseLoadedModels();
            return report;
        }

        private static void ValidateModelIndexes(JArray nodes)
        {
            foreach (JObject node in nodes.OfType<JObject>())
            {
                string type = node["type"]?.ToString() ?? string.Empty;
                if (!type.StartsWith("model/", StringComparison.OrdinalIgnoreCase))
                    continue;

                JToken modelIndexToken = node["properties"]?["model_index"];
                if (modelIndexToken == null)
                    continue;

                BaseModelModule.ReadModelIndex(modelIndexToken);
            }
        }

        private void SetModelSources(ExecutionContext context)
        {
            if (context == null)
                return;

            if (_modelSources.Count > 0)
            {
                context.Set("flow_model_sources", _modelSources);
            }
            if (_loadedModelsByNode != null && _loadedModelsByNode.Count > 0)
            {
                context.Set("flow_loaded_models_by_node", _loadedModelsByNode);
            }
        }

        public JArray GetLoadedModelMeta()
        {
            var result = _loadedModelMeta != null ? (JArray)_loadedModelMeta.DeepClone() : new JArray();
            RestoreOriginalModelPaths(result);
            return result;
        }

        public JObject GetRegistrationPipeline()
        {
            return (JObject)_registrationPipeline.DeepClone();
        }

        public JArray GetModelBindings()
        {
            var bindings = new JArray();
            if (!_loaded) return bindings;
            foreach (var item in _loadedModelsByNode.OrderBy(pair => pair.Key))
            {
                bindings.Add(new JObject
                {
                    ["node_id"] = item.Key,
                    ["model_index"] = item.Value.modelIndex
                });
            }
            return bindings;
        }

        internal DllLoader GetLoadedModelLoader(int modelIndex)
        {
            DllLoader selectedLoader = null;
            foreach (Model model in _loadedModelsByNode.Values)
            {
                if (model.modelIndex != modelIndex) continue;
                DllLoader loader = model.Loader;
                if (loader == null)
                    throw new InvalidDataException("流程子模型缺少加载 DLL: " + modelIndex);
                if (selectedLoader != null && !ReferenceEquals(selectedLoader, loader))
                    throw new InvalidDataException("相同子模型索引来自不同推理 DLL: " + modelIndex);
                selectedLoader = loader;
            }
            return selectedLoader;
        }

        private static string ResolveModelInfoKey(JObject item)
        {
            if (item == null) return null;
            string name = (string)item["model_name"]
                ?? (string)item["model_path_original"]
                ?? (string)item["model_path"]
                ?? (string)item["title"];
            if (string.IsNullOrWhiteSpace(name)) return null;

            try
            {
                string fileName = Path.GetFileName(name);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    return fileName;
                }
            }
            catch
            {
            }
            return name;
        }

        private JObject BuildModelInfoMap()
        {
            var modelInfo = new JObject();
            if (_loadedModelMeta == null) return modelInfo;

            foreach (var token in _loadedModelMeta)
            {
                var item = token as JObject;
                if (item == null) continue;

                string key = ResolveModelInfoKey(item);
                if (string.IsNullOrWhiteSpace(key)) continue;

                if (modelInfo.ContainsKey(key))
                {
                    string baseKey = key;
                    int nodeId = item.Value<int?>("node_id") ?? -1;
                    key = nodeId >= 0 ? baseKey + "#" + nodeId : baseKey + "#2";
                    int suffix = 2;
                    while (modelInfo.ContainsKey(key))
                    {
                        key = baseKey + "#" + suffix++;
                    }
                }

                JToken info = item["model_info"];
                if (info != null)
                {
                    modelInfo[key] = info.DeepClone();
                }
            }

            return modelInfo;
        }

        /// <summary>
        /// 返回流程 JSON、加载期模型信息及按原始模型名组织的完整模型信息。
        /// </summary>
        public JObject GetDvsModelInfo()
        {
            if (!_loaded) throw new InvalidOperationException("模型未加载");
            var root = _root != null ? (JObject)_root.DeepClone() : new JObject();
            RestoreOriginalModelPaths(root);
            if (_loadedModelMeta != null && _loadedModelMeta.Count > 0)
            {
                root["loaded_model_meta"] = GetLoadedModelMeta();
            }

            JObject modelInfo = BuildModelInfoMap();
            if (modelInfo.Count > 0)
            {
                root["model_info"] = modelInfo;
            }

            var successful = GetSuccessfulModelMeta();
            if (successful.Count > 0)
            {
                root["input_model_node_id"] = successful[0].Value<int?>("node_id") ?? -1;
                var output = SelectOutputModelMeta(successful);
                root["output_model_node_id"] = output != null ? (output.Value<int?>("node_id") ?? -1) : -1;
            }

            return root;
        }

        private static void RestoreOriginalModelPaths(JObject root)
        {
            var nodes = root != null ? root["nodes"] as JArray : null;
            RestoreOriginalModelPaths(nodes);
        }

        private static void RestoreOriginalModelPaths(JArray items)
        {
            if (items == null) return;
            foreach (var token in items)
            {
                var item = token as JObject;
                if (item == null) continue;
                var properties = item["properties"] as JObject;
                var target = properties ?? item;
                var original = target["model_path_original"];
                if (original != null && original.Type != JTokenType.Null)
                {
                    target["model_path"] = original.DeepClone();
                }
            }
        }

        /// <summary>
        /// 按普通模型接口的结构汇总流程模型信息。
        /// 输入形状和通道信息取第一个成功加载的模型，任务类型及类别信息取输出侧选中的模型。
        /// </summary>
        public JObject GetCompatibleModelInfo()
        {
            if (!_loaded) throw new InvalidOperationException("模型未加载");

            var loaded = GetSuccessfulModelMeta();
            if (loaded.Count == 0)
            {
                return GetDvsModelInfo();
            }

            var firstInfo = loaded[0]["model_info"] as JObject;
            if (firstInfo == null)
            {
                throw new InvalidOperationException("流程首个模型缺少普通模型信息");
            }

            var outputMeta = SelectOutputModelMeta(loaded);
            var outputInfo = outputMeta != null ? outputMeta["model_info"] as JObject : null;
            if (outputInfo == null) outputInfo = firstInfo;

            var result = (JObject)firstInfo.DeepClone();
            var resultInner = result["model_info"] as JObject;
            var outputInner = outputInfo["model_info"] as JObject;
            if (resultInner == null)
            {
                resultInner = result;
            }
            if (outputInner == null)
            {
                outputInner = outputInfo;
            }

            // 只替换输出模型负责的字段；其余基础信息、输入形状和通道信息保留首个模型内容。
            CopyInfoField(outputInner, resultInner, "task_type");
            CopyInfoField(outputInner, resultInner, "classes");
            CopyInfoField(outputInner, resultInner, "num_classes");
            return result;
        }

        public JObject GetModelInfo()
        {
            return GetCompatibleModelInfo();
        }

        private List<JObject> GetSuccessfulModelMeta()
        {
            var result = new List<JObject>();
            if (_loadedModelMeta == null) return result;
            foreach (var token in _loadedModelMeta)
            {
                var item = token as JObject;
                if (item == null) continue;
                if ((item.Value<int?>("status_code") ?? 1) != 0) continue;
                if (item["model_info"] is JObject) result.Add(item);
            }
            result.Sort(CompareModelMetaOrder);
            return result;
        }

        private static int CompareModelMetaOrder(JObject left, JObject right)
        {
            int lo = left != null ? (left.Value<int?>("order") ?? int.MaxValue) : int.MaxValue;
            int ro = right != null ? (right.Value<int?>("order") ?? int.MaxValue) : int.MaxValue;
            if (lo != ro) return lo.CompareTo(ro);
            int li = left != null ? (left.Value<int?>("node_id") ?? int.MaxValue) : int.MaxValue;
            int ri = right != null ? (right.Value<int?>("node_id") ?? int.MaxValue) : int.MaxValue;
            return li.CompareTo(ri);
        }

        private static void CopyInfoField(JObject source, JObject target, string name)
        {
            if (source == null || target == null) return;
            var value = source[name];
            if (value != null) target[name] = value.DeepClone();
        }

        private JObject SelectOutputModelMeta(List<JObject> successful)
        {
            if (successful == null || successful.Count == 0) return null;

            var metaByNodeId = new Dictionary<int, JObject>();
            foreach (var item in successful)
            {
                int nodeId = item.Value<int?>("node_id") ?? -1;
                if (nodeId >= 0) metaByNodeId[nodeId] = item;
            }

            var linkToSource = new Dictionary<int, int>();
            var nodeById = new Dictionary<int, Dictionary<string, object>>();
            foreach (var node in _nodes ?? new List<Dictionary<string, object>>())
            {
                if (node == null) continue;
                int nodeId = node.TryGetValue("id", out object idValue) ? SafeToInt(idValue, -1) : -1;
                if (nodeId < 0) continue;
                nodeById[nodeId] = node;
                if (!node.TryGetValue("outputs", out object outputsValue)) continue;
                var outputs = AsListOfDict(outputsValue);
                for (int outputIndex = 0; outputIndex < outputs.Count; outputIndex++)
                {
                    var output = outputs[outputIndex];
                    if (output == null || !output.TryGetValue("links", out object linksValue)) continue;
                    foreach (int linkId in ReadLinkIds(linksValue))
                    {
                        if (linkId >= 0 && !linkToSource.ContainsKey(linkId)) linkToSource[linkId] = nodeId;
                    }
                }
            }

            var allOutputs = nodeById.Values
                .Where(IsOutputNode)
                .OrderByDescending(ReadNodeOrder)
                .ThenByDescending(ReadNodeId)
                .ToList();
            var returnOutputs = allOutputs
                .Where(n => string.Equals(ReadNodeType(n), "output/return_json", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var selected = FindNearestModelFromOutputs(returnOutputs, nodeById, linkToSource, metaByNodeId);
            if (selected != null) return selected;
            selected = FindNearestModelFromOutputs(allOutputs, nodeById, linkToSource, metaByNodeId);
            if (selected != null) return selected;

            return successful[successful.Count - 1];
        }

        private static JObject FindNearestModelFromOutputs(
            List<Dictionary<string, object>> outputs,
            Dictionary<int, Dictionary<string, object>> nodeById,
            Dictionary<int, int> linkToSource,
            Dictionary<int, JObject> metaByNodeId)
        {
            if (outputs == null) return null;
            foreach (var output in outputs)
            {
                var queue = new Queue<int>();
                var visited = new HashSet<int>();
                if (output.TryGetValue("inputs", out object inputsValue))
                {
                    foreach (var input in AsListOfDict(inputsValue))
                    {
                        if (input == null || !input.TryGetValue("link", out object linkValue)) continue;
                        int linkId = SafeToInt(linkValue, -1);
                        if (linkId >= 0 && linkToSource.TryGetValue(linkId, out int sourceNodeId))
                            queue.Enqueue(sourceNodeId);
                    }
                }

                var candidates = new List<int>();
                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();
                    if (!visited.Add(current)) continue;
                    if (!nodeById.TryGetValue(current, out Dictionary<string, object> node)) continue;

                    string type = ReadNodeType(node);
                    if (type.StartsWith("model/", StringComparison.OrdinalIgnoreCase))
                    {
                        if (metaByNodeId.ContainsKey(current)) candidates.Add(current);
                    }

                    if (!node.TryGetValue("inputs", out object upstreamInputsValue)) continue;
                    foreach (var input in AsListOfDict(upstreamInputsValue))
                    {
                        if (input == null || !input.TryGetValue("link", out object upstreamLinkValue)) continue;
                        int upstreamLinkId = SafeToInt(upstreamLinkValue, -1);
                        if (upstreamLinkId >= 0 && linkToSource.TryGetValue(upstreamLinkId, out int upstreamSourceNodeId))
                            queue.Enqueue(upstreamSourceNodeId);
                    }
                }

                if (candidates.Count > 0)
                {
                    var selected = candidates
                        .OrderByDescending(x => ReadNodeOrder(nodeById[x]))
                        .ThenByDescending(x => x)
                        .First();
                    return metaByNodeId[selected];
                }
            }
            return null;
        }

        private static IEnumerable<int> ReadLinkIds(object value)
        {
            if (value is JArray array)
            {
                for (int i = 0; i < array.Count; i++) yield return SafeToInt(array[i], -1);
                yield break;
            }
            if (value is IEnumerable<object> list)
            {
                foreach (var item in list) yield return SafeToInt(item, -1);
                yield break;
            }
            yield return SafeToInt(value, -1);
        }

        private static List<Dictionary<string, object>> AsListOfDict(object value)
        {
            var result = new List<Dictionary<string, object>>();
            if (value is JArray array)
            {
                for (int i = 0; i < array.Count; i++)
                {
                    var item = array[i] as JObject;
                    if (item == null) continue;
                    try { result.Add(item.ToObject<Dictionary<string, object>>()); } catch { }
                }
                return result;
            }
            if (value is IEnumerable<object> list)
            {
                foreach (var item in list)
                {
                    if (item is Dictionary<string, object> dictionary)
                    {
                        result.Add(dictionary);
                        continue;
                    }
                    var itemObject = item as JObject;
                    if (itemObject == null) continue;
                    try { result.Add(itemObject.ToObject<Dictionary<string, object>>()); } catch { }
                }
            }
            return result;
        }

        private static bool IsOutputNode(Dictionary<string, object> node)
        {
            return ReadNodeType(node).StartsWith("output/", StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadNodeType(Dictionary<string, object> node)
        {
            return node != null && node.TryGetValue("type", out object value) && value != null ? value.ToString() : string.Empty;
        }

        private static int ReadNodeOrder(Dictionary<string, object> node)
        {
            return node != null && node.TryGetValue("order", out object value) ? SafeToInt(value, int.MaxValue) : int.MaxValue;
        }

        private static int ReadNodeId(Dictionary<string, object> node)
        {
            return node != null && node.TryGetValue("id", out object value) ? SafeToInt(value, int.MaxValue) : int.MaxValue;
        }

        private static int SafeToInt(object value, int defaultValue)
        {
            try { return Convert.ToInt32(value); } catch { return defaultValue; }
        }

        public Tuple<JObject, IntPtr> InferInternal(List<Mat> images, JObject paramsJson)
        {
            return InferInternalCore(images, paramsJson, false);
        }

        private Tuple<JObject, IntPtr> InferInternalCore(List<Mat> images, JObject paramsJson, bool emitPoly, FlowMaskStore outputMasks = null)
        {
            if (images == null || images.Count == 0) throw new ArgumentException("输入图像列表为空", nameof(images));

            CompiledGraphPlan plan;
            ConcurrentBag<GraphExecutionSession> pool;
            int deviceId;
            Dictionary<int, Model> boundModelsByIndex;
            Dictionary<int, FlowModelSource> modelSources;
            Dictionary<int, Model> loadedModelsByNode;
            lock (_stateLock)
            {
                if (_disposed || !_loaded) throw new InvalidOperationException("模型未加载");
                plan = _compiledPlan ?? (_compiledPlan = GraphExecutor.Compile(_nodes));
                pool = _sessionPool;
                deviceId = _deviceId;
                boundModelsByIndex = _boundModelsByIndex;
                modelSources = _modelSources;
                loadedModelsByNode = _loadedModelsByNode;
            }

            var flowInputBatch = new List<Mat>();
            var convertedToDispose = new List<Mat>();
            try
            {
                // C# 入口约定调用方自行准备好输入通道顺序；当前三通道约定为 RGB。
                // Flow 入口只透传图像，不在这里改通道。
                for (int i = 0; i < images.Count; i++)
                {
                    var img = images[i];
                    if (img == null || img.Empty())
                    {
                        flowInputBatch.Add(null);
                        continue;
                    }
                    flowInputBatch.Add(img);
                }

                var ctx = new ExecutionContext();
                if (boundModelsByIndex != null)
                    ctx.Set("flow_models", boundModelsByIndex);
                if (modelSources != null && modelSources.Count > 0)
                    ctx.Set("flow_model_sources", modelSources);
                if (loadedModelsByNode != null && loadedModelsByNode.Count > 0)
                    ctx.Set("flow_loaded_models_by_node", loadedModelsByNode);
                ctx.Set("frontend_image_mat", flowInputBatch.Count > 0 ? flowInputBatch[0] : null); // 兼容旧单图入口
                ctx.Set("frontend_image_mats", flowInputBatch);
                ctx.Set("frontend_image_mat_list", flowInputBatch);
                ctx.Set("frontend_image_path", "");
                ctx.Set("device_id", deviceId);
                ctx.Set("return_json_emit_poly", emitPoly);
                ctx.Set("infer_params", paramsJson ?? new JObject());

                InferTiming.BeginFlowRequest();
                long flowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (pool == null || !pool.TryTake(out GraphExecutionSession session))
                {
                    session = new GraphExecutionSession(plan);
                }
                try
                {
                    GraphExecutor.RunCompiled(plan, session, ctx, buildPublicOutputs: false, outputMasks: outputMasks);
                }
                finally
                {
                    InferTiming.EndFlowRequest((System.Diagnostics.Stopwatch.GetTimestamp() - flowStart) * (1000.0 / System.Diagnostics.Stopwatch.Frequency));
                    session.Reset();
                    bool canReturn;
                    lock (_stateLock)
                    {
                        canReturn = !_disposed && _loaded && ReferenceEquals(_compiledPlan, plan) && ReferenceEquals(_sessionPool, pool);
                    }
                    if (canReturn && pool != null)
                    {
                        pool.Add(session);
                    }
                }

                // 从 output/return_json 读取每张图结果
                var perImageResults = new List<JArray>();
                var perImageStatus = new List<JObject>();
                for (int i = 0; i < images.Count; i++)
                {
                    perImageResults.Add(new JArray());
                    perImageStatus.Add(new JObject());
                }

                AggregateFrontendResults(ctx, perImageResults, perImageStatus, outputMasks);
                // 入口阈值只作用于 return_json 汇总后的最终对外结果。
                ApplyFinalThresholdFilter(perImageResults, paramsJson);

                var root = new JObject();
                if (images.Count == 1)
                {
                    root["result_list"] = perImageResults.Count > 0 ? perImageResults[0] : new JArray();
                    if (perImageStatus.Count > 0) CopyStatusFields(root, perImageStatus[0]);
                }
                else
                {
                    var batchContainer = new JArray();
                    for (int i = 0; i < perImageResults.Count; i++)
                    {
                        var container = new JObject
                        {
                            ["result_list"] = perImageResults[i] ?? new JArray()
                        };
                        if (i < perImageStatus.Count) CopyStatusFields(container, perImageStatus[i]);
                        batchContainer.Add(container);
                    }
                    root["result_list"] = batchContainer;
                }
                return new Tuple<JObject, IntPtr>(root, IntPtr.Zero);
            }
            finally
            {
                for (int i = 0; i < convertedToDispose.Count; i++)
                {
                    try { convertedToDispose[i].Dispose(); } catch { }
                }
            }
        }

        public Utils.CSharpResult Infer(Mat image, JObject paramsJson = null)
        {
            var batch = InferBatch(new List<Mat> { image }, paramsJson);
            var single = new List<Utils.CSharpSampleResult>();
            if (batch.SampleResults != null && batch.SampleResults.Count > 0)
            {
                single.Add(batch.SampleResults[0]);
            }
            else
            {
                single.Add(new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>()));
            }
            batch.SampleResults = single;
            return batch;
        }

        public Utils.CSharpResult InferBatch(List<Mat> imageList, JObject paramsJson = null)
        {
            if (imageList == null || imageList.Count == 0)
                throw new ArgumentException("输入图像列表为空", nameof(imageList));

            if (!IsLoaded) throw new InvalidOperationException("模型未加载");

            bool includeMask = ReadWithMaskFlag(paramsJson);

            using (var store = includeMask ? new FlowMaskStore() : null)
            {
                var tuple = InferInternalCore(imageList, paramsJson, false, store);
                try
                {
                    var root = tuple.Item1;
                    return ConvertFlowResultsToCSharp(root["result_list"] as JArray ?? new JArray(), includeMask, root, store);
                }
                finally
                {
                    if (tuple.Item2 != IntPtr.Zero) DllLoader.Instance.dlcv_free_model_result(tuple.Item2);
                }
            }
        }

        internal static bool ReadWithMaskFlag(JObject paramsJson) =>
            GraphExecutor.ParseModuleBool(paramsJson?["with_mask"], true);

        /// <summary>
        /// 对单张图片进行推理，返回 JSON 格式的结果
        /// </summary>
        /// <param name="image">输入图像（调用方已按约定准备好通道顺序）</param>
        /// <param name="paramsJson">可选的推理参数</param>
        /// <returns>
        /// 返回 JSON 格式的检测结果数组，约定为：
        /// [
        ///   { ... 单个检测结果 ... },
        ///   ...
        /// ]
        /// </returns>
        public dynamic InferOneOutJson(Mat image, JObject paramsJson = null)
        {
            if (image == null || image.Empty())
                throw new ArgumentException("输入图像为空", nameof(image));

            // 复用 InferInternal 的流程图执行逻辑，保持与 Infer/InferBatch 一致
            // InferOneOutJson 需要保留 poly 语义用于 JSON 输出；批量/结构化路径默认关闭 poly。
            var resultTuple = InferInternalCore(new List<Mat> { image }, paramsJson, true);
            try
            {
                // FlowGraphModel.InferInternal 在单张图片情况下，
                // result_list 字段直接为该图片的结果数组 JArray。
                // 为了兼容未来可能的格式调整，这里做一次安全解析。
                JArray resultArray = null;
                var resultToken = resultTuple.Item1["result_list"];

                if (resultToken is JArray ja)
                {
                    resultArray = ja;
                }
                else if (resultToken is JObject jo)
                {
                    // 兼容形如 { "result_list": [ ... ] } 的容器格式
                    resultArray = jo["result_list"] as JArray ?? new JArray();
                }
                else
                {
                    resultArray = new JArray();
                }

                if (resultTuple.Item1.ContainsKey("ok") || resultTuple.Item1.ContainsKey("reason") || resultTuple.Item1["extra_info"] is JObject)
                {
                    var payload = new JObject
                    {
                        ["result_list"] = resultArray
                    };
                    CopyStatusFields(payload, resultTuple.Item1);
                    return payload;
                }

                return resultArray;
            }
            finally
            {
                // 当前 FlowGraphModel.InferInternal 返回的指针恒为 IntPtr.Zero，
                // 这里保留释放逻辑以兼容未来可能的扩展实现。
                if (resultTuple.Item2 != IntPtr.Zero)
                {
                    DllLoader.Instance.dlcv_free_model_result(resultTuple.Item2);
                }
            }
        }

        public double Benchmark(Mat image, int warmup = 1, int runs = 10)
        {
            if (image == null || image.Empty()) throw new ArgumentException("输入图像为空", nameof(image));
            for (int i = 0; i < warmup; i++) { Infer(image, null); }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < runs; i++) { Infer(image, null); }
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds / Math.Max(1, runs);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;
            try
            {
                if (disposing) ReleaseLoadedModels();
            }
            catch (Exception ex)
            {
                if (Model.EnableConsoleLog)
                    Console.WriteLine("释放流程模型失败: " + ex);
            }
            finally
            {
                _nodes = null;
                _root = null;
                _flowJsonPath = null;
                _registrationPipeline = new JObject();
                _modelSources = new Dictionary<int, FlowModelSource>();
                _boundModelsByIndex = null;
                _loadedModelsByNode = new Dictionary<int, Model>();
                _loadedModelMeta = new JArray();
                _deviceId = 0;
                _loaded = false;
                _disposed = true;
            }
        }

        private ExecutionContext CreateExecutionContext()
        {
            var ctx = new ExecutionContext();
            if (_boundModelsByIndex != null)
                ctx.Set("flow_models", _boundModelsByIndex);
            return ctx;
        }

        private void ReleaseLoadedModels()
        {
            ConcurrentBag<GraphExecutionSession> oldPool;
            Dictionary<int, Model> boundModels;
            Dictionary<int, FlowModelSource> modelSources;
            Dictionary<int, Model> loadedModelsByNode;
            int deviceId;

            lock (_stateLock)
            {
                _loaded = false;
                _compiledPlan = null;
                oldPool = _sessionPool;
                _sessionPool = new ConcurrentBag<GraphExecutionSession>();

                boundModels = _boundModelsByIndex;
                modelSources = _modelSources;
                loadedModelsByNode = _loadedModelsByNode;
                deviceId = _deviceId;

                // 释放调用开始后立即解除本地持有，不保留再次释放所需的状态。
                _boundModelsByIndex = null;
                _modelSources = new Dictionary<int, FlowModelSource>();
                _loadedModelsByNode = new Dictionary<int, Model>();
                _loadedModelMeta = new JArray();
            }

            if (oldPool != null)
            {
                while (oldPool.TryTake(out GraphExecutionSession session))
                {
                    try { session.Reset(); } catch { }
                }
            }

            if (boundModels != null)
            {
                foreach (Model model in boundModels.Values.Distinct())
                {
                    if (model == null) continue;
                    try
                    {
                        model.Dispose();
                    }
                    catch (Exception ex)
                    {
                        if (Model.EnableConsoleLog)
                            Console.WriteLine("释放流程共享子模型失败: " + ex);
                    }
                }
            }

            try
            {
                BaseModelModule.ReleaseBinaryModels(modelSources, deviceId, loadedModelsByNode);
            }
            catch (Exception ex)
            {
                if (Model.EnableConsoleLog)
                    Console.WriteLine("释放流程内存模型失败: " + ex);
            }
        }

        ~FlowGraphModel()
        {
            Dispose(false);
        }

        private static List<Dictionary<string, object>> ParseByImagePayload(object byImageObj)
        {
            if (byImageObj is List<Dictionary<string, object>> listDict)
            {
                return listDict;
            }

            if (byImageObj is JArray byImageJa)
            {
                var outList = new List<Dictionary<string, object>>();
                for (int i = 0; i < byImageJa.Count; i++)
                {
                    var jo = byImageJa[i] as JObject;
                    if (jo == null) continue;
                    try { outList.Add(jo.ToObject<Dictionary<string, object>>()); } catch { }
                }
                return outList;
            }

            return null;
        }

        private sealed class FrontendPayloadItem
        {
            public int Order { get; set; }
            public int FallbackOrder { get; set; }
            public Dictionary<string, object> Payload { get; set; }
        }

        internal static void AggregateFrontendResults(
            ExecutionContext ctx,
            List<JArray> perImageResults,
            List<JObject> perImageStatus,
            FlowMaskStore outputMasks = null)
        {
            if (ctx == null || perImageResults == null || perImageResults.Count == 0)
            {
                return;
            }

            var payloads = CollectFrontendPayloads(ctx);
            foreach (var payload in payloads)
            {
                if (payload == null || !payload.ContainsKey("by_image"))
                {
                    continue;
                }

                var byImg = ParseByImagePayload(payload["by_image"]);
                if (byImg == null || byImg.Count == 0)
                {
                    continue;
                }

                var direct = payloads.Count == 1;
                if (direct)
                {
                    var used = new bool[perImageResults.Count];
                    for (int i = 0; i < byImg.Count; i++)
                    {
                        if (byImg[i] == null) continue;
                        int slot = ResolvePerImageTargetIndex(byImg[i], i, used.Length);
                        if (used[slot] || perImageResults[slot].Count != 0) { direct = false; break; }
                        used[slot] = true;
                    }
                }

                for (int i = 0; i < byImg.Count; i++)
                {
                    var item = byImg[i];
                    if (item == null)
                    {
                        continue;
                    }

                    int targetIndex = ResolvePerImageTargetIndex(item, i, perImageResults.Count);
                    if (targetIndex < 0 || targetIndex >= perImageResults.Count)
                    {
                        continue;
                    }

                    var source = ExtractResultsArray(item, out bool isOwned, outputMasks != null);
                    // 扩展模块可能保留原数组。清理内部字段和最终阈值过滤只修改本次聚合的副本。
                    if (!isOwned)
                    {
                        source = (JArray)source.DeepClone();
                        foreach (var token in source) (token as JObject)?.Remove("_native_mask_id");
                    }
                    FlowMaskStore.Normalize(source);
                    if (direct)
                    {
                        perImageResults[targetIndex] = source;
                    }
                    else
                    {
                        var target = perImageResults[targetIndex];
                        // 拆掉中间数组，聚合完再按同一规则去重，避免对每个掩膜编码。
                        var entries = new List<JToken>(source);
                        source.Clear();
                        foreach (var token in entries) target.Add(token);
                    }
                    if (perImageStatus != null && targetIndex < perImageStatus.Count)
                    {
                        MergeStatusFields(perImageStatus[targetIndex], item);
                    }
                }
            }
            foreach (var results in perImageResults) DistinctResults(results, outputMasks);
        }

        private static List<Dictionary<string, object>> CollectFrontendPayloads(ExecutionContext ctx)
        {
            var payloads = new List<Dictionary<string, object>>();
            Dictionary<string, object> feJson = null;
            try
            {
                feJson = ctx.Get<Dictionary<string, object>>("frontend_json", null);
            }
            catch
            {
                feJson = null;
            }

            Dictionary<string, object> byNode = null;
            if (feJson != null && feJson.ContainsKey("by_node"))
            {
                byNode = feJson["by_node"] as Dictionary<string, object>;
            }
            if (byNode == null)
            {
                try
                {
                    byNode = ctx.Get<Dictionary<string, object>>("frontend_json_by_node", null);
                }
                catch
                {
                    byNode = null;
                }
            }

            if (byNode != null && byNode.Count > 0)
            {
                var ordered = new List<FrontendPayloadItem>();
                int fallbackOrder = 0;
                foreach (var kv in byNode)
                {
                    var payload = kv.Value as Dictionary<string, object>;
                    if (payload == null)
                    {
                        continue;
                    }

                    ordered.Add(new FrontendPayloadItem
                    {
                        Order = ParseNodeOrder(kv.Key),
                        FallbackOrder = fallbackOrder++,
                        Payload = payload
                    });
                }

                ordered.Sort((a, b) =>
                {
                    int cmp = a.Order.CompareTo(b.Order);
                    if (cmp != 0) return cmp;
                    return a.FallbackOrder.CompareTo(b.FallbackOrder);
                });

                for (int i = 0; i < ordered.Count; i++)
                {
                    payloads.Add(ordered[i].Payload);
                }
            }

            if (payloads.Count == 0 && feJson != null && feJson.ContainsKey("last"))
            {
                var lastPayload = feJson["last"] as Dictionary<string, object>;
                if (lastPayload != null)
                {
                    payloads.Add(lastPayload);
                }
            }

            return payloads;
        }

        private static int ParseNodeOrder(string nodeKey)
        {
            if (!string.IsNullOrWhiteSpace(nodeKey) && int.TryParse(nodeKey, out int nodeId))
            {
                return nodeId;
            }

            return int.MaxValue;
        }

        private static int ResolvePerImageTargetIndex(Dictionary<string, object> item, int position, int imageCount)
        {
            if (imageCount <= 0)
            {
                return -1;
            }

            if (item != null && item.ContainsKey("origin_index"))
            {
                try
                {
                    int originIndex = Convert.ToInt32(item["origin_index"]);
                    if (originIndex >= 0)
                    {
                        // merge_results 等模块可能输出别名索引（例如 batch=2 时出现 2,3...），
                        // 这里统一折回到原始 batch 槽位。
                        return originIndex % imageCount;
                    }
                }
                catch
                {
                }
            }

            // 没有合法 origin_index 时，回退到 by_image 的位置索引并折回。
            return position >= 0 ? (position % imageCount) : -1;
        }

        private static void CopyStatusFields(JObject target, JObject source)
        {
            if (target == null || source == null) return;
            if (source.ContainsKey("ok"))
            {
                target["ok"] = source["ok"] != null ? source["ok"].DeepClone() : JValue.CreateNull();
            }
            if (source.ContainsKey("reason"))
            {
                target["reason"] = source["reason"] != null ? source["reason"].DeepClone() : JValue.CreateNull();
            }
            if (source["extra_info"] is JObject extraInfo) target["extra_info"] = extraInfo.DeepClone();
        }

        private static void MergeStatusFields(JObject target, Dictionary<string, object> source)
        {
            if (target == null || source == null) return;

            if (source.TryGetValue("ok", out object okValue))
            {
                bool? incomingOk = ReadStatusOk(ToStatusToken(okValue));
                bool? existingOk = ReadStatusOk(target["ok"]);
                if (incomingOk.HasValue)
                {
                    target["ok"] = existingOk.HasValue
                        ? existingOk.Value && incomingOk.Value
                        : incomingOk.Value;
                }
            }

            if (source.TryGetValue("reason", out object reasonValue))
            {
                var reasons = ReadStatusReasons(target["reason"]);
                var incomingReasons = ReadStatusReasons(ToStatusToken(reasonValue));
                for (int i = 0; i < incomingReasons.Count; i++)
                {
                    if (!reasons.Contains(incomingReasons[i])) reasons.Add(incomingReasons[i]);
                }
                target["reason"] = reasons.Count > 0
                    ? (JToken)new JArray(reasons)
                    : JValue.CreateNull();
            }
            if (source.TryGetValue("extra_info", out object extraValue) && ToStatusToken(extraValue) is JObject extraInfo)
            {
                var merged = target["extra_info"] as JObject ?? new JObject();
                foreach (var property in extraInfo.Properties()) merged[property.Name] = property.Value.DeepClone();
                target["extra_info"] = merged;
            }
        }

        private static JToken ToStatusToken(object value)
        {
            if (value == null) return JValue.CreateNull();
            if (value is JToken token) return token;
            try { return JToken.FromObject(value); } catch { return new JValue(value.ToString()); }
        }

        private static bool? ReadStatusOk(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            try { return token.Value<bool>(); } catch { return null; }
        }

        private static List<string> ReadStatusReasons(JToken token)
        {
            var reasons = new List<string>();
            if (token == null || token.Type == JTokenType.Null) return reasons;

            var array = token as JArray;
            if (array == null)
            {
                string value = token.ToString();
                if (!string.IsNullOrWhiteSpace(value)) reasons.Add(value);
                return reasons;
            }

            for (int i = 0; i < array.Count; i++)
            {
                if (array[i] == null || array[i].Type == JTokenType.Null) continue;
                string value = array[i].ToString();
                if (!string.IsNullOrWhiteSpace(value) && !reasons.Contains(value)) reasons.Add(value);
            }
            return reasons;
        }

        private static string ReadStatusReason(JToken token)
        {
            var reasons = ReadStatusReasons(token);
            return reasons.Count > 0 ? string.Join("; ", reasons) : null;
        }

        private static JToken ConvertObjectToJTokenFast(object value)
        {
            if (value == null) return JValue.CreateNull();
            if (value is JToken token) return token.DeepClone();
            if (value is string s) return new JValue(s);
            if (value is int iv) return new JValue(iv);
            if (value is double dv) return new JValue(dv);
            if (value is bool bv) return new JValue(bv);
            if (value is long lv) return new JValue(lv);
            if (value is float fv) return new JValue(fv);
            if (value is Dictionary<string, object> dict)
            {
                var jo = new JObject();
                foreach (var kv in dict)
                {
                    jo[kv.Key] = ConvertObjectToJTokenFast(kv.Value);
                }
                return jo;
            }
            if (value is List<int> intList)
            {
                var ja = new JArray();
                for (int i = 0; i < intList.Count; i++) ja.Add(intList[i]);
                return ja;
            }
            if (value is List<double> dblList)
            {
                var ja = new JArray();
                for (int i = 0; i < dblList.Count; i++) ja.Add(dblList[i]);
                return ja;
            }
            if (value is List<object> objList)
            {
                var ja = new JArray();
                for (int i = 0; i < objList.Count; i++) ja.Add(ConvertObjectToJTokenFast(objList[i]));
                return ja;
            }
            if (value is List<Dictionary<string, object>> dictList)
            {
                var ja = new JArray();
                for (int i = 0; i < dictList.Count; i++) ja.Add(ConvertObjectToJTokenFast(dictList[i]));
                return ja;
            }
            return JToken.FromObject(value);
        }

        private static JArray ExtractResultsArray(Dictionary<string, object> item, out bool isOwned, bool keepNative)
        {
            isOwned = true;
            if (item == null || !item.ContainsKey("results")) return new JArray();
            var resultsObj = item["results"];
            var external = resultsObj as JArray ?? (resultsObj as JObject)?["result_list"] as JArray;
            if (external != null)
            {
                isOwned = false;
                return external;
            }
            JToken ConvertEntry(object value)
            {
                var token = ConvertObjectToJTokenFast(value);
                if (!keepNative || !(value is ReturnJson.NativeOutput)) (token as JObject)?.Remove("_native_mask_id");
                return token;
            }
            if (resultsObj is List<Dictionary<string, object>> ldo)
            {
                var arr = new JArray();
                for (int i = 0; i < ldo.Count; i++)
                {
                    arr.Add(ConvertEntry(ldo[i]));
                }
                return arr;
            }
            if (resultsObj is List<object> lo)
            {
                var arr = new JArray();
                for (int i = 0; i < lo.Count; i++)
                {
                    arr.Add(ConvertEntry(lo[i]));
                }
                return arr;
            }
            return new JArray();
        }

        // 仅对键相同的候选项比较紧凑文本，保留第一次出现的顺序。
        internal static JArray DistinctResults(JArray source, FlowMaskStore outputMasks = null)
        {
            if (source.Count < 2) return source;
            string ComparisonKey(JToken entry)
            {
                if (outputMasks != null && entry is JObject obj && obj["_native_mask_id"]?.Type == JTokenType.Integer)
                {
                    var copy = (JObject)obj.DeepClone();
                    var mask = outputMasks.Read((int)obj["_native_mask_id"]);
                    copy.Property("_native_mask_id").Replace(new JProperty("mask_rle", MaskRleUtils.MatToMaskInfo(mask)));
                    return copy.ToString(Formatting.None);
                }
                return entry.ToString(Formatting.None);
            }
            bool useScore = true, useX = true, useY = true, useName = true, singleScore = false, singleX = false, singleY = false;
            bool NumOrNull(JToken t) => t == null || t.Type == JTokenType.Null || t.Type == JTokenType.Integer || t.Type == JTokenType.Float;
            bool HasRaw(JToken t) { if (t.Type == JTokenType.Raw) return true; if (t is JContainer c) for (var ch = c.First; ch != null; ch = ch.Next) if (HasRaw(ch)) return true; return false; }
            foreach (var token in source)
            {
                if (!(token is JObject o) || HasRaw(o)) { useScore = useX = useY = useName = false; break; }
                var s = o["score"]; var b = o["bbox"]; var c = o["category_name"];
                if (!NumOrNull(s)) useScore = false; else singleScore |= (s as JValue)?.Value is float;
                if (b is JArray a && a.Count >= 2) { if (!NumOrNull(a[0])) useX = false; else singleX |= (a[0] as JValue)?.Value is float; if (!NumOrNull(a[1])) useY = false; else singleY |= (a[1] as JValue)?.Value is float; }
                else if (b != null && b.Type != JTokenType.Null && !(b is JArray)) useX = useY = false;
                if (c != null && c.Type != JTokenType.Null && c.Type != JTokenType.String) useName = false;
            }
            double Num(JToken t, bool on, bool flt) { if (!on || (t?.Type != JTokenType.Integer && t?.Type != JTokenType.Float)) return 0; double n = flt ? (float)(double)t : (double)t; return double.IsNaN(n) || double.IsInfinity(n) ? 0 : n; }
            var first = new Dictionary<(double, double, double, string), int>(source.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var keep = new bool[source.Count];
            bool hasDup = false;
            for (int i = 0; i < source.Count; i++)
            {
                var o = source[i] as JObject; var b = o?["bbox"] as JArray;
                var key = (Num(o?["score"], useScore, singleScore), Num(b?.Count >= 2 ? b[0] : null, useX, singleX), Num(b?.Count >= 2 ? b[1] : null, useY, singleY), useName ? (o?["category_name"] as JValue)?.Value as string : null);
                if (!first.TryGetValue(key, out int idx)) { first.Add(key, i); keep[i] = true; continue; }
                // 兄弟输出重复引用同一编号时，比较原始字段即可，无需提前编码掩膜。
                if (idx >= 0 && outputMasks != null && o?["_native_mask_id"] != null &&
                    o.ToString(Formatting.None) == source[idx].ToString(Formatting.None))
                {
                    hasDup = true;
                    continue;
                }
                if (idx >= 0) { seen.Add(ComparisonKey(source[idx])); first[key] = -1; }
                if (seen.Add(ComparisonKey(source[i]))) keep[i] = true; else hasDup = true;
            }
            if (!hasDup) return source;
            var kept = new List<JToken>(source.Count);
            for (int i = 0; i < source.Count; i++) if (keep[i]) kept.Add(source[i]);
            source.Clear();
            foreach (var k in kept) source.Add(k);
            return source;
        }

        internal static void ApplyFinalThresholdFilter(List<JArray> perImageResults, JObject paramsJson)
        {
            if (perImageResults == null || !TryReadFinalThreshold(paramsJson, out double threshold))
            {
                return;
            }

            for (int i = 0; i < perImageResults.Count; i++)
            {
                FilterFinalResultArray(perImageResults[i], threshold);
            }
        }

        private static void FilterFinalResultArray(JArray results, double threshold)
        {
            if (results == null) return;

            for (int i = results.Count - 1; i >= 0; i--)
            {
                var result = results[i] as JObject;
                if (result == null) continue;

                // 兼容旧格式容器：容器本身保留，只过滤其最终结果对象。
                var nestedResults = result["sample_results"] as JArray;
                if (nestedResults != null)
                {
                    FilterFinalResultArray(nestedResults, threshold);
                    continue;
                }

                if (TryReadFiniteScore(result["score"], out double score) && score < threshold)
                {
                    results.RemoveAt(i);
                }
            }
        }

        private static bool TryReadFinalThreshold(JObject paramsJson, out double threshold)
        {
            threshold = 0.0;
            if (paramsJson == null) return false;

            JToken token = paramsJson["threshold"];
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
            {
                return false;
            }

            try
            {
                threshold = token.Value<double>();
            }
            catch
            {
                return false;
            }

            return !double.IsNaN(threshold) && !double.IsInfinity(threshold);
        }

        private static bool TryReadFiniteScore(JToken token, out double score)
        {
            score = 0.0;
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
            {
                return false;
            }

            try
            {
                score = token.Value<double>();
            }
            catch
            {
                return false;
            }

            return !double.IsNaN(score) && !double.IsInfinity(score);
        }

        // 聚合和最终阈值过滤之后再计数，重复引用的最后一份输出接管原矩阵。
        private sealed class OutputMasks
        {
            private readonly FlowMaskStore store;
            private readonly Dictionary<int, int> remaining = new Dictionary<int, int>();
            internal readonly List<(JObject Entry, Mat Mask)> Pending = new List<(JObject, Mat)>();

            internal OutputMasks(FlowMaskStore store, JArray results, bool batch)
            {
                this.store = store;
                void Count(JArray entries)
                {
                    if (entries == null) return;
                    foreach (var token in entries)
                    {
                        var idToken = (token as JObject)?["_native_mask_id"];
                        if (idToken?.Type != JTokenType.Integer) continue;
                        int id = (int)idToken;
                        remaining.TryGetValue(id, out int count);
                        remaining[id] = count + 1;
                    }
                }
                if (!batch) Count(results);
                else foreach (var token in results) Count((token as JObject)?["result_list"] as JArray);
            }

            internal Mat Take(JObject entry)
            {
                int id = (int)entry["_native_mask_id"];
                var mask = store.TakeOrClone(id, --remaining[id] == 0);
                if (mask == null)
                {
                    entry.Remove("_native_mask_id");
                    return null;
                }
                try { Pending.Add((entry, mask)); }
                catch { mask.Dispose(); throw; }
                // 占位以保留 mask_rle 与 extra_info 的原始字段顺序。
                entry.Property("_native_mask_id").Replace(new JProperty("mask_rle", JValue.CreateNull()));
                return mask;
            }
        }

        private static Action DeferredMasks(List<(JObject Entry, Mat Mask)> pending)
        {
            if (pending == null || pending.Count == 0) return null;
            // 返回的 Mat 归调用方所有，可随时改写或释放。延迟编码只读取托管快照。
            var snapshots = new List<(JObject Entry, int Rows, int Cols, byte[] Pixels)>(pending.Count);
            foreach (var item in pending)
            {
                int rows = item.Mask.Rows, cols = item.Mask.Cols;
                var pixels = new byte[checked(rows * cols)];
                using (var view = Mat.FromPixelData(rows, cols, MatType.CV_8UC1, pixels))
                    item.Mask.CopyTo(view);
                snapshots.Add((item.Entry, rows, cols, pixels));
            }
            return () =>
            {
                foreach (var item in snapshots)
                    using (var view = Mat.FromPixelData(item.Rows, item.Cols, MatType.CV_8UC1, item.Pixels))
                        item.Entry["mask_rle"] = MaskRleUtils.MatToMaskInfo(view);
            };
        }

        internal Utils.CSharpResult ConvertFlowResultsToCSharp(
            JArray resultList,
            bool includeMask = true,
            JObject rootStatus = null,
            FlowMaskStore outputMasks = null)
        {
            var samples = new List<Utils.CSharpSampleResult>();
            if (resultList == null || resultList.Count == 0)
            {
                samples.Add(new Utils.CSharpSampleResult(
                    new List<Utils.CSharpObjectResult>(),
                    ReadStatusOk(rootStatus != null ? rootStatus["ok"] : null),
                    ReadStatusReason(rootStatus != null ? rootStatus["reason"] : null),
                    rootStatus?["extra_info"] is JObject extraInfo ? (JObject)extraInfo.DeepClone() : null));
                return Utils.CSharpResult.FromOwnedJson(samples, rootStatus);
            }

            // 判断是否是 Batch 容器格式
            bool isBatchContainer = false;
            var first = resultList[0] as JObject;
            if (first != null && first.ContainsKey("result_list") && first["result_list"] is JArray)
            {
                isBatchContainer = true;
            }

            var native = outputMasks == null ? null : new OutputMasks(outputMasks, resultList, isBatchContainer);
            try
            {
                if (isBatchContainer)
                {
                    foreach (var token in resultList)
                    {
                        var container = token as JObject;
                        samples.Add(ParseSingleImageResultsCore(container?["result_list"] as JArray, includeMask, container, native));
                    }
                }
                else samples.Add(ParseSingleImageResultsCore(resultList, includeMask, rootStatus, native));

                return Utils.CSharpResult.FromOwnedJson(samples, (JToken)rootStatus ?? resultList, DeferredMasks(native?.Pending));
            }
            catch
            {
                if (native != null) foreach (var item in native.Pending) item.Mask.Dispose();
                throw;
            }
        }

        // 兼容按原签名反射调用的统计和几何自测。
        private Utils.CSharpSampleResult ParseSingleImageResults(JArray list, bool includeMask = true, JObject status = null)
            => ParseSingleImageResultsCore(list, includeMask, status, null);

        private Utils.CSharpSampleResult ParseSingleImageResultsCore(
            JArray list, bool includeMask, JObject status, OutputMasks native)
        {
            FlowMaskStore.Normalize(list);
            var objects = new List<Utils.CSharpObjectResult>(list != null ? list.Count : 0);
            if (list == null)
            {
                return new Utils.CSharpSampleResult(
                    objects,
                    ReadStatusOk(status != null ? status["ok"] : null),
                    ReadStatusReason(status != null ? status["reason"] : null),
                    status?["extra_info"] is JObject emptyExtra ? (JObject)emptyExtra.DeepClone() : null);
            }

            foreach (var token in list)
            {
                var entry = token as JObject;
                if (entry == null) continue;
                if (entry["_native_mask_id"] != null && (!includeMask || native == null ||
                    entry["_native_mask_id"].Type != JTokenType.Integer || entry.ContainsKey("sample_results") ||
                    (!entry.ContainsKey("bbox") && !entry.ContainsKey("category_id")))) entry.Remove("_native_mask_id");
                // 分支 1: 旧格式 (含 sample_results)
                if (entry.ContainsKey("sample_results"))
                {
                    ParseOldFormatEntry(entry, objects, includeMask);
                }
                // 分支 2: 新格式 (直接含 bbox/category_id)
                else if (entry.ContainsKey("bbox") || entry.ContainsKey("category_id"))
                {
                    ParseNewFormatEntryCore(entry, objects, includeMask, native);
                }
            }
            return new Utils.CSharpSampleResult(
                objects,
                ReadStatusOk(status != null ? status["ok"] : null),
                ReadStatusReason(status != null ? status["reason"] : null),
                status?["extra_info"] is JObject extraInfo ? (JObject)extraInfo.DeepClone() : null);
        }
        private void ParseNewFormatEntry(JObject entry, List<Utils.CSharpObjectResult> objects, bool includeMask = true)
            => ParseNewFormatEntryCore(entry, objects, includeMask, null);

        private void ParseNewFormatEntryCore(JObject entry, List<Utils.CSharpObjectResult> objects, bool includeMask, OutputMasks native)
        {
            int categoryId = entry.Value<int?>("category_id") ?? 0;
            string categoryName = entry.Value<string>("category_name") ?? string.Empty;
            float score = entry.Value<float?>("score") ?? 0f;
            float area = entry.Value<float?>("area") ?? 0f;

            var bboxArr = entry["bbox"] as JArray;
            var bboxRaw = new List<double>(bboxArr != null ? bboxArr.Count : 0);
            if (bboxArr != null)
            {
                for (int bi = 0; bi < bboxArr.Count; bi++)
                {
                    bboxRaw.Add(bboxArr[bi].Value<double>());
                }
            }

            // CSharpObjectResult 期望 XYWH (水平) 或 CXCYWH (旋转)
            // output/return_json 输出的是 XYXY (水平) 或 CXCYWHA (旋转)

            var bbox = new List<double>();
            bool withAngle = false;
            float angle = -100f;
            var meta = entry["metadata"] as JObject;
            bool isRotated = meta != null && meta.Value<bool?>("is_rotated") == true;

            if (bboxRaw.Count >= 4)
            {
                if (isRotated && bboxRaw.Count >= 5)
                {
                    // [cx, cy, w, h, angle] -> 取前4个
                    bbox.Add(bboxRaw[0]);
                    bbox.Add(bboxRaw[1]);
                    bbox.Add(bboxRaw[2]);
                    bbox.Add(bboxRaw[3]);
                    angle = (float)bboxRaw[4];
                    withAngle = true;
                }
                else if (bboxRaw.Count == 4)
                {
                    // [x1, y1, x2, y2] -> [x, y, w, h]
                    double x1 = bboxRaw[0];
                    double y1 = bboxRaw[1];
                    double x2 = bboxRaw[2];
                    double y2 = bboxRaw[3];
                    bbox.Add(x1);
                    bbox.Add(y1);
                    bbox.Add(Math.Max(0, x2 - x1));
                    bbox.Add(Math.Max(0, y2 - y1));
                }
                else
                {
                    // 回退
                    bbox.AddRange(bboxRaw);
                }
            }

            bool withBbox = (bbox.Count >= 4);

            Mat mask = null;
            bool withMask = false;

            if (includeMask && native != null && entry["_native_mask_id"]?.Type == JTokenType.Integer)
            {
                mask = native.Take(entry);
                withMask = mask != null && !mask.Empty();
            }
            else if (includeMask)
            {
                var maskInfo = entry["mask_rle"];
                if (maskInfo != null)
                {
                    try
                    {
                        mask = MaskRleUtils.MaskInfoToMat(maskInfo);
                        if (mask != null && !mask.Empty()) withMask = true;
                    }
                    catch { withMask = false; }
                }
            }

            var polyToken = entry["poly"];

            if (includeMask && !withMask && polyToken is JArray polyOuter && polyOuter.Count > 0 && withBbox)
            {
                // 对于 mask 绘制，需要相对于 bbox 的左上角
                // 如果是旋转框，通常 mask 是在旋转矩形内或者全局 mask
                // 根据 output/return_json 逻辑，poly 是全局多边形
                // 而 CSharpObjectResult 的 mask 是局部 mask (从 bbox 裁剪出来的)
                // 所以我们需要计算 bbox 的 AABB，计算偏移，并绘制

                // 简单起见，我们这里计算 mask 的尺寸为 bbox 的 w,h (如果是旋转框，取 w,h)
                // 并根据 bbox 的中心点/左上角进行平移

                // 重新计算用于 mask 的左上角和尺寸
                double x0, y0;
                int w, h;

                if (withAngle)
                {
                    // 旋转框：bbox=[cx,cy,w,h]
                    // 无法简单绘制局部 mask，除非旋转 poly
                    // 暂不支持旋转框的 mask 还原到局部 mask (OpenCV 需要旋转)
                    // 或者我们假设 mask 画在 bounding rect 上
                    w = (int)Math.Max(1, bbox[2]);
                    h = (int)Math.Max(1, bbox[3]);
                    x0 = bbox[0] - w / 2.0;
                    y0 = bbox[1] - h / 2.0;
                }
                else
                {
                    // 水平框：bbox=[x,y,w,h]
                    x0 = bbox[0];
                    y0 = bbox[1];
                    w = (int)Math.Max(1, bbox[2]);
                    h = (int)Math.Max(1, bbox[3]);
                }

                try
                {
                    mask?.Dispose();
                    mask = null;
                    mask = Mat.Zeros(h, w, MatType.CV_8UC1);
                    bool anyPolyDrawn = false;

                    foreach (var contourToken in polyOuter)
                    {
                        var ptsArr = contourToken as JArray;
                        if (ptsArr == null || ptsArr.Count < 3) continue;

                        var points = new List<Point>();
                        foreach (var pToken in ptsArr)
                        {
                            var pa = pToken as JArray;
                            if (pa != null && pa.Count >= 2)
                            {
                                double px = pa[0].Value<double>();
                                double py = pa[1].Value<double>();
                                int rx = (int)Math.Round(px - x0);
                                int ry = (int)Math.Round(py - y0);
                                // 暂时不限制，让OpenCV处理
                                points.Add(new Point(rx, ry));
                            }
                        }
                        if (points.Count > 2)
                        {
                            var pts = new Point[][] { points.ToArray() };
                            Cv2.FillPoly(mask, pts, Scalar.White);
                            anyPolyDrawn = true;
                        }
                    }

                    if (anyPolyDrawn) withMask = true;
                }
                catch { }
            }

            var extraInfo = entry["extra_info"]?.DeepClone() as JObject;

            var obj = new Utils.CSharpObjectResult(
                categoryId, categoryName, score, area, bbox,
                withMask, mask ?? new Mat(), withBbox, withAngle, angle, extraInfo);
            objects.Add(obj);
        }

        private void ParseOldFormatEntry(JObject entry, List<Utils.CSharpObjectResult> objects, bool includeMask = true)
        {
            double[] invA23 = null;
            try
            {
                var tdict = entry != null ? (entry["transform"] as JObject) : null;
                var a23 = tdict != null ? (tdict["affine_2x3"] as JArray) : null;
                if (a23 != null && a23.Count >= 6)
                {
                    invA23 = Inverse2x3(new double[] {
                        a23[0].Value<double>(), a23[1].Value<double>(), a23[2].Value<double>(),
                        a23[3].Value<double>(), a23[4].Value<double>(), a23[5].Value<double>()
                    });
                }
            }
            catch { invA23 = null; }

            var samples = entry["sample_results"] as JArray;
            if (samples == null) return;

            for (int si = 0; si < samples.Count; si++)
            {
                var so = samples[si] as JObject;
                if (so == null) continue;

                int categoryId = so.Value<int?>("category_id") ?? 0;
                string categoryName = so.Value<string>("category_name") ?? string.Empty;
                float score = so.Value<float?>("score") ?? 0f;
                float area = so.Value<float?>("area") ?? 0f;
                var bboxArr = so["bbox"] as JArray;
                var bbox = new List<double>(bboxArr != null ? bboxArr.Count : 0);
                if (bboxArr != null)
                {
                    for (int bi = 0; bi < bboxArr.Count; bi++)
                    {
                        bbox.Add(bboxArr[bi].Value<double>());
                    }
                }
                bool withBbox = so.Value<bool?>("with_bbox") ?? (bbox != null && bbox.Count > 0);
                bool withMask = includeMask && (so.Value<bool?>("with_mask") ?? false);
                var maskInfo = so["mask_rle"];
                if (includeMask && !withMask && maskInfo != null) withMask = true;
                bool withAngle = so.Value<bool?>("with_angle") ?? false;
                float angle = so.Value<float?>("angle") ?? -100f;

                if (invA23 != null && bbox != null && bbox.Count >= 4)
                {
                    if (withAngle && angle != -100f)
                    {
                        double cx = bbox[0], cy = bbox[1];
                        double w = Math.Abs(bbox[2]), h = Math.Abs(bbox[3]);
                        var cpt = ApplyAffine(invA23, cx, cy);
                        double ia = invA23[0], ib = invA23[1], ic = invA23[3], id = invA23[4];
                        double exx = Math.Cos(angle), exy = Math.Sin(angle);
                        double eyx = -Math.Sin(angle), eyy = Math.Cos(angle);
                        double gx_ex = ia * exx + ib * exy;
                        double gy_ex = ic * exx + id * exy;
                        double gx_ey = ia * eyx + ib * eyy;
                        double gy_ey = ic * eyx + id * eyy;
                        double sx = Math.Sqrt(gx_ex * gx_ex + gy_ex * gy_ex);
                        double sy = Math.Sqrt(gx_ey * gx_ey + gy_ey * gy_ey);
                        double newAngle = Math.Atan2(gy_ex, gx_ex);
                        bbox = new List<double> { cpt.X, cpt.Y, w * sx, h * sy };
                        withAngle = true; angle = (float)newAngle; withBbox = true;
                    }
                    else
                    {
                        double x = bbox[0], y = bbox[1], w = bbox[2], h = bbox[3];
                        var p1 = ApplyAffine(invA23, x, y);
                        var p2 = ApplyAffine(invA23, x + w, y);
                        var p3 = ApplyAffine(invA23, x + w, y + h);
                        var p4 = ApplyAffine(invA23, x, y + h);
                        double minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
                        double minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
                        double maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
                        double maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
                        bbox = new List<double> { minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY) };
                        withAngle = false; angle = -100f; withBbox = true;
                    }
                }

                var extraInfoSource = so["extra_info"] as JObject;
                var extraInfo = extraInfoSource?.DeepClone() as JObject;
                var polyline = Utils.GetExtraInfoPolyline(extraInfoSource);
                if (invA23 != null && polyline.Count > 0)
                {
                    polyline = TransformPolyline(polyline, invA23);
                    if (extraInfo == null) extraInfo = new JObject();
                    Utils.SetExtraInfoPolyline(extraInfo, polyline);
                }

                Mat mask = null;
                if (withMask)
                {
                    if (maskInfo != null)
                    {
                        try { mask = MaskRleUtils.MaskInfoToMat(maskInfo); } catch { }
                    }
                    else if (bbox != null && bbox.Count >= 4)
                    {
                        var maskToken = so["mask"] ?? so["polygon"];
                        var pointsArray = maskToken as JArray;
                        int w = (int)(bbox.Count > 2 ? bbox[2] : 0);
                        int h = (int)(bbox.Count > 3 ? bbox[3] : 0);
                        if (pointsArray != null && w > 0 && h > 0)
                        {
                            try
                            {
                                mask = Mat.Zeros(h, w, MatType.CV_8UC1);
                                var points = new List<Point>();
                                double x0 = bbox[0];
                                double y0 = bbox[1];
                                for (int pi = 0; pi < pointsArray.Count; pi++)
                                {
                                    var pToken = pointsArray[pi];
                                    int px; int py;
                                    var pj = pToken as JObject;
                                    if (pj != null)
                                    {
                                        px = pj.Value<int>("x");
                                        py = pj.Value<int>("y");
                                    }
                                    else
                                    {
                                        var pa = pToken as JArray;
                                        if (pa == null || pa.Count < 2) continue;
                                        px = pa[0].Value<int>();
                                        py = pa[1].Value<int>();
                                    }
                                    int rx = (int)Math.Round(px - x0);
                                    int ry = (int)Math.Round(py - y0);
                                    rx = Math.Max(0, Math.Min(w - 1, rx));
                                    ry = Math.Max(0, Math.Min(h - 1, ry));
                                    points.Add(new Point(rx, ry));
                                }
                                if (points.Count > 2)
                                {
                                    var pts = new Point[][] { points.ToArray() };
                                    Cv2.FillPoly(mask, pts, Scalar.White);
                                }
                            }
                            catch { }
                        }
                    }
                }

                var obj = new Utils.CSharpObjectResult(
                    categoryId, categoryName, score, area, bbox,
                    withMask, mask ?? new Mat(), withBbox, withAngle, angle, extraInfo);
                objects.Add(obj);
            }
        }

        private static Point2d ApplyAffine(double[] a2x3, double x, double y)
        {
            if (a2x3 == null || a2x3.Length != 6) return new Point2d(x, y);
            double nx = a2x3[0] * x + a2x3[1] * y + a2x3[2];
            double ny = a2x3[3] * x + a2x3[4] * y + a2x3[5];
            return new Point2d(nx, ny);
        }

        private static List<Point2d> TransformPolyline(List<Point2d> polyline, double[] a2x3)
        {
            var mapped = new List<Point2d>(polyline != null ? polyline.Count : 0);
            if (polyline == null || polyline.Count == 0) return mapped;
            for (int i = 0; i < polyline.Count; i++)
            {
                var p = polyline[i];
                mapped.Add(ApplyAffine(a2x3, p.X, p.Y));
            }
            return mapped;
        }

        private static double[] Inverse2x3(double[] a2x3)
        {
            if (a2x3 == null || a2x3.Length != 6) return null;
            double a = a2x3[0], b = a2x3[1], tx = a2x3[2];
            double c = a2x3[3], d = a2x3[4], ty = a2x3[5];
            double det = a * d - b * c;
            if (Math.Abs(det) < 1e-12) return null;
            double invDet = 1.0 / det;
            return new double[] { d * invDet, -b * invDet, -(d * invDet * tx + -b * invDet * ty),
                                  -c * invDet, a * invDet, -(-c * invDet * tx + a * invDet * ty) };
        }

    }
}
