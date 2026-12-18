using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using dlcv_infer_csharp;

namespace DlcvModules
{
    /// <summary>
    /// 已读取到内存中的 .dvst / .dvso 归档包，支持自定义节点属性与上下文后通过 GraphExecutor 执行而不落盘。
    /// </summary>
    public sealed class DvsArchivePackage
    {
        private readonly JObject _pipelineJson;
        private readonly Dictionary<int, FlowModelSource> _modelSources;

        internal DvsArchivePackage(JObject pipelineJson, Dictionary<int, FlowModelSource> modelSources)
        {
            _pipelineJson = pipelineJson ?? throw new ArgumentNullException(nameof(pipelineJson));
            _modelSources = modelSources ?? new Dictionary<int, FlowModelSource>();
        }

        public JObject PipelineJson => (JObject)_pipelineJson.DeepClone();

        public List<Dictionary<string, object>> CreateNodes()
        {
            var nodesToken = _pipelineJson["nodes"] as JArray;
            if (nodesToken == null)
                throw new InvalidOperationException("Pipeline 缺少 nodes 数组");
            return nodesToken.ToObject<List<Dictionary<string, object>>>()
                ?? new List<Dictionary<string, object>>();
        }

        public bool HasModelSource(int nodeId) => _modelSources.ContainsKey(nodeId);

        /// <summary>
        /// 将归档内的内存模型数据源写入执行上下文；每次并发执行应使用独立的节点列表与上下文实例。
        /// 当无可用内存模型或全部节点被排除时，显式清空上下文中的 flow_model_sources。
        /// </summary>
        public void ApplyModelSources(ExecutionContext context, IEnumerable<int> excludedNodeIds = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (_modelSources.Count == 0)
            {
                context.Set("flow_model_sources", null);
                return;
            }

            var excluded = excludedNodeIds != null ? new HashSet<int>(excludedNodeIds) : null;
            var active = new Dictionary<int, FlowModelSource>(_modelSources.Count);
            bool hasMemorySource = false;
            foreach (KeyValuePair<int, FlowModelSource> kv in _modelSources)
            {
                if (excluded != null && excluded.Contains(kv.Key))
                {
                    // 显式排除的节点记为 null，允许 BaseModelModule 回退按覆盖后的 model_path 加载外部文件。
                    active[kv.Key] = null;
                    continue;
                }
                active[kv.Key] = kv.Value;
                if (kv.Value != null) hasMemorySource = true;
            }
            context.Set("flow_model_sources", hasMemorySource ? active : null);
        }

        /// <summary>
        /// 释放当前归档包在指定设备上缓存的内存子模型；须在对应推理与预加载均已停止后调用。
        /// 被外部路径覆盖的模型需另外通过 Utils.FreeAllModels() 释放。
        /// </summary>
        public void ReleaseBinaryModels(int deviceId = 0)
        {
            BaseModelModule.ReleaseBinaryModels(_modelSources, deviceId, null);
        }
    }

    /// <summary>
    /// 在内存中解析 .dvst 或 .dvso 归档，子模型数据不写入文件。
    /// </summary>
    public class DvsModel : FlowGraphModel
    {
        private const int MaxHeaderLength = 16 * 1024 * 1024;

        private sealed class ArchiveEntry
        {
            public string NormalizedName { get; private set; }
            public byte[] Data { get; private set; }

            public ArchiveEntry(string normalizedName, byte[] data)
            {
                NormalizedName = normalizedName;
                Data = data;
            }
        }

        public static DvsArchivePackage ReadArchivePackage(string dvsPath)
        {
            ReadArchiveData(dvsPath, out JObject pipelineJson, out Dictionary<int, FlowModelSource> modelSources);
            return new DvsArchivePackage(pipelineJson, modelSources);
        }

        public new JObject Load(string dvsPath, int deviceId = 0)
        {
            ReadArchiveData(dvsPath, out JObject pipelineJson, out Dictionary<int, FlowModelSource> modelSources);
            return LoadFromRoot(pipelineJson, deviceId, modelSources);
        }

