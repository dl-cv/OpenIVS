# C++ API 文档

**文档定位**：记录 `dlcv_infer_cpp` 的精确函数签名、数据结构、工程结构、构建配置、依赖、编码路径规则与 C++、C 对外接口。所有内容以当前源码实现为准。

---

## 1. 头文件与命名空间

`post_process/category_block` 由 `flow/modules/ResultFilterModules.cpp` 注册执行；配置与结果语义见共用标准第 6.4 节。

| 头文件 | 说明 |
|--------|------|
| `dlcv_infer.h` | 主接口，包含 `Model`、`Utils`、`DllLoader`、`GetAllDogInfo` |
| `dlcv_sntl_admin.h` | 加密狗工具，包含 `sntl_admin::DogUtils`、`sntl_admin::DogProvider` |
| `flow/FlowGraphModel.h` | 流程图模型，包含 `dlcv_infer::flow::FlowGraphModel` |

命名空间层级：
- `dlcv_infer`：主命名空间
- `dlcv_infer::flow`：流程图（Flow）子命名空间
- `sntl_admin`：加密狗管理命名空间

---

## 2. 核心类与数据结构

### 2.1 结果数据结构

```cpp
namespace dlcv_infer {

struct ObjectResult {
    int categoryId;               // 类别 ID
    std::string categoryName;     // 类别名称（GBK 编码）
    float score;                  // 置信度
    float area;                   // 面积
    std::vector<double> bbox;     // bbox：水平框为 [x, y, w, h]，旋转框为 [cx, cy, w, h]
    bool withMask;                // 是否含 mask
    cv::Mat mask;                 // mask 图像（CV_8UC1）
    bool withBbox;                // 是否含 bbox
    bool withAngle;               // 是否含旋转角度
    float angle;                  // 旋转角度（弧度），-100 表示无效
    json extraInfo;               // 通用扩展信息（统计、折线、业务扩展）


    ObjectResult(int categoryId, const std::string& categoryName, float score,
                 float area, const std::vector<double>& bbox, bool withMask,
                 const cv::Mat& mask, bool withBbox = true, bool withAngle = false,
                 float angle = -100.0f, json extra = nullptr);
};

struct SampleResult {
    std::vector<ObjectResult> results;
    json extraInfo;
    explicit SampleResult(std::vector<ObjectResult> results, json extra = nullptr);
};

struct Result {
    std::vector<SampleResult> sampleResults;
    explicit Result(std::vector<SampleResult> sampleResults = {});
};

struct FlowNodeTiming {
    int nodeId = -1;              // 节点 ID
    std::string nodeType;         // 节点类型
    std::string nodeTitle;        // 节点标题
    double elapsedMs = 0.0;       // 耗时（毫秒）
};

} // namespace dlcv_infer
```

**字段约束**：
- `categoryName` 内部存储为 GBK 编码，便于 Windows UI 直接显示。
- `bbox` 长度规则：水平框 ≥4（`x,y,w,h`），旋转框 ≥4（`cx,cy,w,h`，`angle` 单独字段）。
- `angle` 有效值范围：`> -99.0f` 视为有效；`-100.0f` 视为无效。

`ObjectResult` 是公开 C++ 包装结果，不是底层 DLL 的内部镜像。统计、折线及业务扩展统一保存在 `extraInfo`（没有扩展时可为 JSON `null`），不提供专用统计成员或接收统计参数的构造重载。调用方更新构造调用，并从 `extraInfo` 读取统计键；JSON 与结构化转换均保留键缺失、`null`、数值 `0` 和其他扩展，不补默认统计值。完整语义见 [结果标准](模块、流程与模型推理标准文档.md) 3.3.1。

```cpp
const json& extra = object.extraInfo;
if (extra.is_object() && extra.contains("with_mean")) {
    const bool sampled = extra.at("with_mean").get<bool>();
    const json& value = extra.at("foreground_mean");
    if (!value.is_null()) {
        const double foregroundMean = value.get<double>(); // 0 是有效数值
    }
}
```

中值读取 `with_median`、`foreground_median`、`background_median`，背景均值读取 `background_mean`。`extraInfo` 是 C++ 值对象，由其析构函数管理内存，不调用 C 字符串释放函数。跨 DLL 使用时应配套使用当前公开头文件与库。

`SampleResult.extraInfo` 是图片级扩展，与目标的 `ObjectResult.extraInfo` 分开。距离模块将未舍入 double 写入 `sample.extraInfo["distance"]`，无法计算时为 JSON `null`；JSON 单图包装对象使用同层 `extra_info.distance`，批量时位于各图容器内。原单参数构造仍有效，没有扩展时为 JSON `null`。多个输出按键合并图片扩展，其他字段保留，同名键使用后面的值。C++ 调用方须配套更新头文件与库并重新编译。

### 2.2 流程图相关数据结构

```cpp
namespace dlcv_infer::flow {

struct FlowResultItem {
    int categoryId;
    std::string categoryName;
    float score;
    float area;
    std::vector<double> bbox;
    bool withMask;
    cv::Mat mask;
    bool withBbox;
    bool withAngle;
    float angle;

    static FlowResultItem FromJson(const json& j);
};

struct FlowBatchResult {
    std::vector<std::vector<FlowResultItem>> PerImageResults;
};

} // namespace dlcv_infer::flow
```

---

## 3. DllLoader（DLL 加载器）

`DllLoader` 只在构建 `dlcv_infer_cpp.dll` 时可见。与默认模块选择和共享 index 相关的当前签名如下：

```cpp
class DllLoader {
public:
    static DllLoader& Instance();
    static DllLoader& GetExistingOrDefaultSentinel();
    static DllLoader& ResolveForIndex(int index, int& indexType);
    static DllLoader& EnsureForModel(const std::string& modelPath);
    static DllLoader& EnsureForModel(const std::wstring& modelPath);
    static DllLoader& ForModelBuffer(const unsigned char* modelData, size_t modelSize);

    sntl_admin::DogProvider GetDogProvider() const;
    std::string GetLoadedNativeDllName() const;
    void* NativeModuleIdentity() const noexcept;

    bool SupportsSharedIndex() const;
    bool SupportsDvsRegistry() const;
    int QueryIndexType(int index) const;
    int BindIndex(int index) const;
    int ReleaseIndex(int index) const;
    int RegisterDvsModel(const char* text) const;
    json GetDvsModel(int index) const;
    json GetAllModelsSnapshot() const;
};
```

