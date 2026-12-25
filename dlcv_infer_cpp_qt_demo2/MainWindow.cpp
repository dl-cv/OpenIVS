#include "MainWindow.h"

#include "CudaMemoryInfo.h"
#include "ParallelInference.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <exception>
#include <map>
#include <mutex>
#include <utility>

#include <QCloseEvent>
#include <QCoreApplication>
#include <QDialog>
#include <QFile>
#include <QFileDialog>
#include <QFileInfo>
#include <QGridLayout>
#include <QGuiApplication>
#include <QHBoxLayout>
#include <QLabel>
#include <QLineEdit>
#include <QMessageBox>
#include <QMetaObject>
#include <QPlainTextEdit>
#include <QProgressBar>
#include <QPushButton>
#include <QRegularExpression>
#include <QScreen>
#include <QSpinBox>
#include <QSplitter>
#include <QVBoxLayout>

#include <opencv2/imgcodecs.hpp>
#include <opencv2/imgproc.hpp>

#include "../dlcv_infer_cpp_qt_demo/ImageViewerWidget.h"
#include "../dlcv_infer_cpp_qt_demo/QtTextEncoding.h"

namespace {
using json = nlohmann::json;

using demo2::RunModelTasks;
using demo2::buildRightAngleAffine;
using demo2::clampRectToImage;
using demo2::composeAffine;
using demo2::computeCropExpand;
using demo2::computeRemainingRightAngle;
using demo2::expandRect2d;
using demo2::getAabbFromObject;
using demo2::invertAffine2x3;
using demo2::normalizeRightAngle;
using demo2::rotateRoiByRightAngle;
using demo2::tryBuildRotatedCrop;
using demo2::tryMapObjectToFull;

void applyDialogInitialPath(QFileDialog& dialog, const QString& path) {
    if (path.isEmpty()) {
        return;
    }
    QFileInfo fileInfo(path);
    dialog.setDirectory(fileInfo.absolutePath());
    dialog.selectFile(fileInfo.fileName());
}

cv::Mat prepareImageForInference(const cv::Mat& decodedImage) {
    if (decodedImage.empty()) {
        return {};
    }
    if (decodedImage.channels() == 3) {
        cv::Mat rgb;
        cv::cvtColor(decodedImage, rgb, cv::COLOR_BGR2RGB);
        return rgb;
    }
    if (decodedImage.channels() == 4) {
        cv::Mat rgb;
        cv::cvtColor(decodedImage, rgb, cv::COLOR_BGRA2RGB);
        return rgb;
    }
    return decodedImage.clone();
}

QString categoryToQString(const std::string& name) {
    return dlcv_qt_encoding::decodeCategoryName(name);
}

std::string qStringToCategory(const QString& name) {
    return dlcv_qt_encoding::encodeCategoryName(name);
}

int clampProgressPercent(int percent) {
    if (percent < 0) {
        return 0;
    }
    if (percent > 100) {
        return 100;
    }
    return percent;
}

std::vector<int> buildStartPositions(int totalSize, int windowSize, int overlap) {
    std::vector<int> positions;
    if (totalSize <= 0 || windowSize <= 0) {
        return positions;
    }
    if (windowSize >= totalSize) {
        positions.push_back(0);
        return positions;
    }

    const int step = std::max(1, windowSize - std::max(0, overlap));
    int current = 0;
    while (true) {
        if (current + windowSize >= totalSize) {
            const int tail = totalSize - windowSize;
            if (positions.empty() || positions.back() != tail) {
                positions.push_back(tail);
            }
            break;
        }
        positions.push_back(current);
        current += step;
    }
    return positions;
}

std::vector<cv::Rect> buildSlidingWindows(
    int imageWidth,
    int imageHeight,
    int configuredWindowWidth,
    int configuredWindowHeight,
    int overlapX,
    int overlapY) {
    std::vector<cv::Rect> windows;
    if (imageWidth <= 0 || imageHeight <= 0) {
        return windows;
    }

    const int windowW = std::min(std::max(1, configuredWindowWidth), std::max(1, imageWidth));
    const int windowH = std::min(std::max(1, configuredWindowHeight), std::max(1, imageHeight));
    const std::vector<int> xs = buildStartPositions(imageWidth, windowW, overlapX);
    const std::vector<int> ys = buildStartPositions(imageHeight, windowH, overlapY);
    windows.reserve(xs.size() * ys.size());
    for (int y : ys) {
        for (int x : xs) {
            windows.emplace_back(x, y, windowW, windowH);
        }
    }
    return windows;
}

bool parseCategoryAndAngle(const QString& categoryName, QString& baseName, int& angle) {
    const QString normalized = categoryName.trimmed();
    angle = 0;
    if (normalized.isEmpty()) {
        baseName.clear();
        return false;
    }

    static const QRegularExpression kCategoryAngleRegex("^(.*?)(0|90|180|270)$");
    const QRegularExpressionMatch match = kCategoryAngleRegex.match(normalized);
    if (!match.hasMatch()) {
        baseName = normalized;
        return false;
    }

    const QString prefix = match.captured(1).trimmed();
    if (prefix.isEmpty()) {
        baseName = normalized;
        return false;
    }

    bool ok = false;
    const int parsedAngle = match.captured(2).toInt(&ok);
    if (!ok) {
        baseName = prefix;
        angle = 0;
        return false;
    }
    baseName = prefix;
    angle = normalizeRightAngle(parsedAngle);
    return true;
}

bool shouldUseIcDetectModel(const QString& baseName) {
    return baseName.compare(QStringLiteral("IC"), Qt::CaseInsensitive) == 0
        || baseName.compare(QStringLiteral("IC-BGA"), Qt::CaseInsensitive) == 0
        || baseName.compare(QStringLiteral("IC-排阻"), Qt::CaseInsensitive) == 0
        || baseName == QStringLiteral("座子")
        || baseName == QStringLiteral("开关")
        || baseName == QStringLiteral("晶振");
}

bool shouldMapBackToExtractCategory(const QString& detectionCategoryName) {
    const QString normalized = detectionCategoryName.trimmed();
    if (normalized.isEmpty()) {
        return false;
    }
    return normalized == QStringLiteral("元件")
        || normalized.compare(QStringLiteral("IC"), Qt::CaseInsensitive) == 0;
}

std::vector<MainWindow::ExtractDetection> mergeExtractResultsDecoded(
    const std::vector<MainWindow::ExtractDetection>& fullImageDetections) {
    return demo2::mergeExtractResults(fullImageDetections, [](const std::string& raw) {
        return categoryToQString(raw).toUtf8().toStdString();
    });
}

dlcv_infer::ObjectResult liftExtractObjectToFull(const dlcv_infer::ObjectResult& localObject, const cv::Rect& windowRect) {
    if (localObject.bbox.size() < 4) {
        return localObject;
    }
    std::vector<double> bbox = localObject.bbox;
    bbox[0] += windowRect.x;
    bbox[1] += windowRect.y;
    bool withAngle = localObject.withAngle || bbox.size() == 5;
    float angle = localObject.angle;
    if (!withAngle) {
        angle = -100.0f;
    } else if (std::abs(angle + 100.0f) < 1e-4f && bbox.size() >= 5) {
        angle = static_cast<float>(bbox[4]);
    }
    return dlcv_infer::ObjectResult(
        localObject.categoryId,
        localObject.categoryName,
        localObject.score,
        localObject.area,
        bbox,
        false,
        cv::Mat(),
        true,
        withAngle,
        angle);
}

dlcv_infer::ObjectResult resolveFinalDetectionObject(
    const dlcv_infer::ObjectResult& mappedObject,
    const dlcv_infer::ObjectResult& extractFallback) {
    if (!shouldMapBackToExtractCategory(categoryToQString(mappedObject.categoryName))) {
        return mappedObject;
    }
    return dlcv_infer::ObjectResult(
        extractFallback.categoryId,
        extractFallback.categoryName,
        mappedObject.score,
        mappedObject.area,
        mappedObject.bbox,
        mappedObject.withMask,
        mappedObject.mask,
        mappedObject.withBbox,
        mappedObject.withAngle,
        mappedObject.angle);
}

dlcv_infer::Result buildDisplayResult(const std::vector<dlcv_infer::ObjectResult>& finalObjects) {
    return dlcv_infer::Result(std::vector<dlcv_infer::SampleResult>{dlcv_infer::SampleResult(finalObjects)});
}

QString buildObjectLocationText(const dlcv_infer::ObjectResult& obj) {
    if (obj.bbox.size() < 4) {
        return "rect=(N/A)";
    }
    if (obj.withAngle || obj.bbox.size() == 5) {
        return QString("rbox=(cx=%1, cy=%2, w=%3, h=%4, angle=%5)")
            .arg(obj.bbox[0], 0, 'f', 1)
            .arg(obj.bbox[1], 0, 'f', 1)
            .arg(obj.bbox[2], 0, 'f', 1)
            .arg(obj.bbox[3], 0, 'f', 1)
            .arg(obj.angle, 0, 'f', 3);
    }
    return QString("rect=(%1, %2, %3, %4)")
        .arg(obj.bbox[0], 0, 'f', 1)
        .arg(obj.bbox[1], 0, 'f', 1)
        .arg(obj.bbox[2], 0, 'f', 1)
        .arg(obj.bbox[3], 0, 'f', 1);
}

int readIntSetting(const QSettings& settings, const char* key, int fallback, int minimum, int maximum) {
    const int configured = settings.value(key, fallback).toInt();
    const int value = configured > 0 ? configured : fallback;
    return std::max(minimum, std::min(maximum, value));
}

}  // namespace

