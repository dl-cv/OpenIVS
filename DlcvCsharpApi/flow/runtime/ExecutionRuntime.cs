using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    internal static class FlowParallel
    {
        internal static int Degree
        {
            get
            {
                int limit = Math.Min(8, Environment.ProcessorCount), count = 0;
                try { using (var p = System.Diagnostics.Process.GetCurrentProcess()) for (ulong b = (ulong)p.ProcessorAffinity.ToInt64(); b != 0 && count < limit; b &= b - 1) count++; } catch { return limit; }
                return count == 0 ? limit : count;
            }
        }
    }

    // 每次执行独占。只借出只读矩阵，所有并行消费者汇合后统一释放。
    internal sealed class FlowMaskStore : IDisposable
    {
        private readonly List<Mat> masks = new List<Mat>();
        private bool disposed;

        internal int Add(Mat mask) => Add(mask, false);

        // 调用方移交仅含 0 和 255 的 CV_8UC1。
        internal int AddBinary(Mat mask) => Add(mask, true);

        private int Add(Mat mask, bool alreadyBinary)
        {
            lock (masks)
            {
                if (disposed) throw new ObjectDisposedException(nameof(FlowMaskStore));
                if (!alreadyBinary)
                {
                    var values = FixedStretchResizeSpec.ClassifyMask(mask);
                    if (values != FixedStretchResizeSpec.MaskValues.Binary)
                        Cv2.Threshold(mask, mask, values == FixedStretchResizeSpec.MaskValues.Unit ? 0 : 127, 255, ThresholdTypes.Binary);
                }
                masks.Add(mask);
                return masks.Count - 1;
            }
        }

        internal Mat Read(JObject det)
        {
            if (det?["_mask_id"]?.Type != JTokenType.Integer) return null;
            int id;
            try { id = (int)det["_mask_id"]; }
            catch (OverflowException) { return null; }
            return Read(id);
        }

        internal Mat Read(int id)
        {
            lock (masks) return id >= 0 && id < masks.Count ? masks[id] : null;
        }

        // 所有节点执行结束后，最后一个输出直接接管矩阵，其余输出独立持有副本。
        internal Mat TakeOrClone(int id, bool last)
        {
            lock (masks)
            {
                if (id < 0 || id >= masks.Count) return null;
                var mask = masks[id];
                if (mask == null || mask.IsDisposed || mask.Empty()) return null;
                if (!last) return mask.Clone();
                masks[id] = null;
                return mask;
            }
        }

        // 只解析流程通道的检测项。业务附加信息中的同名字段不属于掩膜协议。
        internal static void Normalize(JArray entries, FlowMaskStore store = null)
        {
            if (entries == null) return;
            foreach (var entry in entries)
            {
                if (!(entry is JObject obj)) continue;
                if (store == null) obj.Remove("_mask_id");
                if (!(obj["sample_results"] is JArray samples)) continue;
                foreach (var sample in samples)
                {
                    if (!(sample is JObject det) || det["_mask_id"] == null) continue;
                    var mask = store?.Read(det);
                    det.Remove("_mask_id");
                    if (mask != null) det["mask_rle"] = MaskRleUtils.MatToMaskInfo(mask);
                }
            }
        }

        public void Dispose()
        {
            lock (masks)
            {
                disposed = true;
                foreach (var mask in masks) mask?.Dispose();
                masks.Clear();
            }
        }
    }

    /// <summary>
    /// 轻量执行上下文：用于在执行图期间传递共享参数与回调
    /// </summary>
    public class ExecutionContext
    {
        private readonly Dictionary<string, object> _map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        internal FlowMaskStore Masks { get; set; }
        internal bool[] OwnedInputs { get; set; }
        internal bool OwnsResults { get; set; }
        internal bool KeepNativeOutputMasks { get; set; }
        internal bool DetachPublishedMasks { get; set; }

        public ExecutionContext()
        {
        }

        public T Get<T>(string key, T defaultValue = default(T))
        {
            if (key == null) return defaultValue;
            if (_map.TryGetValue(key, out object value))
            {
                try
                {
                    if (value is T t) return t;
                    return (T)Convert.ChangeType(value, typeof(T));
                }
                catch
                {
                    return defaultValue;
                }
            }
            return defaultValue;
        }

        public void Set(string key, object value)
        {
            if (key == null) return;
            _map[key] = value;
        }
    }

    /// <summary>
    /// 模块注册表：按模块类型字符串获取对应的实现类型
    /// </summary>
    public static class ModuleRegistry
    {
        private static readonly Dictionary<string, Type> _registry = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<Type, Func<int, string, Dictionary<string, object>, ExecutionContext, BaseModule>> _ctorCache =
            new ConcurrentDictionary<Type, Func<int, string, Dictionary<string, object>, ExecutionContext, BaseModule>>();

        public static void Register(string moduleType, Type moduleClass)
        {
            if (string.IsNullOrWhiteSpace(moduleType)) throw new ArgumentException("moduleType is null or empty");
            if (moduleClass == null) throw new ArgumentNullException(nameof(moduleClass));
            _registry[moduleType] = moduleClass;
        }

        public static Type Get(string moduleType)
        {
            if (string.IsNullOrWhiteSpace(moduleType)) return null;
            _registry.TryGetValue(moduleType, out Type t);
            return t;
        }

        public static BaseModule CreateInstance(
            Type moduleType,
            int nodeId,
            string title,
            Dictionary<string, object> properties,
            ExecutionContext context)
        {
            if (moduleType == null) throw new ArgumentNullException(nameof(moduleType));
            var factory = _ctorCache.GetOrAdd(moduleType, BuildFactory);
            return factory(nodeId, title, properties, context);
        }

        private static Func<int, string, Dictionary<string, object>, ExecutionContext, BaseModule> BuildFactory(Type moduleType)
        {
            ConstructorInfo ctor = moduleType.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(int), typeof(string), typeof(Dictionary<string, object>), typeof(ExecutionContext) },
                null);
            if (ctor != null && typeof(BaseModule).IsAssignableFrom(moduleType))
            {
                ParameterExpression pNodeId = Expression.Parameter(typeof(int), "nodeId");
                ParameterExpression pTitle = Expression.Parameter(typeof(string), "title");
                ParameterExpression pProps = Expression.Parameter(typeof(Dictionary<string, object>), "properties");
                ParameterExpression pContext = Expression.Parameter(typeof(ExecutionContext), "context");
                UnaryExpression body = Expression.Convert(
                    Expression.New(ctor, pNodeId, pTitle, pProps, pContext),
                    typeof(BaseModule));
                return Expression.Lambda<Func<int, string, Dictionary<string, object>, ExecutionContext, BaseModule>>(
                    body, pNodeId, pTitle, pProps, pContext).Compile();
            }
            return (nodeId, title, properties, context) =>
                (BaseModule)Activator.CreateInstance(moduleType, nodeId, title, properties, context);
        }
    }

    public static class GlobalDebug
    {
#if DEBUG
        public static bool PrintDebug { get; set; } = true;
#else
        public static bool PrintDebug { get; set; } = false;
#endif
        public static void Log(string message)
        {
            if (PrintDebug)
            {
                Console.WriteLine($"[DEBUG] {message}");
            }
        }
    }

    public sealed class FlowNodeTiming
    {
        public int NodeId { get; private set; }
        public string NodeType { get; private set; }
        public string NodeTitle { get; private set; }
        public double ElapsedMs { get; private set; }

        public FlowNodeTiming(int nodeId, string nodeType, string nodeTitle, double elapsedMs)
        {
            NodeId = nodeId;
            NodeType = nodeType ?? string.Empty;
            NodeTitle = nodeTitle ?? string.Empty;
            ElapsedMs = Math.Max(0.0, elapsedMs);
        }

        public FlowNodeTiming Clone()
        {
            return new FlowNodeTiming(NodeId, NodeType, NodeTitle, ElapsedMs);
        }
    }

    public sealed class FlowModelBatchInfo
    {
        public int NodeId { get; private set; }
        public string ModelPath { get; private set; }
        public int InputCount { get; private set; }
        public int BatchLimit { get; private set; }
        public int InferCallCount { get; private set; }
        public int MaxActualBatch { get; private set; }

        public FlowModelBatchInfo(
            int nodeId,
            string modelPath,
            int inputCount,
            int batchLimit,
            int inferCallCount,
            int maxActualBatch)
        {
            NodeId = nodeId;
            ModelPath = modelPath ?? string.Empty;
            InputCount = Math.Max(0, inputCount);
            BatchLimit = Math.Max(1, batchLimit);
            InferCallCount = Math.Max(0, inferCallCount);
            MaxActualBatch = Math.Max(0, maxActualBatch);
        }

        public FlowModelBatchInfo Clone()
        {
            return new FlowModelBatchInfo(NodeId, ModelPath, InputCount, BatchLimit, InferCallCount, MaxActualBatch);
        }
    }

    /// <summary>
    /// 线程内推理计时：用于区分 dlcv_infer 耗时与流程总耗时。
    /// 同时记录每个流程节点的耗时，便于定位 batch 退化点。
    /// </summary>
    public static class InferTiming
    {
        [ThreadStatic] private static double _currentDlcvInferMs;
        [ThreadStatic] private static double _lastDlcvInferMs;
        [ThreadStatic] private static double _lastFlowInferMs;
        [ThreadStatic] private static List<FlowNodeTiming> _currentFlowNodeTimings;
        [ThreadStatic] private static List<FlowNodeTiming> _lastFlowNodeTimings;
        [ThreadStatic] private static List<FlowModelBatchInfo> _currentFlowModelBatchInfos;
        [ThreadStatic] private static List<FlowModelBatchInfo> _lastFlowModelBatchInfos;

        public static void BeginFlowRequest()
        {
            _currentDlcvInferMs = 0.0;
            if (_currentFlowNodeTimings == null) _currentFlowNodeTimings = new List<FlowNodeTiming>();
            _currentFlowNodeTimings.Clear();
            if (_currentFlowModelBatchInfos == null) _currentFlowModelBatchInfos = new List<FlowModelBatchInfo>();
            _currentFlowModelBatchInfos.Clear();
        }

        public static void AddDlcvInferMs(double costMs)
        {
            if (costMs <= 0) return;
            _currentDlcvInferMs += costMs;
        }

        public static void AddFlowNodeMs(int nodeId, string nodeType, string nodeTitle, double costMs)
        {
            if (costMs < 0) costMs = 0.0;
            if (_currentFlowNodeTimings == null) _currentFlowNodeTimings = new List<FlowNodeTiming>();
            _currentFlowNodeTimings.Add(new FlowNodeTiming(nodeId, nodeType, nodeTitle, costMs));
        }

        public static void AddFlowModelBatchInfo(
            int nodeId,
            string modelPath,
            int inputCount,
            int batchLimit,
            int inferCallCount,
            int maxActualBatch)
        {
            if (_currentFlowModelBatchInfos == null) _currentFlowModelBatchInfos = new List<FlowModelBatchInfo>();
            _currentFlowModelBatchInfos.Add(new FlowModelBatchInfo(
                nodeId,
                modelPath,
                inputCount,
                batchLimit,
                inferCallCount,
                maxActualBatch));
        }

        public static void EndFlowRequest(double flowInferMs)
        {
            _lastDlcvInferMs = Math.Max(0.0, _currentDlcvInferMs);
            _lastFlowInferMs = Math.Max(0.0, flowInferMs);
            if (_currentFlowNodeTimings == null)
            {
                _lastFlowNodeTimings = new List<FlowNodeTiming>();
                return;
            }

            if (_lastFlowNodeTimings == null) _lastFlowNodeTimings = new List<FlowNodeTiming>();
            _lastFlowNodeTimings.Clear();
            for (int i = 0; i < _currentFlowNodeTimings.Count; i++)
            {
                var item = _currentFlowNodeTimings[i];
                if (item != null) _lastFlowNodeTimings.Add(item.Clone());
            }

            if (_lastFlowModelBatchInfos == null) _lastFlowModelBatchInfos = new List<FlowModelBatchInfo>();
            _lastFlowModelBatchInfos.Clear();
            if (_currentFlowModelBatchInfos != null)
            {
                for (int i = 0; i < _currentFlowModelBatchInfos.Count; i++)
                {
                    var item = _currentFlowModelBatchInfos[i];
                    if (item != null) _lastFlowModelBatchInfos.Add(item.Clone());
                }
            }
        }

        public static void SetDirectRequest(double inferMs)
        {
            var ms = Math.Max(0.0, inferMs);
            _lastDlcvInferMs = ms;
            _lastFlowInferMs = ms;
        }

        public static void GetLast(out double dlcvInferMs, out double flowInferMs)
        {
            dlcvInferMs = Math.Max(0.0, _lastDlcvInferMs);
            flowInferMs = Math.Max(0.0, _lastFlowInferMs);
        }

        public static List<FlowNodeTiming> GetLastFlowNodeTimings()
        {
            var result = new List<FlowNodeTiming>();
            if (_lastFlowNodeTimings == null) return result;
            for (int i = 0; i < _lastFlowNodeTimings.Count; i++)
            {
                var item = _lastFlowNodeTimings[i];
                if (item != null) result.Add(item.Clone());
            }
            return result;
        }

        public static List<FlowModelBatchInfo> GetLastFlowModelBatchInfos()
        {
            var result = new List<FlowModelBatchInfo>();
            if (_lastFlowModelBatchInfos == null) return result;
            for (int i = 0; i < _lastFlowModelBatchInfos.Count; i++)
            {
                var item = _lastFlowModelBatchInfos[i];
                if (item != null) result.Add(item.Clone());
            }
            return result;
        }
    }
}
