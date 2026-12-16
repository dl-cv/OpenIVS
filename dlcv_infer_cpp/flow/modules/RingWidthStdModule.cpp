#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/FlowModuleHelpers.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

#include "opencv2/core.hpp"
#include "opencv2/imgproc.hpp"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {
namespace {

constexpr double kTwoPi = 2.0 * 3.141592653589793238462643383279502884;

bool TryParseStrictDouble(const Json& tok, double& outVal) {
    outVal = 0.0;
    if (tok.is_null() || tok.is_boolean()) return false;
    try {
        if (tok.is_number()) {
            outVal = tok.get<double>();
            return std::isfinite(outVal);
        }
        if (tok.is_string()) {
            const std::string s = TrimCopy(tok.get<std::string>());
            if (s.empty()) return false;
            size_t idx = 0;
            const double v = std::stod(s, &idx);
            if (idx != s.size()) return false;
            outVal = v;
            return std::isfinite(outVal);
        }
    } catch (...) {}
    return false;
}

bool TryParseStrictInt(const Json& tok, int& outVal) {
    outVal = 0;
    if (tok.is_null() || tok.is_boolean()) return false;
    try {
        if (tok.is_number_integer()) {
            const long long lv = tok.get<long long>();
            if (lv < std::numeric_limits<int>::min() || lv > std::numeric_limits<int>::max()) return false;
            outVal = static_cast<int>(lv);
            return true;
        }
        if (tok.is_number_unsigned()) {
            const unsigned long long uv = tok.get<unsigned long long>();
            if (uv > static_cast<unsigned long long>(std::numeric_limits<int>::max())) return false;
            outVal = static_cast<int>(uv);
            return true;
        }
        if (tok.is_number_float()) {
            const double dv = tok.get<double>();
            if (!std::isfinite(dv)) return false;
            outVal = static_cast<int>(dv);
            return true;
        }
        if (tok.is_string()) {
            const std::string s = TrimCopy(tok.get<std::string>());
            if (s.empty()) return false;
            size_t idx = 0;
            const long long lv = std::stoll(s, &idx, 10);
            if (idx != s.size() || lv < std::numeric_limits<int>::min() || lv > std::numeric_limits<int>::max())
                return false;
            outVal = static_cast<int>(lv);
            return true;
        }
    } catch (...) {}
    return false;
}

int ParseNumRays(const Json& props, int defaultVal = 36) {
    if (!props.is_object() || !props.contains("num_rays")) return defaultVal;
    const Json& raw = props.at("num_rays");
    if (raw.is_null() || raw.is_boolean()) return defaultVal;
    double dv = 0.0;
    if (!TryParseStrictDouble(raw, dv)) return defaultVal;
    const int val = static_cast<int>(std::nearbyint(dv));
    return std::max(4, std::min(720, val));
}

std::string ParseCategoryName(const Json& props) {
    if (!props.is_object() || !props.contains("category_name")) return std::string();
    const Json& raw = props.at("category_name");
    if (raw.is_null()) return std::string();
    if (raw.is_string()) return TrimCopy(raw.get<std::string>());
    return TrimCopy(raw.dump());
}

bool ParseBoolProp(const Json& props, const std::string& key, bool defaultVal = true) {
    if (!props.is_object() || !props.contains(key)) return defaultVal;
    const Json& raw = props.at(key);
    if (raw.is_null()) return defaultVal;
    if (raw.is_boolean()) return raw.get<bool>();
    if (raw.is_number()) {
        const double dv = raw.get<double>();
        if (!std::isnan(dv)) return dv != 0.0;
        return defaultVal;
    }
    if (raw.is_string()) {
        const std::string lowered = ToLowerAsciiCopy(TrimCopy(raw.get<std::string>()));
        if (lowered == "true" || lowered == "1" || lowered == "yes" || lowered == "on") return true;
        if (lowered == "false" || lowered == "0" || lowered == "no" || lowered == "off") return false;
    }
    return defaultVal;
}

bool TryParseStdThreshold(const Json& props, double& outThreshold) {
    outThreshold = 0.0;
    if (!props.is_object() || !props.contains("std_threshold")) return false;
    const Json& raw = props.at("std_threshold");
    if (raw.is_null()) return false;
    if (raw.is_boolean()) {
        throw std::invalid_argument("std_threshold 必须为非负有限数值或留空");
    }
    if (raw.is_string()) {
        const std::string s = TrimCopy(raw.get<std::string>());
        if (s.empty()) return false;
        if (s.find(',') != std::string::npos) {
            throw std::invalid_argument("std_threshold 必须为非负有限数值或留空");
        }
        double dv = 0.0;
        if (!TryParseStrictDouble(Json(s), dv) || !std::isfinite(dv) || dv < 0.0) {
            throw std::invalid_argument("std_threshold 必须为非负有限数值或留空");
        }
        outThreshold = dv;
        return true;
    }
    if (raw.is_number()) {
        const double dv = raw.get<double>();
        if (!std::isfinite(dv) || dv < 0.0) {
            throw std::invalid_argument("std_threshold 必须为非负有限数值或留空");
        }
        outThreshold = dv;
        return true;
    }
    throw std::invalid_argument("std_threshold 必须为非负有限数值或留空");
}

std::string FormatScaled4(long long scaled) {
    const long long intPart = scaled / 10000LL;
    const long long fracPart = scaled % 10000LL;
    if (fracPart == 0LL) {
        return std::to_string(intPart);
    }
    char buf[8] = {0};
    std::snprintf(buf, sizeof(buf), "%04lld", fracPart);
    std::string fracStr(buf);
    while (!fracStr.empty() && fracStr.back() == '0') {
        fracStr.pop_back();
    }
    return std::to_string(intPart) + "." + fracStr;
}

std::pair<std::string, std::string> FormatStdThresholdPair(double stdVal, double thrVal) {
    if (!std::isfinite(stdVal) || !std::isfinite(thrVal)) {
        return {"NaN", "NaN"};
    }
    const double stdPos = std::max(0.0, stdVal);
    const double thrPos = std::max(0.0, thrVal);
    if (stdPos >= 1e12 || thrPos >= 1e12) {
        auto fmtLarge = [](double v) -> std::string {
            char buf[64] = {0};
            std::snprintf(buf, sizeof(buf), "%.4f", v);
            std::string s(buf);
            while (!s.empty() && s.back() == '0') s.pop_back();
            if (!s.empty() && s.back() == '.') s.pop_back();
            return s.empty() ? std::string("0") : s;
        };
        return {fmtLarge(stdPos), fmtLarge(thrPos)};
    }
    long long scaledStd = static_cast<long long>(std::floor(stdPos * 10000.0 + 0.5));
    long long scaledThr = static_cast<long long>(std::floor(thrPos * 10000.0 + 0.5));
    if (stdPos > thrPos && scaledStd <= scaledThr) {
        scaledStd = scaledThr + 1LL;
    }
    return {FormatScaled4(scaledStd), FormatScaled4(scaledThr)};
}

Json BuildStickyJudgmentMeta(const FlowItem& item, bool moduleOk, const std::string& newReason = std::string()) {
    const bool hasExistingOk = item.Meta.is_object() && item.Meta.contains("ok") && item.Meta.at("ok").is_boolean();
    const bool existingOk = hasExistingOk && item.Meta.at("ok").get<bool>();

    std::vector<std::string> reasons;
    auto toTrimmedText = [](const Json& tok) -> std::string {
        if (tok.is_string()) return TrimCopy(tok.get<std::string>());
        return TrimCopy(tok.dump());
    };
    if (item.Meta.is_object() && item.Meta.contains("reason") && !item.Meta.at("reason").is_null()) {
        const Json& rTok = item.Meta.at("reason");
        if (rTok.is_array()) {
            for (const auto& elem : rTok) {
                if (elem.is_null()) continue;
                const std::string text = toTrimmedText(elem);
                if (!text.empty() && std::find(reasons.begin(), reasons.end(), text) == reasons.end()) {
                    reasons.push_back(text);
                }
            }
        } else {
            const std::string text = toTrimmedText(rTok);
            if (!text.empty()) {
                reasons.push_back(text);
            }
        }
    }

    const bool entryOk = hasExistingOk ? (existingOk && moduleOk) : moduleOk;
    if (!moduleOk && !newReason.empty() && std::find(reasons.begin(), reasons.end(), newReason) == reasons.end()) {
        reasons.push_back(newReason);
    }

    Json meta = Json::object();
    meta["ok"] = entryOk;
    if (reasons.empty()) {
        meta["reason"] = nullptr;
    } else {
        Json rArr = Json::array();
        for (const auto& r : reasons) {
            rArr.push_back(r);
        }
        meta["reason"] = std::move(rArr);
    }
    return meta;
}

std::array<double, 9> BuildC2OFromAffine2x3(const std::vector<double>& a23) {
    if (a23.size() < 6) {
        return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
    }
    for (size_t i = 0; i < 6; ++i) {
        if (!std::isfinite(a23[i])) {
            return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
        }
    }
    const double det = a23[0] * a23[4] - a23[1] * a23[3];
    if (!std::isfinite(det) || std::abs(det) <= 1e-12) {
        return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
    }
    const std::vector<double> inv = TransformationState::Inverse2x3(a23);
    if (inv.size() < 6) {
        return {1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
    }
    return {inv[0], inv[1], inv[2], inv[3], inv[4], inv[5], 0.0, 0.0, 1.0};
}

bool TryParseTransformObject(
    const Json& tf,
    std::array<double, 9>& c2o,
    bool& hasLocalSize,
    int& localW,
    int& localH,
    bool& hasOrigSize,
    int& origW,
    int& origH) {
    c2o = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
    hasLocalSize = false;
    localW = 0;
    localH = 0;
    hasOrigSize = false;
    origW = 0;
    origH = 0;

    if (!tf.is_object()) return false;

    int ow = 0, oh = 0;
    if (TryReadOriginalSize(tf, ow, oh) && ow > 0 && oh > 0) {
        hasOrigSize = true;
        origW = ow;
        origH = oh;
    }

    int cropX = 0, cropY = 0, cropW = 0, cropH = 0;
    const bool hasCrop = TryReadCropBox(tf, cropX, cropY, cropW, cropH);

    int lw = 0, lh = 0;
    if (TryReadOutputSize(tf, lw, lh) && lw > 0 && lh > 0) {
        hasLocalSize = true;
        localW = lw;
        localH = lh;
    } else if (hasCrop) {
        hasLocalSize = true;
        localW = cropW;
        localH = cropH;
    } else if (hasOrigSize) {
        hasLocalSize = true;
        localW = origW;
        localH = origH;
    }

    if (tf.contains("affine_2x3") && tf.at("affine_2x3").is_array() && tf.at("affine_2x3").size() >= 6) {
        std::vector<double> a23(6, 0.0);
        for (size_t i = 0; i < 6; ++i) {
            if (!TryParseStrictDouble(tf.at("affine_2x3").at(i), a23[i])) return false;
        }
        c2o = BuildC2OFromAffine2x3(a23);
        return true;
    }

    if (tf.contains("affine_matrix") && tf.at("affine_matrix").is_array() && tf.at("affine_matrix").size() >= 2 &&
        tf.at("affine_matrix").at(0).is_array() && tf.at("affine_matrix").at(0).size() >= 3 &&
        tf.at("affine_matrix").at(1).is_array() && tf.at("affine_matrix").at(1).size() >= 3) {
        double m00 = 0.0, m01 = 0.0, m02 = 0.0, m10 = 0.0, m11 = 0.0, m12 = 0.0;
        const auto& r0 = tf.at("affine_matrix").at(0);
        const auto& r1 = tf.at("affine_matrix").at(1);
        if (!TryParseStrictDouble(r0.at(0), m00) || !TryParseStrictDouble(r0.at(1), m01) || !TryParseStrictDouble(r0.at(2), m02) ||
            !TryParseStrictDouble(r1.at(0), m10) || !TryParseStrictDouble(r1.at(1), m11) || !TryParseStrictDouble(r1.at(2), m12)) {
            return false;
        }
        const double cx0 = hasCrop ? static_cast<double>(cropX) : 0.0;
        const double cy0 = hasCrop ? static_cast<double>(cropY) : 0.0;
        const double o2c02 = m02 - m00 * cx0 - m01 * cy0;
        const double o2c12 = m12 - m10 * cx0 - m11 * cy0;
        c2o = BuildC2OFromAffine2x3({m00, m01, o2c02, m10, m11, o2c12});
        return true;
    }

    if (hasCrop) {
        c2o = {1.0, 0.0, static_cast<double>(cropX), 0.0, 1.0, static_cast<double>(cropY), 0.0, 0.0, 1.0};
        return true;
    }

    return hasOrigSize || hasLocalSize;
}

void ResolveGeometryContext(
    const FlowItem& item,
    std::array<double, 9>& c2o,
    bool& hasLocalSize,
    int& localW,
    int& localH,
    bool& hasOrigSize,
    int& origW,
    int& origH) {
    c2o = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0};
    hasLocalSize = false;
    localW = 0;
    localH = 0;
    hasOrigSize = false;
    origW = 0;
    origH = 0;

    const Json* tfPtr = nullptr;
    if (item.Transform.is_object()) {
        tfPtr = &item.Transform;
    } else if (item.Meta.is_object() && item.Meta.contains("transform") && item.Meta.at("transform").is_object()) {
        tfPtr = &item.Meta.at("transform");
    }

    bool parsedTf = false;
    if (tfPtr != nullptr) {
        parsedTf = TryParseTransformObject(*tfPtr, c2o, hasLocalSize, localW, localH, hasOrigSize, origW, origH);
    }

    if (!parsedTf && item.HasImage) {
        const TransformationState& st = item.Image.TransformState;
        if (st.OriginalWidth > 0 && st.OriginalHeight > 0) {
            hasOrigSize = true;
            origW = st.OriginalWidth;
            origH = st.OriginalHeight;
        }
        if (st.OutputSize.size() >= 2 && st.OutputSize[0] > 0 && st.OutputSize[1] > 0) {
            hasLocalSize = true;
            localW = st.OutputSize[0];
            localH = st.OutputSize[1];
        } else if (hasOrigSize) {
            hasLocalSize = true;
            localW = origW;
            localH = origH;
        }
        c2o = BuildC2OFromAffine2x3(st.AffineMatrix2x3);
    }

    if (item.HasImage) {
        if (!hasLocalSize && !item.Image.ImageObject.empty() && item.Image.ImageObject.cols > 0 && item.Image.ImageObject.rows > 0) {
            hasLocalSize = true;
            localW = item.Image.ImageObject.cols;
            localH = item.Image.ImageObject.rows;
        }
        if (!hasOrigSize && !item.Image.OriginalImage.empty() && item.Image.OriginalImage.cols > 0 && item.Image.OriginalImage.rows > 0) {
            hasOrigSize = true;
            origW = item.Image.OriginalImage.cols;
            origH = item.Image.OriginalImage.rows;
        }
    }
}

bool TryInvert3x3(const std::array<double, 9>& m, std::array<double, 9>& inv) {
    for (double v : m) {
        if (!std::isfinite(v)) return false;
    }
    const double a = m[0], b = m[1], c = m[2];
    const double d = m[3], e = m[4], f = m[5];
    const double g = m[6], h = m[7], k = m[8];

    const double A = e * k - f * h;
    const double B = -(d * k - f * g);
    const double C = d * h - e * g;
    const double D = -(b * k - c * h);
    const double E = a * k - c * g;
    const double F = -(a * h - b * g);
    const double G = b * f - c * e;
    const double H = -(a * f - c * d);
    const double K = a * e - b * d;

    const double det = a * A + b * B + c * C;
    if (!std::isfinite(det) || std::abs(det) <= 1e-12) return false;
    const double invDet = 1.0 / det;
    inv = {
        A * invDet, D * invDet, G * invDet,
        B * invDet, E * invDet, H * invDet,
        C * invDet, F * invDet, K * invDet
    };
    return true;
}

cv::Point2d TransformPoint2D(const std::array<double, 9>& m, double x, double y) {
    const double ox = m[0] * x + m[1] * y + m[2];
    const double oy = m[3] * x + m[4] * y + m[5];
    const double ow = m[6] * x + m[7] * y + m[8];
    const double denom = std::abs(ow) > 1e-12 ? ow : 1e-12;
    return cv::Point2d(ox / denom, oy / denom);
}

void RotatedBoxAabb(double cx, double cy, double wv, double hv, double angleRad,
    double& minX, double& minY, double& maxX, double& maxY) {
    cv::RotatedRect rr(
        cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)),
        cv::Size2f(static_cast<float>(wv), static_cast<float>(hv)),
        static_cast<float>(angleRad * 180.0 / kPi));
    cv::Point2f pts[4];
    rr.points(pts);
    minX = pts[0].x;
    minY = pts[0].y;
    maxX = pts[0].x;
    maxY = pts[0].y;
    for (int i = 1; i < 4; ++i) {
        minX = std::min(minX, static_cast<double>(pts[i].x));
        minY = std::min(minY, static_cast<double>(pts[i].y));
        maxX = std::max(maxX, static_cast<double>(pts[i].x));
        maxY = std::max(maxY, static_cast<double>(pts[i].y));
    }
}

