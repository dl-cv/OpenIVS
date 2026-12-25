#include <chrono>
#include <exception>
#include <iomanip>
#include <iostream>
#include <memory>
#include <string>

#include <QApplication>
#include <QFileInfo>
#include <QFont>
#include <QString>
#include <QStringList>

#include "../dlcv_infer_cpp_qt_demo/QtTextEncoding.h"
#include "../dlcv_infer_cpp_qt_demo/QtUiFont.h"

#ifdef _WIN32
#include <windows.h>
#include <shellapi.h>
#pragma comment(lib, "shell32.lib")
#endif

#include "CudaMemoryInfo.h"
#include "MainWindow.h"
#include "dlcv_infer.h"
#include "../Test/qt_demo/ModelDialogTest.h"

namespace {

void initializeCommandLineOutput() {
#ifdef _WIN32
    SetConsoleOutputCP(65001);
    SetConsoleCP(65001);
#endif
}

void printUsage() {
#ifdef DLCV_DEMO2_TWO_MODEL
    std::cout << "用法:\n";
    std::cout << "  C++测试程序4.exe --load-two-models <元件检测模型> <元件识别模型>\n\n";
    std::cout << "说明:\n";
    std::cout << "  两个模型按参数顺序串行加载，不加载预热模型，也不执行额外推理。\n";
    std::cout << "  加载过程中实时输出每个模型的耗时，完成后输出总耗时。\n";
#else
    std::cout << "用法:\n";
    std::cout << "  C++测试程序2.exe --load-three-models <元件提取模型> <元件检测模型> <IC检测模型>\n\n";
    std::cout << "说明:\n";
    std::cout << "  三个模型按参数顺序串行加载，不加载预热模型，也不执行额外推理。\n";
    std::cout << "  加载过程中实时输出每个模型的耗时，完成后输出总耗时。\n";
#endif
}

bool isHelpArgument(const std::string& argument) {
    return argument == "--help" || argument == "-h" || argument == "/?";
}

QStringList collectCommandLineArgs(int argc, char* argv[]) {
    QStringList result;
#ifdef _WIN32
    int wideArgc = 0;
    LPWSTR* wideArgv = CommandLineToArgvW(GetCommandLineW(), &wideArgc);
    if (wideArgv != nullptr && wideArgc > 0) {
        result.reserve(wideArgc);
        for (int i = 0; i < wideArgc; ++i) {
            result.append(QString::fromWCharArray(wideArgv[i]));
        }
        LocalFree(wideArgv);
        return result;
    }
    if (wideArgv != nullptr) {
        LocalFree(wideArgv);
    }
#endif
    result.reserve(argc);
    for (int i = 0; i < argc; ++i) {
        result.append(QString::fromLocal8Bit(argv[i]));
    }
    return result;
}

void loadOneModel(
    const char* displayName,
    const QString& modelPath,
    std::unique_ptr<dlcv_infer::Model>& model,
    double& elapsedSeconds) {
    std::cout << "开始加载" << displayName << ": " << modelPath.toUtf8().constData() << std::endl;
    const auto start = std::chrono::steady_clock::now();
    model = std::make_unique<dlcv_infer::Model>(modelPath.toStdWString(), 0);
    const auto end = std::chrono::steady_clock::now();
    elapsedSeconds = std::chrono::duration<double>(end - start).count();
    std::cout << displayName << "加载完成，耗时 " << std::fixed << std::setprecision(2) << elapsedSeconds << " 秒"
              << std::endl;
}

int runCommandLine(const QStringList& args) {
    initializeCommandLineOutput();

    if (args.size() == 2 && isHelpArgument(args[1].toUtf8().toStdString())) {
        printUsage();
        return 0;
    }

#ifdef DLCV_DEMO2_TWO_MODEL
    if (args.size() != 4 || args[1] != QStringLiteral("--load-two-models")) {
        std::cerr << "命令行参数错误。\n";
        printUsage();
        return 1;
    }

    const QString detectPath = args[2];
    const QString recognizePath = args[3];

    if (!QFileInfo::exists(detectPath)) {
        std::cerr << "元件检测模型文件不存在: " << detectPath.toUtf8().constData() << std::endl;
        return 1;
    }
    if (!QFileInfo::exists(recognizePath)) {
        std::cerr << "元件识别模型文件不存在: " << recognizePath.toUtf8().constData() << std::endl;
        return 1;
    }

    try {
        std::unique_ptr<dlcv_infer::Model> detectModel;
        std::unique_ptr<dlcv_infer::Model> recognizeModel;
        double detectSeconds = 0.0;
        double recognizeSeconds = 0.0;
        loadOneModel("元件检测模型", detectPath, detectModel, detectSeconds);
        loadOneModel("元件识别模型", recognizePath, recognizeModel, recognizeSeconds);
        const double totalSeconds = detectSeconds + recognizeSeconds;
        std::cout << "两个模型加载完成，总耗时 " << std::fixed << std::setprecision(2) << totalSeconds << " 秒"
                  << std::endl;
        std::cout << cuda_memory::describe(0).toUtf8().constData() << std::endl;
        (void)detectModel;
        (void)recognizeModel;
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "加载失败: " << dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()).toUtf8().constData()
                  << std::endl;
        return 2;
    }
#else
    if (args.size() != 5 || args[1] != QStringLiteral("--load-three-models")) {
        std::cerr << "命令行参数错误。\n";
        printUsage();
        return 1;
    }