**DLL 映射**：

| 加密狗类型 | DLL 名称 | 路径 |
|-----------|---------|------|
| Sentinel | `dlcv_infer.dll` | `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer.dll` |
| Virbox | `dlcv_infer_v.dll` | `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer_v.dll` |
| Unknown（无狗） | 不加载 | — |

**默认 DLL 选择**：首次普通模型加载时读取模型头 `dog_provider`，选择对应的 `dlcv_infer.dll` 或 `dlcv_infer_v.dll` 并检查授权。默认 DLL 确定后保持不变；后续普通模型继续使用该 DLL，同时按各自模型头逐个检查授权。模型头无效或缺少授权时返回错误，不切换默认 DLL。

**并发模型加载**：`DllLoader` 全局实例的访问由互斥量串行执行；`Model`、`NativeApi::LoadModel` 和 `NativeApi::LoadModelC` 进入底层模型加载函数时使用同一模型加载互斥量。流程归档的读取与展开不占用该互斥量，流程中的底层子模型加载仍经过相同保护。



---

## 4. Model（模型推理类）

### 4.1 构造与析构

```cpp
class Model {
public:
    Model();
    Model(const std::string& modelPath, int device_id = 0);   // Windows 本地代码页路径
    Model(const std::wstring& modelPath, int device_id = 0);  // UTF-16 路径
    virtual ~Model();

    Model(Model&& other) noexcept;
    Model& operator=(Model&& other) noexcept;
    Model(const Model&) = delete;
    Model& operator=(const Model&) = delete;
};
```

**头文件内联辅助函数**：
```cpp
dlcv_infer::Model CreateModelFromIndex(int index);
```
- 该函数定义在 `dlcv_infer.h` 中，为完全内联实现，不增加 DLL 导出符号，也不改变 `Model` 的数据布局。
- 函数使用默认构造的 `Model`，设置 `modelIndex` 和 `OwnModelIndex=false`，随后立即调用 `GetModelInfo()`，以绑定已有索引并完成模型信息读取。
- `index` 必须是加载或 DVS 登记返回的非负整数；负数、索引不存在、查询错误或多个模块同时命中时抛出异常。
- 创建时先调用所属模块的 `dlcv_bind_index` 增加一次持有，再读取普通模型信息或 DVS 描述。返回对象析构或调用 `FreeModel()` 时通过普通模型释放接口归还这一次持有。

路径构造函数默认使用第一张显卡（`device_id = 0`），可直接传入路径；使用其他设备时显式指定 `device_id`。

**构造函数行为**：
1. 若路径以 `.dvst` / `.dvso` 结尾 → 进入 Flow/DVS 模式，从归档内存读取 `pipeline.json` 和子模型二进制，并通过 `dlcv_load_model_binary` 加载；加载期间不写入模型文件。推理组件缺少该接口时明确返回不支持；归档加载全程使用内存数据。
2. 若路径以 `.dvsp` 结尾 → 抛出 `std::invalid_argument`，不加载文件。
3. `.dvst` 不设 1MB 下限，按 `DV\n` 文件头、JSON 清单及声明长度校验；声明大小须为非负整数，载荷总长度必须与实际剩余长度一致，截断或多余尾部均拒绝。其他受支持格式若文件存在且小于 1MB，仍抛出 `std::runtime_error` 并提示损坏或不完整。内存加载子模型不受此大小下限约束。
4. 否则 → 普通模型模式，通过 `DllLoader` 调用底层 `dlcv_load_model`。首次普通模型根据模型头选择默认 DLL，后续普通模型沿用该 DLL 并逐个检查授权。实际产品输入由模型加速器一次生成，每次只选择一种加密狗格式，同一产物及流程内子模型只包含该格式。非该生成流程得到的混合格式文件不属于产品输入，不用于扩展接口能力。
5. 构造失败时抛出 `std::runtime_error`，错误信息包含底层返回的 JSON。

### 4.2 模型信息

```cpp
json GetModelInfo();
json GetDvsModelInfo();
```
- `GetModelInfo()` 对普通模型返回底层兼容信息并补充 `model_index`。DVS 返回普通模型兼容信息：输入通道和输入形状取首个子模型，任务类型、类别列表和类别数量取最终输出可达的子模型；其中 `model_index` 保持子模型编号，不替换为 DVS 编号。
- `GetDvsModelInfo()` 只支持 DVS，返回登记描述：`schema_version`、`dvs_type`、`model_path`、`device_id`、完整 `pipeline`、`model_bindings`，并包含查询字段 `model_index`、`resource_type:"dvs"`、`code`、`message`。运行时可附加 `loaded_model_meta`、`model_info`、`input_model_node_id` 和 `output_model_node_id`。
- 共享恢复只枚举进程内实际已加载的目标 DLL，不为查询加载其他模块。`dlcv_get_index_type` 对严格的 `{"model_index":整数}` 请求返回 `code=0` 与 `resource_type=model|dvs` 时视为命中，返回 `code=2` 时视为该模块不存在此资源。恰有一个模块命中后固定保存该 loader，先调用 `dlcv_bind_index`，再读取普通模型信息或 DVS 描述。无结果、多个结果、输入错误、内部错误、缺少当前接口、绑定失败或恢复失败均明确报错，不切换其他模块；绑定后的恢复失败使用无后缀普通模型释放接口归还持有。
- DVS 恢复把 `model_bindings` 写入完整 `pipeline` 的模型节点，并让每个不同的子模型 index 在父 DVS 所属模块中建立独立持有；恢复失败和对象释放都会逐一归还这些临时持有。

### 4.3 单图推理

```cpp
Result Infer(const cv::Mat& image, const json& params_json = nullptr);
```
- `image`：输入图像，调用层需确保为 RGB 格式（8UC3）。
- `params_json`：可选推理参数，常见字段见下表。
- 内部调用 `prepareInferInputBatch` 对图像做通道/位深归一化。
- 返回 `Result` 结构，包含 `sampleResults` 数组。

