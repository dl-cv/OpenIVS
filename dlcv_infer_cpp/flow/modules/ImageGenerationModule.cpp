#include "flow/BaseModule.h"
#include "flow/utils/ResultPolygon.h"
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
#include <random>

namespace dlcv_infer {
namespace flow {

static void WarpCrop(const cv::Mat& src, cv::Mat& dst, const cv::Mat& transform, cv::Size size) {
    cv::Mat inv;
    cv::invertAffineTransform(transform, inv);
    auto* p = inv.ptr<double>();
    const double w = size.width - 1, h = size.height - 1;
    const double x = p[2], y = p[5];
    const int left = cvFloor(std::max(0., x + std::min(0., p[0]*w) + std::min(0., p[1]*h) - 2));
    const int top = cvFloor(std::max(0., y + std::min(0., p[3]*w) + std::min(0., p[4]*h) - 2));
    const int right = cvCeil(std::min(double(src.cols), x + std::max(0., p[0]*w) + std::max(0., p[1]*h) + 3));
    const int bottom = cvCeil(std::min(double(src.rows), y + std::max(0., p[3]*w) + std::max(0., p[4]*h) + 3));
    // Preserve warpAffine's fixed-point row offsets, including rounding ties.
    bool safe = left >= 0 && top >= 0 && right > left && bottom > top &&
        src.cols < 32767 && src.rows < 32767 && w < 32767 && h < 32767;
    for (int i = 0; safe && i < size.height; ++i) {
        safe = cvRound((p[1]*i + x)*1024) - left*1024 == cvRound((p[1]*i + (x-left))*1024)
            && cvRound((p[4]*i + y)*1024) - top*1024 == cvRound((p[4]*i + (y-top))*1024);
    }
    if (!safe) {
        cv::warpAffine(src, dst, transform, size);
        return;
    }
    p[2] -= left;
    p[5] -= top;
    cv::warpAffine(src(cv::Rect(left, top, right-left, bottom-top)), dst, inv, size,
                   cv::INTER_LINEAR | cv::WARP_INVERSE_MAP);
}

static std::string GenerateUuidString() {
    thread_local std::mt19937 gen(std::random_device{}());
    std::uniform_int_distribution<> dis(0, 15);
    std::uniform_int_distribution<> dis2(8, 11);
    std::stringstream ss;
    ss << std::hex;
    for (int i = 0; i < 8; i++) ss << dis(gen);
    ss << "-";
    for (int i = 0; i < 4; i++) ss << dis(gen);
    ss << "-4";
    for (int i = 0; i < 3; i++) ss << dis(gen);
    ss << "-";
    ss << dis2(gen);
    for (int i = 0; i < 3; i++) ss << dis(gen);
    ss << "-";
    for (int i = 0; i < 12; i++) ss << dis(gen);
    return ss.str();
}

/// features/image_generation
class ImageGenerationModule : public BaseModule {
    virtual bool KeepInstanceMask() const { return false; }
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& imagesIn = imageList;
        const Json empty = Json::array();
        const Json& resultsIn = resultList.is_array() ? resultList : empty;

        const double cropExpand = std::max(0.0, GetDoubleProp(Properties, "crop_expand", KeepInstanceMask() ? 4.0 : 0.0));
        std::string cropExpandMode = ReadString("crop_expand_mode", "pixel");
        cropExpandMode.erase(cropExpandMode.begin(),
                             std::find_if(cropExpandMode.begin(), cropExpandMode.end(),
                                          [] (unsigned char c) { return !std::isspace(c); }));
        cropExpandMode.erase(std::find_if(cropExpandMode.rbegin(), cropExpandMode.rend(),
                                          [] (unsigned char c) { return !std::isspace(c); }).base(),
                             cropExpandMode.end());
        std::transform(cropExpandMode.begin(), cropExpandMode.end(), cropExpandMode.begin(),
                       [] (unsigned char c) { return static_cast<char>(std::tolower(c)); });
        double cropExpandPercent = GetDoubleProp(Properties, "crop_expand_percent", 0.0);
        cropExpandPercent = std::max(0.0, cropExpandPercent);
        const double cropExpandPercentLimit = std::max(0.0, GetDoubleProp(Properties, "crop_expand_percent_limit", 32.0));
        if (cropExpandPercent > 0.0 && cropExpandMode != "pixel" && cropExpandMode != "px") {
            cropExpandMode = "percent";
        } else if (cropExpandPercent > 0.0 && cropExpand <= 0.0) {
            cropExpandMode = "percent";
        }
        const int minSize = std::max(1, GetIntProp(Properties, "min_size", 1));

