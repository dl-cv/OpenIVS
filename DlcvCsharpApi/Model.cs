using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using System.Net.Http;
using System.IO;
using System.Diagnostics;
using System.IO.Pipes;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Linq;
using DlcvModules;
using sntl_admin_csharp;

namespace dlcv_infer_csharp
{
    public class Model : IDisposable
    {
        public static bool EnableConsoleLog { get; set; } = true;

        private static void Log(string message)
        {
            if (EnableConsoleLog)
            {
                Console.WriteLine(message);
            }
        }

        public int modelIndex = -1;
        /// <summary>
        /// 是否持有文件加载或 DVS 登记取得的原始使用记录。
        /// 通过 CreateFromIndex 取得的使用记录由内部共享状态单独管理，并在释放时配对一次普通 free。
        /// </summary>
        public bool OwnModelIndex { get; set; } = true;

        private static readonly object s_dvtModelLoadLock = new object();

        // DVP mode fields
        private bool _isDvpMode = false;
        private bool _isDvsMode = false;
        private DlcvModules.DvsModel _dvsModel;
        private bool _isRpcMode = false;
        private string _modelPath;
        private string _serverUrl = "http://127.0.0.1:9890";
        private HttpClient _httpClient;
        private bool _disposed = false;
        private readonly string _rpcPipeName = "DlcvModelRpcPipe";
        protected DllLoader _dllLoader;
        private static readonly string[] _rpcExecutableFixedPaths = new string[]
        {
            @"C:\dlcv\Lib\site-packages\dlcvpro_infer_csharp\AIModelRPC.exe"
        };

        // 模型缓存（按模型路径+设备+模式区分）
        private static readonly Dictionary<string, int> _modelCache = new Dictionary<string, int>();
        private static readonly HashSet<string> _loadingModels = new HashSet<string>();
        private static readonly object _cacheLock = new object();
        // 当前实例对应的缓存键；仅用于 owner 释放时移除缓存条目。
        private string _cacheKey;
        private bool _cacheEnabled;

        // 缓存模型信息（加载后即读取一次）
        private JObject _cachedModelInfo = null;
        private JArray _cachedMaxShape = null;
        private int _cachedMaxBatchSize = 1;
        private int _expectedChCache = -2;
        private readonly object _batchMetaLock = new object();
        private List<JObject> _cachedSubModelBatchItems = new List<JObject>();
        private readonly object _sharedIndexLock = new object();
        private bool _sharedIndexBound;
        private string _sharedIndexType;
        private bool _ownsRegisteredDvsIndex;
        private bool _sharedIndexReady;

        public Model()
        {

        }

        public DogProvider LoadedDogProvider => _dllLoader?.LoadedDogProvider ?? DogProvider.None;
        public string LoadedNativeDllName => _dllLoader?.LoadedNativeDllName;
        internal DllLoader Loader => _dllLoader;

        public Model(string modelPath, int device_id, bool rpc_mode = false, bool enableCache = false)
        {
            _modelPath = modelPath;

            // 根据模型文件后缀判断是否使用 HTTP 模式
            if (string.IsNullOrEmpty(modelPath))
            {
                throw new ArgumentException("模型路径不能为空", nameof(modelPath));
            }

            string extension = Path.GetExtension(modelPath).ToLower();
            if (extension == ".dvsp")
            {
                throw new NotSupportedException("当前不支持 .dvsp 模型，请使用 .dvst 或 .dvso");
            }
            // DVST 由归档解析器校验文件头及声明长度，不使用普通模型的大小下限。
            if (extension != ".dvst")
                EnsureModelFileNotUndersized(modelPath);
            _isDvpMode = extension == ".dvp";
            _isDvsMode = extension == ".dvst" || extension == ".dvso";
            _isRpcMode = rpc_mode;
            // 流程对象还持有执行图和子模型，不能只缓存整体 index。
            if (_isDvsMode)
            {
                enableCache = false;
            }
            string cacheKey = BuildModelCacheKey(modelPath, device_id, _isDvpMode, _isDvsMode, _isRpcMode);

            if (enableCache)
            {
                while (true)
                {
                    lock (_cacheLock)
                    {
                        int cachedIndex;
                        if (_modelCache.TryGetValue(cacheKey, out cachedIndex))
                        {
                            modelIndex = cachedIndex;
                            _cacheKey = cacheKey;
                            _cacheEnabled = true;
                            // 缓存命中只借用已加载底层模型，不能再拥有释放权。
                            OwnModelIndex = false;
                            _dllLoader = DllLoader.Instance;
                            TryCacheModelInfo();
                            return;
                        }
                        if (!_loadingModels.Contains(cacheKey))
                        {
                            _loadingModels.Add(cacheKey);
                            break;
                        }
                    }
                    System.Threading.Thread.Sleep(10);
                }
            }

            try
            {
                if (_isDvpMode)
                {
                    // DVP 模式：使用 HTTP API
                    InitializeDvpMode(modelPath, device_id);
                }
                else if (_isDvsMode)
                {
                    InitializeDvsMode(modelPath, device_id);
                }
                else if (_isRpcMode)
                {
                    // DVO/DVT RPC模式：使用本地RPC（命名管道+共享内存）
                    InitializeRpcMode(modelPath, device_id);
                }
                else
                {
                    // DVT 模式：使用原来的 DLL 接口
                    InitializeDvtMode(modelPath, device_id);
                }

                // 模型加载成功后立即读取并缓存 model_info/max_shape/max_batch_size
                TryCacheModelInfo();

                // 使用 opt shape 预热一次，消除首次 JIT 延迟
                WarmupInfer();

                if (enableCache)
                {
                    lock (_cacheLock)
                    {
                        _modelCache[cacheKey] = modelIndex;
                        _loadingModels.Remove(cacheKey);
                    }
                    _cacheKey = cacheKey;
                    _cacheEnabled = true;
                    // 首个加载者拥有释放权；后续同键实例仅借用。
                    OwnModelIndex = true;
                }
            }
            catch
            {
                if (enableCache)
                {
                    lock (_cacheLock)
                    {
                        _loadingModels.Remove(cacheKey);
                    }
                }
                throw;
            }
        }

        private const long MinModelFileBytes = 1024L * 1024L;

        private static void EnsureModelFileNotUndersized(string modelPath)
        {
            if (!File.Exists(modelPath))
            {
                return;
            }
            long length = new FileInfo(modelPath).Length;
            if (length < MinModelFileBytes)
            {
                throw new InvalidDataException("模型文件可能已损坏或不完整（文件小于 1MB）: " + modelPath);
            }
        }

        internal Model(byte[] modelData, string modelName, int device_id)
        {
            if (modelData == null || modelData.Length == 0)
            {
                throw new ArgumentException("模型数据为空", nameof(modelData));
            }

            _modelPath = string.IsNullOrWhiteSpace(modelName) ? "memory_model" : modelName;
            InitializeDvtMode(modelData, _modelPath, device_id);
            TryCacheModelInfo();
            WarmupInfer();
        }

        private static string BuildModelCacheKey(string modelPath, int deviceId, bool isDvpMode, bool isDvsMode, bool isRpcMode)
        {
            string mode = isDvpMode ? "dvp" : (isDvsMode ? "dvs" : (isRpcMode ? "rpc" : "dvt"));
            string normalizedPath = Path.GetFullPath(modelPath).Trim().ToLowerInvariant();
            return $"{normalizedPath}|{deviceId}|{mode}";
        }

        public List<JObject> GetResolvedSubModelBatchItems()
        {
            lock (_batchMetaLock)
            {
                var subModels = new List<JObject>();
                foreach (var item in _cachedSubModelBatchItems)
                {
                    if (item != null)
                    {
                        subModels.Add((JObject)item.DeepClone());
                    }
                }
                return subModels;
            }
        }

        private void InitializeDvpMode(string modelPath, int device_id)
        {
            EnsureDvpHttpClient();

            // 检查后端服务是否启动
            if (!CheckBackendService())
            {
                // 启动后端服务
                StartBackendService();

                // 循环等待后端服务启动完成
                Log("正在等待后端服务启动...");
                WaitForBackendService();
            }

            // 加载模型到服务器
            try
            {
                var request = new
                {
                    model_path = modelPath
                };

                string jsonContent = JsonConvert.SerializeObject(request);
                var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                var response = _httpClient.PostAsync($"{_serverUrl}/load_model", content).Result;
                var responseJson = response.Content.ReadAsStringAsync().Result;

                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception($"加载模型失败: {response.StatusCode} - {responseJson}");
                }

                var resultObject = JObject.Parse(responseJson);

                if (resultObject.ContainsKey("code") &&
                    resultObject["code"].Value<string>() == "00000")
                {
                    Log($"Model load result: {resultObject}");
                    modelIndex = 1; // DVP模式设置默认值表示模型已加载

                    // 模型加载成功后，调用 /version 接口
                    CallVersionAPI();
                }
                else
                {
                    string errorCode = resultObject.ContainsKey("code") ?
                        resultObject["code"].Value<string>() : "未知错误码";
                    throw new Exception($"加载模型失败，错误码: {errorCode}，详细信息：{resultObject}");
                }
            }
            catch (Exception ex)
            {
                throw new Exception($"加载模型失败: {ex.Message}", ex);
            }
        }

        private void EnsureDvpHttpClient()
        {
            if (_httpClient == null)
            {
                _httpClient = new HttpClient();
                _httpClient.Timeout = TimeSpan.FromSeconds(30);
            }
        }

        private bool IsExternalIndexCandidate()
        {
            return !_disposed &&
                   !OwnModelIndex &&
                   modelIndex != -1 &&
                   _dvsModel == null &&
                   !_isDvpMode &&
                   !_isDvsMode &&
                   !_isRpcMode &&
                   string.IsNullOrEmpty(_modelPath);
        }

        private static void EnsureIndexCallSucceeded(JObject result, string operation)
        {
            if (result == null)
                throw new Exception(operation + "失败：返回结果为空");

            int code = result["code"] != null ? result["code"].Value<int>() : 1;
            if (code != 0)
            {
                string message = result["message"] != null ? result["message"].ToString() : "未知错误";
                throw new Exception(operation + "失败：" + message);
            }
        }

        private static void EnsureIndexStatusSucceeded(int status, string operation)
        {
            if (status != 0)
                throw new Exception(operation + "失败，status=" + status);
        }

        internal static Model CreateBorrowedDvsChild(int index, DllLoader loader)
        {
            if (loader == null) throw new ArgumentNullException(nameof(loader));
            if (index < 0 || loader.GetIndexType(index) != 1)
                throw new InvalidDataException("DVS 子模型在所属 DLL 中无效：" + index);
            return new Model
            {
                modelIndex = index,
                OwnModelIndex = false,
                _dllLoader = loader,
                _sharedIndexType = "model",
                // 外层 DVS 使用记录保护其子模型；执行对象只借用，不重复 bind。
                _sharedIndexReady = true
            };
        }

