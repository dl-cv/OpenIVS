# C# API 文档

**文档定位**：记录 `DlcvCsharpApi` 的工程结构、依赖、固定加载路径、运行模式与 C# 对外接口。所有内容以当前源码实现为准。

---

## 1. 项目结构

| 目录/文件 | 说明 |
|-----------|------|
| `DlcvCsharpApi/` | C# 封装层主目录 |
| `Model.cs` | `Model` 类，对接底层 C++ DLL |
| `Utils.cs` | `Utils` 类，结果类型与工具方法 |
| `DllLoader.cs` | `DllLoader` 类，DLL 加载与函数代理 |
| `flow/FlowGraphModel.cs` | `FlowGraphModel` 类，流程图推理 |
| `flow/DvsModel.cs` | `DvsModel` 类，DVS 归档加载 |
| `flow/runtime/ExecutionRuntime.cs` | `InferTiming` 类，推理计时 |

命名空间：
- `DlcvModules`：`Utils`、`FlowGraphModel`、`DvsModel`、`InferTiming`
- `dlcv_infer_csharp`：`Model`、`ModelFactory`、`DllLoader`
- `sntl_admin_csharp`：`DogUtils`、`DogProvider`（加密狗工具，C# 同名封装）

---

## 2. 核心结果类型（DataTypes.cs）

### 2.1 CSharpObjectResult

```csharp
// dlcv_infer_csharp.Utils
public partial class Utils
{
    public struct CSharpObjectResult
    {
        public int CategoryId { get; set; }           // 类别 ID
        public string CategoryName { get; set; }      // 类别名称
        public float Score { get; set; }              // 置信度
        public float Area { get; set; }               // 面积
        public List<double> Bbox { get; set; }        // 水平框: [x, y, w, h]; 旋转框: [cx, cy, w, h]
        public bool WithMask { get; set; }            // 是否含 mask
        public Mat Mask { get; set; }                 // OpenCV mask（CV_8UC1），未检出时可能为空 Mat
        public bool WithBbox { get; set; }            // 是否含 bbox
        public bool WithAngle { get; set; }           // 是否含旋转角度
        public float Angle { get; set; }              // 旋转角度（弧度），-100 表示无效

        public JObject ExtraInfo { get; set; }        // 通用扩展信息（统计、polyline、业务扩展）

        public CSharpObjectResult(
            int categoryId, string categoryName, float score, float area,
            List<double> bbox, bool withMask, Mat mask,
            bool withBbox = false, bool withAngle = false, float angle = -100, JObject extraInfo = null);

    }
}
```

**字段约束**：
- `Area` 和 JSON `area` 保留 SDK 已返回的数值，包含 `0`，不因 mask 缩放而重算。仅在 `area` 缺失或为 `null` 且有有效 mask 时，按输出 mask 的非零像素数补充；无有效 mask 时，结构化结果默认 `0`，普通模型 JSON 在字段缺失时使用 bbox 宽乘高，字段为 `null` 时保留 `null`。
- `Bbox` 长度约定：水平框 ≥4（`x,y,w,h`），旋转框 ≥4（`cx,cy,w,h`，`angle` 单独字段）。
- `Angle` 有效值范围：`> -99.0f` 视为有效；`-100.0f` 视为无效。
- `Mask` 为空时（`Mask == null || Mask.Empty()`），`WithMask` 应为 `false`。
- DVST/DVSO 水平框输出的 `Mask` / `mask_rle` 相对于原图 `Bbox`，方向与原图一致；局部旋转、翻转在输出时还原。mask 栅格尺寸可与框不同，显示时按框缩放；无变换、纯平移及正向轴缩放保留原 RLE。`with_mask=false` 不生成对外 mask 或 poly。
- 统计与业务扩展均通过 `ExtraInfo` 读取，完整字段语义见 [结果标准](模块、流程与模型推理标准文档.md) 3.3.1。
- `ExtraInfo` 为 `JObject`，没有扩展时可为 `null`；键缺失、JSON `null`、数值 `0` 保持区别，构造与结构化转 JSON 不增加默认统计键。
- `ToString()` 按通用扩展对象输出均值、中值与其他扩展，空侧显示 `null`，有效零值仍显示数值，未输出的统计组不显示。
- 公开结果不提供专用统计属性及接收均值参数的构造重载。调用方使用上面的通用构造函数，把扩展数据放入 `extraInfo`，并从 `ExtraInfo` 取值。
- `ExtraInfo` 是托管 JSON 对象，不调用 C 的释放函数；需要在结果之外修改扩展副本时使用 `DeepClone()`。
- `ExtraInfo` 可包含 `polyline`（通过 `Utils.GetExtraInfoPolyline` / `Utils.SetExtraInfoPolyline` 读写）。

```csharp
JObject extra = result.ExtraInfo;
JToken meanFlag = extra?["with_mean"];
if (meanFlag != null) // 组缺失时不显示统计
{
    bool sampled = meanFlag.Value<bool>();
    JToken value = extra["foreground_mean"];
    double? foregroundMean = value.Type == JTokenType.Null
        ? (double?)null : value.Value<double>();
    // foregroundMean.HasValue 区分无采样与有效零值
}
```

中值以相同方式读取 `with_median`、`foreground_median`、`background_median`；背景均值读取 `background_mean`。

### 2.2 CSharpSampleResult

```csharp
public partial class Utils
{
    public struct CSharpSampleResult
    {
        public List<CSharpObjectResult> Results { get; set; }
        public bool? Ok { get; set; }
        public string Reason { get; set; }
        public JObject ExtraInfo { get; set; }

        public CSharpSampleResult(List<CSharpObjectResult> results);
        public CSharpSampleResult(List<CSharpObjectResult> results, bool? ok, string reason);
        public CSharpSampleResult(List<CSharpObjectResult> results, bool? ok, string reason, JObject extraInfo);
    }
}
```

- `Ok` 为流程对当前图片的显式判定状态；流程未产生判定状态时为 `null`。
- `Reason` 为流程判定原因文本；没有原因时为 `null`。
- 普通模型和未使用判定模块的旧流程保持 `Ok=null`、`Reason=null`。
- `ExtraInfo` 保存图片级扩展；距离模块的未舍入距离读取 `sample.ExtraInfo["distance"]`，可计算时为 double，无法计算时为 JSON `null`。JSON 单图包装对象使用同层 `extra_info.distance`；批量时位于各图容器内。距离不放入目标的 `ExtraInfo`，原单参数及三参数构造保持有效，没有扩展时为 `null`。