        int cropW = -1, cropH = -1;
        try {
            if (Properties.is_object() && Properties.contains("crop_shape") && Properties.at("crop_shape").is_array()) {
                const Json& cs = Properties.at("crop_shape");
                if (cs.size() >= 2) {
                    cropW = cs.at(0).get<int>();
                    cropH = cs.at(1).get<int>();
                }
            }
        } catch (...) { cropW = -1; cropH = -1; }
        const bool hasCropShape = cropW > 0 && cropH > 0;
        const auto resolveExpand = [&] (double baseW, double baseH) -> std::pair<double, double> {
            if (cropExpandMode == "percent") {
                const double ratio = cropExpandPercent / 100.0;
                double expandW = std::max(0.0, baseW) * ratio;
                double expandH = std::max(0.0, baseH) * ratio;
                if (cropExpandPercentLimit > 0.0) {
                    expandW = std::min(expandW, cropExpandPercentLimit);
                    expandH = std::min(expandH, cropExpandPercentLimit);
                }
                return std::make_pair(expandW, expandH);
            }
            return std::make_pair(cropExpand, cropExpand);
        };

        const PackedFlowChannel packed = PackItems(imagesIn, resultsIn, false);

        std::vector<ModuleImage> imagesOut;
        Json resultsOut = Json::array();
        int outIndex = 0;

