#pragma once

#include <QColor>
#include <QCoreApplication>
#include <QDir>
#include <QFileInfo>
#include <QImage>
#include <QKeyEvent>
#include <QPainter>
#include <QString>
#include <iostream>
#include <opencv2/core.hpp>

// 在实际 Demo 的绘制控件中检查完整图掩码，避免对已带原图坐标的掩码再次偏移。
template<typename ObjectResult>
int RunQtMaskVisualizationSelfTest(const QString& outputPath, ObjectResult object) {
    const QFileInfo outputInfo(outputPath);
    if (outputPath.isEmpty() || !outputInfo.dir().exists()) {
        std::cerr << "mask test output directory does not exist\n";
        return 2;
    }

    cv::Mat image(80, 100, CV_8UC3, cv::Scalar(0, 0, 0));
    cv::Mat mask(80, 100, CV_8UC1, cv::Scalar(0));
    mask(cv::Rect(10, 15, 12, 8)).setTo(cv::Scalar(255));
    object.categoryId = 0;
    object.categoryName.clear();
    object.score = 0.99f;
    object.bbox = {10.0, 15.0, 12.0, 8.0};
    object.withBbox = true;
    object.withMask = true;
    object.mask = mask;
    object.withAngle = false;

    ImageViewerWidget viewer;
    viewer.resize(500, 400);
    viewer.setShowStatusText(false);
    viewer.setLabelDisplayMode(ImageViewerWidget::LabelTextMode::None);
    viewer.setImageAndResults(image, {object});
    viewer.ensurePolished();
    auto renderViewer = [&viewer]() {
        QImage frame(viewer.size(), QImage::Format_RGB32);
        frame.fill(Qt::black);
        QPainter framePainter(&frame);
        viewer.render(&framePainter);
        framePainter.end();
        return frame;
    };
    const QImage rendered = renderViewer();
    if (rendered.isNull() || !rendered.save(outputPath)) {
        std::cerr << "mask test could not save image\n";
        return 1;
    }
    const QColor expected(rendered.pixel(72, 92));
    const QColor doubleOffset(rendered.pixel(122, 167));
    if (expected.green() <= expected.red() || expected.green() <= expected.blue()) {
        std::cerr << "full-image mask was not drawn at original coordinates\n";
        return 3;
    }
    if (doubleOffset.green() != 0 || doubleOffset.red() != 0 || doubleOffset.blue() != 0) {
        std::cerr << "full-image mask received bbox offset\n";
        return 3;
    }

    const QColor borderShown(rendered.pixel(80, 74));
    if (!viewer.showBbox() || borderShown.red() <= 180 || borderShown.green() >= 80 || borderShown.blue() >= 80) {
        std::cerr << "default bbox top border was not drawn\n";
        return 3;
    }

    for (const auto modifier : {Qt::ControlModifier, Qt::AltModifier}) {
        QKeyEvent shortcut(QEvent::KeyPress, Qt::Key_B, modifier);
        QCoreApplication::sendEvent(&viewer, &shortcut);
        if (!viewer.showBbox()) {
            std::cerr << "modified B changed bbox visibility\n";
            return 3;
        }
    }
    QKeyEvent pressB(QEvent::KeyPress, Qt::Key_B, Qt::NoModifier);
    QCoreApplication::sendEvent(&viewer, &pressB);
    const QImage hiddenFrame = renderViewer();
    const QColor borderHidden(hiddenFrame.pixel(80, 74));
    const QColor maskWhileHidden(hiddenFrame.pixel(72, 92));
    if (viewer.showBbox() || borderHidden.red() != 0 || borderHidden.green() != 0 || borderHidden.blue() != 0) {
        std::cerr << "bbox border remained visible after pressing B\n";
        return 3;
    }
    if (maskWhileHidden.green() <= maskWhileHidden.red() || maskWhileHidden.green() <= maskWhileHidden.blue()) {
        std::cerr << "mask disappeared after hiding bbox with B\n";
        return 3;
    }

    QKeyEvent pressBAgain(QEvent::KeyPress, Qt::Key_B, Qt::ShiftModifier);
    QCoreApplication::sendEvent(&viewer, &pressBAgain);
    const QImage restoredFrame = renderViewer();
    const QColor borderRestored(restoredFrame.pixel(80, 74));
    if (!viewer.showBbox() || borderRestored.red() <= 180 || borderRestored.green() >= 80 || borderRestored.blue() >= 80) {
        std::cerr << "bbox border was not restored after pressing B again\n";
        return 3;
    }

    object.withAngle = true;
    object.angle = 1.57079633f;
    object.bbox = {60.0, 58.0, 24.0, 12.0};
    object.categoryName = "NG";
    viewer.setImageAndResults(image, {object});
    viewer.setInspectionStatus(false);
    viewer.setLabelDisplayMode(ImageViewerWidget::LabelTextMode::CategoryOnly);
    viewer.setLabelFontScale(0.5f);
    const QImage rotated = renderViewer();
    viewer.setShowBbox(false);
    const QImage hidden = renderViewer();
    const QRect label(175, 100, 250, 125);
    const QRect status(12, 12, 78, 50);
    if (rotated.pixelColor(270, 290).red() < 180 || hidden.pixelColor(270, 290) != QColor(Qt::black)
        || hidden.copy(label) != rotated.copy(label) || hidden.copy(status) != rotated.copy(status)
        || hidden.pixelColor(15, 15) == QColor(Qt::black)) {
        std::cerr << "rotated box, label or status mismatch\n";
        return 3;
    }
    QKeyEvent pressC(QEvent::KeyPress, Qt::Key_C, Qt::NoModifier);
    QCoreApplication::sendEvent(&viewer, &pressC);
    if (viewer.showBbox() || renderViewer().copy(label) == hidden.copy(label)) {
        std::cerr << "C did not hide the remaining label independently\n";
        return 3;
    }
    QKeyEvent pressV(QEvent::KeyPress, Qt::Key_V, Qt::NoModifier);
    QCoreApplication::sendEvent(&viewer, &pressV);
    if (renderViewer().pixelColor(72, 92) != QColor(Qt::black)) {
        std::cerr << "V failed to hide the mask\n";
        return 3;
    }
    QCoreApplication::sendEvent(&viewer, &pressV);
    if (viewer.showBbox() || renderViewer().pixelColor(72, 92) != expected) {
        std::cerr << "V failed to restore the mask with the box still hidden\n";
        return 3;
    }

    std::cout << "mask visualization selftest passed\n";
    return 0;
}