### 4.4 批量推理

```cpp
Result InferBatch(const std::vector<cv::Mat>& image_list, const json& params_json = nullptr);
Result InferBatchPreservingOriginalMask(
    const std::vector<cv::Mat>& image_list,
    const json& params_json = nullptr);
```
- `image_list`：输入图像列表，长度即 batch size。
- 返回结果中 `sampleResults` 长度与输入图像数量一致（Batch=1 时也为 1 个元素）。

### 4.5 JSON 单图输出

```cpp
json InferOneOutJson(const cv::Mat& image, const json& params_json = nullptr);
```
- 返回 JSON 数组，每个元素为单个检测结果对象。
- 字段包含：`category_id`、`category_name`、`score`、`bbox`（`[x,y,w,h]`）、`with_bbox`、`with_angle`、`angle`、`mask`（点数组）、`with_mask`、`area`。
- 普通模式下将底层返回的 `mask_ptr` mask 转换为点数组形式。
- 普通模型不计算统计值，JSON 不输出均值与中值字段；统计字段由独立统计节点输出。C++ 包装结果的统计标志与空值说明见 2.1，C ABI 布局另见 C API 文档。

### 4.6 释放模型

```cpp
void FreeModel();
```
- 持有方释放当前对象创建的普通模型或 DVS 登记；共享恢复对象归还 `dlcv_bind_index` 增加的一次持有。
- 当前对象释放会清理本地模型、流程对象、编号、loader 与缓存引用。
- 共享编号只接受 `0` 到 `INT_MAX`。对象释放只使用已保存的所属模块，不因底层资源失效重新搜索其他模块；本地对象重复释放直接成功。C 包装层对已不存在的有效编号保持本地幂等，参数格式无效或负数返回参数错误。


> **model_index 来源**：普通模型的 `modelIndex` 由底层加载接口返回。直接加载 `.dvst/.dvso` 时清除归档流程中的遗留 `model_index`，使用包内数据重新加载子模型，再从 `dlcv_register_dvs_model` 的成功 JSON 中读取 DVS index。
>
> 共享恢复使用底层登记的 DVS index 和 `model_bindings`。恢复时查询进程内实际加载的 DLL，确认所属 loader 后供全部子模型使用，不根据模型头、`bit8`、编号区段或流程类型重新选择 DLL。
>
> `.dvsp` 不支持推理。需要滑窗处理时使用 `.dvst/.dvso` 中的 Flow 滑窗模块。
> 流程模型推理走 `_flowModel`，不使用 `modelIndex` 调底层。

共享 index 使用 `int` 非负整数，不按编号数值、`bit8`、模型头或资源类型推导所属模块。每个底层模块分别维护普通模型和 DVS 表；加载、DVS 登记及共享绑定成功各增加一次持有，共享持有通过无后缀 `dlcv_free_model` 归还，最后一次释放销毁资源。DVS 销毁时自动归还对每个不同子模型的一次登记持有。释放和 `FreeAllModels()` 不重置编号计数器。底层 `_c` 只保留普通模型加载、推理、释放及结果释放。

底层共享能力由以下五个接口提供：

```cpp
const char* dlcv_register_dvs_model(const char* config_json);
const char* dlcv_get_dvs_model(const char* config_json);
const char* dlcv_get_index_type(const char* config_json);
const char* dlcv_bind_index(const char* config_json);
const char* dlcv_get_all_models();
```

前四项返回 UTF-8 JSON，并由 `dlcv_free_result` 释放。登记接收完整 DVS 描述；查询 DVS、查询类型和绑定的请求严格为 `{"model_index":整数}`。成功统一返回 `code=0/message` 及对应资源字段；输入错误、不存在和内部错误分别返回 `code=1/2/3`。类型查询以 `resource_type=model|dvs` 表示类型，资源不存在时解析 `code=2`，不读取整数类型标量。

### 4.7 计时查询

```cpp
static void GetLastInferTiming(double& dlcvInferMs, double& totalInferMs);
static std::vector<FlowNodeTiming> GetLastFlowNodeTimings();
```
- `dlcvInferMs`：SDK 核心推理耗时。
- `totalInferMs`：流程图总耗时（含前后处理）。
- `FlowNodeTimings`：流程图各节点耗时列表（仅 Flow 模式有效）。
- 数据存储在线程局部变量中，多线程场景下每个线程独立。

---


## 5. Utils（工具类）


### 5.1 模型管理

```cpp
static void Utils::FreeAllModels();
static json Utils::GetAllModels();
```
- `FreeAllModels()` 枚举当前进程实际已加载的推理模块，清理本地 C 模型表和流程模型池后，分别调用各模块的 `dlcv_free_all_models`。
- `GetAllModels()` 不主动加载推理模块，返回 `{code,message,modules}`。成功时 `code=0`；每个模块保留底层 `{code,message,provider,models}` 快照并增加实际 `module_path`。模块返回错误或结构无效时外层 `code` 非零，并保留此前已收集的模块结果，不合并跨模块同编号资源。

### 5.2 设备信息

```cpp
static json Utils::GetDeviceInfo();
```
- 调用底层 `dlcv_get_device_info`。
- 若函数不可用，返回 `{"code": -1, "message": "dlcv_get_device_info 不可用"}`。

### 5.3 GPU 信息

```cpp
static json Utils::GetGpuInfo();
```
- 通过 NVML 动态加载 `nvml.dll` 获取 GPU 列表。
- 返回格式：`{"code": 0, "devices": [{"device_id": 0, "device_name": "..."}, ...]}`。
- NVML 初始化失败时返回包含错误码和消息的 JSON。

### 5.4 锁定最大时钟

```cpp
static void Utils::KeepMaxClock();
```
- 调用底层 `dlcv_keep_max_clock`，建议推理前执行以稳定 GPU 频率。

### 5.5 OCR 推理

