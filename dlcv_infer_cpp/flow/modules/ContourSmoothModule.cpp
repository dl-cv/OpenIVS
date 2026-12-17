#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/FlowModuleHelpers.h"
#include "flow/utils/CategoryBlockText.h"
#include "flow/utils/MaskRleUtils.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <limits>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "opencv2/core.hpp"
#include "opencv2/imgproc.hpp"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

/// post_process/contour_smooth, features/contour_smooth
/// 通用傅里叶轮廓平滑：按弧长均匀重采样并对闭合轮廓执行高斯窗一维复数傅里叶低通平滑，
/// 统一支持多边形与掩码轮廓，并同步更新平滑后的 mask_rle、polygon/poly 与 bbox。
class ContourSmoothModule : public BaseModule {
public:
    using BaseModule::BaseModule;

    bool UsesFlowItems() const override { return true; }
    bool PreserveInputImages() const override { return true; }

    static std::vector<cv::Point2d> FourierSmoothContour(
        const std::vector<cv::Point2d>& inputPts,
        int samplePoints = 256,
        double cutoff = 16.0,
        bool hasImageSize = false,
        int imgW = 0,
        int imgH = 0) {
        if (inputPts.size() < 3) return inputPts;

        std::vector<cv::Point2d> pts;
        pts.reserve(inputPts.size());
        for (const auto& pt : inputPts) {
            if (!std::isfinite(pt.x) || !std::isfinite(pt.y)) continue;
            if (pts.empty()) {
                pts.push_back(pt);
            } else {
                const double dx = pt.x - pts.back().x;
                const double dy = pt.y - pts.back().y;
                if (std::hypot(dx, dy) > 1e-9) {
                    pts.push_back(pt);
                }
            }
        }
        if (pts.size() >= 4) {
            const double dx = pts.front().x - pts.back().x;
            const double dy = pts.front().y - pts.back().y;
            if (std::hypot(dx, dy) <= 1e-9) {
                pts.pop_back();
            }
        }
        if (pts.size() < 3) return inputPts;

        const size_t m = pts.size();
        std::vector<double> cum(m + 1, 0.0);
        for (size_t i = 0; i < m; ++i) {
            const cv::Point2d& p0 = pts[i];
            const cv::Point2d& p1 = pts[(i + 1) % m];
            cum[i + 1] = cum[i] + std::hypot(p1.x - p0.x, p1.y - p0.y);
        }
        const double totalLen = cum.back();
        if (totalLen <= 1e-6) return pts;

        const int n = std::max(32, std::min(1024, samplePoints));
        cv::Mat complexIn(1, n, CV_64FC2);
        cv::Vec2d* inRow = complexIn.ptr<cv::Vec2d>(0);

        size_t segIdx = 0;
        for (int i = 0; i < n; ++i) {
            const double s = totalLen * static_cast<double>(i) / static_cast<double>(n);
            while (segIdx + 1 < m && cum[segIdx + 1] < s) {
                ++segIdx;
            }
            const double segStart = cum[segIdx];
            const double segLen = cum[segIdx + 1] - segStart;
            const double alpha = segLen > 1e-12 ? std::max(0.0, std::min(1.0, (s - segStart) / segLen)) : 0.0;
            const cv::Point2d& p0 = pts[segIdx];
            const cv::Point2d& p1 = pts[(segIdx + 1) % m];
            inRow[i][0] = p0.x + (p1.x - p0.x) * alpha;
            inRow[i][1] = p0.y + (p1.y - p0.y) * alpha;
        }

        cv::Mat spectrum;
        cv::dft(complexIn, spectrum, cv::DFT_COMPLEX_OUTPUT);
        cv::Vec2d* specRow = spectrum.ptr<cv::Vec2d>(0);

        const double effCutoff = std::max(1.0, std::min(cutoff, static_cast<double>(n) * 0.5));
        for (int k = 0; k < n; ++k) {
            const int signedFreq = (k <= n / 2) ? k : (k - n);
            const double ratio = static_cast<double>(signedFreq) / effCutoff;
            const double weight = std::abs(signedFreq) <= 1 ? 1.0 : std::exp(-0.5 * ratio * ratio);
            specRow[k][0] *= weight;
            specRow[k][1] *= weight;
        }

        cv::Mat smoothed;
        cv::dft(spectrum, smoothed, cv::DFT_INVERSE | cv::DFT_SCALE | cv::DFT_COMPLEX_OUTPUT);
        const cv::Vec2d* outRow = smoothed.ptr<cv::Vec2d>(0);

        std::vector<cv::Point2d> out;
        out.reserve(static_cast<size_t>(n));
        for (int i = 0; i < n; ++i) {
            double x = outRow[i][0];
            double y = outRow[i][1];
            if (hasImageSize && imgW > 0 && imgH > 0) {
                x = std::max(0.0, std::min(static_cast<double>(imgW), x));
                y = std::max(0.0, std::min(static_cast<double>(imgH), y));
            }
            out.emplace_back(x, y);
        }
        return out;
    }

