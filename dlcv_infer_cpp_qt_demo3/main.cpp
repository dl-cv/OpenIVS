#include <QApplication>
#include <QFont>

#include "../dlcv_infer_cpp_qt_demo/QtUiFont.h"
#include "MainWindow.h"
#include "dlcv_infer.h"

int main(int argc, char* argv[]) {
    QApplication app(argc, argv);
    app.setApplicationName("C++测试程序3");
    app.setOrganizationName("dlcv");
    dlcv_qt_font::installApplicationUiFont(app, 9);
    QObject::connect(&app, &QCoreApplication::aboutToQuit, []() {
        dlcv_infer::Utils::FreeAllModels();
    });

    MainWindow w;
    w.show();
    return app.exec();
}
