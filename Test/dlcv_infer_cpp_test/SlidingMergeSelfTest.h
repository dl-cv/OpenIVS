#pragma once

#include <array>
#include <functional>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#include "../../dlcv_infer_cpp/flow/ModuleRegistry.h"

static dlcv_infer::flow::Json SlidingMergeSelfTestDet(
    int categoryId, const std::string& categoryName, double score,
    double x, double y, double width, double height) {
    using dlcv_infer::flow::Json;
    return Json::object({
        {"category_id", categoryId},
        {"category_name", categoryName},
        {"score", score},
        {"bbox", Json::array({ x, y, width, height })},
        {"with_bbox", true},
        {"with_angle", false},
        {"angle", -100.0}
    });
}

static dlcv_infer::flow::Json SlidingMergeSelfTestEntry(
    int index, const dlcv_infer::flow::ModuleImage& image,
    const dlcv_infer::flow::Json& sampleResults) {
    using dlcv_infer::flow::Json;
    return Json::object({
        {"type", "local"},
        {"index", index},
        {"origin_index", image.OriginalIndex},
        {"transform", image.TransformState.ToJson()},
        {"sample_results", sampleResults}
    });
}

static dlcv_infer::flow::ModuleIO RunSlidingMergeSelfTestModule(
    const std::vector<dlcv_infer::flow::ModuleImage>& images,
    const std::vector<dlcv_infer::flow::Json>& sampleResults,
    const dlcv_infer::flow::Json& properties) {
    using namespace dlcv_infer::flow;
    if (images.size() != sampleResults.size()) {
        throw std::runtime_error("sliding merge selftest input size mismatch");
    }

    auto factory = ModuleRegistry::Get("post_process/sliding_merge");
    if (!factory) throw std::runtime_error("sliding merge module is not registered");

    Json inputResults = Json::array();
    for (size_t i = 0; i < images.size(); ++i) {
        inputResults.push_back(SlidingMergeSelfTestEntry(
            static_cast<int>(i), images[i], sampleResults[i]));
    }

    auto module = factory(1, "", properties, nullptr);
    return module->Process(images, inputResults);
}

static const dlcv_infer::flow::Json& SlidingMergeSelfTestSamples(
    const dlcv_infer::flow::ModuleIO& output) {
    if (!output.ResultList.is_array() || output.ResultList.size() != 1) {
        throw std::runtime_error("sliding merge output entry count mismatch");
    }
    const auto& entry = output.ResultList.at(0);
    if (!entry.is_object() || !entry.contains("sample_results") ||
        !entry.at("sample_results").is_array()) {
        throw std::runtime_error("sliding merge output sample_results is invalid");
    }
    return entry.at("sample_results");
}

static void SlidingMergeSelfTestExpectBbox(
    const dlcv_infer::flow::Json& det, const std::array<int, 4>& expected) {
    using dlcv_infer::flow::Json;
    const Json expectedJson = Json::array({ expected[0], expected[1], expected[2], expected[3] });
    if (!det.is_object() || !det.contains("bbox") || det.at("bbox") != expectedJson) {
        const std::string actual = det.is_object() && det.contains("bbox")
            ? det.at("bbox").dump()
            : std::string("missing");
        throw std::runtime_error("bbox=" + actual + ", expected=" + expectedJson.dump());
    }
}

static dlcv_infer::flow::ModuleImage SlidingMergeSelfTestWindow(
    const cv::Mat& currentImage, const cv::Mat& originalImage,
    const dlcv_infer::flow::TransformationState& state, int gridX) {
    using dlcv_infer::flow::ModuleImage;
    ModuleImage image(currentImage, originalImage, state, 0);
    image.SlidingMeta.Valid = true;
    image.SlidingMeta.GridX = gridX;
    image.SlidingMeta.GridY = 0;
    image.SlidingMeta.GridCols = 2;
    image.SlidingMeta.GridRows = 1;
    image.SlidingMeta.X = gridX * 10;
    image.SlidingMeta.Y = 0;
    image.SlidingMeta.W = currentImage.cols;
    image.SlidingMeta.H = currentImage.rows;
    return image;
}

static dlcv_infer::flow::Json SlidingMergeSelfTestSegDet(
    int categoryId, const std::string& categoryName, double score,
    double x, double y, double width, double height, const cv::Mat& mask) {
    using dlcv_infer::flow::Json;
    return Json::object({
        {"category_id", categoryId},
        {"category_name", categoryName},
        {"score", score},
        {"bbox", Json::array({ x, y, width, height })},
        {"with_bbox", true},
        {"with_angle", false},
        {"angle", -100.0},
        {"with_mask", true},
        {"mask_rle", dlcv_infer::flow::MatToMaskInfo(mask)}
    });
}