MainWindow::MainWindow(QWidget* parent) : QMainWindow(parent) {
    setupUi();
    bindSignals();
    restoreUiSettings();
    setStatus("空闲", 0);
}

void MainWindow::closeEvent(QCloseEvent* event) {
    if (inferenceRunning_.load() || modelLoading_.load()) {
        QMessageBox::information(this, "提示", "当前正在执行推理或加载模型，请等待完成后再关闭。");
        event->ignore();
        return;
    }
    saveUiSettings();
    settings_.setValue("Geometry", saveGeometry());
    settings_.setValue("WindowState", saveState());
    if (inferenceThread_.joinable()) {
        inferenceThread_.join();
    }
    if (loadThread_.joinable()) {
        loadThread_.join();
    }
    releaseModels();
    dlcv_infer::Utils::FreeAllModels();
    QMainWindow::closeEvent(event);
}

void MainWindow::setupUi() {
    setWindowTitle("C++测试程序2");
    setMinimumSize(1200, 950);

    QWidget* centralWidget = new QWidget(this);
    auto* rootLayout = new QVBoxLayout(centralWidget);
    rootLayout->setContentsMargins(12, 12, 12, 12);
    rootLayout->setSpacing(8);

    editExtractModelPath_ = new QLineEdit(this);
    editComponentModelPath_ = new QLineEdit(this);
    editIcModelPath_ = new QLineEdit(this);
    editNoCadModelPath_ = new QLineEdit(this);
    editImagePath_ = new QLineEdit(this);

    buttonBrowseExtractModel_ = new QPushButton("浏览...", this);
    buttonBrowseComponentModel_ = new QPushButton("浏览...", this);
    buttonBrowseIcModel_ = new QPushButton("浏览...", this);
    buttonBrowseNoCadModel_ = new QPushButton("浏览...", this);
    buttonBrowseImage_ = new QPushButton("浏览...", this);
    buttonLoadExtractModel_ = new QPushButton("加载模型", this);
    buttonLoadComponentModel_ = new QPushButton("加载模型", this);
    buttonLoadIcModel_ = new QPushButton("加载模型", this);
    buttonLoadNoCadModel_ = new QPushButton("加载模型", this);
    buttonInfer_ = new QPushButton("执行推理", this);
    buttonReleaseModels_ = new QPushButton("释放模型", this);
    buttonLoadAllModels_ = new QPushButton("一键加载四个模型", this);
    buttonGetModelInfo_ = new QPushButton("获取模型信息", this);

    spinWindowWidth_ = new QSpinBox(this);
    spinWindowHeight_ = new QSpinBox(this);
    spinOverlapX_ = new QSpinBox(this);
    spinOverlapY_ = new QSpinBox(this);
    spinWindowWidth_->setRange(1, 30000);
    spinWindowHeight_->setRange(1, 30000);
    spinOverlapX_->setRange(0, 30000);
    spinOverlapY_->setRange(0, 30000);
    spinWindowWidth_->setValue(kDefaultWindowWidth);
    spinWindowHeight_->setValue(kDefaultWindowHeight);
    spinOverlapX_->setValue(kDefaultOverlapX);
    spinOverlapY_->setValue(kDefaultOverlapY);

    progressBar_ = new QProgressBar(this);
    progressBar_->setRange(0, 100);
    progressBar_->setValue(0);
    labelStatus_ = new QLabel("0% 空闲", this);

    constexpr int kControlHeight = 34;
    auto setupButton = [kControlHeight](QPushButton* button, int minWidth) {
        button->setMinimumWidth(minWidth);
        button->setFixedHeight(kControlHeight);
    };
    setupButton(buttonBrowseExtractModel_, 90);
    setupButton(buttonBrowseComponentModel_, 90);
    setupButton(buttonBrowseIcModel_, 90);
    setupButton(buttonBrowseNoCadModel_, 90);
    setupButton(buttonBrowseImage_, 90);
    setupButton(buttonLoadExtractModel_, 120);
    setupButton(buttonLoadComponentModel_, 120);
    setupButton(buttonLoadIcModel_, 120);
    setupButton(buttonLoadNoCadModel_, 120);
    setupButton(buttonInfer_, 120);
    setupButton(buttonReleaseModels_, 120);
    setupButton(buttonLoadAllModels_, 190);
    setupButton(buttonGetModelInfo_, 150);

    editExtractModelPath_->setPlaceholderText("请选择元件提取模型路径");
    editComponentModelPath_->setPlaceholderText("请选择元件检测模型路径");
    editIcModelPath_->setPlaceholderText("请选择IC检测模型路径");
    editNoCadModelPath_->setPlaceholderText("请选择无CAD检测模型路径");
    editImagePath_->setPlaceholderText("请选择图片路径");
    editExtractModelPath_->setMinimumHeight(kControlHeight);
    editComponentModelPath_->setMinimumHeight(kControlHeight);
    editIcModelPath_->setMinimumHeight(kControlHeight);
    editNoCadModelPath_->setMinimumHeight(kControlHeight);
    editImagePath_->setMinimumHeight(kControlHeight);
    spinWindowWidth_->setMinimumHeight(kControlHeight);
    spinWindowHeight_->setMinimumHeight(kControlHeight);
    spinOverlapX_->setMinimumHeight(kControlHeight);
    spinOverlapY_->setMinimumHeight(kControlHeight);

    auto makeRowLabel = [this](const QString& text) {
        auto* label = new QLabel(text, this);
        label->setAlignment(Qt::AlignLeft | Qt::AlignVCenter);
        return label;
    };

    auto* pathGrid = new QGridLayout();
    pathGrid->setContentsMargins(0, 0, 0, 0);
    pathGrid->setHorizontalSpacing(8);
    pathGrid->setVerticalSpacing(8);
    pathGrid->setColumnStretch(1, 1);
    pathGrid->addWidget(makeRowLabel("元件提取模型"), 0, 0);
    pathGrid->addWidget(editExtractModelPath_, 0, 1);
    pathGrid->addWidget(buttonBrowseExtractModel_, 0, 2);
    pathGrid->addWidget(buttonLoadExtractModel_, 0, 3);
    pathGrid->addWidget(makeRowLabel("元件检测模型"), 1, 0);
    pathGrid->addWidget(editComponentModelPath_, 1, 1);
    pathGrid->addWidget(buttonBrowseComponentModel_, 1, 2);
    pathGrid->addWidget(buttonLoadComponentModel_, 1, 3);
    pathGrid->addWidget(makeRowLabel("IC检测模型"), 2, 0);
    pathGrid->addWidget(editIcModelPath_, 2, 1);
    pathGrid->addWidget(buttonBrowseIcModel_, 2, 2);
    pathGrid->addWidget(buttonLoadIcModel_, 2, 3);
    pathGrid->addWidget(makeRowLabel("无CAD检测模型"), 3, 0);
    pathGrid->addWidget(editNoCadModelPath_, 3, 1);
    pathGrid->addWidget(buttonBrowseNoCadModel_, 3, 2);
    pathGrid->addWidget(buttonLoadNoCadModel_, 3, 3);
    pathGrid->addWidget(makeRowLabel("图片路径"), 4, 0);
    pathGrid->addWidget(editImagePath_, 4, 1);
    pathGrid->addWidget(buttonBrowseImage_, 4, 2);
    pathGrid->addWidget(buttonInfer_, 4, 3);

    auto* row5 = new QHBoxLayout();
    row5->setSpacing(8);
    row5->addWidget(new QLabel("窗口宽", this));
    row5->addWidget(spinWindowWidth_);
    row5->addWidget(new QLabel("窗口高", this));
    row5->addWidget(spinWindowHeight_);
    row5->addWidget(new QLabel("水平重叠", this));
    row5->addWidget(spinOverlapX_);
    row5->addWidget(new QLabel("垂直重叠", this));
    row5->addWidget(spinOverlapY_);
    row5->addWidget(buttonReleaseModels_);
    row5->addWidget(buttonLoadAllModels_);
    row5->addWidget(buttonGetModelInfo_);
    row5->addStretch(1);

    auto* row6 = new QHBoxLayout();
    row6->setSpacing(8);
    row6->addWidget(new QLabel("推理进度", this));
    row6->addWidget(progressBar_, 1);
    row6->addWidget(labelStatus_, 1);

    outputText_ = new QPlainTextEdit(this);
    outputText_->setReadOnly(true);
    imageViewer_ = new ImageViewerWidget(this);
    imageViewer_->setShowStatusText(false);
    imageViewer_->setShowVisualization(true);

    auto* splitter = new QSplitter(Qt::Horizontal, this);
    splitter->addWidget(outputText_);
    splitter->addWidget(imageViewer_);
    splitter->setSizes({380, 780});
    splitter->setStretchFactor(0, 0);
    splitter->setStretchFactor(1, 1);

    rootLayout->addLayout(pathGrid);
    rootLayout->addLayout(row5);
    rootLayout->addLayout(row6);
    rootLayout->addWidget(splitter, 1);
    setCentralWidget(centralWidget);

    if (settings_.contains("Geometry")) {
        restoreGeometry(settings_.value("Geometry").toByteArray());
        restoreState(settings_.value("WindowState").toByteArray());
        bool visible = false;
        const QRect geo = frameGeometry();
        for (QScreen* screen : QGuiApplication::screens()) {
            if (screen->availableGeometry().intersects(geo)) {
                visible = true;
                break;
            }
        }
        if (!visible) {
            if (QScreen* screen = QGuiApplication::primaryScreen()) {
                move(screen->availableGeometry().center() - rect().center());
            }
        }
    } else if (QScreen* screen = QGuiApplication::primaryScreen()) {
        move(screen->availableGeometry().center() - rect().center());
    }
}

