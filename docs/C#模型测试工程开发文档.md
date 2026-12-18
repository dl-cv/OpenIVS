# 模型测试工程开发文档

## 1. 目标

控制台测试工程（放在 `Test` 文件夹）：

- `DlcvCSharpTest`（C# / .NET Framework 4.7.2 / x64）
- `dlcv_infer_cpp_test`（C++ / VS2022 / x64）

用于自动化测试以下项目：

- 模型加载成功/失败判断
- 推理成功/失败判断
- 固定模型预测结果回归校验
- 推理结果类别列表输出（按出现次数展开）
- 3 秒平均推理速度
- Batch 推理速度（单独字段）
- 普通模型与流程模型的共享 index 查询、恢复推理和绑定生命周期
- 实际产品输入由模型加速器一次生成，每次只选择一种加密狗格式，同一产物及流程内子模型只包含该格式。非该生成流程得到的混合格式文件不属于产品输入，不用于扩展接口能力。
- 内存泄露专项：仅对 1 个实例分割模型执行
  - 统一回归加载/释放循环 10 次的内存增量
  - `model-load-free-memory-selftest <modelPath> [device] [loopCount] [sampleInterval]` 独立执行指定次数，默认 100 次、每 10 次输出私有内存、工作集、相对增量和活动模型数，并计算排除第 1 次后的线性变化
  - `model-load-free-stage-selftest <modelPath> [device] [loopCount]` 分别输出程序启动、每次加载完成和每次释放完成时的私有内存、工作集与活动模型数，默认循环 3 次
  - `flow-models-memory-selftest <输出JSON> <模型1> [模型2 ...]` 在设备 0 依次加载并保留全部模型；加载前、每次加载后及全部释放后等待 1.5 秒，按 PID 读取 Windows `GPU Process Memory / Dedicated Usage`。输出 UTF-8 JSON，记录各实例专用显存字节数、私有内存、工作集、加载耗时和实际 API 程序集位置，拒绝覆盖已有结果。显存包含该进程的运行库开销。显存测试入口共用 PID 采样：加载前及释放后允许无实例零值，加载后与推理后必须存在当前 PID 实例且总值为正；负计数值立即失败。
  - `demo-four-models-memory-selftest <输出JSON> <图片> <模型1> <模型2> <模型3> <模型4> <DlcvDemo.exe> <DlcvDemo2.exe> <capture-delay-ms>` 在独立 STA 线程运行正式 C# Demo 窗口，模型依次为元件提取、元件检测、IC 检测、无 CAD。四个已加速 PLUS 模型同时驻留设备 0；前三个注入隐藏的 Demo2，调用正式三参数 `RunPipeline`，使用 2560×2560 滑窗、1024×1024 重叠及原有角度归一、ROI 分流和结果回写；第四个执行整板 RGB 推理。测试入口只编入 `DlcvCSharpTest`。
    - 必须由独立不可见 Desktop 和 Job 启动。传入对应构建的两个 Demo EXE；驱动复用其窗体、控件和模型信息显示方法，图像区展示三模型整板结果并关闭密集标签，模型信息区保留原有 CUDA 显存显示。测试 EXE 直接引用 Demo 的应用清单，使用相同的 PerMonitorV2 配置。窗口创建使用原 `UiTestOptions`，固定 `--interactive-dialogs false --language zh-Hans`，历史模型和图片路径、语言均不写入用户设置；隐藏 Demo2 不触发设置读写事件。
    - 所有推理与四个有效索引核验完成后，先写 UTF-8 JSON，再显示原窗口并等待 `capture-delay-ms` 毫秒。等待期间消息循环持续运行且模型保持驻留，结束释放模型并退出。外部截图可等待原窗口出现，标题保持正式程序标题。测试不保存 ROI 裁图。
    - 输出拒绝覆盖已有文件；退出码 0 表示通过，1 表示执行失败。JSON 的 `status` 为 `passed` 或 `failed`，失败包含 `error`；`pid`、`api_assembly`、`demo_assembly`、`demo2_assembly`、`native_modules` 标识进程与实际程序集/DLL，`holdings` 记录四个路径、有效索引、资源类型及 DVS 信息，`loaded_models` 保留后端查询结果。`three_model_result` 与 `no_cad_result` 保存各样本类别、分数、框、角度及额外信息，`pipeline_logs` 和四项数量记录正式流程结果。`stages` 包含各时点 UTC、PID 专用显存字节数及计数器实例，`three_model_elapsed_ms`、`no_cad_elapsed_ms` 为推理耗时；`gpu_dedicated_bytes` 为四模型推理后值。元件、IC、无 CAD 三路均须有实际结果，局部推理失败按失败返回。
  - `demo-single-model-memory-selftest <输出JSON> <图片> <无CAD模型> <DlcvDemo.exe> <capture-delay-ms>` 复用上述驱动，单独加载无 CAD 模型并执行 RGB 整板推理（`with_mask=false`）。窗口显示该模型的整板结果及原模型信息；输出 `model_count=1`、`loaded_1` 与 `after_single_model_infer` 的 PID 专用显存，`no_cad_result` 与 `no_cad_elapsed_ms` 保存推理结果及耗时。截图等待、隔离运行、结果文件和退出码要求与四模型入口相同。
  - `backend-reuse-selftest <输出JSON> <模型A> <模型B> <图片>` 使用同源分别加速且密文字节不同的两个 DVT，在设备 0 分别建立原图和水平翻转图的非空结果参考，检查两轮不同输入的并发推理、返回对象保持、双向释放及重载。每个模型至少一个参考输入须产生非空结果，且该模型的原图与翻转结果必须不同，否则在并发验证前失败。JSON 保存完整参考结果和各项判定。
  - `memory-validation-selftest` 仅运行 CPU 判定回归，覆盖模型 A/B 参考为空或原图与翻转结果相同、无实例与零值在不同阶段的判定、负值拒绝和多实例求和；不加载模型、不读取 GPU 计数器。
  - 推理 3 秒内存增量

