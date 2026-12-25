# OpenIVS 工作规则

保留根目录 `README.md` 与 `README/` 图片。技术文档放在 `docs/`，查接口或示例先看[文档目录](docs/README.md)。

## 构建与验证

- 单个工程、解决方案和 Sentinel 管理工具只用 `build_script/build.py`，不直接调用编译器或手改 `obj/project.assets.json`。打包、安装按[开发文档](docs/开发文档.md)用 `dlcv-build-install-1-0-0` 执行编号脚本。C# 与 C++ Qt 分包、各自维护版本，Qt 分发用共享运行库。打包单个 C++ Qt 示例（`dlcv_infer_cpp_qt_demo*`）便携压缩包时，命名为 `<工程名>_YYYYMMDD.zip`，顶层目录与主程序保留原工程名，仅收入 `<工程名>.exe`、`dlcv_infer_cpp.dll`、`Qt6Core.dll`、`Qt6Gui.dll`、`Qt6Widgets.dll`、`platforms/qwindows.dll`、`styles/qmodernwindowsstyle.dll` 共 7 个文件，不打包 `opencv_world*.dll`、`ZXing.dll`、`hasp_26146.ini` 与 `.pdb`（复用环境共享运行库）。
- 无界面推理用 C#、C++ Qt 或 C Qt 示例的 `infer`。测界面时 C# 用 `ui-test --interactive-dialogs false`，C++ Qt 用 `ui-test --model <模型> --image <图片> --output <临时JSON>`。
- Qt、桌面工程和已安装包分别用 `Test/` 下的 `run_qt_demo_regression.py`、`run_desktop_project_regression.py` 和 `run_release_checks.py`。测 [Sentinel 管理工具](docs/Sentinel管理工具.md)时隔离真实 ACC、配置和服务。
- C 示例只引用 `dlcv_infer_c_api.h`，不依赖 C++ 头文件或假设 C 接口可读取流程判定。测试与 Mask 自测数据留在测试工程，生产头文件和 DLL 不增加测试导出。

## 跨语言接口

- 改结果、预处理、参数 JSON 或绘制时同步核对 C++、C、C# 和文档。模型格式与通道处理遵循[推理标准](docs/模块、流程与模型推理标准文档.md)第 2 节。C# 和 C++ 均拒绝加载和选择 `.dvsp`，不为混合格式扩展接口。
- 首个普通模型按 `dog_provider` 选定默认 DLL，后续逐个检查授权，不切换 DLL。两库模型表独立。共享索引的五个接口见[索引测试](Test/test_csharp_shared_index_source.py)，释放后不重置计数器。Linux 的 Sentinel 查询固定使用 `dlcv_infer_cpp/dlcv_sntl_admin.h` 指定的库。
- 调用方将 BGR 或 BGRA 转为 RGB。接口仅规整至所需的单通道或三通道及 `CV_8U`。均值、中值只写入 `extra_info`。C 结构化结果用 `dlcv_infer_cpp_free_model_result_c` 释放。C++ 路径优先用 `std::wstring`，`std::string` 用 GBK 或本地 ANSI。
- 新增或调整流程模块按推理标准第 9 节分组，复用图像派生、单通道匹配和跨分支查找。原图索引只读，不手写索引或变换匹配。
