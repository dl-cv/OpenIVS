#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/FlowModuleHelpers.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <iomanip>
#include <limits>
#include <sstream>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "opencv2/imgproc.hpp"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

static std::string NormalizeRectRotateDirection(const std::string& value) {
    const std::string text = ToLowerAsciiCopy(TrimCopy(value.empty() ? std::string("clockwise") : value));
    if (text == "counterclockwise" || text == "ccw" || text == "left" ||
        text == "逆时针" || text == "左转") {
        return "counterclockwise";
    }
    return "clockwise";
}

static void GetRectRotationAffine(
    int angle,
    int width,
    int height,
    std::vector<double>& A,
    int& newWidth,
    int& newHeight) {

    const int w = std::max(1, width);
    const int h = std::max(1, height);
    if (angle == 270) {
        A = { 0.0, 1.0, 0.0, -1.0, 0.0, static_cast<double>(w - 1) };
        newWidth = h;
        newHeight = w;
        return;
    }

    if (angle == 180) {
        A = { -1.0, 0.0, static_cast<double>(w - 1), 0.0, -1.0, static_cast<double>(h - 1) };
        newWidth = w;
        newHeight = h;
        return;
    }

    A = { 0.0, -1.0, static_cast<double>(h - 1), 1.0, 0.0, 0.0 };
    newWidth = h;
    newHeight = w;
}

static cv::Mat RotateRectView(const cv::Mat& image, int angle) {
    cv::Mat rotated;
    const int flag = angle == 270 ? cv::ROTATE_90_COUNTERCLOCKWISE
        : angle == 180 ? cv::ROTATE_180 : cv::ROTATE_90_CLOCKWISE;
    cv::rotate(image, rotated, flag);
    return rotated;
}