bool TryParseLocalAabb(const Json& det, double& x1, double& y1, double& x2, double& y2) {
    x1 = y1 = x2 = y2 = 0.0;
    const Json* bboxPtr = nullptr;
    if (det.contains("bbox") && !det.at("bbox").is_null()) {
        bboxPtr = &det.at("bbox");
    } else if (det.contains("rbox") && !det.at("rbox").is_null()) {
        bboxPtr = &det.at("rbox");
    }
    if (bboxPtr == nullptr) return false;
    const Json& bbox = *bboxPtr;

    if (bbox.is_object()) {
        if (bbox.contains("x1") && bbox.contains("y1") && bbox.contains("x2") && bbox.contains("y2")) {
            double bx1 = 0, by1 = 0, bx2 = 0, by2 = 0;
            if (TryParseStrictDouble(bbox.at("x1"), bx1) &&
                TryParseStrictDouble(bbox.at("y1"), by1) &&
                TryParseStrictDouble(bbox.at("x2"), bx2) &&
                TryParseStrictDouble(bbox.at("y2"), by2) &&
                bx2 > bx1 && by2 > by1) {
                x1 = bx1; y1 = by1; x2 = bx2; y2 = by2;
                return true;
            }
            return false;
        }
        if (bbox.contains("x") && bbox.contains("y") && bbox.contains("w") && bbox.contains("h")) {
            double bx = 0, by = 0, bw = 0, bh = 0;
            if (TryParseStrictDouble(bbox.at("x"), bx) &&
                TryParseStrictDouble(bbox.at("y"), by) &&
                TryParseStrictDouble(bbox.at("w"), bw) &&
                TryParseStrictDouble(bbox.at("h"), bh) &&
                bw > 0.0 && bh > 0.0) {
                x1 = bx; y1 = by; x2 = bx + bw; y2 = by + bh;
                return true;
            }
            return false;
        }
        if (bbox.contains("cx") && bbox.contains("cy") && bbox.contains("w") && bbox.contains("h")) {
            double cx = 0, cy = 0, wv = 0, hv = 0;
            if (TryParseStrictDouble(bbox.at("cx"), cx) &&
                TryParseStrictDouble(bbox.at("cy"), cy) &&
                TryParseStrictDouble(bbox.at("w"), wv) &&
                TryParseStrictDouble(bbox.at("h"), hv) &&
                wv > 0.0 && hv > 0.0) {
                double ang = 0.0;
                if (bbox.contains("angle") && !bbox.at("angle").is_null()) {
                    if (!TryParseStrictDouble(bbox.at("angle"), ang)) return false;
                } else if (bbox.contains("theta") && !bbox.at("theta").is_null()) {
                    if (!TryParseStrictDouble(bbox.at("theta"), ang)) return false;
                }
                RotatedBoxAabb(cx, cy, wv, hv, ang, x1, y1, x2, y2);
                return true;
            }
            return false;
        }
        return false;
    }

    if (bbox.is_array()) {
        if (bbox.size() == 4) {
            double v0 = 0, v1 = 0, v2 = 0, v3 = 0;
            if (!TryParseStrictDouble(bbox.at(0), v0) ||
                !TryParseStrictDouble(bbox.at(1), v1) ||
                !TryParseStrictDouble(bbox.at(2), v2) ||
                !TryParseStrictDouble(bbox.at(3), v3)) {
                return false;
            }
            const bool withAngle = det.contains("with_angle") && det.at("with_angle").is_boolean() && det.at("with_angle").get<bool>();
            double ang = -100.0;
            if (withAngle && det.contains("angle") && TryParseStrictDouble(det.at("angle"), ang) &&
                ang > -99.0 && v2 > 0.0 && v3 > 0.0) {
                RotatedBoxAabb(v0, v1, v2, v3, ang, x1, y1, x2, y2);
                return true;
            }
            // OpenIVS Flow 内部 4 元素普通框语义为 [x, y, w, h]
            if (v2 > 0.0 && v3 > 0.0) {
                x1 = v0;
                y1 = v1;
                x2 = v0 + v2;
                y2 = v1 + v3;
                return true;
            }
            return false;
        }
        if (bbox.size() >= 5) {
            double cx = 0, cy = 0, wv = 0, hv = 0, ang = 0;
            if (TryParseStrictDouble(bbox.at(0), cx) &&
                TryParseStrictDouble(bbox.at(1), cy) &&
                TryParseStrictDouble(bbox.at(2), wv) &&
                TryParseStrictDouble(bbox.at(3), hv) &&
                TryParseStrictDouble(bbox.at(4), ang) &&
                wv > 0.0 && hv > 0.0) {
                RotatedBoxAabb(cx, cy, wv, hv, ang, x1, y1, x2, y2);
                return true;
            }
            return false;
        }
    }
    return false;
}

