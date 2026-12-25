#pragma once

#include <functional>
#include <memory>
#include <thread>
#include <vector>

#include <QMainWindow>
#include <QSettings>
#include <QStringList>

#include "dlcv_infer.h"

class ImageViewerWidget;
class QCloseEvent;
class QLabel;
class QLineEdit;
class QPlainTextEdit;
class QProgressBar;
class QSpinBox;

class MainWindow : public QMainWindow {
public:
    explicit MainWindow(QWidget* parent = nullptr);
    ~MainWindow() override;

protected:
    void closeEvent(QCloseEvent* event) override;

private:
    struct PipelineResult {
        std::vector<dlcv_infer::ObjectResult> objects;
        QStringList logs;
        int detectCount = 0;
        int cropCount = 0;
        int recognizeCount = 0;
        double detectMs = 0;
        double recognizeMs = 0;
    };

    void setupUi();
    void restoreSettings();
    void saveSettings();
    void setStatus(const QString& text, int percent);
    void startTask(std::function<void()> task);
    void onLoadModels(QLineEdit* single = nullptr);
    void releaseModels();
    void onGetModelInfo();
    void onInfer();
    void showResult(const cv::Mat& bgr, const PipelineResult& result, double totalMs);
    PipelineResult runPipeline(const cv::Mat& fullImageRgb, int expandPercent, int expandMax);

    static constexpr int kDeviceId = 0;
    std::unique_ptr<dlcv_infer::Model> detectModel_;
    std::unique_ptr<dlcv_infer::Model> recognizeModel_;
    std::thread worker_;
    QSettings settings_{"dlcv", "DlcvDemoQt4"};

    QWidget* controls_ = nullptr;
    QLineEdit* editDetectModelPath_ = nullptr;
    QLineEdit* editRecognizeModelPath_ = nullptr;
    QLineEdit* editImagePath_ = nullptr;
    QSpinBox* spinExpandPercent_ = nullptr;
    QSpinBox* spinExpandMax_ = nullptr;
    QProgressBar* progressBar_ = nullptr;
    QLabel* labelStatus_ = nullptr;
    QPlainTextEdit* outputText_ = nullptr;
    ImageViewerWidget* imageViewer_ = nullptr;
};