    std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) override {
        const double cutoff = ReadCutoff();
        const int samplePoints = ReadSamplePoints();
        const int maskThreshold = ReadMaskThreshold();
        const auto targetSet = ParseTargetCategories();

        std::vector<FlowItem> outItems;
        outItems.reserve(items.size());
        for (const auto& item : items) {
            if (!item.HasLocalEntry || !item.Results.is_array() || item.Results.empty()) {
                outItems.push_back(item);
                continue;
            }
            int imgW = 0, imgH = 0;
            const bool hasSize = item.HasImage && !item.Image.ImageObject.empty() &&
                                 item.Image.ImageObject.cols > 0 && item.Image.ImageObject.rows > 0;
            if (hasSize) {
                imgW = item.Image.ImageObject.cols;
                imgH = item.Image.ImageObject.rows;
            }

            bool anyChanged = false;
            Json newDets = Json::array();
            for (const auto& detToken : item.Results) {
                if (!detToken.is_object()) {
                    newDets.push_back(detToken);
                    continue;
                }
                if (!targetSet.empty()) {
                    const std::string catKey = detToken.contains("category_name")
                        ? SafeNormalize(category_block::PythonString(detToken.at("category_name")))
                        : std::string();
                    if (catKey.empty() || targetSet.count(catKey) == 0) {
                        newDets.push_back(detToken);
                        continue;
                    }
                }
                Json newDet;
                if (SmoothDetection(detToken, cutoff, samplePoints, maskThreshold, hasSize, imgW, imgH, newDet)) {
                    anyChanged = true;
                    newDets.push_back(std::move(newDet));
                } else {
                    newDets.push_back(detToken);
                }
            }
            outItems.push_back(anyChanged ? item.WithResults(std::move(newDets)) : item);
        }
        return outItems;
    }

