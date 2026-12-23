# C 测试程序开发文档

## 1. 项目概述

| 项目 | 内容 |
| --- | --- |
| 工程名称 | `dlcv_infer_c_qt_demo` |
| 工程路径 | `dlcv_infer_c_qt_demo/` |
| 窗口标题 | `C测试程序` |
| 类型 | Qt Widgets x64 桌面应用 |
| 用途 | 使用 `dlcv_infer_cpp.dll` 导出的 C ABI 验证模型加载、结构化推理、JSON 推理、模型信息、设备信息、多线程调用和结果释放 |

程序界面与 `dlcv_infer_cpp_qt_demo` 保持一致。Qt 界面源码使用 C++17，推理相关代码只包含 `dlcv_infer_c_api.h`，不包含 `dlcv_infer.h`，不使用 `dlcv_infer::Model` 或其他 C++ API 类型。程序通过 `LoadLibraryW` 加载 `dlcv_infer_cpp.dll`，通过 `GetProcAddress` 获取 C 接口函数地址。

核心文件：

- `main.cpp`：初始化 Qt 应用并显示主窗口。
- `MainWindow.cpp` / `MainWindow.h`：窗口控件、C API 调用和多线程测试。
- `DisplayResult.h`：图像显示使用的程序内部结果类型。
- `ImageViewerWidget.cpp` / `ImageViewerWidget.h`：图像、框、旋转框和 mask 显示。
- `dlcv_infer_c_qt_demo.vcxproj`：Debug / Release x64 工程配置。

## 2. 依赖与调用方式

| 依赖 | 用途 |
| --- | --- |
| Qt 6 | 窗口、控件、文件选择和定时刷新 |
| OpenCV 4.10 | 图片读取、BGR/BGRA 转 RGB、mask 复制 |
| `dlcv_infer_c_api.h` | 全部 C 接口声明与六个 C 数据结构；不再需要额外的 `dlcv_data_type_c.h` |
| `dlcv_infer_cpp.dll` | C API 与 C++ API 共用的运行库，通过 `LoadLibraryW` 加载 |

`Test/dlcv_infer_c_test/pure_c_header_test.c` 使用 C 编译模式，只包含 `dlcv_infer_c_api.h`，通过 `LoadLibraryW/GetProcAddress` 解析并调用统一 DLL，同时检查结构声明、函数指针类型和 Windows x64 结构大小。

主要功能映射：

| 界面功能 | C 接口 |
| --- | --- |
| 加载模型 | `dlcv_infer_cpp_load_model_c` |
| 获取加载错误 | `dlcv_infer_cpp_get_last_error_c` |
| 获取模型信息 | `dlcv_infer_cpp_get_model_info_c` |
| 结构化推理 | `dlcv_infer_cpp_infer_with_params_c` |
| JSON 推理 | `dlcv_infer_cpp_infer_json_c` |
| 释放结构化结果 | `dlcv_infer_cpp_free_model_result_c` |
| 释放 JSON 字符串 | `dlcv_infer_cpp_free_string_c` |
| 释放当前模型 | `dlcv_infer_cpp_free_model_c` |
| 释放全部模型 | `dlcv_infer_cpp_free_all_models_c` |
| GPU 信息 | `dlcv_get_gpu_info`，返回值使用 `dlcv_free_result` 释放 |
| 授权设备信息 | `dlcv_infer_cpp_get_all_dog_info_c` |

## 3. 界面与交互

主窗口上方包含三行控件，下方使用水平分隔区显示文本结果和图像结果。

按钮：

| 按钮 | 行为 |
| --- | --- |
| 加载模型 | 选择普通模型或流程模型，加载成功后显示模型信息；OCR 模型将图像区标签默认设为仅类别 |
| 打开图片推理 | 选择图片后立即执行结构化推理 |
| 单次推理 | 使用当前图片、批量大小、阈值参数执行推理 |
| 推理JSON | 调用 JSON C 接口并格式化显示返回内容 |
| 多线程测试 | 按线程数持续调用结构化 C 接口，每 500ms 更新请求数、平均延迟和实时速率 |
| 释放模型 | 释放当前模型索引 |
| 释放所有模型 | 清空 `dlcv_infer_cpp.dll` 保存的全部普通模型和流程模型 |
| 文档 | 打开 SDK 文档地址 |
| 检查加密狗 | 显示 Sentinel 与 Virbox 的设备和特性信息 |
| 获取模型信息 | 显示当前模型信息 JSON |

参数控件：

| 控件 | 范围 | 默认值 |
| --- | --- | --- |
| 选择显卡 | CPU 和检测到的 GPU | 首个 GPU；没有 GPU 时为 CPU |
| `batch_size` | 1～1024 | 1 |
| `threshold` | 0.00～1.00 | 0.50 |
| 线程数 | 1～32 | 1 |