默认模型目录：`Y:\测试模型`
测试 `.dvt` 模型。

## 2. 工程说明

### 2.1 C# 工程

- 工程名：`Test/DlcvCSharpTest`
- 入口文件：`Test/DlcvCSharpTest/Program.cs`
- 依赖项目：`DlcvCsharpApi`
- 关键点：
  - 推理前将图片从 BGR 转为 RGB
  - 结果中的 `Mask` 显式 `Dispose`
  - 支持 `mask-area-selftest` 子命令：独立验证结构化与 JSON 转换保留 SDK 面积（含 `123.5`、`0`），缺失或 `null` 时按有效 mask 补充面积，并覆盖 mask 开关、全零 mask、尺寸不变和最近邻缩放；滑窗合并仍按实际合并区域重算面积。
  - 内存采样使用 `GetProcessMemoryInfo`
  - `trt-workspace-limit-selftest` 使用测试代理检查工作空间上限的非法值、边界值、参数与返回值转发及缺少导出异常，不加载模型。
  - 支持 `demo2-rgb-selftest` 子命令：反射驱动 `DlcvDemo2.Form1` 的私有图片加载与 `RunPipeline`，对同一张图分别执行“Demo2 实际入口 RGB”“手工 RGB”“原始 BGR”三条路径并输出签名比对结果
  - 支持 `shared-index-csharp-selftest` 子命令：验证 C# 加载普通模型后底层 index 查询、底层 C 接口加载普通模型后 C# 恢复、C# 加载 DVST 后流程注册信息读取与 C# 恢复，并检查借用实例释放后持有方仍可推理、持有方释放后 index 被清理

### 2.2 C++ 工程

- 工程名：`Test/dlcv_infer_cpp_test`
- 入口文件：`Test/dlcv_infer_cpp_test/main.cpp`
- 依赖项目：`dlcv_infer_cpp`
- 关键点：
  - 头文件通过工程依赖配置（`AdditionalIncludeDirectories`）引入，代码中使用 `#include "dlcv_infer.h"`，不使用相对路径包含
  - 使用 `GetProcessMemoryInfo` 采样私有内存与工作集
  - 中文路径图片读取使用 `fopen + imdecode`
  - **模型路径编码（非常关键）**：
    - 若调用 `dlcv_infer::Model(const std::string& modelPath, ...)`：`modelPath` 必须是 **GBK(936)/本地 ANSI** 字符串，不要传 UTF-8；否则路径会被二次转换，常见报错为 `load model failed: {"code":1,"message":"[ModelInternal::decode_file] Failed to open file"}`
    - 若调用 `dlcv_infer::Model(const std::wstring& modelPath, ...)`（推荐）：可直接传 Windows UTF-16 路径，内部处理转码，避免测试代码到处写转换函数
  - Windows 控制台保持 GBK。程序内部生成的 UTF-8 文本在输出前转换为 GBK，再通过 `cout` 或 `cerr` 输出，不设置控制台代码页；模型结果中已经是本地编码的类别名不重复转换。