bool TryDecodeMaskArray(const Json& maskArr, std::vector<uint8_t>& rawBin, int& mw, int& mh) {
    rawBin.clear();
    mw = 0;
    mh = 0;
    if (!maskArr.is_array() || maskArr.empty()) return false;
    if (maskArr.size() > static_cast<size_t>(std::numeric_limits<int>::max())) return false;
    mh = static_cast<int>(maskArr.size());
    if (!maskArr.at(0).is_array() || maskArr.at(0).empty()) return false;
    if (maskArr.at(0).size() > static_cast<size_t>(std::numeric_limits<int>::max())) return false;
    mw = static_cast<int>(maskArr.at(0).size());
    if (static_cast<long long>(mh) * mw > std::numeric_limits<int>::max()) return false;

    rawBin.assign(static_cast<size_t>(mh) * static_cast<size_t>(mw), 0);
    for (int y = 0; y < mh; ++y) {
        const Json& row = maskArr.at(static_cast<size_t>(y));
        if (!row.is_array() || static_cast<int>(row.size()) != mw) return false;
        const size_t rowBase = static_cast<size_t>(y) * static_cast<size_t>(mw);
        for (int x = 0; x < mw; ++x) {
            const Json& cell = row.at(static_cast<size_t>(x));
            if (cell.is_boolean()) {
                rawBin[rowBase + static_cast<size_t>(x)] = cell.get<bool>() ? 1 : 0;
            } else {
                double dv = 0.0;
                if (!TryParseStrictDouble(cell, dv)) return false;
                rawBin[rowBase + static_cast<size_t>(x)] = dv > 127.0 ? 1 : 0;
            }
        }
    }
    return true;
}

bool TryDecodeRleToBinary(const Json& rle, std::vector<uint8_t>& rawBin, int& mw, int& mh) {
    rawBin.clear();
    mw = 0;
    mh = 0;
    if (!rle.is_object() || !rle.contains("runs") || !rle.at("runs").is_array()) return false;
    if (!rle.contains("width") || !rle.contains("height")) return false;
    if (!TryParseStrictInt(rle.at("width"), mw) || !TryParseStrictInt(rle.at("height"), mh)) return false;
    if (mw <= 0 || mh <= 0 || static_cast<long long>(mw) * mh > std::numeric_limits<int>::max()) return false;

    const int total = mw * mh;
    rawBin.assign(static_cast<size_t>(total), 0);
    int idx = 0;
    int val = 0;
    for (const auto& runTok : rle.at("runs")) {
        if (idx >= total) break;
        int count = 0;
        if (!TryParseStrictInt(runTok, count)) return false;
        if (count <= 0) {
            val ^= 1;
            continue;
        }
        const int writeCount = std::min(count, total - idx);
        if (val == 1 && writeCount > 0) {
            std::memset(rawBin.data() + idx, 1, static_cast<size_t>(writeCount));
        }
        idx += writeCount;
        val ^= 1;
    }
    return true;
}

bool HasAnyNonZero(const std::vector<uint8_t>& buf) {
    for (uint8_t v : buf) {
        if (v != 0) return true;
    }
    return false;
}

std::vector<std::vector<cv::Point2d>> NormalizePolygonRings(const Json& det) {
    auto parseSingleRing = [](const Json& obj, std::vector<cv::Point2d>& outRing) -> bool {
        outRing.clear();
        if (!obj.is_array() || obj.size() < 3) return false;
        outRing.reserve(obj.size());
        for (const auto& pt : obj) {
            double px = 0.0, py = 0.0;
            if (pt.is_array() && pt.size() >= 2) {
                if (!TryParseStrictDouble(pt.at(0), px) || !TryParseStrictDouble(pt.at(1), py)) return false;
            } else if (pt.is_object() && pt.contains("x") && pt.contains("y")) {
                if (!TryParseStrictDouble(pt.at("x"), px) || !TryParseStrictDouble(pt.at("y"), py)) return false;
            } else {
                return false;
            }
            outRing.emplace_back(px, py);
        }
        return outRing.size() >= 3;
    };

    for (const char* key : {"polygon", "poly"}) {
        if (!det.contains(key) || !det.at(key).is_array() || det.at(key).empty()) continue;
        const Json& raw = det.at(key);
        std::vector<cv::Point2d> single;
        if (parseSingleRing(raw, single)) {
            return {std::move(single)};
        }
        std::vector<std::vector<cv::Point2d>> rings;
        for (const auto& sub : raw) {
            std::vector<cv::Point2d> parsed;
            if (parseSingleRing(sub, parsed)) {
                rings.push_back(std::move(parsed));
            }
        }
        if (!rings.empty()) return rings;
    }
    return {};
}

