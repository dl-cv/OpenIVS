#include "MainWindow.h"

#include "../dlcv_infer_cpp_qt_demo/ImageViewerWidget.h"
#include "../dlcv_infer_cpp_qt_demo/QtTextEncoding.h"
#include "../dlcv_infer_cpp_qt_demo2/CudaMemoryInfo.h"
#include "../dlcv_infer_cpp_qt_demo2/Demo2PipelineUtils.h"
#include "../dlcv_infer_cpp_qt_demo2/ParallelInference.h"

#include <algorithm>
#include <chrono>
#include <climits>
#include <cmath>
#include <mutex>
#include <stdexcept>

#include <QCloseEvent>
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
#include <QScreen>
#include <QSpinBox>
#include <QSplitter>
#include <QVBoxLayout>

#include <opencv2/imgcodecs.hpp>
#include <opencv2/imgproc.hpp>

namespace {
using Clock = std::chrono::steady_clock;
using dlcv_infer::ObjectResult;

QString formatLocation(const ObjectResult& obj) {
    if (obj.bbox.size() < 4) {
        return "rect=(N/A)";
    }
    if (obj.withAngle || obj.bbox.size() == 5) {
        return QString("rbox=(cx=%1, cy=%2, w=%3, h=%4, angle=%5)")
            .arg(obj.bbox[0], 0, 'f', 1)
            .arg(obj.bbox[1], 0, 'f', 1)
            .arg(obj.bbox[2], 0, 'f', 1)
            .arg(obj.bbox[3], 0, 'f', 1)
            .arg(demo2::objectAngle(obj), 0, 'f', 3);
    }
    return QString("rect=(%1, %2, %3, %4)")
        .arg(obj.bbox[0], 0, 'f', 1)
        .arg(obj.bbox[1], 0, 'f', 1)
        .arg(obj.bbox[2], 0, 'f', 1)
        .arg(obj.bbox[3], 0, 'f', 1);
}

cv::Mat cropTargetRoi(const cv::Mat& fullImageRgb, const ObjectResult& obj,
    int expandPercent, int expandMax, cv::Matx23d& toFull) {
    const auto box = demo2::getAabbFromObject(obj);
    const cv::Rect2d imageRect(0, 0, fullImageRgb.cols, fullImageRgb.rows);
    if (!obj.withBbox || (box & imageRect).empty()) return {};

    // 左右每侧外扩宽度 × 百分比，上下每侧外扩高度 × 百分比。外扩最大值为 0 时不限。
    const auto padding = [=](double length) {
        const double pixels = length * expandPercent / 100.0;
        return expandMax > 0 ? std::min(pixels, double(expandMax)) : pixels;
    };
    const auto& b = obj.bbox;
    const double padX = padding(b[2]);
    const double padY = padding(b[3]);
    const double angle = obj.withAngle || b.size() == 5 ? demo2::objectAngle(obj) : 0;
    if (angle == 0) {
        // 水平框在原图边界内向外取整，直接引用原图像素，不复制。
        const int x = cvFloor(std::max(0.0, box.x - padX));
        const int y = cvFloor(std::max(0.0, box.y - padY));
        const int right = cvCeil(std::min(imageRect.width, box.br().x + padX));
        const int bottom = cvCeil(std::min(imageRect.height, box.br().y + padY));
        if (right - x <= 1 || bottom - y <= 1) return {};
        toFull = {1, 0, double(x), 0, 1, double(y)};
        return fullImageRgb(cv::Rect(x, y, right - x, bottom - y));
    }

    // 旋转框绕中心拉正，超出原图的像素补黑。toFull 把裁图的框边界映射回原图。
    const double width = std::round(b[2] + 2 * padX);
    const double height = std::round(b[3] + 2 * padY);
    if (width <= 1 || height <= 1 || width * height > INT_MAX) return {};
    const double c = std::cos(angle), s = std::sin(angle);
    toFull = {c, -s, b[0] - (c * width - s * height) / 2,
              s,  c, b[1] - (s * width + c * height) / 2};

    // OpenCV 按像素中心采样，框边界与像素中心相差半个像素。
    auto sample = toFull;
    sample(0, 2) += (c - s - 1) / 2;
    sample(1, 2) += (s + c - 1) / 2;
    cv::Mat roi;
    cv::warpAffine(fullImageRgb, roi, sample, {int(width), int(height)}, cv::INTER_LINEAR | cv::WARP_INVERSE_MAP);
    return roi;
}

bool mapBoxToImage(ObjectResult& obj, const cv::Matx23d& toFull, const cv::Rect2d& imageRect) {
    const auto box = demo2::getAabbFromObject(obj, toFull);
    auto visible = box & imageRect;
    if (visible.empty()) return false;

    // 裁图只做平移和旋转。框中心随裁图变换，宽高不变，角度相加（弧度）。
    const bool rotated = obj.withAngle || obj.bbox.size() == 5;
    const double cropAngle = std::atan2(toFull(1, 0), toFull(0, 0));
    if (rotated || cropAngle != 0) {
        const double angle = cropAngle + (rotated ? demo2::objectAngle(obj) : 0);
        const double cx = box.x + box.width / 2, cy = box.y + box.height / 2;
        const double w = obj.bbox[2], h = obj.bbox[3];
        if (box.x >= 0 && box.y >= 0 && box.br().x <= imageRect.width && box.br().y <= imageRect.height) {
            obj.bbox = {cx, cy, w, h};
            obj.withAngle = true;
            obj.angle = float(angle);
            obj.area = float(w * h);
            return true;
        }

        // 旋转框越界时，取实际相交区域的水平框，排除只落在补黑区的结果。
        const cv::RotatedRect rotatedBox({float(cx), float(cy)}, {float(w), float(h)}, float(angle * 180 / CV_PI));
        const cv::RotatedRect imageBox({float(imageRect.width / 2), float(imageRect.height / 2)},
            {float(imageRect.width), float(imageRect.height)}, 0);
        std::vector<cv::Point2f> points;
        cv::rotatedRectangleIntersection(rotatedBox, imageBox, points);
        if (points.size() < 3) return false;
        visible &= cv::Rect2d(cv::boundingRect(points));
    }
    obj.bbox = {visible.x, visible.y, visible.width, visible.height};
    obj.withAngle = false;
    obj.angle = -100;
    obj.area = float(visible.area());
    return true;
}

}  // namespace

