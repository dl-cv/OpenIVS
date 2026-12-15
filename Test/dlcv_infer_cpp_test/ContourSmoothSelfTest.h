#pragma once

#include <cmath>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#include "opencv2/imgproc.hpp"

#include "flow/BaseModule.h"
#include "flow/FlowGraphModel.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"

namespace dlcv_contour_smooth_test {

using dlcv_infer::flow::ExecutionContext;
using dlcv_infer::flow::Json;
using dlcv_infer::flow::MaskInfoToMat;
using dlcv_infer::flow::MatToMaskInfo;
using dlcv_infer::flow::ModuleImage;
using dlcv_infer::flow::ModuleRegistry;
using dlcv_infer::flow::TransformationState;

inline int RunContourSmoothSelfTest() {
    std::cout << "==== ContourSmooth C++ SelfTest ====\n";
    auto check = [](bool cond, const std::string& msg) {
        if (!cond) throw std::runtime_error("contour-smooth-selftest failed: " + msg);
    };

    try {
        check(ModuleRegistry::Get("post_process/contour_smooth") != nullptr, "post_process/contour_smooth must be registered");
        check(ModuleRegistry::Get("features/contour_smooth") != nullptr, "features/contour_smooth alias must be registered");

        {
            auto factory = ModuleRegistry::Get("other/shape_fit");
            check(factory && ModuleRegistry::Get("other/instance_crop"), "shape modules missing");
            ExecutionContext ctx;
            auto mod = factory(1, "ShapeFit", Json::object(), &ctx);
            auto pixels = cv::Mat::zeros(160, 160, CV_8UC3);
            ModuleImage image(pixels, pixels, TransformationState(160, 160), 0);
            Json ring = {{50,30},{100,30},{120,50},{120,100},{100,120},{50,120},{30,100},{30,50}};
            Json det = {{"category_name", u8"8边形"}, {"polygon", ring}};
            Json other = {{"category_name", "other"}, {"polygon", ring}};
            Json entry = {{"type", "local"}, {"index", 0}, {"origin_index", 0},
                          {"sample_results", Json::array({det, other})}};
            auto io = mod->Process({image}, Json::array({entry}));
            const auto& results = io.ResultList.at(0).at("sample_results");
            check(results.at(0).at("polygon").size() == 8 && results.at(0).at("area") == 7300, "octagon geometry");
            check(results.at(1) == other, "unmapped category changed");
        }

        // 1. 测试带凹坑/凸起的多边形与 mask_rle 同步平滑（含空洞保留）
        {
            cv::Mat mask = cv::Mat::zeros(160, 160, CV_8UC1);
            cv::circle(mask, cv::Point(80, 80), 60, cv::Scalar(255), -1);
            cv::rectangle(mask, cv::Rect(75, 18, 10, 4), cv::Scalar(255), -1);
            cv::circle(mask, cv::Point(80, 80), 22, cv::Scalar(0), -1);

            Json det = Json::object({
                {"category_id", 1},
                {"category_name", "pad"},
                {"score", 0.95},
                {"bbox", Json::array({20.0, 30.0, 160.0, 160.0})},
                {"with_bbox", true},
                {"with_mask", true},
                {"mask_rle", MatToMaskInfo(mask)},
                {"mask_area", static_cast<double>(cv::countNonZero(mask))},
                {"area", static_cast<double>(cv::countNonZero(mask))}
            });

            Json entry = Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"sample_results", Json::array({det})}
            });

            cv::Mat imgMat = cv::Mat::zeros(240, 240, CV_8UC3);
            ModuleImage img(imgMat, imgMat, TransformationState(240, 240), 0);

            Json props = Json::object({{"cutoff", 16.0}, {"sample_points", 256}, {"mask_threshold", 127}});
            auto factory = ModuleRegistry::Get("post_process/contour_smooth");
            check(static_cast<bool>(factory), "post_process/contour_smooth factory missing");
            ExecutionContext ctx;
            auto mod = factory(1, "ContourSmooth", props, &ctx);
            auto io = mod->Process({img}, Json::array({entry}));
            check(io.ResultList.is_array() && io.ResultList.size() == 1, "expected 1 local entry");
            const Json& outDet = io.ResultList.at(0).at("sample_results").at(0);
            check(outDet.contains("mask_rle") && outDet.at("mask_rle").is_object(), "expected updated mask_rle");

