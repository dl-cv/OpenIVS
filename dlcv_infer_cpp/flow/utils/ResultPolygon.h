#pragma once

#include "flow/FlowTypes.h"
#include <cmath>
#include <stdexcept>

namespace dlcv_infer {
namespace flow {

inline bool HasResultPolygon(const Json& detection) {
    return detection.contains("polygon") && !detection.at("polygon").is_null();
}

inline bool HasResultMask(const Json& detection) {
    return (detection.contains("mask_array") && !detection.at("mask_array").is_null()) ||
           (detection.contains("mask_rle") && !detection.at("mask_rle").is_null());
}

inline std::vector<double> PolygonToOriginalTransform(const Json& transform) {
    std::vector<double> affine{1,0,0,0,1,0};
    if (transform.is_null()) return affine;
    if (!transform.is_object()) throw std::invalid_argument("无效的多边形坐标变换");
    if (transform.contains("affine_matrix") && !transform.at("affine_matrix").is_null()) {
        const auto& rows = transform.at("affine_matrix");
        for (int i = 0; i < 6; ++i) affine[i] = rows.at(i / 3).at(i % 3).get<double>();
        const auto& crop = transform.at("crop_box");
        const double x = crop.at(0).get<double>(), y = crop.at(1).get<double>();
        affine[2] -= affine[0] * x + affine[1] * y;
        affine[5] -= affine[3] * x + affine[4] * y;
    } else if (transform.contains("affine_2x3")) {
        affine = transform.at("affine_2x3").get<std::vector<double>>();
    } else return affine;
    if (affine.size() != 6 || std::any_of(affine.begin(), affine.end(), [](double value) { return !std::isfinite(value); }))
        throw std::invalid_argument("无效的多边形坐标变换");
    const double determinant = affine[0] * affine[4] - affine[1] * affine[3];
    if (!std::isfinite(determinant) || std::abs(determinant) < 1e-12)
        throw std::invalid_argument("无效的多边形坐标变换");
    return TransformationState::Inverse2x3(affine);
}

inline std::vector<cv::Point2d> ReadResultPolygon(const Json& detection) {
    if (!HasResultPolygon(detection)) return {};
    const auto& ring = detection.at("polygon");
    if (!ring.is_array() || ring.size() < 3) throw std::invalid_argument("polygon 至少需要三个点");
    std::vector<cv::Point2d> points;
    points.reserve(ring.size());
    for (const auto& point : ring) {
        if (!point.is_array() || point.size() != 2 || !point[0].is_number() || !point[1].is_number())
            throw std::invalid_argument("polygon 的每个点须包含两个坐标");
        const double x = point[0].get<double>(), y = point[1].get<double>();
        if (!std::isfinite(x) || !std::isfinite(y) || std::abs(x) > 1e9 || std::abs(y) > 1e9)
            throw std::invalid_argument("polygon 坐标须在 -1000000000 至 1000000000 之间");
        points.emplace_back(x, y);
    }
    return points;
}

inline Json MapResultPolygon(const std::vector<cv::Point2d>& points, const std::vector<double>& transform) {
    Json ring = Json::array();
    for (const auto& point : points) {
        ring.push_back({transform[0] * point.x + transform[1] * point.y + transform[2],
                        transform[3] * point.x + transform[4] * point.y + transform[5]});
    }
    return ring;
}

inline bool IsJsonPointPair(const Json& pt) {
    return pt.is_array() && pt.size() >= 2 && pt[0].is_number() && pt[1].is_number();
}

inline Json MapJsonPointArray2x3(const Json& arr, const std::vector<double>& transform) {
    if (!arr.is_array() || transform.size() < 6) return arr;
    Json out = Json::array();
    for (const auto& pt : arr) {
        if (!IsJsonPointPair(pt)) {
            return arr;
        }
        const double x = pt[0].get<double>();
        const double y = pt[1].get<double>();
        if (!std::isfinite(x) || !std::isfinite(y)) return arr;
        out.push_back(Json::array({
            transform[0] * x + transform[1] * y + transform[2],
            transform[3] * x + transform[4] * y + transform[5]
        }));
    }
    return out;
}

inline Json MapPolyJson2x3(const Json& poly, const std::vector<double>& transform) {
    if (!poly.is_array() || poly.empty() || transform.size() < 6) return poly;
    for (const auto& elem : poly) {
        if (IsJsonPointPair(elem)) {
            return MapJsonPointArray2x3(poly, transform);
        }
        if (elem.is_array()) {
            break;
        }
    }
    Json newPoly = Json::array();
    for (const auto& ring : poly) {
        newPoly.push_back(MapJsonPointArray2x3(ring, transform));
    }
    return newPoly;
}

inline void TransformDetPolygonsAndPolyline(Json& det, const std::vector<double>& transform) {
    if (!det.is_object() || transform.size() < 6) return;
    if (det.contains("polygon") && det.at("polygon").is_array()) {
        det["polygon"] = MapJsonPointArray2x3(det.at("polygon"), transform);
    }
    if (det.contains("poly") && det.at("poly").is_array()) {
        det["poly"] = MapPolyJson2x3(det.at("poly"), transform);
    }
    if (det.contains("extra_info") && det.at("extra_info").is_object()) {
        Json& ei = det.at("extra_info");
        if (ei.contains("polyline") && ei.at("polyline").is_array()) {
            ei["polyline"] = MapJsonPointArray2x3(ei.at("polyline"), transform);
        }
    }
}

} // namespace flow
} // namespace dlcv_infer