MainWindow::MainWindow(QWidget* parent) : QMainWindow(parent) {
    setupUi();
    restoreSettings();
}

MainWindow::~MainWindow() {
    // 直接退出事件循环时也要等后台任务结束，才能销毁模型和窗口。
    if (worker_.joinable()) worker_.join();
}

void MainWindow::closeEvent(QCloseEvent* event) {
    if (worker_.joinable()) {
        event->ignore();
        QMessageBox::information(this, "提示", "请等待模型加载或推理完成后再关闭。");
        return;
    }
    saveSettings();
    releaseModels();
    dlcv_infer::Utils::FreeAllModels();
    QMainWindow::closeEvent(event);
}

void MainWindow::setupUi() {
    setWindowTitle("C++测试程序4");
    setMinimumSize(1200, 950);

    auto* centralWidget = new QWidget(this);
    auto* rootLayout = new QVBoxLayout(centralWidget);
    rootLayout->setContentsMargins(12, 12, 12, 12);
    rootLayout->setSpacing(8);

    // 加载和推理期间只禁用输入区，仍可缩放图片、查看日志。
    controls_ = new QWidget(centralWidget);
    auto* controlsLayout = new QVBoxLayout(controls_);
    controlsLayout->setContentsMargins(0, 0, 0, 0);
    controlsLayout->setSpacing(8);
    auto* pathGrid = new QGridLayout();
    pathGrid->setSpacing(8);
    pathGrid->setColumnStretch(1, 1);

    auto makeButton = [this](const QString& text, int width) {
        auto* button = new QPushButton(text, controls_);
        button->setMinimumWidth(width);
        button->setFixedHeight(34);
        return button;
    };
    auto addPathRow = [&](int row, const QString& label, bool isImage = false) {
        auto* edit = new QLineEdit(controls_);
        edit->setPlaceholderText("请选择" + label + "路径");
        edit->setMinimumHeight(34);
        auto* browse = makeButton("浏览...", 90);
        auto* run = makeButton(isImage ? "执行推理" : "加载模型", 120);
        pathGrid->addWidget(new QLabel(isImage ? "图片路径" : label), row, 0);
        pathGrid->addWidget(edit, row, 1);
        pathGrid->addWidget(browse, row, 2);
        pathGrid->addWidget(run, row, 3);

        // 选好文件后，执行与右侧按钮相同的操作。
        auto execute = [this, edit, isImage] {
            if (isImage) onInfer();
            else onLoadModels(edit);
        };
        connect(run, &QPushButton::clicked, this, execute);
        connect(browse, &QPushButton::clicked, this, [this, edit, label, execute, isImage] {
            const QString filter = isImage
                ? "图片文件 (*.jpg *.jpeg *.png *.bmp *.gif *.tiff *.tif);;所有文件 (*.*)"
                : "AI模型 (*.dvt *.dvo *.dvst *.dvso)";
            const auto path = QFileDialog::getOpenFileName(this, "选择" + label, edit->text().trimmed(), filter);
            if (path.isEmpty()) return;
            if (!isImage && path.endsWith(".dvsp", Qt::CaseInsensitive)) {
                QMessageBox::information(this, "提示", "不支持 .dvsp 模型。");
                return;
            }
            edit->setText(path);
            execute();
        });
        return edit;
    };
    editDetectModelPath_ = addPathRow(0, "元件检测模型");
    editRecognizeModelPath_ = addPathRow(1, "元件识别模型");
    editImagePath_ = addPathRow(2, "图片", true);

    // 路径变更后，不能再用旧模型推理。
    connect(editDetectModelPath_, &QLineEdit::textChanged, this, [this] { detectModel_.reset(); });
    connect(editRecognizeModelPath_, &QLineEdit::textChanged, this, [this] { recognizeModel_.reset(); });

    spinExpandPercent_ = new QSpinBox(controls_);
    spinExpandPercent_->setRange(0, 100);
    spinExpandPercent_->setSuffix("%");
    spinExpandPercent_->setMinimumHeight(34);
    spinExpandMax_ = new QSpinBox(controls_);
    spinExpandMax_->setRange(0, 1000);
    spinExpandMax_->setSuffix("px");
    spinExpandMax_->setToolTip("0 表示不限制外扩像素数");
    spinExpandMax_->setMinimumHeight(34);

    auto* release = makeButton("释放模型", 120);
    auto* loadAll = makeButton("一键加载两个模型", 190);
    auto* info = makeButton("获取模型信息", 150);
    connect(release, &QPushButton::clicked, this, [this] {
        releaseModels();
        outputText_->setPlainText("模型已释放");
    });
    connect(loadAll, &QPushButton::clicked, this, [this] { onLoadModels(); });
    connect(info, &QPushButton::clicked, this, &MainWindow::onGetModelInfo);

    auto* paramRow = new QHBoxLayout();
    paramRow->setSpacing(8);
    paramRow->addWidget(new QLabel("百分比外扩", this));
    paramRow->addWidget(spinExpandPercent_);
    paramRow->addWidget(new QLabel("外扩最大值", this));
    paramRow->addWidget(spinExpandMax_);
    paramRow->addWidget(release);
    paramRow->addWidget(loadAll);
    paramRow->addWidget(info);
    paramRow->addStretch(1);

    progressBar_ = new QProgressBar(this);
    labelStatus_ = new QLabel(this);
    setStatus("空闲", 0);
    auto* progressRow = new QHBoxLayout();
    progressRow->setSpacing(8);
    progressRow->addWidget(new QLabel("推理进度", this));
    progressRow->addWidget(progressBar_, 1);
    progressRow->addWidget(labelStatus_, 1);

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

    controlsLayout->addLayout(pathGrid);
    controlsLayout->addLayout(paramRow);
    rootLayout->addWidget(controls_);
    rootLayout->addLayout(progressRow);
    rootLayout->addWidget(splitter, 1);
    setCentralWidget(centralWidget);
}