bool TryExtractOriginalBinaryMask(
    const Json& det,
    const std::array<double, 9>& c2o,
    bool hasLocalSize,
    int localW,
    int localH,
    bool hasOrigSize,
    int origW,
    int origH,
    std::vector<uint8_t>& outMask,
    int& outW,
    int& outH,
    int& outGx1,
    int& outGy1) {
    outMask.clear();
    outW = 0;
    outH = 0;
    outGx1 = 0;
    outGy1 = 0;

    std::vector<uint8_t> rawBin;
    int mw = 0, mh = 0;
    bool hasRawBin = false;
    if (det.contains("mask_array") && !det.at("mask_array").is_null()) {
        hasRawBin = TryDecodeMaskArray(det.at("mask_array"), rawBin, mw, mh);
    }
    if (!hasRawBin && det.contains("mask_rle") && det.at("mask_rle").is_object()) {
        hasRawBin = TryDecodeRleToBinary(det.at("mask_rle"), rawBin, mw, mh);
    }

    const int effOrigW = (hasOrigSize && origW > 0 && origH > 0) ? origW : 0;
    const int effOrigH = (hasOrigSize && origW > 0 && origH > 0) ? origH : 0;

    if (hasRawBin) {
        if (mh <= 0 || mw <= 0 || !HasAnyNonZero(rawBin)) return false;

        int ix1 = 0, iy1 = 0, ix2 = mw, iy2 = mh;
        if (hasLocalSize && localW > 0 && localH > 0 && mw == localW && mh == localH) {
            ix1 = 0; iy1 = 0; ix2 = mw; iy2 = mh;
        } else {
            double ax1 = 0, ay1 = 0, ax2 = 0, ay2 = 0;
            if (TryParseLocalAabb(det, ax1, ay1, ax2, ay2)) {
                ix1 = static_cast<int>(std::floor(ax1));
                iy1 = static_cast<int>(std::floor(ay1));
                ix2 = static_cast<int>(std::ceil(ax2));
                iy2 = static_cast<int>(std::ceil(ay2));
            }
        }

        const int tgtW = ix2 - ix1;
        const int tgtH = iy2 - iy1;
        if (tgtW <= 0 || tgtH <= 0 || static_cast<long long>(tgtW) * tgtH > std::numeric_limits<int>::max())
            return false;

        std::vector<uint8_t> mBin;
        int curW = mw, curH = mh;
        if (mh == tgtH && mw == tgtW) {
            mBin = std::move(rawBin);
        } else {
            std::vector<int> tyMap(static_cast<size_t>(tgtH), 0);
            for (int ty = 0; ty < tgtH; ++ty) {
                const int sy = static_cast<int>(std::floor((static_cast<double>(ty) + 0.5) * mh / tgtH));
                tyMap[static_cast<size_t>(ty)] = std::min(mh - 1, std::max(0, sy));
            }
            std::vector<int> txMap(static_cast<size_t>(tgtW), 0);
            for (int tx = 0; tx < tgtW; ++tx) {
                const int sx = static_cast<int>(std::floor((static_cast<double>(tx) + 0.5) * mw / tgtW));
                txMap[static_cast<size_t>(tx)] = std::min(mw - 1, std::max(0, sx));
            }
            mBin.assign(static_cast<size_t>(tgtH) * static_cast<size_t>(tgtW), 0);
            for (int ty = 0; ty < tgtH; ++ty) {
                const size_t srcRow = static_cast<size_t>(tyMap[static_cast<size_t>(ty)]) * static_cast<size_t>(mw);
                const size_t dstRow = static_cast<size_t>(ty) * static_cast<size_t>(tgtW);
                for (int tx = 0; tx < tgtW; ++tx) {
                    mBin[dstRow + static_cast<size_t>(tx)] = rawBin[srcRow + static_cast<size_t>(txMap[static_cast<size_t>(tx)])];
                }
            }
            curW = tgtW;
            curH = tgtH;
        }

        int left = ix1;
        int top = iy1;
        if (hasLocalSize && localW > 0 && localH > 0) {
            const int cLeft = std::max(0, ix1);
            const int cTop = std::max(0, iy1);
            const int cRight = std::min(localW, ix2);
            const int cBottom = std::min(localH, iy2);
            if (cLeft >= cRight || cTop >= cBottom) return false;
            if (cLeft != ix1 || cTop != iy1 || cRight != ix2 || cBottom != iy2) {
                const int nw = cRight - cLeft;
                const int nh = cBottom - cTop;
                std::vector<uint8_t> sliced(static_cast<size_t>(nh) * static_cast<size_t>(nw), 0);
                const int offX = cLeft - ix1;
                const int offY = cTop - iy1;
                for (int y = 0; y < nh; ++y) {
                    std::memcpy(
                        sliced.data() + static_cast<size_t>(y) * nw,
                        mBin.data() + static_cast<size_t>(offY + y) * curW + offX,
                        static_cast<size_t>(nw));
                }
                mBin = std::move(sliced);
                curW = nw;
                curH = nh;
                left = cLeft;
                top = cTop;
            }
        }

        if (curH <= 0 || curW <= 0 || !HasAnyNonZero(mBin)) return false;

        const double dxRaw = c2o[2];
        const double dyRaw = c2o[5];
        const double dxRound = std::nearbyint(dxRaw);
        const double dyRound = std::nearbyint(dyRaw);
        const bool isIntShift =
            std::abs(c2o[0] - 1.0) <= 1e-6 &&
            std::abs(c2o[1]) <= 1e-6 &&
            std::abs(c2o[3]) <= 1e-6 &&
            std::abs(c2o[4] - 1.0) <= 1e-6 &&
            std::abs(c2o[6]) <= 1e-6 &&
            std::abs(c2o[7]) <= 1e-6 &&
            std::abs(c2o[8] - 1.0) <= 1e-6 &&
            std::abs(dxRaw - dxRound) <= 1e-6 &&
            std::abs(dyRaw - dyRound) <= 1e-6;

        std::vector<uint8_t> oriMask;
        int gx1 = 0, gy1 = 0, finalW = 0, finalH = 0;
        if (isIntShift) {
            const int dx = static_cast<int>(dxRound);
            const int dy = static_cast<int>(dyRound);
            const int rawGx1 = left + dx;
            const int rawGy1 = top + dy;
            const int rawGx2 = rawGx1 + curW;
            const int rawGy2 = rawGy1 + curH;
            if (effOrigW > 0 && effOrigH > 0) {
                gx1 = std::max(0, rawGx1);
                gy1 = std::max(0, rawGy1);
                const int gx2 = std::min(effOrigW, rawGx2);
                const int gy2 = std::min(effOrigH, rawGy2);
                if (gx1 >= gx2 || gy1 >= gy2) return false;
                finalW = gx2 - gx1;
                finalH = gy2 - gy1;
                if (finalW == curW && finalH == curH) {
                    oriMask = std::move(mBin);
                } else {
                    oriMask.assign(static_cast<size_t>(finalH) * static_cast<size_t>(finalW), 0);
                    const int offX = gx1 - rawGx1;
                    const int offY = gy1 - rawGy1;
                    for (int y = 0; y < finalH; ++y) {
                        std::memcpy(
                            oriMask.data() + static_cast<size_t>(y) * finalW,
                            mBin.data() + static_cast<size_t>(offY + y) * curW + offX,
                            static_cast<size_t>(finalW));
                    }
                }
            } else {
                gx1 = rawGx1;
                gy1 = rawGy1;
                finalW = curW;
                finalH = curH;
                oriMask = std::move(mBin);
            }
        } else {
            const cv::Point2d c0 = TransformPoint2D(c2o, left, top);
            const cv::Point2d c1 = TransformPoint2D(c2o, left + curW, top);
            const cv::Point2d c2 = TransformPoint2D(c2o, left + curW, top + curH);
            const cv::Point2d c3 = TransformPoint2D(c2o, left, top + curH);
            const double minCx = std::min(std::min(c0.x, c1.x), std::min(c2.x, c3.x));
            const double minCy = std::min(std::min(c0.y, c1.y), std::min(c2.y, c3.y));
            const double maxCx = std::max(std::max(c0.x, c1.x), std::max(c2.x, c3.x));
            const double maxCy = std::max(std::max(c0.y, c1.y), std::max(c2.y, c3.y));
            if (!std::isfinite(minCx) || !std::isfinite(minCy) || !std::isfinite(maxCx) || !std::isfinite(maxCy))
                return false;

            gx1 = static_cast<int>(std::floor(minCx));
            gy1 = static_cast<int>(std::floor(minCy));
            int gx2 = static_cast<int>(std::ceil(maxCx));
            int gy2 = static_cast<int>(std::ceil(maxCy));
            if (effOrigW > 0 && effOrigH > 0) {
                gx1 = std::max(0, gx1);
                gy1 = std::max(0, gy1);
                gx2 = std::min(effOrigW, gx2);
                gy2 = std::min(effOrigH, gy2);
            }
            finalW = gx2 - gx1;
            finalH = gy2 - gy1;
            if (finalW <= 0 || finalH <= 0 || static_cast<long long>(finalW) * finalH > std::numeric_limits<int>::max())
                return false;

            std::array<double, 9> o2c{};
            if (!TryInvert3x3(c2o, o2c)) return false;

            oriMask.assign(static_cast<size_t>(finalH) * static_cast<size_t>(finalW), 0);
            for (int oy = 0; oy < finalH; ++oy) {
                const double py = static_cast<double>(gy1 + oy) + 0.5;
                const size_t rowOffset = static_cast<size_t>(oy) * static_cast<size_t>(finalW);
                for (int ox = 0; ox < finalW; ++ox) {
                    const double px = static_cast<double>(gx1 + ox) + 0.5;
                    const double lx = o2c[0] * px + o2c[1] * py + o2c[2];
                    const double ly = o2c[3] * px + o2c[4] * py + o2c[5];
                    const int mx = static_cast<int>(std::floor(lx)) - left;
                    const int my = static_cast<int>(std::floor(ly)) - top;
                    if (mx >= 0 && mx < curW && my >= 0 && my < curH) {
                        oriMask[rowOffset + static_cast<size_t>(ox)] =
                            mBin[static_cast<size_t>(my) * static_cast<size_t>(curW) + static_cast<size_t>(mx)];
                    }
                }
            }
        }

        if (!HasAnyNonZero(oriMask)) return false;
        outMask = std::move(oriMask);
        outW = finalW;
        outH = finalH;
        outGx1 = gx1;
        outGy1 = gy1;
        return true;
    }

    const auto rings = NormalizePolygonRings(det);
    if (rings.empty()) return false;

    std::vector<std::vector<cv::Point2d>> oriRings;
    oriRings.reserve(rings.size());
    double pMinX = std::numeric_limits<double>::infinity();
    double pMinY = std::numeric_limits<double>::infinity();
    double pMaxX = -std::numeric_limits<double>::infinity();
    double pMaxY = -std::numeric_limits<double>::infinity();
    for (const auto& ring : rings) {
        std::vector<cv::Point2d> tRing;
        tRing.reserve(ring.size());
        for (const auto& pt : ring) {
            const cv::Point2d tp = TransformPoint2D(c2o, pt.x, pt.y);
            if (!std::isfinite(tp.x) || !std::isfinite(tp.y)) return false;
            pMinX = std::min(pMinX, tp.x);
            pMinY = std::min(pMinY, tp.y);
            pMaxX = std::max(pMaxX, tp.x);
            pMaxY = std::max(pMaxY, tp.y);
            tRing.push_back(tp);
        }
        oriRings.push_back(std::move(tRing));
    }
    if (!std::isfinite(pMinX) || !std::isfinite(pMinY) || !std::isfinite(pMaxX) || !std::isfinite(pMaxY))
        return false;

    int pgx1 = static_cast<int>(std::floor(pMinX));
    int pgy1 = static_cast<int>(std::floor(pMinY));
    int pgx2 = static_cast<int>(std::ceil(pMaxX)) + 1;
    int pgy2 = static_cast<int>(std::ceil(pMaxY)) + 1;
    if (effOrigW > 0 && effOrigH > 0) {
        pgx1 = std::max(0, std::min(effOrigW - 1, pgx1));
        pgy1 = std::max(0, std::min(effOrigH - 1, pgy1));
        pgx2 = std::max(pgx1 + 1, std::min(effOrigW, pgx2));
        pgy2 = std::max(pgy1 + 1, std::min(effOrigH, pgy2));
    }
    const int pOutW = std::max(1, pgx2 - pgx1);
    const int pOutH = std::max(1, pgy2 - pgy1);
    if (static_cast<long long>(pOutW) * pOutH > std::numeric_limits<int>::max()) return false;

    std::vector<std::vector<cv::Point>> shiftedPolys;
    shiftedPolys.reserve(oriRings.size());
    for (const auto& tRing : oriRings) {
        std::vector<cv::Point> poly;
        poly.reserve(tRing.size());
        for (const auto& pt : tRing) {
            const int sx = static_cast<int>(std::nearbyint(pt.x - pgx1));
            const int sy = static_cast<int>(std::nearbyint(pt.y - pgy1));
            poly.emplace_back(sx, sy);
        }
        shiftedPolys.push_back(std::move(poly));
    }

    cv::Mat canvas = cv::Mat::zeros(pOutH, pOutW, CV_8UC1);
    cv::fillPoly(canvas, shiftedPolys, cv::Scalar(1));
    if (!canvas.isContinuous()) canvas = canvas.clone();
    std::vector<uint8_t> polyBytes(static_cast<size_t>(pOutH) * static_cast<size_t>(pOutW), 0);
    std::memcpy(polyBytes.data(), canvas.data, polyBytes.size());
    if (!HasAnyNonZero(polyBytes)) return false;

    outMask = std::move(polyBytes);
    outW = pOutW;
    outH = pOutH;
    outGx1 = pgx1;
    outGy1 = pgy1;
    return true;
}