### 2.3 CSharpResult

```csharp
public partial class Utils
{
    public struct CSharpResult
    {
        public List<CSharpSampleResult> SampleResults { get; set; }

        public CSharpResult(List<CSharpSampleResult> sampleResults);
    }
}
```

**结构层级**：`CSharpResult → List<CSharpSampleResult> → List<CSharpObjectResult>`

---

## 3. Model 类（Model.cs）

### 3.1 构造与加载

```csharp
public class Model : IDisposable
{
    public Model();
    public Model(string modelPath, int deviceId = 0, bool rpcMode = false, bool enableCache = false);
}

public static class ModelFactory
{
    public static Model CreateFromIndex(int index);
}
```

**构造函数行为**：
1. 若路径以 `.dvst` / `.dvso` 结尾 → 进入 Flow/DVS 模式，实例化 `FlowGraphModel` 或 `DvsModel`。
2. 若路径以 `.dvsp` 结尾 → 抛出 `NotSupportedException`，不加载文件。
3. `.dvst` 不设 1MB 下限，按 `DV\n` 文件头、JSON 清单及声明长度校验；声明大小须为非负整数，载荷总长度必须与实际剩余长度一致，截断或多余尾部均拒绝。其他受支持格式若文件存在且小于 1MB，仍抛出 `InvalidDataException` 并提示损坏或不完整。内存加载子模型不受此大小下限约束。
4. 否则 → 普通模型模式，通过 `DllLoader` 调用底层 C API。
5. 首次普通模型加载根据模型头 `dog_provider` 选择进程默认 DLL，并检查该模型授权；后续普通模型沿用默认 DLL，同时逐个检查授权。实际产品输入由模型加速器一次生成，每次只选择一种加密狗格式，同一产物及流程内子模型只包含该格式。非该生成流程得到的混合格式文件不属于产品输入，不用于扩展接口能力。
6. 构造失败时抛出 `Exception`（底层错误信息封装在异常消息中）。
7. 加载完成后可通过 `Loaded` 属性判断状态。
8. 普通模型与 DVS 统一使用非负 `model_index`。`ModelFactory.CreateFromIndex(index)` 仅接受非负整数，通过进程内实际已加载的推理 DLL 查询资源所属模块，不按编号范围、模型头或 provider 推断。
9. 恢复对象在选定模块后以严格的 `{"model_index":整数}` 请求调用 `dlcv_bind_index` 增加一次持有。普通模型继续使用既有 `dlcv_get_model_info`；DVS 再以相同请求结构通过 `dlcv_get_dvs_model` 读取描述，并按 `pipeline` 与 `model_bindings` 创建 C# 执行对象。初始化失败时使用无后缀 `dlcv_free_model` 配对释放，不切换到其他模块。

### 3.2 属性

```csharp
public int modelIndex;                // 普通模型与 DVS 共用的非负索引
public bool OwnModelIndex { get; set; } = true;  // 是否持有文件加载或 DVS 登记取得的原始使用记录
public DogProvider LoadedDogProvider { get; }      // 已加载的加密狗类型
public string LoadedNativeDllName { get; }         // 已加载的原生 DLL 名称
```

### 3.3 单图推理

```csharp
public CSharpResult Infer(Mat image, JObject paramsJson = null);
```
- `image`：输入图像，调用层需确保为 RGB 格式（8UC3）。
- `paramsJson`：可选推理参数，常见字段见第 10 节。
- 内部调用 `prepareInferInput` 对图像做通道/位深归一化。
- 返回 `CSharpResult`，`SampleResults` 长度恒为 1。
- `ModelFactory.CreateFromIndex` 创建的实例会在图像处理前完成类型识别与绑定；普通模型继续调用所属模块的 `dlcv_infer`，DVS 调用当前语言恢复出的 `DvsModel`。

### 3.4 批量推理

```csharp
public CSharpResult InferBatch(List<Mat> imageList, JObject paramsJson = null);
```
- `imageList`：输入图像列表，长度即 batch size。
- 返回结果中 `SampleResults` 长度与输入图像数量一致。
- 每个 `CSharpSampleResult.Results` 对应该图像的检测结果列表。

### 3.5 JSON 单图输出

```csharp
public dynamic InferOneOutJson(Mat image, JObject paramsJson = null);
```
- 普通模型和未产生判定状态的流程返回 `JArray`，每个元素为单个检测结果对象。
- 流程产生 `ok/reason` 时返回 `JObject`：`{"result_list": [...], "ok": true|false, "reason": null|[...]}`。
- 字段包含：`category_id`、`category_name`、`score`、`bbox`（`[x,y,w,h]`）、`with_bbox`、`with_angle`、`angle`、`poly`（多边形点数组）、`mask_rle`（RLE 编码 mask）、`area`。

### 3.6 测速

```csharp
public double Benchmark(Mat image, int warmup = 1, int runs = 10);
```
- 先执行 `warmup` 次预热，再执行 `runs` 次正式推理。
- 返回平均每次推理耗时（毫秒）。

### 3.7 模型信息

```csharp
public JObject GetModelInfo();
public JObject GetDvsModelInfo();
```
- `GetModelInfo()` 沿用既有普通模型 JSON 格式。DVT/DVO 直接读取底层普通模型信息；DVST/DVSO 返回普通模型兼容结构，输入通道和输入形状取首个模型，任务类型、类别列表和类别数量取最终输出可达模型。
- `GetDvsModelInfo()` 仅支持 DVST/DVSO，返回完整流程 JSON、`loaded_model_meta`、按模型文件名组织的 `model_info`，以及首模型和最终输出模型的节点编号；普通模型调用时抛出 `InvalidOperationException`。
- `dlcv_get_dvs_model` 只提供恢复所需的 DVS 描述，不改变 `GetModelInfo()` 的格式。

### 3.8 释放