void MainWindow::restoreSettings() {
    editDetectModelPath_->setText(settings_.value("LastDetectModelPath").toString());
    editRecognizeModelPath_->setText(settings_.value("LastRecognizeModelPath").toString());
    editImagePath_->setText(settings_.value("LastImagePath").toString());
    spinExpandPercent_->setValue(settings_.value("CropExpandPercent", 10).toInt());
    spinExpandMax_->setValue(settings_.value("CropExpandMax", 32).toInt());
    if (settings_.contains("Geometry")) {
        restoreGeometry(settings_.value("Geometry").toByteArray());
        restoreState(settings_.value("WindowState").toByteArray());
    } else if (QScreen* screen = QGuiApplication::primaryScreen()) {
        move(screen->availableGeometry().center() - rect().center());
    }
}

void MainWindow::saveSettings() {
    settings_.setValue("Geometry", saveGeometry());
    settings_.setValue("WindowState", saveState());
    settings_.setValue("LastDetectModelPath", editDetectModelPath_->text().trimmed());
    settings_.setValue("LastRecognizeModelPath", editRecognizeModelPath_->text().trimmed());
    settings_.setValue("LastImagePath", editImagePath_->text().trimmed());
    settings_.setValue("CropExpandPercent", spinExpandPercent_->value());
    settings_.setValue("CropExpandMax", spinExpandMax_->value());
}