bool KasaCircleFit(const std::vector<cv::Point2d>& pts, double& cx, double& cy, double& r) {
    cx = cy = r = 0.0;
    const size_t n = pts.size();
    if (n < 3) return false;

    double sumX = 0.0, sumY = 0.0;
    for (const auto& p : pts) {
        sumX += p.x;
        sumY += p.y;
    }
    const double meanX = sumX / static_cast<double>(n);
    const double meanY = sumY / static_cast<double>(n);

    double suu = 0.0, suv = 0.0, svv = 0.0, suz = 0.0, svz = 0.0, szz = 0.0;
    for (const auto& p : pts) {
        const double u = p.x - meanX;
        const double v = p.y - meanY;
        const double z = u * u + v * v;
        suu += u * u;
        suv += u * v;
        svv += v * v;
        suz += u * z;
        svz += v * z;
        szz += z;
    }
    const double det = suu * svv - suv * suv;
    if (std::abs(det) <= 1e-12) return false;
    const double uc = 0.5 * (svv * suz - suv * svz) / det;
    const double vc = 0.5 * (suu * svz - suv * suz) / det;
    const double rSq = uc * uc + vc * vc + szz / static_cast<double>(n);
    if (!std::isfinite(rSq) || rSq <= 1e-12) return false;
    cx = meanX + uc;
    cy = meanY + vc;
    r = std::sqrt(rSq);
    return std::isfinite(cx) && std::isfinite(cy) && std::isfinite(r);
}