protected:
    static std::string SafeNormalize(const std::string& raw) {
        try { return category_block::Normalize(raw); }
        catch (...) {
            std::string t = TrimCopy(raw);
            for (char& ch : t) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
            return t;
        }
    }

    double ReadCutoff() const {
        if (!Properties.is_object() || !Properties.contains("cutoff")) return 16.0;
        const Json& v = Properties.at("cutoff");
        if (v.is_boolean()) return 16.0;
        double d = 16.0;
        if (TryReadDouble(v, d) && std::isfinite(d)) {
            return std::max(1.0, std::min(128.0, d));
        }
        return 16.0;
    }

    int ReadSamplePoints() const {
        if (!Properties.is_object() || !Properties.contains("sample_points")) return 256;
        const Json& v = Properties.at("sample_points");
        if (v.is_boolean()) return 256;
        double d = 256.0;
        if (TryReadDouble(v, d) && std::isfinite(d)) {
            return std::max(32, std::min(1024, static_cast<int>(std::llround(d))));
        }
        return 256;
    }

    int ReadMaskThreshold() const {
        if (!Properties.is_object() || !Properties.contains("mask_threshold")) return 127;
        const Json& v = Properties.at("mask_threshold");
        if (v.is_boolean()) return 127;
        double d = 127.0;
        if (TryReadDouble(v, d) && std::isfinite(d)) {
            return std::max(0, std::min(255, static_cast<int>(std::llround(d))));
        }
        return 127;
    }

    std::unordered_set<std::string> ParseTargetCategories(const char* key = "target_categories") const {
        std::unordered_set<std::string> out;
        if (!Properties.is_object() || !Properties.contains(key)) return out;
        const Json& raw = Properties.at(key);
        if (raw.is_string()) {
            std::string text = raw.get<std::string>();
            size_t cnComma = 0;
            while ((cnComma = text.find("\xEF\xBC\x8C", cnComma)) != std::string::npos) {
                text.replace(cnComma, 3, ",");
            }
            for (char& ch : text) {
                if (ch == ';' || ch == '\r' || ch == '\n') ch = ',';
            }
            size_t pos = 0;
            while (pos < text.size()) {
                size_t comma = text.find(',', pos);
                if (comma == std::string::npos) comma = text.size();
                const std::string key = SafeNormalize(text.substr(pos, comma - pos));
                if (!key.empty()) out.insert(key);
                pos = comma + 1;
            }
        } else if (raw.is_array()) {
            for (const auto& item : raw) {
                if (item.is_null() || item.is_boolean()) continue;
                const std::string key = SafeNormalize(category_block::PythonString(item));
                if (!key.empty()) out.insert(key);
            }
        }
        return out;
    }

    static bool ParseRing(const Json& token, std::vector<cv::Point2d>& ring) {
        ring.clear();
        if (!token.is_array() || token.size() < 3) return false;
        for (const auto& pt : token) {
            double x = 0.0, y = 0.0;
            bool ok = false;
            if (pt.is_array() && pt.size() >= 2) {
                ok = TryReadDouble(pt.at(0), x) && TryReadDouble(pt.at(1), y);
            } else if (pt.is_object() && pt.contains("x") && pt.contains("y")) {
                ok = TryReadDouble(pt.at("x"), x) && TryReadDouble(pt.at("y"), y);
            }
            if (ok && std::isfinite(x) && std::isfinite(y)) {
                ring.emplace_back(x, y);
            }
        }
        return ring.size() >= 3;
    }

    static Json RingToJson(const std::vector<cv::Point2d>& ring) {
        Json arr = Json::array();
        for (const auto& pt : ring) {
            arr.push_back(Json::array({pt.x, pt.y}));
        }
        return arr;
    }

    static double RingArea(const std::vector<cv::Point2d>& ring) {
        if (ring.size() < 3) return 0.0;
        std::vector<cv::Point2f> fpts;
        fpts.reserve(ring.size());
        for (const auto& pt : ring) fpts.emplace_back(static_cast<float>(pt.x), static_cast<float>(pt.y));
        return std::abs(cv::contourArea(fpts));
    }

    static bool TryBboxToXyxy(const Json& det, std::array<double, 4>& xyxy) {
        if (!det.contains("bbox") || !det.at("bbox").is_array()) return false;
        const Json& bbox = det.at("bbox");
        if (bbox.size() == 4) {
            double bx = 0.0, by = 0.0, bw = 0.0, bh = 0.0;
            if (!TryReadDouble(bbox.at(0), bx) || !TryReadDouble(bbox.at(1), by) ||
                !TryReadDouble(bbox.at(2), bw) || !TryReadDouble(bbox.at(3), bh)) {
                return false;
            }
            if (bw <= 0.0 || bh <= 0.0) return false;
            const bool withAngle = det.contains("with_angle") && det.at("with_angle").is_boolean() &&
                                   det.at("with_angle").get<bool>();
            double ang = 0.0;
            if (withAngle && det.contains("angle") && TryReadDouble(det.at("angle"), ang) && ang > -99.0) {
                cv::RotatedRect rr(cv::Point2f(static_cast<float>(bx), static_cast<float>(by)),
                                   cv::Size2f(static_cast<float>(bw), static_cast<float>(bh)),
                                   static_cast<float>(ang * 180.0 / kPi));
                cv::Rect2f br = rr.boundingRect2f();
                xyxy = {br.x, br.y, br.x + br.width, br.y + br.height};
                return true;
            }
            xyxy = {bx, by, bx + bw, by + bh};
            return true;
        }
        if (bbox.size() >= 5) {
            double cx = 0.0, cy = 0.0, bw = 0.0, bh = 0.0, ang = 0.0;
            if (!TryReadDouble(bbox.at(0), cx) || !TryReadDouble(bbox.at(1), cy) ||
                !TryReadDouble(bbox.at(2), bw) || !TryReadDouble(bbox.at(3), bh) ||
                !TryReadDouble(bbox.at(4), ang)) {
                return false;
            }
            if (bw <= 0.0 || bh <= 0.0) return false;
            cv::RotatedRect rr(cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)),
                               cv::Size2f(static_cast<float>(bw), static_cast<float>(bh)),
                               static_cast<float>(ang * 180.0 / kPi));
            cv::Rect2f br = rr.boundingRect2f();
            xyxy = {br.x, br.y, br.x + br.width, br.y + br.height};
            return true;
        }
        return false;
    }

    static bool RasterizeRings(
        const std::vector<std::vector<cv::Point2d>>& outerRings,
        const std::vector<std::vector<cv::Point2d>>& holeRings,
        bool hasSize,
        int imgW,
        int imgH,
        cv::Mat& outMask,
        std::array<double, 4>& outBboxXywh) {
        if (outerRings.empty()) return false;

        double minX = std::numeric_limits<double>::max();
        double minY = std::numeric_limits<double>::max();
        double maxX = std::numeric_limits<double>::lowest();
        double maxY = std::numeric_limits<double>::lowest();
        for (const auto& ring : outerRings) {
            for (const auto& pt : ring) {
                minX = std::min(minX, pt.x);
                minY = std::min(minY, pt.y);
                maxX = std::max(maxX, pt.x);
                maxY = std::max(maxY, pt.y);
            }
        }
        if (!std::isfinite(minX) || !std::isfinite(minY) || !std::isfinite(maxX) || !std::isfinite(maxY)) {
            return false;
        }

        int xMin = static_cast<int>(std::floor(minX));
        int yMin = static_cast<int>(std::floor(minY));
        int xMaxEnd = static_cast<int>(std::ceil(maxX)) + 1;
        int yMaxEnd = static_cast<int>(std::ceil(maxY)) + 1;
        if (hasSize && imgW > 0 && imgH > 0) {
            xMin = std::max(0, std::min(imgW - 1, xMin));
            yMin = std::max(0, std::min(imgH - 1, yMin));
            xMaxEnd = std::max(xMin + 1, std::min(imgW, xMaxEnd));
            yMaxEnd = std::max(yMin + 1, std::min(imgH, yMaxEnd));
        }

        const int wNew = std::max(1, xMaxEnd - xMin);
        const int hNew = std::max(1, yMaxEnd - yMin);
        outMask = cv::Mat::zeros(hNew, wNew, CV_8UC1);

        constexpr int shift = 4;
        constexpr int scale = 1 << shift;
        auto drawRings = [&](const std::vector<std::vector<cv::Point2d>>& rings, const cv::Scalar& color) {
            for (const auto& ring : rings) {
                if (ring.size() < 3) continue;
                std::vector<cv::Point> ipts;
                ipts.reserve(ring.size());
                for (const auto& pt : ring) {
                    ipts.emplace_back(cvRound((pt.x - xMin) * scale),
                                      cvRound((pt.y - yMin) * scale));
                }
                const std::vector<std::vector<cv::Point>> polys{ipts};
                cv::fillPoly(outMask, polys, color, cv::LINE_8, shift);
            }
        };
        drawRings(outerRings, cv::Scalar(255));
        drawRings(holeRings, cv::Scalar(0));

        outBboxXywh = {static_cast<double>(xMin), static_cast<double>(yMin),
                       static_cast<double>(wNew), static_cast<double>(hNew)};
        return true;
    }

    static bool SmoothDetection(
        const Json& det,
        double cutoff,
        int samplePoints,
        int maskThreshold,
        bool hasSize,
        int imgW,
        int imgH,
        Json& outDet) {
        bool hasPolygon = false;
        std::vector<cv::Point2d> smoothedPolygon;
        if (det.contains("polygon") && det.at("polygon").is_array()) {
            std::vector<cv::Point2d> ring;
            if (ParseRing(det.at("polygon"), ring)) {
                hasPolygon = true;
                smoothedPolygon = FourierSmoothContour(ring, samplePoints, cutoff, hasSize, imgW, imgH);
            }
        }

        bool hasPoly = false;
        bool polyIsMulti = false;
        std::vector<std::vector<cv::Point2d>> smoothedPolyRings;
        if (det.contains("poly") && det.at("poly").is_array() && !det.at("poly").empty()) {
            std::vector<cv::Point2d> singleRing;
            if (ParseRing(det.at("poly"), singleRing)) {
                hasPoly = true;
                smoothedPolyRings.push_back(
                    FourierSmoothContour(singleRing, samplePoints, cutoff, hasSize, imgW, imgH));
            } else {
                for (const auto& item : det.at("poly")) {
                    std::vector<cv::Point2d> r;
                    if (ParseRing(item, r)) {
                        smoothedPolyRings.push_back(
                            FourierSmoothContour(r, samplePoints, cutoff, hasSize, imgW, imgH));
                    }
                }
                if (!smoothedPolyRings.empty()) {
                    hasPoly = true;
                    polyIsMulti = true;
                }
            }
        }

        cv::Mat rawMask;
        bool hasMaskRle = false;
        if (det.contains("mask_rle") && det.at("mask_rle").is_object()) {
            rawMask = MaskInfoToMat(det.at("mask_rle"));
            hasMaskRle = !rawMask.empty();
        }

        if (!hasPolygon && !hasPoly && !hasMaskRle) return false;

        outDet = det;
        outDet.erase("mask");
        outDet.erase("mask_min_area_rect");

        std::vector<std::vector<cv::Point2d>> outerForRaster;
        std::vector<std::vector<cv::Point2d>> holesForRaster;

        if (hasPolygon) {
            outDet["polygon"] = RingToJson(smoothedPolygon);
            outerForRaster.push_back(smoothedPolygon);
        }
        if (hasPoly) {
            if (polyIsMulti) {
                Json polyArr = Json::array();
                for (const auto& r : smoothedPolyRings) polyArr.push_back(RingToJson(r));
                outDet["poly"] = std::move(polyArr);
                if (outerForRaster.empty()) outerForRaster = smoothedPolyRings;
            } else {
                outDet["poly"] = RingToJson(smoothedPolyRings[0]);
                if (outerForRaster.empty()) outerForRaster.push_back(smoothedPolyRings[0]);
            }
        }

        if (hasMaskRle) {
            cv::Mat newMask;
            std::array<double, 4> newBboxXywh{};
            if (!outerForRaster.empty()) {
                if (!RasterizeRings(outerForRaster, holesForRaster, hasSize, imgW, imgH, newMask, newBboxXywh)) {
                    return false;
                }
            } else {
                std::array<double, 4> bboxXyxy{};
                double xOff = 0.0, yOff = 0.0, sx = 1.0, sy = 1.0;
                if (TryBboxToXyxy(det, bboxXyxy)) {
                    xOff = std::floor(bboxXyxy[0]);
                    yOff = std::floor(bboxXyxy[1]);
                    if (rawMask.cols != std::ceil(bboxXyxy[2]) - xOff ||
                        rawMask.rows != std::ceil(bboxXyxy[3]) - yOff) {
                        xOff = bboxXyxy[0];
                        yOff = bboxXyxy[1];
                        sx = (bboxXyxy[2] - xOff) / rawMask.cols;
                        sy = (bboxXyxy[3] - yOff) / rawMask.rows;
                    }
                }

                cv::Mat binMask;
                cv::compare(rawMask, cv::Scalar(static_cast<double>(maskThreshold)), binMask, cv::CMP_GT);
                cv::Mat padded;
                cv::copyMakeBorder(binMask, padded, 2, 2, 2, 2, cv::BORDER_CONSTANT, cv::Scalar(0));

                std::vector<std::vector<cv::Point>> contours;
                std::vector<cv::Vec4i> hierarchy;
                cv::findContours(padded, contours, hierarchy, cv::RETR_CCOMP, cv::CHAIN_APPROX_NONE);
                if (contours.empty() || hierarchy.empty()) return false;

                std::vector<std::vector<cv::Point2d>> extRings;
                std::vector<std::vector<cv::Point2d>> holeRings;
                for (size_t i = 0; i < contours.size(); ++i) {
                    const auto& cnt = contours[i];
                    if (cnt.size() < 3) continue;
                    std::vector<cv::Point2d> globalPts;
                    globalPts.reserve(cnt.size());
                    for (const auto& p : cnt) {
                        const double lx = static_cast<double>(p.x) - 2.0;
                        const double ly = static_cast<double>(p.y) - 2.0;
                        globalPts.emplace_back(xOff + lx * sx, yOff + ly * sy);
                    }
                    const double areaVal = RingArea(globalPts);
                    auto smoothedPts = areaVal >= 4.0
                        ? FourierSmoothContour(globalPts, samplePoints, cutoff, hasSize, imgW, imgH)
                        : std::move(globalPts);
                    if (hierarchy[i][3] < 0) {
                        extRings.push_back(std::move(smoothedPts));
                    } else {
                        holeRings.push_back(std::move(smoothedPts));
                    }
                }
                if (extRings.empty()) return false;
                if (!RasterizeRings(extRings, holeRings, hasSize, imgW, imgH, newMask, newBboxXywh)) {
                    return false;
                }
            }

            outDet["mask_rle"] = MatToMaskInfo(newMask);
            outDet.erase("_mask_identity");
            outDet["bbox"] = Json::array({newBboxXywh[0], newBboxXywh[1], newBboxXywh[2], newBboxXywh[3]});
            outDet["with_mask"] = true;
            if (outDet.contains("with_bbox")) outDet["with_bbox"] = true;
            const bool wasWithAngle = det.contains("with_angle") && det.at("with_angle").is_boolean() &&
                                      det.at("with_angle").get<bool>();
            if (wasWithAngle || (det.contains("bbox") && det.at("bbox").is_array() && det.at("bbox").size() >= 5)) {
                outDet["with_angle"] = false;
                outDet.erase("angle");
            }
            const double nz = static_cast<double>(cv::countNonZero(newMask));
            if (outDet.contains("mask_area")) outDet["mask_area"] = nz;
            if (outDet.contains("area")) outDet["area"] = nz;
            return true;
        }

        if (!outerForRaster.empty()) {
            double minX = std::numeric_limits<double>::max();
            double minY = std::numeric_limits<double>::max();
            double maxX = std::numeric_limits<double>::lowest();
            double maxY = std::numeric_limits<double>::lowest();
            double maxArea = 0.0;
            for (const auto& ring : outerForRaster) {
                maxArea = std::max(maxArea, RingArea(ring));
                for (const auto& pt : ring) {
                    minX = std::min(minX, pt.x);
                    minY = std::min(minY, pt.y);
                    maxX = std::max(maxX, pt.x);
                    maxY = std::max(maxY, pt.y);
                }
            }
            const double bw = std::max(1.0, maxX - minX);
            const double bh = std::max(1.0, maxY - minY);
            outDet["bbox"] = Json::array({minX, minY, bw, bh});
            if (outDet.contains("with_bbox")) outDet["with_bbox"] = true;
            const bool wasWithAngle = det.contains("with_angle") && det.at("with_angle").is_boolean() &&
                                      det.at("with_angle").get<bool>();
            if (wasWithAngle || (det.contains("bbox") && det.at("bbox").is_array() && det.at("bbox").size() >= 5)) {
                outDet["with_angle"] = false;
                outDet.erase("angle");
            }
            if (outDet.contains("area")) outDet["area"] = maxArea;
        }
        return true;
    }
};

