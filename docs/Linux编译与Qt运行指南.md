# Linux 编译与 Qt 运行指南

本文说明在 Linux（含 WSL2 Ubuntu）环境下通过 CMake 编译 `libdlcv_infer_cpp.so` 与 C++ Qt 示例程序（`dlcv_infer_cpp_qt_demo4`、`dlcv_infer_cpp_qt_demo`）的依赖、构建命令、运行配置与常见问题。

## 1. 环境与依赖

| 依赖 | 最低要求 / 说明 | 获取方式 |
| --- | --- | --- |
| C++ 编译器 | GCC 9+ 或 Clang（支持 C++17） | `sudo apt install build-essential` |
| CMake 与构建器 | CMake >= 3.16，推荐 Ninja 或 Make | `sudo apt install cmake ninja-build`（或使用 Conda 环境内的 `cmake` / `ninja`） |
| OpenCV 4.x | 需要 `core`、`imgproc`、`imgcodecs` 组件 | 推荐与 `dlcvpro_infer` Linux 运行库使用的 OpenCV 主版本一致（例如 OpenCV 4.10.0），编译时通过 `-DOpenCV_DIR` 指定；无推理库联调需求时也可用系统 `libopencv-dev` |
| JSON 头文件 | `json/json.hpp` 或 `nlohmann/json.hpp` | 优先使用 `dlcvpro_infer` 包内 `include` 目录（`-DDLCVPRO_INFER_INCLUDE` 或 `-DDLCV_ROOT`）；也可安装 `sudo apt install nlohmann-json3-dev` |
| Qt Widgets（可选） | 兼容 Qt 5（如 Ubuntu 20.04 `qtbase5-dev` 5.12）与 Qt 6（`qt6-base-dev`） | `sudo apt install qtbase5-dev`；仅编译动态库时可传 `-DOPENIVS_BUILD_QT_DEMOS=OFF` |
| 中文字体（Qt 界面） | 避免中文控件显示为方框 | 程序自动查找 `DLCV_FONT_DIR`、程序目录、`/root/dlcv/bin`、`/usr/share/fonts/truetype/harmonyos-sans-sc` 下的 `HarmonyOS_Sans_SC_Regular.ttf` / `Bold.ttf`；也可安装 `fonts-noto-cjk` 或 `fonts-wqy-zenhei` |
| 底层推理库（运行时） | `libdlcv_infer_s.so`（Sentinel）或 `libdlcv_infer_v.so`（Virbox） | 由 `dlcvpro_infer` Linux 运行环境提供，连同 CUDA / TensorRT / PyTorch / OpenCV 运行库一起部署 |

## 2. CMake 编译步骤

根目录提供跨平台 `CMakeLists.txt`，默认开启 `dlcv_infer_cpp`、`dlcv_infer_cpp_qt_demo4` 与 `dlcv_infer_cpp_qt_demo`。

### 2.1 编译动态库与 Qt 示例

在仓库根目录执行（请按实际路径替换 `OpenCV_DIR` 与 `DLCV_ROOT`）：

```bash
cmake -S . -B build-linux -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DOpenCV_DIR=/path/to/OpenCV-4.10.0/lib/cmake/opencv4 \
  -DDLCV_ROOT=/root/dlcv

cmake --build build-linux -j "$(nproc)"
```

常用 CMake 选项：

| 选项 | 默认值 | 说明 |
| --- | --- | --- |
| `DLCV_ROOT` | 自动探测 `$ENV{DLCV_ROOT}`、`/root/dlcv`、`/usr/local/dlcv` | 用于自动查找 `dlcvpro_infer/include` |
| `DLCVPRO_INFER_INCLUDE` | 自动探测 | 显式指定包含 `json/json.hpp` 或 `nlohmann/json.hpp` 的目录 |
| `OPENIVS_BUILD_QT_DEMOS` | `ON` | 是否编译 Qt 示例程序；无 Qt 环境设为 `OFF` |
| `OPENIVS_BUILD_QT_DEMO4` | `ON` | 是否编译 `dlcv_infer_cpp_qt_demo4` |
| `OPENIVS_BUILD_QT_DEMO` | `ON` | 是否编译 `dlcv_infer_cpp_qt_demo` |

### 2.2 仅编译推理动态库（不依赖 Qt）

```bash
cmake -S . -B build-linux -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DOPENIVS_BUILD_QT_DEMOS=OFF \
  -DOpenCV_DIR=/path/to/OpenCV-4.10.0/lib/cmake/opencv4

cmake --build build-linux --target dlcv_infer_cpp -j "$(nproc)"
```

### 2.3 构建产物

构建完成后，所有运行产物输出到 `build-linux/bin/`：