        private void EnsureExternalIndexReady()
        {
            // 全量释放可以来自另一语言；本地执行对象和元信息缓存不能证明原生 index 仍有效。
            if (_sharedIndexReady || _ownsRegisteredDvsIndex)
            {
                int expectedType = _isDvsMode ? 2 : 1;
                if (_dllLoader == null || _dllLoader.GetIndexType(modelIndex) != expectedType)
                    throw new InvalidOperationException("共享 index 已释放或类型不一致: " + modelIndex);
                return;
            }
            if (!IsExternalIndexCandidate())
                return;

            lock (_sharedIndexLock)
            {
                if (_sharedIndexReady || !IsExternalIndexCandidate())
                    return;

                int externalIndex = modelIndex;
                DllLoader loader = _dllLoader;
                DlcvModules.DvsModel restoredDvs = null;
                bool bindingAdded = false;
                string indexType = _sharedIndexType;
                try
                {
                    if (loader == null)
                    {
                        loader = DllLoader.ResolveSharedIndexLoader(externalIndex, out indexType);
                        _dllLoader = loader;
                        _sharedIndexType = indexType;
                    }
                    if (!string.Equals(indexType, "model", StringComparison.Ordinal) &&
                        !string.Equals(indexType, "dvs", StringComparison.Ordinal))
                    {
                        throw new Exception("不支持的 index 类型: " + (indexType ?? "空"));
                    }

                    loader.EnsureSharedIndexSupport(indexType);
                    EnsureIndexStatusSucceeded(loader.BindIndex(externalIndex), "绑定 index");
                    bindingAdded = true;
                    _sharedIndexBound = true;

                    if (string.Equals(indexType, "dvs", StringComparison.Ordinal))
                    {
                        JObject dvsInfo = ValidateDvsDescriptor(loader.GetDvsModel(externalIndex), externalIndex);
                        string modelPath = dvsInfo["model_path"].ToString();
                        int deviceId = dvsInfo["device_id"].Value<int>();
                        JObject savedPipeline = (JObject)dvsInfo["pipeline"];
                        JArray modelBindings = (JArray)dvsInfo["model_bindings"];

                        restoredDvs = new DlcvModules.DvsModel();
                        JObject report = restoredDvs.LoadFromModelBindings(
                            modelPath,
                            (JObject)savedPipeline.DeepClone(),
                            (JArray)modelBindings.DeepClone(),
                            deviceId,
                            loader);
                        int code = report != null && report["code"] != null ? report["code"].Value<int>() : 1;
                        if (code != 0)
                        {
                            string message = report != null && report["message"] != null
                                ? report["message"].ToString()
                                : "未知错误";
                            throw new Exception("恢复 DVS 失败：" + message);
                        }

                        _dvsModel = restoredDvs;
                        restoredDvs = null;
                        _modelPath = modelPath;
                        _isDvsMode = true;
                    }

                    _sharedIndexReady = true;
                    TryCacheModelInfo();
                }
                catch
                {
                    try { restoredDvs?.Dispose(); } catch { }
                    if (bindingAdded && loader != null)
                    {
                        try { loader.FreeModelIndex(externalIndex); }
                        catch (Exception ex) { LogReleaseFailure("[CreateFromIndex] 恢复失败后释放 index 失败", ex); }
                    }
                    _sharedIndexBound = false;
                    _sharedIndexReady = false;
                    _dvsModel = null;
                    _isDvsMode = false;
                    throw;
                }
            }
        }

        private static JObject ValidateDvsDescriptor(JObject descriptor, int expectedIndex)
        {
            EnsureIndexCallSucceeded(descriptor, "获取 DVS 信息");
            if (!string.Equals(descriptor["resource_type"]?.ToString(), "dvs", StringComparison.Ordinal))
                throw new InvalidDataException("DVS 信息中的 resource_type 无效");
            if (descriptor["model_index"]?.Type != JTokenType.Integer ||
                descriptor["model_index"].Value<long>() != expectedIndex)
                throw new InvalidDataException("DVS 信息中的 model_index 无效");
            if (descriptor["schema_version"]?.Type != JTokenType.Integer ||
                descriptor["schema_version"].Value<long>() != 1)
                throw new InvalidDataException("DVS 信息中的 schema_version 无效");
            string dvsType = descriptor["dvs_type"]?.Type == JTokenType.String
                ? descriptor["dvs_type"].ToString()
                : null;
            if (dvsType != "dvst" && dvsType != "dvso")
                throw new InvalidDataException("DVS 信息中的 dvs_type 无效");
            if (descriptor["model_path"]?.Type != JTokenType.String)
                throw new InvalidDataException("DVS 信息中的 model_path 无效");
            if (descriptor["device_id"]?.Type != JTokenType.Integer)
                throw new InvalidDataException("DVS 信息中的 device_id 无效");
            long deviceId = descriptor["device_id"].Value<long>();
            if (deviceId < -1 || deviceId > int.MaxValue)
                throw new InvalidDataException("DVS 信息中的 device_id 超出范围");
            if (!(descriptor["pipeline"] is JObject))
                throw new InvalidDataException("DVS 信息缺少 pipeline");
            if (!(descriptor["model_bindings"] is JArray bindings))
                throw new InvalidDataException("DVS 信息缺少 model_bindings");
            if (descriptor["provider"] != null)
                throw new InvalidDataException("DVS 信息不应包含 provider");

            var nodeIds = new HashSet<int>();
            foreach (JToken token in bindings)
            {
                JObject binding = token as JObject;
                if (binding == null || binding["node_id"]?.Type != JTokenType.Integer ||
                    binding["model_index"]?.Type != JTokenType.Integer)
                    throw new InvalidDataException("DVS 模型绑定格式无效");
                long nodeIdValue = binding["node_id"].Value<long>();
                long modelIndexValue = binding["model_index"].Value<long>();
                if (nodeIdValue < 0 || nodeIdValue > int.MaxValue ||
                    modelIndexValue < 0 || modelIndexValue > int.MaxValue)
                    throw new InvalidDataException("DVS 模型绑定超出范围");
                if (!nodeIds.Add((int)nodeIdValue))
                    throw new InvalidDataException("DVS 模型绑定存在重复 node_id");
            }
            return descriptor;
        }

        private void InitializeDvsMode(string modelPath, int device_id)
        {
            _dvsModel = new DlcvModules.DvsModel();
            try
            {
                var report = _dvsModel.Load(modelPath, device_id);
                int code = report != null && report["code"] != null ? (int)report["code"] : 1;
                if (code != 0)
                {
                    string msg = report != null ? report.ToString() : "Unknown error";
                    throw new Exception("DVS 模型加载失败:\n" + msg);
                }

                string sourcePath = Path.GetFullPath(modelPath);
                string dvsType = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
                JObject registrationPipeline = _dvsModel.GetRegistrationPipeline();
                JArray modelBindings = _dvsModel.GetModelBindings();
                if (modelBindings == null)
                    throw new Exception("登记 DVS 失败：缺少模型绑定数组");

                _dllLoader = ResolveDvsRegistrationLoader(_dvsModel, modelBindings);
                _dllLoader.EnsureDvsRegistrationSupport();
                var descriptor = new JObject
                {
                    ["schema_version"] = 1,
                    ["dvs_type"] = dvsType,
                    ["model_path"] = sourcePath,
                    ["device_id"] = device_id,
                    ["pipeline"] = registrationPipeline,
                    ["model_bindings"] = modelBindings
                };
                modelIndex = _dllLoader.RegisterDvsModel(descriptor.ToString(Formatting.None));
                if (modelIndex < 0)
                    throw new Exception("登记 DVS 失败");
                _ownsRegisteredDvsIndex = true;
                _sharedIndexType = "dvs";
                _sharedIndexReady = true;
            }
            catch (Exception ex)
            {
                if (_ownsRegisteredDvsIndex && modelIndex >= 0 && _dllLoader != null)
                {
                    try { _dllLoader.FreeModelIndex(modelIndex); } catch { }
                }
                _ownsRegisteredDvsIndex = false;
                modelIndex = -1;
                _dvsModel.Dispose();
                _dvsModel = null;
                throw new Exception($"加载 DVS 模型失败: {ex.Message}", ex);
            }
        }

        private static DllLoader ResolveDvsRegistrationLoader(DlcvModules.DvsModel dvsModel, JArray modelBindings)
        {
            if (dvsModel == null) throw new ArgumentNullException(nameof(dvsModel));
            DllLoader selectedLoader = null;
            foreach (JToken token in modelBindings)
            {
                JObject binding = token as JObject;
                if (binding == null || binding["model_index"] == null)
                    throw new InvalidDataException("DVS 模型绑定格式无效");

                int childModelIndex = binding["model_index"].Value<int>();
                DllLoader childLoader = dvsModel.GetLoadedModelLoader(childModelIndex);
                if (childLoader == null)
                    throw new InvalidDataException("DVS 模型节点缺少加载 DLL: " + childModelIndex);
                if (selectedLoader != null && !object.ReferenceEquals(selectedLoader, childLoader))
                    throw new InvalidDataException("DVS 中的模型节点不能混用推理 DLL");
                selectedLoader = childLoader;
            }
            return selectedLoader ?? DllLoader.GetSingleLoadedLoaderForDvsRegistration();
        }

        private void InitializeDvtMode(string modelPath, int device_id)
        {
            var config = new JObject
            {
                ["model_path"] = modelPath,
                ["device_id"] = device_id
            };

            LoadDvtModel(modelPath, config, "加载模型失败");
        }

        private void InitializeDvtMode(byte[] modelData, string modelName, int device_id)
        {
            var config = new JObject
            {
                ["device_id"] = device_id
            };

            LoadDvtModel(modelData, modelName, config, "加载模型失败");
        }

        protected void LoadDvtModel(string modelPath, JObject config, string failureMessagePrefix)
        {
            lock (s_dvtModelLoadLock)
            {
                _dllLoader = DllLoader.GetForModel(modelPath);
                if (_dllLoader == null || _dllLoader.dlcv_load_model == null)
                {
                    throw new Exception("未检测到授权");
                }

                var setting = new JsonSerializerSettings() { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii };

                string jsonStr = JsonConvert.SerializeObject(config, setting);

                IntPtr resultPtr = _dllLoader.dlcv_load_model(jsonStr);
                try
                {
                    var resultJson = Marshal.PtrToStringAnsi(resultPtr);
                    var resultObject = JObject.Parse(resultJson);

                    Log("Model load result: " + resultObject.ToString());
                    if (resultObject.ContainsKey("model_index"))
                    {
                        modelIndex = resultObject["model_index"].Value<int>();
                    }
                    else
                    {
                        throw new Exception(failureMessagePrefix + "：" + resultObject.ToString());
                    }
                }
                finally
                {
                    if (resultPtr != IntPtr.Zero)
                    {
                        _dllLoader.dlcv_free_result(resultPtr);
                    }
                }
            }
        }

        private void LoadDvtModel(byte[] modelData, string modelName, JObject config, string failureMessagePrefix)
        {
            _dllLoader = DllLoader.ForModel(modelData, modelName);
            if (_dllLoader == null || _dllLoader.dlcv_load_model_binary == null)
            {
                throw new NotSupportedException("当前推理组件不支持从内存加载模型");
            }

            var setting = new JsonSerializerSettings() { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii };
            string jsonStr = JsonConvert.SerializeObject(config, setting);

            GCHandle modelHandle = default(GCHandle);
            IntPtr resultPtr = IntPtr.Zero;
            try
            {
                modelHandle = GCHandle.Alloc(modelData, GCHandleType.Pinned);
                UIntPtr modelSize = new UIntPtr((ulong)modelData.LongLength);
                resultPtr = _dllLoader.dlcv_load_model_binary(
                    modelHandle.AddrOfPinnedObject(),
                    modelSize,
                    jsonStr);
            }
            finally
            {
                if (modelHandle.IsAllocated)
                {
                    modelHandle.Free();
                }
            }

            try
            {
                if (resultPtr == IntPtr.Zero)
                {
                    throw new Exception(failureMessagePrefix + "：底层未返回加载结果");
                }

                string resultJson = Marshal.PtrToStringAnsi(resultPtr);
                JObject resultObject = JObject.Parse(resultJson);
                Log("Model load result: " + resultObject.ToString());
                if (resultObject.ContainsKey("model_index"))
                {
                    modelIndex = resultObject["model_index"].Value<int>();
                }
                else
                {
                    throw new Exception(failureMessagePrefix + "：" + resultObject.ToString());
                }
            }
            finally
            {
                if (resultPtr != IntPtr.Zero)
                {
                    _dllLoader.dlcv_free_result(resultPtr);
                }
            }
        }