```csharp
public void Dispose();
public void FreeModel();
```
- 普通模型加载、DVS 登记和共享绑定成功后都各持有一次。所有持有均通过既有 `dlcv_free_model` 释放，不提供解绑、DVS 专用释放或其他编号释放入口。
- DVS 本地执行对象释放后，再释放该实例持有的 DVS index；DVS 最后一次释放由底层减少每个不同子模型的一次持有。
- 当前实例释放会清理本地模型、DVS 执行对象、编号、loader 与缓存引用；同一实例重复调用 `FreeModel()` 或 `Dispose()` 不会再次调用底层释放。
- 恢复失败时同样使用普通释放接口配对已经成功的绑定。

---

## 4. FlowGraphModel 类（flow/FlowGraphModel.cs）

### 4.1 加载

```csharp
public class FlowGraphModel : IDisposable
{
    public JObject Load(string flowJsonPath, int deviceId = 0);
    protected JObject LoadFromRoot(JObject root, int deviceId);
}
```

**`Load` 行为**：
1. 读取流程 JSON 文件，解析 `nodes` 数组。
2. 通过 `GraphExecutor` 加载每个节点引用的模型。
3. 返回加载报告：`{"code": 0, "models": [{"model_path": "...", "status_code": 0, ...}]}`。
4. 若任一模型加载失败，`code != 0`，并提取第一个失败模型的错误信息到 `message` 字段。

### 4.2 推理

```csharp
public Utils.CSharpResult Infer(Mat image, JObject paramsJson = null);
public Utils.CSharpResult InferBatch(List<Mat> imageList, JObject paramsJson = null);
public dynamic InferOneOutJson(Mat image, JObject paramsJson = null);
```
- 调用形式与 `Model` 一致，流程模型的阈值职责边界如下。
- `Infer` 内部调用 `InferBatch(new List<Mat> { image })`。
- `InferOneOutJson` 内部调用 `InferInternalCore(..., emitPoly: true)` 以保留 `poly` 字段。
- `output/return_json` 产生按图 `ok/reason` 时，`Infer` / `InferBatch` 将其写入对应 `CSharpSampleResult.Ok/Reason`，`InferOneOutJson` 将其写入单图包装对象。
- C# 分类节点默认显式传入 `threshold=0`，按 `top_k` 截取 SDK 返回结果；节点显式设置阈值时保留 `score >= threshold`。省略阈值不再使用模型内保存的 0.5。
- 流程中的 `model/*` 节点始终使用流程文件自身的 `properties.threshold`；入口 `paramsJson.threshold` 不会改写节点属性。
- 入口 `threshold` 仅在流程执行完成后过滤最终对外结果，保留 `score >= threshold` 的对象；未传入有限数值时不做额外过滤，无有限数值 `score` 的非标准条目保留。


**前景背景统计结果**

`post_process/foreground_background_statistics` 通过独立 Flow 节点更新目标 `extra_info`，不使用模型推理输入开关。两组的启停、采样及空值规则统一见 [结果标准](模块、流程与模型推理标准文档.md) 3.3.1、6.4.1。

C# 结构化结果从 `ExtraInfo` 读取，JSON 结果从目标 `extra_info` 读取；两条路径保留同一扩展内容、统计组缺失状态与 JSON `null`，目标一级没有统计键。普通模型和无统计节点的流程不补统计键，读取示例见 2.1。三套 CLI 摘要均透传按目标排列的 `extra_info`，不固定创建均值和中值数组。

### 4.3 内部推理方法

```csharp
public Tuple<JObject, IntPtr> InferInternal(List<Mat> images, JObject paramsJson);
private Tuple<JObject, IntPtr> InferInternalCore(List<Mat> images, JObject paramsJson, bool emitPoly);
```
- `InferInternalCore` 是核心实现：
  1. 将输入图像和入口参数放入 `ExecutionContext`（键：`frontend_image_mat`、`frontend_image_mats`、`frontend_image_mat_list`、`frontend_image_path`、`device_id`、`return_json_emit_poly`、`infer_params`）。
  2. 执行 `GraphExecutor::Run()`。
  3. 从 `frontend_json` / `frontend_json_by_node` 收集各节点输出。
  4. 按 `origin_index` 或位置索引映射回原始图像结果。
  5. 若入口含有限数值 `threshold`，按该值过滤每张图的最终结果。
  6. 返回 `{"result_list": [...]}` 格式 JSON；每张图存在流程判定时，对应项同时包含 `ok/reason`。

### 4.4 模型信息

```csharp
public JObject GetModelInfo();
public JObject GetDvsModelInfo();
public JArray GetLoadedModelMeta();
```
- `GetModelInfo` 返回与普通模型相同结构的兼容模型信息。
- `GetDvsModelInfo` 返回包含 `nodes`、`loaded_model_meta`、`model_info` 的完整 JSON。
- `GetLoadedModelMeta` 返回已加载模型的元信息数组。

### 4.5 释放

```csharp
public void Dispose();
```
- 释放当前流程持有的 index 模型对象，并标记 `_disposed = true`。借用模型对象会撤销各自增加的使用记录。

---

## 5. DvsModel 类（flow/DvsModel.cs）

```csharp
public class DvsModel : FlowGraphModel
{
    public new JObject Load(string dvsPath, int deviceId = 0);
    public JObject LoadFromModelBindings(string sourcePath, JObject savedPipeline, JArray modelBindings, int deviceId);
}
```

**`Load` 行为**：
1. 打开 `.dvst`/`.dvso` 文件，校验头部 `DV\n`。
2. 读取完整 JSON 头行（上限 16 MiB），校验 `file_list` 和 `file_size` 数组数量一致、文件名为非空字符串、大小为非负整数；在分配载荷内存前核对声明总长度与实际剩余长度一致。
3. 将 `pipeline.json` 和归档内子模型二进制读入内存，不写入模型文件；同名成员内容完全相同时保留第一份并复用，内容不同时抛出 `InvalidDataException`。
4. 清除流程节点中遗留的 `model_index`，根据模型节点建立内存模型来源表，保留 `model_path_original` 和 `model_name`，通过 `dlcv_load_model_binary` 加载每个唯一子模型。
5. 调用带内存模型来源表的 `LoadFromRoot` 完成加载；`FlowGraphModel` 持有节点对应的模型对象，推理期间按 index 复用。
6. 加载期间不创建模型临时文件；推理组件不提供内存加载接口时直接返回不支持错误。