DLCV_FLOW_REGISTER_MODULE("post_process/contour_smooth", ContourSmoothModule);
DLCV_FLOW_REGISTER_MODULE("features/contour_smooth", ContourSmoothModule);

// 与轮廓平滑共用类别解析和实例坐标转换。拟合成功时只输出矢量轮廓。
class ShapeFitModule final : public ContourSmoothModule {
    using Ring = std::vector<cv::Point2d>;
    using Floats = std::vector<cv::Point2f>;

    static Ring ReadRing(const Json& det) {
        Ring ring;
        if (det.contains("polygon") && ParseRing(det.at("polygon"), ring)) return ring;
        if (det.contains("poly")) {
            const auto& poly = det.at("poly");
            if (ParseRing(poly.is_array() && poly.size() == 1 ? poly[0] : poly, ring)) return ring;
        }
        std::array<double, 4> box;
        if (!det.contains("mask_rle") || !det.at("mask_rle").is_object() || !TryBboxToXyxy(det, box)) return {};
        const auto mask = MaskInfoToMat(det.at("mask_rle"));
        if (mask.empty()) return {};
        std::vector<std::vector<cv::Point>> contours;
        cv::findContours(mask > 127, contours, cv::RETR_LIST, cv::CHAIN_APPROX_NONE);
        if (contours.size() != 1) return {};
        ring.clear();
        for (auto p : contours.front()) {
            ring.emplace_back(box[0] + p.x * (box[2] - box[0]) / mask.cols,
                              box[1] + p.y * (box[3] - box[1]) / mask.rows);
        }
        return ring;
    }

