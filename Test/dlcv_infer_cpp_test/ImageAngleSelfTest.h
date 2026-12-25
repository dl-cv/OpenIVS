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

        // Verify SnapRotatedBboxInPlace warps mask_rle on +90 deg snap (asymmetric pixel test).
        {
            cv::Mat asym(2, 4, CV_8UC1, cv::Scalar(0));
            asym.at<uint8_t>(0, 3) = 255; // top-right corner in old 4x2 box
            Json det = Json{
                {"category_name", "M"},
                {"bbox", Json::array({10.0, 10.0, 4.0, 2.0})},
                {"with_angle", false},
                {"angle", -100.0},
                {"mask_rle", MatToMaskInfo(asym)}
            };
            const double halfPi = 3.14159265358979323846 * 0.5;
            if (!SnapRotatedBboxInPlace(det, halfPi))
                throw std::runtime_error("SnapRotatedBboxInPlace failed on +90 deg mask test");
            cv::Mat snapped = MaskInfoToMat(det.at("mask_rle"));
            if (snapped.cols != 2 || snapped.rows != 4 || snapped.at<uint8_t>(0, 0) != 255 || cv::countNonZero(snapped) != 1)
                throw std::runtime_error("snapped mask mismatch: " + det.at("mask_rle").dump());
            std::cout << "PASS snap-rotated-mask-90deg" << std::endl;
        }

        // Verify OutputModules MapMaskToOriginal (non-rotated flip/rotate & rotated mirror flip).
        {
            auto outFactory = ModuleRegistry::Get("output/return_json");
            if (!outFactory) throw std::runtime_error("output/return_json not registered");
            cv::Mat origMat(10, 10, CV_8UC3, cv::Scalar::all(0));
            cv::Mat localMask(2, 4, CV_8UC1, cv::Scalar(0));
            localMask.at<uint8_t>(0, 0) = 255; // top-left pixel

            // 1) Non-rotated horizontal flip: x_c = 9 - x_o
            {
                TransformationState st(10, 10);
                st.AffineMatrix2x3 = {-1.0, 0.0, 9.0, 0.0, 1.0, 0.0};
                ModuleImage im(origMat, origMat, st, 0);
                Json res = Json::array({MakeLocalResult(0, &im, Json::array({Json{
                    {"category_name", "H"}, {"score", 1.0},
                    {"bbox", Json::array({1.0, 2.0, 4.0, 2.0})},
                    {"mask_rle", MatToMaskInfo(localMask)}
                }}))});
                ExecutionContext outCtx;
                auto payloads = std::make_shared<std::vector<FlowFrontendByNodePayload>>();
                outCtx.Set("flow_output_payloads", payloads);
                auto outMod = outFactory(10, "", Json::object(), &outCtx);
                outMod->Process({im}, res);
                const auto& item = payloads->at(0).Payload.ByImage.at(0).Results.at(0);
                cv::Mat mapped = MaskInfoToMat(item.MaskRle);
                if (mapped.cols != 4 || mapped.rows != 2 || mapped.at<uint8_t>(0, 3) != 255 || cv::countNonZero(mapped) != 1)
                    throw std::runtime_error("non-rotated hflip mask mismatch: " + item.MaskRle.dump());
            }
            // 2) Non-rotated 90 deg CCW: (x_o, y_o) -> (y_o, 9 - x_o)
            {
                TransformationState st(10, 10);
                st.AffineMatrix2x3 = {0.0, 1.0, 0.0, -1.0, 0.0, 9.0};
                ModuleImage im(origMat, origMat, st, 0);
                Json res = Json::array({MakeLocalResult(0, &im, Json::array({Json{
                    {"category_name", "R90"}, {"score", 1.0},
                    {"bbox", Json::array({1.0, 2.0, 4.0, 2.0})},
                    {"mask_rle", MatToMaskInfo(localMask)}
                }}))});
                ExecutionContext outCtx;
                auto payloads = std::make_shared<std::vector<FlowFrontendByNodePayload>>();
                outCtx.Set("flow_output_payloads", payloads);
                auto outMod = outFactory(11, "", Json::object(), &outCtx);
                outMod->Process({im}, res);
                const auto& item = payloads->at(0).Payload.ByImage.at(0).Results.at(0);
                cv::Mat mapped = MaskInfoToMat(item.MaskRle);
                // T_c2o: (x_c=1, y_c=2) -> (x_o=7, y_o=1); bbox maps to [5, 1, 7, 5].
                // Top-left local pixel maps to top-right (row=0, col=1) in transposed 4x2 mask.
                if (mapped.cols != 2 || mapped.rows != 4 || mapped.at<uint8_t>(0, 1) != 255 || cv::countNonZero(mapped) != 1)
                    throw std::runtime_error("non-rotated 90ccw mask mismatch: " + item.MaskRle.dump());
            }
            // 3) Rotated horizontal flip (det < 0): local mask flips vertically (flipCode=0).
            {
                TransformationState st(10, 10);
                st.AffineMatrix2x3 = {-1.0, 0.0, 9.0, 0.0, 1.0, 0.0};
                ModuleImage im(origMat, origMat, st, 0);
                Json res = Json::array({MakeLocalResult(0, &im, Json::array({Json{
                    {"category_name", "RH"}, {"score", 1.0},
                    {"bbox", Json::array({5.0, 5.0, 4.0, 2.0, 0.0})},
                    {"with_angle", true}, {"angle", 0.0},
                    {"mask_rle", MatToMaskInfo(localMask)}
                }}))});
                ExecutionContext outCtx;
                auto payloads = std::make_shared<std::vector<FlowFrontendByNodePayload>>();
                outCtx.Set("flow_output_payloads", payloads);
                auto outMod = outFactory(12, "", Json::object(), &outCtx);
                outMod->Process({im}, res);
                const auto& item = payloads->at(0).Payload.ByImage.at(0).Results.at(0);
                cv::Mat mapped = MaskInfoToMat(item.MaskRle);
                if (mapped.cols != 4 || mapped.rows != 2 || mapped.at<uint8_t>(1, 0) != 255 || cv::countNonZero(mapped) != 1)
                    throw std::runtime_error("rotated hflip mask mismatch: " + item.MaskRle.dump());
            }
            std::cout << "PASS output-map-mask-to-original" << std::endl;
        }
    } catch (const std::exception& ex) {
        std::cerr << "FAIL cross-model-merge-snap-bbox: " << ex.what() << std::endl;
        return 1;
    }
    return 0;
}