void MainWindow::setStatus(const QString& text, int percent) {
    progressBar_->setValue(percent);
    labelStatus_->setText(QString("%1% %2").arg(percent).arg(text));
}

void MainWindow::startTask(std::function<void()> task) {
    saveSettings();
    controls_->setEnabled(false);
    outputText_->clear();
    // 加载与推理共用一个后台线程。主线程回收它后，才允许换模型或再次推理。
    worker_ = std::thread([this, task = std::move(task)] {
        try {
            task();
        } catch (const std::exception& ex) {
            const auto error = dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what());
            QMetaObject::invokeMethod(this, [this, error] {
                outputText_->appendPlainText("执行失败：" + error);
                setStatus("失败", 0);
            });
        }
        QMetaObject::invokeMethod(this, [this] {
            worker_.join();
            controls_->setEnabled(true);
        });
    });
}

void MainWindow::onLoadModels(QLineEdit* single) {
    // 单独加载只替换所选模型，一键加载按检测、识别的顺序执行。
    const bool loadDetect = !single || single == editDetectModelPath_;
    const bool loadRecognize = !single || single == editRecognizeModelPath_;
    const QString detectPath = editDetectModelPath_->text().trimmed();
    const QString recognizePath = editRecognizeModelPath_->text().trimmed();
    const auto valid = [](const QString& path) {
        return QFileInfo(path).isFile() && !path.endsWith(".dvsp", Qt::CaseInsensitive);
    };
    if (loadDetect && !valid(detectPath)) {
        QMessageBox::information(this, "提示", "请先选择有效的元件检测模型文件。");
        return;
    }
    if (loadRecognize && !valid(recognizePath)) {
        QMessageBox::information(this, "提示", "请先选择有效的元件识别模型文件。");
        return;
    }

    if (loadDetect) detectModel_.reset();
    if (loadRecognize) recognizeModel_.reset();
    setStatus("加载模型", 0);
    startTask([this, loadDetect, loadRecognize, detectPath, recognizePath] {
        auto report = [this](const QString& message) {
            QMetaObject::invokeMethod(this, [this, message] { outputText_->appendPlainText(message); });
        };
        auto load = [&](const QString& name, const QString& path) {
            report(QString("开始加载%1：%2").arg(name, path));
            const auto start = Clock::now();
            auto model = std::make_unique<dlcv_infer::Model>(path.toStdWString(), kDeviceId);
            const double seconds = std::chrono::duration<double>(Clock::now() - start).count();
            report(QString("%1加载完成，耗时 %2 秒").arg(name).arg(seconds, 0, 'f', 2));
            return model;
        };
        const auto start = Clock::now();
        if (loadDetect) detectModel_ = load("元件检测模型", detectPath);
        if (loadRecognize) recognizeModel_ = load("元件识别模型", recognizePath);
        if (loadDetect && loadRecognize) {
            const double seconds = std::chrono::duration<double>(Clock::now() - start).count();
            report(QString("两个模型加载完成，总耗时 %1 秒").arg(seconds, 0, 'f', 2));
        }
        report(cuda_memory::describe(kDeviceId));
        QMetaObject::invokeMethod(this, [this] { setStatus("加载完成", 100); });
    });
}

void MainWindow::releaseModels() {
    detectModel_.reset();
    recognizeModel_.reset();
}

void MainWindow::onGetModelInfo() {
    QString text = cuda_memory::describe(kDeviceId) + "\n";
    auto appendInfo = [&text](const QString& name, dlcv_infer::Model* model) {
        if (model == nullptr) {
            text += QString("%1: 未加载\n").arg(name);
            return;
        }
        text += QString("%1信息:\n").arg(name);
        try {
            text += QString::fromUtf8(model->GetModelInfo().dump(2).c_str()) + "\n\n";
        } catch (const std::exception& ex) {
            text += QString("读取模型信息失败: %1\n\n").arg(dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()));
        }
    };
    appendInfo("元件检测模型", detectModel_.get());
    appendInfo("元件识别模型", recognizeModel_.get());
    outputText_->setPlainText(text);
}

