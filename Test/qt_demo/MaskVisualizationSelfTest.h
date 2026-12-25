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
    QImage rendered(viewer.size(), QImage::Format_RGB32);
    rendered.fill(Qt::black);
    QPainter painter(&rendered);
    viewer.render(&painter);
    painter.end();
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

    auto renderFrame = [&viewer]() {
        QImage frame(viewer.size(), QImage::Format_RGB32);
        frame.fill(Qt::black);
        QPainter p(&frame);
        viewer.render(&p);
        return frame;
    };
    struct Step { Qt::KeyboardModifiers mod; bool expected; };
    const Step steps[] = {{Qt::NoModifier, true}, {Qt::NoModifier, false}, {Qt::ControlModifier, false}, {Qt::NoModifier, true}};
    for (size_t i = 0; i < sizeof(steps) / sizeof(steps[0]); ++i) {
        if (i > 0) {
            QKeyEvent press(QEvent::KeyPress, Qt::Key_B, steps[i].mod);
            QCoreApplication::sendEvent(&viewer, &press);
        }
        const QImage frame = i == 0 ? rendered : renderFrame();
        const QColor border(frame.pixel(80, 74));
        const QColor maskPx(frame.pixel(72, 92));
        const bool isRed = border.red() > 180 && border.green() < 80 && border.blue() < 80;
        if (viewer.showBbox() != steps[i].expected || isRed != steps[i].expected) {
            std::cerr << "bbox toggle state mismatch at step " << i << "\n";
            return 3;
        }
        if (maskPx.green() <= maskPx.red() || maskPx.green() <= maskPx.blue()) {
            std::cerr << "mask disappeared while toggling bbox\n";
            return 3;
        }
    }

    // 超大图像（理想缩放 < 0.05）应能缩小贴边并严格居中，不能被最小缩放硬下限截断或偏移。
    cv::Mat largeImage(8000, 5000, CV_8UC1, cv::Scalar(0));
    constexpr int border = 80;
    largeImage.rowRange(0, border).setTo(cv::Scalar(255));
    largeImage.rowRange(largeImage.rows - border, largeImage.rows).setTo(cv::Scalar(255));
    largeImage.colRange(0, border).setTo(cv::Scalar(255));
    largeImage.colRange(largeImage.cols - border, largeImage.cols).setTo(cv::Scalar(255));
    viewer.resize(400, 300);
    viewer.clearResults();
    viewer.setImage(largeImage);
    const float expectedMinScale = (300.0f * 0.1f) / 8000.0f;
    if (std::abs(viewer.minScale() - expectedMinScale) >= 1e-5f) {
        std::cerr << "large image minScale mismatch: expected=" << expectedMinScale
                  << " actual=" << viewer.minScale() << "\n";
        return 4;
    }
    const QImage largeFrame = renderFrame();
    auto isBright = [](const QColor& c) { return c.red() > 200 && c.green() > 200 && c.blue() > 200; };
    auto isBg = [](const QColor& c) { return c.red() < 40 && c.green() < 40 && c.blue() < 40; };
    if (!isBright(largeFrame.pixelColor(200, 1)) ||
        !isBright(largeFrame.pixelColor(200, 298)) ||
        !isBright(largeFrame.pixelColor(107, 150)) ||
        !isBright(largeFrame.pixelColor(292, 150))) {
        std::cerr << "large image borders are not fitted inside panel\n";
        return 4;
    }
    if (!isBg(largeFrame.pixelColor(50, 150)) || !isBg(largeFrame.pixelColor(350, 150))) {
        std::cerr << "large image overflowed into panel background\n";
        return 4;
    }
    int leftEdge = -1;
    int rightEdge = -1;
    for (int x = 0; x < largeFrame.width(); ++x) {
        if (isBright(largeFrame.pixelColor(x, 150))) {
            if (leftEdge < 0) leftEdge = x;
            rightEdge = x;
        }
    }
    if (leftEdge < 0 || rightEdge < 0 || std::abs(leftEdge - (largeFrame.width() - 1 - rightEdge)) > 2) {
        std::cerr << "large image is not horizontally centered: left=" << leftEdge
                  << " right=" << rightEdge << "\n";
        return 4;
    }

    std::cout << "mask visualization selftest passed\n";
    return 0;
}