`LoadFromModelBindings` 用于恢复共享流程：使用 `savedPipeline` 作为流程定义，按 `node_id` 把 `modelBindings` 写入模型节点的 `model_index`，不再按子模型路径加载。当前实现不读取 `sourcePath`。`GetRegistrationPipeline()` 返回注册时使用的原始流程 JSON，`GetModelBindings()` 返回 `[{node_id, model_index}]`。

`DvsModel` 继承 `FlowGraphModel` 的推理语义：归档中模型节点使用 `pipeline.json` 保存的阈值，调用 `.dvst`/`.dvso` 时传入的 `threshold` 只过滤最终对外结果。

**异常**：
- 文件格式错误：`InvalidDataException`（"文件格式错误：缺少 DV 头部"）
- 头信息损坏：`InvalidDataException`
- 未找到 `pipeline.json`：`InvalidDataException`

---

## 6. DllLoader 类（DllLoader.cs）

```csharp
public class DllLoader
{
    // 全局单例
    public static DllLoader Instance { get; }


    // 首次普通模型按模型头选择默认 DLL，后续复用并逐个检查授权

    public static void EnsureForModel(string modelPath);
    public static DllLoader ResolveForIndex(int index, out string indexType);

    // 委托类型与字段（底层 C API 代理）
    public LoadModelDelegate      dlcv_load_model;
    public FreeModelDelegate      dlcv_free_model;
    public GetModelInfoDelegate   dlcv_get_model_info;
    public InferDelegate          dlcv_infer;
    public FreeModelResultDelegate dlcv_free_model_result;
    public FreeResultDelegate     dlcv_free_result;
    public FreeAllModelsDelegate  dlcv_free_all_models;
    public delegate IntPtr SharedIndexJsonDelegate(IntPtr configJsonUtf8);
    public SharedIndexJsonDelegate dlcv_register_dvs_model;
    public SharedIndexJsonDelegate dlcv_get_dvs_model;
    public SharedIndexJsonDelegate dlcv_get_index_type;
    public SharedIndexJsonDelegate dlcv_bind_index;
    public GetAllModelsDelegate   dlcv_get_all_models;
    public GetDeviceInfoDelegate  dlcv_get_device_info;
    public GetGpuInfoDelegate     dlcv_get_gpu_info;
    public KeepMaxClockDelegate   dlcv_keep_max_clock;

    public DogProvider LoadedDogProvider { get; }
    public string LoadedNativeDllName { get; }
}
```

**DLL 映射**：

| 加密狗类型 | DLL 名称 | 路径 |
|-----------|---------|------|
| Sentinel | `dlcv_infer.dll` | `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer.dll` |
| Virbox | `dlcv_infer_v.dll` | `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer_v.dll` |
| None（无狗） | 不加载 | — |

**默认 DLL 选择**：首次普通模型加载时读取模型头 `dog_provider` 并选择对应的 `dlcv_infer.dll` 或 `dlcv_infer_v.dll`。选择完成后进程默认 DLL 保持不变；后续普通模型继续使用该 DLL，但仍按各自模型头逐个检查授权。没有有效模型头或缺少所需授权时返回错误，不通过切换默认 DLL继续加载。

**模型授权检查**：`EnsureForModel` 从模型头读取 `dog_provider`。首次调用完成默认 DLL 选择与授权检查；后续调用只检查当前模型授权并复用已选默认 DLL。内存加载使用相同规则。


**模型级 Provider 解析**：
- `.dvt`/`.dvo` 文件：读取前两行（`DV` + header_json），解析 `dog_provider` 字段。
- `.dvp`/`.dvst`/`.dvso`：不支持通过 header 解析（DVP 由底层处理，DVS 由子模型加载时解析）。
- `.dvsp`：不支持推理，不解析 provider。
- 滑窗处理使用 `.dvst/.dvso` 中的 Flow 滑窗模块。

**共享 index 接口**：
- 底层新增接口固定为五个：`dlcv_register_dvs_model(json)`、`dlcv_get_dvs_model(json)`、`dlcv_get_index_type(json)`、`dlcv_bind_index(json)`、`dlcv_get_all_models()`。前四项使用同一 `const char* -> const char*` JSON 委托，结果由 `dlcv_free_result` 释放；不加载旧名称。普通模型信息、推理和释放继续使用既有无后缀接口，`_c` 只用于普通模型加载、推理、释放及结果释放。
- 普通模型与 DVS 统一使用 `0` 到 `Int32.MaxValue` 范围内的 `model_index`。登记输入为完整 DVS 描述；其余三项严格发送 `{"model_index":整数}`。成功结果含 `code=0/message` 与对应资源字段；输入错误、不存在、内部错误分别使用 `code=1/2/3`。`dlcv_get_index_type` 成功时通过 `resource_type=model|dvs` 返回类型，不存在时解析 `code=2`。
- `ResolveForIndex` 只枚举进程内实际已加载的 `dlcv_infer.dll` / `dlcv_infer_v.dll`，不为探测加载其他模块。无结果、多模块命中、查询错误或绑定失败均返回错误，选定模块后不改选。
- DVS 恢复顺序为先绑定，再读取描述。`dlcv_get_dvs_model` 返回原描述并增加 `model_index`、`resource_type=dvs`、`code`、`message`；查询本身不增加持有。
- DVS 登记输入必须包含 `schema_version=1`、`dvs_type`（`dvst` 或 `dvso`）、字符串 `model_path`、整数 `device_id`、完整 `pipeline` 对象和 `model_bindings` 数组。每个绑定包含整数 `node_id` 与非负整数 `model_index`。输入不得包含顶层 `model_index` 或 `provider`。
- 底层负责检查子模型是否存在、`node_id` 是否重复及数值范围，不解析执行图。C# 根据描述创建自己的执行对象，不复用 C++ 执行对象。
- `dlcv_get_all_models()` 的单模块快照结构为 `{code,message,provider,models:[{model_index,resource_type,model_paths,device_id}]}`。`Utils.GetAllModels()` 按模块原样保留快照并增加 `module_path`，不同模块的相同编号不合并。
- 释放统一调用既有 `dlcv_free_model`；没有 `unbind`、DVS 专用 free、`get_model_info_c` 或编号分配接口。
- 直接加载 `.dvst/.dvso` 时使用包内数据并清除流程节点遗留的 `model_index`；共享恢复只使用已登记描述中的 `pipeline` 和 `model_bindings`。