void MainWindow::onInfer() {
    if (!detectModel_ || !recognizeModel_) {
        QMessageBox::information(this, "提示", !detectModel_ ? "请先加载元件检测模型。" : "请先加载元件识别模型。");
        return;
    }
    const QString path = editImagePath_->text().trimmed();
    if (!QFileInfo(path).isFile()) {
        QMessageBox::information(this, "提示", "请先选择有效图片。");
        return;
    }

    const int percent = spinExpandPercent_->value();
    const int maxPixels = spinExpandMax_->value();
    setStatus("准备推理", 0);
    startTask([this, path, percent, maxPixels] {
        QFile file(path);
        if (!file.open(QIODevice::ReadOnly)) throw std::runtime_error("无法打开图片。");
        QByteArray bytes = file.readAll();
        if (bytes.isEmpty()) throw std::runtime_error("图片文件为空。");
        const cv::Mat encoded(1, int(bytes.size()), CV_8U, bytes.data());
        const cv::Mat bgr = cv::imdecode(encoded, cv::IMREAD_UNCHANGED);
        if (bgr.empty()) throw std::runtime_error("图片解码失败。");

        // 在后台线程持有原图，直到所有裁图推理结束。灰度图不需要交换通道。
        cv::Mat rgb;
        if (bgr.channels() == 1) rgb = bgr;
        else cv::cvtColor(bgr, rgb, bgr.channels() == 4 ? cv::COLOR_BGRA2RGB : cv::COLOR_BGR2RGB);

        const auto start = Clock::now();
        auto result = runPipeline(rgb, percent, maxPixels);
        const double totalMs = std::chrono::duration<double, std::milli>(Clock::now() - start).count();

        // 所有批次已按目标顺序汇总，回到主线程一次性显示原图、结果框和统计。
        QMetaObject::invokeMethod(this, [this, bgr, result = std::move(result), totalMs] {
            showResult(bgr, result, totalMs);
        });
    });
}

void MainWindow::showResult(const cv::Mat& bgr, const PipelineResult& result, double totalMs) {
    imageViewer_->setImageAndResults(bgr, result.objects);
    QString text = cuda_memory::describe(kDeviceId) + "\n";
    text += "图片: " + editImagePath_->text().trimmed() + "\n";
    text += "元件检测模型: " + editDetectModelPath_->text().trimmed() + "\n";
    text += "元件识别模型: " + editRecognizeModelPath_->text().trimmed() + "\n";
    text += "百分比外扩: " + spinExpandPercent_->text() + "\n";
    text += "外扩最大值: " + spinExpandMax_->text() + "\n";
    text += QString("元件检测模型目标数: %1\n有效裁图数: %2\n").arg(result.detectCount).arg(result.cropCount);
    text += QString("元件识别模型结果数: %1\n保留检测框数: %2\n最终结果数: %3\n")
        .arg(result.objects.size() - result.fallbackCount).arg(result.fallbackCount).arg(result.objects.size());
    text += QString("元件检测耗时: %1 ms\n元件识别耗时: %2 ms\n总推理耗时: %3 ms\n\n")
        .arg(result.detectMs, 0, 'f', 2).arg(result.recognizeMs, 0, 'f', 2).arg(totalMs, 0, 'f', 2);
    if (result.objects.empty()) text += "未检测到结果。\n";
    int index = 0;
    for (const auto& obj : result.objects) {
        text += QString("[%1] %2  score=%3  %4\n").arg(++index)
            .arg(dlcv_qt_encoding::decodeCategoryName(obj.categoryName))
            .arg(obj.score, 0, 'f', 2).arg(formatLocation(obj));
    }
    if (!result.logs.isEmpty()) {
        text += "\n日志:\n" + result.logs.join('\n') + '\n';
    }
    outputText_->setPlainText(text);
    setStatus(result.logs.isEmpty() ? "完成" : "完成，请查看日志", 100);
}

