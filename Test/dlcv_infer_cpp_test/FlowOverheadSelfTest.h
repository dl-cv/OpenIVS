#pragma once

#include "SlidingMergeSelfTest.h"
#include "flow/FlowGraphModel.h"
#include "flow/modules/ModelMaskInference.h"
#include <fstream>
#include <opencv2/imgproc.hpp>
#include <random>
#include <future>
#include <set>

// 用真实结构化解析器处理模拟模型输出，记录普通批次和单图重试收到的参数。
struct MaskRequestModel : dlcv_infer::Model {
    std::vector<dlcv_infer::json> calls;
    dlcv_infer::json invalidBox;

    dlcv_infer::Result InferBatchPreservingOriginalMask(
        const std::vector<cv::Mat>& images, const dlcv_infer::json& params) {
        using namespace dlcv_infer::flow;
        calls.push_back(params);
        cv::Mat mask(8, 8, CV_8UC1, cv::Scalar(255));
        Json item{{"category_id", 1}, {"category_name", "a"}, {"score", 1.0}, {"area", 64},
                  {"with_bbox", true}, {"bbox", {0, 0, 8, 8}}};
        if (!invalidBox.is_null() && !params.at("with_mask").get<bool>()) {
            item.update(invalidBox);
        } else {
            if (!invalidBox.is_null()) {
                item.erase("bbox");
                item.erase("with_bbox");
                item.erase("area");
            }
            item["with_mask"] = true;
            item["mask"] = {{"width", 8}, {"height", 8}, {"mask_ptr", reinterpret_cast<uintptr_t>(mask.data)}};
        }
        Json samples = Json::array();
        for (size_t i = 0; i < images.size(); ++i) samples.push_back({{"results", Json::array({item})}});
        return ParseToStructResultPreservingOriginalMask({{"sample_results", samples}});
    }
};