---

## 7. InferTiming 类（flow/runtime/ExecutionRuntime.cs）

```csharp
public static class InferTiming
{
    public static void BeginFlowRequest();
    public static void EndFlowRequest(double flowMs);
    public static void SetDirectRequest(double inferMs);
    public static void GetLast(out double dlcvInferMs, out double flowInferMs);
    public static List<FlowNodeTiming> GetLastFlowNodeTimings();
    public static List<FlowModelBatchInfo> GetLastFlowModelBatchInfos();
}
```

**`FlowNodeTiming` 结构**：
```csharp
public class FlowNodeTiming
{
    public int NodeId;        // 节点 ID
    public string NodeType;   // 节点类型
    public string NodeTitle;  // 节点标题
    public double ElapsedMs;  // 耗时（毫秒）
}
```

**`FlowModelBatchInfo` 结构**：
```csharp
public class FlowModelBatchInfo
{
    public int NodeId;          // 节点 ID
    public string ModelPath;    // 当前模型路径
    public int InputCount;      // 当前节点收到的图像数量
    public int BatchLimit;      // 当前节点采用的 batch 上限
    public int InferCallCount;  // 当前节点执行底层推理的次数
    public int MaxActualBatch;  // 当前请求实际使用的最大子批大小
}
```

---

## 8. Utils 工具方法（Utils.cs 静态方法）

```csharp
public static class Utils
{
    // 按模块汇总当前已加载资源，不额外加载其他推理 DLL
    public static JObject GetAllModels();

    // 释放所有已加载模块中的模型
    public static void FreeAllModels();

    // 获取设备信息
    public static JObject GetDeviceInfo();

    // 获取 GPU 信息
    public static JObject GetGpuInfo();

    // 锁定 GPU 最大时钟
    public static void KeepMaxClock();

    public static int SetTrtWorkspaceLimit(int limit);

    // 加密狗查询
    public static JObject GetAllDogInfo();

    // OCR 推理（检测+识别级联）
    public static CSharpResult OcrInfer(Model detectModel, Model recognizeModel, Mat image);

    // ExtraInfo polyline 读写
    public static List<Point2d> GetExtraInfoPolyline(JObject extraInfo, string key = "polyline");
    public static void SetExtraInfoPolyline(JObject extraInfo, List<Point2d> polyline, string key = "polyline");

    // 可视化
    public static JArray ConvertToVisualizeFormat(CSharpResult result);
    public static List<Mat> VisualizeResults(List<Mat> images, CSharpResult result, Dictionary<string, object> properties = null);
}
```

---

### TensorRT 工作空间数量

`Utils.SetTrtWorkspaceLimit(int limit)` 设置实际推理 DLL 后续创建的每个 GPU 工作空间池上限。支持此设置的 SDK 默认值为 `2`，`limit` 必填、范围为 `1..32`；成功返回 `0`，非法值返回 `-1` 并保留原值。已有池保持原上限。

在首次模型加载前调用设置函数。普通模型可先用 `DllLoader.EnsureForModel(modelPath)` 选择对应 DLL，再设置上限；流程模型直接设置当前默认 DLL，再加载流程包，包内子模型在加载时解析授权类型。设置只作用于当前默认 DLL，直接转发其 `int dlcv_set_trt_workspace_limit(int limit)`。旧版推理 DLL 缺少该导出时返回 `-1`，仍可加载模型和推理。

```csharp
Utils.SetTrtWorkspaceLimit(4);
using (var model = new Model(modelPath, 0, false, false))
{
    // 执行推理。
}
```

## 9. 调用流程

### 9.1 普通模型

```csharp
using DlcvModules;
using OpenCvSharp;
using Newtonsoft.Json.Linq;

// 1. 加载
var model = new Model(@"C:\models\my_model.dvt", deviceId: 0);

// 2. 准备图像
Mat image = Cv2.ImRead("test.jpg", ImreadModes.Unchanged);
Mat rgb = new Mat();
Cv2.CvtColor(image, rgb, ColorConversionCodes.BGR2RGB);

// 3. 推理
var paramsJson = new JObject();
paramsJson["threshold"] = 0.5;
paramsJson["with_mask"] = true;
paramsJson["batch_size"] = 1;

CSharpResult result = model.Infer(rgb, paramsJson);

// 4. 解析结果
foreach (var sample in result.SampleResults)
{
    foreach (var obj in sample.Results)
    {
        Console.WriteLine($"{obj.CategoryName} score={obj.Score}");
    }
}

// 5. 释放
model.Dispose();
Utils.FreeAllModels();
```

### 9.2 流程图/DVS 模型

```csharp
// 1. 加载（与普通模型接口完全一致）
var model = new Model(@"C:\models\pipeline.dvst", deviceId: 0);

// 2. 推理
CSharpResult result = model.Infer(rgb, paramsJson);

// 3. 普通模型兼容信息
JObject modelInfo = model.GetModelInfo();

// 4. 完整 DVS 信息
JObject dvsInfo = model.GetDvsModelInfo();
Console.WriteLine(dvsInfo.ToString());
```

### 9.3 从已有 index 创建实例

```csharp
using (var model = ModelFactory.CreateFromIndex(existingIndex))
{
    JObject info = model.GetModelInfo();
    CSharpResult result = model.Infer(rgb, paramsJson);
}
```

`CreateFromIndex` 校验非负 index，查询唯一所属模块并调用 `dlcv_bind_index` 增加一次持有。普通模型立即读取既有普通模型信息；DVS 在绑定后读取描述并创建 C# 执行对象。`Dispose` 使用普通 `dlcv_free_model` 配对释放该实例的一次持有，其他持有方可继续查询与推理。

---

## 10. 推理参数 JSON 字段

| 字段名 | 类型 | 默认值 | 说明 |
|--------|------|--------|------|
| `threshold` | float | 分类为 0（不按分数过滤）；其他普通模型为 0.5；流程未传时不追加过滤 | 普通模型的推理阈值；流程模型的最终对外结果阈值 |
| `with_mask` | bool | true | 是否输出 mask |
| `batch_size` | int | 1 | 批量大小 |
| `device_id` | int | 构造时传入 | GPU 设备 ID（-1 表示 CPU） |