MainWindow::PipelineResult MainWindow::runPipeline(const cv::Mat& fullImageRgb, int expandPercent, int expandMax) {
    PipelineResult result;
    const nlohmann::json params = {{"with_mask", false}};
    auto progress = [this](const QString& stage, int percent) {
        QMetaObject::invokeMethod(this, [this, stage, percent] { setStatus(stage, percent); });
    };

    // 模型 1 直接推理整张原图，滑窗和合并都在模型内部完成。
    progress("元件检测模型推理", 10);
    const auto start = Clock::now();
    auto detected = detectModel_->Infer(fullImageRgb, params);
    result.detectMs = std::chrono::duration<double, std::milli>(Clock::now() - start).count();
    if (detected.sampleResults.empty()) return result;
    auto& targets = detected.sampleResults.front().results;
    result.detectCount = int(targets.size());

    // 每张裁图记住对应的检测框和回到原图的变换。
    progress("裁剪目标区域", 35);
    const cv::Rect2d imageRect(0, 0, fullImageRgb.cols, fullImageRgb.rows);
    struct Crop {
        const ObjectResult* target;
        cv::Matx23d toFull;
    };
    struct Batch {
        std::vector<cv::Mat> images;
        std::vector<Crop> crops;
        std::vector<dlcv_infer::SampleResult> samples;
        QString error;
    };
    constexpr int batchSize = 16;
    std::vector<Batch> batches;
    for (auto& target : targets) {
        cv::Matx23d toFull;
        auto roi = cropTargetRoi(fullImageRgb, target, expandPercent, expandMax, toFull);
        if (roi.empty()) continue;
        if (!mapBoxToImage(target, cv::Matx23d::eye(), imageRect)) continue;
        if (batches.empty() || batches.back().images.size() == batchSize) batches.emplace_back();
        batches.back().images.push_back(std::move(roi));
        batches.back().crops.push_back({&target, toFull});
        ++result.cropCount;
    }
    if (result.cropCount < result.detectCount) {
        result.logs << QString("跳过无效框或空裁图 %1 个。").arg(result.detectCount - result.cropCount);
    }

    // 模型 2 多线程调用 InferBatch。每个线程只写自己的批次，进度按完成顺序发送。
    const auto recognizeStart = Clock::now();
    const int batchCount = int(batches.size());
    int finished = 0;
    std::mutex progressMutex;
    demo2::RunModelTasks(batchCount, [&](int index) {
        auto& batch = batches[index];
        try {
            batch.samples = recognizeModel_->InferBatch(batch.images, params).sampleResults;
        } catch (const std::exception& ex) {
            batch.error = QString("第 %1 批识别失败，保留检测框：%2")
                .arg(index + 1).arg(dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()));
        }
        std::lock_guard<std::mutex> lock(progressMutex);
        ++finished;
        progress(QString("元件识别模型推理 %1/%2").arg(finished).arg(batchCount), 45 + 50 * finished / batchCount);
    });
    result.recognizeMs = std::chrono::duration<double, std::milli>(Clock::now() - recognizeStart).count();

    // 等所有线程结束，再按裁图顺序把模型 2 的框映射回原图。
    for (auto& batch : batches) {
        if (!batch.error.isEmpty()) {
            result.logs << batch.error;
        } else if (batch.samples.size() < batch.crops.size()) {
            result.logs << QString("模型 2 返回样本数不足（%1/%2），缺失目标保留检测框。")
                .arg(batch.samples.size()).arg(batch.crops.size());
        }
        // 缺失的样本按空结果处理，避免后续目标错位或越界。
        batch.samples.resize(batch.crops.size(), dlcv_infer::SampleResult({}));
        for (size_t i = 0; i < batch.crops.size(); ++i) {
            const auto& crop = batch.crops[i];
            const auto& target = *crop.target;
            const size_t before = result.objects.size();
            for (auto& obj : batch.samples[i].results) {
                if (obj.withBbox) {
                    if (!mapBoxToImage(obj, crop.toFull, imageRect)) continue;
                } else {
                    // 分类和文字识别没有自己的框，沿用模型 1 的位置和角度。
                    if (obj.categoryName.empty()) continue;
                    obj.bbox = target.bbox;
                    obj.withBbox = true;
                    obj.withAngle = target.withAngle;
                    obj.angle = target.angle;
                    obj.area = target.area;
                }
                result.objects.push_back(std::move(obj));
            }
            // 批次失败、缺少样本或没有有效结果时，每个目标只保留一次检测框。
            if (result.objects.size() == before) {
                result.objects.push_back(target);
                ++result.fallbackCount;
            }
        }
    }
    return result;
}
