## DlcvDemo 开发文档（可复刻功能规格）

> 目标：任何开发者仅依据本文档，都能实现一个**功能与用户体验一致**的 `DlcvDemo`。允许代码结构不同，但最终呈现给用户的功能、交互、输出文本与可视化效果必须一致（除模型推理本身的不可控差异外）。

窗口保持原有浅色界面；图像画布保持深灰色，标签保持半透明黑色底色，不随窗口主题改变。

### 1. 文档范围与术语

- **软件名称**：`C# 测试程序`（主窗体标题与程序集名称一致）
- **项目/模块**：`DlcvDemo`（WinForms Demo）
- **DLCV SDK**：本 Demo 依赖的推理能力提供方（包含 `dlcv_infer_csharp`、`DlcvModules` 等）
- **模型文件**：深度视觉模型，扩展名包含 `.dvt/.dvo/.dvp/.dvst/.dvso`

### 2. 运行环境与依赖（必须满足）

- **操作系统**：Windows 10/11 x64
- **运行时**：.NET Framework **4.7.2**
- **UI 技术**：Windows Forms
- **图像处理**：OpenCvSharp4
- **JSON**：Newtonsoft.Json
- **本仓库内项目依赖（依赖链与 `*.csproj` 对齐）**：
  - `DlcvDemo` 引用：`DlcvCsharpApi`、`ImageViewer`、`PressureTestRunner`
  - `ImageViewer` 引用：`DlcvCsharpApi`
  - `PressureTestRunner`：无额外项目引用（纯 .NET 代码）

#### 2.1 解决方案与编译配置（必须满足）

- **解决方案**：`OpenIVS.sln`
- **构建入口**：解决方案级构建、项目级构建与发布前构建验证统一通过 MCP 构建工具执行，入口见 `开发文档.md` 的“统一编译说明”
- **平台**：只提供 `x64`（Debug/Release），必须以 **x64** 方式编译与运行
- **启动项目**：`DlcvDemo`
- **输出**：
  - `DlcvDemo`：WinExe；无参数启动不显示控制台，命令行模式连接父控制台并输出 UTF-8 文本
  - 说明：当前源码中 **没有**为 `DlcvDemo` 配置“自动复制 `AIModelRPC.exe`”的构建步骤；若要启用 RPC 模式，请确保 `AIModelRPC.exe` 位于以下任一路径（见 `DlcvCsharpApi/Model.cs` 的查找顺序）：
    - `DlcvDemo` 的输出目录（与主 EXE 同目录）
    - SDK 固定路径：`C:\dlcv\Lib\site-packages\dlcvpro_infer_csharp\AIModelRPC.exe`
  - 正式打包从当前 Python 环境已安装的 `dlcvpro_infer_csharp` 包复制 `AIModelRPC.exe`，并签名后写入新 wheel；打包脚本不会收录 `DlcvDemo.exe` 或其他未列入发布文件清单的 exe。

#### 2.2 运行时外部依赖（必须满足/按功能启用）

> 这些依赖用于保证“加载模型/推理/设备枚举/加密狗检查”行为可用。若缺失，会导致对应功能失败或降级（必须与本文档描述一致）。

- **DLCV 推理 DLL**
  - `dlcv_infer.dll`（Sentinel）与 `dlcv_infer_v.dll`（Virbox）是普通模型运行使用的实际 DLL
  - 首次普通模型加载根据模型头选择默认 DLL，后续普通模型继续使用该 DLL，并逐个检查授权；缺少所需授权时返回错误
- **OpenCvSharp 运行时（必须）**
  - `OpenCvSharpExtern.dll` + OpenCV 相关运行时 DLL（由 `OpenCvSharp4.runtime.win` 提供）
- **GPU 枚举与显存（可选）**
  - `nvml.dll`（NVIDIA 驱动自带）：用于枚举 GPU 名称和读取显卡总显存；枚举失败/缺失时的 UI 表现见 **6.2**
  - 本程序占用的显存通过 Windows DXGI 接口（`dxgi.dll` 的 `IDXGIAdapter3.QueryVideoMemoryInfo` 读取本地显存 `CurrentUsage`）获取当前进程自己的显存，优先按 `nvcuda.dll` 的 `cuDeviceGetLuid` 与 `AdapterLuid` 匹配当前选中的 CUDA 显卡（含对应多节点掩码），避免通过系统性能计数器访问注册表 `HKEY_PERFORMANCE_DATA` 触发第三方钩子闪退；DXGI 不可用或硬件适配器查询失败时“获取模型信息”显示 `CUDA 显存: 不可用`，NVML 不可用时省略总量
- **加密狗检查（可选）**
  - `sntl_adminapi_windows_x64.dll` / `slm_control.dll`：用于读取加密狗信息
  - 缺失时：`检查加密狗` 各列表数量为 0，内容为换行后的空数组 `[]`，不应崩溃
  - 启动时可调用 `GetAllDogInfo()` 显示授权信息；默认 DLL 只在首次普通模型加载时根据模型头确定
- **RPC 模式（按需）**
  - `AIModelRPC.exe`：优先从 `DlcvDemo` 输出目录启动；若不存在，可使用 SDK 固定路径（如 `C:\dlcv\Lib\site-packages\dlcvpro_infer_csharp\AIModelRPC.exe`）
- **DVP 模式（按需，加载 `.dvp` 时启用）**
  - 需要本机后端服务可访问 `http://127.0.0.1:9890`
  - 若服务未启动，SDK 可能尝试启动固定路径程序（例如 `C:\dlcv\Lib\site-packages\dlcv_test\DLCV Test.exe`）；不存在则加载失败

