#include "AlgorithmModulesSelfTest.h"

#include <array>
#include <cmath>
#include <cstdlib>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

#include "dlcv_infer.h"
#include "flow/FlowGraphModel.h"
#include "flow/ModuleRegistry.h"
#include "flow/FlowPayloadTypes.h"
#include "flow/utils/MaskRleUtils.h"
#include <opencv2/imgproc.hpp>

namespace {
struct ScopedTempDir final {
    std::filesystem::path path;
    explicit ScopedTempDir(const std::string& prefix) {
        path = std::filesystem::temp_directory_path() /
            (prefix + std::to_string(std::chrono::high_resolution_clock::now().time_since_epoch().count()));
        std::filesystem::create_directories(path);
    }
    ~ScopedTempDir() {
        std::error_code ec;
        std::filesystem::remove_all(path, ec);
    }
    ScopedTempDir(const ScopedTempDir&) = delete;
    ScopedTempDir& operator=(const ScopedTempDir&) = delete;
};
} // namespace

// 直接链接测试工程中编译的模块实现，无需 DLL 测试导出。
namespace dlcv_infer::flow::ring_width_std {
bool TryExtractOriginalBinaryMask(const Json&, const std::array<double, 9>&, bool, int, int, bool, int, int,
    std::vector<uint8_t>&, int&, int&, int&, int&);
bool FitInnerCircle(const std::vector<uint8_t>&, int, int, int, int, double&, double&, double&);
}

// DLL 图级测试：MergeResults 的两路 image 都来自节点 3，results 分别来自 3/4。
static dlcv_infer::flow::Json BuildAlgorithmSharedInputFlow(bool distance, bool keepDetections, bool expectedOk, bool invalidDistance, bool legacy, bool reference = false, bool sparseMerge = false) {
    using dlcv_infer::flow::Json;
    auto input = [](const char* type, int link) { return Json{{"type", type}, {"link", link}}; };
    auto output = [](const char* type, Json links) { return Json{{"type", type}, {"links", std::move(links)}}; };
    auto build = [&](int id, const char* name, double x, double y, Json outputs) {
        return Json{{"id", id}, {"order", id}, {"type", "input/build_results"},
            {"properties", {{"category_name", name}, {"score", 0.9}, {"bbox_x", x}, {"bbox_y", y},
                {"bbox_w", 2}, {"bbox_h", 2}}},
            {"inputs", {input("image_chan", id == 3 ? 11 : 31)}}, {"outputs", std::move(outputs)}};
    };
    Json nodes = Json::array({
        {{"id", 1}, {"order", 1}, {"type", "input/frontend_image"},
            {"outputs", {output("image_chan", {11})}}},
        build(3, "A", 9, 9, {output("image_chan", {31, 51, 53, 81, 83}), output("result_chan", {52, 82})}),
        build(4, invalidDistance ? "A" : "B", 12, 13, {output("image_chan", Json::array()), output("result_chan", {54, 84})}),
        {{"id", 5}, {"order", 5}, {"type", "post_process/merge_results"},
            {"inputs", {input("image_chan", 51), input("result_chan", 52), input("image_chan", 53), input("result_chan", 54)}},
            {"outputs", {output("image_chan", {61}), output("result_chan", {62, 85})}}},
        {{"id", 6}, {"order", 6}, {"type", distance ? "post_process/offset_distance" : (legacy ? "post_process/wire_sequence_check" : "post_process/sequence_check")},
            {"properties", distance ? Json{{"rules", {{{"operator", "<"}, {"value", expectedOk ? 6 : 4}}}}} : Json{{"categories", expectedOk ? Json::array({"A", "B"}) : Json::array({"B", "A"})}}},
            {"inputs", {input("image_chan", 61), input("result_chan", 62)}},
            {"outputs", {output("image_chan", {71}), output("result_chan", {72})}}}
    });
    if (reference) {
        nodes[0]["outputs"][0]["links"].push_back(12);
        nodes[4]["inputs"].push_back(input("image_chan", 13));
        nodes[4]["properties"]["categories"] = expectedOk ? Json::array({"B", "A"}) : Json::array({"A", "B"});
        nodes.push_back({{"id", 2}, {"order", 2}, {"type", "pre_process/image_flip"},
            {"inputs", {input("image_chan", 12)}}, {"outputs", {output("image_chan", {13})}}});
    }
    if (sparseMerge) {
        Json inputs = Json::array();
        for (int pair = 0; pair < 9; ++pair) {
            inputs.push_back(input("image_chan", pair == 2 ? 71 : -1));
            inputs.push_back(input("result_chan", pair == 2 ? 72 : -1));
            if (pair != 2) {
                inputs[inputs.size() - 2]["link"] = nullptr;
                inputs[inputs.size() - 1]["link"] = nullptr;
            }
        }
        nodes.push_back({{"id", 7}, {"order", 7}, {"type", "post_process/merge_results"},
            {"inputs", std::move(inputs)}, {"outputs", {output("image_chan", {91}), output("result_chan", {92})}}});
    } else if (keepDetections) nodes.push_back({{"id", 7}, {"order", 7}, {"type", "post_process/merge_results"},
        {"inputs", {input("image_chan", 71), input("result_chan", 72), input("image_chan", 81), input("result_chan", 85)}},
        {"outputs", {output("image_chan", {91}), output("result_chan", {92})}}});
    nodes.push_back({{"id", 8}, {"order", 8}, {"type", "output/return_json"},
        {"inputs", {input("image_chan", keepDetections || sparseMerge ? 91 : 71), input("result_chan", keepDetections || sparseMerge ? 92 : 72)}},
        {"outputs", Json::array()}});
    return Json{{"nodes", std::move(nodes)}};
}

