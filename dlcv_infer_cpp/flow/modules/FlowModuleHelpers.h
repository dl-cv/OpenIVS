#pragma once

#include "flow/BaseModule.h"
#include "flow/utils/MaskRleUtils.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <string>
#include <vector>

#include "opencv2/imgproc.hpp"

namespace dlcv_infer {
namespace flow {

static constexpr double kPi = 3.14159265358979323846;

inline double GetDoubleProp(const Json& props, const std::string& key, double dv) {
    if (!props.is_object() || !props.contains(key)) return dv;
    try {
        const Json& v = props.at(key);
        if (v.is_number()) return v.get<double>();
        if (v.is_string()) return std::stod(v.get<std::string>());
    } catch (...) {}
    return dv;
}

inline int GetIntProp(const Json& props, const std::string& key, int dv) {
    if (!props.is_object() || !props.contains(key)) return dv;
    try {
        const Json& v = props.at(key);
        if (v.is_number_integer()) return v.get<int>();
        if (v.is_number()) return static_cast<int>(std::llround(v.get<double>()));
        if (v.is_string()) return std::stoi(v.get<std::string>());
    } catch (...) {}
    return dv;
}

inline std::string TrimCopy(const std::string& s) {
    size_t begin = 0;
    while (begin < s.size() && std::isspace(static_cast<unsigned char>(s[begin])) != 0) {
        ++begin;
    }
    size_t end = s.size();
    while (end > begin && std::isspace(static_cast<unsigned char>(s[end - 1])) != 0) {
        --end;
    }
    return s.substr(begin, end - begin);
}

inline std::string ToLowerAsciiCopy(std::string s) {
    std::transform(s.begin(), s.end(), s.begin(), [](unsigned char ch) {
        return static_cast<char>(std::tolower(ch));
    });
    return s;
}

inline std::string SerializeTokenCompact(const Json& token) {
    try {
        if (token.is_null()) return "null";
        return token.dump();
    } catch (...) {
        return "null";
    }
}

inline int SafeIntFromJson(const Json& token, int defaultValue) {
    try {
        if (token.is_number_integer()) return token.get<int>();
        if (token.is_number()) return static_cast<int>(std::llround(token.get<double>()));
        if (token.is_string()) return std::stoi(token.get<std::string>());
    } catch (...) {}
    return defaultValue;
}

inline double SafeDoubleFromJson(const Json& token, double defaultValue) {
    try {
        if (token.is_number()) return token.get<double>();
        if (token.is_string()) return std::stod(token.get<std::string>());
    } catch (...) {}
    return defaultValue;
}

inline bool TryReadDouble(const Json& token, double& outVal) {
    try {
        if (token.is_number()) {
            outVal = token.get<double>();
            return true;
        }
        if (token.is_string()) {
            outVal = std::stod(token.get<std::string>());
            return true;
        }
    } catch (...) {}
    return false;
}

inline bool TryReadOriginalSize(const Json& transform, int& width, int& height) {
    width = 0;
    height = 0;
    if (!transform.is_object()) return false;

    try {
        if (transform.contains("original_size") &&
            transform.at("original_size").is_array() &&
            transform.at("original_size").size() >= 2) {
            width = SafeIntFromJson(transform.at("original_size").at(0), 0);
            height = SafeIntFromJson(transform.at("original_size").at(1), 0);
            return width > 0 && height > 0;
        }
    } catch (...) {}

    try {
        width = transform.contains("original_width") ? SafeIntFromJson(transform.at("original_width"), 0) : 0;
        height = transform.contains("original_height") ? SafeIntFromJson(transform.at("original_height"), 0) : 0;
    } catch (...) {
        width = 0;
        height = 0;
    }
    return width > 0 && height > 0;
}

inline bool TryReadCropBox(const Json& transform, int& x, int& y, int& width, int& height) {
    x = 0;
    y = 0;
    width = 0;
    height = 0;
    if (!transform.is_object() ||
        !transform.contains("crop_box") ||
        !transform.at("crop_box").is_array() ||
        transform.at("crop_box").size() < 4) {
        return false;
    }

    const Json& crop = transform.at("crop_box");
    x = SafeIntFromJson(crop.at(0), 0);
    y = SafeIntFromJson(crop.at(1), 0);
    width = SafeIntFromJson(crop.at(2), 0);
    height = SafeIntFromJson(crop.at(3), 0);
    return width > 0 && height > 0;
}

inline bool TryReadOutputSize(const Json& transform, int& width, int& height) {
    width = 0;
    height = 0;
    if (!transform.is_object() ||
        !transform.contains("output_size") ||
        !transform.at("output_size").is_array() ||
        transform.at("output_size").size() < 2) {
        return false;
    }

    const Json& output = transform.at("output_size");
    width = SafeIntFromJson(output.at(0), 0);
    height = SafeIntFromJson(output.at(1), 0);
    return width > 0 && height > 0;
}

inline bool TryReadAffine(const Json& transform, std::array<double, 6>& affine) {
    affine = {0.0, 0.0, 0.0, 0.0, 0.0, 0.0};
    if (!transform.is_object()) return false;

    if (transform.contains("affine_2x3") &&
        transform.at("affine_2x3").is_array() &&
        transform.at("affine_2x3").size() >= 6) {
        const Json& flat = transform.at("affine_2x3");
        for (size_t i = 0; i < 6; ++i) {
            affine[i] = SafeDoubleFromJson(flat.at(i), 0.0);
        }
        return true;
    }

    if (!transform.contains("affine_matrix") ||
        !transform.at("affine_matrix").is_array() ||
        transform.at("affine_matrix").size() < 2) {
        return false;
    }

    const Json& matrix = transform.at("affine_matrix");
    if (!matrix.at(0).is_array() || !matrix.at(1).is_array() ||
        matrix.at(0).size() < 3 || matrix.at(1).size() < 3) {
        return false;
    }

    affine[0] = SafeDoubleFromJson(matrix.at(0).at(0), 0.0);
    affine[1] = SafeDoubleFromJson(matrix.at(0).at(1), 0.0);
    affine[2] = SafeDoubleFromJson(matrix.at(0).at(2), 0.0);
    affine[3] = SafeDoubleFromJson(matrix.at(1).at(0), 0.0);
    affine[4] = SafeDoubleFromJson(matrix.at(1).at(1), 0.0);
    affine[5] = SafeDoubleFromJson(matrix.at(1).at(2), 0.0);
    return true;
}

inline bool IsIdentityAffine(const std::array<double, 6>& affine) {
    constexpr double eps = 1e-6;
    return std::abs(affine[0] - 1.0) < eps &&
           std::abs(affine[1]) < eps &&
           std::abs(affine[2]) < eps &&
           std::abs(affine[3]) < eps &&
           std::abs(affine[4] - 1.0) < eps &&
           std::abs(affine[5]) < eps;
}

inline bool IsIdentityTransform(const Json& transform) {
    if (!transform.is_object()) return false;

    int originalW = 0, originalH = 0;
    int cropX = 0, cropY = 0, cropW = 0, cropH = 0;
    int outputW = 0, outputH = 0;
    std::array<double, 6> affine = {0.0, 0.0, 0.0, 0.0, 0.0, 0.0};
    const bool hasOriginalSize = TryReadOriginalSize(transform, originalW, originalH);
    const bool hasCrop = TryReadCropBox(transform, cropX, cropY, cropW, cropH);
    const bool hasOutput = TryReadOutputSize(transform, outputW, outputH);
    const bool hasAffine = TryReadAffine(transform, affine);

    if (!hasCrop && !hasAffine) {
        return hasOriginalSize;
    }

    if (hasCrop) {
        if (cropX != 0 || cropY != 0) return false;
        if (hasOutput && (outputW != cropW || outputH != cropH)) return false;
        if (hasOriginalSize && (cropW != originalW || cropH != originalH)) return false;
    } else if (hasOutput && hasOriginalSize && (outputW != originalW || outputH != originalH)) {
        return false;
    }

    if (hasAffine && !IsIdentityAffine(affine)) return false;
    return hasAffine || hasCrop;
}

inline std::string TransformGroupKey(const Json* token) {
    if (token == nullptr || token->is_null()) return "__global__";
    if (IsIdentityTransform(*token)) return "__global__";
    return SerializeTokenCompact(*token);
}

inline cv::Point2f Apply2x3(const std::vector<double>& A, const cv::Point2f& p) {
    const double a = A.size() >= 6 ? A[0] : 1.0;
    const double b = A.size() >= 6 ? A[1] : 0.0;
    const double tx = A.size() >= 6 ? A[2] : 0.0;
    const double c = A.size() >= 6 ? A[3] : 0.0;
    const double d = A.size() >= 6 ? A[4] : 1.0;
    const double ty = A.size() >= 6 ? A[5] : 0.0;
    return cv::Point2f(static_cast<float>(a * p.x + b * p.y + tx),
                       static_cast<float>(c * p.x + d * p.y + ty));
}

inline std::vector<double> Inverse2x3FromTransform(const Json& tObj) {
    if (!tObj.is_object() || !tObj.contains("affine_2x3") || !tObj.at("affine_2x3").is_array()) {
        return {1, 0, 0, 0, 1, 0};
    }
    std::vector<double> a(6, 0.0);
    try {
        for (size_t i = 0; i < 6; i++) a[i] = tObj.at("affine_2x3").at(i).get<double>();
    } catch (...) {
        return {1, 0, 0, 0, 1, 0};
    }
    return TransformationState::Inverse2x3(a);
}

inline cv::Scalar ReadColorBgr(const Json& props, const std::string& key, cv::Scalar dv) {
    if (!props.is_object() || !props.contains(key)) return dv;
    try {
        const Json& v = props.at(key);
        if (v.is_array() && v.size() >= 3) {
            const int b = v.at(0).get<int>();
            const int g = v.at(1).get<int>();
            const int r = v.at(2).get<int>();
            return cv::Scalar(b, g, r);
        }
    } catch (...) {}
    return dv;
}

inline std::vector<cv::Point2f> ReadExtraInfoPolyline(const Json& detection) {
    std::vector<cv::Point2f> points;
    if (!detection.is_object() || !detection.contains("extra_info") ||
        !detection.at("extra_info").is_object() ||
        !detection.at("extra_info").contains("polyline") ||
        !detection.at("extra_info").at("polyline").is_array()) {
        return points;
    }
    for (const auto& point : detection.at("extra_info").at("polyline")) {
        try {
            if (point.is_array() && point.size() >= 2) {
                points.emplace_back(point.at(0).get<float>(), point.at(1).get<float>());
            } else if (point.is_object() && point.contains("x") && point.contains("y")) {
                points.emplace_back(point.at("x").get<float>(), point.at("y").get<float>());
            }
        } catch (...) {}
    }
    return points;
}

inline bool IsFiniteJsonNumberStrict(const Json& token) {
    if (!token.is_number() || token.is_boolean()) return false;
    const double value = token.get<double>();
    return std::isfinite(value);
}

inline double WrapAngleRad(double value) {
    return std::atan2(std::sin(value), std::cos(value));
}

inline bool SnapRotatedMaskInPlace(Json& detection, double oldW, double oldH, double newW, double newH, double deltaRad) {
    if (!detection.is_object() || !detection.contains("mask_rle") || !detection.at("mask_rle").is_object()) {
        return false;
    }
    if (!(oldW > 0.0) || !(oldH > 0.0) || !(newW > 0.0) || !(newH > 0.0) || !std::isfinite(deltaRad)) {
        return false;
    }
    const cv::Mat local = MaskInfoToMat(detection.at("mask_rle"));
    if (local.empty() || local.cols <= 0 || local.rows <= 0) {
        return false;
    }
    const int outW = (std::max)(1, static_cast<int>(std::llround(newW)));
    const int outH = (std::max)(1, static_cast<int>(std::llround(newH)));
    const double sx = oldW / static_cast<double>(local.cols);
    const double sy = oldH / static_cast<double>(local.rows);
    const double ox = static_cast<double>(outW) / newW;
    const double oy = static_cast<double>(outH) / newH;
    const double cd = std::cos(deltaRad);
    const double sd = std::sin(deltaRad);
    cv::Mat transform(2, 3, CV_64FC1);
    transform.at<double>(0, 0) = ox * cd * sx;
    transform.at<double>(0, 1) = ox * sd * sy;
    transform.at<double>(0, 2) = ox * (cd * (0.5 * sx - 0.5 * oldW) + sd * (0.5 * sy - 0.5 * oldH) + 0.5 * newW) - 0.5;
    transform.at<double>(1, 0) = oy * (-sd) * sx;
    transform.at<double>(1, 1) = oy * cd * sy;
    transform.at<double>(1, 2) = oy * (-sd * (0.5 * sx - 0.5 * oldW) + cd * (0.5 * sy - 0.5 * oldH) + 0.5 * newH) - 0.5;
    cv::Mat mapped;
    cv::warpAffine(local, mapped, transform, cv::Size(outW, outH), cv::INTER_NEAREST, cv::BORDER_CONSTANT, cv::Scalar(0));
    detection["mask_rle"] = MatToMaskInfo(mapped);
    return true;
}

inline bool SnapRotatedBboxInPlace(Json& detection, double deltaRad) {
    if (!detection.is_object() || !std::isfinite(deltaRad) || deltaRad == 0.0) return false;
    if (!detection.contains("bbox") || !detection.at("bbox").is_array()) return false;
    auto& bbox = detection.at("bbox");
    const double c = std::cos(std::abs(deltaRad));
    const double s = std::sin(std::abs(deltaRad));

    if (bbox.size() == 5) {
        for (size_t i = 0; i < 5; ++i) {
            if (!IsFiniteJsonNumberStrict(bbox.at(i))) return false;
        }
        const double cx = bbox.at(0).get<double>();
        const double cy = bbox.at(1).get<double>();
        const double w = bbox.at(2).get<double>();
        const double h = bbox.at(3).get<double>();
        const double ang = bbox.at(4).get<double>();
        if (!(w > 0.0) || !(h > 0.0)) return false;
        const double nw = w * c + h * s;
        const double nh = w * s + h * c;
        bbox = Json::array({cx, cy, nw, nh, WrapAngleRad(ang + deltaRad)});
        if (detection.contains("angle") && IsFiniteJsonNumberStrict(detection.at("angle"))) {
            const double extraAng = detection.at("angle").get<double>();
            if (extraAng != -100.0) detection["angle"] = WrapAngleRad(extraAng + deltaRad);
        }
        SnapRotatedMaskInPlace(detection, w, h, nw, nh, deltaRad);
        return true;
    }

    if (bbox.size() == 4 &&
        detection.contains("with_angle") && detection.at("with_angle").is_boolean() &&
        detection.at("with_angle").get<bool>() &&
        detection.contains("angle") && IsFiniteJsonNumberStrict(detection.at("angle"))) {
        const double ang = detection.at("angle").get<double>();
        if (ang == -100.0) return false;
        for (size_t i = 0; i < 4; ++i) {
            if (!IsFiniteJsonNumberStrict(bbox.at(i))) return false;
        }
        const double cx = bbox.at(0).get<double>();
        const double cy = bbox.at(1).get<double>();
        const double w = bbox.at(2).get<double>();
        const double h = bbox.at(3).get<double>();
        if (!(w > 0.0) || !(h > 0.0)) return false;
        const double nw = w * c + h * s;
        const double nh = w * s + h * c;
        bbox = Json::array({cx, cy, nw, nh});
        detection["angle"] = WrapAngleRad(ang + deltaRad);
        SnapRotatedMaskInPlace(detection, w, h, nw, nh, deltaRad);
        return true;
    }

    if (bbox.size() == 4) {
        for (size_t i = 0; i < 4; ++i) {
            if (!IsFiniteJsonNumberStrict(bbox.at(i))) return false;
        }
        const double x = bbox.at(0).get<double>();
        const double y = bbox.at(1).get<double>();
        const double w = bbox.at(2).get<double>();
        const double h = bbox.at(3).get<double>();
        if (!(w > 0.0) || !(h > 0.0)) return false;
        const double cx = x + w * 0.5;
        const double cy = y + h * 0.5;
        const double nw = w * c + h * s;
        const double nh = w * s + h * c;
        const double ang = WrapAngleRad(deltaRad);
        bbox = Json::array({cx, cy, nw, nh, ang});
        if (detection.contains("with_angle")) {
            detection["with_angle"] = true;
        }
        if (detection.contains("angle")) {
            detection["angle"] = ang;
        }
        SnapRotatedMaskInPlace(detection, w, h, nw, nh, deltaRad);
        return true;
    }

    return false;
}

} // namespace flow
} // namespace dlcv_infer