#### 2.3 从零搭建工程（建议步骤，便于复刻）

- **创建解决方案与项目**
  - 创建 WinForms 项目 `DlcvDemo`（.NET Framework 4.7.2，平台 x64）
  - 创建/加入类库项目：`DlcvCsharpApi`、`ImageViewer`、`PressureTestRunner`
- **NuGet 依赖（版本需与现有一致或兼容）**
  - `Newtonsoft.Json (13.0.3)`
  - `OpenCvSharp4 (4.10.0.20241108)` + `OpenCvSharp4.runtime.win` + `OpenCvSharp4.Extensions`
  - `OpenCvSharp4.Windows (4.10.0.20241108)`
  - `System.Drawing.Common (8.0.0)`
  - `System.Buffers (4.5.1)`、`System.Memory (4.5.5)`、`System.Numerics.Vectors (4.5.0)`、`System.Runtime.CompilerServices.Unsafe (6.0.0)`
- **项目引用**
  - `DlcvDemo` 引用：`DlcvCsharpApi`、`ImageViewer`、`PressureTestRunner`
  - `ImageViewer` 引用：`DlcvCsharpApi`
- **编译设置**
  - `DlcvDemo` 与 `ImageViewer` 启用 `AllowUnsafeBlocks=true`（用于 mask 透明叠加相关的 `unsafe` 代码）
  - `DlcvDemo` 统一按 x64 配置编译运行（与解决方案一致）

#### 2.4 图像解码与通道/位深约定（DlcvDemo 与 DlcvCsharpApi，必须一致）

- **Demo**：各推理入口通过 `ImageFileReader.Read(path)` 读图。JPEG、PNG 和 WebP 应用 EXIF 方向（含镜像），TIFF 保留解码器已完成的方向处理，BMP 按实际像素读取；GIF 读取第一帧。PNG/WebP 的透明通道及 PNG/TIFF 的位深保持不变；8 位透明 TIFF 保留 OpenCV/libtiff 的预乘颜色行为。方向按文件内容读取，不依赖扩展名，也不缓存同名文件。显示和推理共用方向处理后的像素；送入 `Model.Infer*` / `InferOneOutJson` 前由 Demo 侧自行预处理：灰度图直接送入，三通道图转为 `RGB`，四通道图转为 `RGB`。
- **API（`Model.cs`）**：经 `PrepareInferImages` → 逐张 `PrepareInferImage` 规整后再进各后端（含 DVS）。
  - **位深**：非 `CV_8U` 时转为 8 位（`ConvertMatDepthTo8U`：16U 按 `1/256`，浮点按值域映射等）。
  - **通道**：`ParseInputChFromModelInfo` 可从 `model_info.input_shapes.*.max_shape` 推断 1 或 3，并缓存到 `_expectedChCache`；调用方负责把三/四通道颜色图整理为 `RGB`，接口再按模型输入自动做最小必要的通道规整，例如把灰度图补成 `RGB`，或把三/四通道图压成灰度。

#### 2.5 命令行推理模式

无参数启动时进入 WinForms GUI。首个参数为 `ui-test` 时执行同一个 `MainWindow` 的自动测试，其他带参数启动由 `CliRunner` 执行无界面模式。无参数启动缺少原生推理 DLL 时显示「需要先安装 dlcv_infer」；任何带参数启动均不显示该系统提示框，异常由 CLI 输出或写入自动测试结果文件。

`infer` 是无界面功能测试，不创建窗口；界面自动验证使用 2.6 的 `ui-test`。

```text
"C# 测试程序.exe" infer --model <path> --image <path> [--threshold <0..1>] [--device <int>] [--with-mask <true|false>] [--output <jsonPath>]
"C# 测试程序.exe" --help
"C# 测试程序.exe" --version
```

- `--model`、`--image` 为必填参数；`--threshold` 省略时读取模型保存值，无有效值时使用 0.5，显式值优先；`--device` 默认 `0`，`--with-mask` 默认 `true`。
- `--device=-1` 表示 CPU，非负整数表示 GPU 编号。
- 普通模型使用 `--threshold` 作为底层推理阈值；`.dvst`/`.dvso` 流程模型只用它过滤最终对外结果，流程内各 `model/*` 节点继续使用流程文件保存的 `threshold`。
- 中文图片路径通过 `File.ReadAllBytes` 与 `Cv2.ImDecode` 解码；三通道和四通道图像分别转换为 RGB。
- 同一次命令分别调用 `Infer` 与 `InferOneOutJson`，摘要包含 `structured`、`json`、`consistent` 和 `threshold_check_passed`。
- `InferOneOutJson` 返回带 `result_list` 的流程判定包装对象时，命令行模式从包装对象中读取结果数组后继续执行双路径一致性检查。
- `structured` 与 `json` 均包含 `count`、`scores`、`categories`、`below_threshold` 和逐目标的 `extra_info` 数组；未提供扩展的目标对应 `null`，两路比较完整扩展对象。
- `--output` 写入无 BOM 的 UTF-8 JSON；该路径不得覆盖模型或图片，父目录必须存在。
- 原生推理运行库仍可能向标准输出写入本地编码日志；机器解析使用 `--output` 文件，不把 stdout 当作单一 JSON 文档。
- WinExe 从交互式 `cmd` 启动时由调用方使用等待方式运行；PowerShell 自动化使用 `Start-Process -Wait -PassThru` 读取退出码。
- 退出码：`0` 为验证通过，`1` 为运行异常，`2` 为参数错误，`3` 为双路径不一致或存在低于阈值的结果。

#### 2.6 UI 自动测试与截图