bool TaubinCircleFit(const std::vector<cv::Point2d>& pts, double& cx, double& cy, double& r) {
    cx = cy = r = 0.0;
    const size_t n = pts.size();
    if (n < 3) return false;

    double sumX = 0.0, sumY = 0.0;
    for (const auto& p : pts) {
        sumX += p.x;
        sumY += p.y;
    }
    const double meanX = sumX / static_cast<double>(n);
    const double meanY = sumY / static_cast<double>(n);

    std::vector<double> xArr(n, 0.0), yArr(n, 0.0);
    double sumZ = 0.0;
    for (size_t i = 0; i < n; ++i) {
        const double dx = pts[i].x - meanX;
        const double dy = pts[i].y - meanY;
        xArr[i] = dx;
        yArr[i] = dy;
        sumZ += dx * dx + dy * dy;
    }
    const double zMean = sumZ / static_cast<double>(n);
    if (!std::isfinite(zMean) || zMean <= 1e-12) return false;
    const double scale = std::sqrt(zMean);

    double sxx = 0.0, sxy = 0.0, syy = 0.0, sxz = 0.0, syz = 0.0, szz = 0.0;
    for (size_t i = 0; i < n; ++i) {
        const double xn = xArr[i] / scale;
        const double yn = yArr[i] / scale;
        const double zn = xn * xn + yn * yn;
        sxx += xn * xn;
        sxy += xn * yn;
        syy += yn * yn;
        sxz += xn * zn;
        syz += yn * zn;
        szz += zn * zn;
    }
    const double invN = 1.0 / static_cast<double>(n);
    const double mxx = sxx * invN;
    const double mxy = sxy * invN;
    const double myy = syy * invN;
    const double mxz = sxz * invN;
    const double myz = syz * invN;
    const double mzz = szz * invN;

    const double mz = mxx + myy;
    const double covXy = mxx * myy - mxy * mxy;
    const double varZ = mzz - mz * mz;
    const double a3 = 4.0 * mz;
    const double a2 = -3.0 * mz * mz - mzz;
    const double a1 = varZ * mz + 4.0 * covXy * mz - mxz * mxz - myz * myz;
    const double a0 = mxz * (mxz * myy - myz * mxy) + myz * (myz * mxx - mxz * mxy) - varZ * covXy;
    const double a22 = a2 + a2;
    const double a33 = a3 + a3 + a3;

    double eta = 0.0;
    double yVal = a0;
    for (int iter = 0; iter < 20; ++iter) {
        const double dy = a1 + eta * (a22 + eta * a33);
        if (std::abs(dy) <= 1e-15) break;
        double etaNew = eta - yVal / dy;
        if (!std::isfinite(etaNew) || etaNew < 0.0) etaNew = 0.0;
        const double yNew = a0 + etaNew * (a1 + etaNew * (a2 + etaNew * a3));
        if (std::abs(etaNew - eta) <= 1e-12) {
            eta = etaNew;
            break;
        }
        eta = etaNew;
        yVal = yNew;
    }

    const double g11 = mxx - eta;
    const double g12 = mxy;
    const double g22 = myy - eta;
    const double det = g11 * g22 - g12 * g12;
    if (std::abs(det) <= 1e-15) {
        return KasaCircleFit(pts, cx, cy, r);
    }

    const double ucN = 0.5 * (mxz * g22 - myz * g12) / det;
    const double vcN = 0.5 * (myz * g11 - mxz * g12) / det;
    const double rSqN = ucN * ucN + vcN * vcN + mz + 2.0 * eta;
    if (!std::isfinite(rSqN) || rSqN <= 1e-12) {
        return KasaCircleFit(pts, cx, cy, r);
    }

    cx = meanX + ucN * scale;
    cy = meanY + vcN * scale;
    r = std::sqrt(rSqN) * scale;
    if (!std::isfinite(cx) || !std::isfinite(cy) || !std::isfinite(r)) {
        return KasaCircleFit(pts, cx, cy, r);
    }
    return true;
}

double DeterministicMedian(std::vector<double> sortedVals) {
    if (sortedVals.empty()) return 0.0;
    std::sort(sortedVals.begin(), sortedVals.end());
    const size_t mid = sortedVals.size() / 2;
    if ((sortedVals.size() & 1U) == 1U) {
        return sortedVals[mid];
    }
    return 0.5 * (sortedVals[mid - 1] + sortedVals[mid]);
}

bool RobustCircleFit(const std::vector<cv::Point2d>& pts, int maxIters, double& cx, double& cy, double& r) {
    if (!TaubinCircleFit(pts, cx, cy, r)) return false;

    const size_t n = pts.size();
    const size_t minKeep = static_cast<size_t>(std::max(8, static_cast<int>(n) / 3));
    std::vector<double> residuals(n, 0.0);

    for (int iter = 0; iter < maxIters; ++iter) {
        for (size_t i = 0; i < n; ++i) {
            residuals[i] = std::abs(std::hypot(pts[i].x - cx, pts[i].y - cy) - r);
        }
        const double med = DeterministicMedian(residuals);
        const double thr = std::max(1.5, 2.5 * 1.4826 * med);
        std::vector<cv::Point2d> inliers;
        inliers.reserve(n);
        for (size_t i = 0; i < n; ++i) {
            if (residuals[i] <= thr) {
                inliers.push_back(pts[i]);
            }
        }
        if (inliers.size() < minKeep) break;
        double ncx = 0.0, ncy = 0.0, nr = 0.0;
        if (!TaubinCircleFit(inliers, ncx, ncy, nr)) break;
        cx = ncx;
        cy = ncy;
        r = nr;
    }
    return true;
}

void ExtractInnerOrBoundaryPoints(
    const std::vector<uint8_t>& binMask,
    int mw,
    int mh,
    int gx1,
    int gy1,
    bool& isHoleMode,
    std::vector<cv::Point2d>& outPts) {
    isHoleMode = false;
    outPts.clear();

    const int ph = mh + 2;
    const int pw = mw + 2;
    std::vector<uint8_t> grid(static_cast<size_t>(ph) * static_cast<size_t>(pw), 0);
    for (int y = 0; y < mh; ++y) {
        const size_t srcRow = static_cast<size_t>(y) * static_cast<size_t>(mw);
        const size_t dstRow = static_cast<size_t>(y + 1) * static_cast<size_t>(pw) + 1;
        for (int x = 0; x < mw; ++x) {
            grid[dstRow + static_cast<size_t>(x)] = binMask[srcRow + static_cast<size_t>(x)] > 0 ? 1 : 0;
        }
    }

    // 1) 从 (0, 0) 做 4-连通背景 BFS，将外部背景标记为 2
    std::vector<int> queue(static_cast<size_t>(ph) * static_cast<size_t>(pw), 0);
    size_t qHead = 0, qTail = 0;
    grid[0] = 2;
    queue[qTail++] = 0;
    while (qHead < qTail) {
        const int cur = queue[qHead++];
        const int r = cur / pw;
        const int c = cur - r * pw;
        if (r > 0 && grid[static_cast<size_t>(cur - pw)] == 0) {
            grid[static_cast<size_t>(cur - pw)] = 2;
            queue[qTail++] = cur - pw;
        }
        if (r + 1 < ph && grid[static_cast<size_t>(cur + pw)] == 0) {
            grid[static_cast<size_t>(cur + pw)] = 2;
            queue[qTail++] = cur + pw;
        }
        if (c > 0 && grid[static_cast<size_t>(cur - 1)] == 0) {
            grid[static_cast<size_t>(cur - 1)] = 2;
            queue[qTail++] = cur - 1;
        }
        if (c + 1 < pw && grid[static_cast<size_t>(cur + 1)] == 0) {
            grid[static_cast<size_t>(cur + 1)] = 2;
            queue[qTail++] = cur + 1;
        }
    }

    // 2) 检查内部未访问背景像素总数是否 >= 16，并按行优先取严格最大孔洞
    int interiorZeros = 0;
    for (int r = 1; r <= mh; ++r) {
        const size_t rowBase = static_cast<size_t>(r) * static_cast<size_t>(pw);
        for (int c = 1; c <= mw; ++c) {
            if (grid[rowBase + static_cast<size_t>(c)] == 0) ++interiorZeros;
        }
    }

    if (interiorZeros >= 16) {
        std::vector<int> bestHole;
        for (int r = 1; r <= mh; ++r) {
            const int rowBase = r * pw;
            for (int c = 1; c <= mw; ++c) {
                const int start = rowBase + c;
                if (grid[static_cast<size_t>(start)] != 0) continue;

                std::vector<int> comp;
                qHead = 0;
                qTail = 0;
                grid[static_cast<size_t>(start)] = 3;
                comp.push_back(start);
                queue[qTail++] = start;
                while (qHead < qTail) {
                    const int cur = queue[qHead++];
                    const int cr = cur / pw;
                    const int cc = cur - cr * pw;
                    if (cr > 0 && grid[static_cast<size_t>(cur - pw)] == 0) {
                        grid[static_cast<size_t>(cur - pw)] = 3;
                        comp.push_back(cur - pw);
                        queue[qTail++] = cur - pw;
                    }
                    if (cr + 1 < ph && grid[static_cast<size_t>(cur + pw)] == 0) {
                        grid[static_cast<size_t>(cur + pw)] = 3;
                        comp.push_back(cur + pw);
                        queue[qTail++] = cur + pw;
                    }
                    if (cc > 0 && grid[static_cast<size_t>(cur - 1)] == 0) {
                        grid[static_cast<size_t>(cur - 1)] = 3;
                        comp.push_back(cur - 1);
                        queue[qTail++] = cur - 1;
                    }
                    if (cc + 1 < pw && grid[static_cast<size_t>(cur + 1)] == 0) {
                        grid[static_cast<size_t>(cur + 1)] = 3;
                        comp.push_back(cur + 1);
                        queue[qTail++] = cur + 1;
                    }
                }
                if (comp.size() > bestHole.size()) {
                    bestHole = std::move(comp);
                }
            }
        }

        if (bestHole.size() >= 16) {
            std::vector<uint8_t> holeGrid(static_cast<size_t>(ph) * static_cast<size_t>(pw), 0);
            for (int idx : bestHole) {
                holeGrid[static_cast<size_t>(idx)] = 1;
            }

            std::vector<cv::Point2d> holePts;
            for (int y = 0; y < mh; ++y) {
                const size_t maskRow = static_cast<size_t>(y) * static_cast<size_t>(mw);
                const size_t padRow = static_cast<size_t>(y + 1) * static_cast<size_t>(pw);
                for (int x = 0; x < mw; ++x) {
                    if (binMask[maskRow + static_cast<size_t>(x)] == 0) continue;
                    const size_t pIdx = padRow + static_cast<size_t>(x + 1);
                    if (holeGrid[pIdx - static_cast<size_t>(pw)] != 0 ||
                        holeGrid[pIdx + static_cast<size_t>(pw)] != 0 ||
                        holeGrid[pIdx - 1] != 0 ||
                        holeGrid[pIdx + 1] != 0) {
                        holePts.emplace_back(
                            static_cast<double>(x) + static_cast<double>(gx1) + 0.5,
                            static_cast<double>(y) + static_cast<double>(gy1) + 0.5);
                    }
                }
            }
            if (holePts.size() >= 8) {
                isHoleMode = true;
                outPts = std::move(holePts);
                return;
            }
        }
    }

    // 3) 无拓扑内孔（非闭合 C 形圆弧）：按行优先提取全体 4-邻域前景边界像素中心
    std::vector<uint8_t> fgPad(static_cast<size_t>(ph) * static_cast<size_t>(pw), 0);
    for (int y = 0; y < mh; ++y) {
        const size_t maskRow = static_cast<size_t>(y) * static_cast<size_t>(mw);
        const size_t padRow = static_cast<size_t>(y + 1) * static_cast<size_t>(pw) + 1;
        for (int x = 0; x < mw; ++x) {
            fgPad[padRow + static_cast<size_t>(x)] = binMask[maskRow + static_cast<size_t>(x)] > 0 ? 1 : 0;
        }
    }

    std::vector<cv::Point2d> arcPts;
    for (int y = 0; y < mh; ++y) {
        const size_t padRow = static_cast<size_t>(y + 1) * static_cast<size_t>(pw);
        for (int x = 0; x < mw; ++x) {
            const size_t pIdx = padRow + static_cast<size_t>(x + 1);
            if (fgPad[pIdx] == 0) continue;
            if (fgPad[pIdx - static_cast<size_t>(pw)] == 0 ||
                fgPad[pIdx + static_cast<size_t>(pw)] == 0 ||
                fgPad[pIdx - 1] == 0 ||
                fgPad[pIdx + 1] == 0) {
                arcPts.emplace_back(
                    static_cast<double>(x) + static_cast<double>(gx1) + 0.5,
                    static_cast<double>(y) + static_cast<double>(gy1) + 0.5);
            }
        }
    }
    isHoleMode = false;
    outPts = std::move(arcPts);
}

