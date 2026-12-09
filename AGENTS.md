# OpenIVS Agent 规则

> 通用 Git、PR、工程与执行规范遵循全局 `AGENTS.md`；本文件仅保留 OpenIVS 仓库特有构建、隔离与跨语言架构约束（接口明细见 `docs/README.md`）。

## 项目范围与构建

- **技术栈**：C# .NET Framework 4.7.2 + C++17 + Qt + WPF（Windows 10+ x64）；保留根目录 `README.md` 与 `README/` 图片，技术文档放 `docs/`。
- **日常单项目编译**：统一通过 `vs-build-1.0.0` 调用 `build_script/build.py`（默认 `Debug`、`x64`、`Build`、`minimal`；自动 `/restore`，不手改 `obj/project.assets.json`），禁止直接调用 `msbuild`、`dotnet`、`devenv`。
- **仓库级打包安装**：通过 `dlcv-build-install-1.0.0` 执行根目录编号脚本：C# wheel 用 `1_编译打包.bat` / `2_安装新版.bat`（版本在 `build_script/setup.py`）；C++ Qt wheel 用 `1_编译打包(C++).bat` / `2_安装新版(C++).bat`（版本在 `build_script/setup_cpp.py`，产物在 `dist_cpp/`，分发启用 `DlcvUseSharedQt=true` 共享 `C:\dlcv\bin`）。`Test/SentinelManager/` 仅用 `build.py` 编译。

## 验证与接口隔离

- **非交互验收**：无界面验证用 `DlcvDemo`、`dlcv_infer_cpp_qt_demo`、`dlcv_infer_c_qt_demo` 的 `infer` 模式；C# GUI 用 `DlcvDemo` 的 `ui-test --interactive-dialogs false`；C++ Qt 用 `ui-test --model <模型> --image <图片> --output <临时JSON>`。
- **自动回归**：Qt Demo 用 `Test/run_qt_demo_regression.py`；桌面工程用 `Test/run_desktop_project_regression.py`；`Test/SentinelManagerTest` 禁止连接真实 ACC、写真实配置或控制真实服务。
- **C 接口隔离**：`dlcv_infer_c_qt_demo` 与 `dlcv_infer_c_demo` 仅包含 `dlcv_infer_cpp/dlcv_infer_c_api.h`，不引入 `dlcv_infer.h`；C ABI 未提供流程判定读取接口。
- **测试边界**：测试与 Mask 自测数据只放测试工程，生产头文件与 DLL 不增加测试导出。

## 跨语言核心约束

- **模型范围**：支持普通模型（`.dvt`/`.dvo`）与流程模型（`.dvst`/`.dvso`）；`.dvsp` 在 C#/C++ 直接拒绝加载且不进模型选择框，不针对混合非产物格式扩口。
- **双 DLL 与共享索引**：首次普通模型按 `dog_provider` 选定默认库（`dlcv_infer.dll` 或 `dlcv_infer_v.dll`）后不切换，后续模型仍逐个查授权；两 DLL 模型表不互通。共享 `model_index` 固定 5 个接口（`dlcv_register_dvs_model`、`dlcv_get_dvs_model`、`dlcv_get_index_type`、`dlcv_bind_index`、`dlcv_get_all_models`），释放不重置计数器。
- **图像与结果**：调用方负责 `BGR/BGRA → RGB`；API 层只按期望通道（1/3）做最小规整与 `CV_8U` 位深统一；均值与中值仅存于 `extra_info`；C 动态内存由 `dlcv_infer_cpp_free_model_result_c` 释放；C++ 优先用 `std::wstring` 路径，`std::string` 须为 GBK/本地 ANSI。
- **多端同步**：修改结果字段、预处理（`dlcv_infer.cpp` / `Model.cs`）、参数 JSON 或可视化规则时同步核对 C++、C、C# 及 `docs/` 文档。底层推理库位于 `C:\dlcv\Lib\site-packages\dlcvpro_infer\dlcv_infer.dll`（或 `dlcv_infer_v.dll`）；Linux Sentinel 查询固定查 `/usr/local/dlcv/lib/libsntl_adminapi.so`。
- **流程索引与模块分组**：新增或改造流程模块须遵循 [模块、流程与模型推理标准文档](docs/模块、流程与模型推理标准文档.md) 第 9 节，统一通过 `DeriveCrop` / `DeriveTransform`、`ProcessItems`（`FlowItem`）与 `FlowResultLookup` / `LookupResults` 关联图像与结果，保持 `OriginalIndex`/`origin_index` 只读，禁止复制手写手工索引或 `transform` 匹配逻辑，并按职责放入对应分组或独立模块文件。