    static Ring Octagon(const Ring& points) {
        // 八倍角加权估计主方向，去掉最外侧约 2% 的毛刺后求相邻支撑线交点。
        cv::Point2d sum;
        size_t step = std::max<size_t>(1, points.size() / 40);
        for (size_t i = 0; i < points.size(); ++i) {
            auto d = points[(i + step) % points.size()] - points[i];
            double phase = 8 * std::atan2(d.y, d.x);
            sum += cv::Point2d(std::cos(phase), std::sin(phase)) * cv::norm(d);
        }
        std::array<cv::Point2d, 8> normals;
        std::array<double, 8> offsets;
        std::vector<double> distances(points.size());
        for (int i = 0; i < 8; ++i) {
            double angle = std::atan2(sum.y, sum.x) / 8 + i * CV_PI / 4;
            normals[i] = {std::cos(angle), std::sin(angle)};
            std::transform(points.begin(), points.end(), distances.begin(),
                           [&](auto p) { return p.dot(normals[i]); });
            auto nth = distances.end() - 1 - points.size() / 50;
            std::nth_element(distances.begin(), nth, distances.end());
            offsets[i] = *nth;
        }
        Ring result;
        for (int i = 0; i < 8; ++i) {
            int j = (i + 1) % 8;
            auto a = normals[i], b = normals[j];
            cv::Point2d v((offsets[i] * b.y - offsets[j] * a.y) / a.cross(b),
                          (offsets[j] * a.x - offsets[i] * b.x) / a.cross(b));
            for (int k = 0; k < 8; ++k)
                if (v.dot(normals[k]) > offsets[k] + 1e-5) return {};
            result.push_back(v);
        }
        return result;
    }