GUI 自动验证使用同一个 WinForms 主窗口的 `ui-test` 入口，模型、图片和输出路径由参数传入。完整参数、压力测试、截图、状态 JSON 与退出码见 [C# 测试程序自动化入口](C%23测试程序自动化入口.md)。

### 3. 功能边界（必须严格一致）

- **必须具备的功能**：
  - GPU/CPU 设备列表显示与选择
  - 加载模型（多后缀），可选 RPC 模式
  - 打开图片并立即推理
  - 单次推理（对已选择图片重复推理）
  - 推理 JSON（预览结果，支持保存完整 JSON 文件）
  - 获取模型信息（按不同类型显示/摘要显示）
  - 多线程压力测试（性能测试）
  - 一致性测试（检测推理结果不一致并停止）
  - 释放模型、释放所有模型
  - 检查加密狗（显示加密狗ID与特性）
  - 检查环境（显示本机软件组件的检测状态与版本）
  - 图像结果可视化（框/Mask/标签），支持缩放/拖拽/重置/快捷键切换

- **明确不做的功能**（避免不同人实现“加功能”导致不一致）：
  - 不提供相机/视频流推理
  - 不提供批量文件夹推理（除内部压力测试使用 batch_size 重复同一张图）
  - 不提供可配置的推理参数面板（除阈值、batch_size、线程数）
  - 不提供 GPU 列表“刷新”按钮
  - 不提供流程编辑器/可视化编辑

### 4. UI 规格（必须一致）

#### 4.1 主窗体 `MainWindow`

- **窗口标题**：中文模式 `C# 测试程序`，英文模式 `C# Test Program`，其后接 ` v` 与程序集版本号
- **界面语言**：右侧操作区第一行最左的 `En` / `中` 按钮切换，中文模式显示 `En`、英文模式显示 `中`，即时生效并保存语言选择（默认中文）；存储位置见第 9 节
- **结果显示**：结果标题右侧的 `JSON` / `汇总` 按钮切换已缓存的摘要与原始 JSON；摘要模式显示 `JSON`，JSON 模式显示 `汇总`，切换不重新推理。JSON 超过 32,768 个字符时只显示开头，末尾追加“……”；完整结果仍在缓存中，不删减 mask、轮廓或扩展字段。
- **保存结果**：`保存 JSON` 位于原切换按钮左侧，原切换按钮位置不变；在汇总和 JSON 模式均可使用，默认文件名为图片名加 `.json`。选择位置后后台写入无 BOM UTF-8，保存操作使用开始时的完整缓存，不读取文本框预览，也不重新推理。已有文件通过保存对话框确认覆盖；禁止覆盖当前模型和图片。加载模型、开始推理及释放模型时清除旧缓存，无结果时禁用保存按钮；写入失败显示具体错误。
- **启动位置**：屏幕居中
- **默认尺寸**：1160 × 820 逻辑像素；最小尺寸为 1040 × 500 逻辑像素
- **默认字体**：Microsoft YaHei UI，9.75pt
- **窗口图标**：`c_sharp.ico`
- **DPI 感知**：PerMonitorV2（多显示器不同缩放下保持清晰；配置在 `App.config`）
- **布局原则**：
  - 顶部：三行操作区，左侧为加载、推理和测试，中间为设备、数值参数与 `RPC 模式`，右侧为图片、释放和信息操作。语言切换使用右侧操作区第一行最左的 `En` / `中` 按钮。
  - 参数区采用三个等高行，标签、数值输入框和 RPC 选项按所在行垂直居中；批量大小与线程数共用标签列和输入列。
  - 顶部按钮、数值输入框和分组间距只随 DPI 缩放，不随窗口宽度切换尺寸；窗口伸缩时由中间参数区及设备下拉框吸收宽度变化。
  - 下方：左侧为只读多行 TextBox，右侧为现有 ImageViewer，使用 SplitContainer 调整宽度。
  - 控件使用标准 WinForms API，保留蓝色主按钮、红色释放按钮、灰色辅助按钮及浅灰背景；不增加自绘圆角控件。

##### 4.1.1 控件清单与默认值（文本必须一致）

- **按钮**：`加载模型`、`打开图片推理`、`单次推理`、`推理JSON`、`多线程测试`、`一致性测试`、`释放模型`、`释放所有模型`、`检查加密狗`、`检查环境`、`获取模型信息`、语言切换（中文模式 `En`，英文模式 `中`）。
- **下拉框**：设备选择。
- **Label**：`选择显卡`、`线程数`、`batch_size`、`threshold`。
- **数值输入**：
  - 线程数（1-32，默认1）。
  - Batch Size（1-1024，默认1）。
  - Threshold（0.00-1.00，步进0.05，默认0.50）。当已加载模型、已选择图片且没有运行压力/一致性测试时，调整该值会立即重新执行一次“单次推理”并刷新文本与图像结果。
- **复选框**：`RPC模式`（默认不勾选）。

- **文本输出**
  - `richTextBox1`：WinForms 只读多行 TextBox，用于显示错误、模型信息、推理结果文本和测试统计信息。
  - 右键菜单采用原生 ContextMenuStrip，包含撤销、剪切、复制、粘贴、删除、全选和自动换行。
  - 只读状态下，修改内容的菜单禁用；复制和全选仍可使用。
  - `自动换行`为可勾选菜单项；勾选时启用文本换行并关闭水平滚动条，取消勾选时恢复不换行和水平滚动条。

- **图像显示控件**
  - `imagePanel1` 类型：`DLCV.ImageViewer`
  - 默认属性：
    - `ShowStatusText=false`
    - `MaxScale=100`
    - `MinScale=0.5`（实际运行会根据图片动态计算 MinScale）

### 5. 图像显示与可视化（必须一致）

控件：`DLCV.ImageViewer`（继承 Panel）

#### 5.1 交互行为

- **鼠标滚轮缩放**：
  - 放大：当 `scale < MaxScale` 时，`scale × 1.1`
  - 缩小：当 `scale > MinScale` 时，`scale ÷ 1.1`
  - 缩放中心：以鼠标指针位置为中心缩放
  - 按住 `Ctrl` + 滚轮时**不缩放图像**，改为调整标签字体倍率（见下文）
- **左键拖拽平移**：按住左键拖动图片
- **右键单击**：重置缩放为“适配面板并居中”（fit-to-panel）
- **键盘快捷键**（控件需获得焦点，即先左键点击图像区）：

| 快捷键 | 行为 |
| --- | --- |
| `V` | 切换可视化总开关（框 / Mask / polyline / 标签是否绘制） |
| `B` | 切换边界框显示开关（仅控制普通框与旋转框边框，不影响 Mask、折线、标签与状态文本） |
| `C` | 标签文字显示模式循环切换：类别+分数 / 仅类别 / 不显示 |
| `+` / `=` / 小键盘 `+` | 增大标签字体倍率（步进 `1.1`，上限 `MaxLabelFontScale = 5.0`） |
| `-` / 小键盘 `-` | 减小标签字体倍率（步进 `1.1`，下限 `MinLabelFontScale = 0.3`） |
| `0` / 小键盘 `0` | 重置标签字体倍率为 `1.0` |
| `Ctrl + 滚轮` | 调整标签字体倍率，不会缩放图像 |

  - 字体倍率由控件属性 `LabelFontScale` 承载，屏幕渲染字号先按 `clamp(24 * scale, 24, 128) * LabelFontScale` 计算，再除以当前图像缩放 `scale` 换算为图像空间字号，最终不小于 `VisualizationMinFontSize = 8`。
  - 标签字体倍率**只影响类别名与分数文字**的渲染大小；**不影响**边界框线宽，也**不影响**左上角状态文本（`OK` / `NG` / `No Result`）的大小。
  - 边界框显示由控件属性 `ShowBbox` 承载，默认 `true`。`B` 和 `Shift+B` 均可切换，`Ctrl+B` 和 `Alt+B` 不触发。隐藏框时保留原有 Mask、折线、标签与状态文本。`V` 关闭再打开可视化时保留边界框设置，流程判定标记仍按原规则显示。
  - 标签文字显示由控件属性 `LabelDisplayMode` 承载；非 OCR 模型默认 `CategoryAndScore`，OCR 模型在加载后默认 `CategoryOnly`。加载新模型时按 `model_info.task_type` 重新设置默认值，仍可用 `C` 键循环切换。`ShowLabelText` 仅作为兼容旧调用的布尔属性。关闭时仍然绘制框、Mask、polyline 与状态文本。

#### 5.2 绘制规则（框/文字/Mask）

- **底图通道**：`ImageViewer.UpdateImage(Mat)` 在显示前若检测到 **4 通道**，会先 `BGRA2BGR` 再 `ToBitmap`，**不直接可视化四通道**（当前 UI 绘制按三通道位图处理）。
- **超大图显示**：控件保留原尺寸位图。当整图按 4 字节/像素超过 GDI+ 的 32 位缓冲区上限时，只读取当前可见区域，按窗口显示尺寸生成临时位图；放大重新读取原图对应像素。整图与局部 Mask 都只转换可见部分。框、折线、标签和缩放操作继续使用原图坐标，保存可视化保持原图尺寸。
- **输入**：仅可视化 `SampleResults[0]`（Batch中第一张图的结果）。
- **坐标**：基于**原图像素坐标**。
- **可视化输出**：
  - **边界框**：
    - 普通框：绘制矩形 `[x, y, w, h]`。
    - 旋转框：根据 `[cx, cy, w, h, angle]` 绘制四边形。
  - **折线**：当 `CSharpObjectResult.ExtraInfo["polyline"]` 存在且点数不少于 2 时，按原图坐标绘制开放折线。
  - **Mask**：若存在，在框内叠加半透明蒙版（仅有效区域）。
  - **标签**：
    - 有框结果：按 `LabelDisplayMode` 在框上方显示 `{category_name} {score:F2}`、仅 `{category_name}` 或不显示。
    - 无框结果（`with_bbox = false`，如分类、OCR）：标签绘制在图像内部左上角，多个结果时自上而下堆叠，与 C++ 测试程序行为一致。
  - **颜色**：根据类别（OK/NG）区分颜色（如绿/红）。
  - **无结果状态**：当 `SampleResults.Count==0` 时，自动显示左上角状态文本 `No Result`（控件会将 `ShowStatusText` 置为 `true`）。
  - **流程判定状态**：`CSharpSampleResult.Ok` 有值时优先在图像左上角显示带阴影的灰色半透明方块，方块内为绿色 `OK` 或红色 `NG`，不再根据类别名推测状态；`Ok` 无值时保留原有 `ShowStatusText` 行为。
  - **流程输出文本**：`CSharpSampleResult.Ok` 有值时，在左侧预测结果中显示 `流程输出结果：OK` 或 `流程输出结果：NG`；`CSharpSampleResult.Reason` 非空时，紧接下一行显示 `流程输出原因：{reason}`。

### 6. 主流程与状态（必须一致）

#### 6.1 全局状态变量（逻辑等价即可）

- **设备映射表**：设备名称 → device_id（CPU=-1，GPU从0递增）
- **当前模型**：`dynamic model`
  - 可能类型：`dlcv_infer_csharp.Model`
- **当前图片路径**：`string image_path`
- **batch_size**：与 UI 的 `numericUpDown_batch_size` 保持一致
- **压力测试**：`PressureTestRunner pressureTestRunner` + `Timer updateTimer`
- **一致性测试基准**：`baselineJsonResult`（首次推理写入；默认不会在停止测试时清空）
- **停止标志**：`shouldStopPressureTest`
- **模式标志**：`isConsistencyTestMode`

#### 6.2 启动时行为（Form Load）

- 置 `TopMost=false`
- `加载模型`按钮从窗口打开开始即可使用，不等待设备信息或环境检查；设备列表尚未完成时加载模型使用 CPU（device_id=-1）。
- 启动时不自动执行环境检查；环境信息仅在点击`检查环境`后读取。
- 启动后台线程执行“设备信息获取”，完成后更新 UI：
  - 清空设备列表
  - 依次添加 `OpenVINO`（device_id=-2）、`CPU`（device_id=-1），再追加 GPU。
  - 若 GPU 枚举成功：追加每张 GPU 的 `device_name`，映射为 device_id=0,1,2…
  - 默认选择：
    - 有 GPU：选择第一个 GPU（下拉索引 2）
    - 无 GPU：选择 CPU（下拉索引 1）
  - 若 GPU 枚举失败：在 `richTextBox1` 输出：
    - `GPU信息获取失败：\n{device_info_json}`
  - 调用一次 `dlcv_keep_max_clock()`（提升性能一致性）
- **设备选择生效规则（必须一致）**：
  - 主窗体下拉框的 device_id **只在加载时读取**（`加载模型`）
  - 加载完成后再切换下拉框，不会影响当前已加载模型的运行设备

#### 6.3 窗口关闭行为（FormClosing，必须一致）

- 关闭窗口时必须执行以下清理（顺序逻辑等价即可）：
  - 停止正在运行的压力测试/一致性测试（若有）
  - 若当前 `model` 实现 `IDisposable`：调用 `Dispose()` 并置空引用
  - 调用 `Utils.FreeAllModels()` 释放 SDK 侧所有模型
- 关闭过程中不应额外弹出提示框（除非发生未捕获异常，属于实现缺陷）

### 7. 详细功能规格（逐按钮）

> 说明：所有提示语、richTextBox 文本格式、按钮状态切换必须一致。

#### 7.1 加载模型（按钮：`加载模型`）

- **前置条件**：无（可在未选设备时使用；默认CPU=-1），环境检查未执行、正在执行或失败均不影响选择和加载模型。
- **文件选择对话框**：
  - 标题：`选择模型`
  - 过滤器：
    - `深度视觉模型 (*.dvt;*.dvp;*.dvo;*.dvst;*.dvso)|*.dvt;*.dvp;*.dvo;*.dvst;*.dvso|所有文件 (*.*)|*.*`
  - 初始目录/默认文件名：
    - 尝试从 `LastModelPath` 提取（异常忽略）
- **路径与编码约定（避免中文路径踩坑）**：
  - UI 侧拿到的文件路径为 .NET `string`（UTF-16），**保持原样传入**：`new Model(path, deviceId, rpc_mode)`
  - 不要对路径做额外的“转 UTF-8 / 转字节再拼回字符串”等处理；当前实现会在序列化/传输层处理编码细节（例如 JSON `EscapeNonAscii`、RPC 通道 UTF-8），以保证中文路径可用。
- **加载逻辑**：
  - 若存在旧 `model`：置空并触发 GC
  - 读取当前设备ID（由下拉框映射；CPU=-1）
  - 读取 `RPC模式` 复选框：
    - 勾选：`rpc_mode=true`
    - 未勾选：`rpc_mode=false`
  - 创建新模型实例（等价行为即可）：`new Model(path, deviceId, rpc_mode)`
  - **模式说明（需保持一致）**：
    - 模型后缀为 `.dvp`：走 DVP 模式（HTTP 后端服务），`RPC模式` 勾选不影响行为
    - 模型后缀为 `.dvst/.dvso`：走 DVS 模式，`RPC模式` 勾选不影响行为
    - 模型后缀为 `.dvsp`：显示不支持错误，不保存为最近模型
    - 其他（如 `.dvt/.dvo`）：默认走本地 DLL 推理；首次普通模型根据模型头选择默认 DLL，后续普通模型沿用并逐个检查授权；若勾选 `RPC模式`，则使用本地 RPC 服务（依赖 `AIModelRPC.exe`）
  - 实际产品输入由模型加速器一次生成，每次只选择一种加密狗格式，同一产物及流程内子模型只包含该格式。非该生成流程得到的混合格式文件不属于产品输入，不用于扩展接口能力。
  - 加载成功后自动执行一次“获取模型信息”（同 7.4）
- **异常**：
  - 加载失败走 `ReportError("加载模型失败", ex)`：文本框写入错误，GUI 弹窗；`ui-test` 不弹窗。`.dvst` 按文件头与归档长度校验，不受 1MB 下限限制；其他受支持格式小于 1MB 时 API 仍报损坏/不完整。
- **副作用**：
  - 保存 `LastModelPath=所选路径`

#### 7.4 获取模型信息（按钮：`获取模型信息`）

- 前置条件：已加载模型，否则弹窗 `请先加载模型文件！`
- 调用 `model.GetModelInfo()` 返回 JSON（可能格式多样），显示规则如下：
  - 第一行与单次推理一致，显示 `模型: ` + 完整模型路径
  - 第二行显示本程序显存占用 `CUDA 显存: 本程序 {本程序占用} / 共 {显卡总量}`，本程序占用取当前进程自己的显存，显卡总量取当前选中显卡（未选中显卡时取 0 号显卡）；可用显存计数或 NVML 缺失时显示 `CUDA 显存: 本程序 {本程序占用}` 或 `CUDA 显存: 不可用`；数值保留两位小数，按 1 GB = 1024 MB 换算，不小于 1 GB 时用 GB，否则用 MB
  - 之后若包含 `model_info`：显示 `model_info` 对象
  - 否则：显示原始 JSON

#### 7.5 打开图片推理（按钮：`打开图片推理`）

- 前置条件：必须已加载模型，否则弹窗 `请先加载模型文件！`
- 文件对话框：
  - 标题：`选择图片文件`
  - 过滤器：
    - `图片文件 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tiff;*.tif)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tiff;*.tif|所有文件 (*.*)|*.*`
  - 初始目录/默认文件名：尝试使用 `LastImagePath`
- 用户选定图片后：
  - 保存 `image_path`
  - 保存 `LastImagePath`
  - **立即触发一次“单次推理”**（同 7.6）

#### 7.6 单次推理（按钮：`单次推理`）

- **功能**：对当前图片执行推理并展示结果。
- **前置条件**：
  - 已加载模型。
  - 已选择图片。
- **输入**：
  - 图片：当前选择的图片（`ImreadModes.Unchanged` 读取，原样送入 `Model.InferBatch`，见 2.4）。
  - 参数：UI 设置的 Batch Size、Threshold，强制 `with_mask=true`。
  - Threshold 变化：在模型与图片均已就绪且没有测试运行时，调整 Threshold 控件应等价触发本功能。
- **输出**：
  - **图像**：在界面显示原图及可视化结果。
  - **文本**：按 `模型:`、`图片:`、`批量大小:`、`threshold:`、`推理时间:`、`推理结果:` 的顺序输出模型路径、图片路径、批量大小、阈值、推理耗时及结果详情；且 `richTextBox1` 文本中必须包含字段名 `推理时间:` 与 `推理结果:`。
  - **结果详情**：每条结果固定输出类别、`category_id`、分数、面积、框信息、角度信息和 mask 信息；当 `ExtraInfo` 非空时，在同行追加 `extra_info={ ... }`，内容使用 `Utils.FormatExtraInfoForDisplay()` 生成。
  - **无监督实例结果**：无异常区域时显示 `推理结果: 0个` 与 `未检测到目标。`；有异常区域时按实例输出 `bbox` 与 `mask=宽x高`。
- **异常处理**：若图片无效或推理失败，弹窗提示错误。

#### 7.7 推理 JSON（按钮：`推理JSON`）

- 前置条件同 7.6（模型与图片均必须存在）
- 处理流程：
  - 读取图片（`ImreadModes.Unchanged`）
  - 若 `image.Empty()==true`：输出控制台 `图像解码失败！` 并直接返回（不弹窗、不更新 UI）
  - 将解码后的 `Mat` 原样传入 `InferOneOutJson`（规整见 2.4）
  - 参数 JSON：
  - `threshold = numericUpDown_threshold`
  - `with_mask = true`
  - 调用：`model.InferOneOutJson(image_rgb, params)`
- 使用 `JsonConvert.SerializeObject(json, Formatting.Indented)` 缓存完整文本，`richTextBox1` 按 4.1 的长度限制显示预览；未产生流程判定时为结果数组，产生判定时为包含 `result_list/ok/reason` 的包装对象。“保存 JSON”直接写入该完整缓存。
- **说明**：该功能只输出 JSON 文本，不更新 `imagePanel1` 的图像与可视化结果。
- **前景背景统计**：在流程内连接“前景背景统计”节点的 `image/results`，通过本按钮查看目标 `extra_info` 中的均值、中值及 `null`；不开启普通推理参数或 GUI 统计开关。节点配置见 `模块、流程与模型推理标准文档.md` 6.4.1。
- 异常处理：`ReportError("推理JSON失败", ex)`

#### 7.8 多线程测试（按钮：`多线程测试`）

- 该按钮为**开关**：
  - 若测试正在运行：点击即停止
  - 若未运行：点击即启动“性能测试模式”
- 前置条件同 7.6（模型与图片必须存在）
- 启动逻辑（性能测试模式）：
  - `isConsistencyTestMode=false`
  - `shouldStopPressureTest=false`
  - batch_size、线程数从 UI 读取
  - 读取图片（`Unchanged`），构造 image_list（重复同一张 Mat，与 2.4 一致）
  - 创建 `PressureTestRunner(threadCount, targetRate=1000000, batchSize=batch_size)`
  - 设置 action 为 `ModelInferAction(image_list)`
  - 启动 500ms 定时器刷新统计：
    - 调用 `pressureTestRunner.GetStatistics(false, false)`
    - 在统计内容前增加模型、图片、线程数与批量大小，写入 `richTextBox1`
  - 启动 runner
  - 按钮文字切为 `停止`
  - **说明**：测试过程中只刷新统计文本，不更新 `imagePanel1`
- **启动失败处理**：
  - 弹窗：`启动压力测试失败: {ex.Message}`（标题 `错误`，Error）
- **运行中异常处理**：
  - 任一 worker 推理回调发生异常时必须立即停止测试，并：
    - 弹窗：`压力测试过程中发生错误: {ex.Message}`（标题 `错误`，Error）
    - `richTextBox1.Text = "推理错误: {ex.Message}"`

DlcvDemo 压力测试输出模板（必须一致，含空格、单位与换行）：

```text
模型: {modelPath}
图片: {imagePath}
线程数: {threadCount}
批量大小: {batchSize}

压力测试统计:
运行时间: {elapsedSeconds:F2} 秒
完成请求: {completedRequestsTimesBatchSize}
平均延迟: {averageLatencyMs:F2}ms
平均延迟(SDK): {averageSdkLatencyMs:F2}ms
最大延迟: {maximumLatencyMs:F2}ms
实时速率: {recentRate:F2} 请求/秒
```

说明：模板中的 `完成请求` 为内部完成次数 × batch_size（即处理的图片数）；但字段名仍为“完成请求”。  
说明：模板中的 `实时速率` 同样按（最近窗口内完成次数 × batch_size）/ 时间窗口计算，但字段名仍显示为“请求/秒”。
说明：模板中的 `最大延迟` 为本次运行期间所有已完成请求的最大端到端延迟。
- 停止逻辑：
  - `pressureTestRunner.Stop()`
  - 停止定时器
  - `shouldStopPressureTest=false`
  - 按钮文字恢复为 `多线程测试`
  - `isConsistencyTestMode=false`

#### 7.9 一致性测试（按钮：`一致性测试`）

- 该按钮为**开关**，与 7.8 类似，但模式为一致性检查
- 启动逻辑（一致性测试模式）：
  - `isConsistencyTestMode=true`
  - 其余启动过程同 7.8
  - 按钮文字切为 `停止`
  - 定时器输出统计时，若 `baselineJsonResult!=null`，则在统计文本后追加：
    - `\n\n基准结果:\n{baselineJsonIndented}`
- **启动失败/运行中异常处理**：同 7.8（仅将提示文案中的“压力测试”替换为“一致性测试”）
- 一致性检查规则（在 worker 线程中执行）：
  - 推理调用使用 `model.InferInternal(image_list, {with_mask:false})`
  - 第一次推理且 `baselineJsonResult==null`：
    - 将本次 JSON 结果保存为基准并直接返回（不比较）
  - 后续推理：
    - 将基准与当前结果分别序列化为**不缩进** JSON 字符串（Formatting.None）
    - 若字符串不一致：
      - 立即置 `shouldStopPressureTest=true`
      - 回到 UI 线程：
        - 停止测试
        - `richTextBox1` 输出（格式必须一致）：
          - `发现推理结果不一致！测试已停止。`
          - `=== 基准结果 ===`
          - `{baselineIndentedJson}`
          - 空行 + `=== 当前结果 ===`
          - `{currentIndentedJson}`
        - 弹窗：`检测到推理结果不一致，测试已停止！`（标题 `结果不一致`，Warning）
        - 将 `baselineJsonResult=null`

> 注意：基准结果默认不会在“手动停止测试/释放模型/重新开始测试”时清空；只在检测到不一致时清空。该行为需保持一致。

#### 7.10 释放模型（按钮：`释放模型`）

- 若测试运行中，先停止测试
- 释放当前模型并清理本地引用
- 按 index 释放时，参数格式无效或编号超出非负 `int` 范围仍可返回参数错误；参数是有效编号时，即使编号已不存在或底层释放返回错误，也返回成功并完成本地清理，重复释放同样成功。底层错误最多附在日志或 `message` 的错误详情中，不保留等待重试状态。界面对象已释放后再次释放也显示成功。
- `richTextBox1.Text="模型已释放"`

#### 7.11 释放所有模型（按钮：`释放所有模型`）

- 若测试运行中，先停止测试
- 若 model 可 Dispose：Dispose
- 清理本地模型引用并调用 `Utils.FreeAllModels()`
- 按 index 释放时，参数格式无效或编号超出非负 `int` 范围仍可返回参数错误；参数是有效编号时，即使编号已不存在或底层释放返回错误，也返回成功并完成本地清理，重复释放同样成功。底层错误最多附在日志或 `message` 的错误详情中，不保留等待重试状态。`Utils.FreeAllModels()` 重复调用显示成功。
- `richTextBox1.Text="所有模型已释放"`

#### 7.12 检查加密狗（按钮：`检查加密狗`）

- 调用：`DogUtils.GetAllDogInfo()`（`ShowDogInfo()`）
- Virbox 查询同时覆盖实体设备描述和离线本地软锁描述；授权码软锁的设备列表显示唯一锁号，特性列表显示许可 ID。
- 输出到 `richTextBox1`（格式必须一致）：
  - 标题为 `Sentinel加密狗ID（N个）：`、`Sentinel加密狗特性（N个）：`、`Virbox加密狗ID（N个）：`、`Virbox加密狗特性（N个）：`，其中 `N` 为对应列表元素数量
  - 每个列表使用 JSON 缩进格式，元素各自单独一行；空列表显示 `[]`
  - 四段之间以空行分隔
  - 全部换行使用 `\r\n`，写入左侧多行文本框后按行显示
- 若 Sentinel/Virbox 的 devices 与 features 均为空：在上述内容前追加 `未检测到加密狗` 及空行
- 启动流程可先做一次 `GetAllDogInfo()` 并显示授权状态；推理 DLL 不在此步骤选择，首次普通模型加载时才根据模型头确定默认 DLL

#### 7.13 检查环境（按钮：`检查环境`）

- 环境检查仅由本按钮触发，窗口启动和模型加载不会自动执行，也不等待检查结果。
- 点击后在左侧 `richTextBox1` 以“类型 | 版本 | 路径”显示 NVIDIA 驱动、`dlcv_infer`、ONNX Runtime、TensorRT、CUDA、cuDNN、OpenCV、LibTorch。
- 只读取当前进程实际已加载模块的路径；未加载时显示`未加载`。模块位于当前程序目录时，路径只显示文件名。
- 检查在后台执行。开始时禁用`检查环境`按钮并显示进行提示，完成或发生异常后恢复按钮，避免重复点击阻塞界面。
- TensorRT、CUDA、cuDNN 分别从已加载模块导出的版本函数读取版本；其余组件读取实际 DLL 的版本资源。
- 不扫描目录、环境变量或安装目录，不调用`nvidia-smi`，不主动调用 `LoadLibrary` 或 `FreeLibrary`。
- 每个组件独立处理异常，某个组件无法读取时仍继续显示其他组件的结果；不安装组件，也不修改系统环境变量。

### 8. 错误处理规范（必须一致）

#### 8.1 统一错误输出 `ReportError(title, ex)`

- `richTextBox1.Text = title + "\n" + ex.ToString()`
- 弹窗：`{title}: {ex.Message}`（标题 `错误`，Error）

#### 8.2 必须出现的提示弹窗（文案必须一致）

- 未加载模型：`请先加载模型文件！`
- 未选择图片：`请先选择图片文件！`
- 一致性不一致：`检测到推理结果不一致，测试已停止！`（标题 `结果不一致`）

### 9. 配置与持久化（必须一致）

界面语言由 `DlcvDemo/I18n.cs` 写入 `%APPDATA%\dlcv\language.txt`，支持 `zh-Hans`、`zh-Hant` 或 `en`；缺失或无效内容规范化为 `zh-Hans`，遇到预留语种 `ja` 时保留原文件配置不覆盖。中文原文作为翻译键，控件与菜单初次应用时通过 `ConditionalWeakTable` 保存原文，语言切换不覆盖结果和数值等运行期内容。压力统计文本通过 `PressureTestRunner.LocalizeText` 复用同一翻译字典。

使用用户范围设置保存最近路径（跨次启动可复用）：

- `LastModelPath`
- `LastImagePath`

保存时机：

- 加载模型成功选择文件后：写 `LastModelPath`
- 打开图片选择后：写 `LastImagePath`

读取时机：

- 打开对话框时，尝试用对应 Last*Path 设置：
  - `InitialDirectory = Path.GetDirectoryName(Last*Path)`
  - `FileName = Path.GetFileName(Last*Path)`
  - 异常一律忽略（不提示）

### 10. 验收清单

- **设备列表**
  - 启动后，设备下拉框首项必须为 `CPU`，其 device_id=-1
  - 若检测到 GPU，默认选中第一个 GPU（索引1）
  - 若 GPU 枚举失败，`richTextBox1` 必须出现 `GPU信息获取失败：`

- **加载模型**
  - 选择 `.dvt/.dvo/.dvp/.dvst/.dvso` 任一文件均可尝试加载
  - 加载完成后点击/自动触发“获取模型信息”，文本框依次显示模型路径、`CUDA 显存: 本程序 … / 共 …` 和 JSON（或摘要）；本程序占用为当前进程自己的显存，不是整卡已用值
- 加载或重新加载模型时，将模型保存的 `threshold` 回填到控件；缺少有效值时使用 0.5。`ui-test` 未指定 `--threshold` 时沿用保存值，显式参数优先，输出 JSON 记录实际使用值。

- **打开图片推理**
  - 选择图片后必须立即执行一次推理，并在图像区域看到框/Mask/标签（若模型有结果）
  - 文本框必须包含 `推理时间:` 与 `推理结果:`
  - 已有图片结果时调整 `threshold`，必须立即刷新文本框和图像区域的推理结果

- **推理JSON**
  - 文本框输出必须为 JSON（缩进格式）；未产生流程判定时根为结果数组 `[]`，产生判定时根为包含 `result_list/ok/reason` 的包装对象。
  - 点击“推理JSON”不会自动刷新 `imagePanel1`（不应改变当前图像/可视化显示）

- **多线程测试**
  - 点击后按钮文字变为 `停止`
  - 文本框每 0.5s 更新一次，文本格式必须与 **7.8 的统计输出模板**一致
  - 再点击一次停止，按钮文字恢复为 `多线程测试`

- **一致性测试**
  - 点击后按钮文字变为 `停止`
  - 若发生不一致：必须停止测试并弹 Warning，文本框包含“基准结果/当前结果”两段
  - 停止后按钮文字恢复为 `一致性测试`

- **设备切换生效规则**
  - 加载模型后仅切换“选择显卡”下拉框，不会自动重载模型、不会弹窗提示
  - 只有再次点击“加载模型”时，才会读取当前下拉框的 device_id 生效

- **释放**
  - 释放模型后文本框显示 `模型已释放`
  - 释放所有模型后文本框显示 `所有模型已释放`

- **环境检查**
  - 窗口启动和模型加载不会自动执行环境检查，`加载模型`按钮不等待环境检查。
  - 点击`检查环境`后，左侧文本框显示 NVIDIA 驱动、`dlcv_infer`、ONNX Runtime、TensorRT、CUDA、cuDNN、OpenCV、LibTorch 的类型、版本和路径。
  - 缺失组件显示`未加载`；任一组件读取异常不影响其他组件的结果显示。
  - 检查只使用当前进程实际已加载模块，不扫描目录、环境变量或安装目录。
  - 检查期间按钮不可重复点击，完成后恢复可用状态。

- **ImageViewer交互**
  - 滚轮缩放、左键拖拽、右键重置均有效
  - 聚焦后按 `V` 可切换显示/隐藏可视化结果
