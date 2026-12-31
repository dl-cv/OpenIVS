#pragma once

#include <cmath>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#include "opencv2/imgproc.hpp"

#include "MaskAreaSelfTest.h"
#include "flow/BaseModule.h"
#include "flow/modules/ModelMaskInference.h"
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
            // NumPy FFT + fillPoly. Five boundary pixels differ between OpenCV 4.10 and 4.11.
            uint32_t pixels = 0;
            for (int y = 0; y < newMask.rows; ++y)
                for (int x = 0; x < newMask.cols; ++x)
                    pixels = pixels * 31u + newMask.at<uint8_t>(y, x);
            const bool v410 = CV_VERSION_MAJOR == 4 && CV_VERSION_MINOR == 10;
            check(newBox == Json::array({40, 48, 121, 123}) && cv::countNonZero(newMask) == (v410 ? 9662 : 9657) &&
                  pixels == (v410 ? 844222918u : 1356205383u), "smoothed mask differs from Python");
            for (int i = 1; i < 32; ++i) entry["sample_results"].push_back(det);
            const auto parallel = mod->Process({img}, Json::array({entry}));
            const auto& results = parallel.ResultList.at(0).at("sample_results");
            check(results.size() == 32, "parallel result count");
            for (const auto& result : results) check(result == outDet, "parallel mask differs from serial");
            using namespace dlcv_infer::flow;
            auto policy = std::make_shared<FlowMaskPolicy>(CompiledGraphPlan{}, Json::object());
            policy->ContourMaskProducers.insert(1);
            ctx.Set("flow_mask_policy", policy);
            policy->Deferred.push_back(mask);
            for (auto& sample : entry["sample_results"]) {
                sample.erase("mask_rle");
                sample["_flow_mask_index"] = size_t{0};
            }
            const auto native = mod->ProcessOwned({img}, Json::array({entry}));
            for (const auto& sample : native.ResultList.at(0).at("sample_results")) {
                const auto index = sample.at("_flow_mask_index").get<size_t>();
                check(index > 0 && !sample.contains("mask_rle") && MatToMaskInfo(policy->Deferred.at(index)) ==
                      outDet.at("mask_rle"), "shared native mask differs from RLE");
            }
            check(MatToMaskInfo(policy->Deferred.front()) == det.at("mask_rle"), "borrowed mask mutated");

            // 模型的单位掩膜分别接到轮廓平滑和普通消费者。
            policy->ContourMaskProducers.insert(0);
            policy->Models[0] = FlowMaskPolicy::Required;
            bool force = false;
            dlcv_infer::flow::detail::ModelMaskInference convert(typeid(InstanceSegModelModule),
                0, &ctx, true, force, [] { return Json::object(); });
            cv::Mat unit;
            mask.convertTo(unit, CV_8U, 1.0 / 255);
            dlcv_infer::SampleResult sample({dlcv_infer::ObjectResult(1, "pad", 1, 0, {20,30,160,160}, true, unit)});
            entry["sample_results"] = convert.ConvertSampleResultToLocalSamples(sample);
            Json branch = Json::array({entry});
            policy->RouteContourMasks(branch, 0, true);
            check(branch[0]["sample_results"][0].contains("_flow_mask_index"), "native model mask expected");
            Json sibling = branch;
            auto smoothed = mod->ProcessOwned({img}, std::move(branch));
            policy->RouteContourMasks(smoothed.ResultList, 1, false);
            policy->RouteContourMasks(sibling, 0, false);
            const auto& row = smoothed.ResultList[0]["sample_results"][0];
            check(!row.contains("_flow_mask_index") && row.at("mask_rle") == outDet.at("mask_rle") &&
                  sibling[0]["sample_results"][0].at("mask_rle") == det.at("mask_rle"), "native mask branch isolation");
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
            check(std::abs(polyOut.at(0).at(0).get<double>() - 21.165154277) < 1e-6 &&
                  std::abs(polyOut.at(0).at(1).get<double>() - 21.170107186) < 1e-6, "pt[0] parity with Python");
            check(std::abs(polyOut.at(32).at(0).get<double>() - 100.021082878) < 1e-6 &&
                  std::abs(polyOut.at(32).at(1).get<double>() - 21.978917122) < 1e-6, "pt[32] parity with Python");
            check(std::abs(polyOut.at(64).at(0).get<double>() - 102.834844998) < 1e-6 &&
                  std::abs(polyOut.at(64).at(1).get<double>() - 98.829893539) < 1e-6, "pt[64] parity with Python");
        }

        // 3. 测试浮点 bbox 匹配整数像素网格掩膜时不收缩、不偏移、无平切
        {
            cv::Mat mask = cv::Mat::zeros(101, 101, CV_8UC1);
            for (int y = 0; y < 101; ++y) {
                for (int x = 0; x < 101; ++x) {
                    const double dx = static_cast<double>(x - 50);
                    const double dy = static_cast<double>(y - 50);
                    if (dx * dx + dy * dy <= 48.2 * 48.2) {
                        mask.at<uint8_t>(y, x) = 255;
                    }
                }
            }
            const int origArea = cv::countNonZero(mask);
            const cv::Mat origCrop = mask(cv::Rect(2, 2, 97, 97));
            cv::Mat imgMat = cv::Mat::zeros(180, 180, CV_8UC3);
            ModuleImage img(imgMat, imgMat, TransformationState(180, 180), 0);
            auto factory = ModuleRegistry::Get("post_process/contour_smooth");

            // 模拟 DVT 指针结果，先走流程使用的解析入口，再把原始网格编码给平滑节点。
            MaskAreaParseModel model;
            Json object{
                {"category_id", 1}, {"category_name", "pad"}, {"score", 0.96}, {"area", origArea},
                {"bbox", {20.8, 30.75, 99.3, 99.45}}, {"with_mask", true},
                {"mask", {{"width", mask.cols}, {"height", mask.rows}, {"mask_ptr", reinterpret_cast<uintptr_t>(mask.data)}}}
            };
            Json raw{{"sample_results", Json::array({Json{{"results", Json::array({object})}}})}};
            const auto parsed = model.ParseToStructResultPreservingOriginalMask(raw);
            const auto& sample = parsed.sampleResults.at(0).results.at(0);
            check(sample.mask.size() == mask.size() && cv::norm(sample.mask, mask, cv::NORM_INF) == 0,
                  "flow model must preserve the original 101x101 mask");
            for (double cutoff : {4.0, 8.0, 16.0}) {
                Json det = Json::object({
                    {"category_id", 1},
                    {"category_name", "pad"},
                    {"score", 0.96},
                    {"bbox", sample.bbox},
                    {"with_bbox", sample.withBbox},
                    {"with_mask", sample.withMask},
                    {"mask_rle", MatToMaskInfo(sample.mask)},
                    {"area", sample.area}
                });
                Json entry = Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"sample_results", Json::array({det})}
                });
                ExecutionContext ctx;
                auto mod = factory(3, "ContourSmooth", Json::object({{"cutoff", cutoff}, {"sample_points", 256}}), &ctx);
                auto io = mod->Process({img}, Json::array({entry}));
                const Json& outDet = io.ResultList.at(0).at("sample_results").at(0);
                check(!outDet.contains("polygon"), "mask-only input must not emit polygon");
                const Json& box = outDet.at("bbox");
                check(std::abs(box.at(0).get<double>() - 22.0) < 1e-6 &&
                      std::abs(box.at(1).get<double>() - 32.0) < 1e-6 &&
                      std::abs(box.at(2).get<double>() - 97.0) < 1e-6 &&
                      std::abs(box.at(3).get<double>() - 97.0) < 1e-6, "fractional bbox grid alignment failed");
                cv::Mat newMask = MaskInfoToMat(outDet.at("mask_rle"));
                check(newMask.cols == 97 && newMask.rows == 97, "output mask dimensions must stay 97x97");
                const int inter = cv::countNonZero(newMask & origCrop);
                const int uni = cv::countNonZero(newMask | origCrop);
                check(uni > 0 && static_cast<double>(inter) / static_cast<double>(uni) > 0.994,
                      "fractional bbox mask IoU too low");
                const double areaRatio = static_cast<double>(cv::countNonZero(newMask)) / static_cast<double>(origArea);
                check(std::abs(areaRatio - 1.0) < 0.003, "circle area drifted too much");
                check(cv::countNonZero(newMask.row(0)) <= 11 && cv::countNonZero(newMask.row(96)) <= 11 &&
                      cv::countNonZero(newMask.col(0)) <= 11 && cv::countNonZero(newMask.col(96)) <= 11,
                      "circle edges flattened unexpectedly");
            }
        }

        std::cout << "[PASS] ContourSmooth C++ SelfTest passed.\n";
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "[FAIL] " << ex.what() << "\n";
        return 1;
    }
}

} // namespace dlcv_contour_smooth_test