主界面与命令行共用 `ImageFileReader::Decode`：JPEG 应用 EXIF 方向；PNG/WebP 保留通道和位深后处理方向 1–8；TIFF 沿用解码器已有方向处理，避免重复旋转；BMP 按像素读取。GIF 使用 Qt GIF 插件读取首帧，并将完全透明像素的颜色置零，避免去掉 alpha 后显示隐藏的调色板颜色。显示和推理共用方向处理后的图像。三通道 BGR 与四通道 BGRA 在调用 C 接口前转换为连续 RGB 数据；单通道图片保持单通道。输入内存在接口返回前保持有效。

结构化结果在释放前复制为显示数据。类别、分数、普通框、旋转框、mask、面积和角度直接使用本次结构化结果显示；`extra_info` 的 UTF-8 JSON 对象解析为程序内部的通用扩展对象，同时展示均值、中值及空侧 `null`，有效零值仍为数值。不为显示统计再次执行 JSON 推理。mask 在调用结果释放函数前复制到程序内部的 `cv::Mat`，扩展信息解析后不再持有 C 借用指针。节点语义见 `模块、流程与模型推理标准文档.md` 6.4.1，公开 C 结果及释放要求见 `C API文档.md` 3。

窗口可通过 Qt 正式参数 `-platform windows:darkmode=0 -style windows11` 使用浅色模式，样式来自随程序部署的 `qmodernwindowsstyle` 插件；图像画布保持深灰色，标签保持半透明黑色底色，不随窗口主题改变。

点击图像区取得焦点后，按 `B` 或 `Shift+B` 切换普通框和旋转框的边线，掩膜、标签和状态文本保持原样。`ImageViewerWidget::showBbox()` 默认返回 `true`，调用 `setShowBbox(bool)` 更改状态后控件自动重绘。`V` 控制可视化叠加，`C` 循环切换标签模式，两者均保留边界框设置。

### 非交互窗口验证

`ui-test --model <模型> --image <图片> --threshold 0.5 --device <设备> --result-view summary|json [--show-bbox <true|false>]` 使用实际模型和主窗口推理逻辑。`--show-bbox` 默认 `true`，传入 `false` 时仅在本次验证中隐藏普通框和旋转框的边线。Windows 平台传入 `--output <系统临时目录中新建的JSON>`，记录通过状态、目标数和实际结果文本，随后保持正式消息循环 15 秒供隔离桌面采集完整窗口；JSON 视图复用“推理JSON”按钮逻辑。offscreen 平台仍使用 `--screenshot <系统临时目录中新建的PNG>` 保存客户区验证图，不将该图用于完整软件窗口交付。

C Qt Demo 只调用正式 C ABI；C ABI 未提供流程判定读取接口，因此结果中 `inspection_supported=false`、`inspection_consistent=null`，不把该能力记为验证通过。

## 4. 构建与输出

构建命令统一通过项目脚本执行：

```text
python "build_script/build.py" "dlcv_infer_c_qt_demo/dlcv_infer_c_qt_demo.vcxproj" --configuration Debug --platform x64 --target Build --verbosity minimal
```

直接构建项目时，Debug 可执行文件位于：

```text
dlcv_infer_c_qt_demo/Debug/dlcv_infer_c_qt_demo/dlcv_infer_c_qt_demo.exe
```

工程不链接 C API 导入库。运行时通过 `LoadLibraryW` 加载 `dlcv_infer_cpp.dll`，通过 `GetProcAddress` 解析 C 接口；构建后事件复制 `dlcv_infer_cpp.dll`、Qt Core/Gui/Widgets 运行库以及平台、样式和 GIF 解码插件。

### 图像方向回归

复用 `Test/qt_demo/dlcv_infer_c_qt_mask_test.vcxproj` 与 `Test/DemoImageLoadingTest/generate_cases.py`，无需模型或新增测试工程：

```text
python build_script/build.py Test/qt_demo/dlcv_infer_c_qt_mask_test.vcxproj --configuration Release
python Test/DemoImageLoadingTest/generate_cases.py <输出目录>
Test/qt_demo/Release/dlcv_infer_c_qt_mask_test/dlcv_infer_c_qt_mask_test.exe --image-cases <输出目录>/cases.tsv
```

测试比较原始文件与反复覆盖的改名副本，覆盖常见格式、EXIF 方向、灰度、透明、16 位和异常元数据。16 位仅验证读取保持位深，C 推理接口仍要求 8 位输入。

## 5. 已验证能力

| 检查项 | 结果 |
| --- | --- |
| Debug x64 构建 | 通过 |
| 程序启动 | 通过 |
| 窗口标题 | `C测试程序` |
| 控件读取 | 19 个控件完整，顺序与 C++ Qt Demo 一致 |
| C API 导出 | `dlcv_infer_cpp.dll` 导出的 34 个函数存在 |
| GPU 查询 | 返回 `code=0` 和 1 个 GPU |
| 授权设备查询 | 返回 `sentinel` 与 `virbox` |
| C API 控制台测试 | 普通模型原生 JSON 原样转发、流程模型原生 JSON、结构化结果、同索引并发和模型释放检查通过 |
| 模型并发加载 | `--model-load-concurrency` 使用 4 个线程交替加载普通模型和流程模型，并检查所有实例记录的底层 DLL 名称一致；连续执行 5 次均通过 |
| 纯 C 头文件编译 | `pure_c_header_test.c` 由 C 编译器处理，六个结构大小与 C++ 构建一致 |
| DVST 独立加载 | 不同归档加载实例分别持有模型池引用；同一次加载中的相同成员共享模型，加载和推理不生成解包目录 |