        /// <summary>
        /// 检查后端服务是否已启动
        /// </summary>
        /// <returns>服务是否可用</returns>
        private bool CheckBackendService()
        {
            try
            {
                EnsureDvpHttpClient();
                var response = _httpClient.GetAsync($"{_serverUrl}/docs").GetAwaiter().GetResult();
                return response.IsSuccessStatusCode;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 启动后端服务程序
        /// </summary>
        private void StartBackendService()
        {
            try
            {
                string backendExePath = @"C:\dlcv\Lib\site-packages\dlcv_test\DLCV Test.exe";

                if (!File.Exists(backendExePath))
                {
                    throw new FileNotFoundException($"找不到后端服务程序: {backendExePath}");
                }

                var processStartInfo = new ProcessStartInfo
                {
                    FileName = backendExePath,
                    Arguments = "--keep_alive",
                    WorkingDirectory = Path.GetDirectoryName(backendExePath),
                    UseShellExecute = true,
                    CreateNoWindow = false
                };

                Process.Start(processStartInfo);
                Log($"已启动后端推理服务: {backendExePath}");
            }
            catch (Exception ex)
            {
                throw new Exception($"启动后端服务失败: {ex.Message}", ex);
            }
        }

        // ===== RPC 本地服务支持 =====
        private void InitializeRpcMode(string modelPath, int device_id)
        {
            // 确保服务可用
            if (!CheckRpcService())
            {
                StartRpcService();
                WaitForRpcService();
            }

            // 加载模型
            var req = new JObject
            {
                ["action"] = "load_model",
                ["model_path"] = modelPath,
                ["device_id"] = device_id
            };
            var resp = SendRpc(req);
            if (resp == null || !(resp["ok"]?.Value<bool>() ?? false))
            {
                string err = resp != null ? resp["error"]?.ToString() : "rpc_no_response";
                throw new Exception($"RPC 加载模型失败: {err}");
            }
            modelIndex = 1; // 标记为已加载
        }

        private bool CheckRpcService()
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", _rpcPipeName, PipeDirection.InOut, PipeOptions.None))
                {
                    client.Connect(200);
                    using (var writer = new StreamWriter(client, new UTF8Encoding(false), 8192, true) { AutoFlush = true })
                    using (var reader = new StreamReader(client, Encoding.UTF8, false, 8192, true))
                    {
                        var ping = new JObject { ["action"] = "ping" };
                        writer.WriteLine(ping.ToString(Formatting.None));
                        var line = reader.ReadLine();
                        if (string.IsNullOrEmpty(line)) return false;
                        var resp = JObject.Parse(line);
                        return resp["pong"]?.Value<bool>() ?? false;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private void StartRpcService()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var candidates = new List<string>
                {
                    Path.Combine(baseDir, "AIModelRPC.exe")
                };

                // 仅按固定列表顺序追加
                candidates.AddRange(_rpcExecutableFixedPaths);

                var orderedUnique = candidates
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Trim())
                    .Distinct()
                    .ToList();

                string exePath = orderedUnique.FirstOrDefault(File.Exists);
                if (string.IsNullOrEmpty(exePath))
                {
                    throw new FileNotFoundException("找不到 AIModelRPC.exe 文件。尝试路径: " + string.Join(" | ", orderedUnique));
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
                Log($"已启动 AIModelRPC 服务: {exePath}");
            }
            catch (Exception ex)
            {
                throw new Exception($"启动 AIModelRPC 失败: {ex.Message}", ex);
            }
        }

        private void WaitForRpcService()
        {
            const int maxWaitMs = 15000;
            const int stepMs = 200;
            int waited = 0;
            while (waited < maxWaitMs)
            {
                if (CheckRpcService()) return;
                System.Threading.Thread.Sleep(stepMs);
                waited += stepMs;
            }
            throw new Exception("等待RPC服务启动超时");
        }

        private JObject SendRpc(JObject req, int timeoutMs = 300000)
        {
            using (var client = new NamedPipeClientStream(".", _rpcPipeName, PipeDirection.InOut, PipeOptions.None))
            {
                client.Connect(timeoutMs);
                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 8192, true) { AutoFlush = true })
                using (var reader = new StreamReader(client, Encoding.UTF8, false, 8192, true))
                {
                    writer.WriteLine(req.ToString(Formatting.None));
                    string line = reader.ReadLine();
                    if (line == null)
                    {
                        throw new Exception("RPC通信失败：未收到任何响应（line为null）");
                    }
                    if (string.IsNullOrEmpty(line)) return null;
                    return JObject.Parse(line);
                }
            }
        }

        /// <summary>
        /// 调用后端服务的 /version 接口
        /// </summary>
        private void CallVersionAPI()
        {
            try
            {
                EnsureDvpHttpClient();
                var response = _httpClient.GetAsync($"{_serverUrl}/version").GetAwaiter().GetResult();
                var responseJson = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (response.IsSuccessStatusCode)
                {
                    Log($"后端版本信息: {responseJson}");
                }
                else
                {
                    Log($"获取版本信息失败: {response.StatusCode} - {responseJson}");
                }
            }
            catch (Exception ex)
            {
                Log($"调用版本接口失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 等待后端服务启动完成
        /// </summary>
        private void WaitForBackendService()
        {
            const int maxWaitTime = 30; // 最大等待30秒
            const double checkInterval = 0.2;
            double waitedTime = 0;

            while (waitedTime < maxWaitTime)
            {
                if (CheckBackendService())
                {
                    Log("后端服务已启动，继续加载模型...");
                    return;
                }

                Log($"等待后端服务启动中... ({waitedTime + checkInterval}/{maxWaitTime}秒)");
                System.Threading.Thread.Sleep((int)(checkInterval * 1000));
                waitedTime += checkInterval;
            }

            throw new Exception($"等待后端服务启动超时（{maxWaitTime}秒），请检查后端服务是否正常启动");
        }

        ~Model()
        {
            Dispose(false);
        }

        public void FreeModel()
        {
            _expectedChCache = -2;

            if (!OwnModelIndex)
            {
                lock (_sharedIndexLock)
                {
                    int index = modelIndex;
                    DllLoader loader = _dllLoader;
                    DlcvModules.DvsModel dvsModel = _dvsModel;
                    try
                    {
                        try
                        {
                            dvsModel?.Dispose();
                        }
                        catch (Exception ex)
                        {
                            LogReleaseFailure("[FreeModel][Shared] 释放 DVS 执行对象失败", ex);
                        }

                        if (_sharedIndexBound && index >= 0)
                        {
                            ReleaseModelIndex(loader, index, "[FreeModel][Shared]");
                        }
                    }
                    finally
                    {
                        ClearReleasedModelState();
                    }
                }
                return;
            }

            int ownedIndex = modelIndex;
            DllLoader ownedLoader = _dllLoader;
            DlcvModules.DvsModel ownedDvsModel = _dvsModel;
            try
            {
                try
                {
                    RemoveFromModelCache();
                }
                catch (Exception ex)
                {
                    LogReleaseFailure("[FreeModel] 清理模型缓存失败", ex);
                }

                if (_isDvsMode)
                {
                    try
                    {
                        ownedDvsModel?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        LogReleaseFailure("[FreeModel][DVS] 释放 DVS 执行对象失败", ex);
                    }

                    if (_ownsRegisteredDvsIndex && ownedIndex >= 0)
                    {
                        ReleaseModelIndex(ownedLoader, ownedIndex, "[FreeModel][DVS]");
                    }
                    Log("[FreeModel][DVS] 本地状态已清理");
                }
                else if (ownedIndex < 0)
                {
                    Log("[FreeModel] modelIndex 为 -1，无需释放");
                }
                else if (_isDvpMode)
                {
                    try
                    {
                        EnsureDvpHttpClient();
                        var request = new { model_index = ownedIndex };
                        var content = new StringContent(JsonConvert.SerializeObject(request), Encoding.UTF8, "application/json");
                        var response = _httpClient.PostAsync($"{_serverUrl}/free_model", content).Result;
                        response.EnsureSuccessStatusCode();
                        Log($"[FreeModel][DVP] HTTP 释放，状态: {response.StatusCode}");
                    }
                    catch (Exception ex)
                    {
                        LogReleaseFailure("[FreeModel][DVP] 释放失败", ex);
                    }
                }
                else if (_isRpcMode)
                {
                    try
                    {
                        var req = new JObject { ["action"] = "free_model", ["model_path"] = _modelPath };
                        var response = SendRpc(req);
                        if (response == null || !(response["ok"]?.Value<bool>() ?? false))
                        {
                            string error = response != null ? response["error"]?.ToString() : "rpc_no_response";
                            Log("[FreeModel][RPC] 释放失败: " + error);
                        }
                        else
                        {
                            Log("[FreeModel][RPC] RPC 模型已释放");
                        }
                    }
                    catch (Exception ex)
                    {
                        LogReleaseFailure("[FreeModel][RPC] 释放失败", ex);
                    }
                }
                else
                {
                    ReleaseModelIndex(ownedLoader, ownedIndex, "[FreeModel][DVT]");
                }
            }
            finally
            {
                ClearReleasedModelState();
            }
        }

        private static void ReleaseModelIndex(DllLoader loader, int index, string operation)
        {
            try
            {
                if (loader == null)
                    throw new InvalidOperationException("模型缺少所属 DLL");
                JObject result = loader.FreeModelIndex(index);
                int code = result != null && result["code"] != null ? result["code"].Value<int>() : 1;
                if (code != 0)
                {
                    string message = result != null && result["message"] != null
                        ? result["message"].ToString()
                        : "底层未返回错误说明";
                    Log(operation + " 释放失败: " + message);
                }
            }
            catch (Exception ex)
            {
                LogReleaseFailure(operation + " 释放失败", ex);
            }
        }

        private static void LogReleaseFailure(string operation, Exception ex)
        {
            Log(operation + ": " + ex);
        }

        private void ClearReleasedModelState()
        {
            modelIndex = -1;
            OwnModelIndex = true;
            _expectedChCache = -2;
            _dvsModel = null;
            _sharedIndexBound = false;
            _sharedIndexType = null;
            _ownsRegisteredDvsIndex = false;
            _sharedIndexReady = false;
            _dllLoader = null;
            _cachedModelInfo = null;
            _cachedMaxShape = null;
            _cachedMaxBatchSize = 1;
            lock (_batchMetaLock)
            {
                _cachedSubModelBatchItems.Clear();
            }
            _cacheKey = null;
            _cacheEnabled = false;
            _modelPath = null;
            _isDvpMode = false;
            _isDvsMode = false;
            _isRpcMode = false;
        }

        protected void TryCacheModelInfo()
        {
            try
            {
                JObject modelInfo = null;
                if (_isDvpMode)
                {
                    modelInfo = GetModelInfoDvp();
                }
                else if (_isDvsMode)
                {
                    modelInfo = _dvsModel != null ? _dvsModel.GetCompatibleModelInfo() : null;
                }
                else if (_isRpcMode)
                {
                    var req = new JObject
                    {
                        ["action"] = "get_model_info",
                        ["model_path"] = _modelPath
                    };
                    var resp = SendRpc(req);
                    if (resp != null && (resp["ok"]?.Value<bool>() ?? false))
                    {
                        modelInfo = resp["model_info"] as JObject;
                    }
                }
                else
                {
                    modelInfo = GetModelInfoDvt();
                }

                if (modelInfo != null)
                {
                    modelInfo = ApplyOcrModelInfoFilter(modelInfo);
                    UpdateModelMetaCache(_isDvsMode ? PrepareDvsCacheInfo(modelInfo) : modelInfo);
                }
            }
            catch
            {
                // 缓存失败不影响模型可用性
            }
        }

        private static JArray ReadMaxShapeToken(JToken token)
        {
            var obj = token as JObject;
            if (obj == null) return null;
            var maxShape = obj["max_shape"] as JArray;
            return maxShape != null && maxShape.Count > 0 ? maxShape : null;
        }

        private static JArray ExtractMaxShapeFromModelInfo(JObject modelInfoRoot)
        {
            if (modelInfoRoot == null) return null;
            var modelInfo = modelInfoRoot["model_info"] as JObject;
            if (modelInfo == null) return null;
            var inputShapes = modelInfo["input_shapes"] as JObject;
            if (inputShapes == null) return null;

            // 优先 input_shapes.input.max_shape
            var preferred = ReadMaxShapeToken(inputShapes["input"]);
            if (preferred != null) return preferred;

            // 退回第一个输入张量的 max_shape
            foreach (var kv in inputShapes)
            {
                var fallback = ReadMaxShapeToken(kv.Value);
                if (fallback != null) return fallback;
            }
            return null;
        }

        private static int ParseMaxBatchSize(JArray maxShape)
        {
            if (maxShape == null || maxShape.Count == 0) return 1;
            try
            {
                int v = maxShape[0].Value<int>();
                return Math.Max(1, v);
            }
            catch
            {
                return 1;
            }
        }

        private static int ParsePositiveIntToken(JToken token)
        {
            if (token == null) return 0;
            try
            {
                int v = token.Value<int>();
                return v > 0 ? v : 0;
            }
            catch
            {
                try
                {
                    if (int.TryParse(token.ToString(), out int parsed) && parsed > 0)
                    {
                        return parsed;
                    }
                }
                catch
                {
                }
                return 0;
            }
        }

        private static string NormalizeDisplayName(string rawNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(rawNameOrPath))
            {
                return string.Empty;
            }

            string text = rawNameOrPath.Trim();
            try
            {
                if (text.IndexOf('\\') >= 0 || text.IndexOf('/') >= 0)
                {
                    string fileName = Path.GetFileName(text);
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        return fileName;
                    }
                }
            }
            catch
            {
            }

            return text;
        }

        private static void AddUniqueSubModelItem(List<JObject> subModelItems, string nameOrPath, JArray maxShape, int maxBatchSize)
        {
            if (subModelItems == null)
            {
                return;
            }

            string name = NormalizeDisplayName(nameOrPath);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = "未命名模型";
            }

            var shape = maxShape != null ? (JArray)maxShape.DeepClone() : null;
            int shapeBatch = ParseMaxBatchSize(shape);
            int resolvedBatch = Math.Max(1, Math.Max(maxBatchSize, shapeBatch));

            string key = name + "|" + (shape != null ? shape.ToString(Formatting.None) : "null");
            foreach (var existed in subModelItems)
            {
                if (existed == null) continue;
                string existedName = (string)existed["name"] ?? string.Empty;
                var existedShape = existed["max_shape"] as JArray;
                string existedKey = existedName + "|" + (existedShape != null ? existedShape.ToString(Formatting.None) : "null");
                if (string.Equals(key, existedKey, StringComparison.Ordinal))
                {
                    return;
                }
            }

            var item = new JObject
            {
                ["name"] = name,
                ["max_shape"] = shape,
                ["max_batch_size"] = resolvedBatch
            };
            subModelItems.Add(item);
        }