            cv::Mat newMask = MaskInfoToMat(outDet.at("mask_rle"));
            check(!newMask.empty(), "expected decodable mask_rle");
            const Json& newBox = outDet.at("bbox");
            check(newBox.size() == 4, "expected xywh bbox");
            check(newMask.cols == static_cast<int>(std::llround(newBox.at(2).get<double>())), "mask width must match bbox w");
            check(newMask.rows == static_cast<int>(std::llround(newBox.at(3).get<double>())), "mask height must match bbox h");

            const int cx = static_cast<int>(std::llround(100.0 - newBox.at(0).get<double>()));
            const int cy = static_cast<int>(std::llround(110.0 - newBox.at(1).get<double>()));
            check(newMask.at<uint8_t>(cy, cx) == 0, "inner hole must remain zero");
            check(outDet.at("mask_area").get<double>() == static_cast<double>(cv::countNonZero(newMask)), "mask_area must match nonzero");
        }

        // 2. 测试 polygon 平滑与 target_categories 过滤
        {
            Json pts = Json::array({
                Json::array({20.0, 20.0}), Json::array({100.0, 20.0}),
                Json::array({100.0, 24.0}), Json::array({104.0, 24.0}),
                Json::array({104.0, 100.0}), Json::array({20.0, 100.0})
            });
            Json detPad = Json::object({
                {"category_id", 1}, {"category_name", "Pad"}, {"score", 0.9},
                {"bbox", Json::array({20.0, 20.0, 84.0, 80.0})},
                {"polygon", pts},
                {"poly", Json::array({pts})}
            });
            Json detBody = Json::object({
                {"category_id", 2}, {"category_name", "Body"}, {"score", 0.9},
                {"bbox", Json::array({10.0, 10.0, 40.0, 40.0})},
                {"polygon", Json::array({Json::array({10.0, 10.0}), Json::array({50.0, 10.0}), Json::array({50.0, 50.0}), Json::array({10.0, 50.0})})}
            });
            Json entry = Json::object({
                {"type", "local"}, {"index", 0}, {"origin_index", 0},
                {"sample_results", Json::array({detPad, detBody})}
            });
            cv::Mat imgMat = cv::Mat::zeros(200, 200, CV_8UC3);
            ModuleImage img(imgMat, imgMat, TransformationState(200, 200), 0);

            Json props = Json::object({
                {"cutoff", 16.0},
                {"sample_points", 128},
                {"target_categories", Json::array({"pad"})}
            });
            auto factory = ModuleRegistry::Get("post_process/contour_smooth");
            ExecutionContext ctx;
            auto mod = factory(2, "ContourSmooth", props, &ctx);
            auto io = mod->Process({img}, Json::array({entry}));
            const auto& outDets = io.ResultList.at(0).at("sample_results");
            check(outDets.at(0).at("polygon").size() == 128, "smoothed polygon should have 128 points");
            check(outDets.at(0).at("poly").at(0).size() == 128, "smoothed poly ring should have 128 points");
            check(outDets.at(1).at("polygon").size() == 4, "filtered out category must remain untouched");
            const auto& polyOut = outDets.at(0).at("polygon");
            check(std::abs(polyOut.at(0).at(0).get<double>() - 21.232488949) < 1e-6 &&
                  std::abs(polyOut.at(0).at(1).get<double>() - 21.232489632) < 1e-6, "pt[0] parity with Python");
            check(std::abs(polyOut.at(32).at(0).get<double>() - 99.956477494) < 1e-6 &&
                  std::abs(polyOut.at(32).at(1).get<double>() - 22.043522506) < 1e-6, "pt[32] parity with Python");
            check(std::abs(polyOut.at(64).at(0).get<double>() - 102.767510326) < 1e-6 &&
                  std::abs(polyOut.at(64).at(1).get<double>() - 98.767511093) < 1e-6, "pt[64] parity with Python");
        }

        std::cout << "[PASS] ContourSmooth C++ SelfTest passed.\n";
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "[FAIL] " << ex.what() << "\n";
        return 1;
    }
}

} // namespace dlcv_contour_smooth_test