```cpp
static Result Utils::OcrInfer(Model& detectModel, Model& recognizeModel, const cv::Mat& image);
```
- 先用 `detectModel` 检测文本区域，再用 `recognizeModel` 识别每个 ROI。
- 识别结果写入原检测结果的 `categoryName` 字段。

### 5.6 JSON 格式化

```cpp
static std::string Utils::JsonToString(const json& j);
```
- 缩进为 4 的格式化 JSON 字符串。

---

## 6. FlowGraphModel（流程图模型）

```cpp
namespace dlcv_infer::flow {

class FlowGraphModel final {
public:
    FlowGraphModel();
    ~FlowGraphModel();
    FlowGraphModel(FlowGraphModel&& other) noexcept;
    FlowGraphModel& operator=(FlowGraphModel&& other) noexcept;
    FlowGraphModel(const FlowGraphModel&) = delete;
    FlowGraphModel& operator=(const FlowGraphModel&) = delete;

    bool IsLoaded() const;
    Json Load(const std::string& flowJsonPath, int deviceId = 0);
    Json GetModelInfo() const;
    Json GetDvsModelInfo() const;
    Json InferOneOutJson(const cv::Mat& image, const Json& paramsJson = Json());
    Json InferInternal(const std::vector<cv::Mat>& images, const Json& paramsJson = Json());
    double Benchmark(const cv::Mat& image, int warmup = 1, int runs = 10);
    std::shared_ptr<dlcv_infer::Model> GetLoadedModelByIndex(int modelIndex) const;
};

} // namespace dlcv_infer::flow
```

**`Load` 行为**：
1. 解析流程 JSON 的 `nodes` 数组。
2. 通过 `GraphExecutor` 加载每个节点引用的模型。
3. 返回加载报告：`{"code": 0, "models": [{"model_path": "...", "status_code": 0, ...}]}`。
4. 若任一模型加载失败，`code != 0`，并提取第一个失败模型的错误信息。

**`InferInternal` 行为**：
1. 将输入图像放入 `ExecutionContext`（键：`frontend_image_mat`、`frontend_image_mats`、`frontend_image_mat_list`）。
2. 执行 `GraphExecutor::Run()`。
3. 从 `frontend_json` / `frontend_json_by_node` 收集各节点输出。
4. 按 `origin_index` 或位置索引映射回原始图像结果。
5. 返回 `{"result_list": [...]}` 格式 JSON。

**前景背景统计结果**

`post_process/foreground_background_statistics` 通过独立 Flow 节点更新统计值，不使用模型推理输入开关。目标 `extra_info` 的均值组使用 `with_mean`、`foreground_mean`、`background_mean`；开启项的状态为 JSON 布尔值，前景与背景值为数值或 `null`，关闭项删除对应三键。中值组使用 `with_median`、`foreground_median`、`background_median`，独立选择且默认关闭；完整端口、采样与重复执行语义见 `模块、流程与模型推理标准文档.md` 6.4.1。

C++ 结构化包装结果通过通用 `extraInfo` 对象读取统计，`InferOneOutJson` 从目标 `extra_info` 返回同一扩展内容，两条路径均保留关闭组的键缺失、空侧 JSON `null` 和有效零值，不补默认统计键；读取示例见 2.1。普通模型和无统计节点的流程不增加统计键。

---

## 7. 加密狗查询

```cpp
json dlcv_infer::GetAllDogInfo();
```
- 返回 `{"sentinel": {...}, "virbox": {...}}`。
- 每个子对象包含 `devices`（设备列表）和 `features`（特性列表）。

```cpp
// sntl_admin::DogProvider 枚举
enum class DogProvider { Unknown, Sentinel, Virbox };

// sntl_admin::DogUtils 静态方法
static DogInfo GetSentinelInfo();
static DogInfo GetVirboxInfo();
static json GetAllDogInfo();
```

---

## 8. 字符串编码转换工具

```cpp
namespace dlcv_infer {

std::wstring convertStringToWstring(const std::string& inputString);   // ANSI → Wide
std::string  convertWstringToString(const std::wstring& inputWstring); // Wide → ANSI
std::string  convertWstringToUtf8(const std::wstring& inputWstring);   // Wide → UTF-8
std::wstring convertUtf8ToWstring(const std::string& inputUtf8);     // UTF-8 → Wide
std::string  convertWstringToGbk(const std::wstring& inputWstring);   // Wide → GBK
std::wstring convertGbkToWstring(const std::string& inputGbk);       // GBK → Wide
std::string  convertUtf8ToGbk(const std::string& inputUtf8);         // UTF-8 → GBK
std::string  convertGbkToUtf8(const std::string& inputGbk);         // GBK → UTF-8

} // namespace dlcv_infer
```

---

## 9. 图像输入预处理

```cpp
namespace dlcv_infer::image_input {

// 将输入图像转换为模型期望通道数和CV_8U
// 调用层已负责 BGR→RGB 转换；此函数负责 1/3/4 通道的补齐或压缩。
cv::Mat NormalizeInferInputImage(const cv::Mat& src, int expectedChannels);

} // namespace dlcv_infer::image_input
```

---

## 10. 调用流程

### 10.1 普通模型

```cpp
#include "dlcv_infer.h"

// 1. 加载
dlcv_infer::Model model("C:/models/my_model.dvt", 0);  // device_id=0

// 2. 推理
cv::Mat image = cv::imread("test.jpg", cv::IMREAD_UNCHANGED);
cv::Mat rgb;
cv::cvtColor(image, rgb, cv::COLOR_BGR2RGB);

nlohmann::json params;
params["threshold"] = 0.5;
params["with_mask"] = true;
params["batch_size"] = 1;

dlcv_infer::Result result = model.Infer(rgb, params);

// 3. 解析结果
for (const auto& sample : result.sampleResults) {
    for (const auto& obj : sample.results) {
        std::cout << obj.categoryName << " score=" << obj.score << std::endl;
    }
}

// 4. 释放（析构自动调用，或显式调用）
model.FreeModel();
dlcv_infer::Utils::FreeAllModels();  // 释放所有模型
```

### 10.2 流程图/DVS 模型