static void CheckInstanceMaskRequests() {
    using namespace dlcv_infer::flow;
    using dlcv_infer::flow::detail::ModelMaskInference;
    const Json empty = Json::object(), on{{"with_mask", true}}, off{{"with_mask", false}};
    CompiledGraphPlan plan;
    plan.Nodes.resize(2);
    auto& node = plan.Nodes.front();
    node.NodeId = 1;
    node.IsModelNode = true;
    node.Type = "model/instance_seg";
    auto& consumer = plan.Nodes.back();
    consumer.Type = "output/return_json";
    CompiledChannelBinding link;
    link.ChannelKind = 1;
    link.SrcNodeIdx = 0;
    consumer.ChannelInputs = {link};
    ExecutionContext ctx;
    Json params;
    int batch = -1;
    std::vector<cv::Mat> images{cv::Mat::zeros(12, 12, CV_8UC3)};
    auto run = [&](const Json& props, const Json& outer, bool expected, Json invalid = nullptr, bool single = false) {
        node.BaseProperties = props;
        auto policy = std::make_shared<FlowMaskPolicy>(plan, outer);
        ctx.Set("flow_mask_policy", policy);
        ctx.Set("infer_params", outer);
        MaskRequestModel model;
        model.invalidBox = invalid;
        bool force = false;
        auto infer = [&]() {
            ModelMaskInference mask(typeid(InstanceSegModelModule), 1, &ctx, FlowMaskPolicy::ShouldEmitMask(props),
                                    force, [] { return Json{{"task_type", "实例分割"}}; });
            mask.PrepareParams(empty, 4, params, batch);
            auto result = mask.Infer(model, images, params, single, [] {});
            return mask.ConvertSampleResultToLocalSamples(result.sampleResults.at(0)).at(0);
        };
        const auto item = infer();
        const std::string label = consumer.Type + " " + props.dump() + outer.dump() + invalid.dump();
        if (model.calls.size() != (invalid.is_null() ? 1 : 2) ||
            model.calls.front() != Json{{"batch_size", single ? 1 : 4}, {"with_mask", expected}} ||
            item.at("with_mask") != expected || item.contains("mask_rle") != expected ||
            item.contains("_flow_mask_index") || item.contains("_mask_id") || !policy->Deferred.empty())
            throw std::runtime_error("instance mask request/output " + label);
        if (!invalid.is_null()) {
            if (!force || model.calls.back() != Json{{"batch_size", single ? 1 : 4}, {"with_mask", true}} ||
                params.at("batch_size") != 4 || !item.at("with_bbox").get<bool>() || item.at("area") != 64 ||
                item.at("bbox") != Json::array({0, 0, 8, 8}) || infer().contains("mask_rle") ||
                model.calls.size() != 3 || !model.calls.back().at("with_mask").get<bool>())
                throw std::runtime_error("instance mask fallback " + label);
        }
    };
    run(empty, empty, true);
    for (auto flag : Json::array({true, "true", 1, 1.0, nullptr})) {
        run({{"with_mask", flag}}, on, true);
        run(on, {{"with_mask", flag}}, true);
    }
    for (auto flag : Json::array({false, "false", 0, 0.0})) {
        run({{"with_mask", flag}}, on, false);
        run(on, {{"with_mask", flag}}, false);
    }
    run(empty, off, false);
    for (const auto& bad : Json::parse(R"([{"area":0},{"with_bbox":false},{"bbox":[]},{"bbox":[0,1,2]},
        {"bbox":[0,0,0,1]},{"bbox":[0,0,1,-1]}])")) {
        run(off, empty, false, bad);
        run(empty, off, false, bad, true);
    }
    for (auto name : {"post_process/mask_to_rbox", "features/contour_smooth", "features/poly_filter",
                      "post_process/sliding_merge", "unknown"}) {
        consumer.Type = name;
        run(off, on, true);
        run(on, off, true);
        run(off, off, true);
    }
    for (auto name : {"features/result_filter_advanced", "pre_process/image_generation"}) {
        consumer.Type = name;
        const char* key = consumer.Type == "features/result_filter_advanced" ? "enable_mask_area" : "mask_mode";
        consumer.BaseProperties = {{key, true}};
        run(off, off, true);
        run(off, {{"with_mask", false}, {key, false}}, false);
        consumer.BaseProperties = empty;
        run(empty, empty, false);
    }
    consumer.Type = "post_process/count_results";
    run(off, empty, false);
    consumer.ChannelInputs.clear();
    run(empty, empty, false);
    for (auto type : {&typeid(DetModelModule), &typeid(RotatedBBoxModelModule), &typeid(SemanticSegModelModule),
                      &typeid(ClsModelModule), &typeid(OcrModelModule)}) {
        const bool box = *type == typeid(DetModelModule) || *type == typeid(RotatedBBoxModelModule);
        bool force = false;
        ModelMaskInference mask(*type, 1, &ctx, true, force, [type] {
            return Json{{"task_type", *type == typeid(RotatedBBoxModelModule) ? "旋转框检测" : "目标检测"}};
        });
        MaskRequestModel model;
        mask.PrepareParams(empty, 4, params, batch);
        mask.Infer(model, images, params, false, [] {});
        if (model.calls.size() != 1 || model.calls.front().at("with_mask") != !box)
            throw std::runtime_error("non-instance mask request");
    }
}

static void CheckInferParamsDoNotOverrideNodes() {
    using namespace dlcv_infer::flow;
    const Json flow = Json{{"nodes", Json::array({
        Json{{"id", 1}, {"order", 1}, {"type", "input/frontend_image"},
             {"outputs", Json::array({
                 Json{{"type", "image_chan"}, {"links", Json::array({10})}},
                 Json{{"type", "result_chan"}, {"links", Json::array({11})}}})}},
        Json{{"id", 2}, {"order", 2}, {"type", "input/build_results"},
             {"properties", Json{{"category_name", "orig"}, {"score", 0.9},
                                 {"bbox_x", 0.0}, {"bbox_y", 0.0}, {"bbox_w", 10.0}, {"bbox_h", 10.0}}},
             {"inputs", Json::array({
                 Json{{"type", "image_chan"}, {"link", 10}},
                 Json{{"type", "result_chan"}, {"link", 11}}})},
             {"outputs", Json::array({
                 Json{{"type", "image_chan"}, {"links", Json::array({20})}},
                 Json{{"type", "result_chan"}, {"links", Json::array({21})}}})}},
        Json{{"id", 3}, {"order", 3}, {"type", "output/return_json"},
             {"inputs", Json::array({
                 Json{{"type", "image_chan"}, {"link", 20}},
                 Json{{"type", "result_chan"}, {"link", 21}}})},
             {"outputs", Json::array()}}})}};
    std::string tempPath;
#ifdef _WIN32
    char tmpDirBuf[MAX_PATH] = {0};
    GetTempPathA(MAX_PATH, tmpDirBuf);
    tempPath = std::string(tmpDirBuf) + "openivs_no_override_selftest.json";
#else
    tempPath = "/tmp/openivs_no_override_selftest.json";
#endif
    {
        std::ofstream ofs(tempPath, std::ios::binary);
        if (!ofs) throw std::runtime_error("write temp flow json failed");
        ofs << flow.dump();
    }
    struct Cleanup { std::string Path; ~Cleanup() { std::remove(Path.c_str()); } } cleanup{tempPath};
    FlowGraphModel model;
    if (model.Load(tempPath, 0).value("code", 1) != 0) throw std::runtime_error("flow load failed");
    const cv::Mat img(32, 32, CV_8UC3, cv::Scalar::all(0));
    const Json out = model.InferOneOutJson(img, Json{{"batch_size", 1}, {"top_k", 3}, {"category_name", "hijacked"}});
    if (!out.is_array() || out.size() != 1 || out[0].value("category_name", std::string()) != "orig") {
        throw std::runtime_error("infer_params must not override flow node properties");
    }
}