## 3. 默认固定模型回归用例

- `无监督检测_PLUS_s.dvt` -> `无监督-NG1.png`，另一组材料为 `测试-无监督检测_PLUS_s.dvt` 和 `1786969663716.jpg`
- `猫狗-分类_PLUS_s.dvt` -> `猫狗-狗.jpg`
- `猫狗-分类_PLUS_v.dvt` -> `猫狗-狗.jpg`
- `气球-大模型_PLUS_s.dvt` -> `气球.jpg`
- `气球-实例分割_PLUS_s.dvt` -> `气球.jpg`
- `气球-语义分割_PLUS_s.dvt` -> `气球.jpg`
- `手机屏幕-实例分割_PLUS_s.dvt` -> `手机屏幕.jpg`
- `引脚定位-目标检测_PLUS_s.dvt` -> `引脚定位-目标检测.jpg`
- `AOI-旋转框检测_PLUS_s.dvt` -> `AOI-旋转框测试.jpg`
- `文字-OCR_PLUS_s.dvt` -> `OCR-472.jpg`

模型与图片从 `Y:\测试模型` 读取。模型或图片缺失时用例失败。

无监督、气球大模型、气球实例分割、手机屏幕和旋转框各保留两组参考结果。模型与图片的 SHA-256 均匹配时选择对应实测记录，其他输入按原有记录检查。更换模型、图片或批次时单独核实来源和参考结果。

每个用例依次校验样本数量、结果数量、`category_id`、`category_name`、`with_bbox`、`with_mask`、`with_angle`、score、bbox、area、angle 和 mask。数值容差如下：

- score：`0.002`
- bbox：`1.0`
- area：`128.0`
- angle：`0.05`
- mask 非零像素数：`128`

mask 校验包含单通道、宽度、高度和非零像素数。DVT 的 mask 通过 C# API 按 bbox 尺寸缩放，固定基准记录 `CSharpObjectResult.Mask` 的实际输出；面积基准使用 SDK 返回的 `area`，不从缩放后 mask 像素数推导。

## 4. 输出格式

控制台输出 markdown 表格，列如下：

- 模型
- 加载（成功/失败 + 耗时 + 增量 + provider + DLL 名）
- 推理（成功/失败）
- 类别列表（例如：气球，气球）
- 3秒速度
- Batch速度（单独一列，不支持显示 N/A）

表格输出完成后，会追加输出一段“内存泄露专项(仅测1个实例分割模型)”，包含：

- 加载/释放循环10次内存增量
- 推理3秒内存增量

## 5. 可组合命令行

### 5.1 产物与调用方式

两套测试程序提供相同的工作流命令，命令在同一个进程内按顺序执行。`--then` 用于连接多个命令；模型名称只在当前进程内有效，模型释放或进程结束后失效。标准生命周期为“加载 → 信息 → 推理 → 释放”。

- C#：`Test\DlcvCSharpTest\bin\x64\Debug\DlcvCSharpTest.exe`
- C++：`Test\dlcv_infer_cpp_test\Debug\dlcv_infer_cpp_test.exe`

两套程序均提供以下命令：

- `help`
- `load-model`
- `list-models`
- `all-models`（C#，输出按实际已加载模块分组的底层资源快照）
- `model-info`
- `dvs-model-info`
- `infer`
- `infer-json`
- `infer-batch`
- `benchmark`
- `consistency-test`
- `free-model`
- `free-all-models`
- `device-info`
- `gpu-info`
- `dog-info`
- `keep-max-clock`

### 5.2 命令参数

通用参数如下，参数名和取值格式以程序帮助输出为准：