        private static void ReadArchiveData(
            string dvsPath,
            out JObject pipelineJson,
            out Dictionary<int, FlowModelSource> modelSources)
        {
            if (string.IsNullOrWhiteSpace(dvsPath))
                throw new ArgumentException("文件路径为空", nameof(dvsPath));

            string extension = Path.GetExtension(dvsPath).ToLowerInvariant();
            if (extension == ".dvsp")
                throw new NotSupportedException("当前不支持 .dvsp 模型，请使用 .dvst 或 .dvso");
            if (extension != ".dvst" && extension != ".dvso")
                throw new ArgumentException("DvsModel 仅支持 .dvst 和 .dvso 文件", nameof(dvsPath));
            if (!File.Exists(dvsPath))
                throw new FileNotFoundException("文件不存在", dvsPath);

            Dictionary<string, ArchiveEntry> entries;
            using (var stream = new FileStream(dvsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ReadArchive(stream, out pipelineJson, out entries);
            }

            string archiveCacheKey = Guid.NewGuid().ToString("N");
            modelSources = BuildModelSources(pipelineJson, entries, archiveCacheKey);
        }

        public JObject LoadFromModelBindings(
            string sourcePath,
            JObject savedPipeline,
            JArray modelBindings,
            int deviceId)
        {
            return LoadFromModelBindings(sourcePath, savedPipeline, modelBindings, deviceId, null);
        }

        internal JObject LoadFromModelBindings(
            string sourcePath, JObject savedPipeline, JArray modelBindings, int deviceId, DllLoader ownerLoader)
        {
            if (savedPipeline == null) throw new ArgumentNullException(nameof(savedPipeline));
            if (modelBindings == null) throw new ArgumentNullException(nameof(modelBindings));

            var bindingsByNode = new Dictionary<int, int>();
            foreach (JToken token in modelBindings)
            {
                JObject binding = token as JObject;
                if (binding == null || binding["node_id"]?.Type != JTokenType.Integer ||
                    binding["model_index"]?.Type != JTokenType.Integer)
                    throw new InvalidDataException("流程模型绑定格式无效");
                int nodeId;
                int modelIndex;
                try
                {
                    nodeId = binding["node_id"].Value<int>();
                    modelIndex = binding["model_index"].Value<int>();
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException("流程模型绑定格式无效", ex);
                }
                if (nodeId < 0 || modelIndex < 0 || bindingsByNode.ContainsKey(nodeId))
                    throw new InvalidDataException("流程模型绑定索引无效");
                bindingsByNode[nodeId] = modelIndex;
            }

            JObject root = (JObject)savedPipeline.DeepClone();
            JArray nodes = root["nodes"] as JArray;
            if (nodes == null) throw new InvalidDataException("流程配置缺少 nodes 数组");
            var foundNodeIds = new HashSet<int>();
            foreach (JObject node in nodes.OfType<JObject>())
            {
                string nodeType = node["type"]?.ToString() ?? string.Empty;
                if (!nodeType.StartsWith("model/", StringComparison.OrdinalIgnoreCase)) continue;

                int nodeId = ReadNodeId(node, -1);
                if (!foundNodeIds.Add(nodeId))
                    throw new InvalidDataException("流程中存在重复模型节点编号：" + nodeId);
                int modelIndex;
                if (!bindingsByNode.TryGetValue(nodeId, out modelIndex))
                    throw new InvalidDataException("流程模型节点缺少索引绑定：" + nodeId);
                JObject properties = node["properties"] as JObject;
                if (properties == null)
                {
                    properties = new JObject();
                    node["properties"] = properties;
                }
                string modelPath = properties["model_path"]?.ToString();
                if (!string.IsNullOrWhiteSpace(modelPath))
                    properties["model_name"] = GetArchiveFileName(modelPath);
                properties["model_index"] = modelIndex;
            }
            foreach (int nodeId in bindingsByNode.Keys)
            {
                if (!foundNodeIds.Contains(nodeId))
                    throw new InvalidDataException("流程模型绑定节点不存在：" + nodeId);
            }
            // 配置检查完成后再创建借用对象；同一子模型只增加一次使用记录。
            var modelsByIndex = new Dictionary<int, Model>();
            try
            {
                foreach (int modelIndex in bindingsByNode.Values)
                {
                    if (modelsByIndex.ContainsKey(modelIndex)) continue;
                    modelsByIndex.Add(modelIndex, ownerLoader != null
                        ? Model.CreateBorrowedDvsChild(modelIndex, ownerLoader)
                        : new Model { modelIndex = modelIndex, OwnModelIndex = false });
                }
            }
            catch
            {
                foreach (Model model in modelsByIndex.Values)
                {
                    try
                    {
                        model.Dispose();
                    }
                    catch (Exception ex)
                    {
                        if (Model.EnableConsoleLog)
                            Console.WriteLine("恢复流程时释放子模型失败: " + ex);
                    }
                }
                throw;
            }
            return LoadFromRoot(root, deviceId, modelsByIndex, savedPipeline);
        }

        private static void ReadArchive(Stream stream, out JObject pipelineJson, out Dictionary<string, ArchiveEntry> entries)
        {
            byte[] magic = ReadExactBytes(stream, 3, "文件读取意外结束");
            if (magic[0] != (byte)'D' || magic[1] != (byte)'V' || magic[2] != (byte)'\n')
                throw new InvalidDataException("文件格式错误：缺少 DV 头部");

            string headerText = ReadHeaderLine(stream);
            JObject header;
            try
            {
                header = JObject.Parse(headerText);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("文件头信息损坏：JSON 无法解析", ex);
            }

            JArray fileList = header["file_list"] as JArray;
            JArray fileSize = header["file_size"] as JArray;
            if (fileList == null || fileSize == null || fileList.Count != fileSize.Count)
                throw new InvalidDataException("文件头信息损坏：file_list 或 file_size 缺失或数量不一致");

            // 先核对总长度，再按清单分配内存，避免损坏头触发超大分配。
            long remaining = stream.Length - stream.Position;
            for (int i = 0; i < fileSize.Count; i++)
            {
                long declaredSize = ReadDeclaredSize(fileSize[i], i);
                if (declaredSize > remaining)
                    throw new InvalidDataException("归档声明的文件大小超出实际剩余长度");
                remaining -= declaredSize;
            }
            if (remaining != 0)
                throw new InvalidDataException("归档实际长度与文件头声明长度不一致");

            pipelineJson = null;
            byte[] pipelineData = null;
            entries = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < fileList.Count; i++)
            {
                string entryName = fileList[i]?.Type == JTokenType.String ? fileList[i].Value<string>() : null;
                if (string.IsNullOrWhiteSpace(entryName))
                    throw new InvalidDataException($"文件头信息损坏：第 {i + 1} 个文件名不是非空字符串");

                long declaredSize = ReadDeclaredSize(fileSize[i], i);
                byte[] data = ReadExactBytes(stream, declaredSize, $"读取 {entryName} 时文件意外结束");
                string normalizedName = NormalizeArchiveName(entryName);

                if (string.Equals(normalizedName, "pipeline.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (pipelineJson != null)
                    {
                        if (!ByteArraysEqual(pipelineData, data))
                            throw new InvalidDataException("归档中存在同名但内容不同的文件：pipeline.json");
                        continue;
                    }
                    try
                    {
                        pipelineJson = JObject.Parse(Encoding.UTF8.GetString(data));
                        pipelineData = data;
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException("pipeline.json 无法解析", ex);
                    }
                    continue;
                }

                if (entries.TryGetValue(normalizedName, out ArchiveEntry existingEntry))
                {
                    if (!ByteArraysEqual(existingEntry.Data, data))
                        throw new InvalidDataException($"归档中存在同名但内容不同的文件：{entryName}");
                    continue;
                }
                entries[normalizedName] = new ArchiveEntry(normalizedName, data);
            }

            if (pipelineJson == null)
                throw new InvalidDataException("未找到 pipeline.json");
        }

        private static string ReadHeaderLine(Stream stream)
        {
            var bytes = new List<byte>();
            while (true)
            {
                int value = stream.ReadByte();
                if (value < 0)
                    throw new InvalidDataException("文件头信息损坏：JSON 头行未结束");
                if (value == '\n')
                    break;
                if (bytes.Count >= MaxHeaderLength)
                    throw new InvalidDataException("文件头信息损坏：JSON 头行过大");
                bytes.Add((byte)value);
            }
            return Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
        }

        private static long ReadDeclaredSize(JToken token, int index)
        {
            if (token == null || token.Type != JTokenType.Integer)
                throw new InvalidDataException($"文件头信息损坏：第 {index + 1} 个文件大小不是整数");

            long size;
            try
            {
                size = token.Value<long>();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"文件头信息损坏：第 {index + 1} 个文件大小超出范围", ex);
            }
            if (size < 0)
                throw new InvalidDataException($"文件头信息损坏：第 {index + 1} 个文件大小为负数");
            if (size > int.MaxValue)
                throw new InvalidDataException($"归档文件过大，无法读入内存：{size} 字节");
            return size;
        }