        private static JArray ParseMaxShapeToken(JToken maxShapeToken)
        {
            if (maxShapeToken == null) return null;

            if (maxShapeToken is JArray arr && arr.Count > 0)
            {
                return (JArray)arr.DeepClone();
            }

            if (maxShapeToken.Type == JTokenType.String)
            {
                try
                {
                    var parsed = JArray.Parse(maxShapeToken.Value<string>());
                    if (parsed.Count > 0)
                    {
                        return parsed;
                    }
                }
                catch
                {
                }
            }
            return null;
        }

        private static void CollectBatchCandidatesFromToken(JToken token, List<int> candidates)
        {
            if (token == null || candidates == null) return;

            if (token is JObject obj)
            {
                foreach (var prop in obj.Properties())
                {
                    string key = prop.Name ?? string.Empty;
                    var value = prop.Value;

                    if (string.Equals(key, "max_batch_size", StringComparison.OrdinalIgnoreCase))
                    {
                        int batch = ParsePositiveIntToken(value);
                        if (batch > 0 && !candidates.Contains(batch))
                        {
                            candidates.Add(batch);
                        }
                    }
                    else if (string.Equals(key, "max_shape", StringComparison.OrdinalIgnoreCase))
                    {
                        var shape = ParseMaxShapeToken(value);
                        if (shape != null && shape.Count > 0)
                        {
                            int batch = ParsePositiveIntToken(shape[0]);
                            if (batch > 0 && !candidates.Contains(batch))
                            {
                                candidates.Add(batch);
                            }
                        }
                    }

                    CollectBatchCandidatesFromToken(value, candidates);
                }
                return;
            }

            if (token is JArray jarr)
            {
                foreach (var item in jarr)
                {
                    CollectBatchCandidatesFromToken(item, candidates);
                }
            }
        }

        private static void CollectBatchCandidatesFromLoadedMeta(JObject modelInfoRoot, List<int> candidates, List<JObject> subModelItems)
        {
            if (modelInfoRoot == null || candidates == null) return;
            var loadedMeta = modelInfoRoot["loaded_model_meta"] as JArray;
            if (loadedMeta == null || loadedMeta.Count == 0) return;

            foreach (var token in loadedMeta)
            {
                var obj = token as JObject;
                if (obj == null) continue;

                int maxBatchSize = ParsePositiveIntToken(obj["max_batch_size"]);
                var maxShape = ParseMaxShapeToken(obj["max_shape"]);

                if (maxBatchSize > 0 && !candidates.Contains(maxBatchSize))
                {
                    candidates.Add(maxBatchSize);
                }
                if (maxShape != null && maxShape.Count > 0)
                {
                    int shapeBatch = ParsePositiveIntToken(maxShape[0]);
                    if (shapeBatch > 0 && !candidates.Contains(shapeBatch))
                    {
                        candidates.Add(shapeBatch);
                    }
                }

                string name = (string)obj["model_name"]
                    ?? (string)obj["model_path_original"]
                    ?? (string)obj["model_path"]
                    ?? (string)obj["title"]
                    ?? string.Empty;
                AddUniqueSubModelItem(subModelItems, name, maxShape, maxBatchSize);
            }
        }

        private void UpdateModelMetaCache(JObject modelInfo)
        {
            _cachedModelInfo = modelInfo != null ? (JObject)modelInfo.DeepClone() : null;
            var maxShape = ExtractMaxShapeFromModelInfo(_cachedModelInfo);
            _cachedMaxShape = maxShape != null ? (JArray)maxShape.DeepClone() : null;

            int parsedByMaxShape = ParseMaxBatchSize(_cachedMaxShape);
            var parsedCandidates = new List<int>();
            var parsedSubModelItems = new List<JObject>();

            // flow/dvs：优先用加载期收集到的子模型信息。
            CollectBatchCandidatesFromLoadedMeta(_cachedModelInfo, parsedCandidates, parsedSubModelItems);

            // 非 flow 或 flow 信息缺失时，回退到通用扫描。
            if (parsedCandidates.Count == 0)
            {
                CollectBatchCandidatesFromToken(_cachedModelInfo, parsedCandidates);
            }

            int parsedByModelInfo = 1;
            if (parsedCandidates.Count > 0)
            {
                int minGtOne = parsedCandidates.Where(x => x > 1).DefaultIfEmpty(0).Min();
                if (minGtOne > 1)
                {
                    parsedByModelInfo = minGtOne;
                }
                else
                {
                    int anyPositive = parsedCandidates.DefaultIfEmpty(0).Min();
                    parsedByModelInfo = anyPositive > 0 ? anyPositive : 1;
                }
            }

            int parsedBatch = Math.Max(parsedByMaxShape, parsedByModelInfo);

            // 修复：避免后续一次信息不全的刷新把正确 batch（>1）覆盖回 1。
            if (parsedBatch > 1)
            {
                _cachedMaxBatchSize = parsedBatch;
            }
            else if (_cachedMaxBatchSize <= 1)
            {
                _cachedMaxBatchSize = 1;
            }

            lock (_batchMetaLock)
            {
                _cachedSubModelBatchItems = parsedSubModelItems
                    .Where(x => x != null)
                    .Select(x => (JObject)x.DeepClone())
                    .ToList();
                if (_cachedSubModelBatchItems.Count == 0)
                {
                    AddUniqueSubModelItem(_cachedSubModelBatchItems, _modelPath, _cachedMaxShape, _cachedMaxBatchSize);
                }
            }

            _expectedChCache = -2;
        }

        private static bool IsLikelySpatialDim(int v)
        {
            return v >= 8 && v <= 65536;
        }