/// features/image_flip
class ImageFlipModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& /*resultList*/) override {
        const std::vector<ModuleImage>& images = imageList;
        if (images.empty()) return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());

        std::string dirStr = ReadString("direction", std::string("水平"));
        const bool vertical = (dirStr.find("竖直") != std::string::npos) || (dirStr.find("vertical") != std::string::npos);

        std::vector<ModuleImage> outImages;
        for (const auto& wrap : images) {
            if (wrap.ImageObject.empty()) continue;
            const cv::Mat baseImg = wrap.ImageObject;
            const int w = baseImg.cols;
            const int h = baseImg.rows;

            std::vector<double> A;
            if (vertical) {
                // y' = h-1 - y
                A = { 1,0,0, 0,-1, static_cast<double>(h - 1) };
            } else {
                // x' = w-1 - x
                A = { -1,0, static_cast<double>(w - 1), 0,1,0 };
            }

            cv::Mat flipped;
            try {
                cv::Mat matA(2, 3, CV_64FC1);
                matA.at<double>(0,0)=A[0]; matA.at<double>(0,1)=A[1]; matA.at<double>(0,2)=A[2];
                matA.at<double>(1,0)=A[3]; matA.at<double>(1,1)=A[4]; matA.at<double>(1,2)=A[5];
                cv::warpAffine(baseImg, flipped, matA, cv::Size(w, h));
            } catch (...) {
                const int mode = vertical ? 0 : 1; // 0: x-axis (vertical flip), 1: y-axis (horizontal flip)
                cv::flip(baseImg, flipped, mode);
            }

            const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                ? wrap.TransformState
                : TransformationState(w, h);
            const TransformationState childState = parentState.DeriveChild(A, w, h);
            outImages.push_back(wrap.DeriveTransform(flipped, childState));
        }

        GetFlowRelations()->RegisterImages(outImages);
        return ModuleIO(std::move(outImages), Json::array(), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("pre_process/image_flip", ImageFlipModule);
DLCV_FLOW_REGISTER_MODULE("features/image_flip", ImageFlipModule);

/// pre_process/coordinate_crop, features/coordinate_crop
class CoordinateCropModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        const int x = GetIntProp(Properties, "x", 0);
        const int y = GetIntProp(Properties, "y", 0);
        const int w0 = std::max(1, GetIntProp(Properties, "w", 100));
        const int h0 = std::max(1, GetIntProp(Properties, "h", 100));

        std::vector<ModuleImage> outImages;
        for (const auto& wrap : images) {
            if (wrap.ImageObject.empty()) continue;
            const cv::Mat baseMat = wrap.ImageObject;
            const int W = std::max(1, baseMat.cols);
            const int H = std::max(1, baseMat.rows);

            int x0 = std::max(0, std::min(W - 1, x));
            int y0 = std::max(0, std::min(H - 1, y));
            int ww = w0;
            int hh = h0;
            int x1 = std::min(W, x0 + ww);
            int y1 = std::min(H, y0 + hh);
            if (x1 <= x0) x1 = std::min(W, x0 + 1);
            if (y1 <= y0) y1 = std::min(H, y0 + 1);

            const int cw = std::max(1, x1 - x0);
            const int ch = std::max(1, y1 - y0);
            const cv::Rect rect(x0, y0, cw, ch);
            if (rect.width <= 0 || rect.height <= 0) continue;

            cv::Mat crop = baseMat(rect).clone();
            const std::vector<double> trans = { 1,0,-static_cast<double>(x0), 0,1,-static_cast<double>(y0) };
            const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                ? wrap.TransformState
                : TransformationState(W, H);
            const TransformationState childState = parentState.DeriveChild(trans, cw, ch);

            outImages.push_back(wrap.DeriveCrop(crop, childState, wrap.UniqueId));
        }

        GetFlowRelations()->RegisterImages(outImages);
        return ModuleIO(std::move(outImages), results, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("pre_process/coordinate_crop", CoordinateCropModule);
DLCV_FLOW_REGISTER_MODULE("features/coordinate_crop", CoordinateCropModule);

/// pre_process/rect_image_correction
class RectImageCorrectionModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& /*resultList*/) override {
        const std::vector<ModuleImage>& images = imageList;
        if (images.empty()) {
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }

        const std::string direction = NormalizeRectRotateDirection(ReadString("rotate_direction", "clockwise"));
        const bool fixedRotation = ReadString("correction_mode", "long_edge") == "direction";
        const bool vertical = ReadString("long_edge_orientation", "horizontal") == "vertical";
        int angle = direction == "counterclockwise" ? 270 : 90;
        if (fixedRotation) {
            angle = GetIntProp(Properties, "rotation_angle", 90);
            if (angle != 90 && angle != 180 && angle != 270)
                throw std::invalid_argument("rotation_angle must be 90, 180 or 270");
        }
        std::vector<ModuleImage> outImages;
        outImages.reserve(images.size());

        for (const auto& wrap : images) {
            const cv::Mat baseMat = wrap.ImageObject;
            if (baseMat.empty()) {
                outImages.push_back(wrap);
                continue;
            }

            const int w = baseMat.cols;
            const int h = baseMat.rows;
            if (!fixedRotation && (vertical ? h >= w : w >= h)) {
                outImages.push_back(wrap);
                continue;
            }

            std::vector<double> A;
            int newW = w;
            int newH = h;
            GetRectRotationAffine(angle, w, h, A, newW, newH);

            cv::Mat rotated = RotateRectView(baseMat, angle);
            if (rotated.empty()) {
                outImages.push_back(wrap);
                continue;
            }

            const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                ? wrap.TransformState
                : TransformationState(w, h);
            const TransformationState childState = parentState.DeriveChild(A, newW, newH);
            ModuleImage child = wrap.DeriveTransform(rotated, childState);
            if (!wrap.AffineImage.empty())
                child.AffineImage = RotateRectView(wrap.AffineImage, angle);
            outImages.push_back(std::move(child));
        }

        GetFlowRelations()->RegisterImages(outImages);
        return ModuleIO(std::move(outImages), Json::array(), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("pre_process/rect_image_correction", RectImageCorrectionModule);

/// pre_process/image_rescale, features/image_rescale
class ImageRescaleModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();
        double scale = GetDoubleProp(Properties, "scale", 1.0);
        scale = std::max(0.01, std::min(10.0, scale));

        std::vector<ModuleImage> outImages;
        for (const auto& wrap : images) {
            if (wrap.ImageObject.empty()) continue;
            const cv::Mat baseMat = wrap.ImageObject;
            const int W = std::max(1, baseMat.cols);
            const int H = std::max(1, baseMat.rows);
            const int tw = std::max(1, static_cast<int>(std::lround(static_cast<double>(W) / scale)));
            const int th = std::max(1, static_cast<int>(std::lround(static_cast<double>(H) / scale)));
            cv::Mat resized;
            cv::resize(baseMat, resized, cv::Size(tw, th));
            const std::vector<double> A = {
                static_cast<double>(tw) / static_cast<double>(W), 0.0, 0.0,
                0.0, static_cast<double>(th) / static_cast<double>(H), 0.0
            };
            const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                ? wrap.TransformState
                : TransformationState(W, H);
            const TransformationState childState = parentState.DeriveChild(A, tw, th);
            outImages.push_back(wrap.DeriveTransform(resized, childState));
        }
        GetFlowRelations()->RegisterImages(outImages);
        return ModuleIO(std::move(outImages), results, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("pre_process/image_rescale", ImageRescaleModule);
DLCV_FLOW_REGISTER_MODULE("features/image_rescale", ImageRescaleModule);

class ImageAngleModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    static std::pair<std::string, double> AngleLabelAndDelta(const ModuleImage& image, int places, double snapThreshold = 0.0) {
        // 本地运行时以空数组表示未发生变换的单位矩阵。
        const auto m = image.TransformState.AffineMatrix2x3.empty()
            ? std::vector<double>{1, 0, 0, 0, 1, 0} : image.TransformState.AffineMatrix2x3;
        if (m.size() != 6 || !std::all_of(m.begin(), m.end(), [](double v) { return std::isfinite(v); }))
            throw std::invalid_argument("获取图像角度需要有限的 2×3 变换矩阵");
        const double xx = m[0] * m[0] + m[3] * m[3];
        const double yy = m[1] * m[1] + m[4] * m[4];
        const double xy = m[0] * m[1] + m[3] * m[4];
        const double scale = (xx + yy) / 2;
        if (!(scale > 0) || !std::isfinite(scale) || !(m[0] * m[4] - m[1] * m[3] > 0) ||
            std::abs(xx / scale - 1) > 1e-6 || std::abs(yy / scale - 1) > 1e-6 || std::abs(xy / scale) > 1e-6)
            throw std::invalid_argument("获取图像角度仅支持旋转、平移和正等比缩放矩阵");
        double angle = std::atan2(m[1], m[0]) * 180 / kPi;
        if (angle < 0) angle += 360;
        // 用十二位十进制定点整数消除半值附近噪声，先按目标位数半入舍入得到显示角度，
        // 再用显示角度判断是否命中 8 个标准角吸附；命中时仍按精确原始角度差同步拉正 bbox。
        constexpr int64_t kScale = 1000000000000LL;
        constexpr int64_t kCircle = 360LL * kScale;
        constexpr int64_t kStep = 45LL * kScale;
        constexpr int64_t kHalfStep = 22500000000000LL;
        int64_t rawTicks = static_cast<int64_t>(std::llround(angle * 1e12)) % kCircle;
        if (rawTicks < 0) rawTicks += kCircle;
        const int64_t divisor = places == 0 ? 1000000000000LL : places == 1 ? 100000000000LL : 10000000000LL;
        const int units = places == 0 ? 1 : places == 1 ? 10 : 100;
        int64_t roundedUnits = ((rawTicks + divisor / 2) / divisor) % (360 * units);
        const int64_t displayTicks = roundedUnits * divisor;
        double deltaRad = 0.0;
        if (snapThreshold > 0.0) {
            const int64_t thresholdTicks = static_cast<int64_t>(std::llround(snapThreshold * 1e12));
            const int64_t sector = (displayTicks + kHalfStep) / kStep;
            const int64_t target = sector * kStep;
            const int64_t diff = displayTicks >= target ? (displayTicks - target) : (target - displayTicks);
            if (diff <= thresholdTicks) {
                const int64_t snappedTicks = target % kCircle;
                const int64_t deltaTicks = ((snappedTicks - rawTicks + 540LL * kScale) % kCircle) - 180LL * kScale;
                if (deltaTicks != 0)
                    deltaRad = (static_cast<double>(deltaTicks) / 1e12) * kPi / 180.0;
                roundedUnits = (snappedTicks / divisor) % (360 * units);
            }
        }
        std::ostringstream label;
        label.imbue(std::locale::classic());
        label << std::fixed << std::setprecision(places) << static_cast<double>(roundedUnits) / units;
        return {label.str(), deltaRad};
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json placesValue = Properties.value("decimal_places", Json(0));
        if (!placesValue.is_number_integer() || placesValue < 0 || placesValue > 2)
            throw std::invalid_argument("小数位数必须是 0～2 的整数");
        const int places = placesValue.get<int>();
        const Json snapValue = Properties.value("snap_threshold", Json(0.0));
        if (!snapValue.is_number())
            throw std::invalid_argument("角度吸附阈值必须是 0～22.5 的数字");
        const double snapThreshold = snapValue.get<double>();
        if (!std::isfinite(snapThreshold) || snapThreshold < 0.0 || snapThreshold > 22.5)
            throw std::invalid_argument("角度吸附阈值必须是 0～22.5 的数字");
        Json output = resultList.is_array() ? resultList : Json::array();
        const ChannelMatcher matcher = MatchChannel(imageList);
        for (auto& entry : output) {
            if (!entry.is_object() || !entry.contains("type") || entry.at("type") != "local" ||
                !entry.contains("sample_results") || !entry.at("sample_results").is_array() || entry.at("sample_results").empty()) continue;
            int imgPos = -1;
            const std::int64_t eid = ParseEntryImageId(entry);
            if (eid > 0) {
                ChannelMatchOptions idOpts;
                idOpts.StrictId = true;
                imgPos = matcher.MatchPos(entry, idOpts);
            }
            if (imgPos < 0) {
                if (!entry.contains("index") || !entry.at("index").is_number_integer() ||
                    entry.at("index") < 0 || entry.at("index") >= imageList.size())
                    throw std::invalid_argument("获取图像角度：结果 index 无法定位输入图像");
                imgPos = entry.at("index").get<int>();
            }
            const auto resultPair = AngleLabelAndDelta(imageList.at(static_cast<size_t>(imgPos)), places, snapThreshold);
            const auto& label = resultPair.first;
            const double deltaRad = resultPair.second;
            for (auto& detection : entry["sample_results"]) {
                if (detection.is_object()) {
                    if (deltaRad != 0.0) SnapRotatedBboxInPlace(detection, deltaRad);
                    detection["category_name"] = label;
                }
            }
            if (entry.contains("category_name")) entry["category_name"] = label;
            if (deltaRad != 0.0) entry["angle_snap_delta_rad"] = deltaRad;
        }
        return ModuleIO(imageList, std::move(output));
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/image_angle", ImageAngleModule);

} // namespace flow
} // namespace dlcv_infer
