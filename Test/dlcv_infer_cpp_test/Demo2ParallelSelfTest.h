#pragma once

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <iostream>
#include <limits>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#include "../../dlcv_infer_cpp_qt_demo2/ParallelInference.h"
#include "../../dlcv_infer_cpp_qt_demo2/Demo2PipelineUtils.h"

inline void RunDemo2PipelineGeometrySelfTest() {
    auto check = [](bool ok, const char* message) {
        if (!ok) throw std::runtime_error(message);
    };
    auto detection = [](const char* name, std::vector<double> box, float angle = 0, float score = 0.9f) {
        dlcv_infer::ObjectResult obj(0, name, score, 0, box, false, {}, true, true, angle);
        return demo2::ExtractDetection{obj, demo2::getAabbFromObject(obj)};
    };
    const float quarter = static_cast<float>(CV_PI / 2);
    const auto vertical = detection("IC0", {500, 400, 200, 100}, quarter);
    check(cv::norm(vertical.mergeAabb.tl() - cv::Point2d(450, 300)) < 0.001, "旋转框左上角错误");
    const auto diagonal = detection("IC90", {50, 50, 100, 40}, quarter / 2);
    check(std::abs(diagonal.mergeAabb.width - 140 * std::sqrt(0.5)) < 0.001, "斜框投影错误");

    // A 与 B、B 与 C 重叠，不能用 A 和 B 的并集吞并 C。
    std::vector<demo2::ExtractDetection> items{vertical, detection("IC90", {570, 400, 200, 100}, -quarter),
        detection("IC0", {640, 400, 200, 100}, quarter), detection("R0", {500, 400, 100, 200})};
    demo2::mergeExtractResults(items);
    check(items.size() == 3 && items[1].objectResult.bbox[0] == 640, "链式吞并或误删异类完整框");

    auto strip = detection("Other270", {510, 400, 20, 190});
    strip.touchesInternalWindowEdge = demo2::touchesInternalWindowEdge(strip.mergeAabb, {500, 0, 500, 900}, 1000, 900);
    check(strip.touchesInternalWindowEdge && !demo2::touchesInternalWindowEdge(
        {0, 0, 100, 100}, {0, 0, 500, 500}, 1000, 900), "内部滑窗边界判定错误");
    items = {strip, vertical, detection("IC270", {500, 400, 100, 200})};
    demo2::mergeExtractResults(items);
    check(items.size() == 1 && items.front().objectResult.categoryName == "IC0", "截断窄条或跨角度重复");

    items.clear();
    for (float score : {0.5f, 0.5000007f, 0.5000014f, std::numeric_limits<float>::quiet_NaN()})
        items.push_back(detection("IC", {20, 20, 10, 10}, 0, score));
    demo2::mergeExtractResults(items);
    check(items.size() == 1 && items.front().objectResult.score == 0.5000014f, "近似分数排序错误");

    cv::Mat image = cv::Mat::zeros(900, 1000, CV_8U);
    image.at<uchar>(360, 520) = 255;
    cv::Matx23d toFull;
    auto roi = demo2::cropAndRotate(image, vertical, 0, toFull);
    check(roi.size() == cv::Size(120, 240) && roi.at<uchar>(80, 80) == 255, "重复旋转或外扩错误");
    const auto box = demo2::getAabbFromObject(detection("pin", {80, 80, 20, 20}).objectResult, toFull);
    check(cv::norm(box.tl() - cv::Point2d(510, 350)) < 0.001, "检测框回映射偏移");
    roi = demo2::cropAndRotate(image, vertical, -1, toFull);
    check(roi.size() == cv::Size(240, 120) && roi.at<uchar>(39, 80) == 255, "无后缀裁图方向错误");
    roi = demo2::cropAndRotate(image, detection("IC", {500, 400, 500, 100}), -1, toFull);
    check(roi.size() == cv::Size(564, 120) && roi.data == image.ptr(340) + 218, "水平裁图应限制外扩并复用原图");
    std::cout << "测试程序2合并与裁图几何自测通过" << std::endl;
}