| 命令 | 参数 |
| --- | --- |
| `help` | 无位置参数、无可选参数 |
| `load-model` | `<名称> <模型路径>`；C# 支持 `--device N`、`--rpc true\|false`、`--replace true\|false`；C++ 支持 `--device N`、`--replace true\|false` |
| `list-models` | 无参数，显示当前工作流名称表 |
| `all-models` | 无参数；C# 输出 `Utils.GetAllModels()` JSON，不额外加载其他推理模块 |
| `model-info` | `<名称>` |
| `dvs-model-info` | `<名称>` |
| `infer` | `<名称> <图片>`；支持 `--threshold F`、`--with-mask true\|false` |
| `infer-json` | `<名称> <图片>`；支持 `--threshold F`、`--with-mask true\|false` |
| `infer-batch` | `<名称> <图片>`；支持 `--batch-size N`、`--threshold F`、`--with-mask true\|false` |
| `benchmark` | `<名称> <图片>`；支持 `--batch-size N`、`--warmup N`、`--runs N`、`--threads N`、`--threshold F`、`--with-mask true\|false` |
| `consistency-test`（C#） | `<名称> <图片>`；支持 `--batch-size N`、`--warmup N`、`--runs N`、`--threads N`、`--threshold F`、`--with-mask true\|false` |
| `consistency-test`（C++） | `<名称> <图片>`；支持 `--runs N`、`--threads N`、`--threshold F`、`--with-mask true\|false` |
| `free-model` | `<名称>` |
| `free-all-models` | 无参数 |
| `device-info`、`gpu-info`、`dog-info`、`keep-max-clock` | 无参数 |

其中 `N` 为整数，`F` 为 0 到 1 之间的数值。`--then` 本身不属于任何单独命令的可选参数。

### 5.3 返回状态

- `0`：命令或完整命令串执行成功。
- `1`：模型加载、接口调用、图片读取、推理或释放参数无效。除 `-1` 外的有效 `int` 编号的释放即使资源已不存在或底层报错也按成功处理。
- `2`：命令不存在、位置参数数量错误、参数值错误或命令不支持指定可选参数。
- `3`：保留给程序启动阶段的未处理状态。

工作流结束时，进程会释放仍在当前上下文中的模型。

### 5.4 DVST 完整示例

以下示例在一个 C++ 进程内完成加载、信息查询、流程信息查询、结构化推理、释放：

```powershell
.\Test\dlcv_infer_cpp_test\Debug\dlcv_infer_cpp_test.exe load-model m1 ".\test-data\model.dvst" --device 0 --then model-info m1 --then dvs-model-info m1 --then infer m1 ".\test-data\image.bmp" --threshold 0.5 --then free-model m1
```

以下示例使用 C# 程序执行相同生命周期：

```powershell
.\Test\DlcvCSharpTest\bin\x64\Debug\DlcvCSharpTest.exe load-model m1 ".\test-data\model.dvst" --device 0 --then model-info m1 --then dvs-model-info m1 --then infer m1 ".\test-data\image.bmp" --threshold 0.5 --then free-model m1
```

## 6. 构建与运行

文件筛选截图使用同一目录中的 `.dvp/.dvsp/.dvt/.dvo/.dvst/.dvso` 样本，样本仅用于文件列表显示：
- `DlcvDemo.exe ui-test --model <样本.dvt> --image <样本.png> --output <结果.json> --interactive-dialogs false --language zh-Hans --test-mode model-dialog` 打开正式模型选择窗口，跳过设备初始化。
- `DlcvTest.exe selftest --model-dialog <样本.dvt>` 使用隔离自测窗口打开正式模型选择窗口。
- `dlcv_infer_cpp_qt_demo2.exe --model-dialog-test <样本目录> <结果.json>` 使用隔离 INI 打开元件提取模型选择窗口，输出实际筛选。

这三个入口在 30 秒后退出；通过不可见桌面采集器读取实际窗口，保留完整原生标题栏与文件筛选区。

- 产品打包使用根目录 `1_编译打包.bat`，仅构建 C# 发布所需项目，不构建控制台回归测试。
- 在 Visual Studio 中构建所需的 C++、C、C# 测试工程，再按需要运行以下测试命令。
- `DlcvCSharpTest` 以仅构建方式引用 `DlcvDemo`、`DlcvDemo2`。构建控制台测试工程时同步生成反射自测需要的两个程序；Demo 程序集不作为测试工程的编译引用。

### 6.1 统一测试入口

- 统一测试只使用产品实际 DLL 和现有产品接口。首次普通模型按模型头选择默认 DLL，后续普通模型沿用该 DLL并逐个检查授权；共享 index 按进程内实际加载 DLL 查询。
- 测试代码只放在测试工程，不要求生产 DLL 增加测试导出，不通过替换推理 DLL或另设测试 DLL 构造测试入口。实际模型测试输入遵循单一加密狗格式规则。

