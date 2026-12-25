#pragma once

#include <algorithm>
#include <cmath>
#include <functional>
#include <regex>
#include <string>
#include <vector>

#include <opencv2/core.hpp>
#include <opencv2/imgproc.hpp>

#include "dlcv_infer.h"

namespace demo2 {

constexpr double kMergeIouThreshold = 0.2;
constexpr double kMergeIosThreshold = 0.2;
constexpr double kCrossCategoryMergeIouThreshold = 0.5;
constexpr double kCrossCategoryMergeIosThreshold = 0.5;
constexpr double kInternalWindowEdgeMarginPx = 6.0;
constexpr double kCropExpandPercent = 10.0;
constexpr double kCropExpandPercentLimit = 32.0;

struct ExtractDetection {
    dlcv_infer::ObjectResult objectResult = dlcv_infer::ObjectResult(
        0, "", 0.0f, 0.0f, {}, false, cv::Mat(), true, false, -100.0f);
    cv::Rect2d mergeAabb;
    int order = 0;
    bool touchesInternalWindowEdge = false;
};

inline int normalizeRightAngle(int angle) {
    int normalized = angle % 360;
    if (normalized < 0) {
        normalized += 360;
    }
    if (normalized != 0 && normalized != 90 && normalized != 180 && normalized != 270) {
        return 0;
    }
    return normalized;
}

inline std::string trimAsciiCopy(const std::string& value) {
    const size_t first = value.find_first_not_of(" \t\r\n\f\v");
    if (first == std::string::npos) {
        return {};
    }
    const size_t last = value.find_last_not_of(" \t\r\n\f\v");
    return value.substr(first, last - first + 1);
}

inline bool parseCategoryAndAngleUtf8(const std::string& categoryNameUtf8, std::string& baseName, int& angle) {
    const std::string normalized = trimAsciiCopy(categoryNameUtf8);
    angle = 0;
    if (normalized.empty()) {
        baseName.clear();
        return false;
    }

    static const std::regex kCategoryAngleRegex("^(.*?)(0|90|180|270)$");
    std::smatch match;
    if (!std::regex_match(normalized, match, kCategoryAngleRegex)) {
        baseName = normalized;
        return false;
    }

    const std::string prefix = trimAsciiCopy(match[1].str());
    if (prefix.empty()) {
        baseName = normalized;
        return false;
    }

    baseName = prefix;
    try {
        angle = normalizeRightAngle(std::stoi(match[2].str()));
    } catch (...) {
        angle = 0;
        return false;
    }
    return true;
}

inline bool hasRotatedAngle(const dlcv_infer::ObjectResult& obj) {
    return obj.withAngle || obj.bbox.size() == 5;
}

inline double resolveObjectAngleRad(const dlcv_infer::ObjectResult& obj) {
    double angleRad = obj.angle;
    if (std::abs(angleRad + 100.0) < 1e-6 && obj.bbox.size() >= 5) {
        angleRad = obj.bbox[4];
    }
    if (std::abs(angleRad + 100.0) < 1e-6 || !std::isfinite(angleRad)) {
        angleRad = 0.0;
    }
    return angleRad;
}

inline cv::Rect2d getAabbFromObject(const dlcv_infer::ObjectResult& obj) {
    if (obj.bbox.size() < 4) {
        return {};
    }
    const double w = std::abs(obj.bbox[2]);
    const double h = std::abs(obj.bbox[3]);
    if (w <= 0.0 || h <= 0.0) {
        return {};
    }
    if (hasRotatedAngle(obj)) {
        const double cx = obj.bbox[0];
        const double cy = obj.bbox[1];
        const double angleRad = resolveObjectAngleRad(obj);
        const double cosAbs = std::abs(std::cos(angleRad));
        const double sinAbs = std::abs(std::sin(angleRad));
        const double aabbW = w * cosAbs + h * sinAbs;
        const double aabbH = w * sinAbs + h * cosAbs;
        return cv::Rect2d(cx - aabbW / 2.0, cy - aabbH / 2.0, aabbW, aabbH);
    }
    return cv::Rect2d(obj.bbox[0], obj.bbox[1], w, h);
}

inline bool touchesInternalWindowEdge(
    const cv::Rect2d& aabb,
    const cv::Rect& window,
    int fullImageWidth,
    int fullImageHeight,
    double marginPx = kInternalWindowEdgeMarginPx) {
    if (aabb.width <= 0.0 || aabb.height <= 0.0 || window.width <= 0 || window.height <= 0) {
        return false;
    }
    const double margin = std::max(0.0, marginPx);
    if (window.x > 0 && aabb.x <= static_cast<double>(window.x) + margin) {
        return true;
    }
    if (window.y > 0 && aabb.y <= static_cast<double>(window.y) + margin) {
        return true;
    }
    if (window.x + window.width < fullImageWidth
        && (aabb.x + aabb.width) >= static_cast<double>(window.x + window.width) - margin) {
        return true;
    }
    if (window.y + window.height < fullImageHeight
        && (aabb.y + aabb.height) >= static_cast<double>(window.y + window.height) - margin) {
        return true;
    }
    return false;
}

inline double getObjectArea(const dlcv_infer::ObjectResult& obj) {
    if (obj.bbox.size() >= 4) {
        return std::abs(obj.bbox[2] * obj.bbox[3]);
    }
    return obj.area > 0.0f ? static_cast<double>(obj.area) : 0.0;
}

inline double intersectionArea(const cv::Rect2d& a, const cv::Rect2d& b) {
    const double x1 = std::max(a.x, b.x);
    const double y1 = std::max(a.y, b.y);
    const double x2 = std::min(a.x + a.width, b.x + b.width);
    const double y2 = std::min(a.y + a.height, b.y + b.height);
    if (x2 <= x1 || y2 <= y1) {
        return 0.0;
    }
    return (x2 - x1) * (y2 - y1);
}

inline bool canMergeDetections(
    const ExtractDetection& clusterRep,
    const std::string& clusterBaseCategory,
    const ExtractDetection& candidate,
    const std::string& candidateBaseCategory) {
    const cv::Rect2d& a = clusterRep.mergeAabb;
    const cv::Rect2d& b = candidate.mergeAabb;
    const double inter = intersectionArea(a, b);
    if (inter <= 0.0) {
        return false;
    }
    const double areaA = std::max(0.0, a.width) * std::max(0.0, a.height);
    const double areaB = std::max(0.0, b.width) * std::max(0.0, b.height);
    const double unionArea = areaA + areaB - inter;
    if (unionArea <= 0.0) {
        return false;
    }
    const double iou = inter / unionArea;
    const double ios = inter / std::max(1e-6, std::min(areaA, areaB));

    if (clusterBaseCategory == candidateBaseCategory) {
        return iou >= kMergeIouThreshold || ios >= kMergeIosThreshold;
    }
    if (iou >= kCrossCategoryMergeIouThreshold) {
        return true;
    }
    return (clusterRep.touchesInternalWindowEdge || candidate.touchesInternalWindowEdge)
        && ios >= kCrossCategoryMergeIosThreshold;
}

inline bool isBetterRepresentative(const ExtractDetection& candidate, const ExtractDetection& current) {
    if (candidate.touchesInternalWindowEdge != current.touchesInternalWindowEdge) {
        return !candidate.touchesInternalWindowEdge;
    }
    const double areaCandidate = getObjectArea(candidate.objectResult);
    const double areaCurrent = getObjectArea(current.objectResult);
    if (areaCandidate > areaCurrent + 1e-6) {
        return true;
    }
    if (std::abs(areaCandidate - areaCurrent) <= 1e-6) {
        if (candidate.objectResult.score > current.objectResult.score + 1e-6f) {
            return true;
        }
        if (std::abs(candidate.objectResult.score - current.objectResult.score) <= 1e-6f
            && candidate.order < current.order) {
            return true;
        }
    }
    return false;
}

inline std::vector<ExtractDetection> mergeExtractResults(
    const std::vector<ExtractDetection>& fullImageDetections,
    const std::function<std::string(const std::string&)>& toUtf8 = {}) {
    std::vector<ExtractDetection> mergedAll;
    if (fullImageDetections.empty()) {
        return mergedAll;
    }

    struct RankedDetection {
        ExtractDetection detection;
        std::string baseCategory;
    };

    std::vector<RankedDetection> ranked;
    ranked.reserve(fullImageDetections.size());
    for (const auto& item : fullImageDetections) {
        ExtractDetection copy = item;
        if (copy.mergeAabb.width <= 0.0 || copy.mergeAabb.height <= 0.0) {
            copy.mergeAabb = getAabbFromObject(copy.objectResult);
        }
        if (copy.mergeAabb.width <= 0.0 || copy.mergeAabb.height <= 0.0) {
            continue;
        }
        const std::string utf8Name = toUtf8 ? toUtf8(copy.objectResult.categoryName) : copy.objectResult.categoryName;
        std::string baseName;
        int parsedAngle = 0;
        parseCategoryAndAngleUtf8(utf8Name, baseName, parsedAngle);
        ranked.push_back(RankedDetection{std::move(copy), std::move(baseName)});
    }

    std::sort(ranked.begin(), ranked.end(), [](const RankedDetection& a, const RankedDetection& b) {
        return isBetterRepresentative(a.detection, b.detection);
    });

    std::vector<RankedDetection> clusters;
    clusters.reserve(ranked.size());
    for (auto& item : ranked) {
        bool merged = false;
        for (auto& cluster : clusters) {
            if (!canMergeDetections(cluster.detection, cluster.baseCategory, item.detection, item.baseCategory)) {
                continue;
            }
            cluster.detection.order = std::min(cluster.detection.order, item.detection.order);
            merged = true;
            break;
        }
        if (!merged) {
            clusters.push_back(std::move(item));
        }
    }

    mergedAll.reserve(clusters.size());
    for (auto& cluster : clusters) {
        mergedAll.push_back(std::move(cluster.detection));
    }
    std::sort(mergedAll.begin(), mergedAll.end(), [](const ExtractDetection& a, const ExtractDetection& b) {
        return a.order < b.order;
    });
    return mergedAll;
}

inline void computeCropExpand(double width, double height, double& expandW, double& expandH) {
    const double ratio = kCropExpandPercent / 100.0;
    expandW = std::min(std::max(0.0, width) * ratio, kCropExpandPercentLimit);
    expandH = std::min(std::max(0.0, height) * ratio, kCropExpandPercentLimit);
}

inline int computeRemainingRightAngle(
    int targetNormalizeAngle,
    bool hasTargetAngleSuffix,
    const dlcv_infer::ObjectResult& obj) {
    if (!hasTargetAngleSuffix) {
        return 0;
    }
    const int target = normalizeRightAngle(targetNormalizeAngle);
    if (!hasRotatedAngle(obj)) {
        return target;
    }
    const double angleDeg = resolveObjectAngleRad(obj) * 180.0 / CV_PI;
    const int snappedQuarter = static_cast<int>(std::llround(angleDeg / 90.0));
    const int snappedDeg = normalizeRightAngle(snappedQuarter * 90);
    return normalizeRightAngle(target - snappedDeg);
}

inline cv::Rect2d expandRect2d(
    const cv::Rect2d& rect,
    double expandW,
    double expandH,
    int imageWidth,
    int imageHeight) {
    if (imageWidth <= 0 || imageHeight <= 0 || rect.width <= 0.0 || rect.height <= 0.0) {
        return {};
    }
    const double ew = std::max(0.0, expandW);
    const double eh = std::max(0.0, expandH);
    const double left = std::max(0.0, rect.x - ew);
    const double top = std::max(0.0, rect.y - eh);
    const double right = std::min(static_cast<double>(imageWidth), rect.x + rect.width + ew);
    const double bottom = std::min(static_cast<double>(imageHeight), rect.y + rect.height + eh);
    if (right <= left || bottom <= top) {
        return {};
    }
    return cv::Rect2d(left, top, right - left, bottom - top);
}

inline cv::Rect clampRectToImage(const cv::Rect2d& rect, int imageWidth, int imageHeight) {
    int left = static_cast<int>(std::floor(rect.x));
    int top = static_cast<int>(std::floor(rect.y));
    int right = static_cast<int>(std::ceil(rect.x + rect.width));
    int bottom = static_cast<int>(std::ceil(rect.y + rect.height));
    left = std::max(0, std::min(imageWidth - 1, left));
    top = std::max(0, std::min(imageHeight - 1, top));
    right = std::max(left + 1, std::min(imageWidth, right));
    bottom = std::max(top + 1, std::min(imageHeight, bottom));
    return cv::Rect(left, top, right - left, bottom - top);
}

inline std::vector<double> matrixFromAffineMat(const cv::Mat& affine) {
    return {
        affine.at<double>(0, 0),
        affine.at<double>(0, 1),
        affine.at<double>(0, 2),
        affine.at<double>(1, 0),
        affine.at<double>(1, 1),
        affine.at<double>(1, 2)};
}

inline bool tryBuildRotatedCrop(
    const cv::Mat& fullImage,
    const dlcv_infer::ObjectResult& obj,
    double expandW,
    double expandH,
    cv::Mat& roi,
    std::vector<double>& fullToCropAffine) {
    roi.release();
    fullToCropAffine.clear();
    if (obj.bbox.size() < 4 || !hasRotatedAngle(obj)) {
        return false;
    }

    const double cx = obj.bbox[0];
    const double cy = obj.bbox[1];
    const double w = std::abs(obj.bbox[2]) + std::max(0.0, expandW) * 2.0;
    const double h = std::abs(obj.bbox[3]) + std::max(0.0, expandH) * 2.0;
    if (w <= 1.0 || h <= 1.0) {
        return false;
    }

    const double angleDeg = resolveObjectAngleRad(obj) * 180.0 / CV_PI;
    cv::Mat rotMat = cv::getRotationMatrix2D(cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)), angleDeg, 1.0);
    rotMat.at<double>(0, 2) += w / 2.0 - cx;
    rotMat.at<double>(1, 2) += h / 2.0 - cy;
    const int outW = std::max(1, static_cast<int>(std::llround(w)));
    const int outH = std::max(1, static_cast<int>(std::llround(h)));
    cv::warpAffine(fullImage, roi, rotMat, cv::Size(outW, outH));
    if (roi.empty()) {
        roi.release();
        return false;
    }
    fullToCropAffine = matrixFromAffineMat(rotMat);
    return true;
}

