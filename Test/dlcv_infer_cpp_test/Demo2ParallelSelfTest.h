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
    const auto check = [](bool condition, const char* message) {
        if (!condition) throw std::runtime_error(message);
    };
    const auto nearVal = [](double a, double b, double tol = 1e-3) {
        return std::abs(a - b) <= tol;
    };

    // 1. 旋转框真实外接矩形（±90° 竖向长框不得误算为横向宽框）
    {
        const dlcv_infer::ObjectResult verticalIc(
            0, "IC0", 0.96f, 0.0f, {6000.0, 2500.0, 980.0, 440.0},
            false, cv::Mat(), true, true, static_cast<float>(CV_PI / 2.0));
        const cv::Rect2d aabb = demo2::getAabbFromObject(verticalIc);
        check(nearVal(aabb.width, 440.0, 0.5) && nearVal(aabb.height, 980.0, 0.5),
              "90度旋转框外接矩形宽高错误");
        check(nearVal(aabb.x, 6000.0 - 220.0, 0.5) && nearVal(aabb.y, 2500.0 - 490.0, 0.5),
              "90度旋转框外接矩形原点错误");

        const dlcv_infer::ObjectResult diagBox(
            0, "R0", 0.9f, 0.0f, {100.0, 100.0, 100.0, 40.0},
            false, cv::Mat(), true, true, static_cast<float>(CV_PI / 4.0));
        const cv::Rect2d diagAabb = demo2::getAabbFromObject(diagBox);
        const double expected = (100.0 + 40.0) * std::sqrt(0.5);
        check(nearVal(diagAabb.width, expected, 0.5) && nearVal(diagAabb.height, expected, 0.5),
              "45度旋转框外接矩形宽高错误");
    }

    // 2. 防链式吞并：14 个间距 406px 的竖向 IC（均带 ±90° 旋转框）全部保留
    {
        std::vector<demo2::ExtractDetection> dets;
        for (int i = 0; i < 14; ++i) {
            const double cx = 4000.0 + i * 406.0;
            const float ang = static_cast<float>((i % 2 == 0) ? (CV_PI / 2.0) : (-CV_PI / 2.0));
            const dlcv_infer::ObjectResult obj(
                0, "IC0", 0.96f, 0.0f, {cx, 2545.0, 980.0, 440.0},
                false, cv::Mat(), true, true, ang);
            demo2::ExtractDetection d;
            d.objectResult = obj;
            d.mergeAabb = demo2::getAabbFromObject(obj);
            d.order = i;
            d.touchesInternalWindowEdge = false;
            dets.push_back(std::move(d));
        }
        const auto merged = demo2::mergeExtractResults(dets);
        check(merged.size() == 14, "相邻竖向旋转目标不应被链式吞并");
    }

    // 3. 跨角度去重 + 滑窗内部截断边优先抑制 + 外边缘不误判
    {
        const cv::Rect winA(4608, 1536, 2560, 2560);
        const cv::Rect winB(6144, 1536, 2560, 2560);
        const cv::Rect winEdge(0, 0, 2560, 2560);
        const dlcv_infer::ObjectResult edgeOk(
            0, "R0", 0.95f, 0.0f, {100.0, 100.0, 200.0, 200.0}, false, cv::Mat(), true, true, 0.0f);
        check(!demo2::touchesInternalWindowEdge(demo2::getAabbFromObject(edgeOk), winEdge, 10617, 8867),
              "整图外边界不应判定为内部滑窗截断边");

        // 截断窄条先出现且带不同角度后缀（IC270），完整框后出现（IC0）
        const dlcv_infer::ObjectResult cutStrip(
            0, "IC270", 0.92f, 0.0f, {6230.0, 2545.0, 170.0, 950.0},
            false, cv::Mat(), true, true, 0.0f);
        const dlcv_infer::ObjectResult fullIc(
            0, "IC0", 0.96f, 0.0f, {6235.0, 2545.0, 440.0, 1020.0},
            false, cv::Mat(), true, true, 0.0f);
        const dlcv_infer::ObjectResult otherAngleIc(
            0, "IC270", 0.95f, 0.0f, {6236.0, 2546.0, 1018.0, 438.0},
            false, cv::Mat(), true, true, static_cast<float>(CV_PI / 2.0));
        // 滑窗截断且误分类为不同基础类别的窄条也应被完整框吸收
        const dlcv_infer::ObjectResult cutWrongCat(
            0, "Other270", 0.88f, 0.0f, {6230.0, 2545.0, 170.0, 900.0},
            false, cv::Mat(), true, true, 0.0f);

        std::vector<demo2::ExtractDetection> dets;
        auto pushDet = [&](const dlcv_infer::ObjectResult& obj, const cv::Rect& win, int order) {
            demo2::ExtractDetection d;
            d.objectResult = obj;
            d.mergeAabb = demo2::getAabbFromObject(obj);
            d.order = order;
            d.touchesInternalWindowEdge = demo2::touchesInternalWindowEdge(d.mergeAabb, win, 10617, 8867);
            dets.push_back(std::move(d));
        };
        pushDet(cutStrip, winB, 0);
        pushDet(cutWrongCat, winB, 1);
        pushDet(fullIc, winA, 2);
        pushDet(otherAngleIc, winA, 3);

        check(dets[0].touchesInternalWindowEdge && !dets[2].touchesInternalWindowEdge,
              "内部滑窗截断边判定错误");
        const auto merged = demo2::mergeExtractResults(dets);
        check(merged.size() == 1, "跨角度与截断窄条应合并为单一目标");
        check(merged[0].objectResult.categoryName == "IC0" && !merged[0].touchesInternalWindowEdge,
              "合并代表应优先保留未截断的完整目标");
    }

    // 4. 防双重旋转 + 10%/32px 外扩 + 仿射逆映射往返精度
    {
        double ew = 0.0, eh = 0.0;
        demo2::computeCropExpand(100.0, 500.0, ew, eh);
        check(nearVal(ew, 10.0) && nearVal(eh, 32.0), "外扩比例或32像素上限错误");

        const dlcv_infer::ObjectResult rot90(
            0, "IC0", 0.96f, 0.0f, {500.0, 400.0, 200.0, 100.0},
            false, cv::Mat(), true, true, static_cast<float>(CV_PI / 2.0));
        check(demo2::computeRemainingRightAngle(0, true, rot90) == 270, "IC0配90度旋转框应补转270度消去重复旋转");
        check(demo2::computeRemainingRightAngle(270, true, rot90) == 180, "IC270配90度旋转框应补转180度");
        check(demo2::computeRemainingRightAngle(0, false, rot90) == 0, "无直角后缀时不应额外旋转");

        cv::Mat canvas = cv::Mat::zeros(900, 1000, CV_8UC3);
        cv::Mat roi;
        std::vector<double> fullToCrop;
        demo2::computeCropExpand(200.0, 100.0, ew, eh);
        check(demo2::tryBuildRotatedCrop(canvas, rot90, ew, eh, roi, fullToCrop), "旋转裁图失败");
        check(roi.cols == 240 && roi.rows == 120, "10%外扩后的旋转裁图尺寸错误");

        const int remAng = demo2::computeRemainingRightAngle(0, true, rot90);
        const cv::Mat norm = demo2::rotateRoiByRightAngle(roi, remAng);
        check(norm.cols == 120 && norm.rows == 240, "纠偏后尺寸应恢复竖向120x240");

        int dstW = 0, dstH = 0;
        const auto cropToNorm = demo2::buildRightAngleAffine(roi.cols, roi.rows, remAng, dstW, dstH);
        const auto fullToNorm = demo2::composeAffine(cropToNorm, fullToCrop);
        const auto normToFull = demo2::composeAffine(
            demo2::invertAffine2x3(fullToCrop), demo2::invertAffine2x3(cropToNorm));

        const cv::Point2d origPt(520.0, 360.0);
        const cv::Point2d normPt = demo2::applyAffine(fullToNorm, origPt);
        const dlcv_infer::ObjectResult localBox(
            0, "pin", 0.9f, 400.0f, {normPt.x - 10.0, normPt.y - 10.0, 20.0, 20.0},
            false, cv::Mat(), true, false, -100.0f);
        dlcv_infer::ObjectResult mapped(0, "", 0.0f, 0.0f, {}, false, cv::Mat());
        check(demo2::tryMapObjectToFull(localBox, normToFull, mapped), "局部检测框回映射失败");
        const double mappedCx = mapped.bbox[0] + mapped.bbox[2] / 2.0;
        const double mappedCy = mapped.bbox[1] + mapped.bbox[3] / 2.0;
        check(nearVal(mappedCx, origPt.x, 1e-3) && nearVal(mappedCy, origPt.y, 1e-3),
              "仿射回映射中心点存在偏移");
    }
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