void FitInnerCircle(
    const std::vector<uint8_t>& binMask,
    int mw,
    int mh,
    int gx1,
    int gy1,
    double& cx,
    double& cy,
    double& rInner) {
    bool isHoleMode = false;
    std::vector<cv::Point2d> bndPts;
    ExtractInnerOrBoundaryPoints(binMask, mw, mh, gx1, gy1, isHoleMode, bndPts);

    if (bndPts.size() < 6) {
        if (bndPts.empty()) {
            cx = static_cast<double>(gx1) + static_cast<double>(mw) * 0.5;
            cy = static_cast<double>(gy1) + static_cast<double>(mh) * 0.5;
            rInner = 0.0;
            return;
        }
        double sx = 0.0, sy = 0.0;
        for (const auto& p : bndPts) {
            sx += p.x;
            sy += p.y;
        }
        cx = sx / static_cast<double>(bndPts.size());
        cy = sy / static_cast<double>(bndPts.size());
        rInner = 0.0;
        return;
    }

    if (isHoleMode) {
        if (RobustCircleFit(bndPts, 4, cx, cy, rInner)) {
            return;
        }
    }

    double rCur = 0.0;
    if (!TaubinCircleFit(bndPts, cx, cy, rCur)) {
        double sx = 0.0, sy = 0.0;
        for (const auto& p : bndPts) {
            sx += p.x;
            sy += p.y;
        }
        cx = sx / static_cast<double>(bndPts.size());
        cy = sy / static_cast<double>(bndPts.size());
        rInner = 0.0;
        return;
    }

    constexpr int numBins = 360;
    const double scaleBin = static_cast<double>(numBins) / kTwoPi;
    std::vector<cv::Point2d> innerPts = bndPts;

    std::array<double, numBins> minDist{};
    std::array<int, numBins> minIdx{};
    std::array<uint8_t, numBins> occMask{};

    for (int iter = 0; iter < 5; ++iter) {
        minDist.fill(std::numeric_limits<double>::infinity());
        minIdx.fill(-1);
        occMask.fill(0);

        for (size_t idx = 0; idx < bndPts.size(); ++idx) {
            const double dx = bndPts[idx].x - cx;
            const double dy = bndPts[idx].y - cy;
            const double d = std::hypot(dx, dy);
            double angle = std::atan2(dy, dx);
            if (angle < 0.0) angle += kTwoPi;
            int b = static_cast<int>(std::floor(angle * scaleBin));
            b = std::max(0, std::min(numBins - 1, b));
            if (d < minDist[static_cast<size_t>(b)]) {
                minDist[static_cast<size_t>(b)] = d;
                minIdx[static_cast<size_t>(b)] = static_cast<int>(idx);
            }
        }

        int occupiedCount = 0;
        for (int b = 0; b < numBins; ++b) {
            if (minIdx[static_cast<size_t>(b)] >= 0) {
                occMask[static_cast<size_t>(b)] = 1;
                ++occupiedCount;
            }
        }
        if (occupiedCount < 6) break;

        std::array<uint8_t, numBins> eroded = occMask;
        for (int eStep = 0; eStep < 2; ++eStep) {
            std::array<uint8_t, numBins> next{};
            for (int b = 0; b < numBins; ++b) {
                const int prevB = (b + numBins - 1) % numBins;
                const int nextB = (b + 1) % numBins;
                next[static_cast<size_t>(b)] =
                    (eroded[static_cast<size_t>(prevB)] != 0 &&
                     eroded[static_cast<size_t>(b)] != 0 &&
                     eroded[static_cast<size_t>(nextB)] != 0) ? 1 : 0;
            }
            eroded = next;
        }

        int erodedCount = 0;
        for (int b = 0; b < numBins; ++b) {
            if (eroded[static_cast<size_t>(b)] != 0) ++erodedCount;
        }
        const auto& useMask = (erodedCount >= 6) ? eroded : occMask;

        std::vector<cv::Point2d> candPts;
        candPts.reserve(static_cast<size_t>(erodedCount >= 6 ? erodedCount : occupiedCount));
        for (int b = 0; b < numBins; ++b) {
            if (useMask[static_cast<size_t>(b)] != 0) {
                candPts.push_back(bndPts[static_cast<size_t>(minIdx[static_cast<size_t>(b)])]);
            }
        }

        double ncx = 0.0, ncy = 0.0, nr = 0.0;
        if (!RobustCircleFit(candPts, 4, ncx, ncy, nr)) break;
        innerPts = std::move(candPts);
        cx = ncx;
        cy = ncy;
        rCur = nr;
    }

    double fcx = 0.0, fcy = 0.0, fr = 0.0;
    if (RobustCircleFit(innerPts, 4, fcx, fcy, fr)) {
        cx = fcx;
        cy = fcy;
        rInner = fr;
        return;
    }
    rInner = rCur;
}