`calc_mean` 不参与模型推理；统计由独立 Flow 节点按 `mean/median` 配置计算。

---

## 11. 图像预处理约定

1. **调用层责任**：读取图像后，将 BGR/BGRA 转换为 RGB（`COLOR_BGR2RGB` / `COLOR_BGRA2RGB`）。
2. **API 层责任**：DVS入口保留16位灰度，各普通子模型分别按自身配置处理；首个子模型的汇总信息不用于提前转换位深。普通模型信息顶层 `pipeline` 数组包含 `type="ImagePreprocess"` 时，`CV_16UC1` 原始灰度输入保留位深和单通道，通过现有 JSON 输入字段 `dtype="uint16"` 交给 SDK 中的模型 `ImagePreprocess` 处理器。其余输入按模型期望通道数（1 或 3）补齐或压缩通道，并统一位深到 `CV_8U`。
3. **输入约束**：`Model` 的 `Infer`/`InferBatch` 接受 `OpenCvSharp.Mat`，空图像或转换失败时抛出异常。

---

## 12. 错误处理约定

- 所有错误通过 C# 异常抛出（`Exception`、`ArgumentException`、`InvalidOperationException`、`FileNotFoundException` 等）。
- 底层 C API 返回的错误码封装在异常消息中。
- Flow 模式加载失败时，异常信息包含第一个失败模型的路径和底层错误。
- DVS 解包失败时抛出对应异常，包含具体错误步骤。

---

## 13. 工程结构

`DlcvCsharpApi` 是一个 .NET Framework 4.7.2 的 C# 类库工程，`OutputType` 为 `Library`，程序集名称为 `DlcvCsharpApi`，默认生成 `DlcvCsharpApi.dll`。项目定义了 `Debug|x64` 与 `Release|x64` 两个主要构建配置，`PlatformTarget` 为 `x64`，`LangVersion` 为 `7.3`。程序集版本为 `2026.6.14.0`，`ComVisible` 为 `false`。

发布版输出路径为 `DlcvCsharpApi\bin\x64\Release\DlcvCsharpApi.dll`。

代码中实际使用的命名空间包括：

- `dlcv_infer_csharp`
- `DlcvModules`
- `sntl_admin_csharp`

### 13.1 源码目录结构

`DlcvCsharpApi` 当前源码按目录分层组织：

| 目录 | 当前内容 |
| --- | --- |
| `DlcvCsharpApi\` | 普通模型与外部绑定层：`Model.cs`、`Utils.cs`、`DataTypes.cs`、`DllLoader.cs`、`sntl_admin_csharp.cs` |
| `DlcvCsharpApi\flow\` | 流程入口与执行框架：`FlowGraphModel.cs`、`DvsModel.cs`、`GraphExecutor.cs` |
| `DlcvCsharpApi\flow\runtime\` | 流程运行时公共类型：`ExecutionRuntime.cs`、`ModuleRuntime.cs`、`FlowIndex.cs` |
| `DlcvCsharpApi\flow\modules\` | 流程模块实现：`Inputs.cs`、`Models.cs`、`Outputs.cs`、`ImageGeneration.cs`、`ImageRotateByClassification.cs`、`BBoxIoUDedup.cs`、`ImageTransformModules.cs`、`ResultFilterModules.cs`、`MergeModules.cs`、`BoxModules.cs`、`SlidingWindow.cs`、`SlidingMerge.cs`、`PolyFilter.cs`、`ContourSmooth.cs`、`ResultFilterRegion.cs`、`ResultCategoryOverride.cs`、`StrokeToPoints.cs`、`Templates.cs`、`Visualize.cs`、`MaskRleUtils.cs` |
| `DlcvCsharpApi\Properties\` | 程序集元数据：`AssemblyInfo.cs` |

### 13.2 依赖与运行组件

#### NuGet 依赖

| 包名 | 版本 |
| --- | --- |
| `Newtonsoft.Json` | `13.0.3` |
| `OpenCvSharp4` | `4.10.0.20241108` |
| `OpenCvSharp4.Extensions` | `4.10.0.20241108` |
| `OpenCvSharp4.runtime.win` | `4.10.0.20241108` |
| `System.Buffers` | `4.5.1` |
| `System.Memory` | `4.5.5` |
| `System.Numerics.Vectors` | `4.5.0` |
| `System.Runtime.CompilerServices.Unsafe` | `6.0.0` |

#### 托管配置

`app.config` 仅包含一条程序集绑定重定向：

- `System.Runtime.CompilerServices.Unsafe` 的 `oldVersion="0.0.0.0-6.0.0.0"` 重定向到 `newVersion="6.0.0.0"`

#### 原生组件与固定路径

| 组件 | 当前实现中的加载方式 |
| --- | --- |
| `dlcv_infer.dll` | Sentinel 版本；优先按系统搜索路径加载，失败后回退到 `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer.dll` |
| `dlcv_infer_v.dll` | Virbox 版本；首次普通模型的模型头指定 Virbox 时选用，默认 DLL 创建后不再切换；系统搜索失败后使用 `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer_v.dll` |
| `sntl_adminapi_windows_x64.dll` | 优先按系统搜索路径加载，失败后回退到 `C:\dlcv\bin\sntl_adminapi_windows_x64.dll` |
| `nvml.dll` | `Utils.GetGpuInfo()` 通过 `DllImport` 直接调用 |
| `DLCV Test.exe` | `Model` 的 DVP 模式固定从 `C:\dlcv\Lib\site-packages\dlcv_test\DLCV Test.exe` 启动后端服务 |
| `AIModelRPC.exe` | `Model` 的 RPC 模式优先从当前 AppDomain 目录查找，其次查找 `C:\dlcv\Lib\site-packages\dlcvpro_infer_csharp\AIModelRPC.exe` |

#### 运行模式

| 模式 | 触发条件 | 当前实现中的通信方式 |
| --- | --- | --- |
| DVT | 文件后缀既不是 `.dvp`，也不是 `.dvst`/`.dvso`，且 `rpc_mode=false` | `dlcv_infer.dll` / `dlcv_infer_v.dll` 导出的 C 接口 |
| DVP | 模型路径后缀为 `.dvp` | HTTP，固定服务地址 `http://127.0.0.1:9890` |
| DVS | 模型路径后缀为 `.dvst` 或 `.dvso` | `DvsModel` + `FlowGraphModel` |
| 不支持 | 模型路径后缀为 `.dvsp` | 抛出 `NotSupportedException` |
| RPC | `rpc_mode=true` 且不属于 DVP/DVS 后缀 | 命名管道 `DlcvModelRpcPipe` + 共享内存 |