`Test\\DlcvCSharpTest\\RunAllTests.ps1 [日志路径]` 是完整验证入口。脚本启动一次 `DlcvCSharpTest.exe all-tests`，统一收集 C# 和原生库输出；测试结束后在控制台显示各组测试状态、耗时及最终统计，原始输出保存到一个日志文件。未提供日志路径时，总日志保存为 `%TEMP%\OpenIVS-DlcvCSharpTest-<GUID>-all-tests.log`；脚本要求自定义日志路径也位于系统临时目录。具体日志文件及清理方式见 [日志专题文档](日志专题文档.md)。

测试程序在单个进程内依次执行无外部参数自测和固定模型回归用例。完整清单执行结束后返回，任一测试失败时返回 `1`，参数或日志路径无效时返回 `2`。

- 单项目日常构建使用 `build_script/build.py`；产品打包与完整回归构建分别使用上述两个独立入口。
- 运行文件：
  - `Test\DlcvCSharpTest\bin\x64\Release\DlcvCSharpTest.exe`
  - `Release\dlcv_infer_cpp_test.exe`
- 通过 `OpenIVS.sln` 构建时，`dlcv_infer_cpp` 与 `dlcv_infer_cpp_test` 的 x64 产物输出到解决方案目录下的 `Debug` 或 `Release`。
- `DlcvCSharpTest.exe` 当前支持的专项自测子命令包括：
  - `model-channel-order-selftest`
  - `cli-anomaly-threshold-selftest`
  - `count-results-selftest`
  - `dvs-rgb-selftest <modelPath> <imagePath>`
  - `demo2-rgb-selftest <extractModelPath> <componentModelPath> <icModelPath> <imagePath>`
  - `flow-batch-selftest <modelPath> <imagePath> [batch]`
  - `category-count-check-selftest`
  - `category-block-selftest <cases.json>`（C# / C++ 共用 `Test/category_block_cases.json`）
  - `shared-index-csharp-selftest <model.dvo> <flow.dvst> <image> [deviceId]`
  - `shared-index-review-selftest [model.dvo] [flow.dvst]`
  - `shared-index-format-selftest`
  - `shared-index-provider-model-selftest`

  - `ui-test-options-selftest`
  - `winforms-mainwindow-selftest`
- `cli-anomaly-threshold-selftest` 不读取模型和图片，检查 CLI 对异常分数、普通分类低分、两路结果不一致及非有限分数的验证结果；运行前需先构建 `DlcvDemo.csproj`。
- `category-block-selftest Test/category_block_cases.json` 验证类别屏蔽注册、完整名称、Unicode 小写与空白、数值标签、多图来源、全屏蔽空条目、上游不变及重复执行。`python Test/generate_category_block_cases.py <Python参考仓库>` 从 Python 模块重新生成预期结果。C# 现有 JSON 解析器将数值 `-0.0` 解析为 `0.0`，对应两项明确跳过；类别名使用字符串 `"-0.0"` 不受此限制。`python Test/prepare_category_block_demo.py <三节点实例分割.dvst> <输出目录>` 生成保留、屏蔽“杯子”、恢复三份流程，随后用两端正式 `infer` 和 `ui-test` 入口验证。
- `ui-test-options-selftest` 反射调用 `DlcvDemo.UiTestOptions.TryParse`，覆盖 `--screenshot` 的 `.png`/`.PNG` 与省略场景，非 `.png` 后缀拒绝，`--screenshot` 与 `--model`、`--image`、`--output`、`--output.tmp` 相同的输出碰撞拒绝，以及 `--output` 的中间 `.tmp` 路径与 `--model`、`--image` 重合拒绝；运行前需先构建 `DlcvDemo.csproj`。
- `winforms-mainwindow-selftest` 在 STA 线程内反射创建真实 `DlcvDemo.MainWindow`（不显示、不启用设备线程），校验 Form 类型、控件 Name/文本与默认 Enabled、三个 NumericUpDown 的范围与默认值及 threshold 步进 `0.05`、原生 Flat 按钮蓝/灰/红配色及 MouseOver/MouseDown 差异，并将窗口设为 MinimumSize 后校验 threshold 完整位于父容器 ClientRectangle 内；运行前需先构建 `DlcvDemo.csproj`。
- `DlcvCSharpTest.exe` 与 `dlcv_infer_cpp_test.exe` 各自提供 `get-model-info <model>`，构造指定模型并把 `GetModelInfo` 返回的完整 JSON 写入标准输出。
- `DlcvCSharpTest.exe` 与 `dlcv_infer_cpp_test.exe` 各自提供 `get-dvs-model-info <model>`，构造指定模型并把 `GetDvsModelInfo` 返回的完整 JSON 写入标准输出；普通模型不支持该接口时，异常写入标准错误并返回非零状态。
- `get-model-info` 接收单个普通模型或流程模型路径；`get-dvs-model-info` 按 C# 公共接口支持范围接收 `.dvst`、`.dvso` 流程模型路径。命令不包含针对指定模型内容的预期值。
- 测试时直接按需调用 C#、C++ 可执行程序的上述命令，检查命令返回状态及标准输出中的 JSON。
- 两个命令成功返回 `0`，模型加载或接口调用异常返回 `1`，参数数量错误返回 `2`。