```cpp
// 1. 加载（.dvst / .dvso）
dlcv_infer::Model model("C:/models/pipeline.dvst", 0);

// 2. 推理（与普通模型接口完全一致）
dlcv_infer::Result result = model.Infer(rgb, params);

// 3. 获取计时（Flow 模式会返回节点级耗时）
double sdkMs, totalMs;
dlcv_infer::Model::GetLastInferTiming(sdkMs, totalMs);
auto nodes = dlcv_infer::Model::GetLastFlowNodeTimings();
```

流程模型的 `threshold` 有明确的两层语义：流程内每个 `model/*` 节点始终使用流程文件中自身的 `threshold`；调用 `Infer` / `InferBatch` / `InferOneOutJson` 时传入的 `params["threshold"]` 只在流程执行和结果聚合完成后，对最终对外结果按 `score >= threshold` 进行筛选。该入口参数不会改写任何流程节点属性。

---

## 11. 推理参数 JSON 字段

| 字段名 | 类型 | 默认值 | 说明 |
|--------|------|--------|------|
| `threshold` | float | 普通模型为 0.5；流程未传时不追加过滤 | 普通模型的推理阈值；流程模型中仅筛选最终对外结果，不覆盖节点自身阈值 |
| `with_mask` | bool | true | 是否输出 mask |
| `batch_size` | int | 1 | 批量大小 |
| `device_id` | int | 构造时传入 | GPU 设备 ID（-1 表示 CPU） |

`calc_mean` 不参与模型推理；统计由独立 Flow 节点按 `mean/median` 配置计算。

---


## 12. 错误处理


- 所有错误通过 C++ 异常抛出（`std::runtime_error`、`std::invalid_argument` 等）。
- 底层 C API 返回的错误码封装在异常消息中。
- Flow 模式加载失败时，异常信息包含第一个失败模型的路径和底层错误。
- DVS 解包失败时抛出 `std::runtime_error`，包含具体错误步骤（如 "invalid dvst format"、"pipeline.json not found"）。

---

## 13. 项目范围

- 项目目录：`dlcv_infer_cpp`
- 工程文件：`dlcv_infer_cpp/dlcv_infer_cpp.vcxproj`
- 工程类型：Windows 动态库
- 根命名空间：`dlcvinfercppdll`
- 主要命名空间：
  - `dlcv_infer`
  - `dlcv_infer::flow`
  - `sntl_admin`
- 对外头文件：
  - `dlcv_infer_cpp/dlcv_infer.h`
  - `dlcv_infer_cpp/flow/FlowGraphModel.h`
  - `dlcv_infer_cpp/dlcv_sntl_admin.h`
  - `dlcv_infer_cpp/dlcv_infer_c_api.h`
- C API 的导出函数、结构定义和逐项对照统一写在 `C API文档.md`。

---

## 14. 构建与输出

- 项目级构建与发布前构建验证统一通过 MCP 构建工具执行，解决方案级与项目级入口见 `开发文档.md` 的“统一编译说明”。
- 工程配置：
  - `Debug|Win32`
  - `Release|Win32`
  - `Debug|x64`
  - `Release|x64`
- 平台工具集：`v143`
- Windows SDK 版本：`10.0`
- 字符集：`Unicode`
- 预处理宏：
  - Win32 Debug：`WIN32;_DEBUG;_WINDOWS;_USRDLL;DLCV_INFER_CPP_DLL_EXPORTS`
  - Win32 Release：`WIN32;NDEBUG;_WINDOWS;_USRDLL;DLCV_INFER_CPP_DLL_EXPORTS`
  - x64 Debug：`_DEBUG;_WINDOWS;_USRDLL;DLCV_INFER_CPP_DLL_EXPORTS`
  - x64 Release：`NDEBUG;_WINDOWS;_USRDLL;DLCV_INFER_CPP_DLL_EXPORTS`