inline cv::Mat rotateRoiByRightAngle(const cv::Mat& roi, int angle) {
    if (angle == 0) {
        return roi;
    }
    cv::Mat rotated;
    if (angle == 90) {
        cv::rotate(roi, rotated, cv::ROTATE_90_COUNTERCLOCKWISE);
        return rotated;
    }
    if (angle == 180) {
        cv::rotate(roi, rotated, cv::ROTATE_180);
        return rotated;
    }
    if (angle == 270) {
        cv::rotate(roi, rotated, cv::ROTATE_90_CLOCKWISE);
        return rotated;
    }
    return roi;
}

inline std::vector<double> buildRightAngleAffine(int srcW, int srcH, int angle, int& dstW, int& dstH) {
    angle = normalizeRightAngle(angle);
    if (angle == 90) {
        dstW = srcH;
        dstH = srcW;
        return {0.0, 1.0, 0.0, -1.0, 0.0, static_cast<double>(srcW)};
    }
    if (angle == 180) {
        dstW = srcW;
        dstH = srcH;
        return {-1.0, 0.0, static_cast<double>(srcW), 0.0, -1.0, static_cast<double>(srcH)};
    }
    if (angle == 270) {
        dstW = srcH;
        dstH = srcW;
        return {0.0, -1.0, static_cast<double>(srcH), 1.0, 0.0, 0.0};
    }
    dstW = srcW;
    dstH = srcH;
    return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
}