- `dlcv_infer_cpp_test.exe` 支持 `count-results-selftest`，验证新配置闭区间、非法范围与旧配置兼容逻辑。
- `dlcv_infer_cpp_test.exe` 还支持以下流程模型专项自测：
  - `dvs-rgb-selftest <modelPath> <imagePath> [require-preserved-mask]`
  - `dvs-memory-loading-selftest <modelPath> <imagePath> [device]`
  - `dvsp-reject-selftest <modelPath> [device]`
  - `undersized-model-selftest`：在临时目录生成小于 1MB 的 `.dvt/.dvo/.dvp/.dvso`，检查返回损坏/不完整错误；另验证小型合法 `.dvst` 可加载，损坏文件头、清单和长度被拒绝；`.dvsp` 仍返回不支持
  - `create-model-from-index-selftest <modelPath> [device]`
- `dlcv_infer_cpp_test.exe sliding-merge-selftest` 为无模型回归，覆盖带滑窗元信息的单窗口小数框、正负半整数取整、多窗口合并框和分组首次出现顺序。
- `create-model-from-index-selftest` 检查 C++ 头文件内联辅助函数创建时增加 index 使用次数、对象释放时减少使用次数；流程模型还会检查 `FreeAllModels()` 清空模型池、旧流程对象在底层释放失败后完成本地清理，以及相同流程能够重新加载。
- `DlcvCSharpTest.exe category-count-check-selftest` 与 `dlcv_infer_cpp_test.exe category-count-check-selftest` 验证类型数量规则、同一原图局部结果聚合、粘性 `ok=false`、字符串或数组 `reason`、Flow 输出包装及旧流程兼容行为。
- `dlcv_infer_cpp_test.exe` 支持三模型加载计时子命令：
  - `load-three-models <extractModelPath> <componentModelPath> <icModelPath>`
  - 三个模型按参数顺序串行加载，实时输出各模型加载耗时，完成后输出三次耗时之和。
  - 命令行使用宽字符参数接收中文路径，固定使用 `device_id=0`，不加载单独的预热模型，也不执行额外推理。
  - 流程模型加载期间保留已经加载成功的模型模块，流程对象取得模型池引用后再释放临时模块；每个不同的子模型只执行一次原生加载。
  - 成功返回 `0`，模型加载异常返回 `1`，参数数量错误返回 `2`。
- `DlcvCSharpTest.exe shared-index-format-selftest` 保持 DVT、DVO、DVST 的既有推理比较范围，分别检查 C# 持有/C++ 借用、C++ 持有/C# 借用两种方向。DVSO 的索引共享、描述恢复与释放由混编工程的四格式回归检查。
- `shared-index-csharp-selftest <普通模型> <DVSO流程> <图片> <设备编号>` 可单独验证 DVSO。正式加速器从 AOI DVSP 生成的 ONNX Runtime DVSO，在 CPU -1 与 GPU 0 下均通过双向共享及逐目标推理比较。同一加速配置生成的无 CAD DVSO 在 C++ 滑窗合并按端点取整并保持分组输出顺序后，CPU -1、GPU 0 的最终输出均为两种语言各 34 个目标，完整结果数组及顺序一致；CPU 双向共享推理检查通过。
- `DlcvCSharpTest.exe shared-index-provider-model-selftest` 使用两种加密狗格式各自独立生成的普通模型，验证实际加载 DLL 的索引归属、双向读取和推理结果；两个模型作为各自独立的实际产品输入，不组成混合格式流程，也不以编号数值推导资源类型。
  - `all-tests` 已加入上述共享 index 测试；任一专项返回非零时，统一测试返回失败。