    const QString extractPath = args[2];
    const QString componentPath = args[3];
    const QString icPath = args[4];

    if (!QFileInfo::exists(extractPath)) {
        std::cerr << "元件提取模型文件不存在: " << extractPath.toUtf8().constData() << std::endl;
        return 1;
    }
    if (!QFileInfo::exists(componentPath)) {
        std::cerr << "元件检测模型文件不存在: " << componentPath.toUtf8().constData() << std::endl;
        return 1;
    }
    if (!QFileInfo::exists(icPath)) {
        std::cerr << "IC检测模型文件不存在: " << icPath.toUtf8().constData() << std::endl;
        return 1;
    }

    try {
        std::unique_ptr<dlcv_infer::Model> extractModel;
        std::unique_ptr<dlcv_infer::Model> componentModel;
        std::unique_ptr<dlcv_infer::Model> icModel;
        double extractSeconds = 0.0;
        double componentSeconds = 0.0;
        double icSeconds = 0.0;
        loadOneModel("元件提取模型", extractPath, extractModel, extractSeconds);
        loadOneModel("元件检测模型", componentPath, componentModel, componentSeconds);
        loadOneModel("IC检测模型", icPath, icModel, icSeconds);
        const double totalSeconds = extractSeconds + componentSeconds + icSeconds;
        std::cout << "三个模型加载完成，总耗时 " << std::fixed << std::setprecision(2) << totalSeconds << " 秒"
                  << std::endl;
        std::cout << cuda_memory::describe(0).toUtf8().constData() << std::endl;
        (void)extractModel;
        (void)componentModel;
        (void)icModel;
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "加载失败: " << dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()).toUtf8().constData()
                  << std::endl;
        return 2;
    }
#endif
}

}  // namespace

int main(int argc, char* argv[]) {
    initializeCommandLineOutput();
    const QStringList args = collectCommandLineArgs(argc, argv);
    const bool modelDialogTest = args.size() == 4 && args[1] == QStringLiteral("--model-dialog-test");
    if (args.size() > 1 && !modelDialogTest) {
        return runCommandLine(args);
    }

    QApplication app(argc, argv);
    app.setApplicationName(MainWindow::Demo2Config::defaultConfig().windowTitle);
    app.setOrganizationName("dlcv");
    dlcv_qt_font::installApplicationUiFont(app, 9);
    const QStringList appArgs = app.arguments();
    if (modelDialogTest && appArgs.size() == 4)
        model_dialog_test::prepare(appArgs[2]);
    QObject::connect(&app, &QCoreApplication::aboutToQuit, []() {
        dlcv_infer::Utils::FreeAllModels();
    });

    MainWindow w;
    w.show();
    if (modelDialogTest && appArgs.size() == 4)
        model_dialog_test::open(w, appArgs[3]);
    return app.exec();
}