void MainWindow::bindSignals() {
    connect(buttonBrowseExtractModel_, &QPushButton::clicked, this, &MainWindow::onBrowseExtractModel);
    connect(buttonBrowseComponentModel_, &QPushButton::clicked, this, &MainWindow::onBrowseComponentModel);
    connect(buttonBrowseIcModel_, &QPushButton::clicked, this, &MainWindow::onBrowseIcModel);
    connect(buttonBrowseNoCadModel_, &QPushButton::clicked, this, &MainWindow::onBrowseNoCadModel);
    connect(buttonBrowseImage_, &QPushButton::clicked, this, &MainWindow::onBrowseImage);
    connect(buttonLoadExtractModel_, &QPushButton::clicked, this, &MainWindow::onLoadExtractModel);
    connect(buttonLoadComponentModel_, &QPushButton::clicked, this, &MainWindow::onLoadComponentModel);
    connect(buttonLoadIcModel_, &QPushButton::clicked, this, &MainWindow::onLoadIcModel);
    connect(buttonLoadNoCadModel_, &QPushButton::clicked, this, &MainWindow::onLoadNoCadModel);
    connect(buttonLoadAllModels_, &QPushButton::clicked, this, &MainWindow::onLoadAllModels);
    connect(buttonInfer_, &QPushButton::clicked, this, &MainWindow::onInfer);
    connect(buttonReleaseModels_, &QPushButton::clicked, this, &MainWindow::onReleaseModels);
    connect(buttonGetModelInfo_, &QPushButton::clicked, this, &MainWindow::onGetModelInfo);
}