- `build-linux/bin/libdlcv_infer_cpp.so`：C++ / C 推理接口与流程引擎动态库
- `build-linux/bin/dlcv_infer_cpp_qt_demo4`：C++ 测试程序 4（元件检测 + 元件识别两模型串联界面）
- `build-linux/bin/dlcv_infer_cpp_qt_demo`：C++ 测试程序（通用模型加载、推理、压测与可视化界面）

可执行文件已配置 `$ORIGIN` `RPATH`，位于同一目录时无需手动拷贝 `libdlcv_infer_cpp.so` 到系统库目录。可用 `ldd` 检查依赖是否全部解析：

```bash
ldd build-linux/bin/dlcv_infer_cpp_qt_demo4
```

## 3. 运行时配置与启动

### 3.1 桌面环境或 WSLg 启动图形界面

```bash
export DLCV_FONT_DIR=/root/dlcv/bin
# 若自定义了 OpenCV 路径或处于 WSL2 环境，确保运行库与 NVML 路径可见
export LD_LIBRARY_PATH=/usr/lib/wsl/lib:${LD_LIBRARY_PATH}

./build-linux/bin/dlcv_infer_cpp_qt_demo4
```

启动后可点击 **获取模型信息** 验证 NVML 显存状态与当前模型加载情况。

### 3.2 命令行模式

`dlcv_infer_cpp_qt_demo4` 支持无界面两模型加载耗时测试：

```bash
./build-linux/bin/dlcv_infer_cpp_qt_demo4 --help
./build-linux/bin/dlcv_infer_cpp_qt_demo4 --load-two-models <元件检测模型> <元件识别模型>
```

`dlcv_infer_cpp_qt_demo` 支持 `infer`、`render`、`ui-test` 命令行子命令：

```bash
./build-linux/bin/dlcv_infer_cpp_qt_demo --help
```

### 3.3 无显示器环境（Xvfb）启动与截图验证

在纯终端服务器、SSH 会话或自动化测试环境中，可使用虚拟 X11 显示服务器 `Xvfb` 启动真实 Qt 窗口并截屏：

```bash
sudo apt install -y --no-install-recommends xvfb scrot xdotool

Xvfb :99 -screen 0 1240x960x24 -ac +extension GLX +render -noreset &
XVFB_PID=$!

DISPLAY=:99 QT_QPA_PLATFORM=xcb DLCV_FONT_DIR=/root/dlcv/bin \
  LD_LIBRARY_PATH=/usr/lib/wsl/lib:${LD_LIBRARY_PATH} \
  ./build-linux/bin/dlcv_infer_cpp_qt_demo4 &
APP_PID=$!

sleep 2
DISPLAY=:99 scrot demo4_linux.png

kill $APP_PID $XVFB_PID
```

## 4. 常见问题与注意事项

1. **OpenCV 版本一致性**：`dlcvpro_infer` Linux 运行库通常绑定特定 OpenCV 版本（如 4.10.0）。若系统同时安装了 Ubuntu 仓库的 `libopencv-dev`（如 4.2.0），编译时务必通过 `-DOpenCV_DIR` 指定与运行库一致的 OpenCV 版本，避免进程内同时加载两个 ABI 不兼容的 `libopencv_core.so`。
2. **加密狗与授权限制**：
   - 未接入有效 Sentinel / Virbox 加密狗或未部署授权服务时，Qt 界面可正常启动、浏览文件并查询 CUDA 显存，但加载真实模型与执行推理会被底层授权检查拦截或阻塞。
   - 在 WSL2 环境中，USB 加密狗默认挂载于 Windows 侧，如需在 Linux 侧运行真实模型推理，需按需将设备透传至 WSL2 或配置可用的网络授权服务；切勿在 Windows 侧任务运行期间强制卸载加密狗。
3. **底层推理库查找顺序**：`libdlcv_infer_cpp.so` 在运行期按以下顺序通过 `dlopen` 加载 `libdlcv_infer_s.so` / `libdlcv_infer_v.so`：
   - 与 `libdlcv_infer_cpp.so` 同级目录
   - 当前工作目录
   - `/root/dlcv/lib/python3.11/site-packages/dlcvpro_infer/`
   - `/root/miniconda3/lib/python3.11/site-packages/dlcvpro_infer/`
   - 系统动态库路径（`LD_LIBRARY_PATH` 等）
4. **Sentinel 管理库**：Linux 下加密狗查询接口动态加载 `libsntl_adminapi.so`（回退路径 `/usr/local/dlcv/lib/libsntl_adminapi.so`）；未安装该库时查询返回空列表，不影响界面启动。
5. **CUDA 显存显示**：`dlcv_infer_cpp_qt_demo4` 在 Linux 下通过 `dlopen("libnvidia-ml.so.1")` 读取显存信息；在无 NVIDIA 驱动环境中自动降级显示 `CUDA 显存: 不可用`。
6. **读码流程节点**：`BarcodeReaderModule` 仅在运行读码节点时动态加载 `libZXing.so.4`，编译期不要求预装 ZXing。