inline std::vector<double> invertAffine2x3(const std::vector<double>& a) {
    if (a.size() != 6) {
        return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
    }
    const double det = a[0] * a[4] - a[1] * a[3];
    if (std::abs(det) < 1e-12) {
        return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
    }
    const double inv00 = a[4] / det;
    const double inv01 = -a[1] / det;
    const double inv10 = -a[3] / det;
    const double inv11 = a[0] / det;
    const double inv02 = -(inv00 * a[2] + inv01 * a[5]);
    const double inv12 = -(inv10 * a[2] + inv11 * a[5]);
    return {inv00, inv01, inv02, inv10, inv11, inv12};
}

inline std::vector<double> composeAffine(const std::vector<double>& first, const std::vector<double>& second) {
    auto to3x3 = [](const std::vector<double>& a) {
        if (a.size() != 6) {
            return std::vector<double>{1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
        }
        return std::vector<double>{a[0], a[1], a[2], a[3], a[4], a[5], 0.0, 0.0, 1.0};
    };
    const std::vector<double> m1 = to3x3(first);
    const std::vector<double> m2 = to3x3(second);
    std::vector<double> m(9, 0.0);
    for (int r = 0; r < 3; ++r) {
        for (int c = 0; c < 3; ++c) {
            m[r * 3 + c] =
                m1[r * 3 + 0] * m2[0 * 3 + c] +
                m1[r * 3 + 1] * m2[1 * 3 + c] +
                m1[r * 3 + 2] * m2[2 * 3 + c];
        }
    }
    return {m[0], m[1], m[2], m[3], m[4], m[5]};
}

inline cv::Point2d applyAffine(const std::vector<double>& a, const cv::Point2d& p) {
    return cv::Point2d(a[0] * p.x + a[1] * p.y + a[2], a[3] * p.x + a[4] * p.y + a[5]);
}

inline bool tryMapObjectToFull(
    const dlcv_infer::ObjectResult& obj,
    const std::vector<double>& normToFullAffine,
    dlcv_infer::ObjectResult& mapped) {
    if (obj.bbox.size() < 4) {
        return false;
    }

    std::vector<cv::Point2d> points;
    if (hasRotatedAngle(obj)) {
        const double cx = obj.bbox[0];
        const double cy = obj.bbox[1];
        const double w = std::abs(obj.bbox[2]);
        const double h = std::abs(obj.bbox[3]);
        if (w <= 0.0 || h <= 0.0) {
            return false;
        }
        const double angle = resolveObjectAngleRad(obj);
        const double cosV = std::cos(angle);
        const double sinV = std::sin(angle);
        const cv::Point2d offsets[] = {
            {-w / 2.0, -h / 2.0},
            {w / 2.0, -h / 2.0},
            {w / 2.0, h / 2.0},
            {-w / 2.0, h / 2.0}};
        for (const auto& offset : offsets) {
            points.emplace_back(
                cx + offset.x * cosV - offset.y * sinV,
                cy + offset.x * sinV + offset.y * cosV);
        }
    } else {
        const double x = obj.bbox[0];
        const double y = obj.bbox[1];
        const double w = std::abs(obj.bbox[2]);
        const double h = std::abs(obj.bbox[3]);
        if (w <= 0.0 || h <= 0.0) {
            return false;
        }
        points.emplace_back(x, y);
        points.emplace_back(x + w, y);
        points.emplace_back(x + w, y + h);
        points.emplace_back(x, y + h);
    }

    double minX = 1e300;
    double minY = 1e300;
    double maxX = -1e300;
    double maxY = -1e300;
    for (const auto& p : points) {
        const cv::Point2d mappedPoint = applyAffine(normToFullAffine, p);
        minX = std::min(minX, mappedPoint.x);
        minY = std::min(minY, mappedPoint.y);
        maxX = std::max(maxX, mappedPoint.x);
        maxY = std::max(maxY, mappedPoint.y);
    }
    const double outW = maxX - minX;
    const double outH = maxY - minY;
    if (outW <= 1e-6 || outH <= 1e-6) {
        return false;
    }
    mapped = dlcv_infer::ObjectResult(
        obj.categoryId,
        obj.categoryName,
        obj.score,
        static_cast<float>(outW * outH),
        std::vector<double>{minX, minY, outW, outH},
        false,
        cv::Mat(),
        true,
        false,
        -100.0f);
    return true;
}

}  // namespace demo2