bool MainWindow::tryEnsureIdle(const QString& busyMessage) {
    if (modelLoading_.load()) {
        outputText_->setPlainText("当前正在加载模型，请稍后再试。");
        return false;
    }
    if (inferenceRunning_.load()) {
        outputText_->setPlainText(busyMessage);
        return false;
    }
    return true;
}

void MainWindow::appendLog(const QString& text) {
    if (text.trimmed().isEmpty()) {
        return;
    }
    const QString old = outputText_->toPlainText();
    outputText_->setPlainText(old.isEmpty() ? text : (old + "\n" + text));
}

void MainWindow::setStatus(const QString& text, int progressValue) {
    const int percent = clampProgressPercent(progressValue);
    progressBar_->setValue(percent);
    labelStatus_->setText(text.trimmed().isEmpty() ? QString("%1%").arg(percent) : QString("%1% %2").arg(percent).arg(text));
}

void MainWindow::reportError(const QString& title, const QString& detail) {
    appendLog(title + "\n" + detail);
    QMessageBox::critical(this, "错误", title + ": " + detail);
}

void MainWindow::setControlsEnabled(bool enabled) {
    buttonBrowseExtractModel_->setEnabled(enabled);
    buttonBrowseComponentModel_->setEnabled(enabled);
    buttonBrowseIcModel_->setEnabled(enabled);
    buttonBrowseNoCadModel_->setEnabled(enabled);
    buttonBrowseImage_->setEnabled(enabled);
    buttonLoadExtractModel_->setEnabled(enabled);
    buttonLoadComponentModel_->setEnabled(enabled);
    buttonLoadIcModel_->setEnabled(enabled);
    buttonLoadNoCadModel_->setEnabled(enabled);
    buttonInfer_->setEnabled(enabled);
    buttonReleaseModels_->setEnabled(enabled);
    buttonLoadAllModels_->setEnabled(enabled);
    buttonGetModelInfo_->setEnabled(enabled);
    editExtractModelPath_->setEnabled(enabled);
    editComponentModelPath_->setEnabled(enabled);
    editIcModelPath_->setEnabled(enabled);
    editNoCadModelPath_->setEnabled(enabled);
    editImagePath_->setEnabled(enabled);
    spinWindowWidth_->setEnabled(enabled);
    spinWindowHeight_->setEnabled(enabled);
    spinOverlapX_->setEnabled(enabled);
    spinOverlapY_->setEnabled(enabled);
}

void MainWindow::updateBusyControlState() {
    setControlsEnabled(!(inferenceRunning_.load() || modelLoading_.load()));
}

bool MainWindow::ensureExtractModelLoaded() const {
    if (extractModel_) {
        return true;
    }
    QMessageBox::information(const_cast<MainWindow*>(this), "提示", "请先加载元件提取模型。");
    return false;
}

bool MainWindow::ensureComponentModelLoaded() const {
    if (componentModel_) {
        return true;
    }
    QMessageBox::information(const_cast<MainWindow*>(this), "提示", "请先加载元件检测模型。");
    return false;
}

bool MainWindow::ensureIcModelLoaded() const {
    if (icModel_) {
        return true;
    }
    QMessageBox::information(const_cast<MainWindow*>(this), "提示", "请先加载IC检测模型。");
    return false;
}

bool MainWindow::ensureImageSelected() const {
    if (!imagePath_.trimmed().isEmpty() && QFileInfo::exists(imagePath_)) {
        return true;
    }
    QMessageBox::information(const_cast<MainWindow*>(this), "提示", "请先选择有效图片。");
    return false;
}

bool MainWindow::loadCurrentImage(cv::Mat& bgrImage, cv::Mat& rgbImage) const {
    if (imagePath_.isEmpty()) {
        return false;
    }
    QFile file(imagePath_);
    if (!file.open(QIODevice::ReadOnly)) {
        return false;
    }
    const QByteArray bytes = file.readAll();
    if (bytes.isEmpty()) {
        return false;
    }
    bgrImage = cv::imdecode(std::vector<uchar>(bytes.begin(), bytes.end()), cv::IMREAD_UNCHANGED);
    if (bgrImage.empty()) {
        return false;
    }
    rgbImage = prepareImageForInference(bgrImage);
    return !rgbImage.empty();
}

void MainWindow::onBrowseExtractModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能切换元件提取模型。")) {
        return;
    }
    QFileDialog dialog(this, "选择元件提取模型");
    dialog.setNameFilter("AI模型 (*.dvt *.dvo *.dvst *.dvso);;所有文件 (*.*)");
    dialog.setFileMode(QFileDialog::ExistingFile);
    applyDialogInitialPath(dialog, editExtractModelPath_->text().trimmed());
    if (dialog.exec() != QDialog::Accepted) {
        return;
    }
    editExtractModelPath_->setText(dialog.selectedFiles().front());
    saveUiSettings();
    onLoadExtractModel();
}

void MainWindow::onBrowseComponentModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能切换元件检测模型。")) {
        return;
    }
    QFileDialog dialog(this, "选择元件检测模型");
    dialog.setNameFilter("AI模型 (*.dvt *.dvo *.dvst *.dvso);;所有文件 (*.*)");
    dialog.setFileMode(QFileDialog::ExistingFile);
    applyDialogInitialPath(dialog, editComponentModelPath_->text().trimmed());
    if (dialog.exec() != QDialog::Accepted) {
        return;
    }
    editComponentModelPath_->setText(dialog.selectedFiles().front());
    saveUiSettings();
    onLoadComponentModel();
}

void MainWindow::onBrowseIcModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能切换IC检测模型。")) {
        return;
    }
    QFileDialog dialog(this, "选择IC检测模型");
    dialog.setNameFilter("AI模型 (*.dvt *.dvo *.dvst *.dvso);;所有文件 (*.*)");
    dialog.setFileMode(QFileDialog::ExistingFile);
    applyDialogInitialPath(dialog, editIcModelPath_->text().trimmed());
    if (dialog.exec() != QDialog::Accepted) {
        return;
    }
    editIcModelPath_->setText(dialog.selectedFiles().front());
    saveUiSettings();
    onLoadIcModel();
}

void MainWindow::onBrowseNoCadModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能切换无CAD检测模型。")) {
        return;
    }
    QFileDialog dialog(this, "选择无CAD检测模型");
    dialog.setNameFilter("AI模型 (*.dvt *.dvo *.dvst *.dvso);;所有文件 (*.*)");
    dialog.setFileMode(QFileDialog::ExistingFile);
    applyDialogInitialPath(dialog, editNoCadModelPath_->text().trimmed());
    if (dialog.exec() != QDialog::Accepted) {
        return;
    }
    editNoCadModelPath_->setText(dialog.selectedFiles().front());
    saveUiSettings();
    onLoadNoCadModel();
}

