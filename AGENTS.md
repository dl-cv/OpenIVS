# OpenIVS Agent 规则

> 通用 Git、PR、工程与执行规范见 `~/.kimi-code/AGENTS.md`；本文只保留 OpenIVS 仓库规则与文档入口，详细接口、字段与测试程序明细按下方索引按需读取。

## 项目定位

- **技术栈**：C# .NET Framework 4.7.2 + C++17 + Qt + WPF（Windows 10+ x64）。
- **核心范围**：聚焦 API 封装层（`dlcv_infer_cpp` C/C++ 库、`DlcvCsharpApi` C# 库）及多语言测试程序；WPF 主框架构建在 API 层之上。
- **文档位置**：技术文档统一放在 `docs/`（总索引见 `docs/README.md`）；保留根目录 `README.md` 原有使用说明与 `README/` 图片，不替换为文档目录。

## 核心源码入口

| 模块 | 关键文件 |
| --- | --- |
| C++ API | `dlcv_infer_cpp/dlcv_infer.h`、`dlcv_infer.cpp`、`dlcv_sntl_admin.cpp`、`flow/FlowGraphModel.h`、`ImageInputUtils.h` |
| C API | `dlcv_infer_cpp/dlcv_infer_c_api.h`、`dlcv_infer_c_api.cpp` |
| C# API | `DlcvCsharpApi/Model.cs`、`Utils.cs`、`DllLoader.cs`、`DataTypes.cs`、`sntl_admin_csharp.cs`、`flow/FlowGraphModel.cs`、`flow/DvsModel.cs` |
| 测试程序 | `dlcv_infer_cpp_qt_demo/MainWindow.cpp`、`dlcv_infer_c_qt_demo/MainWindow.cpp`、`dlcv_infer_c_demo/main.cpp`、`DlcvDemo/MainWindow.cs`、`DlcvDemo/I18n.cs` |
| 压力与控制台测试 | `PressureTestRunner/PressureTestRunner.cs`、`Test/DlcvCSharpTest`、`Test/dlcv_infer_cpp_test`、`Test/dlcv_infer_c_test`、`Test/SentinelManager` |

## 构建与打包

- **日常单项目编译**：统一通过 `vs-build-1.0.0` 调用 `build_script/build.py`（支持 `.sln` / `.csproj` / `.vcxproj`，默认 `Debug`、`x64`、`Build`、`minimal`；`PackageReference` 工程自动 `/restore`，不手改 `obj/project.assets.json`）。禁止直接调用 `msbuild`、`dotnet`、`devenv` 等本地编译命令。
- **仓库级打包安装**：使用 `dlcv-build-install-1.0.0` 执行根目录编号脚本，不用 `vs-build-1.0.0` 替代：
  - C# 测试程序 wheel：`1_编译打包.bat` / `2_安装新版.bat`（版本在 `build_script/setup.py`，由 `build_script/sync_assembly_version.py` 同步程序集版本）。
  - C++ Qt 测试程序 wheel（`dlcvpro_infer_cpp`）：`1_编译打包(C++).bat` / `2_安装新版(C++).bat`（版本在 `build_script/setup_cpp.py`，产物在 `dist_cpp/`；分发构建启用 `DlcvUseSharedQt=true`，运行时共享 `C:\dlcv\bin` 的 Qt 6.10.2 与 ZXing）。
- **Sentinel 管理工具**（`Test/SentinelManager/`）：仅通过 Visual Studio 或 `build_script/build.py` 编译，无独立打包安装脚本。
- **构建脚本与配置归属**：Python 辅助脚本放 `build_script/`，根目录仅留编号 `.bat`；共用 `DlcvNativeRuntime.targets` 在 `build_script/`，专用 `.targets/.props` 放所属项目目录。

## 验证与测试红线

- **非交互验收**：无界面功能验证使用 `DlcvDemo`、`dlcv_infer_cpp_qt_demo`、`dlcv_infer_c_qt_demo` 的 `infer` 命令行模式；C# GUI 验证仅使用 `DlcvDemo` 的 `ui-test --interactive-dialogs false`（输出写入系统临时目录）；C++ Qt 窗口验证使用 `ui-test --model <模型> --image <图片> --output <临时JSON>`（设置仅写输出目录 INI、不锁频）。禁止桌面自动化、鼠标键盘模拟或以无参数 GUI 启动代替测试。
- **自动回归入口**：Qt Demo 用 `Test/run_qt_demo_regression.py`；桌面项目用 `Test/run_desktop_project_regression.py`；Sentinel 工具用 `Test/SentinelManagerTest`（不得连真实 ACC、写真实配置或控制真实服务）；控制台测试用 `Test/DlcvCSharpTest`、`Test/dlcv_infer_cpp_test`、`Test/dlcv_infer_c_test`。
- **C 接口隔离**：`dlcv_infer_c_qt_demo` 与 `dlcv_infer_c_demo` 仅包含 `dlcv_infer_cpp/dlcv_infer_c_api.h`，不得引入 `dlcv_infer.h` 或 C++ 封装类；C ABI 未提供流程判定读取接口，不将该项记为通过。
- **测试边界**：测试代码与 Mask 自测数据只放测试工程，生产头文件与生产 DLL 不增加测试导出。