// 合成目标使用 C++ Flow 的 xywh / cxcywh+angle，不需要客户模型或图片。
int RunAlgorithmModulesSelfTest(bool circularOnly) {
    using namespace dlcv_infer::flow;
    try {
        int checks = 0;
        auto check = [&](bool ok, const std::string& name) {
            if (!ok) throw std::runtime_error(name);
            ++checks;
        };
        auto sequence = ModuleRegistry::Get("post_process/sequence_check");
        auto legacySequence = ModuleRegistry::Get("post_process/wire_sequence_check");
        check(static_cast<bool>(legacySequence), "legacy sequence type not registered");
        auto offset = ModuleRegistry::Get("post_process/offset_distance");
        check(static_cast<bool>(sequence), "sequence_check not registered");
        check(static_cast<bool>(offset), "offset_distance not registered");
        const cv::Mat original(200, 300, CV_8UC3, cv::Scalar::all(17));
        const TransformationState identity(300, 200);
        const std::vector<ModuleImage> images{ModuleImage(original, original, identity, 7)};
        auto circular = ModuleRegistry::Get("pre_process/circular_region");
        check(static_cast<bool>(circular), "circular_region not registered");
        auto circularOutput = circular(1, "", Json{{"categoryname", "圆形区域"}, {"radius", 5}}, nullptr)
            ->Process(images, Json::array());
        check(circularOutput.ImageList.size() == 1 && circularOutput.ResultList.size() == 1, "circular output count");
        const auto& circularEntry = circularOutput.ResultList.at(0);
        check(circularEntry.at("type") == "local" && circularEntry.at("index") == 0 &&
            circularEntry.at("origin_index") == 7 && circularEntry.at("transform") == identity.ToJson(),
            "circular result metadata");
        check(circularEntry.at("originating_module") == "pre_process/circular_region", "circular module type");
        const auto& circularDetection = circularEntry.at("sample_results").at(0);
        check(circularDetection.at("category_name") == "圆形区域" && circularDetection.at("category_id") == 0 &&
            std::abs(circularDetection.at("score").get<double>() - 1.0) < 1e-12, "circular category");
        check(circularDetection.at("bbox") == Json::array({145, 95, 11, 11}), "circular bbox");
        const auto verifyPolygon = [&](const Json& polygon, double area, cv::Size size, int radius) {
            check(polygon.is_array() && polygon.size() >= 3, "circular polygon points");
            std::vector<cv::Point> points;
            for (const auto& point : polygon) points.emplace_back(point[0].get<int>(), point[1].get<int>());
            cv::Mat expected(size, CV_8UC1, cv::Scalar(0)), actual(size, CV_8UC1, cv::Scalar(0));
            if (radius == std::numeric_limits<int>::max()) expected.setTo(cv::Scalar(255));
            else cv::circle(expected, cv::Point(size.width / 2, size.height / 2), radius, cv::Scalar(255), cv::FILLED);
            cv::fillPoly(actual, std::vector<std::vector<cv::Point>>{points}, cv::Scalar(255));
            check(cv::norm(expected, actual, cv::NORM_INF) == 0 && cv::countNonZero(expected) == area, "circular polygon pixels and area");
            if (radius == 105) std::cout << "320x320 radius 105: " << points.size() << " points, area " << area << ", pixels match" << std::endl;
        };
        check(!circularDetection.contains("mask_array") && !circularDetection.contains("mask_rle"), "circular output only polygon");
        verifyPolygon(circularDetection.at("polygon"), circularDetection.at("area").get<double>(), original.size(), 5);
        auto edited = circularOutput.ResultList[0]["sample_results"][0];
        edited["polygon"][0][0] = -1;
        auto cached = circular(1, "", Json{{"radius", 5}}, nullptr)->Process(images, Json::array());
        check(cached.ResultList[0]["sample_results"][0]["polygon"] == circularDetection.at("polygon"), "circular cached polygon unchanged");
        for (const auto& sample : std::vector<std::pair<cv::Size, int>>{{{320, 320}, 105}, {{10, 12}, 6}, {{1, 20}, 5}, {{1, 1}, std::numeric_limits<int>::max()}}) {
            const cv::Mat sampleImage(sample.first, CV_8UC3, cv::Scalar(0));
            const std::vector<ModuleImage> sampleImages{ModuleImage(sampleImage, sampleImage,
                TransformationState(sample.first.width, sample.first.height), 0)};
            auto sampleOutput = circular(1, "", Json{{"radius", sample.second}}, nullptr)->Process(sampleImages, Json::array());
            const auto& sampleDetection = sampleOutput.ResultList[0]["sample_results"][0];
            verifyPolygon(sampleDetection.at("polygon"), sampleDetection.at("area").get<double>(), sample.first, sample.second);
            if (sample.second == 105) check(sampleDetection.at("bbox") == Json::array({55, 55, 211, 211}), "circular radius 105 bbox");
        }

        auto circularCustom = circular(1, "", Json{{"categoryname", "  自定义圆  "}, {"radius", 3}}, nullptr)
            ->Process(images, Json::array());
        const auto& customDetection = circularCustom.ResultList.at(0).at("sample_results").at(0);
        check(customDetection.at("category_name") == "自定义圆" &&
            customDetection.at("bbox") == Json::array({147, 97, 7, 7}), "circular custom properties");
        bool invalidCircularRejected = false;
        try { circular(1, "", Json{{"radius", 0}}, nullptr)->Process(images, Json::array()); }
        catch (const std::invalid_argument&) { invalidCircularRejected = true; }
        check(invalidCircularRejected, "invalid circular radius");
        {
            const cv::Mat maskImage(480, 640, CV_8UC3, cv::Scalar::all(0));
            const std::vector<ModuleImage> maskImages{ModuleImage(maskImage, maskImage,
                TransformationState(640, 480), 0)};
            auto maskOutput = circular(1, "", Json{{"categoryname", "圆形区域"}, {"radius", 50}}, nullptr)
                ->Process(maskImages, Json::array());
            const auto& maskDetection = maskOutput.ResultList.at(0).at("sample_results").at(0);
            ExecutionContext maskContext;
            auto returnJson = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(returnJson), "return_json not registered");
            returnJson(2, "", Json::object(), &maskContext)->Process(maskOutput.ImageList, maskOutput.ResultList);
            const auto maskPayloads = maskContext.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
            check(maskPayloads.size() == 1 && maskPayloads[0].Payload.ByImage.size() == 1,
                "circular return_json image count");
            const auto& maskResults = maskPayloads[0].Payload.ByImage[0].Results;
            check(maskResults.size() == 1, "circular return_json result count");
            const auto& maskItem = maskResults.at(0);
            check(maskItem.Poly.size() == 1 && maskItem.MaskRle.empty(), "circular return_json polygon");
            verifyPolygon(maskItem.Poly.at(0), maskDetection.at("area").get<double>(), maskImage.size(), 50);
            check(!maskItem.ToJson().contains("mask_array"), "mask_array must not leak to final output");
            ExecutionContext disabledContext;
            disabledContext.Set<Json>("infer_params", Json{{"with_mask", false}});
            returnJson(2, "", Json::object(), &disabledContext)->Process(maskOutput.ImageList, maskOutput.ResultList);
            const auto disabled = disabledContext.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
            check(disabled.at(0).Payload.ByImage.at(0).Results.at(0).Poly.empty(), "with_mask=false must omit polygon");
            TransformationState state(maskImage.cols, maskImage.rows);
            state.CropBox = {10, 0, maskImage.cols, maskImage.rows};
            state.AffineMatrix2x3 = {1, 0, -10, 0, 1, 0};
            const std::vector<ModuleImage> cropped{ModuleImage(maskImage, maskImage, state, 0)};
            const Json entry = Json::parse(R"({"type":"local","index":0,"origin_index":0,"transform":null,
                "sample_results":[{"bbox":[12,12,3,3],"polygon":[[12,12],[14,12],[12,14]]}]})");
            for (bool hasTransform : {true, false}) for (bool aligned : {true, false}) {
                Json resultEntry = entry;
                if (!hasTransform) resultEntry.erase("transform");
                Json input = Json::array({resultEntry});
                if (!aligned) input.push_back(Json{{"type", "global"}});
                ExecutionContext outputContext;
                returnJson(3, "", Json::object(), &outputContext)->Process(cropped, input);
                const auto payload = outputContext.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
                const auto& item = payload.at(0).Payload.ByImage.at(0).Results.at(0);
                const int expectedX = hasTransform ? 12 : 22;
                check(item.Poly.at(0).at(0).at(0) == expectedX && item.Bbox.at(0) == expectedX, "invalid polygon/bbox output coordinates");
            }
        }
        char* benchmark = nullptr;
        size_t benchmarkLength = 0;
        _dupenv_s(&benchmark, &benchmarkLength, "DLCV_CIRCULAR_REGION_BENCHMARK");
        const bool runBenchmark = benchmark && std::string(benchmark) == "1";
        std::free(benchmark);
        if (runBenchmark) {
            const int size = 320, radius = 105, diameter = 211, offset = 55, warmup = 30, iterations = 100;
            const cv::Mat benchmarkImage(size, size, CV_8UC3, cv::Scalar(0));
            const std::vector<ModuleImage> benchmarkImages{ModuleImage(benchmarkImage, benchmarkImage, TransformationState(size, size), 0)};
            const auto entries = [](const Json& det) {
                return Json::array({Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({det})}}});
            };
            const auto drawMask = [&]() {
                cv::Mat mask(diameter, diameter, CV_8UC1, cv::Scalar(0));
                cv::circle(mask, cv::Point(radius, radius), radius, cv::Scalar(255), cv::FILLED);
                Json rows = Json::array();
                for (int y = 0; y < diameter; ++y) {
                    Json row = Json::array();
                    for (int x = 0; x < diameter; ++x) row.push_back(static_cast<int>(mask.at<unsigned char>(y, x)));
                    rows.push_back(std::move(row));
                }
                return entries(Json{{"bbox", {offset, offset, diameter, diameter}}, {"area", cv::countNonZero(mask)}, {"mask_array", std::move(rows)}});
            };
            auto circleModule = circular(1, "", Json{{"radius", radius}}, nullptr);
            const auto drawPolygon = [&]() { return circleModule->Process(benchmarkImages, Json::array()).ResultList; };
            const auto filterFactory = ModuleRegistry::Get("post_process/result_filter_region");
            auto filterModule = filterFactory(2, "", Json{{"filter_mode", "mask"}}, nullptr);
            const Json target = entries(Json{{"bbox", {150, 150, 20, 20}}});
            const auto filter = [&]() {
                filterModule->ExtraOutputs.clear();
                if (filterModule->Process(benchmarkImages, target).ResultList.size() != 1)
                    throw std::runtime_error("circular benchmark should retain center target");
            };
            const auto milliseconds = [&](const auto& action) {
                for (int i = 0; i < warmup; ++i) action();
                const auto start = std::chrono::steady_clock::now();
                for (int i = 0; i < iterations; ++i) action();
                return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count() / iterations;
            };
            const auto oldRegion = drawMask(), newRegion = drawPolygon();
            const double oldDraw = milliseconds(drawMask), newDraw = milliseconds(drawPolygon);
            filterModule->ExtraInputsIn.emplace_back(std::vector<ModuleImage>{}, oldRegion);
            const double maskFilter = milliseconds(filter);
            filterModule->ExtraInputsIn[0].ResultList = newRegion;
            const double polygonFilter = milliseconds(filter);
            std::cout << "320x320 radius 105, one target, " << warmup << " warmups, " << iterations << " iterations, mean ms: draw (old mask / cached polygon) "
                      << oldDraw << " / " << newDraw << ", same filter (mask / polygon inputs) " << maskFilter << " / " << polygonFilter << std::endl;
        }
        char* artifactPathRaw = nullptr;
        size_t artifactPathLength = 0;
        _dupenv_s(&artifactPathRaw, &artifactPathLength, "DLCV_CIRCULAR_REGION_CPP_ARTIFACT");
        std::string artifactPath;
        if (artifactPathRaw != nullptr) {
            artifactPath.assign(artifactPathRaw);
            std::free(artifactPathRaw);
        }
        if (!artifactPath.empty()) {
            const cv::Mat visualImage(480, 640, CV_8UC3, cv::Scalar::all(0));
            const std::vector<ModuleImage> visualImages{ModuleImage(visualImage, visualImage,
                TransformationState(visualImage.cols, visualImage.rows), 0)};
            auto visualOutput = circular(1, "", Json{{"categoryname", "圆形区域"}, {"radius", 50}}, nullptr)
                ->Process(visualImages, Json::array());
            const Json artifact = {
                {"language", "C++"},
                {"image_width", visualImage.cols},
                {"image_height", visualImage.rows},
                {"detection", visualOutput.ResultList.at(0).at("sample_results").at(0)}
            };
            const std::filesystem::path output(artifactPath);
            if (output.has_parent_path()) std::filesystem::create_directories(output.parent_path());
            std::ofstream stream(output, std::ios::binary);
            if (!stream) throw std::runtime_error("cannot write circular region artifact");
            stream << artifact.dump(2) << "\n";
        }
        auto det = [](const std::string& name, double x, double y = 10, double score = 0.9) {
            return Json{{"category_name", name}, {"score", score}, {"bbox", {x - 1, y - 1, 2, 2}}};
        };
        auto local = [](Json detections, int index = 0, Json transform = Json()) {
            return Json{{"type", "local"}, {"index", index}, {"transform", transform},
                {"sample_results", std::move(detections)}};
        };
        int runNumber = 0;
        if (circularOnly) {
            std::cout << "circular-region-selftest passed: " << checks << " assertions" << std::endl;
            return 0;
        }

        auto run = [&](bool distance, const std::vector<ModuleImage>& inputImages, const Json& entries,
            const Json& props = dlcv_infer::flow::Json::object(), bool legacy = false) {
            const Json before = entries;
            const Json propertiesBefore = props;
            std::vector<cv::Mat> pixels;
            for (const auto& image : inputImages) pixels.push_back(image.OriginalImage.clone());
            auto module = (distance ? offset : (legacy ? legacySequence : sequence))(1, "", props, nullptr);
            ++runNumber;
            ModuleIO output;
            try { output = module->Process(inputImages, entries); }
            catch (const std::invalid_argument& error) {
                throw std::invalid_argument("case " + std::to_string(runNumber) + ": " + error.what() + "; entries=" + entries.dump());
            }
            check(entries == before && props == propertiesBefore && module->Properties == props, "input JSON mutated");
            for (size_t i = 0; i < inputImages.size(); ++i)
                check(cv::norm(inputImages[i].OriginalImage, pixels[i], cv::NORM_INF) == 0, "original pixels mutated");
            return output;
        };
        auto expect = [&](const ModuleIO& out, const std::vector<std::string>& labels, bool distance,
            const std::vector<std::string>& reasons = {}) {
            check(out.ImageList.size() == labels.size() && out.ResultList.size() == labels.size(), "output count");
            for (size_t i = 0; i < labels.size(); ++i) {
                const auto& image = out.ImageList[i];
                const auto& entry = out.ResultList.at(i);
                const auto& result = entry.at("sample_results");
                const bool ok = labels[i].rfind("OK", 0) == 0;
                check(image.ImageObject.data == image.OriginalImage.data, "output must be original image");
                check(image.TransformState.ToJson() == identity.ToJson(), "output transform must be identity");
                check(entry.at("type") == "local" && entry.at("index") == i &&
                    entry.at("origin_index") == image.OriginalIndex, "output identity");
                check(entry.at("transform") == identity.ToJson(), "result transform");
                check(entry.at("originating_module") == (distance ? "post_process/offset_distance" : "post_process/sequence_check"), "module type");
                check(entry.at("ok").is_boolean() && entry.at("ok") == ok, "inspection status");
                check(entry.at("reason").is_string() && !entry.at("reason").get<std::string>().empty(), "reason must remain a nonempty string");
                check(result.is_array() && result.empty(), "inspection must not generate detections");
                if (distance) check(entry.at("reason") == labels[i].substr(3), "distance reason precision");
                if (!reasons.empty()) check(entry.at("reason") == reasons.at(i), "sequence reason");
            }
        };
        auto rejects = [&](bool distance, const std::vector<ModuleImage>& imgs, const Json& entries, const Json& props) {
            bool rejected = false;
            try { run(distance, imgs, entries, props); }
            catch (const std::invalid_argument&) { rejected = true; }
            check(rejected, "invalid input must throw invalid_argument");
        };
        for (const bool vertical : {false, true}) {
            auto module = sequence(1, "", Json{{"categories", {"B", "A"}},
                {"direction", vertical ? "vertical" : "horizontal"}}, nullptr);
            auto state = identity;
            state.CropBox = {30, 20, 200, 150};
            state.AffineMatrix2x3 = vertical ? std::vector<double>{0, 1, -20, -1, 0, 330}
                : std::vector<double>{-1, 0, 330, 0, 1, -20};
            auto crop = identity;
            crop.AffineMatrix2x3 = {1, 0, -100, 0, 1, 0};
            const auto entries = Json::array({local(Json::array({det("A", 40)})), local(Json::array({det("B", 10)}), 0, crop.ToJson())});
            module->ExtraInputsIn.emplace_back(std::vector<ModuleImage>{ModuleImage(cv::Mat(), original, state, 7), ModuleImage()}, Json::array());
            expect(module->Process(images, entries), {"OK"}, false, {"期望顺序：B → A\n当前顺序：B → A"});
            check(module->ExtraInputsIn[0].ImageList[0].ImageObject.empty(), "reference pixels must stay lazy");
            module->ExtraInputsIn.clear();
            module->ExtraInputsIn.emplace_back();
            module->Properties["categories"] = {"A", "B"};
            expect(module->Process(images, entries), {"OK"}, false);
        }
        const Json rb{{"categories", {"红", "蓝"}}};
        const Json pair = Json::array({det("A", 10, 10), det("B", 13, 14)});
        check(dlcv_infer::SampleResult(std::vector<dlcv_infer::ObjectResult>{}).extraInfo.is_null(), "original sample constructor leaves metadata absent");
        for (const Json& distance : std::vector<Json>{1.0000004, 0.0, Json()}) {
            auto entry = local(distance.is_null() ? Json::array() :
                Json::array({det("A", 0, 0), det("B", distance.get<double>(), 0)}));
            entry["extra_info"] = {{"source", "sample"}, {"distance", -1}, {"other", {{"value", 7}}}};
            const auto out = run(true, images, Json::array({entry}));
            const auto& extra = out.ResultList[0]["extra_info"];
            check(extra["source"] == "sample" && extra["other"]["value"] == 7, "distance preserves original image metadata");
            check(distance.is_null() ? extra["distance"].is_null() :
                extra["distance"].is_number_float() && std::abs(extra["distance"].get<double>() - distance.get<double>()) < 1e-12,
                "distance metadata is unrounded double or null");
            check(entry["extra_info"]["distance"] == -1, "input metadata unchanged");
        }
        for (bool useOrigin : {false, true}) {
            ExecutionContext context;
            const std::vector<ModuleImage> mappedImages{ModuleImage(original, original, identity, 0),
                ModuleImage(original, original, identity, 1)};
            Json mappedEntries = Json::array({local(Json::array(), 0, identity.ToJson()),
                local(Json::array({det("A", 10)}), 1, identity.ToJson()),
                local(Json::array({det("B", 13, 14)}), 1, identity.ToJson())});
            mappedEntries[0]["ok"] = false;
            mappedEntries[0]["reason"] = "距离：5";
            mappedEntries[0]["extra_info"] = {{"distance", 5.0}, {"source", "sample"}};
            for (auto& entry : mappedEntries) {
                entry["origin_index"] = entry["index"];
                if (useOrigin) entry.erase("index");
            }
            auto returnJson = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(returnJson), "return_json not registered");
            returnJson(2, "", Json::object(), &context)->Process(mappedImages, mappedEntries);
            const auto payloads = context.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
            check(payloads.size() == 1 && payloads[0].Payload.ByImage.size() == 2, "mapped output count");
            const auto& byImage = payloads[0].Payload.ByImage;
            check(byImage[0].Results.empty() && byImage[1].Results.size() == 2, "explicit empty result must not copy same-transform detections");
            check(byImage[0].HasOk && !byImage[0].Ok && byImage[0].Reason == "距离：5", "empty mapped inspection");
            check(byImage[0].ExtraInfo == Json{{"distance", 5.0}, {"source", "sample"}}, "empty mapped image metadata");
            check(!byImage[1].ExtraInfo.contains("distance"), "other image must not inherit same-transform distance");
        }
        for (bool metadataFirst : {false, true}) {
            ExecutionContext context;
            auto status = local(Json::array());
            status["ok"] = false;
            status["extra_info"] = {{"distance", 5.0}};
            auto other = local(Json::array());
            other["extra_info"] = {{"source", "sample"}};
            auto returnJson = ModuleRegistry::Get("output/return_json");
            returnJson(2, "", Json::object(), &context)->Process(images,
                metadataFirst ? Json::array({other, status}) : Json::array({status, other}));
            const auto payloads = context.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
            check(payloads.size() == 1 && payloads[0].Payload.ByImage.size() == 1 &&
                payloads[0].Payload.ByImage[0].ExtraInfo == Json{{"distance", 5.0}, {"source", "sample"}},
                "image metadata merges in either order without losing other fields");
        }
        // reason 与分类独立：原始 entry 保持字符串，保留完整排序、重复和空序列。
        const Json rgb{{"categories", {"红", "绿", "蓝"}}};
        const Json rbg = Json::array({local(Json::array({det("绿", 30), det("红", 10), det("蓝", 20)}))});
        for (bool empty : {false, true}) for (bool ok : {false, true}) {
            const Json entries = empty ? Json::array() : rbg;
            const Json props{{"categories", empty ? (ok ? Json::array() : Json::array({"红"})) :
                (ok ? Json::array({"红", "蓝", "绿"}) : Json::array({"红", "绿", "蓝"}))}};
            const auto legacy = run(false, images, entries, props, true);
            const std::string expected = empty ? (ok ? "（空）" : "红") : (ok ? "红 → 蓝 → 绿" : "红 → 绿 → 蓝");
            const std::string current = empty ? "（空）" : "红 → 蓝 → 绿";
            expect(legacy, {ok ? "OK" : "NG"}, false, {"期望顺序：" + expected + "\n当前顺序：" + current});
            check(legacy.ResultList == run(false, images, entries, props).ResultList, "legacy result matches canonical");
        }
        expect(run(false, images, rbg, rgb), {"NG"}, false, {"期望顺序：红 → 绿 → 蓝\n当前顺序：红 → 蓝 → 绿"});
        expect(run(false, images, rbg, {{"categories", {"红", "蓝", "绿"}}}), {"OK"}, false,
            {"期望顺序：红 → 蓝 → 绿\n当前顺序：红 → 蓝 → 绿"});
        expect(run(false, images, Json::array({local(Json::array({det("蓝", 0, 80), det("红", 100, 20)}))}),
            {{"categories", {"红", "蓝"}}, {"direction", "vertical"}}), {"OK"}, false,
            {"期望顺序：红 → 蓝\n当前顺序：红 → 蓝"});
        expect(run(false, images, Json::array({local(Json::array({det("红", 10), det("红", 20), det("蓝", 30)}))}),
            {{"categories", {"红", "红", "蓝"}}}), {"OK"}, false, {"期望顺序：红 → 红 → 蓝\n当前顺序：红 → 红 → 蓝"});
        expect(run(false, images, Json::array()), {"OK"}, false, {"期望顺序：（空）\n当前顺序：（空）"});
        expect(run(false, images, Json::array(), rgb), {"NG"}, false, {"期望顺序：红 → 绿 → 蓝\n当前顺序：（空）"});
        expect(run(false, images, rbg), {"NG"}, false, {"期望顺序：（空）\n当前顺序：红 → 蓝 → 绿"});
        expect(run(false, images, Json::array({local(Json::array({det("蓝", 80), det("红", 20)}))}), rb), {"OK"}, false);
        expect(run(false, images, Json::array({local(Json::array({det("蓝", 0, 80), det("红", 100, 20)}))}),
            {{"categories", {"红", "蓝"}}, {"direction", "vertical"}}), {"OK"}, false);
        for (const Json& detections : std::vector<Json>{Json::array(), Json::array({det("红", 10)}),
            {det("蓝", 10), det("红", 20)}, {det("红", 10), det("蓝", 20), det("蓝", 30)}})
            expect(run(false, images, Json::array({local(detections)}), rb), {"NG"}, false);
        expect(run(false, images, Json::array({local(Json::array({det("红", 10), det("红", 20), det("蓝", 30)}))}),
            {{"categories", {"红", "红", "蓝"}}}), {"OK"}, false);
        expect(run(false, images, Json::array({local(Json::array({det("红", 10), det("蓝", 30)}))}),
            {{"categories", {"红", "红", "蓝"}}}), {"NG"}, false);
        expect(run(false, images, Json::array({local(Json::array({det("红", 10), det("蓝", 10)}))}), rb), {"OK"}, false);
        auto wide = det("蓝", 50); wide["bbox"] = {0, 0, 100, 20};
        expect(run(false, images, Json::array({local(Json::array({wide, det("红", 10)}))}), rb), {"OK"}, false);
        for (const auto& name : {"Red", " Red "})
            expect(run(false, images, Json::array({local(Json::array({det("red", 10)}))}), {{"categories", {name}}}), {"NG"}, false);
        for (const Json& empty : std::vector<Json>{Json(), Json::array(), Json::array({local(Json::array())}), Json::array({local(Json())}), {{{"type", "global"}}}}) {
            expect(run(false, images, empty), {"OK"}, false);
            expect(run(false, images, empty, rb), {"NG"}, false);
        }
        expect(run(false, {}, Json::array()), {}, false);
        expect(run(true, {}, Json::array()), {}, true);
        expect(run(true, images, Json::array()), {"NG;距离：NaN"}, true);
        expect(run(true, images, Json::array({local(pair)})), {"OK;距离：5"}, true);
        for (const Json& rules : std::vector<Json>{Json::array(), {{{"operator", ">"}, {"value", 4}}},
            {{{"operator", "<"}, {"value", 6}}}, {{{"operator", ">"}, {"value", 4}}, {{"operator", "<"}, {"value", 6}}}})
            expect(run(true, images, Json::array({local(pair)}), {{"rules", rules}}),
                {std::string("OK;距离：5") + (rules.empty() ? "" : rules.size() == 2 ? "，大于4，小于6" :
                    rules[0]["operator"] == ">" ? "，大于4" : "，小于6")}, true);
        for (const Json& rules : std::vector<Json>{{{{"operator", ">"}, {"value", 5}}},
            {{{"operator", "<"}, {"value", 5}}}, {{{"operator", ">"}, {"value", 4}}, {{"operator", "<"}, {"value", 5}}}})
            expect(run(true, images, Json::array({local(pair)}), {{"rules", rules}}), {"NG;距离：5，等于5"}, true);
        expect(run(true, images, Json::array({local(pair)}),
            {{"rules", {{{"operator", ">"}, {"value", 6}}, {{"operator", "<"}, {"value", 4}}}}}),
            {"NG;距离：5，小于6，大于4"}, true);
        const Json rangeEntries = Json::array({local(Json::array({det("A", 0, 0), det("B", 45.115263, 0)}))});
        expect(run(true, images, rangeEntries,
            {{"rules", {{{"operator", ">"}, {"value", 0}}, {{"operator", "<"}, {"value", 30}}}}}),
            {"NG;距离：45.115263，大于30"}, true);
        expect(run(true, images, rangeEntries,
            {{"rules", {{{"operator", ">"}, {"value", 0}}, {{"operator", "<"}, {"value", 50}}}}}),
            {"OK;距离：45.115263，大于0，小于50"}, true);
        expect(run(true, images, Json::array({local(Json::array({det("A", 10), det("B", 11.0000004)}))}),
            {{"rules", {{{"operator", ">"}, {"value", 1}}}}}), {"OK;距离：1，大于1"}, true);
        expect(run(true, images, Json::array({local(Json::array({det("A", 10, 10), det("B", 11, 11)}))})), {"OK;距离：1.414214"}, true);
        expect(run(true, images, Json::array({local(Json::array({det("A", 10), det("B", 10)}))})), {"OK;距离：0"}, true);
        expect(run(true, images, Json::array({local(Json::array({det("A", 50, 50, 0.1), det("A", 10, 10, 0.99)})),
            local(Json::array({det("B", 13, 14, 0.95), det("B", 80, 80, 0.3)}))})), {"OK;距离：5"}, true);
        expect(run(true, images, Json::array({local(Json::array({det("A", 10, 10), det("A", 90, 90), det("B", 13, 14)}))})), {"OK;距离：5"}, true);
        for (const Json& detections : std::vector<Json>{Json::array(), Json::array({det("A", 1)}), {det("A", 1), det("A", 3)},
            {det("A", 1), det("B", 2), det("C", 3)}})
            expect(run(true, images, Json::array({local(detections)})), {"NG;距离：NaN"}, true);

        // 每条 local 的逆仿射独立计算；CropBox 只是 C++ 的元信息，不重复平移。
        auto translated = identity; translated.AffineMatrix2x3 = {1, 0, -100, 0, 1, -80};
        translated.CropBox = {100, 80, 100, 100}; translated.OutputSize = {100, 100};
        auto scaled = identity; scaled.AffineMatrix2x3 = {2, 0, 0, 0, 2, 0};
        auto rotated = identity; rotated.AffineMatrix2x3 = {0, -1, 200, 1, 0, 0};
        const std::vector<ModuleImage> crops{ModuleImage(original, original, translated, 7),
            ModuleImage(original, original, scaled, 7), ModuleImage(original, original, rotated, 7)};
        const Json cropEntries = {local(Json::array({det("蓝", 10, 10)}), 0, translated.ToJson()),
            local(Json::array({det("红", 40, 40)}), 1, scaled.ToJson()), local(Json::array({det("绿", 150, 50)}), 2, rotated.ToJson())};
        for (const auto& direction : {"horizontal", "vertical"})
            expect(run(false, crops, cropEntries, {{"categories", {"红", "绿", "蓝"}}, {"direction", direction}}), {"OK"}, false);
        check(crops[0].OriginalIndex == 7 && crops[0].TransformState.ToJson() == translated.ToJson(), "wrapper mutated");
        expect(run(false, {crops[0]}, Json::array({local(Json::array({det("蓝", 10)}), 0, translated.ToJson()), local(Json::array({det("红", 60)}))}), rb), {"OK"}, false);
        auto nonuniform = identity; nonuniform.AffineMatrix2x3 = {2, 0, 6, 0, 3, 9};
        expect(run(true, images, Json::array({local(Json::array({det("A", 10, 27), det("B", 16, 39)}), 0, nonuniform.ToJson())})), {"OK;距离：5"}, true);
        expect(run(true, {crops[0]}, Json::array({local(pair)})), {"OK;距离：5"}, true);
        auto cropA = identity; cropA.AffineMatrix2x3 = {2, 0, -20, 0, 2, -40};
        auto cropB = identity; cropB.AffineMatrix2x3 = {0, -1, 70, 1, 0, -30};
        expect(run(true, images, Json::array({local(Json::array({det("A", 4, 6)}), 0, cropA.ToJson()),
            local(Json::array({det("B", 23, 5)}), 0, cropB.ToJson())})), {"OK;距离：33.24154"}, true);
        auto selected = det("A", 10, 10, 0.99);
        selected["bbox"] = {10, 10, 2, 2}; selected["with_angle"] = true; selected["angle"] = 0.7;
        for (const Json& bbox : std::vector<Json>{{10, 10, 2, 2}, {10, 10, 2, 2, 0.7},
            {{"cx", 10}, {"cy", 10}, {"w", 2}, {"h", 2}, {"theta", 0.7}},
            {{"x1", 9}, {"y1", 9}, {"x2", 11}, {"y2", 11}}}) {
            selected["bbox"] = bbox;
            expect(run(true, images, Json::array({local(Json::array({selected, det("B", 13, 14)}))})), {"OK;距离：5"}, true);
        }
        // 精确二进制中点：Python 六位格式采用偶数舍入，但规则比较未舍入距离。
        auto midpointA = det("A", 0), midpointB = det("B", 0);
        midpointA["bbox"] = {0.0, 0.0, 2.0, 2.0, 0.0};
        midpointB["bbox"] = {0.0078125, 0.0, 2.0, 2.0, 0.0};
        expect(run(true, images, Json::array({local(Json::array({midpointA, midpointB}))}),
            {{"rules", {{{"operator", ">"}, {"value", 0.007812}}}}}), {"OK;距离：0.007812，大于0.007812"}, true);
        expect(run(true, images, Json::array({local(Json::array({midpointA, midpointB}))}),
            {{"rules", {{{"operator", "<"}, {"value", 0.0078125}}}}}), {"NG;距离：0.007812，等于0.007812"}, true);
        auto red = det("红", 0), blue = det("蓝", 0);
        red["bbox"] = {100.000001, 50, 10, 10, 0.7}; blue["bbox"] = {100.000002, 50, 10, 10, 0.7};
        expect(run(false, images, Json::array({local(Json::array({blue, red}))}), rb), {"OK"}, false);

        // 同像素、同 OriginalIndex、同 transform 仍为不同原图；同原图不同索引则合并。
        const cv::Mat other = original.clone();
        const std::vector<ModuleImage> separate{images[0], ModuleImage(other, other, identity, 7)};
        expect(run(true, separate, Json::array({local(Json::array({det("A", 10)}), 0), local(Json::array({det("B", 13, 14)}), 1)})), {"NG;距离：NaN", "NG;距离：NaN"}, true);
        auto second = local(Json::array({det("蓝", 10), det("红", 20)}), 1); second.erase("index"); second["image_index"] = 1;
        expect(run(false, separate, Json::array({local(Json::array({det("红", 10), det("蓝", 20)})), second}), rb), {"OK", "NG"}, false);
        const std::vector<ModuleImage> aliases{images[0], ModuleImage(original, original, identity, 9)};
        auto a = local(Json::array({det("A", 10, 10)})); a["origin_index"] = 7;
        auto b = local(Json::array({det("B", 13, 14)}), 1); b["origin_index"] = 9;
        auto merged = run(true, aliases, Json::array({a, b})); expect(merged, {"OK;距离：5"}, true);
        check(merged.ImageList[0].OriginalIndex == 7 && merged.ImageList[0].ImageObject.data == original.data, "first origin not preserved");
        a["index"] = nullptr; b["index"] = 20;
        expect(run(true, aliases, Json::array({a, b})), {"OK;距离：5"}, true);
        a.erase("origin_index"); b.erase("origin_index"); b["index"] = nullptr;
        expect(run(true, aliases, Json::array({a, b})), {"OK;距离：5"}, true);
        // 真正 MergeResults：多路 image 引用同一个上游 wrapper 时，只保留一个原图编号。
        auto mergeFactory = ModuleRegistry::Get("post_process/merge_results");
        check(static_cast<bool>(mergeFactory), "merge_results not registered");
        auto merge = mergeFactory(2, "", Json::object(), nullptr);
        merge->ExtraInputsIn.emplace_back(images, Json::array({local(Json::array({det("Polarity", 13, 14)}))}));
        merge->ExtraInputsIn.emplace_back(images, Json::array({local(Json::array({det("Dot", 20, 20)}))}));
        auto combined = merge->Process(images, Json::array({local(Json::array({
            det("Char", 10, 10), det("Char", 20, 10), det("Char", 30, 10)
        }))}));
        check(combined.ImageList.size() == 1 && combined.ImageList[0].OriginalIndex == 7 &&
            combined.ImageList[0].ImageId == images[0].ImageId &&
            images[0].OriginalIndex == 7, "MergeResults shared-source numbering");
        check(combined.ResultList.size() == 3, "MergeResults shared-source result count");
        for (const auto& entry : combined.ResultList)
            check(entry.at("index") == 0 && entry.at("origin_index") == 7 &&
                entry.at("image_id") == images[0].ImageId,
                "MergeResults shared-source identity");

        auto countFactory = ModuleRegistry::Get("post_process/category_count_check");
        check(static_cast<bool>(countFactory), "category_count_check not registered");
        Json countRules = Json::array({
            Json::object({{"category", "Char"}, {"operator", "equal"}, {"expect", 3}}),
            Json::object({{"category", "Polarity"}, {"operator", "equal"}, {"expect", 1}}),
            Json::object({{"category", "Dot"}, {"operator", "equal"}, {"expect", 1}})
        });
        auto count = countFactory(3, "", Json::object({{"rules", std::move(countRules)}}), nullptr);
        auto counted = count->Process(combined.ImageList, combined.ResultList);
        check(count->ScalarOutputsByName.at("ok").is_boolean() &&
            count->ScalarOutputsByName.at("ok").get<bool>(), "shared-source category count must pass");
        for (const auto& entry : counted.ResultList)
            check(entry.at("ok").is_boolean() && entry.at("ok").get<bool>(),
                "shared-source entries must stay OK");
        // 不同源图仍必须保留独立编号，避免同源复用引入跨图串结果。
        const cv::Mat otherOriginal = original.clone();
        const std::vector<ModuleImage> otherImages{ModuleImage(otherOriginal, otherOriginal, identity, 8)};
        auto distinctMerge = mergeFactory(4, "", Json::object(), nullptr);
        distinctMerge->ExtraInputsIn.emplace_back(otherImages, Json::array({local(Json::array({det("B", 13, 14)}))}));
        auto distinctCombined = distinctMerge->Process(images, Json::array({local(Json::array({det("A", 10, 10)}))}));
        check(distinctCombined.ImageList.size() == 2 &&
            distinctCombined.ImageList[0].OriginalIndex == 7 &&
            distinctCombined.ImageList[1].OriginalIndex == 8 &&
            distinctCombined.ImageList[0].ImageId == images[0].ImageId &&
            distinctCombined.ImageList[1].ImageId == otherImages[0].ImageId, "distinct-source numbering");
        check(distinctCombined.ResultList.at(0).at("index") == 0 &&
            distinctCombined.ResultList.at(0).at("origin_index") == 7 &&
            distinctCombined.ResultList.at(0).at("image_id") == images[0].ImageId &&
            distinctCombined.ResultList.at(1).at("index") == 1 &&
            distinctCombined.ResultList.at(1).at("origin_index") == 8 &&
            distinctCombined.ResultList.at(1).at("image_id") == otherImages[0].ImageId,
            "distinct-source result identity");
        for (bool distance : {false, true}) {
            rejects(distance, {}, Json::array({local(Json::array())}), Json::object());
            rejects(distance, separate, Json::array({{{"type", "local"}, {"sample_results", Json::array()}}}), Json::object());
            for (const Json& change : std::vector<Json>{{{"index", 20}}, {{"index", true}}, {{"index", -1}},
                {{"index", 0}, {"image_index", 1}}, {{"index", 0}, {"origin_index", 9}}}) {
                auto entry = local(Json::array()); entry.update(change);
                rejects(distance, separate, Json::array({entry}), Json::object());
            }
            auto conflict = local(Json::array()); conflict["origin_index"] = 0;
            rejects(distance, aliases, Json::array({conflict}), Json::object());
            for (const Json& state : std::vector<Json>{Json::object(), {{"original_width", 1}, {"original_height", 1}},
                {{"original_width", 300}, {"original_height", 200}, {"affine_2x3", {0,0,0,0,0,0}}},
                {{"original_width", 300}, {"original_height", 200}, {"affine_2x3", {1,0,0,0,1}}}})
                rejects(distance, images, Json::array({local(pair, 0, state)}), Json::object());
            // Native transform 可省略默认字段；出现时严格校验形状、尺寸和矩阵。
            for (const Json& patch : std::vector<Json>{
                {{"crop_box", {-1, 0, 100, 100}}}, {{"crop_box", {0, -1, 100, 100}}},
                {{"crop_box", {0, 0, 0, 100}}}, {{"crop_box", {0, 0, 100, -1}}},
                {{"crop_box", {0, 0, 100}}}, {{"crop_box", {0.5, 0, 100, 100}}},
                {{"output_size", {0, 100}}}, {{"output_size", {100, -1}}},
                {{"output_size", {100}}}, {{"output_size", {100, 0.5}}},
                {{"original_width", 0}}, {{"original_height", -1}},
                {{"affine_2x3", {1, 0, 0, 0, 1, std::numeric_limits<double>::infinity()}}}}) {
                auto state = identity.ToJson(); state.update(patch);
                rejects(distance, images, Json::array({local(pair, 0, state)}), Json::object());
            }
            rejects(distance, images, Json::array({nullptr}), Json::object());
            rejects(distance, images, Json::array({local(Json::object())}), Json::object());
            rejects(distance, images, Json::array({local(Json::array({nullptr}))}), Json::object());
        }
        for (const Json& props : std::vector<Json>{{{"categories", "红"}}, {{"categories", {1}}}, {{"direction", "diagonal"}}})
            rejects(false, images, Json::array(), props);
        for (const Json& rules : std::vector<Json>{Json(), Json::object(), "[]", {nullptr}, {Json::object()},
            {{{"operator", ">="}, {"value", 0}}}, {{{"operator", ">"}, {"value", -1}}},
            {{{"operator", ">"}, {"value", true}}}, {{{"operator", ">"}, {"value", "invalid"}}}})
            rejects(true, images, Json::array(), {{"rules", rules}});
        for (const Json& bbox : std::vector<Json>{Json(), Json::array(), {1,2,3}, {1,1,-2,2}, {1,1,2,2,"nan"}}) {
            auto invalid = det("A", 10, 10, 1); invalid["bbox"] = bbox;
            expect(run(true, images, Json::array({local(Json::array({invalid, det("A", 10, 10, 0.1), det("B", 13, 14)}))})), {"NG;距离：NaN"}, true);
            rejects(false, images, Json::array({local(Json::array({invalid}))}), {{"categories", {"A"}}});
        }
        for (const Json& score : std::vector<Json>{Json(), true, "invalid", "inf", "nan"}) {
            auto invalid = det("A", 10, 10); invalid["score"] = score;
            expect(run(true, images, Json::array({local(Json::array({invalid, det("A", 10, 10, 0.1), det("B", 13, 14)}))})), {"NG;距离：NaN"}, true);
        }
        for (const Json& category : std::vector<Json>{Json(), "", 42}) {
            auto invalid = det("A", 10, 10); invalid["category_name"] = category;
            expect(run(true, images, Json::array({local(Json::array({invalid, det("B", 13, 14)}))})), {"NG;距离：NaN"}, true);
        }
        auto ignoredBbox = det("A", 100, 100, 0.1); ignoredBbox.erase("bbox");
        expect(run(true, images, Json::array({local(Json::array({ignoredBbox, det("A", 10, 10), det("B", 13, 14)}))})), {"OK;距离：5"}, true);
        ignoredBbox["score"] = "nan";
        expect(run(true, images, Json::array({local(Json::array({ignoredBbox, det("A", 10, 10), det("B", 13, 14)}))})), {"NG;距离：NaN"}, true);
        expect(run(true, separate, Json::array()), {"NG;距离：NaN", "NG;距离：NaN"}, true);
        expect(run(false, separate, Json::array()), {"OK", "OK"}, false);

        // 通过公开 DLL API 执行，避免仅验证 EXE 内独立注册表。
        {
            ScopedTempDir sharedInputDir("openivs-algorithm-shared-input-");
            for (bool distance : {false, true}) for (int alias = 0; alias < (distance ? 1 : 2); ++alias)
            for (int reference = 0; reference < (distance ? 1 : 2); ++reference)
            for (int sparseMerge = 0; sparseMerge < (distance ? 1 : 2); ++sparseMerge)
            for (bool keepDetections : {false, true}) for (int outcome = 0; outcome < (distance ? 3 : 2); ++outcome) {
                if (sparseMerge && keepDetections) continue;
                const bool expectedOk = outcome == 1;
                const bool invalidDistance = outcome == 2;
                const auto path = sharedInputDir.path /
                    (std::string("algorithm-shared-input-") + (distance ? "offset" : "sequence") + (alias ? "-legacy" : "") + (keepDetections ? "-keep.json" : ".json"));
                auto archivePath = path;
                archivePath.replace_extension(".dvst");
            const auto pipeline = BuildAlgorithmSharedInputFlow(distance, keepDetections, expectedOk, invalidDistance, alias != 0, reference != 0, sparseMerge != 0).dump(2);
            {
                std::ofstream file(path, std::ios::binary);
                check(static_cast<bool>(file), "cannot write synthetic flow");
                file << pipeline;
                file.close();
                check(static_cast<bool>(file), "cannot save synthetic flow");
            }
            FlowGraphModel model;
            const auto loaded = model.Load(path.string(), 0);
            check(loaded.value("code", 1) == 0, "DLL graph load: " + loaded.dump());
            const auto root = model.InferInternal({original}, Json::object());
            check(root.value("code", 1) == 0, "DLL graph infer: " + root.dump());
            const std::string reason = distance ? (invalidDistance ? "距离：NaN" :
                (expectedOk ? "距离：5，小于6" : "距离：5，大于4")) :
                (reference ? (expectedOk ? "期望顺序：B → A\n当前顺序：B → A" : "期望顺序：A → B\n当前顺序：B → A") :
                (expectedOk ? "期望顺序：A → B\n当前顺序：A → B" : "期望顺序：B → A\n当前顺序：A → B"));
            auto verify = [&](const Json& result) {
                check(result.is_object() && result.contains("ok") && result.at("ok") == expectedOk, "graph inspection status");
                check(result.at("reason") == reason || result.at("reason") == Json::array({reason}), "graph reason");
                if (distance) check(invalidDistance ? result.at("extra_info").at("distance").is_null() :
                    result.at("extra_info").at("distance").is_number_float() && result.at("extra_info").at("distance") == 5.0,
                    "graph image distance metadata");
                const auto& detections = result.at("result_list");
                check(detections.is_array() && detections.size() == (keepDetections ? 2 : 0), "graph detection count");
                bool a = false, b = false;
                for (const auto& detection : detections) {
                    check(!distance || !detection.contains("extra_info") || !detection.at("extra_info").contains("distance"),
                        "distance must not be attached to detection objects");
                    const auto name = detection.at("category_name").get<std::string>();
                    if (name == "A") a = true;
                    else if (name == "B") b = true;
                    else check(false, "unexpected graph detection");
                }
                check(!keepDetections || (a && (b == !invalidDistance)), "graph retained original detections");
            };
            verify(root);
            verify(model.InferOneOutJson(original, Json::object()));
            {
                const Json header{{"file_list", {"pipeline.json"}}, {"file_size", {pipeline.size()}}};
                std::ofstream archive(archivePath, std::ios::binary);
                check(static_cast<bool>(archive), "cannot write synthetic archive");
                archive << "DV\n" << header.dump() << "\n" << pipeline;
                archive.close();
                check(static_cast<bool>(archive), "cannot save synthetic archive");
            }
            dlcv_infer::Model publicModel(archivePath.string(), 0);
            const auto structured = publicModel.Infer(original, Json::object());
            const size_t expectedCount = keepDetections ? 2 : 0;
            check(structured.sampleResults.size() == 1 && structured.sampleResults[0].results.size() == expectedCount,
                "public structured detections");
            if (distance) check(invalidDistance ? structured.sampleResults[0].extraInfo.at("distance").is_null() :
                structured.sampleResults[0].extraInfo.at("distance") == 5.0, "public structured image distance");
            bool structuredOk = !expectedOk;
            std::vector<std::string> structuredReasons;
            check(dlcv_infer::Model::GetLastInspectionStatus(structuredOk, structuredReasons) && structuredOk == expectedOk
                && structuredReasons == std::vector<std::string>{reason}, "public structured inspection survives empty detections");
            const auto publicJson = publicModel.InferOneOutJson(original, Json::object());
            verify(publicJson);
            check(publicJson.at("reason") == Json::array({reason}), "public JSON reason normalization");
            bool inspectionOk = !expectedOk;
            std::vector<std::string> inspectionReasons;
            check(dlcv_infer::Model::GetLastInspectionStatus(inspectionOk, inspectionReasons), "public DLL inspection available");
            check(inspectionOk == expectedOk && inspectionReasons == std::vector<std::string>{reason}, "public DLL inspection matches output");
            }
        }
        // Each output pair of a node shares one Main channel. Consuming port 0 must not
        // move that channel away from a later consumer of port 1.
        {
            auto input = [](const char* type, int link) {
                return Json{{"name", type}, {"type", type}, {"link", link}};
            };
            auto output = [](const char* type, Json links) {
                return Json{{"type", type}, {"links", std::move(links)}};
            };
            ScopedTempDir saveDirGuard("openivs-shared-main-port-");
            const auto& saveDir = saveDirGuard.path;
            const std::string suffix = "_shared_main_" + std::to_string(checks);
            const Json nodes = Json::array({
                {{"id", 1}, {"order", 1}, {"type", "input/image"}, {"properties", Json::object()},
                    {"inputs", Json::array()},
                    {"outputs", {output("image_chan", {11}), output("string", {12})}}},
                {{"id", 6}, {"order", 2}, {"type", "input/build_results"},
                    {"properties", {{"category_name", "shared_main"}, {"score", 0.9},
                        {"bbox_x", 1}, {"bbox_y", 1}, {"bbox_w", 2}, {"bbox_h", 2}}},
                    {"inputs", {input("image_chan", 11)}},
                    {"outputs", {output("image_chan", {62}), output("result_chan", {61})}}},
                {{"id", 2}, {"order", 3}, {"type", "pre_process/coordinate_crop"},
                    {"properties", {{"x", 0}, {"y", 0}, {"w", 10}, {"h", 10}}},
                    {"inputs", {input("image_chan", 11)}},
                    {"outputs", {output("image_chan", {21})}}},
                {{"id", 3}, {"order", 4}, {"type", "pre_process/coordinate_crop"},
                    {"properties", {{"x", 20}, {"y", 30}, {"w", 40}, {"h", 50}}},
                    {"inputs", {input("image_chan", 12), input("result_chan", 61)}},
                    {"outputs", {output("image_chan", {31, 33}), output("result_chan", {32, 34})}}},
                {{"id", 4}, {"order", 5}, {"type", "output/save_image"},
                    {"properties", {{"save_path", std::filesystem::proximate(saveDir).string()}, {"suffix", suffix}, {"format", "png"}}},
                    {"inputs", {input("image_chan", 31), input("result_chan", 32)}},
                    {"outputs", Json::array()}},
                {{"id", 5}, {"order", 6}, {"type", "output/return_json"},
                    {"inputs", {input("image_chan", 33), input("result_chan", 34)}},
                    {"outputs", Json::array()}}
            });
            const auto flowPath = saveDir / "shared-main-port.json";
            {
                std::ofstream file(flowPath, std::ios::binary);
                check(static_cast<bool>(file), "cannot write shared-main-port flow");
                file << Json{{"nodes", nodes}}.dump(2);
            }
            FlowGraphModel model;
            const auto loaded = model.Load(flowPath.string(), 0);
            check(loaded.value("code", 1) == 0, "shared-main-port flow load: " + loaded.dump());
            const auto root = model.InferInternal({original}, Json::object());
            check(root.value("code", 1) == 0, "shared-main-port flow infer: " + root.dump());
            cv::Mat saved;
            for (const auto& entry : std::filesystem::directory_iterator(saveDir)) {
                if (entry.path().extension() == ".png" &&
                    entry.path().filename().string().find(suffix) != std::string::npos) {
                    saved = cv::imread(entry.path().string(), cv::IMREAD_UNCHANGED);
                    if (!saved.empty()) break;
                }
            }
            check(!saved.empty() && saved.cols == 40 && saved.rows == 50,
                "second consumer of shared main channel received the expected crop");
        }
        // 圆环宽度标准差（post_process/ring_width_std, features/ring_width_std）专项自测
        {
            auto ringFactory = ModuleRegistry::Get("post_process/ring_width_std");
            auto ringAliasFactory = ModuleRegistry::Get("features/ring_width_std");
            check(static_cast<bool>(ringFactory) && static_cast<bool>(ringAliasFactory),
                "ring_width_std module and alias must be registered");

            auto buildSyntheticRingDet = [](int canvasW, int canvasH, int centerX, int centerY,
                                            int outerR, int innerR, bool cutGap,
                                            const std::string& category, double score,
                                            const Json& extra = Json(), bool hole = false) -> Json {
                cv::Mat full = cv::Mat::zeros(canvasH, canvasW, CV_8UC1);
                cv::circle(full, cv::Point(centerX, centerY), outerR, cv::Scalar(255), -1);
                cv::circle(full, cv::Point(centerX, centerY), innerR, cv::Scalar(0), -1);
                if (cutGap) {
                    std::vector<cv::Point> wedge = {
                        cv::Point(centerX, centerY),
                        cv::Point(0, 0),
                        cv::Point(0, canvasH - 1)
                    };
                    cv::fillConvexPoly(full, wedge, cv::Scalar(0));
                }
                if (hole) full(cv::Rect(204, 118, 4, 4)).setTo(0);
                std::vector<cv::Point> nz;
                cv::findNonZero(full, nz);
                const cv::Rect rect = cv::boundingRect(nz);
                const cv::Mat roi = full(rect).clone();
                Json det = {
                    {"category_id", 1},
                    {"category_name", category},
                    {"score", score},
                    {"bbox", Json::array({rect.x, rect.y, rect.width, rect.height})},
                    {"with_bbox", true},
                    {"with_mask", true},
                    {"area", static_cast<double>(cv::countNonZero(roi))},
                    {"mask_rle", MatToMaskInfo(roi)}
                };
                if (!extra.is_null()) det["extra_info"] = extra;
                return det;
            };

            const cv::Mat ringImg = cv::Mat::zeros(240, 260, CV_8UC3);
            const std::vector<ModuleImage> ringImages{ModuleImage(ringImg, ringImg, TransformationState(260, 240), 0)};

            // 1) 完整均匀圆环 + top1 选择 + 保留已有 extra_info 字段
            const Json uniformDet = buildSyntheticRingDet(260, 240, 130, 120, 82, 70, false, "ring", 0.95,
                Json::object({{"custom_tag", "keep"}}));
            const Json gapDetLow = buildSyntheticRingDet(260, 240, 130, 120, 82, 70, true, "ring", 0.60);
            ExecutionContext ringCtx1;
            auto mod1 = ringFactory(1, "RingWidthStd", Json::object(), &ringCtx1);
            const ModuleIO io1 = mod1->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({gapDetLow, uniformDet})}}
            }));
            const Json& outSamples1 = io1.ResultList.at(0).at("sample_results");
            check(outSamples1.is_array() && outSamples1.size() == 1, "ring_width_std keeps top1 target");
            check(!io1.ResultList.at(0).contains("ok") && !io1.ResultList.at(0).contains("reason"),
                  "empty std_threshold does not add ok or reason");
            const Json& uExtra = outSamples1.at(0).at("extra_info");
            check(uExtra.is_object() && uExtra.value("custom_tag", "") == "keep" && uExtra.size() == 2,
                  "ring_width_std writes only ring_width_std and preserves existing extra_info");
            check(!uExtra.contains("ring_width_mean") && !uExtra.contains("inner_center") &&
                  !uExtra.contains("inner_radius") && !uExtra.contains("num_rays") && !uExtra.contains("hit_rays"),
                  "slimmed extra_info removes redundant fields");
            const double uStd = uExtra.at("ring_width_std").get<double>();
            check(std::abs(uStd - 0.4321208107251123) < 1e-6,
                "uniform ring std bit-exact parity with Python");

            // 2) C 形缺口圆弧 + category_name 过滤（掩码质心在 x≈152.16，内圆圆心仍在 x≈130.51）
            const Json gapDetHigh = buildSyntheticRingDet(260, 240, 130, 120, 82, 70, true, "arc_target", 0.80);
            ExecutionContext ringCtx2;
            auto mod2 = ringAliasFactory(2, "RingWidthStd", Json::object({{"category_name", "arc_target"}, {"num_rays", 36}}), &ringCtx2);
            const ModuleIO io2 = mod2->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({uniformDet, gapDetHigh})}}
            }));
            const Json& outSamples2 = io2.ResultList.at(0).at("sample_results");
            check(outSamples2.size() == 1 && outSamples2.at(0).value("category_name", "") == "arc_target",
                "ring_width_std category_name filtering");
            const Json& aExtra = outSamples2.at(0).at("extra_info");
            const double aStd = aExtra.at("ring_width_std").get<double>();
            check(aExtra.size() == 1 && std::abs(aStd - 5.3295885290413265) < 1e-6 && aStd > uStd * 10.0,
                "C-arc width std significantly exceeds uniform ring std with Python parity");

            auto row = [](std::vector<Json> samples) {
                return Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", samples}};
            };
            auto measure = [&](std::vector<Json> rows, double threshold = 5.0) {
                ExecutionContext ctx;
                auto mod = ringFactory(36, "RingWidthStd", Json{{"std_threshold", threshold}}, &ctx);
                return mod->Process(ringImages, rows).ResultList;
            };
            const Json noise = {{"score", 0.99}, {"mask_array", Json::array({Json::array({255})})}};
            const Json fallback = measure({row({noise, uniformDet})}).at(0);
            check(fallback.at("ok") == true && fallback.at("sample_results").at(0).at("score") == 0.95,
                "skip unmeasurable pixel and select valid ring");
            const Json rejected = measure({row({noise})}).at(0);
            check(rejected.at("sample_results") == Json::array() && rejected.at("ok") == false &&
                rejected.at("reason") == Json::array({"未检测到有效圆环目标"}), "single pixel is not a ring");
            for (double score : {0.80, 0.95}) {
                Json arc = gapDetHigh;
                arc["score"] = score;
                const auto pair = measure({row({arc}), row({uniformDet})});
                const size_t winner = score == 0.95 ? 0 : 1;
                check(pair.size() == 2 && pair.at(winner).at("sample_results").size() == 1 &&
                    pair.at(1 - winner).at("sample_results").empty() &&
                    pair.at(0).at("ok") == (winner == 1) && pair.at(1).at("ok") == (winner == 1),
                    "one stable winner and one judgment per original image");
            }
            Json failed = row({}), valid = row({uniformDet});
            failed.erase("sample_results");
            failed["ok"] = false;
            failed["reason"] = {"甲", "乙", "甲"};
            valid["reason"] = {"乙", "丙"};
            const auto merged = measure({failed, valid});
            check(merged.size() == 2 && merged.at(0).at("sample_results") == Json::array() &&
                merged.at(1).at("sample_results").size() == 1, "empty row cannot suppress the winner");
            for (const auto& entry : merged)
                check(entry.at("ok") == false && entry.at("reason") == Json::array({"甲", "乙", "丙"}),
                    "sticky NG with ordered distinct reasons");
            check(measure({row({gapDetHigh})}, aStd).at(0).at("ok") == true &&
                measure({row({gapDetHigh})}, 5.32958).at(0).at("ok") == false, "compare unrounded std");
            for (auto tf : {Json{{"affine_2x3", {1, 0, 0, 0, 0, 0}}},
                            Json{{"affine_2x3", {1, 0, 0, 0, 1e-13, 0}}},
                            Json{{"affine_2x3", {1, 0, 0, 0, "NaN", 0}}},
                            Json{{"affine_matrix", {{1,0,0},{0,1,0},{0,0,0}}}}}) {
                Json invalid = row({uniformDet});
                invalid["transform"] = tf;
                const auto rows = measure({invalid, row({gapDetHigh})});
                check(rows.at(0).at("sample_results").empty() && rows.at(1).at("sample_results").size() == 1,
                    "invalid transform skipped without losing other row geometry");
            }

            const auto holeArc = buildSyntheticRingDet(260, 240, 130, 120, 82, 70, true, "arc", 0.9, Json(), true);
            std::vector<uint8_t> mask;
            int w, h, x, y;
            double cx, cy, r;
            check(ring_width_std::TryExtractOriginalBinaryMask(holeArc, {1,0,0,0,1,0,0,0,1},
                true, 260, 240, true, 260, 240, mask, w, h, x, y) &&
                ring_width_std::FitInnerCircle(mask, w, h, x, y, cx, cy, r) && std::hypot(cx - 130, cy - 120) <= 1,
                "off-center 4x4 hole must not become the inner circle");
            const auto holeStd = measure({row({holeArc})}).at(0).at("sample_results").at(0).at("extra_info").at("ring_width_std").get<double>();
            std::printf("ring std=%.17g arc=%.17g hole=(%.12f,%.12f) std=%.17g\n", uStd, aStd, cx, cy, holeStd);

            // 非正方形掩码，四边和内部均有非对称标记。
            const std::array<double, 9> maps[] = {
                {-1,0,99,0,1,0,0,0,1}, {0,1,0,-1,0,6,0,0,1},
                {-1,0,99,0,-1,6,0,0,1}, {0,-1,99,1,0,0,0,0,1}
            };
            cv::Mat original = cv::Mat::zeros(7, 100, CV_8U);
            for (cv::Point p : {cv::Point(99,1), {0,3}, {7,0}, {21,6}, {45,4}}) original.at<uchar>(p) = 255;
            for (int k = 0; k < 4; ++k) {
                cv::Mat local;
                if (k == 0) cv::flip(original, local, 1);
                else cv::rotate(original, local, k - 1);
                check(ring_width_std::TryExtractOriginalBinaryMask(Json{{"mask_rle", MatToMaskInfo(local)}}, maps[k],
                    true, local.cols, local.rows, true, 100, 7, mask, w, h, x, y) &&
                    x == 0 && y == 0 && w == 100 && h == 7, "edge pixels must not be cropped");
                for (int p = 0; p < 700; ++p)
                    check((mask[p] != 0) == (original.data[p] != 0), "exact flip/rotation pixel restoration");
            }

            // 3) 空输入、std_threshold 阈值判定与粘性合并
            ExecutionContext ringCtx3;
            auto mod3 = ringFactory(3, "RingWidthStd", Json::object({{"category_name", "missing"}}), &ringCtx3);
            const ModuleIO io3 = mod3->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({uniformDet})}}
            }));
            check(io3.ResultList.at(0).at("sample_results").empty() && !io3.ResultList.at(0).contains("ok"),
                "unmatched category without threshold returns empty sample_results without ok/reason");

            ExecutionContext thrOkCtx;
            auto thrOkMod = ringFactory(31, "RingWidthStd", Json::object({{"std_threshold", "5"}}), &thrOkCtx);
            const ModuleIO thrOkIo = thrOkMod->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({uniformDet})}}
            }));
            check(thrOkIo.ResultList.at(0).at("ok").get<bool>() == true && thrOkIo.ResultList.at(0).at("reason").is_null(),
                "std <= threshold sets ok=true and reason=null");

            ExecutionContext thrNgCtx;
            auto thrNgMod = ringFactory(32, "RingWidthStd", Json::object({{"std_threshold", "5"}}), &thrNgCtx);
            const ModuleIO thrNgIo = thrNgMod->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({gapDetHigh})}}
            }));
            check(thrNgIo.ResultList.at(0).at("ok").get<bool>() == false &&
                  thrNgIo.ResultList.at(0).at("reason") == Json::array({"标准差为 5.3296 > 阈值 5"}),
                "std > threshold sets ok=false and exact formatted reason");

            ExecutionContext stickyCtx;
            auto stickyMod = ringFactory(33, "RingWidthStd", Json::object({{"std_threshold", 5.0}}), &stickyCtx);
            const ModuleIO stickyIo = stickyMod->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"ok", false},
                     {"reason", Json::array({"上游异常"})}, {"sample_results", Json::array({uniformDet})}}
            }));
            check(stickyIo.ResultList.at(0).at("ok").get<bool>() == false &&
                  stickyIo.ResultList.at(0).at("reason") == Json::array({"上游异常"}),
                "sticky ok=false from upstream is preserved");

            ExecutionContext missImgCtx;
            auto missImgMod = ringFactory(34, "RingWidthStd", Json::object({{"std_threshold", "5"}}), &missImgCtx);
            const ModuleIO missImgIo = missImgMod->Process(ringImages, Json::array());
            check(missImgIo.ResultList.size() == 1 &&
                  missImgIo.ResultList.at(0).at("ok").get<bool>() == false &&
                  missImgIo.ResultList.at(0).at("reason") == Json::array({"未检测到有效圆环目标"}),
                "unmatched image without local entry gets NG local entry when std_threshold set");

            for (const Json& badThr : {Json(-0.1), Json("abc"), Json(true), Json("1_0"), Json("NaN"), Json("Inf"), Json("-1"), Json("0x10")}) {
                bool threwBadThr = false;
                try {
                    ExecutionContext badThrCtx;
                    auto badThrMod = ringFactory(35, "RingWidthStd", Json::object({{"std_threshold", badThr}}), &badThrCtx);
                    (void)badThrMod->Process(ringImages, Json::array({
                        Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({uniformDet})}}
                    }));
                } catch (const std::invalid_argument&) {
                    threwBadThr = true;
                }
                check(threwBadThr, "invalid std_threshold throws invalid_argument");
            }

            // 4) 非对象 extra_info 抛异常
            bool threwBadExtra = false;
            try {
                Json badDet = uniformDet;
                badDet["extra_info"] = Json::array({1, 2});
                ExecutionContext badCtx;
                auto badMod = ringFactory(4, "RingWidthStd", Json::object(), &badCtx);
                (void)badMod->Process(ringImages, Json::array({
                    Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({badDet})}}
                }));
            } catch (const std::invalid_argument&) {
                threwBadExtra = true;
            }
            check(threwBadExtra, "non-object extra_info throws invalid_argument");

            // 5) 前置裁图坐标还原与 output/return_json 透传（含阈值判定透传）
            const Json uncropped7050 = buildSyntheticRingDet(260, 240, 130, 120, 70, 50, false, "ring", 0.92);
            ExecutionContext ref7050Ctx;
            auto ref7050Mod = ringFactory(50, "RingWidthStd", Json::object(), &ref7050Ctx);
            const ModuleIO ref7050Io = ref7050Mod->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({uncropped7050})}}
            }));
            const double expected7050Std = ref7050Io.ResultList.at(0).at("sample_results").at(0).at("extra_info").at("ring_width_std").get<double>();

            const Json cropDet = buildSyntheticRingDet(200, 200, 100, 90, 70, 50, false, "ring", 0.92);
            TransformationState cropState(260, 240);
            cropState.CropBox = {30, 30, 200, 200};
            cropState.AffineMatrix2x3 = {1.0, 0.0, -30.0, 0.0, 1.0, -30.0};
            cropState.OutputSize = {200, 200};
            const cv::Mat cropMat = cv::Mat::zeros(200, 200, CV_8UC3);
            const ModuleImage cropWrap(cropMat, ringImg, cropState, 0);
            ExecutionContext cropCtx;
            auto mod5 = ringFactory(5, "RingWidthStd", Json::object({{"std_threshold", "5"}}), &cropCtx);
            const ModuleIO cropIo = mod5->Process({cropWrap}, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"transform", cropState.ToJson()},
                     {"sample_results", Json::array({cropDet})}}
            }));
            auto retFactory = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(retFactory), "output/return_json registered");
            auto retMod = retFactory(6, "ReturnJson", Json::object(), &cropCtx);
            (void)retMod->Process(cropIo.ImageList, cropIo.ResultList);
            const auto payloads = cropCtx.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
            check(!payloads.empty() && !payloads.back().Payload.ByImage.empty() &&
                  !payloads.back().Payload.ByImage[0].Results.empty(), "return_json produced result");
            const auto& byImg0 = payloads.back().Payload.ByImage[0];
            const Json& outExtra = byImg0.Results[0].Extra.at("extra_info");
            check(outExtra.size() == 1 &&
                  std::abs(outExtra.at("ring_width_std").get<double>() - expected7050Std) < 1e-6 &&
                  byImg0.HasOk && byImg0.Ok && byImg0.Reason.is_null(),
                  "cropped ring_width_std matches uncropped and return_json preserves ok and slimmed extra_info");

            // 6) polygon 多边形环输入与近似共线细长条带快速收敛保护
            Json outerPoly = Json::array();
            Json innerPoly = Json::array();
            for (int pi = 0; pi < 36; ++pi) {
                const double ang = 2.0 * 3.14159265358979323846 * pi / 36.0;
                outerPoly.push_back(Json::array({130.0 + 60.0 * std::cos(ang), 120.0 + 60.0 * std::sin(ang)}));
                innerPoly.push_back(Json::array({130.0 + 48.0 * std::cos(ang), 120.0 + 48.0 * std::sin(ang)}));
            }
            const Json polyDet = {
                {"category_id", 1}, {"category_name", "poly_ring"}, {"score", 0.90},
                {"polygon", Json::array({outerPoly, innerPoly})}
            };
            ExecutionContext polyCtx;
            auto modPoly = ringFactory(7, "RingWidthStd", Json::object(), &polyCtx);
            const ModuleIO polyIo = modPoly->Process(ringImages, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({polyDet})}}
            }));
            const Json& polyExtra = polyIo.ResultList.at(0).at("sample_results").at(0).at("extra_info");
            check(polyExtra.size() == 1 && polyExtra.at("ring_width_std").get<double>() < 1.5,
                  "polygon ring rasterized and writes only ring_width_std");

            cv::Mat stripRoi = cv::Mat::zeros(14, 600, CV_8UC1);
            for (int sx = 0; sx < 600; ++sx) {
                const int dy = (sx == 300) ? 1 : 0;
                cv::line(stripRoi, cv::Point(sx, dy), cv::Point(sx, 12 + dy), cv::Scalar(255), 1);
            }
            const Json stripDet = {
                {"category_id", 1}, {"category_name", "strip"}, {"score", 0.88},
                {"bbox", Json::array({20, 50, 600, 14})},
                {"mask_rle", MatToMaskInfo(stripRoi)}
            };
            const cv::Mat stripCanvas = cv::Mat::zeros(120, 640, CV_8UC3);
            const std::vector<ModuleImage> stripImgs{
                ModuleImage(stripCanvas, stripCanvas, TransformationState(640, 120), 0)
            };
            ExecutionContext stripCtx;
            auto modStrip = ringFactory(8, "RingWidthStd", Json::object(), &stripCtx);
            const auto tStrip0 = std::chrono::steady_clock::now();
            const ModuleIO stripIo = modStrip->Process(stripImgs, Json::array({
                Json{{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array({stripDet})}}
            }));
            const auto stripMs = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - tStrip0).count();
            check(stripMs < 1000 && stripIo.ResultList.at(0).at("sample_results").empty(),
                  "thin strip with fewer than two hits is rejected quickly");
        }
        const auto modelFilePath = std::filesystem::path(L"Y:\\测试模型\\引脚定位-目标检测_PLUS_s.dvt");
        const auto imgAPath = std::filesystem::path(L"Y:\\测试模型\\引脚定位-目标检测.jpg");
        if (std::filesystem::exists(modelFilePath) && std::filesystem::exists(imgAPath)) {
            ScopedTempDir realModelTempDir("openivs-cpp-real-model-");
            const auto& tmpDir = realModelTempDir.path;
            const auto tmpModel = tmpDir / "openivs_cpp_test_det.dvt";
            const auto tmpA = tmpDir / "openivs_cpp_test_a.jpg";
            std::filesystem::copy_file(modelFilePath, tmpModel, std::filesystem::copy_options::overwrite_existing);
            std::filesystem::copy_file(imgAPath, tmpA, std::filesystem::copy_options::overwrite_existing);

            const std::string modelPath = tmpModel.string();
            const cv::Mat bgrA = cv::imread(tmpA.string(), cv::IMREAD_COLOR);
            check(!bgrA.empty(), "cpp real test image loaded");
            cv::Mat rgbA;
            cv::cvtColor(bgrA, rgbA, cv::COLOR_BGR2RGB);

            auto runSingle = [&](bool withFlip) -> Json {
                Json nodes;
                if (!withFlip) {
                    nodes = Json::array({
                        {{"id", 1}, {"order", 1}, {"type", "input/frontend_image"}, {"inputs", Json::array()}, {"outputs", {{{"type", "image_chan"}, {"links", {1}}}}}},
                        {{"id", 2}, {"order", 2}, {"type", "model/det"}, {"properties", {{"model_path", modelPath}, {"threshold", 0.5}, {"iou_threshold", 0.2}}},
                            {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 1}}}},
                            {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {2}}}, {{"name", "results"}, {"type", "result_chan"}, {"links", {3}}}}}},
                        {{"id", 3}, {"order", 3}, {"type", "output/return_json"}, {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 2}}, {{"name", "results"}, {"type", "result_chan"}, {"link", 3}}}}, {"outputs", Json::array()}}
                    });
                } else {
                    nodes = Json::array({
                        {{"id", 1}, {"order", 1}, {"type", "input/frontend_image"}, {"inputs", Json::array()}, {"outputs", {{{"type", "image_chan"}, {"links", {1}}}}}},
                        {{"id", 2}, {"order", 2}, {"type", "pre_process/image_flip"}, {"properties", {{"direction", "horizontal"}}}, {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 1}}}}, {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {2}}}}}},
                        {{"id", 3}, {"order", 3}, {"type", "model/det"}, {"properties", {{"model_path", modelPath}, {"threshold", 0.5}, {"iou_threshold", 0.2}}},
                            {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 2}}}},
                            {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {3}}}, {{"name", "results"}, {"type", "result_chan"}, {"links", {4}}}}}},
                        {{"id", 4}, {"order", 4}, {"type", "output/return_json"}, {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 3}}, {{"name", "results"}, {"type", "result_chan"}, {"link", 4}}}}, {"outputs", Json::array()}}
                    });
                }
                const auto p = tmpDir / "openivs-cpp-single-dvt.json";
                { std::ofstream f(p, std::ios::binary); f << Json{{"nodes", nodes}}.dump(); }
                FlowGraphModel m;
                check(m.Load(p.string(), 0).value("code", 1) == 0, "cpp single dvt load");
                Json res = m.InferInternal({rgbA}, Json::object());
                std::error_code ec; std::filesystem::remove(p, ec);
                return res["result_list"];
            };

            const Json baseA = runSingle(false);
            const Json baseFlip = runSingle(true);
            check(baseA.is_array() && !baseA.empty() && baseFlip.is_array() && !baseFlip.empty(), "cpp single baseline non-empty");

            // 单模型 2 路：第 1 路直接输原图，第 2 路经水平翻转再输入第 2 路，接 merge_results 逐项对比 category_name 与 bbox
            const Json nodes2 = Json::array({
                {{"id", 1}, {"order", 1}, {"type", "input/frontend_image"}, {"inputs", Json::array()}, {"outputs", {{{"type", "image_chan"}, {"links", {1, 2}}}}}},
                {{"id", 2}, {"order", 2}, {"type", "pre_process/image_flip"}, {"properties", {{"direction", "horizontal"}}}, {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 2}}}}, {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {3}}}}}},
                {{"id", 3}, {"order", 3}, {"type", "model/det"}, {"properties", {{"model_path", modelPath}, {"threshold", 0.5}, {"iou_threshold", 0.2}, {"multi_input", true}}},
                    {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 1}}, {{"name", "image_2"}, {"type", "image_chan"}, {"link", 3}}}},
                    {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {4}}}, {{"name", "results"}, {"type", "result_chan"}, {"links", {5}}},
                                 {{"name", "image_2"}, {"type", "image_chan"}, {"links", {6}}}, {{"name", "results_2"}, {"type", "result_chan"}, {"links", {7}}}}}},
                {{"id", 4}, {"order", 4}, {"type", "post_process/merge_results"},
                    {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 4}}, {{"name", "results"}, {"type", "result_chan"}, {"link", 5}},
                                 {{"name", "image_2"}, {"type", "image_chan"}, {"link", 6}}, {{"name", "results_2"}, {"type", "result_chan"}, {"link", 7}}}},
                    {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {8}}}, {{"name", "results"}, {"type", "result_chan"}, {"links", {9}}}}}},
                {{"id", 5}, {"order", 5}, {"type", "output/return_json"}, {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 8}}, {{"name", "results"}, {"type", "result_chan"}, {"link", 9}}}}, {"outputs", Json::array()}}
            });
            FlowGraphModel m2;
            const auto p2 = tmpDir / "openivs-cpp-2lane-dvt.json";
            { std::ofstream f2(p2, std::ios::binary); f2 << Json{{"nodes", nodes2}}.dump(); }
            check(m2.Load(p2.string(), 0).value("code", 1) == 0, "cpp 2lane dvt load");
            Json res2 = m2.InferInternal({rgbA}, Json::object());
            std::error_code ec;
            std::filesystem::remove(p2, ec);
            const auto& sr = res2["result_list"];
            check(sr.is_array() && sr.size() == baseA.size() + baseFlip.size(),
                "cpp 2lane dvt detections match single baselines");
            for (size_t k = 0; k < baseA.size(); ++k) {
                check(sr[k]["category_name"] == baseA[k]["category_name"], "cpp lane1 category match");
                for (size_t b = 0; b < baseA[k]["bbox"].size(); ++b) {
                    check(std::abs(sr[k]["bbox"][b].get<double>() - baseA[k]["bbox"][b].get<double>()) < 1e-3, "cpp lane1 bbox match");
                }
            }
            for (size_t k = 0; k < baseFlip.size(); ++k) {
                const size_t idx2 = baseA.size() + k;
                check(sr[idx2]["category_name"] == baseFlip[k]["category_name"], "cpp lane2 category match");
                for (size_t b = 0; b < baseFlip[k]["bbox"].size(); ++b) {
                    check(std::abs(sr[idx2]["bbox"][b].get<double>() - baseFlip[k]["bbox"][b].get<double>()) < 1e-3, "cpp lane2 bbox match");
                }
            }

            // 验证稀疏空槽（第 1 路断线、第 2 路接图）也能经 FlowGraphModel 正确路由到第 2 路输出
            const Json nodesSparse = Json::array({
                {{"id", 1}, {"order", 1}, {"type", "input/frontend_image"}, {"inputs", Json::array()}, {"outputs", {{{"type", "image_chan"}, {"links", {1}}}}}},
                {{"id", 2}, {"order", 2}, {"type", "model/det"}, {"properties", {{"model_path", modelPath}, {"threshold", 0.5}, {"iou_threshold", 0.2}, {"multi_input", true}}},
                    {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", nullptr}}, {{"name", "image_2"}, {"type", "image_chan"}, {"link", 1}}}},
                    {"outputs", {{{"name", "image"}, {"type", "image_chan"}, {"links", {2}}}, {{"name", "results"}, {"type", "result_chan"}, {"links", {3}}},
                                 {{"name", "image_2"}, {"type", "image_chan"}, {"links", {4}}}, {{"name", "results_2"}, {"type", "result_chan"}, {"links", {5}}}}}},
                {{"id", 3}, {"order", 3}, {"type", "output/return_json"}, {"inputs", {{{"name", "image"}, {"type", "image_chan"}, {"link", 4}}, {{"name", "results"}, {"type", "result_chan"}, {"link", 5}}}}, {"outputs", Json::array()}}
            });
            FlowGraphModel mSparse;
            const auto pSparse = tmpDir / "openivs-cpp-sparse-dvt.json";
            { std::ofstream fS(pSparse, std::ios::binary); fS << Json{{"nodes", nodesSparse}}.dump(); }
            check(mSparse.Load(pSparse.string(), 0).value("code", 1) == 0, "cpp sparse dvt load");
            Json resSparse = mSparse.InferInternal({rgbA}, Json::object());
            std::filesystem::remove(pSparse, ec);
            const auto& srSparse = resSparse["result_list"];
            check(srSparse.is_array() && srSparse.size() == baseA.size(),
                "cpp sparse lane2 dvt detections match baseline");
            for (size_t k = 0; k < baseA.size(); ++k) {
                check(srSparse[k]["category_name"] == baseA[k]["category_name"], "cpp sparse category match");
                for (size_t b = 0; b < baseA[k]["bbox"].size(); ++b) {
                    check(std::abs(srSparse[k]["bbox"][b].get<double>() - baseA[k]["bbox"][b].get<double>()) < 1e-3, "cpp sparse bbox match");
                }
            }
            std::filesystem::remove(tmpModel, ec);
            std::filesystem::remove(tmpA, ec);
        }
        std::cout << "algorithm-modules-selftest passed: " << checks << " assertions" << std::endl;
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "algorithm-modules-selftest failed: " << error.what() << std::endl;
        return 1;
    }
}