void MainWindow::onBrowseImage() {
    QFileDialog dialog(this, "选择图片文件");
    dialog.setNameFilter("图片文件 (*.jpg *.jpeg *.png *.bmp *.gif *.tiff *.tif);;所有文件 (*.*)");
    dialog.setFileMode(QFileDialog::ExistingFile);
    applyDialogInitialPath(dialog, editImagePath_->text().trimmed());
    if (dialog.exec() != QDialog::Accepted) {
        return;
    }
    imagePath_ = dialog.selectedFiles().front();
    editImagePath_->setText(imagePath_);
    saveUiSettings();
    onInfer();
}

void MainWindow::onLoadExtractModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能加载元件提取模型。")) {
        return;
    }
    saveUiSettings();
    try {
        if (loadExtractModel()) {
            outputText_->setPlainText(cuda_memory::describe(kFixedDeviceId) + "\n元件提取模型加载成功:\n"
                + editExtractModelPath_->text().trimmed());
        }
    } catch (const std::exception& ex) {
        outputText_->setPlainText(QString("元件提取模型加载失败:\n%1\n%2")
                                      .arg(editExtractModelPath_->text().trimmed(), dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what())));
    }
}

void MainWindow::onLoadComponentModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能加载元件检测模型。")) {
        return;
    }
    saveUiSettings();
    try {
        if (loadComponentModel()) {
            outputText_->setPlainText(cuda_memory::describe(kFixedDeviceId) + "\n元件检测模型加载成功:\n"
                + editComponentModelPath_->text().trimmed());
        }
    } catch (const std::exception& ex) {
        outputText_->setPlainText(QString("元件检测模型加载失败:\n%1\n%2")
                                      .arg(editComponentModelPath_->text().trimmed(), dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what())));
    }
}

void MainWindow::onLoadIcModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能加载IC检测模型。")) {
        return;
    }
    saveUiSettings();
    try {
        if (loadIcModel()) {
            outputText_->setPlainText(cuda_memory::describe(kFixedDeviceId) + "\nIC检测模型加载成功:\n"
                + editIcModelPath_->text().trimmed());
        }
    } catch (const std::exception& ex) {
        outputText_->setPlainText(QString("IC检测模型加载失败:\n%1\n%2")
                                      .arg(editIcModelPath_->text().trimmed(), dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what())));
    }
}

void MainWindow::onLoadNoCadModel() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能加载无CAD检测模型。")) {
        return;
    }
    saveUiSettings();
    try {
        if (loadNoCadModel()) {
            outputText_->setPlainText(cuda_memory::describe(kFixedDeviceId) + "\n无CAD检测模型加载成功:\n"
                + editNoCadModelPath_->text().trimmed());
        }
    } catch (const std::exception& ex) {
        outputText_->setPlainText(QString("无CAD检测模型加载失败:\n%1\n%2")
                                      .arg(editNoCadModelPath_->text().trimmed(), dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what())));
    }
}

bool MainWindow::loadExtractModel() {
    const QString path = editExtractModelPath_->text().trimmed();
    if (path.isEmpty() || !QFileInfo::exists(path)) {
        QMessageBox::information(this, "提示", "请先选择有效的元件提取模型文件。");
        return false;
    }
    extractModel_ = std::make_unique<dlcv_infer::Model>(path.toStdWString(), kFixedDeviceId);
    saveUiSettings();
    return true;
}

bool MainWindow::loadComponentModel() {
    const QString path = editComponentModelPath_->text().trimmed();
    if (path.isEmpty() || !QFileInfo::exists(path)) {
        QMessageBox::information(this, "提示", "请先选择有效的元件检测模型文件。");
        return false;
    }
    componentModel_ = std::make_unique<dlcv_infer::Model>(path.toStdWString(), kFixedDeviceId);
    saveUiSettings();
    return true;
}

bool MainWindow::loadIcModel() {
    const QString path = editIcModelPath_->text().trimmed();
    if (path.isEmpty() || !QFileInfo::exists(path)) {
        QMessageBox::information(this, "提示", "请先选择有效的IC检测模型文件。");
        return false;
    }
    icModel_ = std::make_unique<dlcv_infer::Model>(path.toStdWString(), kFixedDeviceId);
    saveUiSettings();
    return true;
}

bool MainWindow::loadNoCadModel() {
    const QString path = editNoCadModelPath_->text().trimmed();
    if (path.isEmpty() || !QFileInfo::exists(path)) {
        QMessageBox::information(this, "提示", "请先选择有效的无CAD检测模型文件。");
        return false;
    }
    noCadModel_ = std::make_unique<dlcv_infer::Model>(path.toStdWString(), kFixedDeviceId);
    saveUiSettings();
    return true;
}

void MainWindow::releaseModels() {
    extractModel_.reset();
    componentModel_.reset();
    icModel_.reset();
    noCadModel_.reset();
}

void MainWindow::onReleaseModels() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能释放模型。")) {
        return;
    }
    releaseModels();
    outputText_->setPlainText("模型已释放");
}

void MainWindow::onGetModelInfo() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能获取模型信息。")) {
        return;
    }

    QString text = cuda_memory::describe(kFixedDeviceId) + "\n";
    const auto appendModelInfo = [&text](const QString& displayName, dlcv_infer::Model* model) {
        if (model == nullptr) {
            text += QString("%1: 未加载\n").arg(displayName);
            return;
        }
        text += QString("%1信息:\n").arg(displayName);
        try {
            text += QString::fromUtf8(model->GetModelInfo().dump(2).c_str()) + "\n";
        } catch (const std::exception& ex) {
            text += QString("读取模型信息失败: %1\n").arg(dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()));
        }
        text += "\n";
    };

    appendModelInfo("元件提取模型", extractModel_.get());
    appendModelInfo("元件检测模型", componentModel_.get());
    appendModelInfo("IC检测模型", icModel_.get());
    appendModelInfo("无CAD检测模型", noCadModel_.get());
    outputText_->setPlainText(text);
}

void MainWindow::loadAllModelsSequentially(
    const QString& extractPath,
    const QString& componentPath,
    const QString& icPath,
    const QString& noCadPath,
    const std::function<void(const QString&)>& report) {
    releaseModels();

    const auto loadOne = [&](const char* displayName, const QString& path, std::unique_ptr<dlcv_infer::Model>& model) {
        const QString name = QString::fromUtf8(displayName);
        report(QString("开始加载%1: %2").arg(name, path));
        const auto start = std::chrono::steady_clock::now();
        try {
            model = std::make_unique<dlcv_infer::Model>(path.toStdWString(), kFixedDeviceId);
        } catch (const std::exception& ex) {
            report(QString("%1加载失败: %2\n%3").arg(name, path, dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what())));
            throw;
        }
        const auto end = std::chrono::steady_clock::now();
        const double seconds = std::chrono::duration<double>(end - start).count();
        report(QString("%1加载完成: %2，耗时 %3 秒").arg(name, path).arg(seconds, 0, 'f', 2));
        return seconds;
    };

    const double extractSeconds = loadOne("元件提取模型", extractPath, extractModel_);
    const double componentSeconds = loadOne("元件检测模型", componentPath, componentModel_);
    const double icSeconds = loadOne("IC检测模型", icPath, icModel_);
    const double noCadSeconds = loadOne("无CAD检测模型", noCadPath, noCadModel_);
    report(QString("四个模型加载完成，总耗时 %1 秒")
               .arg(extractSeconds + componentSeconds + icSeconds + noCadSeconds, 0, 'f', 2));
    report(cuda_memory::describe(kFixedDeviceId));
}