static cv::Mat SlidingMergeBuildTiltedMask(int w, int h, float cx, float cy, float rw, float rh, float angleDeg) {
    cv::Mat mat = cv::Mat::zeros(h, w, CV_8UC1);
    cv::RotatedRect rr(cv::Point2f(cx, cy), cv::Size2f(rw, rh), angleDeg);
    cv::Point2f ptsF[4];
    rr.points(ptsF);
    std::vector<cv::Point> pts(4);
    for (int i = 0; i < 4; i++) {
        pts[static_cast<size_t>(i)] = cv::Point(static_cast<int>(std::llround(ptsF[i].x)),
                                                static_cast<int>(std::llround(ptsF[i].y)));
    }
    cv::fillConvexPoly(mat, pts, cv::Scalar(255));
    return mat;
}

static dlcv_infer::flow::ModuleImage SlidingMergeSelfTestWindowXY(
    const cv::Mat& currentImage, const cv::Mat& originalImage,
    int x0, int y0, int gx, int gy, int cols, int rows) {
    using dlcv_infer::flow::ModuleImage;
    using dlcv_infer::flow::TransformationState;
    TransformationState parent(originalImage.cols, originalImage.rows);
    TransformationState state = parent.DeriveChild(
        { 1.0, 0.0, -static_cast<double>(x0), 0.0, 1.0, -static_cast<double>(y0) },
        currentImage.cols, currentImage.rows);
    ModuleImage image(currentImage, originalImage, state, 0);
    image.SlidingMeta.Valid = true;
    image.SlidingMeta.GridX = gx;
    image.SlidingMeta.GridY = gy;
    image.SlidingMeta.GridCols = cols;
    image.SlidingMeta.GridRows = rows;
    image.SlidingMeta.X = x0;
    image.SlidingMeta.Y = y0;
    image.SlidingMeta.W = currentImage.cols;
    image.SlidingMeta.H = currentImage.rows;
    return image;
}