#### DVP 固定接口

`Model` 在 DVP 模式下使用以下固定接口：

- `GET /docs`
- `GET /version`
- `POST /load_model`
- `POST /get_model_info`
- `POST /api/inference`
- `POST /free_model`

#### RPC 固定协议

`Model` 在 RPC 模式下使用命名管道 `DlcvModelRpcPipe` 发送 JSON 指令，已实现的动作包括：

- `ping`
- `load_model`
- `get_model_info`
- `infer`
- `free_model`

图像数据通过共享内存传递，图像共享内存名格式为 `DlcvModelMmf_<token>`，mask 共享内存名格式为 `DlcvModelMask_<token>`。

---

## 14. 核心类

### 14.1 `Model`

`Model` 是基础推理封装类，实现了 `IDisposable`。

#### 公开面

`Model` 的公开面围绕四类能力组织：生命周期与状态包括空构造、带参构造、`EnableConsoleLog`、`modelIndex`、`OwnModelIndex`、`IsDvpMode`、`FreeModel()`、`Dispose()`；缓存与批量元信息包括 `GetCachedModelInfo()`、`GetCachedMaxShape()`、`GetMaxBatchSize()`、`GetResolvedSubModelBatchItems()`、`ClearModelCache()`；模型信息查询使用 `GetModelInfo()` 和 `GetDvsModelInfo()`；推理入口使用 `Infer()`、`InferBatch()` 与 `InferOneOutJson()`。

#### 模型加载规则

- `.dvp` 后缀进入 DVP 模式。
- `.dvst`、`.dvso` 后缀进入 DVS 模式，`.dvsp` 后缀直接返回不支持错误。
- 其余后缀在 `rpc_mode=true` 时进入 RPC 模式。
- 其余情况进入 DVT 模式。

#### 模型缓存

当 `enableCache=true` 且不是 DVS 流程模型时，缓存键由模型绝对路径的小写规范化值、`device_id` 和运行模式标识 `dvp` / `rpc` / `dvt` 组成；缓存内容保存 `modelIndex`，命中后复用固定的 `DllLoader.Instance`。`ClearModelCache()` 会清空静态模型缓存与加载中集合。DVS 实例还持有执行图和子模型对象，因此忽略 `enableCache`，不能只缓存整体 index。

#### 当前实现中的模式差异

| 模式 | 当前行为 |
| --- | --- |
| DVT | 通过 `dlcv_load_model`、`dlcv_get_model_info`、`dlcv_infer`、`dlcv_free_model_result`、`dlcv_free_model` 工作 |
| DVP | 自动检查后端服务；服务不可用时启动 `DLCV Test.exe --keep_alive`；推理请求固定附带 `return_polygon=true` |
| DVS | 内部创建 `DlcvModules.DvsModel`；直接加载归档时清除遗留 `model_index`，使用包内流程和子模型数据，子模型加载时保存实际 loader。共享恢复才按 `model_bindings` 使用 index，并按实际加载 DLL 查询所属 loader。`GetModelInfo()` 返回普通模型兼容结构，并附加 `loaded_model_meta` 与按模型文件名索引的 `model_info`；`GetDvsModelInfo()` 返回完整流程及全部子模型信息 |
| RPC | 自动启动 `AIModelRPC.exe`；图像通过共享内存传输；结果中的 mask 可通过共享内存回读 |

#### 输入与输出

- 推理前会根据模型信息中解析出的输入通道数完成图像归一化：三通道模型统一转为 `RGB`，单通道模型统一转为灰度；含 `ImagePreprocess` 的模型保留16位无符号单通道原图；其他模型和其他输入继续使用原有8位转换。读取16位文件使用 `ImreadModes.Unchanged`，C#测试程序显示使用线性灰度映射，推理使用独立的原始矩阵。
- `Infer()` 与 `InferBatch()` 统一返回 `Utils.CSharpResult`。
- `Model.InferOneOutJson()` 返回单图 JSON 结果数组。
- DVP 模式下可由 `polygon` 反算 `bbox` 和局部 `Mask`。
- DVT / RPC 模式下 `mask` 优先从共享内存或 `mask_ptr` 读取。
- 无 mask 时输出 `{ "height": -1, "mask_ptr": 0, "width": -1 }`。
- 无监督加速模型当前按实例分割结果契约返回：`task_type=实例分割` 且 `origin_task_type=us`。
- 无监督结果按 `bbox + mask` 的实例项进入 C#，当无异常区域时对应样本 `results` 为空数组。

### 14.2 `FlowGraphModel`

`FlowGraphModel` 是流程图推理封装类，实现了 `IDisposable`。当前实现文件为 `DlcvCsharpApi\flow\FlowGraphModel.cs`。

共享的 Flow 节点分类、统一输入输出字段、模板对象与计时口径见 [模块、流程与模型推理标准文档](模块、流程与模型推理标准文档.md)。

C# 侧公开接口为 `Load()`、`GetLoadedModelMeta()`、`GetModelInfo()`、`GetDvsModelInfo()`、`GetRegistrationPipeline()`、`GetModelBindings()`、`Infer()`、`InferBatch()`、`InferOneOutJson()`、`Benchmark()`、`Dispose()`。模型加载阶段记录每个模型节点的执行顺序、原始模型名和普通模型信息；执行时会把前端图像、`device_id`、`return_json_emit_poly` 和当前流程的 index 模型表写入 `ExecutionContext`，并把 `result_list` 转为结构化结果或 JSON 输出。

### 14.3 `DvsModel`

`DvsModel` 继承 `FlowGraphModel`，用于加载 `.dvst`、`.dvso` 文件。当前实现文件为 `DlcvCsharpApi\flow\DvsModel.cs`。

C# 侧额外处理 `DV\n` 文件头校验、归档内存读取、子模型二进制加载、模型节点 `model_index` 写入和共享绑定恢复；子模型通过 `dlcv_load_model_binary` 加载。