        private static byte[] ReadExactBytes(Stream stream, long size, string errorMessage)
        {
            byte[] data = new byte[checked((int)size)];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read <= 0)
                    throw new EndOfStreamException(errorMessage);
                offset += read;
            }
            return data;
        }

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }
            return true;
        }

        private static Dictionary<int, FlowModelSource> BuildModelSources(
            JObject pipelineJson,
            Dictionary<string, ArchiveEntry> entries,
            string archiveCacheKey)
        {
            JArray nodes = pipelineJson["nodes"] as JArray;
            if (nodes == null)
                throw new InvalidOperationException("Pipeline 缺少 nodes 数组");

            var entriesByFileName = new Dictionary<string, List<ArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (ArchiveEntry entry in entries.Values)
            {
                string fileName = GetArchiveFileName(entry.NormalizedName);
                if (!entriesByFileName.TryGetValue(fileName, out List<ArchiveEntry> sameNameEntries))
                {
                    sameNameEntries = new List<ArchiveEntry>();
                    entriesByFileName[fileName] = sameNameEntries;
                }
                sameNameEntries.Add(entry);
            }

            var sourcesByEntry = new Dictionary<string, FlowModelSource>(StringComparer.OrdinalIgnoreCase);
            var sourcesByNode = new Dictionary<int, FlowModelSource>();

            for (int i = 0; i < nodes.Count; i++)
            {
                JObject node = nodes[i] as JObject;
                if (node == null)
                    continue;

                string nodeType = node["type"]?.ToString() ?? string.Empty;
                if (!nodeType.StartsWith("model/", StringComparison.OrdinalIgnoreCase))
                    continue;

                JObject properties = node["properties"] as JObject;
                if (properties == null)
                    throw new InvalidDataException("模型节点缺少 properties");
                string originalPath = properties["model_path"]?.ToString();
                int nodeId = ReadNodeId(node, i);
                node["id"] = nodeId;
                if (string.IsNullOrWhiteSpace(originalPath))
                    throw new InvalidDataException($"模型节点 {nodeId} 缺少 model_path");

                ArchiveEntry entry = FindArchiveEntry(originalPath, entries, entriesByFileName, nodeId);
                string modelName = GetArchiveFileName(entry.NormalizedName);
                properties.Remove("model_index");
                properties["model_path_original"] = originalPath;
                properties["model_name"] = modelName;

                if (!sourcesByEntry.TryGetValue(entry.NormalizedName, out FlowModelSource source))
                {
                    string cacheKey = archiveCacheKey + "|" + entry.NormalizedName.ToLowerInvariant();
                    source = new FlowModelSource(cacheKey, modelName, entry.Data);
                    sourcesByEntry[entry.NormalizedName] = source;
                }

                if (sourcesByNode.ContainsKey(nodeId))
                    throw new InvalidDataException($"流程中存在重复模型节点编号：{nodeId}");
                sourcesByNode[nodeId] = source;
            }

            return sourcesByNode;
        }

        private static ArchiveEntry FindArchiveEntry(
            string modelPath,
            Dictionary<string, ArchiveEntry> entries,
            Dictionary<string, List<ArchiveEntry>> entriesByFileName,
            int nodeId)
        {
            string normalizedPath = NormalizeArchiveName(modelPath);
            if (entries.TryGetValue(normalizedPath, out ArchiveEntry entry))
                return entry;

            string fileName = GetArchiveFileName(normalizedPath);
            if (!entriesByFileName.TryGetValue(fileName, out List<ArchiveEntry> candidates) || candidates.Count == 0)
                throw new InvalidDataException($"模型节点 {nodeId} 引用的归档文件不存在：{modelPath}");
            if (candidates.Count > 1)
                throw new InvalidDataException($"模型节点 {nodeId} 引用的文件名不唯一：{fileName}");
            return candidates[0];
        }

        private static int ReadNodeId(JObject node, int defaultValue)
        {
            try
            {
                int nodeId = node["id"] != null ? node["id"].Value<int>() : defaultValue;
                if (nodeId < 0)
                    throw new InvalidDataException("流程模型节点缺少有效 ID");
                return nodeId;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("流程模型节点缺少有效 ID", ex);
            }
        }

        private static string NormalizeArchiveName(string name)
        {
            string normalized = (name ?? string.Empty).Trim().Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(2);
            }
            return normalized;
        }

        private static string GetArchiveFileName(string name)
        {
            string normalized = NormalizeArchiveName(name);
            int slashIndex = normalized.LastIndexOf('/');
            return slashIndex >= 0 ? normalized.Substring(slashIndex + 1) : normalized;
        }
    }
}