    static Ring FitRing(const Ring& ring, const std::string& shape) {
        if (ring.size() < (shape == "rectangle" ? 4u : shape == "octagon" ? 8u : 5u)) return {};
        Floats points(ring.begin(), ring.end());
        if (cv::contourArea(points) < 4) return {};
        if (shape == "octagon") return Octagon(ring);
        if (shape == "rectangle") {
            cv::Point2f corners[4];
            cv::minAreaRect(points).points(corners);
            return Ring(corners, corners + 4);
        }
        auto ellipse = cv::fitEllipse(points);
        double a = ellipse.size.width / 2, b = ellipse.size.height / 2;
        if (shape == "circle") a = b = (a + b) / 2;
        double angle = ellipse.angle * CV_PI / 180;
        double c = std::cos(angle), s = std::sin(angle);
        Ring result;
        for (int i = 0; i < 64; ++i) {
            double x = a * std::cos(i * CV_PI / 32), y = b * std::sin(i * CV_PI / 32);
            result.emplace_back(ellipse.center.x + x * c - y * s, ellipse.center.y + x * s + y * c);
        }
        return result;
    }

    static bool Fit(Json& det, const std::string& shape, cv::Size size, double threshold) {
        auto ring = ReadRing(det);
        auto fit = FitRing(ring, shape);
        if (fit.empty()) return false;
        Floats vertices(fit.begin(), fit.end());
        if (!cv::isContourConvex(vertices)) return false;
        cv::Point2d low = fit.front(), high = fit.front();
        for (auto p : fit) {
            if (!std::isfinite(p.x) || !std::isfinite(p.y)) return false;
            low = {std::min(low.x, p.x), std::min(low.y, p.y)};
            high = {std::max(high.x, p.x), std::max(high.y, p.y)};
        }
        Json bbox = Json::array({low.x, low.y, high.x - low.x, high.y - low.y});
        for (auto p : ring) {
            low = {std::min(low.x, p.x), std::min(low.y, p.y)};
            high = {std::max(high.x, p.x), std::max(high.y, p.y)};
        }
        if (!size.empty() && (low.x <= 0 || low.y <= 0 || high.x >= size.width - 1 || high.y >= size.height - 1))
            return false;
        double scale = std::min(1., 254 / std::max({1., high.x - low.x, high.y - low.y}));
        auto raster = [&](const Ring& r) {
            cv::Mat mask = cv::Mat::zeros(cvCeil((high.y - low.y) * scale) + 1,
                                          cvCeil((high.x - low.x) * scale) + 1, CV_8UC1);
            std::vector<cv::Point> pixels;
            for (auto p : r) pixels.emplace_back(cvRound((p.x - low.x) * scale), cvRound((p.y - low.y) * scale));
            cv::fillPoly(mask, std::vector<std::vector<cv::Point>>{pixels}, cv::Scalar(1));
            return mask;
        };
        auto a = raster(ring), b = raster(fit);
        int common = cv::countNonZero(a & b);
        if (!common || common < threshold * cv::countNonZero(a | b)) return false;
        for (auto key : {"mask", "mask_array", "mask_rle", "_mask_identity", "mask_area", "mask_min_area_rect", "poly", "angle"})
            det.erase(key);
        det["bbox"] = std::move(bbox);
        det["with_mask"] = false;
        det["with_angle"] = false;
        det["with_bbox"] = true;
        det["polygon"] = RingToJson(fit);
        det["area"] = cv::contourArea(vertices);
        return true;
    }

public:
    using ContourSmoothModule::ContourSmoothModule;