inline int RunDemo2ParallelSelfTest() {
    using demo2::RunModelTasks;
    try {
        const auto check = [](bool condition, const char* message) {
            if (!condition) throw std::runtime_error(message);
        };
        const auto caller = std::this_thread::get_id();
        const std::vector<int> serial{0, 1, 2, 3, 4, 5, 6, 7, 8};
        RunModelTasks(0, [&](int) { throw std::runtime_error("空任务不应执行"); });
        RunModelTasks(1, [&](int index) {
            check(index == 0 && std::this_thread::get_id() == caller, "任务数须限制实际线程数");
        });

        struct ActiveWork {
            std::atomic<int>& active;
            explicit ActiveWork(std::atomic<int>& count) : active(count) { ++active; }
            ~ActiveWork() { --active; }
        };
        {
            constexpr int threadCount = 4;
            std::atomic<int> active{0};
            std::atomic<int> peak{0};
            std::mutex mutex;
            std::condition_variable ready;
            int arrived = 0;
            std::vector<int> results(67, -1);
            RunModelTasks(static_cast<int>(results.size()), [&](int index) {
                ActiveWork work(active);
                const int current = active.load();
                int observed = peak.load();
                while (observed < current && !peak.compare_exchange_weak(observed, current)) {}
                if (index < threadCount) {
                    std::unique_lock<std::mutex> lock(mutex);
                    ++arrived;
                    ready.notify_all();
                    if (!ready.wait_for(lock, std::chrono::seconds(5), [&]() { return arrived == threadCount; })) {
                        throw std::runtime_error("工作线程未能同时进入任务");
                    }
                }
                results[static_cast<size_t>(index)] = index * 3 + 7;
            });
            check(active.load() == 0 && peak.load() == threadCount, "实际并发数量错误或工作线程未结束");
            for (int index = 0; index < static_cast<int>(results.size()); ++index) {
                check(results[static_cast<size_t>(index)] == index * 3 + 7, "并行结果未按原索引保存");
            }
        }

        {
            std::mutex mutex;
            std::condition_variable ready;
            bool secondDone = false;
            std::vector<int> completionOrder;
            std::vector<int> results(9, -1);
            RunModelTasks(static_cast<int>(results.size()), [&](int index) {
                std::unique_lock<std::mutex> lock(mutex);
                if (index == 0 && !ready.wait_for(lock, std::chrono::seconds(5), [&]() { return secondDone; })) {
                    throw std::runtime_error("第二个任务未完成");
                }
                results[static_cast<size_t>(index)] = index;
                completionOrder.push_back(index);
                if (index == 1) {
                    secondDone = true;
                    ready.notify_all();
                }
            });
            check(std::find(completionOrder.begin(), completionOrder.end(), 1) < std::find(completionOrder.begin(), completionOrder.end(), 0), "测试须覆盖完成顺序变化");
            check(results == serial, "完成顺序变化影响了原输入顺序");
        }

        {
            std::atomic<int> active{0};
            std::atomic<bool> otherFinished{false};
            std::atomic<int> started{0};
            std::mutex mutex;
            std::condition_variable ready;
            int arrived = 0;
            bool caught = false;
            try {
                RunModelTasks(20, [&](int index) {
                    ActiveWork work(active);
                    ++started;
                    {
                        std::unique_lock<std::mutex> lock(mutex);
                        ++arrived;
                        ready.notify_all();
                        if (!ready.wait_for(lock, std::chrono::seconds(5), [&]() { return arrived >= 4; })) {
                            throw std::runtime_error("异常测试工作线程未就绪");
                        }
                    }
                    if (index == 0) throw std::logic_error("预期的任务异常");
                    std::this_thread::sleep_for(std::chrono::milliseconds(20));
                    otherFinished.store(true);
                });
            } catch (const std::logic_error& error) {
                caught = std::string(error.what()) == "预期的任务异常";
            }
            check(caught && active.load() == 0 && otherFinished.load(), "须等待其他工作线程结束后抛出实际异常");
        }
        RunDemo2PipelineGeometrySelfTest();
        std::cout << "测试程序2外层并发测试通过" << std::endl;
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "测试程序2外层并发测试失败: " << error.what() << std::endl;
        return 1;
    }
}
