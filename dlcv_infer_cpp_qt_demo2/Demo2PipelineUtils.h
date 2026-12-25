#pragma once

#include <algorithm>
#include <cmath>
#include <string_view>
#include <utility>
#include <vector>
#include <opencv2/imgproc.hpp>
#include "dlcv_infer.h"

namespace demo2 {

struct ExtractDetection {
    dlcv_infer::ObjectResult objectResult{0, "", 0.0f, 0.0f, {}, false, cv::Mat(), true, false, -100.0f};
    cv::Rect2d mergeAabb;
    int order = 0;
    bool touchesInternalWindowEdge = false;
};

// 后缀只含 ASCII 数字，直接在原类别上取视图，避免逐框转码。
inline int parseCategoryAngle(std::string_view& name) {
    constexpr auto spaces = " \t\r\n\f\v";
    name.remove_prefix((std::min)(name.size(), name.find_first_not_of(spaces)));
    name = name.substr(0, name.find_last_not_of(spaces) + 1);
    constexpr std::pair<std::string_view, int> suffixes[] = {{"270", 270}, {"180", 180}, {"90", 90}, {"0", 0}};
    for (auto [suffix, degrees] : suffixes) {
        if (name.size() < suffix.size() || name.substr(name.size() - suffix.size()) != suffix) continue;
        if (name.size() == suffix.size()) break;
        name.remove_suffix(suffix.size());
        name = name.substr(0, name.find_last_not_of(spaces) + 1);
        return degrees;
    }
    return -1;
}

inline double objectAngle(const dlcv_infer::ObjectResult& obj) {
    const double angle = obj.angle == -100 && obj.bbox.size() == 5 ? obj.bbox[4] : obj.angle;
    return angle == -100 || !std::isfinite(angle) ? 0 : angle;
}

// 将框的两条半轴投影至原图，避免构造并逐点遍历四个角。
inline cv::Rect2d getAabbFromObject(const dlcv_infer::ObjectResult& obj,
    const cv::Matx23d& m = cv::Matx23d::eye()) {
    const auto& b = obj.bbox;
    if (b.size() < 4 || !(b[2] > 0 && b[3] > 0) ||
        !std::isfinite(b[0]) || !std::isfinite(b[1]) || !std::isfinite(b[2] * b[3])) return {};
    const bool rotated = obj.withAngle || b.size() == 5;
    const double angle = rotated ? objectAngle(obj) : 0;
    const double c = angle == 0 ? 1 : std::cos(angle), s = angle == 0 ? 0 : std::sin(angle);
    const double x = rotated ? b[0] : b[0] + b[2] / 2;
    const double y = rotated ? b[1] : b[1] + b[3] / 2;
    const double cosAbs = std::abs(m(0, 0) * c + m(0, 1) * s);
    const double sinAbs = std::abs(m(1, 0) * c + m(1, 1) * s);
    const double w = cosAbs * b[2] + sinAbs * b[3], h = sinAbs * b[2] + cosAbs * b[3];
    return {m(0, 0) * x + m(0, 1) * y + m(0, 2) - w / 2,
            m(1, 0) * x + m(1, 1) * y + m(1, 2) - h / 2, w, h};
}

inline bool touchesInternalWindowEdge(const cv::Rect2d& box, const cv::Rect& window, int width, int height) {
    constexpr int margin = 6;
    return (window.x > 0 && box.x <= window.x + margin)
        || (window.y > 0 && box.y <= window.y + margin)
        || (window.br().x < width && box.br().x >= window.br().x - margin)
        || (window.br().y < height && box.br().y >= window.br().y - margin);
}

inline bool isBetterRepresentative(const ExtractDetection& a, const ExtractDetection& b) {
    if (a.touchesInternalWindowEdge != b.touchesInternalWindowEdge) return !a.touchesInternalWindowEdge;
    const auto& x = a.objectResult;
    const auto& y = b.objectResult;
    const double areaA = x.bbox[2] * x.bbox[3], areaB = y.bbox[2] * y.bbox[3];
    if (areaA != areaB) return areaA > areaB;
    if (std::isnan(x.score) != std::isnan(y.score)) return std::isnan(y.score);
    if (!std::isnan(x.score) && x.score != y.score) return x.score > y.score;
    return a.order < b.order;
}

inline bool canMergeDetections(const ExtractDetection& rep, const ExtractDetection& candidate) {
    const auto& a = rep.mergeAabb;
    const auto& b = candidate.mergeAabb;
    // 交并比不超过交集占较小框的比例，同一阈值只需判断一次。
    const double overlap = (a & b).area();
    if (overlap <= 0 || overlap < 0.2 * (std::min)(a.area(), b.area())) return false;
    if (rep.objectResult.categoryName == candidate.objectResult.categoryName) return true;
    std::string_view left = rep.objectResult.categoryName, right = candidate.objectResult.categoryName;
    parseCategoryAngle(left);
    parseCategoryAngle(right);
    if (left == right) return true;
    return candidate.touchesInternalWindowEdge && !rep.touchesInternalWindowEdge
        && b.area() < a.area() && overlap >= 0.5 * b.area();
}

inline void mergeExtractResults(std::vector<ExtractDetection>& items) {
    for (size_t i = 0; i < items.size(); ++i) items[i].order = static_cast<int>(i);
    std::sort(items.begin(), items.end(), isBetterRepresentative);
    size_t kept = 0;
    for (size_t i = 0; i < items.size(); ++i) {
        size_t j = 0;
        while (j < kept && !canMergeDetections(items[j], items[i])) ++j;
        if (j < kept) {
            items[j].order = (std::min)(items[j].order, items[i].order);
        } else {
            if (kept != i) items[kept] = std::move(items[i]);
            ++kept;
        }
    }
    items.erase(items.begin() + kept, items.end());
    std::sort(items.begin(), items.end(), [](const auto& a, const auto& b) { return a.order < b.order; });
}

inline cv::Mat cropAndRotate(const cv::Mat& image, const ExtractDetection& target, int suffix,
    cv::Matx23d& toFull) {
    const auto& obj = target.objectResult;
    const auto& b = obj.bbox;
    const double angle = obj.withAngle || b.size() == 5 ? objectAngle(obj) : 0;
    const double padX = (std::min)(32.0, b[2] * 0.1), padY = (std::min)(32.0, b[3] * 0.1);
    if (angle == 0) {
        const auto& box = target.mergeAabb;
        const auto bound = [](double v, int limit) { return std::clamp(v, 0.0, double(limit)); };
        const int x = cvFloor(bound(box.x - padX, image.cols)), y = cvFloor(bound(box.y - padY, image.rows));
        const cv::Rect rect(x, y, cvCeil(bound(box.br().x + padX, image.cols)) - x,
            cvCeil(bound(box.br().y + padY, image.rows)) - y);
        if (rect.width <= 1 || rect.height <= 1) return {};
        cv::Mat roi = image(rect);
        if (suffix <= 0) {
            toFull = {1, 0, double(rect.x), 0, 1, double(rect.y)};
            return roi;
        }
        const double l = rect.x, t = rect.y, r = rect.br().x, bottom = rect.br().y;
        cv::Mat rotated;
        if (suffix == 90) {
            cv::rotate(roi, rotated, cv::ROTATE_90_COUNTERCLOCKWISE);
            toFull = {0, -1, r, 1, 0, t};
        } else if (suffix == 180) {
            cv::rotate(roi, rotated, cv::ROTATE_180);
            toFull = {-1, 0, r, 0, -1, bottom};
        } else {
            cv::rotate(roi, rotated, cv::ROTATE_90_CLOCKWISE);
            toFull = {0, 1, l, -1, 0, bottom};
        }
        return rotated;
    }

    // 后缀指定绝对方向。将补转并入一次采样，回映射使用框边界坐标。
    if (b[2] + 2 * padX > INT_MAX || b[3] + 2 * padY > INT_MAX) return {};
    const int turns = suffix < 0 ? 0 : suffix / 90 - static_cast<int>(std::round(std::fmod(angle, 2 * CV_PI) / (CV_PI / 2)));
    const double theta = angle + turns * (CV_PI / 2);
    int w = static_cast<int>(std::round(b[2] + 2 * padX)), h = static_cast<int>(std::round(b[3] + 2 * padY));
    if (w <= 1 || h <= 1 || w > INT_MAX / h) return {};
    if (turns % 2) std::swap(w, h);
    const double c = std::cos(theta), s = std::sin(theta);
    toFull = {c, -s, b[0] - (c*w - s*h)/2, s, c, b[1] - (s*w + c*h)/2};
    auto pixels = toFull;
    pixels(0,2) += (c - s - 1) / 2;
    pixels(1,2) += (s + c - 1) / 2;
    cv::Mat roi;
    cv::warpAffine(image, roi, pixels, {w, h}, cv::INTER_LINEAR | cv::WARP_INVERSE_MAP);
    return roi;
}

}  // namespace demo2