- 输出目录仅在 `x64` 配置中显式设置为 `$(SolutionDir)$(Configuration)\`。
- Debug x64 链接库：`opencv_world4100d.lib`
- Release x64 链接库：`opencv_world4100.lib`
- C API 源码与 C++ API 源码使用同一工程配置，统一输出 `dlcv_infer_cpp.dll` 和 `dlcv_infer_cpp.lib`。

当前工程的编译单元按“入口绑定 -> Flow 执行框架 -> 节点实现”三层拆分：

| 分组 | 文件 | 当前职责 |
| --- | --- | --- |
| 入口与外部绑定 | `dlcv_infer.cpp` | `Model`、`Utils`、底层 `dlcv_infer.dll` 绑定、DVS 归档解包、普通模型与 Flow 结果转换 |
| 入口与外部绑定 | `dlcv_infer_c_api.cpp` | C 接口导出、C 结构转换、模型表管理与结果释放 |
| 入口与外部绑定 | `dlcv_sntl_admin.cpp` | 加密狗管理 DLL 绑定、XML 转 JSON、设备与特性查询 |
| Flow 执行框架 | `flow/FlowIndex.h` / `FlowIndex.cpp` | 唯一图像编号、轻量血缘关系表 `FlowRelations`、`ChannelMatcher`、`FlowItem`、`FlowResultLookup` |
| Flow 执行框架 | `flow/GraphExecutor.cpp` | 节点排序、连接路由、属性覆盖、标量端口写入、节点计时 |
| Flow 执行框架 | `flow/FlowGraphModel.cpp` | Flow JSON 加载、`model/*` 预加载、执行上下文初始化、前端结果聚合 |
| Flow 节点公共辅助 | `flow/modules/FlowModuleHelpers.h` | 跨流程模块共用的 JSON、属性读取与几何变换内联辅助函数 |
| Flow 节点实现 | `flow/modules/InputModules.cpp` | 输入图像读取、前端图像接入、测试结果构造 |
| Flow 节点实现 | `flow/modules/ModelModules.cpp` | `model/*` 节点、模型池、批量推理调用 |
| Flow 节点实现 | `flow/modules/OutputModules.cpp` | 图片保存、预览透传、`return_json` 前端结果回写 |
| Flow 节点实现 | `flow/modules/SlidingModules.cpp` | 滑窗切图、滑窗结果回写与合并 |
| Flow 节点实现 | `flow/modules/ImageGenerationModule.cpp`、`ImageRotateByClsModule.cpp`、`BBoxIoUDedupModule.cpp`、`PolyFilterModule.cpp`、`PadPostProcessModule.cpp`、`ContourSmoothModule.cpp`、`ResultFilterRegionModule.cpp`、`StrokeToPointsModule.cpp`、`VisualizeModules.cpp`、`TemplateModules.cpp` | 独立大模块（图像生成、按分类旋转、BBOX 去重、多边形过滤、焊盘补全、轮廓平滑、区域筛选、描边转点、可视化、模板匹配） |
| Flow 节点实现 | `flow/modules/ImageTransformModules.cpp`、`ResultFilterModules.cpp`、`MergeModules.cpp`、`BoxModules.cpp`、`CheckModules.cpp` | 小模块按域分组（图像变换、结果筛选、合并与标签、框几何、判定检查） |

---

## 15. 构建期依赖解析

| 项目 | 当前解析顺序或检查规则 |
| --- | --- |
| OpenCV 头文件目录 | `OpenCV_INCLUDE_DIR` -> `OpenCV_DIR` -> `OpenCV_DIR\include` -> `OpenCV_DIR\..\..\include` -> `$(SolutionDir)third_party\opencv\build\include` -> `$(ProjectDir)..\third_party\opencv\build\include` -> `C:\OpenCV\build\include` |
| OpenCV 库目录 | `OpenCV_LIB_DIR` -> `OpenCV_DIR` -> `OpenCV_DIR\lib` -> `OpenCV_DIR\x64\vc16\lib` -> `$(SolutionDir)third_party\opencv\build\x64\vc16\lib` -> `$(ProjectDir)..\third_party\opencv\build\x64\vc16\lib` -> `C:\OpenCV\build\x64\vc16\lib` |
| DLCV SDK 头文件目录 | `DLCVPRO_INFER_INCLUDE` -> `$(SolutionDir)third_party\dlcvpro_infer\include` -> `$(ProjectDir)..\third_party\dlcvpro_infer\include` -> `C:\dlcv\Lib\site-packages\dlcvpro_infer\include` |
| `ValidatePortableDeps` | 仅在 `x64` 构建前执行，检查 `opencv2\core.hpp` 是否存在，以及 Debug/Release 所需的 `opencv_world4100d.lib` / `opencv_world4100.lib` 是否存在 |

---

## 16. 运行期依赖与固定加载路径

| 组件 | 当前加载方式 | 缺失时行为 |
| --- | --- | --- |
| `dlcv_infer.dll` | 检测到 Sentinel 时加载；两类加密狗同时存在时也选择此 DLL；先按系统搜索路径查找，再回退到 `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer.dll` | 弹框 `需要先安装 dlcv_infer`，并抛出 `need install dlcv_infer first` |
| `dlcv_infer_v.dll` | 未检测到 Sentinel、但检测到 Virbox 时加载；查找顺序为系统搜索路径，再到 `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer_v.dll` | 弹框 `需要先安装 dlcv_infer`，并抛出 `need install dlcv_infer first` |
| 无加密狗 | `AutoDetectProvider()` 返回 `DogProvider::Unknown`；创建空 `DllLoader`，不 `LoadLibrary` 任何推理 DLL | 不弹框、不抛异常；加载模型时再报「未检测到授权」 |
| `sntl_adminapi_windows_x64.dll` | `SNTLDllLoader` 先按系统搜索路径查找，再回退到 `C:\dlcv\bin\sntl_adminapi_windows_x64.dll` | 切换为空代理：`context_new/get` 返回 `SNTL_ADMIN_LM_NOT_FOUND`，`context_delete` 返回成功，`free` 为空函数 |
| `libsntl_adminapi.so`（Linux） | 固定查找路径 `/usr/local/dlcv/lib/libsntl_adminapi.so` | 路径不存在时，Sentinel 加密狗检测返回空列表 |
| `nvml.dll` | `Utils::GetGpuInfo()` 与 NVML 包装函数运行时 `LoadLibraryA("nvml.dll")` | `GetGpuInfo()` 返回错误 JSON；初始化失败时 `code=1`，取设备数失败时 `code=2` |

---

## 17. 编码与路径规则

| 方向 | 导出函数 |
| --- | --- |
| 本地 ANSI 与 `wstring` | `convertStringToWstring()`、`convertWstringToString()` |
| UTF-8 与 `wstring` | `convertWstringToUtf8()`、`convertUtf8ToWstring()` |
| GBK 与 `wstring` | `convertWstringToGbk()`、`convertGbkToWstring()` |
| UTF-8 与 GBK | `convertUtf8ToGbk()`、`convertGbkToUtf8()` |

当前实现使用的编码页是 `CP_ACP`、`CP_UTF8` 和 `936`。`Model(const std::string&, int)` 先尝试把路径按 UTF-8 解码并回转校验，回转一致时按 UTF-8 处理，不一致时按 GBK 处理；`Model(const std::wstring&, int)` 先转 UTF-8 后走同一流程。Flow 内部 `model_path` 固定使用 UTF-8，`ModelPool` 创建 `dlcv_infer::Model` 前再转为 GBK。

---

## 18. C++ 对外类型

共享结果语义、JSON 字段语义、Flow 模块分类、模板对象语义和计时口径见 [模块、流程与模型推理标准文档](模块、流程与模型推理标准文档.md)。

### 18.1 对外类型名

| 类型 | 当前字段 |
| --- | --- |
| `ObjectResult` | `categoryId`、`categoryName`、`score`、`area`、`bbox`、`withMask`、`mask`、`withBbox`、`withAngle`、`angle`、`extraInfo` |
| `SampleResult` | `results` |
| `Result` | `sampleResults` |
| `FlowNodeTiming` | `nodeId`、`nodeType`、`nodeTitle`、`elapsedMs` |

以上为 C++ API 对外结构体字段名。C++ 公共成员命名使用 `camelCase`。

### 18.2 Flow 聚合结构

`FlowResultItem`、`FlowByImageEntry`、`FlowFrontendPayload`、`FlowFrontendByNodePayload`、`FlowBatchResult` 用于 Flow 结果聚合，属于 C++ 侧内部承载结构。

---

## 19. `Model`

### 19.1 公开面

`Model` 暴露字段 `modelIndex`、`OwnModelIndex`；公开构造为默认构造、`Model(const std::string&, int)`、`Model(const std::wstring&, int)`；禁用拷贝、支持移动。公开成员函数包括 `FreeModel()`、`GetModelInfo()`、`GetDvsModelInfo()`、`Infer()`、`InferBatch()`、`InferBatchPreservingOriginalMask()`、`InferOneOutJson()`、`GetLastInferTiming()`、`GetLastFlowNodeTimings()`、`GetLastInspectionStatus()`、`LoadedDogProvider()` 和 `LoadedNativeDllName()`。

### 19.2 加载、释放与信息查询

`.dvst/.dvso` 进入 FlowGraph 模式，`.dvsp` 直接返回不支持错误，其余走底层普通模型模式。DVS 直接加载先清除归档内遗留的 `model_index`，以内存方式加载子模型，再把规定描述登记到子模型所属底层模块。空 DVS 使用已有默认模块选择方式加载必要底层 DLL。共享恢复按实际已加载模块查询、绑定并读取描述。`GetModelInfo()` 返回普通兼容信息，DVS 的 `model_index` 保持子模型编号；`GetDvsModelInfo()` 返回完整 DVS 描述和运行时模型明细。

### 19.3 推理前图像规整

`prepareInferInputBatch()` 会先从模型信息推断目标通道数，并用 `_expectedChCache` 缓存结果。DVS/Flow入口先保留16位灰度，让每个普通子模型按自身配置处理；流程汇总的第一个子模型信息不用于提前转换位深。普通模型信息顶层 `pipeline` 数组包含 `type="ImagePreprocess"` 时，`CV_16UC1` 输入保留原始像素、单通道和位深，经现有 JSON 输入字段 `dtype="uint16"` 送入 SDK，由模型保存的 `ImagePreprocess` 处理器映射为 8 位；文件读取需使用 `IMREAD_UNCHANGED`。其余输入先统一位深到 `CV_8U`，再按模型输入做最小必要的通道规整：三通道模型会把单通道输入补成 `RGB`，单通道模型会把三/四通道输入压成灰度；接口不负责 `BGR/BGRA -> RGB` 颜色顺序整理，三通道颜色图仍由调用方先按 RGB 送入。

### 19.4 推理、结果与计时

普通模型请求固定组装 `model_index + image_list` 后调用底层推理，`code!=0` 时抛异常。结构化包装阶段会自动补推断 `with_bbox`、`with_angle`，保留通用 `extra_info`，并对 `mask` 做 `clone()`、必要时缩放或反推框。`InferOneOutJson()` 只返回首张图结果；未产生流程判定时返回原结果数组，产生判定时返回 `{"result_list":[...],"ok":true|false,"reason":null|[...]}`。最近一次计时和流程判定状态保存在当前线程；`GetLastInspectionStatus(bool&, std::vector<std::string>&, size_t)` 按图片索引读取最近一次 `Infer`、`InferBatch` 或 `InferOneOutJson` 的状态，未产生状态时返回 `false`。FlowGraph 模式的计时优先使用流程返回的 `timing`。

---

## 20. `Utils`

`Utils` 的公开静态函数包括 `JsonToString()`、`FreeAllModels()`、`GetAllModels()`、`GetDeviceInfo()`、`OcrInfer()`、`GetGpuInfo()`、`KeepMaxClock()` 和 5 个 NVML 包装函数。`GetAllModels()` 只枚举当前已加载模块并保留分模块快照；模块错误或结构无效时外层返回非零状态。`FreeAllModels()` 对当前已加载的全部推理模块执行全量释放。其余函数保持既有行为。

---

## 21. `sntl_admin`

公开类型为 `SntlAdminStatus`、`SNTLDllLoader`、`SNTL`、`SNTLUtils`、`Virbox`、`DogProvider`、`DogInfo`、`DogUtils` 和 `ParseXmlToJson()`。固定 XML 常量中，`DefaultScope` 的厂商 ID 固定为 `26146`，`HaspIdFormat` 读取 `haspid`，`FeatureIdFormat` 读取 `featureid` 与 `haspid`。`SNTL` 构造时调用 `sntl_admin_context_new`，析构时调用 `Dispose()`，`Dispose()` 再调 `sntl_admin_context_delete`；`Get()` 调 `sntl_admin_get`，成功时返回 `{ "code": 0, "message": "成功", "data": ... }`，失败时返回 `{ "code": <status>, "message": "<状态描述>" }`。`SNTLUtils::GetDeviceList()` 返回 Sentinel 加密狗 ID 数组，`GetFeatureList()` 返回 Sentinel 特性 ID 数组，任一异常都返回空数组 `[]`，不再自动回退到 Virbox。`Virbox` 合并 `slm_ctrl_get_all_description` 返回的设备描述与 `slm_ctrl_get_offline_local_desc` 返回的本地软锁描述；授权码软锁使用 `user_guid` 作为唯一锁号，特性列表通过 `slm_ctrl_get_license_id` 读取。`DogUtils::GetAllDogInfo()` 返回同时包含 Sentinel 与 Virbox 信息的 JSON。

---

## 22. Flow 与 DVS 的 C++ 实现

### 22.1 DVS 归档加载

共享的 Flow 与归档语义见 [模块、流程与模型推理标准文档](模块、流程与模型推理标准文档.md)。C++ 侧从 DVS 归档内存读取 `pipeline.json` 和子模型二进制，先清除流程节点中遗留的 `model_index`，再通过 `dlcv_load_model_binary` 加载；推理组件缺少该接口时明确返回不支持。归档直接加载全程使用包内数据，只有共享恢复使用已登记的 index。


`Model` 只在 `dlcv_load_model_binary` 调用期间读取子模型二进制，不在对象中保存调用方缓冲区。调用方使用匹配版本的头文件和库重新编译。

- 流程归档使用既有 `ModelBinaryStore` 保存只读子模型字节，通过 `ModelPool::AcquireBinary` 调用内存加载接口，不计算整包摘要，不生成解包临时文件。
- 每次读取归档分配新的 `StoreId`；模型池键由 `StoreId`、归档成员键与设备组成。同一次加载中引用同一成员的多个节点共享模型，不同加载实例分别持有模型池引用。
- 普通流程子模型仍按路径和设备查找同一模型池。最后一个引用释放后移除该模型，不保留空闲模型缓存。
- 归档成员名称统一路径分隔符、去除 ASCII 首尾空白和开头的 `./`，名称比较不区分 ASCII 大小写。同名成员逐字节比较：相同内容保留首份，不同内容报错；`pipeline.json` 使用相同检查。
- 节点引用先匹配完整成员名，再匹配文件名；文件名对应多个成员时报错，不自动选择其中一个。
- C 接口调用相同的 C++ `Model` 实现，不单独维护归档加载与子模型缓存。


### 22.2 `FlowGraphModel`

`FlowGraphModel` 公开接口为 `IsLoaded()`、`Load()`、`GetModelInfo()`、`GetDvsModelInfo()`、`InferOneOutJson()`、`InferInternal()`、`Benchmark()`，禁用拷贝、支持移动。`Load()` 从 UTF-8 流程 JSON 读取 `nodes` 并预加载 `model/*` 节点，同时保存每个模型节点的普通模型信息。


流程归档的子模型二进制由 `FlowGraphModel` 的 `_modelBinaryStore` 成员持有；析构、重复加载和移动操作会清理或转移该成员及模型池引用。


### 22.3 `ExecutionContext`

`ExecutionContext` 是轻量键值容器，公开 `Set<T>()`、`Get<T>()`、`Has()`、`Remove()`、`Clear()`；内部用 `shared_ptr<IValue>` 持有值，拷贝时做深拷贝。

### 22.4 `GraphExecutor`

`GraphExecutor` 负责节点排序、连接路由、标量写入、`infer_params` 属性覆盖和 `model/*` 预加载。未注册普通节点会跳过，未注册模型节点会记录到加载报告；当前节点输出连接还会写入 `__graph_current_output_mask` 供部分模块读取。

### 22.5 Flow 结果聚合

聚合读取优先级为 `frontend_payloads_by_node -> frontend_json.by_node -> frontend_json_by_node -> frontend_json.last -> frontend_payload_last`。单图时 `result_list` 直接是结果数组，存在流程判定时根对象同时包含 `ok/reason`；多图时为 `[{ "result_list": [...], "ok": ..., "reason": ... }, ...]`，未产生判定状态的图片不增加这些字段。

### 22.6 已注册 Flow 节点

C++ Flow 节点实现位于 `flow/modules/InputModules.cpp`、`flow/modules/ModelModules.cpp`、`flow/modules/OutputModules.cpp`、`flow/modules/SlidingModules.cpp`、`flow/modules/ImageGenerationModule.cpp`、`flow/modules/ImageRotateByClsModule.cpp`、`flow/modules/BBoxIoUDedupModule.cpp`、`flow/modules/PolyFilterModule.cpp`、`flow/modules/PadPostProcessModule.cpp`、`flow/modules/ContourSmoothModule.cpp`、`flow/modules/ResultFilterRegionModule.cpp`、`flow/modules/StrokeToPointsModule.cpp`、`flow/modules/VisualizeModules.cpp`、`flow/modules/TemplateModules.cpp`、`flow/modules/ImageTransformModules.cpp`、`flow/modules/ResultFilterModules.cpp`、`flow/modules/MergeModules.cpp`、`flow/modules/BoxModules.cpp`、`flow/modules/CheckModules.cpp`。当前注册集覆盖输入、模型、预处理/特征、后处理、输出与模板模块；`features/printed_template_match` 由 `features/template_match` 兼容实现，不包含 C# Flow 的 `defer_template_creation` 候选处理、`count_priority` 数量优先和相应扩展结果字段。当前实现中，`input/*` 从磁盘读图时会把三/四通道输入统一整理为 RGB 语义后再入 Flow，`model/*` 入口不再隐式执行 BGR→RGB 转换，但仍会按模型输入做最小必要的通道规整，`output/save_image` 按内部固定 RGB 语义把三通道/四通道图像转换回 OpenCV 写盘所需的 BGR 语义。

---

## 23. 仅 DLL 构建内部使用的类型

以下类型位于 `#ifdef DLCV_INFER_CPP_EXPORTS` 条件编译区域：

- `DllLoader`


---

生产头文件和生产 DLL 不保留测试导出。共享 index、归档和释放相关测试只放在测试工程中，并通过现有产品接口执行；不得新增测试导出，也不另设测试 DLL 导出方案。

## C++、C 与 JSON 的面积

普通模型的 C++、结构化 C 和 JSON 结果均保留 SDK 返回的 `area`，包括 `0`，不按辅助掩码的非零像素数重算。`dlcv_infer_cpp_infer_c` 内部调用 `InferBatchPreservingOriginalMask`，保留底层掩码的尺寸和像素内容；C++ `InferBatch` 与 JSON `InferOneOutJson` 仍按 bbox 宽高绝对值四舍五入后的尺寸对掩码进行最近邻缩放，JSON 再将其转换为轮廓。

跨入口回归按 SDK 面积比较，掩码尺寸和像素内容按各入口规则分别核查。流程模型保持流程输出语义。

## 设置共享执行内存上限

C 接口为 `int dlcv_set_trt_workspace_limit(int limit)`，C++ 对应 `int dlcv_infer::NativeApi::SetTrtWorkspaceLimit(int limit)`。`limit` 必填，范围 1..32，支持此设置的 SDK 默认值为 2。成功返回 0，非法参数返回 -1 且保留原设置。旧版推理 DLL 缺少该导出时返回 -1，仍可加载模型和推理。

加载模型前调用，设置作用于当前推理 DLL 后续创建的每 GPU 共享执行内存池，已有池保持创建值。应用按模型选择 DLL 时先调用 `DllLoader::EnsureForModel(modelPath)`，再设置上限，最后创建模型。该配置不修改外层线程数。
