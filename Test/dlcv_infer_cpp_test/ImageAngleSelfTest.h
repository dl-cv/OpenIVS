#pragma once

#include "flow/modules/FlowModuleHelpers.h"

static bool JsonClose(const dlcv_infer::flow::Json& a, const dlcv_infer::flow::Json& b, double tol = 1e-9) {
    if (a.is_number() && b.is_number() && !a.is_boolean() && !b.is_boolean())
        return std::abs(a.get<double>() - b.get<double>()) <= tol;
    if (a.type() != b.type()) return false;
    if (a.is_object()) {
        if (a.size() != b.size()) return false;
        for (auto it = a.begin(); it != a.end(); ++it) {
            if (!b.contains(it.key()) || !JsonClose(it.value(), b.at(it.key()), tol)) return false;
        }
        return true;
    }
    if (a.is_array()) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i)
            if (!JsonClose(a.at(i), b.at(i), tol)) return false;
        return true;
    }
    return a == b;
}

static int RunImageAngleSelfTest(int argc, wchar_t** argv) {
    using namespace dlcv_infer::flow;
    if (argc != 3) throw std::invalid_argument("image-angle-selftest <cases.json>");
    std::ifstream stream{std::filesystem::path(argv[2])};
    Json cases;
    stream >> cases;
    auto factory = ModuleRegistry::Get("post_process/image_angle");
    if (!factory) throw std::runtime_error("image_angle not registered");
    cv::Mat mat(4, 5, CV_8UC3, cv::Scalar::all(7));
    for (const auto& test : cases) {
        std::vector<ModuleImage> images;
        for (const auto& matrix : test.at("matrices")) {
            TransformationState state(5, 4);
            if (!matrix.is_null()) state.AffineMatrix2x3 = matrix.get<std::vector<double>>();
            images.emplace_back(mat, mat, state, 7);
        }
        auto module = factory(1, "", test.at("properties"), nullptr);
        const Json original = test.at("input");
        Json input = original;
        for (int run = 0; run < 2; ++run) {
            bool rejected = false;
            ModuleIO output;
            try { output = module->Process(images, input); }
            catch (const std::invalid_argument&) { rejected = true; }
            if (rejected != test.value("error", false)) throw std::runtime_error(test.at("name").get<std::string>() + " rejection mismatch");
            if (!rejected && (!JsonClose(output.ResultList, test.at("expected")) || output.ImageList.size() != images.size()))
                throw std::runtime_error(test.at("name").get<std::string>() + " output mismatch: " + output.ResultList.dump());
            if (!rejected) for (size_t i = 0; i < images.size(); ++i)
                if (output.ImageList[i].InstanceId != images[i].InstanceId || output.ImageList[i].ImageObject.data != mat.data)
                    throw std::runtime_error("image changed");
            if (input != original || mat.at<cv::Vec3b>(0, 0)[0] != 7) throw std::runtime_error("upstream mutated");
        }
        std::cout << "PASS " << test.at("name").get<std::string>() << std::endl;
    }
    // Verify CrossModelLabelMerge propagates angle_snap_delta_rad and avoids double-snapping.
    try {
        const double r1 = 3.14159265358979323846 / 180.0;
        TransformationState state(5, 4);
        state.AffineMatrix2x3 = {std::cos(r1), std::sin(r1), 0.0, -std::sin(r1), std::cos(r1), 0.0};
        ModuleImage img(mat, mat, state, 7);
        ExecutionContext ctx;
        std::vector<ModuleImage> imgs{img};
        FlowRelations::GetFromContext(&ctx)->RegisterImages(imgs);
        Json kindIn = Json::array({MakeLocalResult(0, &img, Json::array({Json{{"category_name", "A"}, {"bbox", Json::array({100.0, 50.0, 200.0, 80.0, r1})}}}))});
        auto angMod = factory(1, "", Json{{"snap_threshold", 3.0}}, &ctx);
        auto angOut = angMod->Process(imgs, kindIn);
        auto mergeFactory = ModuleRegistry::Get("post_process/cross_model_label_merge");
        if (!mergeFactory) throw std::runtime_error("cross_model_label_merge not registered");
        auto merger = mergeFactory(2, "", Json{{"fixed_text", ""}}, &ctx);
        merger->ExtraInputsIn.push_back(ModuleChannel{angOut.ImageList, angOut.ResultList});
        auto merged = merger->Process(imgs, kindIn);
        const auto& det = merged.ResultList.at(0).at("sample_results").at(0);
        const double expW = 200.0 * std::cos(r1) + 80.0 * std::sin(r1);
        const double expH = 200.0 * std::sin(r1) + 80.0 * std::cos(r1);
        if (det.at("category_name") != "A0" ||
            std::abs(det.at("bbox").at(0).get<double>() - 100.0) > 1e-9 ||
            std::abs(det.at("bbox").at(1).get<double>() - 50.0) > 1e-9 ||
            std::abs(det.at("bbox").at(2).get<double>() - expW) > 1e-9 ||
            std::abs(det.at("bbox").at(3).get<double>() - expH) > 1e-9 ||
            std::abs(det.at("bbox").at(4).get<double>()) > 1e-9)
            throw std::runtime_error("cross-model merge snap bbox mismatch: " + det.dump());
        auto merger2 = mergeFactory(3, "", Json{{"fixed_text", ""}}, &ctx);
        merger2->ExtraInputsIn.push_back(ModuleChannel{angOut.ImageList, angOut.ResultList});
        auto merged2 = merger2->Process(merged.ImageList, merged.ResultList);
        if (!JsonClose(det.at("bbox"), merged2.ResultList.at(0).at("sample_results").at(0).at("bbox")))
            throw std::runtime_error("cross-model merge double-snapped bbox");
        std::cout << "PASS cross-model-merge-snap-bbox" << std::endl;

        // Verify non-zero-origin 4-element local [x, y, w, h] promotes to 5-element rotated bbox through merge.
        Json kind4 = Json::array({MakeLocalResult(0, &img, Json::array({Json{{"category_name", "B"}, {"bbox", Json::array({10.0, 20.0, 50.0, 60.0})}, {"with_angle", false}, {"angle", -100.0}}}))});
        auto merged4 = merger->Process(imgs, kind4);
        const auto& det4 = merged4.ResultList.at(0).at("sample_results").at(0);
        const double expW4 = 50.0 * std::cos(r1) + 60.0 * std::sin(r1);
        const double expH4 = 50.0 * std::sin(r1) + 60.0 * std::cos(r1);
        if (det4.at("category_name") != "B0" ||
            det4.at("bbox").size() != 5 ||
            std::abs(det4.at("bbox").at(0).get<double>() - 35.0) > 1e-9 ||
            std::abs(det4.at("bbox").at(1).get<double>() - 50.0) > 1e-9 ||
            std::abs(det4.at("bbox").at(2).get<double>() - expW4) > 1e-9 ||
            std::abs(det4.at("bbox").at(3).get<double>() - expH4) > 1e-9 ||
            std::abs(det4.at("bbox").at(4).get<double>() - (-r1)) > 1e-9 ||
            det4.at("with_angle").get<bool>() != true ||
            std::abs(det4.at("angle").get<double>() - (-r1)) > 1e-9)
            throw std::runtime_error("cross-model merge snap 4-elem bbox mismatch: " + det4.dump());
        std::cout << "PASS cross-model-merge-snap-xywh" << std::endl;

        // Verify CrossModelLabelMerge does not inherit parent entries (allowParent=false).
        {
            TransformationState parentState(10, 10);
            ModuleImage parentImg(cv::Mat(10, 10, CV_8UC3, cv::Scalar::all(3)), cv::Mat(10, 10, CV_8UC3, cv::Scalar::all(3)), parentState, 0);
            ModuleImage childImg = parentImg.DeriveCrop(cv::Mat(5, 5, CV_8UC3, cv::Scalar::all(3)), TransformationState(10, 10), "child-no-parent-inherit");
            ExecutionContext parentCtx;
            std::vector<ModuleImage> pairImgs{parentImg, childImg};
            FlowRelations::GetFromContext(&parentCtx)->RegisterImages(pairImgs);
            Json mainIn = Json::array({MakeLocalResult(0, &childImg, Json::array({Json{{"category_name", "IC"}, {"bbox", Json::array({0.0, 0.0, 4.0, 4.0})}}}))});
            Json parentOnlyOther = Json::array({MakeLocalResult(0, &parentImg, Json::array({Json{{"category_name", "90"}, {"bbox", Json::array({0.0, 0.0, 10.0, 10.0})}}}))});
            parentOnlyOther[0]["angle_snap_delta_rad"] = 0.05;
            auto strictMerger = mergeFactory(4, "", Json{{"fixed_text", ""}}, &parentCtx);
            strictMerger->ExtraInputsIn.push_back(ModuleChannel{std::vector<ModuleImage>{parentImg}, parentOnlyOther});
            auto strictOut = strictMerger->Process(std::vector<ModuleImage>{childImg}, mainIn);
            const auto& strictDet = strictOut.ResultList.at(0).at("sample_results").at(0);
            if (strictDet.at("category_name") != "IC" || strictDet.at("bbox").size() != 4)
                throw std::runtime_error("cross-model merge unexpectedly inherited parent entry: " + strictDet.dump());
            std::cout << "PASS cross-model-merge-no-parent-inherit" << std::endl;
        }

        // 非对称掩膜可区分正负旋转方向。增量为零时保留原始表示。
        cv::Mat localMask = cv::Mat::zeros(2, 4, CV_8UC1);
        localMask.at<uint8_t>(0, 3) = 255;
        const Json maskRle = MatToMaskInfo(localMask);
        const Json box = Json::array({1.0, 2.0, 4.0, 2.0});
        Json snappedDet = {{"bbox", box}, {"mask_rle", maskRle}};
        if (SnapRotatedBboxInPlace(snappedDet, 0.0) || snappedDet.at("mask_rle") != maskRle || snappedDet.at("bbox") != box)
            throw std::runtime_error("zero snap changed detection");
        if (!SnapRotatedBboxInPlace(snappedDet, CV_PI / 2))
            throw std::runtime_error("snap failed");
        const cv::Mat snapped = MaskInfoToMat(snappedDet.at("mask_rle"));
        if (snapped.size() != cv::Size(2, 4) || snapped.at<uint8_t>(0, 0) != 255 || cv::countNonZero(snapped) != 1)
            throw std::runtime_error("snapped mask mismatch");
        Json arrayDet = {{"bbox", box}, {"mask_array", {{0, 0, 0, 1}, {0, 0, 0, 0}}}};
        if (!SnapRotatedBboxInPlace(arrayDet, CV_PI / 2) || arrayDet.contains("mask_array") ||
            arrayDet.at("mask_rle") != snappedDet.at("mask_rle"))
            throw std::runtime_error("array and RLE mask snap disagree");
        std::cout << "PASS snap-rotated-mask-90deg" << std::endl;

        auto outFactory = ModuleRegistry::Get("output/return_json");
        if (!outFactory) throw std::runtime_error("output/return_json not registered");
        const cv::Mat origMat = cv::Mat::zeros(10, 10, CV_8UC3);
        auto checkOutputMask = [&](const std::vector<double>& affine, const Json& bbox,
                                   cv::Size size, cv::Point pixel) {
            TransformationState st(10, 10);
            st.AffineMatrix2x3 = affine;
            ModuleImage im(origMat, origMat, st, 0);
            Json sample = {{"category_name", "A"}, {"score", 1.0}, {"bbox", bbox}, {"mask_rle", maskRle}};
            Json results = Json::array({MakeLocalResult(0, &im, Json::array({sample}))});
            ExecutionContext outCtx;
            auto payloads = std::make_shared<std::vector<FlowFrontendByNodePayload>>();
            outCtx.Set("flow_output_payloads", payloads);
            outFactory(10, "", Json::object(), &outCtx)->Process({im}, results);
            const auto& item = payloads->at(0).Payload.ByImage.at(0).Results.at(0);
            const cv::Mat mapped = MaskInfoToMat(item.MaskRle);
            if (mapped.size() != size || mapped.at<uint8_t>(pixel) != 255 || cv::countNonZero(mapped) != 1)
                throw std::runtime_error("output mask mismatch: " + item.MaskRle.dump());
        };
        const Json rotated = Json::array({5.0, 5.0, 4.0, 2.0, 0.25});
        const std::vector<double> mirror = {-1, 0, 9, 0, 1, 0};
        const std::vector<double> quarterTurn = {0, 1, 0, -1, 0, 9};
        checkOutputMask(mirror, box, {4, 2}, {0, 0});
        checkOutputMask(quarterTurn, box, {2, 4}, {1, 3});
        checkOutputMask(mirror, rotated, {4, 2}, {3, 1});
        checkOutputMask(quarterTurn, rotated, {4, 2}, {3, 0});
        std::cout << "PASS output-map-mask-to-original" << std::endl;
    } catch (const std::exception& ex) {
        std::cerr << "FAIL cross-model-merge-snap-bbox: " << ex.what() << std::endl;
        return 1;
    }
    return 0;
}