        for (const auto& item : packed.Items) {
            if (!item.HasImage || !item.HasLocalEntry) continue;

            const ModuleImage& parentWrap = item.Image;
            const cv::Mat& src = parentWrap.ImageObject;
            if (src.empty()) continue;
            const int W = src.cols;
            const int H = src.rows;

            if (!item.Results.is_array() || item.Results.empty()) continue;
            const Json& sampleResults = item.Results;

            for (const auto& sr : sampleResults) {
                if (!sr.is_object()) continue;
                if (!sr.contains("bbox") || !sr.at("bbox").is_array() || sr.at("bbox").size() < 4) continue;

                const Json& bbox = sr.at("bbox");
                bool withAngle = false;
                double angle = -100.0;
                try { withAngle = sr.contains("with_angle") ? sr.at("with_angle").get<bool>() : false; } catch (...) { withAngle = false; }
                try { angle = sr.contains("angle") ? sr.at("angle").get<double>() : -100.0; } catch (...) { angle = -100.0; }
                if ((!withAngle || angle <= -99.0) && bbox.size() >= 5) {
                    try { angle = bbox.at(4).get<double>(); withAngle = true; } catch (...) {}
                }

                cv::Mat cropped;
                std::vector<double> childA2x3;
                int cw = 0, ch = 0;
                double rbx0 = 0.0, rbx1 = 0.0, rbx2 = 0.0, rbx3 = 0.0;
                double rebuiltAngle = -100.0;
                bool rebuiltWithAngle = false;
                bool rebuiltWithBbox = false;

                if (withAngle && angle > -99.0) {
                    // rotated crop: bbox=[cx,cy,w,h], angle(rad)
                    const double cx = bbox.at(0).get<double>();
                    const double cy = bbox.at(1).get<double>();
                    const double w = std::abs(bbox.at(2).get<double>());
                    const double h = std::abs(bbox.at(3).get<double>());

                    double w2 = 0.0;
                    double h2 = 0.0;
                    if (hasCropShape) {
                        w2 = static_cast<double>(cropW);
                        h2 = static_cast<double>(cropH);
                    } else {
                        const auto expand = resolveExpand(w, h);
                        w2 = std::max<double>(minSize, w + 2.0 * expand.first);
                        h2 = std::max<double>(minSize, h + 2.0 * expand.second);
                    }
                    const int iw = std::max(minSize, static_cast<int>(w2));
                    const int ih = std::max(minSize, static_cast<int>(h2));

                    const double angDeg = angle * 180.0 / kPi;
                    cv::Mat rotMat = cv::getRotationMatrix2D(cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)), angDeg, 1.0);
                    rotMat.at<double>(0, 2) += (w2 / 2.0) - cx;
                    rotMat.at<double>(1, 2) += (h2 / 2.0) - cy;

                    WarpCrop(src, cropped, rotMat, cv::Size(iw, ih));
                    cw = iw; ch = ih;
                    childA2x3 = {
                        rotMat.at<double>(0,0), rotMat.at<double>(0,1), rotMat.at<double>(0,2),
                        rotMat.at<double>(1,0), rotMat.at<double>(1,1), rotMat.at<double>(1,2)
                    };

                    // 重建旋转框：把原始旋转框四点映射到裁剪坐标后重新拟合
                    try {
                        const double hw = std::max(0.5, w / 2.0);
                        const double hh = std::max(0.5, h / 2.0);
                        const double c = std::cos(angle);
                        const double s = std::sin(angle);
                        const double offs[4][2] = {
                            { -hw, -hh },
                            {  hw, -hh },
                            {  hw,  hh },
                            { -hw,  hh }
                        };
                        std::vector<cv::Point2f> ptsNew;
                        ptsNew.reserve(4);
                        for (int pi = 0; pi < 4; pi++) {
                            const double dx = offs[pi][0];
                            const double dy = offs[pi][1];
                            const double ox = cx + c * dx - s * dy;
                            const double oy = cy + s * dx + c * dy;
                            ptsNew.push_back(Apply2x3(childA2x3, cv::Point2f(static_cast<float>(ox), static_cast<float>(oy))));
                        }

                        const cv::RotatedRect rr = cv::minAreaRect(ptsNew);
                        rbx0 = rr.center.x;
                        rbx1 = rr.center.y;
                        rbx2 = std::max(1.0, std::abs(static_cast<double>(rr.size.width)));
                        rbx3 = std::max(1.0, std::abs(static_cast<double>(rr.size.height)));
                        rebuiltAngle = static_cast<double>(rr.angle) * kPi / 180.0;
                    } catch (...) {
                        // 兜底：避免旋转框拟合失败时丢失结果
                        rbx0 = w2 / 2.0;
                        rbx1 = h2 / 2.0;
                        rbx2 = std::max(1.0, w);
                        rbx3 = std::max(1.0, h);
                        rebuiltAngle = angle;
                    }
                    rebuiltWithBbox = true;
                    rebuiltWithAngle = true;
                } else {
                    // axis-aligned crop: bbox=[x,y,w,h]
                    const double x = bbox.at(0).get<double>();
                    const double y = bbox.at(1).get<double>();
                    const double bw = std::abs(bbox.at(2).get<double>());
                    const double bh = std::abs(bbox.at(3).get<double>());
                    const double x1 = x;
                    const double y1 = y;
                    const double x2 = x + bw;
                    const double y2 = y + bh;

                    int nx1 = 0, ny1 = 0, nx2 = 0, ny2 = 0;
                    if (hasCropShape) {
                        const double cx = (x1 + x2) / 2.0;
                        const double cy = (y1 + y2) / 2.0;
                        const double tx1 = std::max(0.0, std::min(static_cast<double>(W), cx - static_cast<double>(cropW) / 2.0));
                        const double ty1 = std::max(0.0, std::min(static_cast<double>(H), cy - static_cast<double>(cropH) / 2.0));
                        nx1 = static_cast<int>(std::floor(tx1));
                        ny1 = static_cast<int>(std::floor(ty1));
                        nx2 = static_cast<int>(std::max(static_cast<double>(nx1 + 1),
                                                        std::min(static_cast<double>(W), static_cast<double>(nx1 + cropW))));
                        ny2 = static_cast<int>(std::max(static_cast<double>(ny1 + 1),
                                                        std::min(static_cast<double>(H), static_cast<double>(ny1 + cropH))));
                    } else {
                        // 外扩：左上 floor，右下 int 截断（与 Python 一致）
                        const auto expand = resolveExpand(bw, bh);
                        const double tx1 = std::max(0.0, std::min(static_cast<double>(W), x1 - expand.first));
                        const double ty1 = std::max(0.0, std::min(static_cast<double>(H), y1 - expand.second));
                        nx1 = static_cast<int>(std::floor(tx1));
                        ny1 = static_cast<int>(std::floor(ty1));
                        const int rx2 = static_cast<int>(x2 + expand.first);
                        const int ry2 = static_cast<int>(y2 + expand.second);
                        nx2 = std::min(W, std::max(0, rx2));
                        ny2 = std::min(H, std::max(0, ry2));
                        nx2 = std::max(nx1 + minSize, nx2);
                        ny2 = std::max(ny1 + minSize, ny2);
                    }

                    nx1 = std::max(0, std::min(W, nx1));
                    ny1 = std::max(0, std::min(H, ny1));
                    nx2 = std::max(nx1 + 1, std::min(W, nx2));
                    ny2 = std::max(ny1 + 1, std::min(H, ny2));
                    cw = nx2 - nx1;
                    ch = ny2 - ny1;
                    if (cw <= 0 || ch <= 0) continue;
                    const cv::Rect rect(nx1, ny1, cw, ch);
                    cropped = src(rect).clone();
                    childA2x3 = { 1,0,-static_cast<double>(nx1), 0,1,-static_cast<double>(ny1) };

                    // 普通框保持 xywh 语义，写回裁剪图局部坐标
                    rbx0 = x - nx1;
                    rbx1 = y - ny1;
                    rbx2 = bw;
                    rbx3 = bh;
                    rebuiltAngle = -100.0;
                    rebuiltWithBbox = true;
                    rebuiltWithAngle = false;
                }