## 6. 纯 C 命令行 Demo

### 6.1 工程与调用方式

| 项目 | 内容 |
| --- | --- |
| 工程名称 | `dlcv_infer_c_demo` |
| 工程路径 | `dlcv_infer_c_demo/` |
| 类型 | Windows x64 控制台程序 |
| 头文件 | 只包含 `dlcv_infer_c_api.h` |
| DLL 加载 | `LoadLibraryW(L"dlcv_infer_cpp.dll")` |
| 函数解析 | `GetProcAddress`，解析 C 名称导出 |
| 导入库 | 不链接 `dlcv_infer_cpp.lib` |

程序不依赖 C++ API 头文件，也不直接创建 `dlcv_infer::Model`。运行目录需要放置 `dlcv_infer_cpp.dll` 及其运行依赖；普通模型和流程模型的底层 provider DLL 由该 DLL 按模型授权类型加载。

### 6.2 命令串联

命令使用 `--then` 在同一进程内依次执行，模型名称只在本次进程内有效：

```text
dlcv_infer_c_demo.exe load-model <名称> <模型路径> [--device N] --then list-models
dlcv_infer_c_demo.exe load-model <名称> <模型路径> --then model-info <名称> --then infer <名称> <图片路径>
dlcv_infer_c_demo.exe load-model <名称> <模型路径> --then benchmark <名称> <图片路径> [--threads N] [--runs N]
```

可用命令：

| 命令 | 作用 |
| --- | --- |
| `load-model` | 加载 `.dvt`、`.dvo`、`.dvst` 或 `.dvso` 模型 |
| `list-models` | 列出当前进程已加载模型 |
| `model-info` | 获取普通模型或流程模型信息 |
| `infer` | 执行一次 C 结构化推理 |
| `benchmark` | 多线程重复推理，并比较结果数量、类别、框、分数、mask 和通用扩展信息（包括均值与中值） |
| `free-model` | 释放指定模型 |
| `free-all-models` | 释放当前进程中的全部模型 |

`benchmark` 的线程数范围为 1～32；每次推理使用同一模型索引和同一输入图片，基准结果与后续结果逐项比较，发现差异时返回失败状态。普通模型使用从 0 开始的索引，流程模型使用从 10000 开始的索引。

### 6.3 运行依赖

- `dlcv_infer_cpp.dll`：统一提供 C++ 与 C 导出接口。
- `dlcv_infer.dll` 或 `dlcv_infer_v.dll`：由模型授权类型选择加载。
- OpenCV、Visual C++ 运行库及模型对应的授权组件：按 SDK 安装环境提供。
- 流程模型还需要归档中引用的模型文件能够被流程加载器读取。

`dlcv_infer_c_demo` 不启动 Qt 窗口，可用于验证纯 C 头文件、动态加载、模型信息、结构化推理、流程模型和多线程结果一致性。

### 6.4 单头文件交付

`dlcvpro_infer` wheel `2026.8.26.1a0` 提供 `dlcv_infer_cpp.dll` 和 `include/dlcv_infer_c_api.h`。C 调用端不需要另行获取 `dlcv_data_type_c.h`，但运行时仍需要既有 OpenCV、Visual C++、底层推理 DLL 和模型授权环境。

## 7. Qt C Demo 导出检查

`dlcv_infer_c_qt_demo.exe --check-c-api-exports` 不启动窗口，使用 `LoadLibraryW` 和 `GetProcAddress` 检查 `dlcv_infer_cpp.dll` 的全部 34 个 C 导出函数。检查通过时返回退出码 0，并输出 `C API 导出检查通过`。该检查覆盖 11 个扩展结构化接口、4 个兼容结构化接口和 19 个底层 C 导出接口。

## 8. 控制台模型池释放检查

工程路径：`Test/dlcv_infer_c_test/dlcv_infer_c_test.vcxproj`（C++17 控制台 + OpenCV 4.x，仅调用 C ABI）。

```text
Debug\dlcv_infer_c_test.exe --dvst-pool-release
Debug\dlcv_infer_c_test.exe
```

`--dvst-pool-release` 使用源码中的流程模型与图片输入，检查 C API 加载、推理、释放、再次加载后的模型池数量。所有引用释放后模型池立即清空，活动模型存在时 `idleEntries` 仍为 `0`，不要求跨次加载保留模型。

无参数执行完整 C 测试，包含普通及流程模型、并发调用、结果释放、全部模型释放同步与旧实例释放检查；结果与期望一致时打印 `Test PASSED` 并返回 `0`，否则打印 `Test FAILED` 并返回 `1`。运行时通过 `DLCV_TEST_CORE_DLL` 指定参照运行库，使用对应版本的运行环境。原 `--dvst-temp-dir` 检查已删除，不再以解包目录或跨归档内容缓存作为预期结果。