    std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) override {
        std::unordered_map<std::string, std::string> mapping;
        auto add = [&](const char* key, std::unordered_set<std::string> defaults) {
            auto labels = Properties.contains(key) ? ParseTargetCategories(key) : defaults;
            for (const auto& label : labels) mapping.emplace(label, key);
        };
        add("rectangle", {u8"矩形"});
        add("octagon", {u8"8边形", u8"八边形"});
        add("circle", {u8"圆形"});
        add("ellipse", {u8"椭圆"});
        double threshold = std::max(0., std::min(1., GetDoubleProp(Properties, "min_iou", 0.8)));
        std::vector<FlowItem> output;
        for (const auto& item : items) {
            if (!item.HasLocalEntry || !item.Results.is_array() || item.Results.empty()) {
                output.push_back(item);
                continue;
            }
            auto results = item.Results;
            auto size = item.HasImage ? item.Image.ImageObject.size() : cv::Size();
            for (auto& det : results) {
                if (!det.is_object() || !det.contains("category_name")) continue;
                auto it = mapping.find(SafeNormalize(category_block::PythonString(det.at("category_name"))));
                if (it != mapping.end()) Fit(det, it->second, size, threshold);
            }
            output.push_back(item.WithResults(std::move(results)));
        }
        return output;
    }
};

DLCV_FLOW_REGISTER_MODULE("other/shape_fit", ShapeFitModule);


} // namespace flow
} // namespace dlcv_infer