                if (cropped.empty()) continue;

                const TransformationState parentState = (parentWrap.TransformState.OriginalWidth > 0 && parentWrap.TransformState.OriginalHeight > 0)
                    ? parentWrap.TransformState
                    : TransformationState(src.cols, src.rows);
                const TransformationState childState = parentState.DeriveChild(childA2x3, cw, ch);
                ModuleImage childWrap = parentWrap.DeriveCrop(cropped, childState, GenerateUuidString());
                imagesOut.push_back(childWrap);

                Json outDet = sr;
                outDet.erase("mask_array");
                const bool keepMask = KeepInstanceMask() && !withAngle && outDet.contains("mask_rle") && outDet.at("mask_rle").is_object();
                if (!keepMask) outDet.erase("mask_rle");
                outDet.erase("mask");
                if (KeepInstanceMask() && !withAngle && HasResultPolygon(sr))
                    outDet["polygon"] = MapResultPolygon(ReadResultPolygon(sr), childA2x3);
                else outDet.erase("polygon");
                outDet.erase("poly");
                outDet["with_mask"] = keepMask;
                if (rebuiltWithBbox) {
                    if (rebuiltWithAngle) {
                        outDet["bbox"] = Json::array({ rbx0, rbx1, rbx2, rbx3, rebuiltAngle });
                    } else {
                        outDet["bbox"] = Json::array({ rbx0, rbx1, rbx2, rbx3 });
                    }
                }
                outDet["with_bbox"] = rebuiltWithBbox;
                outDet["with_angle"] = rebuiltWithAngle;
                outDet["angle"] = rebuiltWithAngle ? rebuiltAngle : -100.0;

                const Json extra = Json::object({{"originating_module", "pre_process/image_generation"}});
                resultsOut.push_back(MakeLocalResult(
                    outIndex, &imagesOut.back(), Json::array({ std::move(outDet) }), nullptr, parentWrap.OriginalIndex, &extra));
                outIndex += 1;
            }
        }

        GetFlowRelations()->RegisterImages(imagesOut);
        return ModuleIO(std::move(imagesOut), std::move(resultsOut), Json::array());
    }
};
class InstanceCropModule final : public ImageGenerationModule {
public:
    using ImageGenerationModule::ImageGenerationModule;
    bool KeepInstanceMask() const override { return true; }
};

DLCV_FLOW_REGISTER_MODULE("other/instance_crop", InstanceCropModule);
DLCV_FLOW_REGISTER_MODULE("pre_process/image_generation", ImageGenerationModule);
DLCV_FLOW_REGISTER_MODULE("features/image_generation", ImageGenerationModule);

} // namespace flow
} // namespace dlcv_infer