static int RunSlidingMergeSelfTest() {
    using namespace dlcv_infer::flow;

    int failures = 0;
    auto check = [&](const std::string& name, const std::function<void()>& test) {
        try {
            test();
            std::cout << "PASS " << name << std::endl;
        } catch (const std::exception& ex) {
            ++failures;
            std::cout << "FAIL " << name << ": " << ex.what() << std::endl;
        }
    };

    check("single-sliding-window-decimal-aabb", [&] {
        cv::Mat original(32, 32, CV_8UC3, cv::Scalar::all(0));
        TransformationState state(2048, 1024);
        const ModuleImage image = SlidingMergeSelfTestWindow(original, original, state, 0);
        Json dets = Json::array({ SlidingMergeSelfTestDet(
            1, "decimal", 0.9,
            1480.140380859375, 150.6482696533203,
            121.226806640625, 309.65008544921875) });

        const ModuleIO output = RunSlidingMergeSelfTestModule(
            { image }, { dets }, Json::object({ {"dedup_results", true} }));
        const Json& samples = SlidingMergeSelfTestSamples(output);
        if (samples.size() != 1) throw std::runtime_error("sample count mismatch");
        SlidingMergeSelfTestExpectBbox(samples.at(0), { 1480, 151, 121, 309 });
    });

    check("single-window-midpoint-to-even", [&] {
        cv::Mat original(32, 32, CV_8UC3, cv::Scalar::all(0));
        TransformationState state(64, 64);
        ModuleImage image(original, original, state, 0);
        Json dets = Json::array({
            SlidingMergeSelfTestDet(1, "positive-half", 0.8, 2.5, 4.5, 2.0, 2.0),
            SlidingMergeSelfTestDet(2, "negative-half", 0.7, -2.5, -4.5, 2.0, 2.0)
        });

        const ModuleIO output = RunSlidingMergeSelfTestModule(
            { image }, { dets }, Json::object({ {"dedup_results", false} }));
        const Json& samples = SlidingMergeSelfTestSamples(output);
        if (samples.size() != 2) throw std::runtime_error("sample count mismatch");
        SlidingMergeSelfTestExpectBbox(samples.at(0), { 2, 4, 2, 2 });
        SlidingMergeSelfTestExpectBbox(samples.at(1), { -2, -4, 2, 2 });
    });

    check("multi-window-first-seen-order", [&] {
        cv::Mat original(64, 128, CV_8UC3, cv::Scalar::all(0));
        cv::Mat current(64, 64, CV_8UC3, cv::Scalar::all(0));

        TransformationState state0(128, 64);
        state0.AffineMatrix2x3 = { 1, 0, 0, 0, 1, 0 };
        state0.OutputSize = { 64, 64 };
        TransformationState state1(128, 64);
        state1.AffineMatrix2x3 = { 1, 0, -10, 0, 1, 0 };
        state1.OutputSize = { 64, 64 };

        const ModuleImage window0 = SlidingMergeSelfTestWindow(current, original, state0, 0);
        const ModuleImage window1 = SlidingMergeSelfTestWindow(current, original, state1, 1);
        const Json dets0 = Json::array({
            SlidingMergeSelfTestDet(1, "first", 0.7, 8.5, 1.5, 4.0, 4.0),
            SlidingMergeSelfTestDet(2, "second", 0.6, -2.5, -3.5, 4.0, 4.0)
        });
        const Json dets1 = Json::array({
            SlidingMergeSelfTestDet(1, "first", 0.9, -1.5, 1.5, 4.0, 4.0),
            SlidingMergeSelfTestDet(2, "second", 0.8, -12.5, -3.5, 4.0, 4.0)
        });

        const ModuleIO output = RunSlidingMergeSelfTestModule(
            { window0, window1 }, { dets0, dets1 },
            Json::object({ {"dedup_results", true}, {"iou_threshold", 0.2}, {"task_type", "auto"}, {"merge_mode", "bbox"} }));
        const Json& samples = SlidingMergeSelfTestSamples(output);
        if (samples.size() != 3) throw std::runtime_error("merged sample count mismatch");
        if (samples.at(0).value("category_name", std::string()) != "first" ||
            samples.at(1).value("category_name", std::string()) != "second") {
            throw std::runtime_error("merged output did not preserve first-seen member order");
        }
        SlidingMergeSelfTestExpectBbox(samples.at(0), { 8, 2, 4, 4 });
        // 第二个目标落在公共区域外，即使回投位置相同也应各自保留。
        SlidingMergeSelfTestExpectBbox(samples.at(1), { -2, -4, 4, 4 });
        SlidingMergeSelfTestExpectBbox(samples.at(2), { -2, -4, 4, 4 });
    });

    check("legacy-mode-mask-contact", [&] {
        cv::Mat ori(100, 120, CV_8UC3, cv::Scalar::all(0));
        cv::Mat winMat(100, 80, CV_8UC3, cv::Scalar::all(0));
        cv::Mat mA = cv::Mat::zeros(30, 30, CV_8UC1);
        cv::Mat mB = cv::Mat::zeros(30, 30, CV_8UC1);
        cv::rectangle(mA, cv::Rect(0, 0, 30, 10), cv::Scalar(255), -1);
        mA.at<uchar>(20, 20) = 255;
        mA.at<uchar>(20, 21) = 255;
        cv::rectangle(mB, cv::Rect(0, 10, 30, 20), cv::Scalar(255), -1);
        mB.at<uchar>(20, 0) = 255;
        mB.at<uchar>(20, 1) = 255;

        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(winMat, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(winMat, ori, 40, 0, 1, 0, 2, 1);
        const Json d0 = SlidingMergeSelfTestSegDet(1, "part", 0.8, 30, 10, 30, 30, mA);
        const Json d1 = SlidingMergeSelfTestSegDet(1, "part", 0.9, 10, 10, 30, 30, mB);

        for (const auto& mode : { "iou", "bbox", "min_area_rect" }) {
            const ModuleIO output = RunSlidingMergeSelfTestModule(
                { w0, w1 }, { Json::array({ d0 }), Json::array({ d1 }) },
                Json::object({ {"merge_mode", mode}, {"mask_overlap_pixels", 1} }));
            if (SlidingMergeSelfTestSamples(output).size() != 2) {
                throw std::runtime_error("weak mask contact should stay separate");
            }
        }
    });

    check("bbox-mask-overlap", [&] {
        cv::Mat ori(100, 120, CV_8UC3, cv::Scalar::all(0));
        cv::Mat winMat(100, 80, CV_8UC3, cv::Scalar::all(0));
        cv::Mat mA = cv::Mat::zeros(40, 40, CV_8UC1);
        cv::Mat mB = cv::Mat::zeros(40, 40, CV_8UC1);
        cv::Mat mFull = cv::Mat(40, 40, CV_8UC1, cv::Scalar(255));
        cv::rectangle(mA, cv::Rect(0, 0, 20, 20), cv::Scalar(255), -1);
        mA.at<uchar>(30, 30) = 255;
        mA.at<uchar>(30, 31) = 255;
        cv::rectangle(mB, cv::Rect(20, 20, 20, 20), cv::Scalar(255), -1);
        mB.at<uchar>(30, 10) = 255;
        mB.at<uchar>(30, 11) = 255;

        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(winMat, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(winMat, ori, 40, 0, 1, 0, 2, 1);
        const ModuleIO outLow = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            {
                Json::array({ SlidingMergeSelfTestSegDet(1, "c", 0.8, 20, 10, 40, 40, mA) }),
                Json::array({ SlidingMergeSelfTestSegDet(1, "c", 0.9, 0, 10, 40, 40, mB) })
            },
            Json::object({
                {"iou_threshold", 0.2},
                {"merge_mode", "bbox"},
                {"mask_merge_mode", "ios"},
                {"mask_ios_threshold", 0.5}
            }));
        if (SlidingMergeSelfTestSamples(outLow).size() != 2) {
            throw std::runtime_error("mask IoU should not merge 2px overlap");
        }

        const ModuleIO outHigh = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            {
                Json::array({ SlidingMergeSelfTestSegDet(1, "c", 0.8, 20, 10, 40, 40, mFull) }),
                Json::array({ SlidingMergeSelfTestSegDet(1, "c", 0.9, 0, 10, 40, 40, mFull) })
            },
            Json::object({
                {"iou_threshold", 0.2},
                {"merge_mode", "bbox"},
                {"mask_merge_mode", "ios"},
                {"mask_ios_threshold", 0.5}
            }));
        if (SlidingMergeSelfTestSamples(outHigh).size() != 1) {
            throw std::runtime_error("mask IoU should merge full overlap");
        }
    });

    check("min-area-rect-mode", [&] {
        cv::Mat ori(200, 200, CV_8UC3, cv::Scalar::all(0));
        cv::Mat winMat(120, 120, CV_8UC3, cv::Scalar::all(0));
        cv::Mat m1 = SlidingMergeBuildTiltedMask(60, 60, 30.0f, 30.0f, 40.0f, 12.0f, 35.0f);
        cv::Mat m2 = SlidingMergeBuildTiltedMask(60, 60, 30.0f, 30.0f, 40.0f, 12.0f, 35.0f);

        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(winMat, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(winMat, ori, 40, 0, 1, 0, 2, 1);
        const Json d0a = SlidingMergeSelfTestSegDet(1, "res", 0.75, 50, 50, 60, 60, m1);
        const Json d1a = SlidingMergeSelfTestSegDet(1, "res", 0.92, 10, 50, 60, 60, m1);
        const Json d1b = SlidingMergeSelfTestSegDet(1, "res", 0.85, 10, 80, 60, 60, m2);

        const ModuleIO outMin = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            { Json::array({ d0a }), Json::array({ d1a, d1b }) },
            Json::object({ {"iou_threshold", 0.2}, {"merge_mode", "min_area_rect"} }));
        const Json& dets = SlidingMergeSelfTestSamples(outMin);
        if (dets.size() != 2) throw std::runtime_error("min_area_rect expected 2 rboxes");
        for (const auto& d : dets) {
            if (!d.contains("bbox") || d.at("bbox").size() != 5) throw std::runtime_error("expected 5-elem rbox");
            if (!d.value("with_angle", false)) throw std::runtime_error("with_angle must be true");
            if (d.value("with_mask", true)) throw std::runtime_error("with_mask must be false");
            if (d.contains("mask_rle") || d.contains("mask_array")) throw std::runtime_error("mask must be dropped");
        }
        if (std::abs(dets.at(0).value("score", 0.0) - 0.92) > 1e-6) {
            throw std::runtime_error("expected highest score 0.92 representative");
        }

        ModuleImage noMetaImg(ori, ori, TransformationState(200, 200), 0);
        const ModuleIO outNoMeta = RunSlidingMergeSelfTestModule(
            { noMetaImg }, { Json::array({ d0a }) },
            Json::object({ {"merge_mode", "min_area_rect"} }));
        const Json& noMetaDets = SlidingMergeSelfTestSamples(outNoMeta);
        if (noMetaDets.size() != 1 || noMetaDets.at(0).at("bbox").size() != 5 || noMetaDets.at(0).value("with_mask", true)) {
            throw std::runtime_error("no-meta min_area_rect failed");
        }
    });

    check("min-area-rect-long-vertical-span-and-stub", [&] {
        cv::Mat ori(400, 300, CV_8UC3, cv::Scalar::all(0));
        cv::Mat w0Mat(70, 300, CV_8UC3, cv::Scalar::all(0));
        cv::Mat w1Mat(190, 300, CV_8UC3, cv::Scalar::all(0));
        cv::Mat w2Mat(220, 300, CV_8UC3, cv::Scalar::all(0));

        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(w0Mat, ori, 0, 0, 0, 0, 1, 3);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(w1Mat, ori, 0, 30, 0, 1, 1, 3);
        const ModuleImage w2 = SlidingMergeSelfTestWindowXY(w2Mat, ori, 0, 140, 0, 2, 1, 3);

        cv::Mat mStub(30, 60, CV_8UC1, cv::Scalar(255));
        cv::Mat mTop(180, 60, CV_8UC1, cv::Scalar(255));
        cv::Mat mBot(180, 60, CV_8UC1, cv::Scalar(255));

        const Json d0 = SlidingMergeSelfTestSegDet(1, "long_part", 0.85, 100, 40, 60, 30, mStub);
        const Json d1 = SlidingMergeSelfTestSegDet(1, "long_part", 0.98, 100, 10, 60, 180, mTop);
        const Json d2 = SlidingMergeSelfTestSegDet(1, "long_part", 0.92, 100, 0, 60, 180, mBot);

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w0, w1, w2 },
            { Json::array({ d0 }), Json::array({ d1 }), Json::array({ d2 }) },
            Json::object({ {"iou_threshold", 0.2}, {"merge_mode", "min_area_rect"}, {"merge_by_category", true} }));
        const Json& dets = SlidingMergeSelfTestSamples(out);
        if (dets.size() != 1) throw std::runtime_error("expected 1 merged vertical rbox, got " + std::to_string(dets.size()));
        const Json& rb = dets.at(0).at("bbox");
        const double cx = rb.at(0).get<double>();
        const double cy = rb.at(1).get<double>();
        const double rw = rb.at(2).get<double>();
        const double rh = rb.at(3).get<double>();
        const double ang = rb.at(4).get<double>();
        if (std::abs(dets.at(0).value("score", 0.0) - 0.98) > 1e-6) throw std::runtime_error("score mismatch");
        if (std::abs(cx - 130.0) > 3.0 || std::abs(cy - 180.0) > 3.0 ||
            std::abs(rw - 280.0) > 6.0 || std::abs(rh - 60.0) > 6.0 ||
            std::abs(std::abs(ang) - CV_PI / 2.0) > 0.05) {
            throw std::runtime_error("merged vertical rbox span mismatch: " + rb.dump());
        }
    });

    check("min-area-rect-2x2-truncated-block", [&] {
        cv::Mat ori(320, 320, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(160, 160, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w00 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 2);
        const ModuleImage w10 = SlidingMergeSelfTestWindowXY(tile, ori, 100, 0, 1, 0, 2, 2);
        const ModuleImage w01 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 100, 0, 1, 2, 2);
        const ModuleImage w11 = SlidingMergeSelfTestWindowXY(tile, ori, 100, 100, 1, 1, 2, 2);

        const Json d00 = SlidingMergeSelfTestSegDet(1, "block", 0.97, 80, 80, 80, 80, cv::Mat(80, 80, CV_8UC1, cv::Scalar(255)));
        const Json d10 = SlidingMergeSelfTestSegDet(1, "block", 0.93, 0, 80, 120, 80, cv::Mat(80, 120, CV_8UC1, cv::Scalar(255)));
        const Json d01 = SlidingMergeSelfTestSegDet(1, "block", 0.94, 80, 0, 80, 100, cv::Mat(100, 80, CV_8UC1, cv::Scalar(255)));
        const Json d11 = SlidingMergeSelfTestSegDet(1, "block", 0.95, 0, 0, 120, 100, cv::Mat(100, 120, CV_8UC1, cv::Scalar(255)));

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w00, w10, w01, w11 },
            { Json::array({ d00 }), Json::array({ d10 }), Json::array({ d01 }), Json::array({ d11 }) },
            Json::object({ {"iou_threshold", 0.2}, {"merge_mode", "min_area_rect"} }));
        const Json& dets = SlidingMergeSelfTestSamples(out);
        if (dets.size() != 1) throw std::runtime_error("expected 1 merged 2x2 block");
        const Json& rb = dets.at(0).at("bbox");
        if (std::abs(rb.at(0).get<double>() - 150.0) > 3.0 ||
            std::abs(rb.at(1).get<double>() - 140.0) > 3.0 ||
            std::abs(rb.at(2).get<double>() - 140.0) > 6.0 ||
            std::abs(rb.at(3).get<double>() - 120.0) > 6.0) {
            throw std::runtime_error("merged 2x2 block span mismatch: " + rb.dump());
        }
    });

    check("min-area-rect-concave-corner-neighbor-separate", [&] {
        cv::Mat ori(200, 300, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(200, 200, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 50, 0, 1, 0, 2, 1);

        cv::Mat smallMask(40, 20, CV_8UC1, cv::Scalar(255));
        cv::Mat bigMask(100, 160, CV_8UC1, cv::Scalar(255));
        bigMask(cv::Rect(0, 0, 40, 40)).setTo(0);

        const Json d0 = SlidingMergeSelfTestSegDet(1, "part", 0.91, 60, 40, 20, 40, smallMask);
        const Json d1 = SlidingMergeSelfTestSegDet(1, "part", 0.96, 10, 60, 160, 100, bigMask);

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            { Json::array({ d0 }), Json::array({ d1 }) },
            Json::object({ {"iou_threshold", 0.2}, {"merge_mode", "min_area_rect"} }));
        if (SlidingMergeSelfTestSamples(out).size() != 2) {
            throw std::runtime_error("concave corner neighbor with zero mask overlap must stay separate");
        }
    });

    check("min-area-rect-dense-diagonal-row", [&] {
        cv::Mat ori(500, 500, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(500, 320, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 160, 0, 1, 0, 2, 1);

        const double angDeg = -45.0;
        const double angRad = angDeg * CV_PI / 180.0;
        const double nx = -std::sin(angRad);
        const double ny = std::cos(angRad);

        auto buildTileDets = [&](int x0, double baseScore) {
            Json arr = Json::array();
            for (int k = 0; k < 6; k++) {
                const float cx = static_cast<float>(190.0 + k * 30.0 * nx - static_cast<double>(x0));
                const float cy = static_cast<float>(170.0 + k * 30.0 * ny);
                cv::Mat canvas = SlidingMergeBuildTiltedMask(320, 500, cx, cy, 80.0f, 24.0f, static_cast<float>(angDeg));
                std::vector<cv::Point> nz;
                cv::findNonZero(canvas, nz);
                if (nz.empty()) continue;
                const cv::Rect rc = cv::boundingRect(nz);
                arr.push_back(SlidingMergeSelfTestSegDet(
                    2, "small_part", baseScore, rc.x, rc.y, rc.width, rc.height, canvas(rc).clone()));
            }
            return arr;
        };

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            { buildTileDets(0, 0.92), buildTileDets(160, 0.94) },
            Json::object({ {"iou_threshold", 0.2}, {"merge_mode", "min_area_rect"}, {"merge_by_category", true} }));
        if (SlidingMergeSelfTestSamples(out).size() != 6) {
            throw std::runtime_error("dense diagonal row expected 6 separate rboxes");
        }
    });

    check("min-area-rect-large-coord-vertical-precision", [&] {
        cv::Mat ori(64, 64, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(64, 64, CV_8UC3, cv::Scalar::all(0));
        TransformationState st0(25000, 15000);
        st0 = st0.DeriveChild({ 1.0, 0.0, -20000.0, 0.0, 1.0, -12000.0 }, 500, 500);
        TransformationState st1(25000, 15000);
        st1 = st1.DeriveChild({ 1.0, 0.0, -20000.0, 0.0, 1.0, -12100.0 }, 500, 500);

        ModuleImage w0(tile, ori, st0, 0);
        w0.SlidingMeta = { true, 0, 0, 1, 2, 20000, 12000, 500, 500 };
        ModuleImage w1(tile, ori, st1, 0);
        w1.SlidingMeta = { true, 0, 1, 1, 2, 20000, 12100, 500, 500 };

        // 两个完全重合的垂直旋转框（-pi/2）位于大坐标 (20150.56, 12351.12)
        const double negHalfPi = -CV_PI / 2.0;
        const Json d0 = Json::object({
            {"category_id", 1}, {"category_name", "v"}, {"score", 0.91},
            {"bbox", Json::array({ 150.56, 351.12, 230.0, 102.0, negHalfPi })},
            {"with_bbox", true}, {"with_angle", true}, {"angle", negHalfPi}
        });
        const Json d1 = Json::object({
            {"category_id", 1}, {"category_name", "v"}, {"score", 0.95},
            {"bbox", Json::array({ 150.56, 251.12, 230.0, 102.0, negHalfPi })},
            {"with_bbox", true}, {"with_angle", true}, {"angle", negHalfPi}
        });

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            { Json::array({ d0 }), Json::array({ d1 }) },
            Json::object({ {"iou_threshold", 0.95}, {"merge_mode", "min_area_rect"} }));
        const Json& dets = SlidingMergeSelfTestSamples(out);
        if (dets.size() != 1) {
            throw std::runtime_error("identical vertical rbox at large coords must merge at iou_th=0.95");
        }
    });

    check("min-area-rect-bbox-only-union", [&] {
        cv::Mat ori(120, 260, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(120, 150, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 80, 0, 1, 0, 2, 1);

        const Json d0 = SlidingMergeSelfTestDet(1, "box", 0.95, 40, 20, 110, 60);
        const Json d1 = SlidingMergeSelfTestDet(1, "box", 0.90, 0, 20, 140, 60);

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            { Json::array({ d0 }), Json::array({ d1 }) },
            Json::object({ {"iou_threshold", 0.2}, {"merge_mode", "min_area_rect"} }));
        const Json& dets = SlidingMergeSelfTestSamples(out);
        if (dets.size() != 1) throw std::runtime_error("bbox-only min_area_rect expected 1 merged rbox");
        const Json& rb = dets.at(0).at("bbox");
        if (std::abs(rb.at(0).get<double>() - 130.0) > 1.5 ||
            std::abs(rb.at(1).get<double>() - 50.0) > 1.5 ||
            std::abs(rb.at(2).get<double>() - 180.0) > 2.0 ||
            std::abs(rb.at(3).get<double>() - 60.0) > 2.0) {
            throw std::runtime_error("bbox-only merged span mismatch: " + rb.dump());
        }
    });

    check("merge-by-category-toggle", [&] {
        cv::Mat ori(128, 128, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(64, 64, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 10, 0, 1, 0, 2, 1);
        cv::Mat fullMask(20, 20, CV_8UC1, cv::Scalar(255));

        const Json dA = SlidingMergeSelfTestSegDet(1, "A", 0.65, 20, 20, 20, 20, fullMask);
        const Json dB = SlidingMergeSelfTestSegDet(2, "B", 0.92, 10, 20, 20, 20, fullMask);

        for (const std::string& mode : { std::string("bbox"), std::string("min_area_rect") }) {
            const ModuleIO outSep = RunSlidingMergeSelfTestModule(
                { w0, w1 }, { Json::array({ dA }), Json::array({ dB }) },
                Json::object({ {"iou_threshold", 0.2}, {"merge_mode", mode}, {"merge_by_category", true} }));
            if (SlidingMergeSelfTestSamples(outSep).size() != 2) {
                throw std::runtime_error("merge_by_category=true should keep different categories separate in " + mode);
            }

            const ModuleIO outMerged = RunSlidingMergeSelfTestModule(
                { w0, w1 }, { Json::array({ dA }), Json::array({ dB }) },
                Json::object({ {"iou_threshold", 0.2}, {"merge_mode", mode}, {"merge_by_category", false} }));
            const Json& merged = SlidingMergeSelfTestSamples(outMerged);
            if (merged.size() != 1 ||
                merged.at(0).value("category_id", 0) != 2 ||
                merged.at(0).value("category_name", std::string()) != "B" ||
                std::abs(merged.at(0).value("score", 0.0) - 0.92) > 1e-6) {
                throw std::runtime_error("merge_by_category=false failed in " + mode);
            }
        }
    });

    check("overlap-large-small-separate", [&] {
        cv::Mat ori(260, 460, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(260, 260, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 140, 0, 1, 0, 2, 1);
        cv::Mat mBig0(140, 220, CV_8UC1, cv::Scalar(255));
        cv::Mat mSmall(40, 40, CV_8UC1, cv::Scalar(255));
        cv::Mat mBig1(140, 200, CV_8UC1, cv::Scalar(255));

        const Json dBig0 = SlidingMergeSelfTestSegDet(1, "comp", 0.96, 20, 40, 220, 140, mBig0);
        const Json dSmall = SlidingMergeSelfTestSegDet(1, "comp", 0.91, 160, 90, 40, 40, mSmall);
        const Json dBig1 = SlidingMergeSelfTestSegDet(1, "comp", 0.94, 0, 40, 200, 140, mBig1);

        const ModuleIO out = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            { Json::array({ dBig0, dSmall }), Json::array({ dBig1 }) },
            Json::object({ {"iou_threshold", 0.2} }));
        const Json& dets = SlidingMergeSelfTestSamples(out);
        if (dets.size() != 2) {
            throw std::runtime_error("default bbox expected 2 separate dets, got " + std::to_string(dets.size()));
        }
        double maxW = 0.0;
        for (const auto& d : dets) {
            maxW = std::max(maxW, d.at("bbox").at(2).get<double>());
        }
        if (std::abs(maxW - 320.0) > 2.0) {
            throw std::runtime_error("expected merged big span 320, got " + std::to_string(maxW));
        }
    });

    check("overlap-after-parent-crop", [&] {
        cv::Mat ori(100, 400, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(100, 120, CV_8UC3, cv::Scalar::all(0));
        auto w0 = SlidingMergeSelfTestWindowXY(tile, ori, 100, 0, 0, 0, 2, 1);
        auto w1 = SlidingMergeSelfTestWindowXY(tile, ori, 180, 0, 1, 0, 2, 1);
        w0.SlidingMeta.X = 0;
        w1.SlidingMeta.X = 80;
        auto out = RunSlidingMergeSelfTestModule({ w0, w1 }, {
            Json::array({ SlidingMergeSelfTestDet(1, "bar", 0.9, 70, 10, 50, 20) }),
            Json::array({ SlidingMergeSelfTestDet(1, "bar", 0.9, 0, 10, 60, 20) })
        }, Json::object());
        if (SlidingMergeSelfTestSamples(out).size() != 1) throw std::runtime_error("wrong parent crop offset");
    });

    check("overlap-long-horizontal-bar", [&] {
        cv::Mat ori(200, 600, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(200, 320, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 260, 0, 1, 0, 2, 1);
        cv::Mat mHalf(30, 300, CV_8UC1, cv::Scalar(255));

        for (const auto& mode : { "bbox", "min_area_rect" }) {
            Json first = SlidingMergeSelfTestSegDet(1, "bar", 0.90, 20, 80, 300, 30, mHalf);
            first["mask_area"] = 9000;
            first["mask_min_area_rect"] = Json::array({ 150, 15, 300, 30, 0 });
            const ModuleIO outMask = RunSlidingMergeSelfTestModule(
                { w0, w1 },
                {
                    Json::array({ first }),
                    Json::array({ SlidingMergeSelfTestSegDet(1, "bar", 0.93, 0, 80, 300, 30, mHalf) })
                },
                Json::object({ {"iou_threshold", 0.2}, {"merge_mode", mode} }));
            const Json& detsMask = SlidingMergeSelfTestSamples(outMask);
            if (detsMask.size() != 1 || std::abs(detsMask.at(0).at("bbox").at(2).get<double>() - 540.0) > 2.0) {
                throw std::runtime_error("long bar mask failed to merge across overlap");
            }
            const auto& merged = detsMask.at(0);
            if (merged.contains("mask_min_area_rect") ||
                (merged.contains("mask_area") && merged.at("mask_area") != 540 * 30)) {
                throw std::runtime_error("stale mask metadata after merge");
            }
        }
        const ModuleIO outBox = RunSlidingMergeSelfTestModule(
            { w0, w1 },
            {
                Json::array({ SlidingMergeSelfTestDet(1, "bar", 0.90, 20, 80, 300, 30) }),
                Json::array({ SlidingMergeSelfTestDet(1, "bar", 0.93, 0, 80, 300, 30) })
            },
            Json::object({ {"iou_threshold", 0.2} }));
        if (SlidingMergeSelfTestSamples(outBox).size() != 1) {
            throw std::runtime_error("long bar bbox failed to merge across overlap");
        }

        const Json r0 = Json::object({
            {"category_id", 1}, {"category_name", "bar"}, {"score", 0.90},
            {"bbox", Json::array({ 170.0, 95.0, 300.0, 30.0, 0.0 })},
            {"with_bbox", true}, {"with_angle", true}, {"angle", 0.0}
        });
        const Json r1 = Json::object({
            {"category_id", 1}, {"category_name", "bar"}, {"score", 0.93},
            {"bbox", Json::array({ 150.0, 95.0, 300.0, 30.0, 0.0 })},
            {"with_bbox", true}, {"with_angle", true}, {"angle", 0.0}
        });
        const ModuleIO outRbox = RunSlidingMergeSelfTestModule(
            { w0, w1 }, { Json::array({ r0 }), Json::array({ r1 }) },
            Json::object({ {"iou_threshold", 0.2} }));
        const Json& detsRbox = SlidingMergeSelfTestSamples(outRbox);
        if (detsRbox.size() != 1 || !detsRbox.at(0).value("with_angle", false)) {
            throw std::runtime_error("long bar rbox failed to merge as rotated box");
        }

        // 4元素旋转框 + 空(0x0) mask_rle 时应合并并保持旋转输出（验证 TryMapDetToGlobal 与 HasValidMaskPayloadSliding）
        const Json r4_0 = Json::object({
            {"category_id", 1}, {"category_name", "bar"}, {"score", 0.90},
            {"bbox", Json::array({ 290.0, 100.0, 240.0, 30.0 })},
            {"with_bbox", true}, {"with_angle", true}, {"angle", 0.2},
            {"mask_rle", Json::object({ {"width", 0}, {"height", 0}, {"runs", Json::array()} })}
        });
        const Json r4_1 = Json::object({
            {"category_id", 1}, {"category_name", "bar"}, {"score", 0.93},
            {"bbox", Json::array({ 30.0, 100.0, 240.0, 30.0 })},
            {"with_bbox", true}, {"with_angle", true}, {"angle", 0.2},
            {"mask_rle", Json::object({ {"width", 0}, {"height", 0}, {"runs", Json::array()} })}
        });
        const ModuleIO outRbox4 = RunSlidingMergeSelfTestModule(
            { w0, w1 }, { Json::array({ r4_0 }), Json::array({ r4_1 }) },
            Json::object({ {"iou_threshold", 0.2} }));
        const Json& detsRbox4 = SlidingMergeSelfTestSamples(outRbox4);
        if (detsRbox4.size() != 1 || !detsRbox4.at(0).value("with_angle", false)) {
            throw std::runtime_error("4-elem rotated bbox with 0x0 mask_rle failed to keep rotated output");
        }
    });

    check("overlap-same-window-disjoint-guard", [&] {
        cv::Mat ori(240, 400, CV_8UC3, cv::Scalar::all(0));
        cv::Mat tile(240, 240, CV_8UC3, cv::Scalar::all(0));
        const ModuleImage w0 = SlidingMergeSelfTestWindowXY(tile, ori, 0, 0, 0, 0, 2, 1);
        const ModuleImage w1 = SlidingMergeSelfTestWindowXY(tile, ori, 80, 0, 1, 0, 2, 1);
        cv::Mat mBig0(160, 120, CV_8UC1, cv::Scalar(255));
        cv::Mat mSmall0(60, 40, CV_8UC1, cv::Scalar(255));
        cv::Mat mBridge1(160, 105, CV_8UC1, cv::Scalar(255));

        const Json dBig0 = SlidingMergeSelfTestSegDet(0, "comp", 0.98, 60, 40, 120, 160, mBig0);
        const Json dSmall0 = SlidingMergeSelfTestSegDet(0, "comp", 0.96, 170, 80, 40, 60, mSmall0);
        const Json dBridge1 = SlidingMergeSelfTestSegDet(0, "comp", 0.95, 0, 40, 105, 160, mBridge1);
        for (const auto& mode : { "bbox", "min_area_rect" }) {
            const ModuleIO outDisjoint = RunSlidingMergeSelfTestModule(
                { w0, w1 },
                { Json::array({ dBig0, dSmall0 }), Json::array({ dBridge1 }) },
                Json::object({ {"iou_threshold", 0.2}, {"merge_mode", mode} }));
            if (SlidingMergeSelfTestSamples(outDisjoint).size() != 2) {
                throw std::runtime_error("same-window pair should remain disjoint in default bbox mode");
            }
        }
    });

    if (failures != 0) {
        std::cout << "Sliding merge selftest failed: " << failures << std::endl;
        return 1;
    }
    std::cout << "Sliding merge selftest passed" << std::endl;
    return 0;
}