void MainWindow::onLoadAllModels() {
    if (!tryEnsureIdle("当前正在执行推理，暂不能加载四个模型。")) {
        return;
    }

    const QString extractPath = editExtractModelPath_->text().trimmed();
    const QString componentPath = editComponentModelPath_->text().trimmed();
    const QString icPath = editIcModelPath_->text().trimmed();
    const QString noCadPath = editNoCadModelPath_->text().trimmed();
    if (!QFileInfo::exists(extractPath)) {
        QMessageBox::information(this, "提示", "请先选择有效的元件提取模型文件。");
        return;
    }
    if (!QFileInfo::exists(componentPath)) {
        QMessageBox::information(this, "提示", "请先选择有效的元件检测模型文件。");
        return;
    }
    if (!QFileInfo::exists(icPath)) {
        QMessageBox::information(this, "提示", "请先选择有效的IC检测模型文件。");
        return;
    }
    if (!QFileInfo::exists(noCadPath)) {
        QMessageBox::information(this, "提示", "请先选择有效的无CAD检测模型文件。");
        return;
    }

    saveUiSettings();
    modelLoading_.store(true);
    updateBusyControlState();
    outputText_->clear();
    if (loadThread_.joinable()) {
        loadThread_.join();
    }

    loadThread_ = std::thread([this, extractPath, componentPath, icPath, noCadPath]() {
        QString error;
        try {
            loadAllModelsSequentially(extractPath, componentPath, icPath, noCadPath, [this](const QString& message) {
                QMetaObject::invokeMethod(
                    this,
                    [this, message]() { appendLog(message); },
                    Qt::QueuedConnection);
            });
        } catch (const std::exception& ex) {
            error = QString("加载中断: %1").arg(dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()));
        }

        QMetaObject::invokeMethod(
            this,
            [this, error]() {
                if (!error.isEmpty()) {
                    appendLog(error);
                }
                modelLoading_.store(false);
                updateBusyControlState();
            },
            Qt::QueuedConnection);
    });
}

MainWindow::SlidingWindowConfig MainWindow::captureSlidingWindowConfig() const {
    SlidingWindowConfig config;
    config.windowWidth = spinWindowWidth_->value();
    config.windowHeight = spinWindowHeight_->value();
    config.overlapX = spinOverlapX_->value();
    config.overlapY = spinOverlapY_->value();
    return config;
}

void MainWindow::restoreUiSettings() {
    editExtractModelPath_->setText(settings_.value("LastExtractModelPath").toString());
    editComponentModelPath_->setText(settings_.value("LastComponentDetectModelPath").toString());
    editIcModelPath_->setText(settings_.value("LastIcDetectModelPath").toString());
    editNoCadModelPath_->setText(settings_.value("LastNoCadModelPath").toString());
    imagePath_ = settings_.value("LastImagePath").toString();
    editImagePath_->setText(imagePath_);
    spinWindowWidth_->setValue(readIntSetting(settings_, "SlidingWindowWidth", kDefaultWindowWidth, 1, 30000));
    spinWindowHeight_->setValue(readIntSetting(settings_, "SlidingWindowHeight", kDefaultWindowHeight, 1, 30000));
    spinOverlapX_->setValue(readIntSetting(settings_, "SlidingOverlapX", kDefaultOverlapX, 0, 30000));
    spinOverlapY_->setValue(readIntSetting(settings_, "SlidingOverlapY", kDefaultOverlapY, 0, 30000));
}

void MainWindow::saveUiSettings() {
    settings_.setValue("LastExtractModelPath", editExtractModelPath_->text().trimmed());
    settings_.setValue("LastComponentDetectModelPath", editComponentModelPath_->text().trimmed());
    settings_.setValue("LastIcDetectModelPath", editIcModelPath_->text().trimmed());
    settings_.setValue("LastNoCadModelPath", editNoCadModelPath_->text().trimmed());
    settings_.setValue("LastImagePath", editImagePath_->text().trimmed());
    settings_.setValue("SlidingWindowWidth", spinWindowWidth_->value());
    settings_.setValue("SlidingWindowHeight", spinWindowHeight_->value());
    settings_.setValue("SlidingOverlapX", spinOverlapX_->value());
    settings_.setValue("SlidingOverlapY", spinOverlapY_->value());
}