static int RunFlowOverheadSelfTest() {
    CheckInstanceMaskRequests();
    CheckInferParamsDoNotOverrideNodes();
    using namespace dlcv_infer::flow;
    auto require = [](bool ok, const char* message) {
        if (!ok) throw std::runtime_error(message);
    };
    using dlcv_infer::flow::detail::ClsRescalePadSpec;
    auto info = Json::parse(R"({"task_type":" ClS ","model_info":{
        "input_shapes":{"input":{"min_shape":[1,3,32,32],"max_shape":[8,3,320,320]}},
        "pipeline":[{"type":"LoadImageFromFile"},{"type":"Rescale","keep_ratio":true,
            "min_size":[32,32],"max_size":[320,320],"interpolation":"bilinear"},
            {"type":"Padding","size_divisor":64,"pad_value":0},{"type":"Normalize"}]}})");
    auto spec = ClsRescalePadSpec::Parse(info);
    cv::Mat half(65, 640, CV_8UC1, cv::Scalar::all(11));
    auto rounded = spec.Apply(half);
    require(rounded.size() == cv::Size(320,64) && rounded.at<uchar>(32,0) == 11 &&
        rounded.at<uchar>(33,0) == 0, "round half away");
    std::set<int> bins;
    for (int w : {12,32,64,65,100,129,160,193,234,257,312,404}) {
        cv::Mat raw(40, w, CV_8UC3, cv::Scalar::all(19));
        auto out = spec.Apply(raw);
        require(out.cols % 64 == 0 && out.rows % 64 == 0 && out.cols <= 320 &&
            spec.Apply(out).data == out.data && out.at<cv::Vec3b>(0,0)[0] == 19, "cls idempotence");
        if (w < 32) {
            require(out.size() == cv::Size(64,128) && out.at<cv::Vec3b>(106,31)[1] == 19 &&
                out.at<cv::Vec3b>(107,31)[1] == 0, "minimum correction");
        } else {
            require(out.rows == 64 && out.at<cv::Vec3b>(63,0)[2] == 0, "bottom padding");
            bins.insert(out.cols);
        }
    }
    require(bins.size() == 5, "cls buckets");
    cv::Mat raw(60, 70, CV_8UC1), wide(60, 70, CV_16UC1), bgra(60, 70, CV_8UC4);
    auto directInfo = Json::parse(R"({"backend":"tensorrt","input_shapes":{"min_shape":[1,3,32,32],"opt_shape":[128,3,128,128],"max_shape":[128,3,320,320]},"model_info":{"task_type":"分类"},"pipeline":[{"type":"LoadImageFromFile"},{"type":"Rescale","keep_ratio":true,"min_size":[32,32],"max_size":[320,320],"scale_factor":1},{"type":"Padding","pad_value":0,"size_divisor":64},{"type":"Normalize"},{"type":"ImageToTensor"},{"type":"Collect"}]})");
    require(spec.Apply(wide).data == wide.data && spec.Apply(bgra).data == bgra.data &&
        spec.Apply(raw).size() == cv::Size(128,64) && ClsRescalePadSpec::Parse(directInfo).Apply(raw).size() == cv::Size(128,64) &&
        ClsRescalePadSpec::ReadTaskType(directInfo) == "分类", "cls type");
    auto canOmit = [](const std::type_info& type, const Json& info) {
        return dlcv_infer::flow::detail::ModelMaskInference::CanOmitInferMask(type, [&] { return info; });
    };
    require(canOmit(typeid(DetModelModule), {{"model_info", {{"task_type", "目标检测"}}}}) &&
        canOmit(typeid(InstanceSegModelModule), {{"model_info", {{"task_type", "实例分割"}}}}) &&
        !canOmit(typeid(DetModelModule), {{"task_type", "目标检测"}, {"model_info", {{"task_type", "语义分割"}}}}) &&
        !canOmit(typeid(SemanticSegModelModule), {{"model_info", {{"task_type", "语义分割"}}}}), "mask demand");
    for (int k = 0; k < 24; k++) {
        auto bad = info; auto& pipe = bad["model_info"]["pipeline"];
        if (k == 0) pipe[3]["type"] = "CenterCrop"; else if (k == 1) pipe[1]["scale_factor"] = 0.9999991;
        else if (k == 2) std::swap(pipe[2],pipe[3]); else if (k == 3) pipe[2]["pad_val"] = 0;
        else if (k == 4) bad["model_info"]["input_shapes"]["input"]["max_shape"][3] = 100; else if (k == 5) bad["task_type"] = "det";
        else if (k == 6) pipe[1]["keep_ratio"] = false; else if (k == 7) bad["model_info"]["input_shapes"]["other"] = nullptr;
        else if (k == 8) pipe[1]["max_size"][0] = 100; else if (k == 9) pipe[1]["align_corners"] = true;
        else if (k == 10) bad["model_info"]["input_shapes"]["input"]["opt_shape"] = Json::array({-1});
        else if (k == 11) bad["model_info"]["input_shapes"]["input"]["extra"] = 1;
        else if (k == 12) bad["input_shapes"] = Json::parse(R"({"min_shape":[1,1,32,32],"max_shape":[8,1,320,320]})");
        else if (k == 13) bad["pipeline"] = "invalid"; else if (k == 14) bad["model_info"]["model_info"] = Json{{"pipeline","bad"}};
        else if (k == 15) { bad["task_type"] = "   "; bad["model_info"]["task_type"] = "cls"; }
        else if (k == 16) bad["input_shapes"] = Json::parse(R"({"min_shape":[1.0,3,32,32],"max_shape":[8,3,320,320]})");
        else if (k == 17) { bad["pipeline"] = pipe; pipe[1]["min_size"][0] = 32.0; }
        else if (k == 18) { bad["model_info"]["input_shapes"]["input"]["min_shape"] = Json::array({1, 1, 32, 32}); bad["model_info"]["input_shapes"]["input"]["max_shape"] = Json::array({2, 1, 65537, 320}); }
        else if (k == 19) { bad["pipeline"] = pipe; bad["pipeline"][3]["tag"] = int64_t(9007199254740992LL); pipe[3]["tag"] = int64_t(9007199254740993LL); }
        else if (k == 20) { bad["pipeline"] = pipe; bad["pipeline"][3]["tag"] = int64_t(9007199254740992LL); bad["model_info"]["model_info"] = Json{{"pipeline", pipe}}; pipe[3]["tag"] = 9007199254740992.0; bad["model_info"]["model_info"]["pipeline"][3]["tag"] = int64_t(9007199254740993LL); }
        else if (k == 21 || k == 22) { bad["pipeline"] = pipe; bad["model_info"]["model_info"] = Json{{"pipeline", pipe}}; pipe[3]["tag"] = int64_t(-1); bad["pipeline"][3]["tag"] = k == 21 ? Json(-1.0) : Json(uint64_t(18446744073709551615ULL)); bad["model_info"]["model_info"]["pipeline"][3]["tag"] = k == 21 ? Json(uint64_t(18446744073709551615ULL)) : Json(-1.0); }
        else { Json* tail = &bad; for (int d = 0; d < 3; ++d) { if (!tail->contains("model_info")) (*tail)["model_info"] = Json::object(); tail = &((*tail)["model_info"]); } }
        require(ClsRescalePadSpec::Parse(bad).Apply(raw).data == raw.data, "cls fallback");
    }
    auto numEq = info; numEq["pipeline"] = info["model_info"]["pipeline"]; numEq["model_info"]["pipeline"][2]["pad_value"] = 0.0; int pnw = 0, pnh = 0, ppw = 0, pph = 0; int64_t pbytes = 0;
    require(ClsRescalePadSpec::Parse(numEq).Apply(raw).size() == cv::Size(128, 64) && spec.TryPlan(raw, pnw, pnh, ppw, pph, pbytes) && ppw == 128 && pph == 64 && pbytes == 128 * 64 * 3 && ClsRescalePadSpec::ChunkLimit(128, pbytes) == 128 && ClsRescalePadSpec::ChunkLimit(128, 48LL << 20) == 5, "cls pad num eq and chunk cap");
    struct ParseModel : dlcv_infer::Model { using Model::ParseToStructResultPreservingOriginalMask; } pm;
    Json badCpp = Json::parse(R"({"sample_results":[{"results":[{"category_id":0,"category_name":"a","score":0.5,"area":0,"bbox":[1,2],"with_mask":null,"angle":0.5},{"category_id":0,"category_name":"a","score":0.5,"area":1,"bbox":[1,2,3,4],"with_bbox":null,"with_mask":true,"mask":null},{"category_id":0,"category_name":"a","score":0.5,"area":1,"bbox":[1,2,3,4],"with_mask":true,"mask":{"width":4,"height":4,"mask_ptr":-1}},{"category_id":0,"category_name":"a","score":0.5,"area":1,"bbox":[1,2,3,4],"with_mask":true,"mask":{"width":1,"height":1,"mask_ptr":9223372036854775808}},{"category_id":0,"category_name":"a","score":0.5,"area":1,"bbox":[1,2,3,4],"with_mask":true,"mask":{"width":65537,"height":65537,"mask_ptr":1}}]},{"results":[{"category_id":0,"category_name":"a","score":0.5,"area":0,"bbox":[],"with_bbox":false,"with_angle":false,"with_mask":false,"extra_info":{"polyline":[[10,20],[30,40]]}}]}]})");
    const auto parsedBad = pm.ParseToStructResultPreservingOriginalMask(badCpp); const auto& cr = parsedBad.sampleResults.at(0).results;
    require(cr.size() == 5 && !cr[0].withBbox && cr[0].area == 0.0f && cr[0].withAngle && !cr[1].withBbox && std::all_of(cr.begin(), cr.end(), [](const dlcv_infer::ObjectResult& o) { return !o.withMask && o.mask.empty(); }) && ClsRescalePadSpec::HasSpatialOutput(parsedBad.sampleResults.at(1)), "cpp bad masks");
    cv::Mat src(317, 509, CV_8UC3);
    cv::RNG rng(127);
    rng.fill(src, cv::RNG::UNIFORM, 0, 256);
    ModuleImage image(src, src, TransformationState(src.cols, src.rows), 0);
    const auto entry = [&](const Json& dets) { return SlidingMergeSelfTestEntry(0, image, dets); };
    auto module = [](const std::string& type, const Json& props) {
        auto factory = ModuleRegistry::Get(type);
        if (!factory) throw std::runtime_error("missing " + type);
        return factory(1, "", props, nullptr);
    };

    // Confidence decreases in input order. Exhaustively compare every surviving predecessor.
    auto grid = [&](int count, double threshold) {
        Json dets = Json::array(), expected = Json::array();
        std::vector<cv::Rect2d> kept;
        for (int i = 0; i < count; ++i) {
            cv::Rect2d box(rng.uniform(-750, 750), rng.uniform(-650, 650),
                           rng.uniform(5, 320), rng.uniform(5, 320));
            if (i < 2) box = cv::Rect2d(-50000, -50000, 100000, 100000);
            if (i == 2) box.width = 0;
            if (threshold > .9 && i > 2) box = cv::Rect2d(i % 100, i % 73, 2100, 2100);
            auto det = SlidingMergeSelfTestDet(1, "a", 1.0 - i / 1000., box.x, box.y, box.width, box.height);
            dets.push_back(det);
            bool drop = false;
            for (const auto& prior : kept) {
                const auto area = (prior & box).area();
                if (area / (box.area() + prior.area() - area) > threshold) { drop = true; break; }
            }
            if (!drop) { expected.push_back(det); kept.push_back(box); }
        }
        auto dedup = module("post_process/bbox_iou_dedup", {{"keep_strategy", "high_confidence"}, {"iou_threshold", threshold}});
        Json input = Json::array({entry(dets)});
        auto out = dedup->Process({image, image}, input);
        require(out.ResultList.at(0).at("sample_results") == expected && input.at(0) == entry(dets), "grid mismatch");
    };
    grid(32, .2);
    grid(900, .2);
    grid(300, .9999);
    auto dedup = module("post_process/bbox_iou_dedup", Json::object());
    auto other = image;
    other.OriginalImage = cv::Mat(src.size(), src.type(), cv::Scalar::all(0));
    auto repeated = entry(Json::array({SlidingMergeSelfTestDet(1, "a", 1, 4, 6, 24, 36)}));
    auto second = repeated;
    second["origin_index"] = 1;
    Json input = Json::array({repeated, second});
    require(dedup->Process({image, image}, input).ResultList.at(1).at("sample_results").empty(), "shared image");
    require(dedup->Process({image, other}, input).ResultList == input, "distinct images");

    // 过滤掉原图 0 后，槽位 0、1 分别来自原图 1、2。原图 2 的第二个分支仍要去重。
    ModuleImage a(src, src, image.TransformState, 1);
    ModuleImage b(other.OriginalImage, other.OriginalImage, image.TransformState, 2);
    ModuleImage branch(b.OriginalImage, b.OriginalImage, image.TransformState, 2);
    auto firstBox = SlidingMergeSelfTestEntry(0, a, repeated.at("sample_results"));
    auto nextBox = SlidingMergeSelfTestEntry(1, b, repeated.at("sample_results"));
    const Json shifted = Json::array({firstBox, nextBox});
    require(dedup->Process({a, b}, shifted).ResultList == shifted, "shifted origins");
    firstBox.erase("origin_index");
    nextBox.erase("origin_index");
    const Json slots = Json::array({firstBox, nextBox});
    require(dedup->Process({a, b}, slots).ResultList == slots, "slots only");
    firstBox["image_id"] = a.ImageId;
    nextBox["image_id"] = b.ImageId;
    nextBox["index"] = 0;
    auto duplicate = SlidingMergeSelfTestEntry(2, branch, repeated.at("sample_results"));
    duplicate["image_id"] = branch.ImageId;
    auto out = dedup->Process({a, b, branch}, Json::array({firstBox, nextBox, duplicate})).ResultList;
    require(out.at(0) == firstBox && out.at(1) == nextBox && out.at(2).at("sample_results").empty(),
        "image id before stale slot and same original across branches");
    require(dedup->Process({image}, input).ResultList == input, "filtered original");
    auto reordered = input;
    reordered[0]["index"] = reordered[1]["index"] = 1;
    require(dedup->Process({b, image}, reordered).ResultList == reordered, "reordered orphan");
    require(dedup->Process({image}, Json::array({repeated, reordered[1]})).ResultList[1]["sample_results"].empty(),
        "single original with separate branch indices");
    nextBox["index"] = 1;
    nextBox["image_id"] = b.ImageId = a.ImageId;
    const Json copiedIds = Json::array({firstBox, nextBox});
    require(dedup->Process({a, b}, copiedIds).ResultList == copiedIds, "copied image id");

    Json crops = Json::array();
    std::vector<cv::Mat> reference;
    auto addCrop = [&](double x, double y, double w, double h, double angle) {
        auto det = SlidingMergeSelfTestDet(1, "a", 1, x, y, w, h);
        det["with_angle"] = true;
        det["angle"] = angle;
        crops.push_back(det);
        auto matrix = cv::getRotationMatrix2D(cv::Point2f(float(x), float(y)), angle * 180. / CV_PI, 1.);
        matrix.at<double>(0, 2) += w / 2 - x;
        matrix.at<double>(1, 2) += h / 2 - y;
        cv::Mat full;
        cv::warpAffine(src, full, matrix, cv::Size(int(w), int(h)));
        reference.push_back(full);
    };
    for (int i = 0; i < 140; ++i)
        addCrop(rng.uniform(-35., 545.), rng.uniform(-40., 355.), 57.25, 43.75, rng.uniform(-3.14, 3.14));
    for (double x : {-3000., 2000., .5, 211.5 + .5 / 1024., 211.5 - .5 / 1024.})
        for (int size : {1, 63, 650}) addCrop(x, 120.5, size, size, 0.);
    auto crop = module("pre_process/image_generation", Json::object());
    auto generated = crop->Process({image}, Json::array({entry(crops)}));
    require(generated.ImageList.size() == reference.size(), "crop count");
    for (size_t i = 0; i < reference.size(); ++i)
        require(cv::norm(generated.ImageList[i].ImageObject, reference[i], cv::NORM_INF) == 0, "warp pixels");

    auto w0 = SlidingMergeSelfTestWindowXY(src, src, 0, 0, 0, 0, 2, 1);
    auto w1 = SlidingMergeSelfTestWindowXY(src, src, 10, 0, 1, 0, 2, 1);
    const Json mode = {{"merge_mode", "min_area_rect"}, {"merge_by_category", true}};
    Json left = Json::array(), right = Json::array(), serial = Json::array();
    for (int i = 0; i < 20; ++i) {
        auto mask = SlidingMergeBuildTiltedMask(60, 60, 30.f, 30.f, 40.f, 12.f, float(i * 4));
        auto det = SlidingMergeSelfTestSegDet(i, std::to_string(i), .9, 30, 40, 64, 68, mask);
        auto shifted = det;
        shifted["bbox"][0] = 20;
        left.push_back(det);
        right.push_back(shifted);
        auto one = RunSlidingMergeSelfTestModule({w0, w1}, {Json::array({det}), Json::array({shifted})}, mode);
        require(SlidingMergeSelfTestSamples(one).size() == 1, "window matching");
        serial.push_back(SlidingMergeSelfTestSamples(one).at(0));
    }
    auto parallel = RunSlidingMergeSelfTestModule({w0, w1}, {left, right}, mode);
    require(SlidingMergeSelfTestSamples(parallel) == serial, "parallel geometry");

    auto body = SlidingMergeSelfTestDet(1, "noumenon", 1, 100, 100, 60, 20);
    const Json shared = Json::array({entry(Json::array({body})), Json{{"type", "other"}}});
    for (const auto& type : {"post_process/text_replacement", "post_process/pad_post_process"}) {
        auto op = module(type, {{"mapping", {{"noumenon", "new"}}}});
        Json owned = shared;
        auto original = op->Process({image}, shared);
        auto moved = op->ProcessOwned({image}, std::move(owned));
        require(original.ResultList == moved.ResultList && shared.at(0).at("sample_results").at(0) == body,
                "branch isolation");
    }
    Json batch = Json::array();
    for (int i = 0; i < 8; ++i) {
        auto distinct = body;
        distinct["category_id"] = i;
        batch.push_back(SlidingMergeSelfTestEntry(i, image, Json::array({distinct})));
    }
    const Json baseline = batch;
    const Json cropInput = Json::array({entry(Json::array({crops[0]}))});
    std::vector<std::future<std::vector<std::string>>> workers;
    for (int i = 0; i < 4; ++i) workers.push_back(std::async(std::launch::async, [&] {
        auto generator = module("pre_process/image_generation", Json::object());
        auto text = module("post_process/text_replacement", {{"mapping", {{"noumenon", "new"}}}});
        auto pad = module("post_process/pad_post_process", Json::object());
        std::vector<std::string> ids;
        // Interrupt after a valid item and reuse the same module on the next request.
        auto broken = cropInput;
        auto invalid = crops[0];
        invalid["bbox"][0] = "invalid";
        broken.at(0).at("sample_results").push_back(invalid);
        try {
            generator->Process({image}, broken);
            throw std::runtime_error("expected invalid crop");
        } catch (const Json::type_error&) {}
        for (int n = 0; n < 24; ++n) {
            auto view = generator->Process({image}, cropInput);
            auto& child = view.ImageList.at(0);
            require(cv::norm(child.ImageObject, reference[0], cv::NORM_INF) == 0, "concurrent warp");
            ids.push_back(child.UniqueId);
            auto moved = pad->ProcessOwned({image}, Json(baseline));
            auto renamed = text->ProcessOwned({image}, std::move(moved.ResultList));
            require(renamed.ResultList.size() == baseline.size(), "owned count");
            for (size_t k = 0; k < baseline.size(); ++k) {
                const auto& items = renamed.ResultList.at(k).at("sample_results");
                require(items.size() == 3 && items.at(0).at("category_id") == int(k) &&
                    items.at(0).at("category_name") == "new" && items.at(1).at("category_name") == "pad" &&
                    items.at(2).at("category_name") == "pad", "owned order");
            }
        }
        return ids;
    }));
    std::set<std::string> ids;
    for (auto& worker : workers)
        for (const auto& id : worker.get()) require(!id.empty() && ids.insert(id).second, "duplicate crop ID");
    require(batch == baseline, "shared batch");
    std::cout << "flow-overhead-selftest passed" << std::endl;
    return 0;
}
