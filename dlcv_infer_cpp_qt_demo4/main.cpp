#include "MainWindow.h"
#include "../dlcv_infer_cpp_qt_demo/QtTextEncoding.h"
#include "../dlcv_infer_cpp_qt_demo/QtUiFont.h"
#include "../dlcv_infer_cpp_qt_demo2/CudaMemoryInfo.h"

#include <chrono>
#include <iomanip>
#include <iostream>

#include <QApplication>
#include <QFileInfo>

namespace {

void printUsage() {
    std::cout << "用法:\n"
#ifdef _WIN32
              << "  C++测试程序4.exe --load-two-models <元件检测模型> <元件识别模型>\n\n"
#else
              << "  dlcv_infer_cpp_qt_demo4 --load-two-models <元件检测模型> <元件识别模型>\n\n"
#endif
              << "按顺序加载两个模型，输出各自耗时和总耗时，不执行推理。\n";
}

dlcv_infer::Model loadOneModel(const char* name, const QString& modelPath) {
    std::cout << "开始加载" << name << ": " << modelPath.toUtf8().constData() << std::endl;
    const auto start = std::chrono::steady_clock::now();
    dlcv_infer::Model model(modelPath.toStdWString(), 0);
    const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
    std::cout << name << "加载完成，耗时 " << seconds << " 秒" << std::endl;
    return model;
}

int runCommandLine(const QStringList& args) {
    if (args.size() == 2 && (args[1] == "--help" || args[1] == "-h" || args[1] == "/?")) {
        printUsage();
        return 0;
    }
    if (args.size() != 4 || args[1] != "--load-two-models") {
        std::cerr << "命令行参数错误。\n";
        printUsage();
        return 1;
    }
    if (!QFileInfo(args[2]).isFile()) {
        std::cerr << "元件检测模型文件不存在: " << args[2].toUtf8().constData() << std::endl;
        return 1;
    }
    if (!QFileInfo(args[3]).isFile()) {
        std::cerr << "元件识别模型文件不存在: " << args[3].toUtf8().constData() << std::endl;
        return 1;
    }

    try {
        std::cout << std::fixed << std::setprecision(2);
        const auto start = std::chrono::steady_clock::now();
        auto detectModel = loadOneModel("元件检测模型", args[2]);
        auto recognizeModel = loadOneModel("元件识别模型", args[3]);
        const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
        std::cout << "两个模型加载完成，总耗时 " << seconds << " 秒" << std::endl;
        std::cout << cuda_memory::describe(0).toUtf8().constData() << std::endl;
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "加载失败: " << dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()).toUtf8().constData()
                  << std::endl;
        return 2;
    }
}

}  // namespace

int main(int argc, char* argv[]) {
#ifdef _WIN32
    SetConsoleOutputCP(CP_UTF8);
#endif
    if (argc > 1) {
        // Qt 在 Windows 上读取宽字符命令行，中文路径传给模型时仍用宽字符。
        QCoreApplication app(argc, argv);
        return runCommandLine(app.arguments());
    }

    QApplication app(argc, argv);
    app.setApplicationName("C++测试程序4");
    app.setOrganizationName("dlcv");
    dlcv_qt_font::installApplicationUiFont(app, 9);
    MainWindow window;
    window.show();
    return app.exec();
}