void MainWindow::onInfer() {
    if (modelLoading_.load()) {
        outputText_->setPlainText("当前正在加载模型，请等待完成后再执行推理。");
        return;
    }
    if (inferenceRunning_.exchange(true)) {
        outputText_->setPlainText("当前正在执行推理，请稍后再试。");
        return;
    }

    imagePath_ = editImagePath_->text().trimmed();
    if (!ensureExtractModelLoaded() || !ensureComponentModelLoaded() || !ensureIcModelLoaded() || !ensureImageSelected()) {
        inferenceRunning_.store(false);
        return;
    }

    saveUiSettings();
    if (inferenceThread_.joinable()) {
        inferenceThread_.join();
    }

    cv::Mat bgrImage;
    cv::Mat rgbImage;
    if (!loadCurrentImage(bgrImage, rgbImage)) {
        inferenceRunning_.store(false);
        outputText_->setPlainText("执行推理失败:\n图片解码失败。");
        setStatus("空闲", 0);
        return;
    }

    updateBusyControlState();
    setStatus("准备推理", 0);
    const SlidingWindowConfig config = captureSlidingWindowConfig();
    const QString imagePath = imagePath_;
    const QString extractPath = editExtractModelPath_->text().trimmed();
    const QString componentPath = editComponentModelPath_->text().trimmed();
    const QString icPath = editIcModelPath_->text().trimmed();
    dlcv_infer::Model* extractPtr = extractModel_.get();
    dlcv_infer::Model* componentPtr = componentModel_.get();
    dlcv_infer::Model* icPtr = icModel_.get();

    inferenceThread_ = std::thread([this, bgrImage, rgbImage, config, imagePath, extractPath, componentPath, icPath, extractPtr, componentPtr, icPtr]() {
        QString errorDetail;
        PipelineRunResult runResult;
        double elapsedMs = 0.0;
        try {
            const auto start = std::chrono::steady_clock::now();
            runResult = runPipeline(
                rgbImage,
                *extractPtr,
                *componentPtr,
                *icPtr,
                config,
                [this](const PipelineProgressInfo& info) {
                    QMetaObject::invokeMethod(
                        this,
                        [this, info]() { setStatus(info.stage, info.percent); },
                        Qt::QueuedConnection);
                });
            const auto end = std::chrono::steady_clock::now();
            elapsedMs = std::chrono::duration<double, std::milli>(end - start).count();
        } catch (const std::exception& ex) {
            errorDetail = dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what());
        }

        QMetaObject::invokeMethod(
            this,
            [this, bgrImage, imagePath, extractPath, componentPath, icPath, config, runResult, elapsedMs, errorDetail]() {
                inferenceRunning_.store(false);
                updateBusyControlState();
                if (!errorDetail.isEmpty()) {
                    outputText_->setPlainText("执行推理失败:\n" + errorDetail);
                    setStatus("空闲", 0);
                    return;
                }

                currentBgrImage_ = bgrImage;
                imageViewer_->setImageAndResults(currentBgrImage_, runResult.finalObjects);

                QString text;
                text += cuda_memory::describe(kFixedDeviceId) + "\n";
                text += QString("图片: %1\n").arg(imagePath);
                text += QString("元件提取模型: %1\n").arg(extractPath);
                text += QString("元件检测模型: %1\n").arg(componentPath);
                text += QString("IC检测模型: %1\n").arg(icPath);
                text += QString("无CAD检测模型: %1\n")
                            .arg(noCadModel_ ? editNoCadModelPath_->text().trimmed() : QStringLiteral("未加载"));
                text += QString("滑窗参数: %1 x %2, overlap=(%3, %4)\n")
                            .arg(config.windowWidth)
                            .arg(config.windowHeight)
                            .arg(config.overlapX)
                            .arg(config.overlapY);
                text += QString("滑窗数量: %1\n").arg(runResult.slidingWindowCount);
                text += QString("元件提取模型合并后目标数: %1\n").arg(runResult.mergedExtractCount);
                text += QString("元件检测模型结果数: %1\n").arg(runResult.componentModelResultCount);
                text += QString("IC检测模型结果数: %1\n").arg(runResult.icModelResultCount);
                text += QString("最终结果数: %1\n").arg(static_cast<int>(runResult.finalObjects.size()));
                text += QString("推理耗时: %1 ms\n\n").arg(elapsedMs, 0, 'f', 2);

                if (runResult.finalObjects.empty()) {
                    text += "未检测到结果。\n";
                } else {
                    for (int i = 0; i < static_cast<int>(runResult.finalObjects.size()); ++i) {
                        const auto& obj = runResult.finalObjects[i];
                        text += QString("[%1] %2  score=%3  %4\n")
                                    .arg(i + 1)
                                    .arg(categoryToQString(obj.categoryName))
                                    .arg(obj.score, 0, 'f', 2)
                                    .arg(buildObjectLocationText(obj));
                    }
                }
                if (!runResult.logs.isEmpty()) {
                    text += "\n日志:\n";
                    for (const QString& log : runResult.logs) {
                        text += "- " + log + "\n";
                    }
                }
                outputText_->setPlainText(text);
                setStatus("完成", 100);
            },
            Qt::QueuedConnection);
    });
}

std::vector<MainWindow::ExtractDetection> MainWindow::inferExtractModelOnWindows(
    const cv::Mat& fullImageRgb,
    dlcv_infer::Model& extractModel,
    const std::vector<cv::Rect>& windows,
    const std::function<void(const PipelineProgressInfo&)>& progressCallback) {
    std::vector<ExtractDetection> output;
    const json inferParams = json{{"with_mask", false}};
    const int totalWindows = static_cast<int>(windows.size());
    if (totalWindows == 0) {
        if (progressCallback) {
            progressCallback({60, "元件提取模型滑窗推理 0/0"});
        }
        return output;
    }

    std::vector<std::vector<ExtractDetection>> outcomes(windows.size());
    std::mutex progressMutex;
    int completed = 0;
    int lastPercent = -1;
    RunModelTasks(totalWindows, [&](int i) {
        auto& detections = outcomes[i];
        const cv::Rect window = windows[i];
        const cv::Mat tile = fullImageRgb(window).clone();
        const dlcv_infer::Result tileResult = extractModel.Infer(tile, inferParams);
        if (!tileResult.sampleResults.empty()) {
            for (const auto& obj : tileResult.sampleResults[0].results) {
                const dlcv_infer::ObjectResult mapped = liftExtractObjectToFull(obj, window);
                const cv::Rect2d aabb = getAabbFromObject(mapped);
                if (aabb.width <= 0.0 || aabb.height <= 0.0) {
                    continue;
                }
                ExtractDetection detection;
                detection.objectResult = mapped;
                detection.mergeAabb = aabb;
                detection.touchesInternalWindowEdge = demo2::touchesInternalWindowEdge(
                    aabb, window, fullImageRgb.cols, fullImageRgb.rows);
                detections.push_back(std::move(detection));
            }
        }

        std::lock_guard<std::mutex> lock(progressMutex);
        ++completed;
        const int percent = 15 + static_cast<int>(std::llround(45.0 * completed / totalWindows));
        if (percent != lastPercent && progressCallback) {
            progressCallback({percent, QString("元件提取模型滑窗推理 %1/%2").arg(completed).arg(totalWindows)});
            lastPercent = percent;
        }
    });
    int order = 0;
    for (auto& detections : outcomes) {
        for (auto& detection : detections) {
            detection.order = order++;
            output.push_back(std::move(detection));
        }
    }
    return output;
}

MainWindow::RoiProcessResult MainWindow::cropAndRotateRoi(
    const cv::Mat& fullImageRgb,
    const ExtractDetection& target,
    int normalizeAngle,
    bool hasAngleSuffix) {
    RoiProcessResult result;
    result.isValid = false;
    result.invalidReason = "未知错误";

    cv::Mat roi;
    std::vector<double> fullToCropAffine;
    try {
        double expandW = 0.0;
        double expandH = 0.0;
        if (target.objectResult.bbox.size() >= 4) {
            computeCropExpand(
                std::abs(target.objectResult.bbox[2]),
                std::abs(target.objectResult.bbox[3]),
                expandW,
                expandH);
        } else {
            computeCropExpand(target.mergeAabb.width, target.mergeAabb.height, expandW, expandH);
        }

        const bool usedRotatedCrop = tryBuildRotatedCrop(
            fullImageRgb, target.objectResult, expandW, expandH, roi, fullToCropAffine);
        if (!usedRotatedCrop) {
            const cv::Rect2d expanded = expandRect2d(
                target.mergeAabb, expandW, expandH, fullImageRgb.cols, fullImageRgb.rows);
            const cv::Rect roiRect = clampRectToImage(
                (expanded.width > 0.0 && expanded.height > 0.0) ? expanded : target.mergeAabb,
                fullImageRgb.cols,
                fullImageRgb.rows);
            if (roiRect.width <= 1 || roiRect.height <= 1) {
                result.invalidReason = "ROI无效";
                return result;
            }
            roi = fullImageRgb(roiRect).clone();
            fullToCropAffine = {1.0, 0.0, static_cast<double>(-roiRect.x), 0.0, 1.0, static_cast<double>(-roiRect.y)};
        }
        if (roi.empty()) {
            result.invalidReason = "ROI为空";
            return result;
        }

        const int effectiveRotateAngle = usedRotatedCrop
            ? computeRemainingRightAngle(normalizeAngle, hasAngleSuffix, target.objectResult)
            : (hasAngleSuffix ? normalizeRightAngle(normalizeAngle) : 0);

        cv::Mat normalized = rotateRoiByRightAngle(roi, effectiveRotateAngle);
        if (normalized.empty()) {
            result.invalidReason = "ROI归一化失败";
            return result;
        }

        int dstW = 0;
        int dstH = 0;
        const std::vector<double> cropToNorm = buildRightAngleAffine(roi.cols, roi.rows, effectiveRotateAngle, dstW, dstH);
        const std::vector<double> normToCrop = invertAffine2x3(cropToNorm);
        const std::vector<double> cropToFull = invertAffine2x3(fullToCropAffine);
        result.isValid = true;
        result.invalidReason.clear();
        result.normalizedRoi = normalized;
        result.normToFullAffine = composeAffine(cropToFull, normToCrop);
        return result;
    } catch (const std::exception& ex) {
        result.invalidReason = dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what());
        return result;
    }
}