        private static int ReadJsonIntLike(JToken v, int dv)
        {
            if (v == null) return dv;
            try
            {
                if (v.Type == JTokenType.Integer) return v.Value<int>();
                if (v.Type == JTokenType.Float) return (int)Math.Round(v.Value<double>());
                if (v.Type == JTokenType.String) return int.Parse(v.Value<string>(), System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
            }
            return dv;
        }

        private static int InferChannelCountFromMaxShape(JArray shapeArr)
        {
            if (shapeArr == null || shapeArr.Count == 0) return 0;
            int n = shapeArr.Count;
            if (n >= 4)
            {
                int d1 = ReadJsonIntLike(shapeArr[1], -1);
                int d2 = ReadJsonIntLike(shapeArr[2], -1);
                int d3 = ReadJsonIntLike(shapeArr[3], -1);
                if (IsLikelySpatialDim(d2) && IsLikelySpatialDim(d3))
                {
                    if (d1 == 1 || d1 == 3) return d1;
                }
                int d0 = ReadJsonIntLike(shapeArr[0], -1);
                if (IsLikelySpatialDim(d0) && IsLikelySpatialDim(d1))
                {
                    if (d3 == 1 || d3 == 3) return d3;
                }
            }
            if (n == 3)
            {
                int d0 = ReadJsonIntLike(shapeArr[0], -1);
                int d1 = ReadJsonIntLike(shapeArr[1], -1);
                int d2 = ReadJsonIntLike(shapeArr[2], -1);
                if ((d0 == 1 || d0 == 3) && IsLikelySpatialDim(d1) && IsLikelySpatialDim(d2))
                    return d0;
                if (IsLikelySpatialDim(d0) && IsLikelySpatialDim(d1) && (d2 == 1 || d2 == 3))
                    return d2;
            }
            return 0;
        }

        private static JObject FindInputShapesObject(JObject root)
        {
            if (root == null) return null;
            if (root["model_info"] is JObject mi)
            {
                if (mi["input_shapes"] is JObject ish) return ish;
                if (mi["model_info"] is JObject inner && inner["input_shapes"] is JObject ish2) return ish2;
            }
            if (root["input_shapes"] is JObject ish3) return ish3;
            return null;
        }

        private static int ParseInputChFromModelInfo(JObject modelInfoRoot)
        {
            JObject shapes = FindInputShapesObject(modelInfoRoot);
            if (shapes == null) return 0;

            int TryInputDesc(JToken inputDesc)
            {
                var jo = inputDesc as JObject;
                if (jo == null) return 0;
                var ms = jo["max_shape"] as JArray;
                if (ms == null) return 0;
                int ch = InferChannelCountFromMaxShape(ms);
                return (ch == 1 || ch == 3) ? ch : 0;
            }

            int directCh = TryInputDesc(shapes);
            if (directCh != 0) return directCh;
            if (shapes["input"] != null)
            {
                int ch = TryInputDesc(shapes["input"]);
                if (ch != 0) return ch;
            }
            foreach (var prop in shapes.Properties())
            {
                int ch = TryInputDesc(prop.Value);
                if (ch != 0) return ch;
            }
            return 0;
        }

        private static MatType Mat8UTypeForChannels(int ch)
        {
            switch (ch)
            {
                case 1: return MatType.CV_8UC1;
                case 2: return MatType.CV_8UC2;
                case 3: return MatType.CV_8UC3;
                case 4: return MatType.CV_8UC4;
                default: return MatType.CV_8UC1;
            }
        }

        private static Mat ConvertMatDepthTo8U(Mat src, List<Mat> disposables)
        {
            if (src == null || src.Empty()) return src;
            int ch = src.Channels();
            MatType targetT = Mat8UTypeForChannels(ch);
            MatType st = src.Type();
            if (st == targetT)
                return src;

            Mat dst = new Mat();
            MatType depth = st.Depth;
            int targetRtype = targetT.ToInt32();
            if (depth == MatType.CV_16U)
            {
                src.ConvertTo(dst, targetT, 1.0 / 256.0);
            }
            else if (depth == MatType.CV_8S || depth == MatType.CV_16S)
            {
                Cv2.Normalize(src, dst, 0, 255, NormTypes.MinMax, targetRtype);
            }
            else if (depth == MatType.CV_32F || depth == MatType.CV_64F)
            {
                Cv2.MinMaxLoc(src, out double min, out double max);
                if (max <= 1.0 + 1e-6 && min >= -1e-6)
                    src.ConvertTo(dst, targetT, 255.0);
                else
                    Cv2.Normalize(src, dst, 0, 255, NormTypes.MinMax, targetRtype);
            }
            else
            {
                src.ConvertTo(dst, targetT);
            }

            disposables.Add(dst);
            return dst;
        }

        private static Mat ConvertMatChannels(Mat src, int expectedChannels, List<Mat> disposables)
        {
            if (src == null || src.Empty()) return src;
            if (expectedChannels != 1 && expectedChannels != 3) return src;

            int srcChannels = src.Channels();
            if (srcChannels == expectedChannels) return src;

            Mat converted = null;
            try
            {
                if (expectedChannels == 3)
                {
                    if (srcChannels == 1)
                    {
                        converted = new Mat();
                        Cv2.CvtColor(src, converted, ColorConversionCodes.GRAY2RGB);
                    }
                    else if (srcChannels == 4)
                    {
                        converted = new Mat();
                        Cv2.CvtColor(src, converted, ColorConversionCodes.BGRA2RGB);
                    }
                }
                else if (expectedChannels == 1)
                {
                    if (srcChannels == 3)
                    {
                        converted = new Mat();
                        Cv2.CvtColor(src, converted, ColorConversionCodes.RGB2GRAY);
                    }
                    else if (srcChannels == 4)
                    {
                        converted = new Mat();
                        Cv2.CvtColor(src, converted, ColorConversionCodes.BGRA2GRAY);
                    }
                }

                if (converted == null || converted.Empty())
                {
                    converted?.Dispose();
                    return src;
                }

                disposables.Add(converted);
                return converted;
            }
            catch
            {
                converted?.Dispose();
                throw;
            }
        }

        private int ResolveEffectiveInputCh()
        {
            if (_expectedChCache != -2)
                return (_expectedChCache == -1) ? 3 : _expectedChCache;
            try
            {
                if (modelIndex < 0 && !_isDvsMode && !_isDvpMode && !_isRpcMode)
                {
                    _expectedChCache = -1;
                    return 3;
                }
                if (_isDvsMode && (_dvsModel == null || !_dvsModel.IsLoaded))
                {
                    _expectedChCache = -1;
                    return 3;
                }
                int p = ParseInputChFromModelInfo(_cachedModelInfo);
                if (p == 1 || p == 3)
                {
                    _expectedChCache = p;
                    return p;
                }
            }
            catch
            {
            }
            _expectedChCache = -1;
            return 3;
        }

        private static bool TryExtractSpatialDims(JArray shape, out int h, out int w)
        {
            h = 0; w = 0;
            if (shape == null || shape.Count == 0) return false;
            int n = shape.Count;
            if (n >= 4)
            {
                int d1 = ReadJsonIntLike(shape[1], -1);
                int d2 = ReadJsonIntLike(shape[2], -1);
                int d3 = ReadJsonIntLike(shape[3], -1);
                if (IsLikelySpatialDim(d2) && IsLikelySpatialDim(d3))
                {
                    h = d2; w = d3; return true;
                }
                int d0 = ReadJsonIntLike(shape[0], -1);
                if (IsLikelySpatialDim(d0) && IsLikelySpatialDim(d1))
                {
                    h = d1; w = d2; return true;
                }
            }
            if (n == 3)
            {
                int d0 = ReadJsonIntLike(shape[0], -1);
                int d1 = ReadJsonIntLike(shape[1], -1);
                int d2 = ReadJsonIntLike(shape[2], -1);
                if ((d0 == 1 || d0 == 3) && IsLikelySpatialDim(d1) && IsLikelySpatialDim(d2))
                {
                    h = d1; w = d2; return true;
                }
                if (IsLikelySpatialDim(d0) && IsLikelySpatialDim(d1) && (d2 == 1 || d2 == 3))
                {
                    h = d0; w = d1; return true;
                }
            }
            return false;
        }

        private static JArray ExtractShapeForWarmup(JObject modelInfoRoot)
        {
            if (modelInfoRoot == null) return null;
            var shapes = FindInputShapesObject(modelInfoRoot);
            if (shapes == null) return null;
            JToken inputDesc = shapes["input"];
            if (inputDesc == null) return null;

            if (inputDesc is JObject inputObj)
            {
                if (inputObj["opt_shape"] is JArray optShape && optShape.Count > 0)
                    return (JArray)optShape.DeepClone();
                if (inputObj["max_shape"] is JArray maxShape && maxShape.Count > 0)
                    return (JArray)maxShape.DeepClone();
            }

            if (inputDesc is JArray arr && arr.Count > 0)
                return (JArray)arr.DeepClone();

            return null;
        }

        protected void WarmupInfer()
        {
            try
            {
                // 仅对本地加载成功的模型做预热
                if (modelIndex < 0 && !_isDvsMode)
                    return;

                int ch = ResolveEffectiveInputCh();
                if (ch != 1 && ch != 3)
                    return;

                var shape = ExtractShapeForWarmup(_cachedModelInfo);
                int h = 0, w = 0;
                if (!TryExtractSpatialDims(shape, out h, out w) || h <= 0 || w <= 0)
                    return;

                using (var warmupImg = new Mat(h, w, Mat8UTypeForChannels(ch), Scalar.All(0)))
                {
                    var p = new JObject
                    {
                        ["threshold"] = 0.5,
                        ["with_mask"] = false,
                        ["batch_size"] = 1
                    };
                    var result = InferBatch(new List<Mat> { warmupImg }, p);
                    if (result.SampleResults != null)
                    {
                        foreach (var sr in result.SampleResults)
                        {
                            if (sr.Results != null)
                            {
                                foreach (var obj in sr.Results)
                                {
                                    try { obj.Mask?.Dispose(); } catch { }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // 预热失败不影响模型可用性
            }
        }

        private static Mat PrepareInferImage(Mat src, int expectedChannels, List<Mat> disposables, bool preserveGray16)
        {
            if (src == null || src.Empty()) return src;
            // 非线性预处理需要原始灰度值，位深和通道由模型内处理器转换。
            if (preserveGray16 && src.Type() == MatType.CV_16UC1) return src;
            Mat normalizedDepth = ConvertMatDepthTo8U(src, disposables);
            return ConvertMatChannels(normalizedDepth, expectedChannels, disposables);
        }

        private List<Mat> PrepareInferImages(IList<Mat> images, out List<Mat> disposables)
        {
            disposables = new List<Mat>();
            if (images == null) return null;
            int expCh = ResolveEffectiveInputCh();
            int ec = (expCh == 1 || expCh == 3) ? expCh : 3;
            var list = new List<Mat>(images.Count);
            foreach (var img in images)
            {
                bool preserveGray16 = false;
                if (img != null && img.Type() == MatType.CV_16UC1)
                {
                    var pipeline = _cachedModelInfo?["pipeline"] as JArray;
                    preserveGray16 = _isDvsMode || (pipeline != null && pipeline.Any(step =>
                        step is JObject && (string)step["type"] == "ImagePreprocess"));
                }
                list.Add(PrepareInferImage(img, ec, disposables, preserveGray16));
            }
            return list;
        }

        private static void DisposeTempMats(List<Mat> disposables)
        {
            if (disposables == null) return;
            foreach (var m in disposables)
            {
                try
                {
                    m?.Dispose();
                }
                catch
                {
                }
            }
        }

        public JObject GetCachedModelInfo()
        {
            return _cachedModelInfo != null ? (JObject)_cachedModelInfo.DeepClone() : null;
        }

        public JArray GetCachedMaxShape()
        {
            return _cachedMaxShape != null ? (JArray)_cachedMaxShape.DeepClone() : null;
        }

        public int GetMaxBatchSize()
        {
            return Math.Max(1, _cachedMaxBatchSize);
        }

        /// <summary>
        /// 过滤OCR模型信息，移除不需要的字段
        /// </summary>
        /// <param name="modelInfo">原始OCR模型信息</param>
        /// <returns>过滤后的OCR模型信息</returns>
        private JObject FilterOcrModelInfo(JObject modelInfo)
        {
            if (modelInfo == null)
                return modelInfo;

            // 创建副本以避免修改原始对象
            var filteredInfo = (JObject)modelInfo.DeepClone();

            // 移除指定字段
            var fieldsToRemove = new[] { "character", "dict", "classes" };

            foreach (var field in fieldsToRemove)
            {
                if (filteredInfo.ContainsKey(field))
                {
                    filteredInfo.Remove(field);
                }
            }

            return filteredInfo;
        }

        private JObject ApplyOcrModelInfoFilter(JObject modelInfo)
        {
            if (modelInfo == null || !modelInfo.ContainsKey("model_info"))
                return modelInfo;

            var realModelInfo = modelInfo["model_info"] as JObject;
            var taskTypeToken = realModelInfo != null ? realModelInfo["task_type"] : null;
            string taskType = taskTypeToken != null ? taskTypeToken.Value<string>() : null;
            if (taskType == "OCR")
            {
                modelInfo["model_info"] = FilterOcrModelInfo(realModelInfo);
            }
            return modelInfo;
        }

        public JObject GetModelInfo()
        {
            EnsureExternalIndexReady();
            JObject modelInfo = null;
            if (_isDvpMode)
            {
                modelInfo = GetModelInfoDvp();
            }
            else if (_isDvsMode)
            {
                modelInfo = _dvsModel.GetCompatibleModelInfo();
            }
            else if (_isRpcMode)
            {
                var req = new JObject
                {
                    ["action"] = "get_model_info",
                    ["model_path"] = _modelPath
                };
                var resp = SendRpc(req);
                if (resp == null || !(resp["ok"]?.Value<bool>() ?? false))
                {
                    string err = resp != null ? resp["error"]?.ToString() : "rpc_no_response";
                    throw new Exception($"获取模型信息失败: {err}");
                }
                modelInfo = (JObject)resp["model_info"];
            }
            else
            {
                modelInfo = GetModelInfoDvt();
            }
            // 过滤OCR模型信息，移除不需要的字段
            modelInfo = ApplyOcrModelInfoFilter(modelInfo);
            UpdateModelMetaCache(_isDvsMode ? PrepareDvsCacheInfo(modelInfo) : modelInfo);
            return modelInfo;
        }

        private JObject PrepareDvsCacheInfo(JObject modelInfo)
        {
            if (modelInfo == null || _dvsModel == null) return modelInfo;
            var cacheInfo = (JObject)modelInfo.DeepClone();
            try
            {
                var loadedMeta = _dvsModel.GetLoadedModelMeta();
                if (loadedMeta != null && loadedMeta.Count > 0)
                {
                    cacheInfo["loaded_model_meta"] = loadedMeta;
                }
            }
            catch
            {
            }
            return cacheInfo;
        }

        /// <summary>
        /// 返回 DVST/DVSO 的完整流程信息及所有子模型信息。
        /// </summary>
        public JObject GetDvsModelInfo()
        {
            EnsureExternalIndexReady();
            if (!_isDvsMode)
            {
                throw new InvalidOperationException("GetDvsModelInfo 仅支持 DVST 或 DVSO 模型");
            }
            if (_dvsModel == null || _dllLoader == null)
            {
                throw new InvalidOperationException("DVS 模型尚未加载");
            }

            JObject result = ValidateDvsDescriptor(_dllLoader.GetDvsModel(modelIndex), modelIndex);
            JObject runtimeInfo = _dvsModel.GetDvsModelInfo();
            foreach (string key in new[]
            {
                "loaded_model_meta", "model_info", "input_model_node_id", "output_model_node_id"
            })
            {
                if (runtimeInfo[key] != null)
                    result[key] = runtimeInfo[key].DeepClone();
            }
            return result;
        }

        private JObject GetModelInfoDvp()
        {
            try
            {
                EnsureDvpHttpClient();
                var request = new
                {
                    model_path = _modelPath
                };

                string jsonContent = JsonConvert.SerializeObject(request);
                var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                var response = _httpClient.PostAsync($"{_serverUrl}/get_model_info", content).Result;
                var responseJson = response.Content.ReadAsStringAsync().Result;

                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception($"获取模型信息失败: {response.StatusCode} - {responseJson}");
                }

                var resultObject = JObject.Parse(responseJson);
                //Log($"Model info: {resultObject}");
                return resultObject;
            }
            catch (Exception ex)
            {
                throw new Exception($"获取模型信息失败: {ex.Message}", ex);
            }
        }

        private JObject GetModelInfoDvt()
        {
            var config = new JObject
            {
                ["model_index"] = modelIndex
            };

            string jsonStr = config.ToString();
            IntPtr resultPtr = _dllLoader.dlcv_get_model_info(jsonStr);
            try
            {
                var resultJson = Marshal.PtrToStringAnsi(resultPtr);
                var resultObject = JObject.Parse(resultJson);
                if (resultObject["code"]?.Type == JTokenType.Integer &&
                    resultObject["code"].Value<int>() == 0)
                {
                    resultObject["model_index"] = modelIndex;
                }

                //Log("Model info: " + resultObject.ToString());
                return resultObject;
            }
            finally
            {
                if (resultPtr != IntPtr.Zero)
                {
                    _dllLoader.dlcv_free_result(resultPtr);
                }
            }
        }

        // 内部通用推理方法，处理单张或多张图像
        public Tuple<JObject, IntPtr> InferInternal(List<Mat> images, JObject params_json)
        {
            EnsureExternalIndexReady();
            if (images == null)
                throw new ArgumentNullException(nameof(images));

            List<Mat> disposables = new List<Mat>();
            List<Mat> normalized;
            try
            {
                normalized = PrepareInferImages(images, out disposables);
            }
            catch
            {
                DisposeTempMats(disposables);
                throw;
            }

            try
            {
                if (_isDvpMode)
                {
                    return InferInternalDvp(normalized, params_json);
                }
                if (_isDvsMode)
                {
                    return _dvsModel.InferInternal(normalized, params_json);
                }
                if (_isRpcMode)
                {
                    return InferInternalRpc(normalized, params_json);
                }
                return InferInternalDvt(normalized, params_json);
            }
            finally
            {
                DisposeTempMats(disposables);
            }
        }

        private Tuple<JObject, IntPtr> InferInternalRpc(List<Mat> images, JObject params_json)
        {
            // 仅支持单张图像；多张时逐张合并
            var allResults = new JArray();
            foreach (var image in images)
            {
                if (image == null || image.Empty())
                {
                    allResults.Add(new JObject { ["results"] = new JArray() });
                    continue;
                }

                Mat mat = image;
                if (!mat.IsContinuous()) mat = image.Clone();

                int width = mat.Width, height = mat.Height, channels = mat.Channels();
                string token = Guid.NewGuid().ToString("N");
                string mmfName = "DlcvModelMmf_" + token;

                int bytes = width * height * channels;
                using (var mmf = MemoryMappedFile.CreateNew(mmfName, bytes))
                using (var accessor = mmf.CreateViewAccessor(0, bytes, MemoryMappedFileAccess.Write))
                {
                    // 将Mat数据写入MMF
                    byte[] buffer = new byte[bytes];
                    System.Runtime.InteropServices.Marshal.Copy(mat.Data, buffer, 0, bytes);
                    accessor.WriteArray(0, buffer, 0, bytes);

                    var req = new JObject
                    {
                        ["action"] = "infer",
                        ["model_path"] = _modelPath,
                        ["mmf_token"] = token,
                        ["width"] = width,
                        ["height"] = height,
                        ["channels"] = channels,
                    };
                    if (params_json != null)
                    {
                        req["params_json"] = params_json;
                    }

                    var resp = SendRpc(req);
                    if (resp == null || !(resp["ok"]?.Value<bool>() ?? false))
                    {
                        string err = resp != null ? resp["error"]?.ToString() : "rpc_no_response";
                        throw new Exception($"RPC 推理失败: {err}");
                    }
                    var resultObj = (JObject)resp["result"];

                    // 如果包含mask的mmf引用，在本地转回Mat以保持一致
                    var firstSample = resultObj["sample_results"][0]["results"] as JArray;
                    if (firstSample != null)
                    {
                        foreach (JObject o in firstSample)
                        {
                            if ((o["with_mask"]?.Value<bool>() ?? false) && o["mask"] is JObject mj)
                            {
                                string mtoken = mj.Value<string>("mmf_token");
                                int mw = mj.Value<int>("width");
                                int mh = mj.Value<int>("height");
                                if (!string.IsNullOrEmpty(mtoken) && mw > 0 && mh > 0)
                                {
                                    string mmfName2 = "DlcvModelMask_" + mtoken;
                                    try
                                    {
                                        using (var mmf2 = MemoryMappedFile.OpenExisting(mmfName2, MemoryMappedFileRights.Read))
                                        using (var acc2 = mmf2.CreateViewAccessor(0, mw * mh, MemoryMappedFileAccess.Read))
                                        {
                                            byte[] mBuf = new byte[mw * mh];
                                            acc2.ReadArray(0, mBuf, 0, mBuf.Length);
                                            using (var view = Mat.FromPixelData(mh, mw, MatType.CV_8UC1, mBuf))
                                            {
                                                // 为了统一，mask不在json里返回，后续 ParseToStructResult 会按DVP/DVT分支处理
                                                // 这里先替换成占位，客户端最终不使用此字段
                                            }
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                    }

                    allResults.Add(new JObject { ["results"] = firstSample ?? new JArray() });
                }
                if (!ReferenceEquals(mat, image)) mat.Dispose();
            }

            var merged = new JObject { ["sample_results"] = new JArray() };
            foreach (JObject sr in allResults)
            {
                ((JArray)merged["sample_results"]).Add(new JObject { ["results"] = sr["results"] });
            }
            return new Tuple<JObject, IntPtr>(merged, IntPtr.Zero);
        }

        private Tuple<JObject, IntPtr> InferInternalDvp(List<Mat> images, JObject params_json)
        {
            try
            {
                EnsureDvpHttpClient();
                // DVP 模式只支持单张图片，如果有多张图片需要分别处理
                var allResults = new List<JObject>();

                foreach (var image in images)
                {
                    if (image.Empty())
                        throw new ArgumentException("图像列表中包含空图像");

                    byte[] imageBytes = image.ToBytes(".png");
                    string base64Image = Convert.ToBase64String(imageBytes);

                    // 创建推理请求，添加 return_polygon=true 参数
                    var request = new JObject
                    {
                        ["img"] = base64Image,
                        ["model_path"] = _modelPath,
                        ["return_polygon"] = true
                    };

                    // 如果提供了参数JSON，合并到request
                    if (params_json != null)
                    {
                        foreach (var param in params_json)
                        {
                            request[param.Key] = param.Value;
                        }
                    }

                    string jsonContent = JsonConvert.SerializeObject(request);
                    var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                    var response = _httpClient.PostAsync($"{_serverUrl}/api/inference", content).Result;
                    var responseJson = response.Content.ReadAsStringAsync().Result;

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new Exception($"推理失败: {response.StatusCode} - {responseJson}");
                    }

                    var resultObject = JObject.Parse(responseJson);
                    allResults.Add(resultObject);
                }

                // 将多个结果合并为统一格式
                var mergedResult = new JObject();
                var sampleResults = new JArray();

                foreach (var result in allResults)
                {
                    var sampleResult = new JObject();
                    sampleResult["results"] = result["results"];
                    sampleResults.Add(sampleResult);
                }

                mergedResult["sample_results"] = sampleResults;

                // DVP 模式返回空指针，不需要释放
                return new Tuple<JObject, IntPtr>(mergedResult, IntPtr.Zero);
            }
            catch (AggregateException ae)
            {
                var innerException = ae.Flatten().InnerException ?? ae;
                throw new Exception($"DVP 推理失败: {innerException.Message}", innerException);
            }
            catch (Exception ex)
            {
                throw new Exception($"DVP 推理失败: {ex.Message}", ex);
            }
        }

        private Tuple<JObject, IntPtr> InferInternalDvt(List<Mat> images, JObject params_json)
        {
            var imageInfoList = new JArray();
            var processImages = new List<Tuple<Mat, bool>>();

            try
            {
                // 处理所有图像
                foreach (var image in images)
                {
                    // 检查图像是否连续，如果不连续则创建连续副本
                    Mat processImage = image;
                    bool needDispose = false;
                    if (!image.IsContinuous())
                    {
                        processImage = image.Clone();
                        needDispose = true;
                    }

                    processImages.Add(new Tuple<Mat, bool>(processImage, needDispose));

                    int width = processImage.Width;
                    int height = processImage.Height;
                    int channels = processImage.Channels();

                    var imageInfo = new JObject
                    {
                        ["width"] = width,
                        ["height"] = height,
                        ["channels"] = channels,
                        ["image_ptr"] = (ulong)processImage.Data.ToInt64()
                    };
                    if (processImage.Type() == MatType.CV_16UC1)
                        imageInfo["dtype"] = "uint16";

                    imageInfoList.Add(imageInfo);
                }

                // 创建推理请求
                var inferRequest = new JObject
                {
                    ["model_index"] = modelIndex,
                    ["image_list"] = imageInfoList
                };

                // 如果提供了参数JSON，合并到inferRequest
                if (params_json != null)
                {
                    foreach (var param in params_json)
                    {
                        inferRequest[param.Key] = param.Value;
                    }
                }

                string taskType = _cachedModelInfo?["model_info"]?["task_type"]?.Value<string>();
                if ((taskType == "分类" || taskType == "cls") &&
                    (inferRequest["threshold"] == null || inferRequest["threshold"].Type == JTokenType.Null))
                {
                    inferRequest["threshold"] = 0.0;
                }

                // JSON 序列化
                string jsonStr = inferRequest.ToString(Formatting.None);

                // C API 调用
                IntPtr resultPtr = _dllLoader.dlcv_infer(jsonStr);
                try
                {
                    // 结果反序列化
                    var resultJson = Marshal.PtrToStringAnsi(resultPtr);
                    JObject resultObject = JObject.Parse(resultJson);

                    // 检查是否返回错误
                    if (resultObject["code"] != null && resultObject["code"].Value<int>() != 0)
                    {
                        throw new Exception("Inference failed: " + resultObject["message"]);
                    }

                    // 成功时将结果指针交由调用方释放
                    var ownedResultPtr = resultPtr;
                    resultPtr = IntPtr.Zero;
                    return new Tuple<JObject, IntPtr>(resultObject, ownedResultPtr);
                }
                finally
                {
                    // 反序列化或错误检查异常时仍需释放原生结果
                    if (resultPtr != IntPtr.Zero)
                    {
                        _dllLoader.dlcv_free_model_result(resultPtr);
                    }
                }
            }
            finally
            {
                // 释放所有临时创建的图像资源
                foreach (var pair in processImages)
                {
                    if (pair.Item2) // 如果需要释放
                    {
                        pair.Item1.Dispose();
                    }
                }
            }
        }

        // 处理推理结果到CSharpResult对象
        public Utils.CSharpResult ParseToStructResult(JObject resultObject)
        {
            return ParseToStructResultInternal(resultObject, false);
        }

        private static List<double> ReadBbox(JToken token)
        {
            if (token is JArray array)
            {
                var values = new List<double>(array.Count);
                for (int i = 0; i < array.Count; i++)
                {
                    var value = array[i];
                    // 非普通数值沿用 Json.NET 的转换及异常语义。
                    if (!(value is JValue scalar) || !(scalar.Value is double || scalar.Value is long))
                        return array.ToObject<List<double>>();
                    values.Add(value.Value<double>());
                }
                return values;
            }
            return token?.ToObject<List<double>>() ?? new List<double>();
        }

        internal Utils.CSharpResult ParseToStructResultInternal(JObject resultObject, bool preserveOriginalMask, bool includeJsonText = true)
        {
            // 解析 json 结果
            var sampleResults = new List<Utils.CSharpSampleResult>();
            var sampleResultsArray = resultObject["sample_results"] as JArray;

            foreach (var sampleResult in sampleResultsArray)
            {
                var results = new List<Utils.CSharpObjectResult>();
                var resultsArray = sampleResult["results"] as JArray;

                foreach (JObject result in resultsArray)
                {
                    var categoryId = result["category_id"]?.Value<int>() ?? 0;
                    var categoryName = result["category_name"]?.Value<string>() ?? "";
                    var score = result["score"]?.Value<float>() ?? 0.0f;
                    var areaToken = result["area"];
                    bool hasArea = areaToken != null && areaToken.Type != JTokenType.Null;
                    var area = hasArea ? areaToken.Value<float>() : 0.0f;

                    var bbox = ReadBbox(result["bbox"]);

                    // DVP模式下bbox格式是[x1,y1,x2,y2]，需要转换为[x,y,w,h]
                    if (_isDvpMode && bbox != null && bbox.Count == 4)
                    {
                        double x1 = bbox[0];
                        double y1 = bbox[1];
                        double x2 = bbox[2];
                        double y2 = bbox[3];
                        bbox = new List<double> { x1, y1, x2 - x1, y2 - y1 };
                    }

                    // 补充逻辑：如果是DVP模式且bbox无效，尝试从polygon计算bbox
                    if (_isDvpMode && (bbox == null || bbox.Count < 4) && result.ContainsKey("polygon"))
                    {
                        var poly = result["polygon"] as JArray;
                        if (poly != null && poly.Count > 0)
                        {
                            double minX = double.MaxValue, minY = double.MaxValue;
                            double maxX = double.MinValue, maxY = double.MinValue;
                            bool hasPoints = false;

                            foreach (var pointArray in poly)
                            {
                                if (pointArray is JArray point && point.Count >= 2)
                                {
                                    double px = point[0].Value<double>();
                                    double py = point[1].Value<double>();
                                    if (px < minX) minX = px;
                                    if (px > maxX) maxX = px;
                                    if (py < minY) minY = py;
                                    if (py > maxY) maxY = py;
                                    hasPoints = true;
                                }
                            }

                            if (hasPoints)
                            {
                                bbox = new List<double> { minX, minY, maxX - minX, maxY - minY };
                            }
                        }
                    }

                    bool withBbox = result.ContainsKey("with_bbox")
                        ? (result["with_bbox"]?.Type == JTokenType.Boolean && result["with_bbox"].Value<bool>())
                        : bbox.Count >= 4;

                    var withMask = result["with_mask"]?.Type == JTokenType.Boolean && result["with_mask"].Value<bool>();
                    Mat mask_img = null;

                    if (withMask)
                    {
                        if (_isDvpMode && result.ContainsKey("polygon"))
                        {
                            // DVP 模式：从 polygon 数据生成 mask，使用转换后的bbox
                            mask_img = CreateMaskFromPolygon(result["polygon"] as JArray, bbox);
                        }
                        else if (!_isDvpMode && result["mask"] is JObject mask)
                        {
                            // DVT / RPC 模式：统一校验宽高整数范围与乘积上限，优先支持 MMF 传输，其次指针。
                            bool TryDims(out int mw, out int mh)
                            {
                                mw = mh = 0; var wt = mask["width"]; var ht = mask["height"];
                                long wv = wt?.Type == JTokenType.Integer && long.TryParse(wt.ToString(), out long w) ? w : 0;
                                long hv = ht?.Type == JTokenType.Integer && long.TryParse(ht.ToString(), out long h) ? h : 0;
                                if (wv <= 0 || hv <= 0 || wv > int.MaxValue || hv > int.MaxValue || wv > int.MaxValue / hv) return false;
                                mw = (int)wv; mh = (int)hv; return true;
                            }
                            if (mask.ContainsKey("mmf_token"))
                            {
                                string mtoken = mask["mmf_token"]?.Type == JTokenType.String ? mask["mmf_token"].Value<string>() : null;
                                if (!string.IsNullOrEmpty(mtoken) && TryDims(out int mask_width, out int mask_height))
                                {
                                    string mmfName2 = "DlcvModelMask_" + mtoken;
                                    try
                                    {
                                        using (var mmf2 = MemoryMappedFile.OpenExisting(mmfName2, MemoryMappedFileRights.Read))
                                        using (var acc2 = mmf2.CreateViewAccessor(0, (long)mask_width * mask_height, MemoryMappedFileAccess.Read))
                                        {
                                            byte[] mBuf = new byte[mask_width * mask_height];
                                            acc2.ReadArray(0, mBuf, 0, mBuf.Length);
                                            using (var view = Mat.FromPixelData(mask_height, mask_width, MatType.CV_8UC1, mBuf))
                                            {
                                                mask_img = view.Clone();
                                            }
                                        }
                                    }
                                    catch { }
                                }
                            }
                            else
                            {
                                var pt = mask["mask_ptr"];
                                long ptr = pt?.Type == JTokenType.Integer && long.TryParse(pt.ToString(), out long pv) ? pv : 0;
                                if (ptr > 0 && TryDims(out int mw, out int mh))
                                {
                                    using (var view = Mat.FromPixelData(mh, mw, MatType.CV_8UC1, new IntPtr(ptr)))
                                        mask_img = view.Clone();
                                }
                            }
                        }
                    }

                    if (mask_img == null || mask_img.Empty()) { if (mask_img == null) mask_img = new Mat(); withMask = false; }
                    // 流程后处理需要 DVT 的原始像素网格，普通推理仍按 bbox 尺寸缩放。
                    if (!preserveOriginalMask && !_isDvpMode && !mask_img.Empty() && bbox != null && bbox.Count >= 4)
                    {
                        int bboxW = (int)bbox[2];
                        int bboxH = (int)bbox[3];
                        if (bboxW > 0 && bboxH > 0 && (mask_img.Width != bboxW || mask_img.Height != bboxH))
                        {
                            using (var original = mask_img)
                            {
                                mask_img = new Mat();
                                Cv2.Resize(original, mask_img, new Size(bboxW, bboxH), 0, 0, InterpolationFlags.Nearest);
                            }
                        }
                    }

                    if (!hasArea && !mask_img.Empty())
                    {
                        area = Cv2.CountNonZero(mask_img);
                    }

                    // 补充逻辑：如果bbox无效但有mask，尝试从mask计算bbox
                    if ((bbox == null || bbox.Count < 4) && !mask_img.Empty())
                    {
                        // 寻找非零像素
                        using (Mat points = new Mat())
                        {
                            Cv2.FindNonZero(mask_img, points);
                            if (points.Rows > 0 || points.Cols > 0)
                            {
                                Rect rect = Cv2.BoundingRect(points);
                                bbox = new List<double> { rect.X, rect.Y, rect.Width, rect.Height };
                                withBbox = true;
                            }
                        }
                    }

                    bool withAngle = false;
                    float angle = -100;

                    // JSON 字段读取
                    if (result.ContainsKey("with_angle") && (result["with_angle"]?.Value<bool>() ?? false))
                    {
                        withAngle = true;
                        if (result.ContainsKey("angle"))
                        {
                            angle = result["angle"]?.Value<float>() ?? -100f;
                        }
                    }

                    // DVP
                    if (!withAngle && bbox != null && bbox.Count == 5)
                    {
                        withAngle = true;
                        angle = (float)bbox[4];
                    }

                    var extraInfo = result["extra_info"] as JObject;

                    var objectResult = new Utils.CSharpObjectResult(categoryId, categoryName, score, area, bbox,
                        withMask, mask_img, withBbox, withAngle, angle, extraInfo);
                    results.Add(objectResult);
                }

                var sampleResultObj = new Utils.CSharpSampleResult(results);
                sampleResults.Add(sampleResultObj);
            }

            return new Utils.CSharpResult(sampleResults, includeJsonText ? resultObject.ToString(Formatting.Indented) : null);
        }

        /// <summary>
        /// 从多边形数据创建mask图像
        /// </summary>
        /// <param name="polygonArray">多边形点集</param>
        /// <param name="bbox">边界框信息 [x, y, w, h]</param>
        /// <returns>生成的mask图像</returns>
        private Mat CreateMaskFromPolygon(JArray polygonArray, List<double> bbox)
        {
            if (polygonArray == null || polygonArray.Count == 0 || bbox == null || bbox.Count < 4)
            {
                return new Mat();
            }

            try
            {
                // 解析边界框 [x, y, w, h]
                int x = (int)bbox[0];
                int y = (int)bbox[1];
                int width = (int)bbox[2];
                int height = (int)bbox[3];

                if (width <= 0 || height <= 0)
                {
                    return new Mat();
                }

                // 创建mask图像
                Mat mask = Mat.Zeros(height, width, MatType.CV_8UC1);

                // 解析多边形点
                var points = new List<Point>();
                foreach (var pointArray in polygonArray)
                {
                    if (pointArray is JArray point && point.Count >= 2)
                    {
                        int px = point[0].Value<int>() - x; // 转换为相对于bbox的坐标
                        int py = point[1].Value<int>() - y;

                        // 确保点在mask范围内
                        px = Math.Max(0, Math.Min(width - 1, px));
                        py = Math.Max(0, Math.Min(height - 1, py));

                        points.Add(new Point(px, py));
                    }
                }

                if (points.Count > 0)
                {
                    // 填充多边形
                    var pointsArray = new Point[][] { points.ToArray() };
                    Cv2.FillPoly(mask, pointsArray, Scalar.White);
                }

                return mask;
            }
            catch (Exception ex)
            {
                Log($"创建mask失败: {ex.Message}");
                return new Mat();
            }
        }

        public Utils.CSharpResult Infer(Mat image, JObject params_json = null)
        {
            EnsureExternalIndexReady();
            Utils.CSharpResult result = default(Utils.CSharpResult);
            if (_isDvsMode)
            {
                List<Mat> disposables = null;
                try
                {
                    var normalized = PrepareInferImages(new List<Mat> { image }, out disposables);
                    result = _dvsModel.InferBatch(normalized, params_json);
                }
                finally
                {
                    DisposeTempMats(disposables);
                }
            }
            else
            {
                // 将单张图像放入列表中处理
                var resultTuple = InferInternal(new List<Mat> { image }, params_json);
                try
                {
                    result = ParseToStructResult(resultTuple.Item1);
                }
                finally
                {
                    // 处理完后释放结果，DVP模式下指针为空，不需要释放
                    if (resultTuple.Item2 != IntPtr.Zero)
                    {
                        _dllLoader?.dlcv_free_model_result(resultTuple.Item2);
                    }
                }
            }

            if (DlcvModules.GlobalDebug.PrintDebug && result.SampleResults != null)
            {
                string dims = (image == null || image.Empty()) ? "Empty" : $"{image.Width}x{image.Height}";
                var names = new List<string>();
                if (result.SampleResults != null)
                {
                    foreach (var sr in result.SampleResults)
                    {
                        if (sr.Results != null)
                        {
                            foreach (var obj in sr.Results) names.Add(obj.CategoryName);
                        }
                    }
                }
                DlcvModules.GlobalDebug.Log($"推理完成。输入图像尺寸: {dims}，推理结果: {string.Join(", ", names)}");
            }
            return result;
        }

        public Utils.CSharpResult InferBatch(List<Mat> image_list, JObject params_json = null)
        {
            return InferBatchInternal(image_list, params_json, false);
        }

        internal Utils.CSharpResult InferBatchPreservingOriginalMask(List<Mat> image_list, JObject params_json)
        {
            return InferBatchInternal(image_list, params_json, true);
        }

        private Utils.CSharpResult InferBatchInternal(List<Mat> image_list, JObject params_json, bool preserveOriginalMask)
        {
            EnsureExternalIndexReady();
            if (_isDvsMode)
            {
                List<Mat> disposables = null;
                try
                {
                    var normalized = PrepareInferImages(image_list, out disposables);
                    return _dvsModel.InferBatch(normalized, params_json);
                }
                finally
                {
                    DisposeTempMats(disposables);
                }
            }

            var resultTuple = InferInternal(image_list, params_json);
            try
            {
                if (preserveOriginalMask)
                    return ParseToStructResultInternal(resultTuple.Item1, true, includeJsonText: false);
                return ParseToStructResultInternal(resultTuple.Item1, preserveOriginalMask);
            }
            finally
            {
                // 处理完后释放结果，DVP模式下指针为空，不需要释放
                if (resultTuple.Item2 != IntPtr.Zero)
                {
                    _dllLoader?.dlcv_free_model_result(resultTuple.Item2);
                }
            }
        }

        /// <summary>
        /// 对单张图片进行推理，返回JSON格式的结果
        /// </summary>
        /// <param name="image">输入图像</param>
        /// <param name="params_json">可选的推理参数，用于配置推理过程</param>
        /// <returns>
        /// 返回JSON格式的检测结果数组，格式如下：
        /// [
        ///   {
        ///     "angle": -100.0,
        ///     "area": 100.0,
        ///     "bbox": [x, y, w, h],
        ///     "category_id": 0,
        ///     "category_name": "name",
        ///     "mask": { "height": -1, "mask_ptr": 0, "width": -1 } 或 [{"x":1,"y":1}, ...],
        ///     "score": 0.99,
        ///     "with_angle": false,
        ///     "with_bbox": true,
        ///     "with_mask": false
        ///   }
        /// ]
        /// </returns>
        public dynamic InferOneOutJson(Mat image, JObject params_json = null)
        {
            EnsureExternalIndexReady();
            JArray rawResults = null;

            if (_isDvsMode)
            {
                List<Mat> disposables = null;
                try
                {
                    var normalized = PrepareInferImages(new List<Mat> { image }, out disposables);
                    if (normalized == null || normalized.Count == 0 || normalized[0] == null || normalized[0].Empty())
                    {
                        throw new ArgumentException("图像预处理失败");
                    }
                    // DVS 流程的 JSON 输出需要 poly，必须走 InferOneOutJson（emitPoly=true）。
                    // InferInternal 默认 emitPoly=false，会导致 return_json 只输出 mask_rle，
                    // 而 StandardizeJsonOutput 无法识别 mask_rle，从而 with_mask 被置为 false。
                    JToken dvsJson = _dvsModel.InferOneOutJson(normalized[0], params_json) as JToken;
                    var dvsContainer = dvsJson as JObject;
                    rawResults = dvsJson as JArray
                        ?? (dvsContainer != null ? dvsContainer["result_list"] as JArray : null)
                        ?? new JArray();

                    // DVS 模式下不需要释放非托管资源，直接处理
                    var finalResults = new JArray();
                    foreach (var item in rawResults)
                    {
                        if (item is JObject obj)
                        {
                            finalResults.Add(StandardizeJsonOutput(obj, false));
                        }
                    }

                    if (dvsContainer != null &&
                        (dvsContainer.ContainsKey("ok") || dvsContainer.ContainsKey("reason") || dvsContainer["extra_info"] is JObject))
                    {
                        var payload = new JObject
                        {
                            ["result_list"] = finalResults
                        };
                        if (dvsContainer.ContainsKey("ok"))
                        {
                            payload["ok"] = dvsContainer["ok"] != null
                                ? dvsContainer["ok"].DeepClone()
                                : JValue.CreateNull();
                        }
                        if (dvsContainer.ContainsKey("reason"))
                        {
                            payload["reason"] = dvsContainer["reason"] != null
                                ? dvsContainer["reason"].DeepClone()
                                : JValue.CreateNull();
                        }
                        if (dvsContainer["extra_info"] is JObject extraInfo) payload["extra_info"] = extraInfo.DeepClone();
                        return payload;
                    }

                    return finalResults;
                }
                finally
                {
                    DisposeTempMats(disposables);
                }
            }

            var resultTuple = InferInternal(new List<Mat> { image }, params_json);
            try
            {
                if (resultTuple.Item1["sample_results"] is JArray sampleResults && sampleResults.Count > 0)
                {
                    rawResults = sampleResults[0]["results"] as JArray;
                }
                
                if (rawResults == null) rawResults = new JArray();

                var finalResults = new JArray();
                foreach (var item in rawResults)
                {
                    if (item is JObject obj)
                    {
                        finalResults.Add(StandardizeJsonOutput(obj, _isDvpMode));
                    }
                }
                return finalResults;
            }
            finally
            {
                // 处理完后释放结果
                if (resultTuple.Item2 != IntPtr.Zero)
                {
                    _dllLoader?.dlcv_free_model_result(resultTuple.Item2);
                }
            }
        }

        private JObject StandardizeJsonOutput(JObject item, bool isDvpMode)
        {
            var result = new JObject();

            // 1. Copy/Set basic fields
            result["category_id"] = item["category_id"] ?? 0;
            result["category_name"] = item["category_name"] ?? "";
            result["score"] = item["score"] ?? 0.0;

            // 2. Handle BBox
            var bbox = item["bbox"]?.ToObject<List<double>>() ?? new List<double>();

            // DVP Conversion [x1,y1,x2,y2] -> [x,y,w,h]
            if ((isDvpMode || _isDvsMode)&& bbox.Count == 4)
            {
                double x1 = bbox[0];
                double y1 = bbox[1];
                double x2 = bbox[2];
                double y2 = bbox[3];
                bbox = new List<double> { x1, y1, x2 - x1, y2 - y1 };
            }

            result["bbox"] = JArray.FromObject(bbox);
            result["with_bbox"] = bbox.Count > 0;

            // 3. Handle Area
            var areaToken = item["area"];
            bool hasArea = areaToken != null && areaToken.Type != JTokenType.Null;
            if (item.ContainsKey("area"))
            {
                result["area"] = areaToken;
            }
            else
            {
                result["area"] = (bbox.Count >= 4) ? (bbox[2] * bbox[3]) : 0.0;
            }

            // 4. Handle Angle
            bool withAngle = false;
            double angle = -100.0;

            if (item.ContainsKey("angle"))
            {
                angle = item["angle"].Value<double>();
                withAngle = (angle > -99.0);
            }
            
            // If bbox implies rotation (5 elements: [cx, cy, w, h, a])
            if (bbox.Count == 5)
            {
                angle = bbox[4];
                withAngle = true;
            }

            result["angle"] = angle;
            result["with_angle"] = withAngle;
            var extraInfo = item["extra_info"] as JObject;
            if (extraInfo != null && extraInfo.HasValues)
            {
                result["extra_info"] = extraInfo;
            }

            // 5. Handle Mask
            bool withMask = false;
            JToken maskOutput = null;

            if (isDvpMode && item.ContainsKey("polygon"))
            {
                // DVP Polygon: [[x,y],...]
                var poly = item["polygon"] as JArray;
                if (poly != null && poly.Count > 0)
                {
                    var points = new JArray();
                    foreach (var pt in poly)
                    {
                        if (pt is JArray p && p.Count >= 2)
                        {
                            points.Add(new JObject { ["x"] = p[0], ["y"] = p[1] });
                        }
                    }
                    if (points.Count > 0)
                    {
                        maskOutput = points;
                        withMask = true;
                    }
                }
            }
            else if (item.ContainsKey("poly")) // DVS ReturnJson format
            {
                // poly: [[[x,y],...]] (List of contours)
                var polyOuter = item["poly"] as JArray;
                if (polyOuter != null && polyOuter.Count > 0)
                {
                    var points = new JArray();
                    // Take first contour
                    if (polyOuter[0] is JArray contour)
                    {
                        foreach (var pt in contour) // pt is [x,y] (List<float>)
                        {
                            if (pt is JArray p && p.Count >= 2)
                            {
                                points.Add(new JObject { ["x"] = (int)p[0].Value<float>(), ["y"] = (int)p[1].Value<float>() });
                            }
                        }
                    }
                    if (points.Count > 0)
                    {
                        maskOutput = points;
                        withMask = true;
                    }
                }
            }
            else if (item.ContainsKey("mask")) // DVT / RPC
            {
                var m = item["mask"];
                // Check if it is already points (JArray)
                if (m is JArray ma)
                {
                    if (ma.Count > 0 && ma[0] is JObject mo && mo.ContainsKey("x"))
                    {
                        maskOutput = ma;
                        withMask = true;
                    }
                }
                else if (m is JObject maskObj && (item["with_mask"]?.Value<bool>() ?? true))
                {
                    // DVT Mask Object with ptr
                    long ptrVal = maskObj["mask_ptr"]?.Value<long>() ?? 0;
                    if (ptrVal != 0)
                    {
                        int mw = maskObj["width"]?.Value<int>() ?? 0;
                        int mh = maskObj["height"]?.Value<int>() ?? 0;
                        if (mw > 0 && mh > 0)
                        {
                            // Convert ptr to points using OpenCV
                            using (var maskImg = Mat.FromPixelData(mh, mw, MatType.CV_8UC1, new IntPtr(ptrVal)))
                            {
                                int bw = (bbox.Count > 2) ? (int)bbox[2] : 0;
                                int bh = (bbox.Count > 3) ? (int)bbox[3] : 0;
                                double bx = (bbox.Count > 0) ? bbox[0] : 0;
                                double by = (bbox.Count > 1) ? bbox[1] : 0;

                                Mat procImg = maskImg;
                                bool needDispose = false;
                                if (bw > 0 && bh > 0 && (maskImg.Cols != bw || maskImg.Rows != bh))
                                {
                                    procImg = maskImg.Resize(new Size(bw, bh), 0, 0, InterpolationFlags.Nearest);
                                    needDispose = true;
                                }

                                if (!hasArea)
                                {
                                    result["area"] = Cv2.CountNonZero(procImg);
                                }

                                var contours = procImg.FindContoursAsArray(RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                                if (contours.Length > 0)
                                {
                                    var points = new JArray();
                                    foreach (var pt in contours[0])
                                    {
                                        points.Add(new JObject { ["x"] = (int)(pt.X + bx), ["y"] = (int)(pt.Y + by) });
                                    }
                                    maskOutput = points;
                                    withMask = true;
                                }

                                if (needDispose) procImg.Dispose();
                            }
                        }
                    }
                }
            }

            if (withMask)
            {
                result["mask"] = maskOutput;
                result["with_mask"] = true;
            }
            else
            {
                result["mask"] = new JObject { ["height"] = -1, ["mask_ptr"] = 0, ["width"] = -1 };
                result["with_mask"] = false;
            }

            return result;
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (disposing)
                {
                    FreeModel();
                    try
                    {
                        _httpClient?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        LogReleaseFailure("[Dispose] 释放 HTTP 客户端失败", ex);
                    }
                }
                else
                {
                    // 终结器仅撤销外部共享 index 的使用记录。
                    ReleaseSharedIndexForFinalize();
                }
            }
            finally
            {
                _httpClient = null;
                _disposed = true;
            }
        }

        /// <summary>
        /// 终结器专用：释放外部共享 index 取得的一次使用记录并复位本地字段。
        /// </summary>
        private void ReleaseSharedIndexForFinalize()
        {
            if (OwnModelIndex || !_sharedIndexBound)
                return;

            DllLoader loader = _dllLoader;
            int index = modelIndex;
            if (loader != null && index >= 0)
            {
                try { loader.FreeModelIndex(index); }
                catch { }
            }

            ClearReleasedModelState();
        }

        /// <summary>
        /// 获取当前模型是否为DVP模式
        /// </summary>
        public bool IsDvpMode => _isDvpMode;

        /// <summary>
        /// 清空模型缓存
        /// </summary>
        public static void ClearModelCache()
        {
            lock (_cacheLock)
            {
                _modelCache.Clear();
                _loadingModels.Clear();
            }
        }

        private void RemoveFromModelCache()
        {
            if (!_cacheEnabled || string.IsNullOrEmpty(_cacheKey))
                return;
            lock (_cacheLock)
            {
                int cachedIndex;
                if (_modelCache.TryGetValue(_cacheKey, out cachedIndex) && cachedIndex == modelIndex)
                {
                    _modelCache.Remove(_cacheKey);
                }
                _loadingModels.Remove(_cacheKey);
            }
        }
    }

    /// <summary>
    /// 从已登记的共享 index 创建模型实例。
    /// </summary>
    public static class ModelFactory
    {
        /// <summary>
        /// 创建并初始化一个持有已有 index 一次使用记录的模型实例。
        /// </summary>
        /// <param name="index">已登记的普通模型或 DVS index，必须是非负整数。</param>
        /// <returns>已完成 index 绑定的模型实例。</returns>
        /// <exception cref="ArgumentOutOfRangeException">index 不在支持范围内。</exception>
        public static Model CreateFromIndex(int index)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index), "index 必须是非负整数");
            Model model = null;
            try
            {
                model = new Model
                {
                    modelIndex = index,
                    OwnModelIndex = false
                };

                if (model.GetModelInfo() == null)
                    throw new InvalidOperationException("获取共享 index 模型信息失败：返回结果为空");

                return model;
            }
            catch
            {
                if (model != null)
                {
                    try
                    {
                        model.Dispose();
                    }
                    catch
                    {
                    }
                }
                throw;
            }
        }
    }

}