bool TryRayBoxStepRange(
    double cxLocal,
    double cyLocal,
    double cosT,
    double sinT,
    int mw,
    int mh,
    double step,
    int64_t& sStart,
    int64_t& sEnd) {
    sStart = 0;
    sEnd = 0;
    if (!std::isfinite(cxLocal) || !std::isfinite(cyLocal)) return false;

    double tMin = 0.0;
    double tMax = std::numeric_limits<double>::infinity();

    for (int axis = 0; axis < 2; ++axis) {
        const double origin = (axis == 0) ? cxLocal : cyLocal;
        const double dir = (axis == 0) ? cosT : sinT;
        const double low = -0.5;
        const double high = static_cast<double>(axis == 0 ? mw : mh) + 0.5;
        if (std::abs(dir) <= 1e-12) {
            if (origin < low || origin > high) return false;
        } else {
            const double t1 = (low - origin) / dir;
            const double t2 = (high - origin) / dir;
            const double nearT = std::min(t1, t2);
            const double farT = std::max(t1, t2);
            if (nearT > tMin) tMin = nearT;
            if (farT < tMax) tMax = farT;
            if (tMin > tMax) return false;
        }
    }

    if (!std::isfinite(tMin) || !std::isfinite(tMax) || tMax < 0.0) return false;

    const double rawStart = std::floor(tMin / step);
    const double rawEnd = std::ceil(tMax / step);
    if (!std::isfinite(rawStart) || !std::isfinite(rawEnd) || std::abs(rawEnd) > 1e15) return false;

    sStart = std::max<int64_t>(0, static_cast<int64_t>(rawStart));
    sEnd = static_cast<int64_t>(rawEnd) + 1;
    return sEnd > sStart;
}

void MeasureRayWidths(
    const std::vector<uint8_t>& binMask,
    int mw,
    int mh,
    int gx1,
    int gy1,
    double cx,
    double cy,
    int numRays,
    bool includeMissedRays,
    double& stdVal,
    double& meanVal,
    int& hitRays) {
    constexpr double step = 0.25;
    const double cxLocal = cx - static_cast<double>(gx1);
    const double cyLocal = cy - static_cast<double>(gy1);

    std::vector<double> measured;
    measured.reserve(static_cast<size_t>(numRays));
    hitRays = 0;

    for (int k = 0; k < numRays; ++k) {
        const double theta = kTwoPi * static_cast<double>(k) / static_cast<double>(numRays);
        const double cosT = std::cos(theta);
        const double sinT = std::sin(theta);
        int fgSteps = 0;

        int64_t sStart = 0, sEnd = 0;
        if (TryRayBoxStepRange(cxLocal, cyLocal, cosT, sinT, mw, mh, step, sStart, sEnd)) {
            for (int64_t s = sStart; s < sEnd; ++s) {
                const double t = static_cast<double>(s) * step;
                const int ix = static_cast<int>(std::floor(cxLocal + t * cosT));
                const int iy = static_cast<int>(std::floor(cyLocal + t * sinT));
                if (ix >= 0 && ix < mw && iy >= 0 && iy < mh) {
                    if (binMask[static_cast<size_t>(iy) * static_cast<size_t>(mw) + static_cast<size_t>(ix)] > 0) {
                        ++fgSteps;
                    }
                }
            }
        }

        if (fgSteps > 0) {
            ++hitRays;
            measured.push_back(static_cast<double>(fgSteps) * step);
        } else if (includeMissedRays) {
            measured.push_back(0.0);
        }
    }

    if (measured.empty()) {
        stdVal = 0.0;
        meanVal = 0.0;
        return;
    }

    double sum = 0.0;
    for (double v : measured) {
        sum += v;
    }
    meanVal = sum / static_cast<double>(measured.size());

    double sumSq = 0.0;
    for (double v : measured) {
        const double diff = v - meanVal;
        sumSq += diff * diff;
    }
    const double variance = sumSq / static_cast<double>(measured.size());
    stdVal = std::sqrt(std::max(0.0, variance));
}

} // namespace

/// post_process/ring_width_std, features/ring_width_std
class RingWidthStdModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    bool UsesFlowItems() const override { return true; }
    bool PreserveInputImages() const override { return true; }

    std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) override {
        const int numRays = ParseNumRays(Properties, 36);
        const std::string targetCat = ParseCategoryName(Properties);
        const bool includeMissed = ParseBoolProp(Properties, "include_missed_rays", true);
        double stdThreshold = 0.0;
        const bool hasStdThreshold = TryParseStdThreshold(Properties, stdThreshold);

        std::vector<FlowItem> outItems;
        outItems.reserve(items.size());

        for (const auto& item : items) {
            if (!item.HasLocalEntry) {
                if (!hasStdThreshold) {
                    outItems.push_back(item);
                } else {
                    const Json missMeta = Json::object({
                        {"ok", false},
                        {"reason", Json::array({"未检测到有效圆环目标"})}
                    });
                    outItems.push_back(item.WithResults(Json::array(), &missMeta));
                }
                continue;
            }
            if (!item.Results.is_array() || item.Results.empty()) {
                if (!hasStdThreshold) {
                    outItems.push_back(item.WithResults(Json::array()));
                } else {
                    const Json missMeta = BuildStickyJudgmentMeta(item, false, "未检测到有效圆环目标");
                    outItems.push_back(item.WithResults(Json::array(), &missMeta));
                }
                continue;
            }

            std::array<double, 9> c2o{};
            bool hasLocalSize = false;
            int localW = 0, localH = 0;
            bool hasOrigSize = false;
            int origW = 0, origH = 0;
            ResolveGeometryContext(item, c2o, hasLocalSize, localW, localH, hasOrigSize, origW, origH);

            const Json* bestDet = nullptr;
            double bestScore = -std::numeric_limits<double>::infinity();
            std::vector<uint8_t> bestMask;
            int bestMw = 0, bestMh = 0, bestGx1 = 0, bestGy1 = 0;

            for (const auto& det : item.Results) {
                if (!det.is_object()) continue;

                if (!targetCat.empty()) {
                    std::string cat;
                    if (det.contains("category_name") && !det.at("category_name").is_null()) {
                        cat = det.at("category_name").is_string()
                            ? TrimCopy(det.at("category_name").get<std::string>())
                            : TrimCopy(det.at("category_name").dump());
                    }
                    if (cat != targetCat) continue;
                }

                double score = 0.0;
                if (det.contains("score") && !det.at("score").is_null()) {
                    if (det.at("score").is_boolean()) continue;
                    if (!TryParseStrictDouble(det.at("score"), score)) continue;
                }

                if (det.contains("extra_info") && !det.at("extra_info").is_null() && !det.at("extra_info").is_object()) {
                    throw std::invalid_argument("extra_info 必须为对象");
                }

                std::vector<uint8_t> oriMask;
                int mw = 0, mh = 0, gx1 = 0, gy1 = 0;
                if (!TryExtractOriginalBinaryMask(
                        det, c2o,
                        hasLocalSize, localW, localH,
                        hasOrigSize, origW, origH,
                        oriMask, mw, mh, gx1, gy1)) {
                    continue;
                }

                if (bestDet == nullptr || score > bestScore) {
                    bestDet = &det;
                    bestScore = score;
                    bestMask = std::move(oriMask);
                    bestMw = mw;
                    bestMh = mh;
                    bestGx1 = gx1;
                    bestGy1 = gy1;
                }
            }

            if (bestDet == nullptr || bestMask.empty()) {
                if (!hasStdThreshold) {
                    outItems.push_back(item.WithResults(Json::array()));
                } else {
                    const Json missMeta = BuildStickyJudgmentMeta(item, false, "未检测到有效圆环目标");
                    outItems.push_back(item.WithResults(Json::array(), &missMeta));
                }
                continue;
            }

            double cx = 0.0, cy = 0.0, rInner = 0.0;
            FitInnerCircle(bestMask, bestMw, bestMh, bestGx1, bestGy1, cx, cy, rInner);

            double stdVal = 0.0, meanVal = 0.0;
            int hitRays = 0;
            MeasureRayWidths(
                bestMask, bestMw, bestMh, bestGx1, bestGy1,
                cx, cy, numRays, includeMissed,
                stdVal, meanVal, hitRays);

            Json outDet = *bestDet;
            Json extraInfo = (outDet.contains("extra_info") && outDet.at("extra_info").is_object())
                ? outDet.at("extra_info")
                : Json::object();
            extraInfo["ring_width_std"] = stdVal;
            outDet["extra_info"] = std::move(extraInfo);

            if (!hasStdThreshold) {
                outItems.push_back(item.WithResults(Json::array({std::move(outDet)})));
            } else {
                Json judgmentMeta;
                if (stdVal <= stdThreshold) {
                    judgmentMeta = BuildStickyJudgmentMeta(item, true);
                } else {
                    const auto fmtPair = FormatStdThresholdPair(stdVal, stdThreshold);
                    const std::string ngReason = "标准差为 " + fmtPair.first + " > 阈值 " + fmtPair.second;
                    judgmentMeta = BuildStickyJudgmentMeta(item, false, ngReason);
                }
                outItems.push_back(item.WithResults(Json::array({std::move(outDet)}), &judgmentMeta));
            }
        }

        return outItems;
    }
};

DLCV_FLOW_REGISTER_MODULE("post_process/ring_width_std", RingWidthStdModule)
DLCV_FLOW_REGISTER_MODULE("features/ring_width_std", RingWidthStdModule)

} // namespace flow
} // namespace dlcv_infer