std::vector<dlcv_infer::ObjectResult> MainWindow::inferDetectionModelAndMapBack(
    const RoiProcessResult& roiContext,
    const dlcv_infer::ObjectResult& extractFallback,
    bool useIcDetectModel,
    dlcv_infer::Model& componentModel,
    dlcv_infer::Model& icModel) {
    const json inferParams = json{{"with_mask", false}};
    dlcv_infer::Model& activeModel = useIcDetectModel ? icModel : componentModel;
    const dlcv_infer::Result roiResult = activeModel.Infer(roiContext.normalizedRoi, inferParams);
    if (roiResult.sampleResults.empty() || roiResult.sampleResults[0].results.empty()) {
        return {extractFallback};
    }

    std::vector<dlcv_infer::ObjectResult> mappedObjects;
    for (const auto& obj : roiResult.sampleResults[0].results) {
        dlcv_infer::ObjectResult mapped = dlcv_infer::ObjectResult(0, "", 0.0f, 0.0f, {}, false, cv::Mat());
        if (tryMapObjectToFull(obj, roiContext.normToFullAffine, mapped)) {
            mappedObjects.push_back(resolveFinalDetectionObject(mapped, extractFallback));
        }
    }
    if (mappedObjects.empty()) {
        return {extractFallback};
    }
    return mappedObjects;
}

MainWindow::PipelineRunResult MainWindow::runPipeline(
    const cv::Mat& fullImageRgb,
    dlcv_infer::Model& extractModel,
    dlcv_infer::Model& componentModel,
    dlcv_infer::Model& icModel,
    const SlidingWindowConfig& config,
    const std::function<void(const PipelineProgressInfo&)>& progressCallback) {
    PipelineRunResult runResult;
    auto report = [&](int percent, const QString& stage) {
        if (progressCallback) {
            progressCallback({clampProgressPercent(percent), stage});
        }
    };

    report(8, "生成滑窗");
    const std::vector<cv::Rect> windows = buildSlidingWindows(
        fullImageRgb.cols,
        fullImageRgb.rows,
        config.windowWidth,
        config.windowHeight,
        config.overlapX,
        config.overlapY);
    runResult.slidingWindowCount = static_cast<int>(windows.size());

    report(12, QString("元件提取模型滑窗推理 0/%1").arg(runResult.slidingWindowCount));
    const std::vector<ExtractDetection> extractDetections =
        inferExtractModelOnWindows(fullImageRgb, extractModel, windows, progressCallback);
    report(62, "合并元件提取结果");
    const std::vector<ExtractDetection> mergedExtract = mergeExtractResultsDecoded(extractDetections);
    runResult.mergedExtractCount = static_cast<int>(mergedExtract.size());

    const int roiTotal = runResult.mergedExtractCount;

    struct LocalOutcome {
        bool skipped = false;
        bool failed = false;
        bool icRoute = false;
        bool usedFallback = false;
        std::vector<dlcv_infer::ObjectResult> mapped;
        QString skipLog;
        QString failureLog;
    };
    std::vector<LocalOutcome> outcomes(mergedExtract.size());
    std::mutex progressMutex;
    int completedCount = 0;

    RunModelTasks(roiTotal, [&](int i) {
        const ExtractDetection& target = mergedExtract[i];
        LocalOutcome& outcome = outcomes[i];
        QString baseName;
        int normalizeAngle = 0;
        const bool hasAngleSuffix = parseCategoryAndAngle(
            categoryToQString(target.objectResult.categoryName), baseName, normalizeAngle);
        outcome.icRoute = shouldUseIcDetectModel(baseName);
        RoiProcessResult roi = cropAndRotateRoi(fullImageRgb, target, normalizeAngle, hasAngleSuffix);
        if (!roi.isValid) {
            outcome.skipped = true;
            outcome.skipLog = QString("跳过目标[%1]：%2").arg(
                categoryToQString(target.objectResult.categoryName), roi.invalidReason);
        } else {
            try {
                outcome.mapped = inferDetectionModelAndMapBack(
                    roi, target.objectResult, outcome.icRoute, componentModel, icModel);
                outcome.usedFallback = outcome.mapped.size() == 1
                    && outcome.mapped[0].categoryName == target.objectResult.categoryName
                    && outcome.mapped[0].bbox == target.objectResult.bbox
                    && std::abs(outcome.mapped[0].score - target.objectResult.score) < 1e-6f;
            } catch (const std::exception& ex) {
                outcome.failed = true;
                const QString routeName = outcome.icRoute
                    ? QStringLiteral("IC检测模型") : QStringLiteral("元件检测模型");
                outcome.failureLog = QString("目标[%1]%2推理失败，保留元件提取结果：%3").arg(
                    categoryToQString(target.objectResult.categoryName), routeName,
                    dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()));
            }
        }
        std::lock_guard<std::mutex> lock(progressMutex);
        const int done = ++completedCount;
        report(70 + static_cast<int>(std::llround(25.0 * done / std::max(1, roiTotal))),
               QString("局部模型推理 %1/%2").arg(done).arg(roiTotal));
    });

    for (int i = 0; i < static_cast<int>(mergedExtract.size()); ++i) {
        const LocalOutcome& outcome = outcomes[i];
        const ExtractDetection& target = mergedExtract[i];
        if (outcome.skipped) {
            runResult.logs.push_back(outcome.skipLog);
            continue;
        }
        if (outcome.failed) {
            runResult.logs.push_back(outcome.failureLog);
            runResult.finalObjects.push_back(target.objectResult);
            continue;
        }
        runResult.finalObjects.insert(runResult.finalObjects.end(), outcome.mapped.begin(), outcome.mapped.end());
        const int realResultCount = outcome.usedFallback ? 0 : static_cast<int>(outcome.mapped.size());
        if (outcome.icRoute) {
            runResult.icModelResultCount += realResultCount;
        } else {
            runResult.componentModelResultCount += realResultCount;
        }
    }

    report(95, "整理结果");
    runResult.displayResult = buildDisplayResult(runResult.finalObjects);
    report(100, "推理完成");
    return runResult;
}