- `DlcvCSharpTest.exe native-c-api-regression-selftest` 使用正式 C ABI 检查不存在模型的 `code=2` 和 `Model not found.`、有效编号重复释放成功，以及 JSON 编号范围和类型。
- `DlcvCSharpTest.exe shared-index-native-rule-selftest` 调用编号脚本输出的 `Release/dlcv_infer_cpp_test.exe shared-index-rules-selftest`，检查退出码并按原生程序的 GBK 输出严格解码；跨语言模型加载与推理仍在同一进程使用正式 C ABI 验证。
- `DlcvCSharpTest.exe shared-index-csharp-selftest` 依次验证普通模型与传入 DVS 流程的双向共享：C# 文件加载后供正式 C/C++ 入口按 index 使用，以及 C/C++ 文件加载后由 `ModelFactory.CreateFromIndex` 恢复。每个方向均检查创建方先释放后共享方仍可读取和推理、共享方先释放后创建方仍可使用、重复释放不重复消耗持有、最终释放后 index 消失。
- `empty-dvs-first-load-selftest` 在没有预先加载推理模块的进程中创建空 DVS，检查默认模块选择、完整 DVS 信息和释放后的索引失效。
- `shared-index-route-selftest` 使用可控委托检查最终五接口、四个共享 JSON 接口的结果释放、唯一模块选择、多模块同编号错误、`code=2` 不存在结果、查询错误不改选、负数 index 拒绝、DVS 登记字段、DVS 查询结果、统一普通释放和 DVS 子模型执行对象不重复 bind/free。
- `shared-index-review-selftest` 使用实际普通模型与 DVST 检查两个共享方生命周期、DVS 子模型持有、最终释放、`Utils.GetAllModels()` 模块快照和列表查询不额外加载 DLL。
- `free-all-modules-selftest` 显式使用两个已加载推理模块，确认相同编号仍分别保留在各自模块快照中，并由 `Utils.FreeAllModels()` 清理全部模块。
- DVS 使用与普通模型相同的非负 `model_index`。恢复时先调用 `dlcv_bind_index`，再读取 `dlcv_get_dvs_model` 描述并创建 C# 执行对象；失败和正常释放均使用普通 `dlcv_free_model` 配对。`GetModelInfo()` 保持普通模型兼容结构，`GetDvsModelInfo()` 返回完整 DVS 信息。
- `dvsp-disabled-selftest` 检查 C# API 对 `.dvsp` 直接返回不支持错误。

说明：

- 固定使用 GPU 设备（`device_id=0`）。
- 默认批量测试的模型目录固定为 `Y:\测试模型`；`load-three-models` 的三个模型路径由命令行参数提供。
- 为避免日志打断阅读：表格在所有测试执行完成后一次性输出（总表）；并在表格末尾追加“汇总”一行。
- 统一回归的内存泄露专项在表格输出后自动执行并单独输出结果，仅对 1 个实例分割模型执行。独立命令 `model-load-free-memory-selftest` 用于较长循环和分段趋势核对。
- `demo2-rgb-selftest` 会输出 `entry_rgb_signature`、`manual_rgb_signature` 与 `raw_bgr_signature`；当 `entry_rgb_signature == manual_rgb_signature` 且与 `raw_bgr_signature` 不同时，判定 Demo2 当前入口保持 RGB 数据流。
- `flow-batch-selftest` 输出每个模型节点的输入数、batch 上限、底层调用次数与最大实际子批；存在多张二阶段输入且最大实际子批大于 1 时通过。

### 6.2 前景背景统计自测

```text
DlcvCSharpTest.exe foreground-background-statistics-selftest
dlcv_infer_cpp_test.exe foreground-background-statistics-selftest
dlcv_infer_cpp_test.exe object-mean-parsing-selftest
```

以上为 C# 与 C++ 独立 Flow 统计节点和公共结果解析的测试入口。检查包括普通模型与无统计节点流程不补统计键、均值与中值两组独立启停、重复执行删除关闭组的三个键、非统计扩展保留，以及 JSON、结构化结果、可视化格式、结果签名、CLI 输出与两路摘要比较。所有统计值必须在目标 `extra_info` 内，目标一级不含统计键；公开结构不含专用统计成员。CLI 摘要回归使用 DlcvDemo 构建产物，执行前须构建 `DlcvDemo.csproj`。

全前景、全背景和无采样域参与结果读取与输出检查；空侧保留 JSON `null`，有效零值保留数值，关闭组保持键缺失，不补 `false/0.0/0.0`。C# 的 `JObject ExtraInfo`、C++ 的 `json extraInfo` 和 C 的 UTF-8 JSON 对象指针均须保留均值、中值、折线及其他扩展；C 结果释放覆盖 `extra_info` 内存，ctypes 声明与公开头文件一致。