## 关键架构与跨语言约束

- **模型类型与输入范围**：对外支持普通单模型（`.dvt` / `.dvo`）与流程模型（`.dvst` / `.dvso`）；`.dvsp` 在 C#/C++ 直接拒绝加载且不出现在模型选择框。接口只面向模型加速器实际产物（单一加密锁格式），不针对非产物混合格式扩口。
- **双 DLL 与共享索引**：首次普通模型按模型头 `dog_provider` 选定进程默认底层库（`dlcv_infer.dll` 或 `dlcv_infer_v.dll`）后不再切换，但后续每个普通模型仍逐个检查授权；两个 DLL 是独立进程模块，模型表不互通。共享 `model_index` 始终查询进程内已加载模块，唯一命中后绑定，底层共享接口固定为 5 个（`dlcv_register_dvs_model`、`dlcv_get_dvs_model`、`dlcv_get_index_type`、`dlcv_bind_index`、`dlcv_get_all_models`），不新增兼容接口；释放不重置编号计数器。
- **输入图像职责**：调用方负责 `BGR/BGRA → RGB` 颜色顺序转换；API 层仅按模型期望通道数（1 或 3）做最小补齐或压缩，并统一位深至 `CV_8U`。
- **结果扩展与内存**：均值与中值仅存于 `extra_info`，不在目标一级输出统计键，也不向公开结构新增专用统计成员；C 结构化结果内全部动态内存统一由 `dlcv_infer_cpp_free_model_result_c` 释放。
- **中文路径编码**：C++ 优先使用 `dlcv_infer::Model(const std::wstring&, ...)`；传 `std::string` 时必须为 GBK/本地 ANSI，不传 UTF-8。
- **多端同步修改**：修改结果字段、图像预处理（`dlcv_infer.cpp` / `Model.cs`）、模型格式、推理参数 JSON 或可视化规则（`ImageViewerWidget` / `ImageViewer`）时，同步核对 C++、C、C# 实现及 `docs/` 对应 API 文档。
- **关键运行依赖**：底层推理库 `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer.dll`（或 `dlcv_infer_v.dll`）；WPF 相机需海康 MVS（`MvCameraControl.Net.dll`）；Linux Sentinel 查询固定查 `/usr/local/dlcv/lib/libsntl_adminapi.so`。

## 按需查阅文档索引

修改或排查以下具体范围前，先读取对应文档，不在本文件重复展开细节：

| 任务场景 | 必读文档 |
| --- | --- |
| 改 C++ / C / C# API、共享 `model_index`、双 DLL 加载或内存释放 | `docs/C++ API文档.md`、`docs/C API文档.md`、`docs/C# API文档.md` |
| 改模型格式、输入规整、`ObjectResult`/`extra_info`、几何语义、`FlowGraphModel`/`DvsModel`、模块列表、模板匹配或计时 | `docs/模块、流程与模型推理标准文档.md` |
| 改工程依赖、`.targets`、打包脚本、跨桌面回归或 Sentinel 验证 | `docs/开发文档.md`、`docs/编译环境.md`、`docs/Sentinel管理工具.md` |
| 改 `DlcvDemo`（含 `ui-test` 参数）或 Demo2 / Demo3 | `docs/C#测试程序开发文档.md`、`docs/C#测试程序自动化入口.md`、`docs/C#测试程序2开发文档.md`、`docs/C#测试程序3开发文档.md` |
| 改 C++ / C Qt Demo、纯 C 控制台 Demo 或最小 Demo | `docs/C++测试程序开发文档.md`、`docs/C++测试程序2开发文档.md`、`docs/C++测试程序3开发文档.md`、`docs/C测试程序开发文档.md`、`docs/二进制最小Demo.md` |
| 改控制台测试、C#/C++ 混编共享或 Python ctypes 验证 | `docs/C#模型测试工程开发文档.md`、`docs/C#与C++混编测试开发文档.md`、`docs/C API Python测试文档.md` |
| 改读码模块、日志策略或 OpenIVS2 WPF 主框架 | `docs/读码模块.md`、`docs/日志专题文档.md`、`docs/OpenIVS2开发者指南.md` |
| 查找其余技术文档 | `docs/README.md` |