### 14.4 `DllLoader`


`DllLoader.Instance` 在首次普通模型加载时根据模型头 `dog_provider` 选择默认 DLL，此后保持不变。后续普通模型继续使用已选默认 DLL，并分别检查各自所需授权。

`ResolveForIndex` 按进程内实际已加载的目标 DLL 查询并校验支持，返回用于空构造 `Model` 恢复普通模型或流程模型的 loader。它不按编号数值、模型头或 `bit8` 选择；恢复对象先保存实际使用的 loader，再校验接口并绑定，后续查询、推理、绑定和解绑均使用该 loader。普通归档加载使用包内数据并清除遗留 index；只有共享恢复使用已登记的 index。


### 14.5 `sntl_admin_csharp`

`sntl_admin_csharp` 对外提供状态枚举 `SntlAdminStatus`、原生加载器 `SNTLDllLoader`、运行时访问类 `SNTL`、工具类 `SNTLUtils`、`DogProvider` 枚举、`DogInfo` 与 `DogUtils`。`SNTL` 负责建立上下文并提供 `Get()`、`GetSntlInfo()`、`GetDeviceList()`、`GetFeatureList()`、`Dispose()`；`SNTLUtils` 提供静态的 Sentinel 设备列表与特征列表查询，不再自动回退到 Virbox。`Virbox` 合并 `slm_ctrl_get_all_description` 返回的设备描述与 `slm_ctrl_get_offline_local_desc` 返回的本地软锁描述；授权码软锁使用 `user_guid` 作为唯一锁号，特性列表通过 `slm_ctrl_get_license_id` 读取。`DogUtils` 提供 `GetSentinelInfo()`、`GetVirboxInfo()`、`GetAvailableProviders()` 与 `GetAllDogInfo()`，用于同时查询两类授权信息。OpenIVS 不解密模型包内 `dlcv.json`。

---

## 15. Flow 的 C# 实现入口

`post_process/category_block` 由 `flow/modules/CategoryBlock.cs` 执行；配置与结果语义见共用标准第 6.4 节。

### 15.1 执行框架

`ExecutionContext`、`ModuleRegistry`、`GlobalDebug`、`InferTiming`、`TransformationState`、`ModuleImage`、`ModuleIO`、`ModuleChannel` 位于 `DlcvCsharpApi\flow\runtime\ExecutionRuntime.cs` 与 `DlcvCsharpApi\flow\runtime\ModuleRuntime.cs`。`BaseModule` / `BaseInputModule` 提供模块基类。`GraphExecutor` 位于 `DlcvCsharpApi\flow\GraphExecutor.cs`，负责节点排序、连接路由、标量写入、`NormalizeBboxProperties()` 和模型节点预加载；执行时保留流程文件中的节点属性。`LoadModels()` 对 `BaseModelModule` 调用 `LoadModel()`，加载报告记录 `model_index`。模型节点存在 `model_index` 时复用 `ExecutionContext.flow_models` 中由当前 `FlowGraphModel` 持有的模型对象，不再按 `model_path` 重复加载。

### 15.2 模块实现文件

当前模块实现代码位于 `DlcvCsharpApi\flow\modules\`，主要文件包括 `Inputs.cs`、`Models.cs`、`Outputs.cs`、`ImageGeneration.cs`、`ImageRotateByClassification.cs`、`BBoxIoUDedup.cs`、`ImageTransformModules.cs`、`ResultFilterModules.cs`、`MergeModules.cs`、`BoxModules.cs`、`SlidingWindow.cs`、`SlidingMerge.cs`、`PolyFilter.cs`、`ContourSmooth.cs`、`ResultFilterRegion.cs`、`ResultCategoryOverride.cs`、`StrokeToPoints.cs`、`Templates.cs`、`Visualize.cs`。

### 15.3 C# 层补充约定

- `ReturnJson` 会把结果聚合到 `ExecutionContext.frontend_json` 的 `last` 与 `by_node`。
- `VisualizeOnOriginal` 在原图上绘制 mask、轮廓、框和文本。
- `SlidingWindow` 负责切图并写入 `sliding_meta`；`SlidingMergeResults` 负责把结果映射回原图并合并。
- `PolyFilter` 会更新 `extra_info.polyline` 以及相关 `metadata`。
- `ContourSmooth`（`post_process/contour_smooth`）按弧长重采样并执行高斯窗一维复数傅里叶低通平滑（参数 `cutoff` `[1,128]` 默认 `16`、`sample_points` `[32,1024]` 默认 `256`、`mask_threshold` `[0,255]` 默认 `127`、`target_categories`），同步更新 `mask_rle`、`polygon`/`poly` 与 `bbox`。
- 读盘和写盘遵循 OpenCV 的 BGR 语义；调用方负责把三/四通道颜色图整理为 RGB；`Model` 与 `FlowGraphModel` 入口会按模型输入自动做最小必要的通道规整，例如把灰度图补成 RGB、或把三/四通道图压成灰度，但不负责 BGR/BGRA 到 RGB 的颜色顺序转换。
- 当前显式使用的标量键包括 `filename`、`has_positive`、`ok`、`detail`、`kept_count`、`removed_count`。
- 模板相关类型为 `SimpleOcrItem`、`SimpleTemplate` 和 `SimpleTemplateMatchDetail`。
- C# `features/printed_template_match` 从执行上下文读取 `defer_template_creation`。该值为 `true` 且磁盘模板不存在时，模块返回 `template_candidate=true`、`Candidate` OCR 状态、`ok=false` 和空 `TemplateList`，不直接写入模板；关闭时保持自动保存并自匹配的既有行为。
- C# `features/template_match` 与 `features/printed_template_match` 支持节点属性 `count_priority`。启用后按类别分别比较有效项数量，各类别数量一致时直接通过，否则回到普通模板匹配；结果 `detail` 增加 `detected_count`、`expected_count` 和 `image_level_status`。
- 数量优先的类别比较去除首尾空白并忽略大小写，不执行 OCR 易混字符替换；D 面保留 `NG` 类别，A/B/C 面保持印刷 `NG` 文本过滤。完整字段与 C++ 能力边界见共享标准文档第 7.6 节。