其他验收范围包括默认仅均值、严格布尔值、逐目标统计值更新、无 mask、全部通道共同参与标量统计、偶数样本的中值、RLE mask 与区域 mapping、source affine 逆映射后的原图采样、前置图像处理及缩放插值不替换统计来源、mask 最近邻缩放与选区映射、4 元素 XYWH 框和 5 元素弧度旋转框、旋转框候选 `floor(max)+1` 与 mask 缩放 `floor/ceil` 分离、实际 PNG 裁剪／翻转，以及图像和结果其他属性不变。标准 `image_chan/result_chan` 通道须通过实际节点分支路由。预期语义见 `模块、流程与模型推理标准文档.md` 3.3.1、6.4.1；实际覆盖与结果须在构建运行后核验。

## 7. 文档表述规则

- 本文档仅陈述已实现的行为与可复现的结果
- 本文档不包含面向读者的操作指导、偏好表达或推断性表述
- 本文档不引用交互过程中出现的指令性文本

## C# 共享实现位置

C# 在 `DlcvCsharpApi/DllLoader.cs` 中直接解析实际已加载推理模块的最终五接口，不建立托管或 OpenIVS 原生流程记录表。`ModelFactory.CreateFromIndex` 负责模块查询、绑定、DVS 描述读取与失败配对释放；`DvsModel.LoadFromModelBindings` 根据描述建立 C# 执行对象。`Utils.GetAllModels()` 按模块保留底层快照并增加 `module_path`。`DlcvCsharpApi.csproj` 不引用 `dlcv_infer_cpp.vcxproj`，C# 发布清单不复制 `dlcv_infer_cpp.dll` 或其 OpenCV 运行库；混编测试工程仍保留自身所需的 C++/CLI 与包装 DLL 依赖。

### 流程阶段比较

`flow-stage-compare <model> <image> <device> <output-dir> <node-ids>` 在同一进程加载一次 DVS，复用底层子模型索引，为指定节点的执行前缀登记独立测试流程，选择该节点第一个图像与结果输出端口，以同一 RGB 图像和参数分别执行 C# 与正式 C/C++ JSON 入口。节点编号以逗号分隔，输出目录必须尚不存在。结果为 UTF-8 JSON，保存两种语言的结果与差异、子模型索引、实际模块路径与摘要，并检查输入图像在两次调用前后不变；原归档不修改。退出 0 表示所选节点一致，1 表示存在差异。

### 曲线展开方向与实际图片回归

C# 的 `DlcvCSharpTest.exe` 与 C++ 的 `dlcv_infer_cpp_test.exe` 均支持：

- `curve-text-affine-selftest`：24 组直线和弯曲区域，每组检查三处局部映射方向，覆盖水平、斜向、竖直附近和反向；同时执行原有数量、尺寸等检查。
- `curve-text-affine-selftest <image> <polygons-json> <output-dir>`：读取同一实际图片与区域数组，经正式曲线节点输出每个区域的 `region-N.png` 和 UTF-8 `result.json`。区域文件为 `[{"polygon": [[x, y], ...]}, ...]`，坐标采用原图像素；输出目录必须尚不存在。参数使用原默认值：高度 80、采样间距 10、平滑参数 10000、向内缩进 1.5、reflect101。退出 0 表示展开成功，镜像与像素变化由前后结果另行比较。

### 实例分割掩膜开关回归

两个测试程序的 `flow-overhead-selftest` 均可无模型运行，检查节点与入口开关、下游依赖、底层请求、旧模型无效边界框重试和掩膜输出。C++ 的 `lean-flow-selftest` 另行验证结果通道、多分支和去重。C# 的 `flow-instance-seg-filter-selftest [模型路径] [图片路径]` 验证固定筛选用例的两个目标，省略路径时使用原有默认样本。

### 流程 mask 坐标回归

`DlcvCSharpTest.exe flow-mask-transform-selftest` 为无模型测试，覆盖输出节点的90/180/270度旋转、水平/竖直翻转、转置组合、平移与缩放、小数bbox、一般仿射ROI、映射分支、with_mask关闭、输入不变及旋转框兼容。使用不对称二值mask逐像素核验RLE和结构化结果，检查无变换路径保留输入RLE引用。退出0表示通过，1表示断言失败。
