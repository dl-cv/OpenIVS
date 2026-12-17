#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"
#include "flow/utils/ResultPolygon.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cctype>
#include <cstdint>
#include <cstdio>
#include <iomanip>
#include <limits>
#include <map>
#include <set>
#include <sstream>
#include <string>
#include <unordered_map>
#include <unordered_set>

#include "opencv2/imgproc.hpp"

namespace dlcv_infer {
namespace flow {

static std::pair<int, int> ReadInt2(const Json& props, const std::string& key, int dv1, int dv2) {
    if (!props.is_object() || !props.contains(key)) return { dv1, dv2 };
    const Json& v = props.at(key);
    try {
        if (v.is_array() && v.size() >= 2) {
            return { v.at(0).get<int>(), v.at(1).get<int>() };
        }
        if (v.is_string()) {
            const std::string s = v.get<std::string>();
            int a = dv1, b = dv2;
#ifdef _WIN32
            if (sscanf_s(s.c_str(), "%d%*[,; ]%d", &a, &b) == 2) {
#else
            if (sscanf(s.c_str(), "%d%*[,; ]%d", &a, &b) == 2) {
#endif
                return { a, b };
            }
        }
    } catch (...) {}
    return { dv1, dv2 };
}

static std::uint64_t ReadCurrentOutputMask(const ExecutionContext* ctx) {
    if (ctx == nullptr) return std::numeric_limits<std::uint64_t>::max();
    try {
        return ctx->Get<std::uint64_t>(
            "__graph_current_output_mask",
            std::numeric_limits<std::uint64_t>::max());
    } catch (...) {
        return std::numeric_limits<std::uint64_t>::max();
    }
}

static bool IsCurrentOutputConnected(const ExecutionContext* ctx, int outputIndex) {
    if (outputIndex < 0 || outputIndex >= 64) return true;
    const std::uint64_t mask = ReadCurrentOutputMask(ctx);
    if (mask == std::numeric_limits<std::uint64_t>::max()) return true;
    return ((mask >> outputIndex) & static_cast<std::uint64_t>(1)) != 0;
}

static bool TryReadDoubleToken(const Json& token, double& outVal) {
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

static int RoundMidpointToEvenInt(double value) {
    const double lower = std::floor(value);
    const double fraction = value - lower;
    if (fraction < 0.5) return static_cast<int>(lower);
    if (fraction > 0.5) return static_cast<int>(lower + 1.0);

    const int64_t lowerInt = static_cast<int64_t>(lower);
    return static_cast<int>((lowerInt % 2 == 0) ? lowerInt : (lowerInt + 1));
}

static std::vector<double> BuildTC2O(const TransformationState& st) {
    if (st.AffineMatrix2x3.size() != 6) return { 1,0,0, 0,1,0 };
    return TransformationState::Inverse2x3(st.AffineMatrix2x3);
}

static cv::Point2f TransformPoint2x3(const std::vector<double>& T, const cv::Point2f& pt) {
    const double a = (T.size() >= 6) ? T[0] : 1.0;
    const double b = (T.size() >= 6) ? T[1] : 0.0;
    const double tx = (T.size() >= 6) ? T[2] : 0.0;
    const double c = (T.size() >= 6) ? T[3] : 0.0;
    const double d = (T.size() >= 6) ? T[4] : 1.0;
    const double ty = (T.size() >= 6) ? T[5] : 0.0;
    return cv::Point2f(
        static_cast<float>(a * pt.x + b * pt.y + tx),
        static_cast<float>(c * pt.x + d * pt.y + ty));
}

static double ReadAngleRad(const Json& det, const Json& bbox) {
    double angle = 0.0;
    if (bbox.is_array() && bbox.size() >= 5) {
        if (TryReadDoubleToken(bbox.at(4), angle)) {
            return std::abs(angle) > 3.2 ? angle * CV_PI / 180.0 : angle;
        }
    }
    try {
        if (det.is_object() && det.contains("angle")) {
            angle = det.at("angle").get<double>();
            return std::abs(angle) > 3.2 ? angle * CV_PI / 180.0 : angle;
        }
    } catch (...) {}
    return 0.0;
}

static std::array<double, 4> AabbFromPoints(const std::vector<cv::Point2f>& pts) {
    if (pts.empty()) return { 0.0, 0.0, 0.0, 0.0 };
    double minx = pts[0].x;
    double miny = pts[0].y;
    double maxx = pts[0].x;
    double maxy = pts[0].y;
    for (const auto& p : pts) {
        minx = std::min(minx, static_cast<double>(p.x));
        miny = std::min(miny, static_cast<double>(p.y));
        maxx = std::max(maxx, static_cast<double>(p.x));
        maxy = std::max(maxy, static_cast<double>(p.y));
    }
    return { minx, miny, maxx, maxy };
}

static std::array<double, 4> AabbFromPoints4(const std::array<cv::Point2f, 4>& pts) {
    double minx = pts[0].x;
    double miny = pts[0].y;
    double maxx = pts[0].x;
    double maxy = pts[0].y;
    for (const auto& p : pts) {
        minx = std::min(minx, static_cast<double>(p.x));
        miny = std::min(miny, static_cast<double>(p.y));
        maxx = std::max(maxx, static_cast<double>(p.x));
        maxy = std::max(maxy, static_cast<double>(p.y));
    }
    return { minx, miny, maxx, maxy };
}

static std::array<double, 4> RBoxAabb(double cx, double cy, double w, double h, double angleRad) {
    const double hw = std::max(0.0, w) / 2.0;
    const double hh = std::max(0.0, h) / 2.0;
    const double c = std::cos(angleRad);
    const double s = std::sin(angleRad);
    std::array<cv::Point2f, 4> pts;
    const double offs[4][2] = {
        { -hw, -hh },
        { hw, -hh },
        { hw, hh },
        { -hw, hh }
    };
    for (size_t i = 0; i < 4; ++i) {
        const double x = cx + c * offs[i][0] - s * offs[i][1];
        const double y = cy + s * offs[i][0] + c * offs[i][1];
        pts[i] = cv::Point2f(static_cast<float>(x), static_cast<float>(y));
    }
    return AabbFromPoints4(pts);
}

struct SlidingMappedDet {
    Json Det;
    std::array<double, 4> Aabb = { 0.0, 0.0, 0.0, 0.0 };
    double Score = 0.0;
};

static bool TryReadBboxXywh(const Json& det, double& x, double& y, double& w, double& h) {
    if (!det.is_object() || !det.contains("bbox") || !det.at("bbox").is_array()) return false;
    const Json& bbox = det.at("bbox");
    if (bbox.size() < 4) return false;
    if (!TryReadDoubleToken(bbox.at(0), x) ||
        !TryReadDoubleToken(bbox.at(1), y) ||
        !TryReadDoubleToken(bbox.at(2), w) ||
        !TryReadDoubleToken(bbox.at(3), h)) {
        return false;
    }
    return true;
}

// ---- sliding_merge helpers（对齐 DlcvCsharpApi/SlidingMerge.cs）----

static int64_t PackWinDet(int winIdx, int detIdx) {
    return (static_cast<int64_t>(static_cast<uint32_t>(winIdx)) << 32) |
           static_cast<uint64_t>(static_cast<uint32_t>(detIdx));
}

static int UnpackWinIdx(int64_t x) {
    return static_cast<int>(static_cast<int32_t>(static_cast<uint64_t>(x) >> 32));
}

struct UnionFindPairs final {
    std::unordered_map<int64_t, int64_t> parent;
    std::unordered_map<int64_t, std::unordered_set<int>> windows;
    void Add(int64_t x) {
        if (parent.find(x) == parent.end()) {
            parent[x] = x;
            windows[x] = { UnpackWinIdx(x) };
        }
    }
    int64_t Find(int64_t x) {
        Add(x);
        int64_t& p = parent[x];
        if (p != x) p = Find(p);
        return p;
    }
    bool UnionIfDisjointWindows(int64_t a, int64_t b) {
        a = Find(a);
        b = Find(b);
        if (a == b) return true;
        const auto& winA = windows[a];
        const auto& winB = windows[b];
        for (int w : winB) {
            if (winA.count(w) > 0) return false;
        }
        if (winA.size() < winB.size()) std::swap(a, b);
        parent[b] = a;
        windows[a].insert(windows[b].begin(), windows[b].end());
        return true;
    }
};

static int SafeJsonInt(const Json& o, const char* key, int dv) {
    try {
        if (o.is_object() && o.contains(key) && !o.at(key).is_null()) return o.at(key).get<int>();
    } catch (...) {}
    return dv;
}

static std::string NormalizeTaskType(std::string s) {
    size_t start = 0;
    while (start < s.size() && std::isspace(static_cast<unsigned char>(s[start]))) start++;
    size_t end = s.size();
    while (end > start && std::isspace(static_cast<unsigned char>(s[end - 1]))) end--;
    s = s.substr(start, end - start);
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

static bool IsRotatedDetJson(const Json& det) {
    if (!det.is_object()) return false;
    bool withAngle = false;
    try { withAngle = det.value("with_angle", false); } catch (...) { withAngle = false; }
    double angle = -100.0;
    (void)TryReadDoubleToken(det.contains("angle") ? det.at("angle") : Json(), angle);
    if (withAngle && std::abs(angle - (-100.0)) > 1e-8) return true;
    if (det.contains("bbox") && det.at("bbox").is_array() && det.at("bbox").size() >= 5) return true;
    try {
        const Json& meta = det.value("metadata", Json::object());
        if (meta.is_object() && meta.value("is_rotated", false)) return true;
    } catch (...) {}
    return false;
}

static bool SameCategoryJson(const Json& a, const Json& b) {
    if (!a.is_object() || !b.is_object()) return false;
    if (a.contains("category_id") && b.contains("category_id") && !a.at("category_id").is_null() && !b.at("category_id").is_null()) {
        try {
            return a.at("category_id").get<int>() == b.at("category_id").get<int>();
        } catch (...) {}
    }
    std::string ca;
    std::string cb;
    try { ca = a.value("category_name", std::string()); } catch (...) { ca.clear(); }
    try { cb = b.value("category_name", std::string()); } catch (...) { cb.clear(); }
    for (char& c : ca) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    for (char& c : cb) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (!ca.empty() || !cb.empty()) return ca == cb;
    return true;
}

static bool TryAabbToIntXYXY(const std::array<double, 4>& aabb, int& x1, int& y1, int& x2, int& y2) {
    const double ax1 = std::min(aabb[0], aabb[2]);
    const double ay1 = std::min(aabb[1], aabb[3]);
    const double ax2 = std::max(aabb[0], aabb[2]);
    const double ay2 = std::max(aabb[1], aabb[3]);
    x1 = static_cast<int>(std::floor(ax1));
    y1 = static_cast<int>(std::floor(ay1));
    x2 = static_cast<int>(std::ceil(ax2));
    y2 = static_cast<int>(std::ceil(ay2));
    if (x2 <= x1) x2 = x1 + 1;
    if (y2 <= y1) y2 = y1 + 1;
    return true;
}

static bool TryParseMaskArrayToMatSliding(const Json& maskArray, cv::Mat& outMat) {
    outMat = cv::Mat();
    if (!maskArray.is_array() || maskArray.empty()) return false;
    const Json& row0 = maskArray.at(0);
    if (!row0.is_array() || row0.empty()) return false;
    const int h = static_cast<int>(maskArray.size());
    const int w = static_cast<int>(row0.size());
    cv::Mat mat(h, w, CV_8UC1);
    try {
        for (int y = 0; y < h; y++) {
            const Json& row = maskArray.at(static_cast<size_t>(y));
            if (!row.is_array() || static_cast<int>(row.size()) != w) return false;
            uchar* ptr = mat.ptr<uchar>(y);
            for (int x = 0; x < w; x++) {
                double dv = 0.0;
                (void)TryReadDoubleToken(row.at(static_cast<size_t>(x)), dv);
                ptr[x] = dv > 0.0 ? 255 : 0;
            }
        }
        outMat = std::move(mat);
        return !outMat.empty();
    } catch (...) {
        return false;
    }
}

static bool TryDecodeDetMaskMatSliding(const Json& det, cv::Mat& outMask) {
    outMask = cv::Mat();
    if (!det.is_object()) return false;
    try {
        if (det.contains("mask_rle") && det.at("mask_rle").is_object()) {
            outMask = MaskInfoToMat(det.at("mask_rle"));
        }
        if (outMask.empty() && det.contains("mask_array") && det.at("mask_array").is_array()) {
            (void)TryParseMaskArrayToMatSliding(det.at("mask_array"), outMask);
        }
        return !outMask.empty();
    } catch (...) {
        outMask = cv::Mat();
        return false;
    }
}

static bool TryBuildAlignedMaskFromDet(const Json& det, const std::array<double, 4>& aabb, cv::Mat& alignedMask) {
    alignedMask = cv::Mat();
    int x1 = 0, y1 = 0, x2 = 0, y2 = 0;
    if (!det.is_object() || !TryAabbToIntXYXY(aabb, x1, y1, x2, y2)) return false;
    const int w = x2 - x1;
    const int h = y2 - y1;
    if (w <= 0 || h <= 0) return false;
    try {
        cv::Mat srcMask;
        if (!TryDecodeDetMaskMatSliding(det, srcMask) || srcMask.empty()) return false;
        if (srcMask.rows != h || srcMask.cols != w) {
            cv::resize(srcMask, alignedMask, cv::Size(w, h), 0, 0, cv::INTER_NEAREST);
        } else {
            alignedMask = srcMask.clone();
        }
        return !alignedMask.empty();
    } catch (...) {
        alignedMask = cv::Mat();
        return false;
    }
}

struct MaskPlacementSliding final {
    Json Det;
    std::array<double, 4> Aabb = { 0.0, 0.0, 0.0, 0.0 };
};

static std::array<double, 4> CombineAabbPair(const std::array<double, 4>& a, const std::array<double, 4>& b) {
    return {
        std::min(a[0], b[0]),
        std::min(a[1], b[1]),
        std::max(a[2], b[2]),
        std::max(a[3], b[3])
    };
}

static Json BuildMergedMaskRlePlacements(const std::vector<MaskPlacementSliding>& placements,
                                         const std::array<double, 4>& unionAabb) {
    int ux1 = 0, uy1 = 0, ux2 = 0, uy2 = 0;
    if (!TryAabbToIntXYXY(unionAabb, ux1, uy1, ux2, uy2)) return Json();
    const int uw = ux2 - ux1;
    const int uh = uy2 - uy1;
    if (uw <= 0 || uh <= 0) return Json();

    cv::Mat mergedMask = cv::Mat::zeros(uh, uw, CV_8UC1);
    for (const auto& placement : placements) {
        if (!placement.Det.is_object()) continue;
        int sx1 = 0, sy1 = 0, sx2 = 0, sy2 = 0;
        if (!TryAabbToIntXYXY(placement.Aabb, sx1, sy1, sx2, sy2)) continue;
        const int sw = sx2 - sx1;
        const int sh = sy2 - sy1;
        if (sw <= 0 || sh <= 0) continue;

        cv::Mat src;
        if (!TryBuildAlignedMaskFromDet(placement.Det, placement.Aabb, src) || src.empty()) continue;

        int dstX = sx1 - ux1;
        int dstY = sy1 - uy1;
        int srcX = 0;
        int srcY = 0;
        int rw = src.cols;
        int rh = src.rows;
        if (dstX < 0) {
            srcX = -dstX;
            rw += dstX;
            dstX = 0;
        }
        if (dstY < 0) {
            srcY = -dstY;
            rh += dstY;
            dstY = 0;
        }
        rw = std::min(rw, uw - dstX);
        rh = std::min(rh, uh - dstY);
        if (rw <= 0 || rh <= 0) continue;
        if (srcX + rw > src.cols || srcY + rh > src.rows) continue;

        cv::Mat srcRoi = src(cv::Rect(srcX, srcY, rw, rh));
        cv::Mat dstRoi = mergedMask(cv::Rect(dstX, dstY, rw, rh));
        cv::max(dstRoi, srcRoi, dstRoi);
    }
    if (cv::countNonZero(mergedMask) <= 0) return Json();
    return MatToMaskInfo(mergedMask);
}

static bool TryGetGridFromSlidingMeta(const ModuleImage::SlidingMetaInfo& slidingMeta, int& gx, int& gy) {
    gx = -1;
    gy = -1;
    if (!slidingMeta.Valid) return false;
    gx = slidingMeta.GridX;
    gy = slidingMeta.GridY;
    return gx >= 0 && gy >= 0;
}

static bool TryGetGridFromSlidingMeta(const Json& slidingMeta, int& gx, int& gy) {
    gx = -1;
    gy = -1;
    if (!slidingMeta.is_object()) return false;
    try {
        if (slidingMeta.contains("slice_index") && slidingMeta.at("slice_index").is_array()) {
            const Json& sliceIndex = slidingMeta.at("slice_index");
            if (sliceIndex.size() >= 2 && !sliceIndex.at(0).is_array()) {
                try { gy = sliceIndex.at(0).get<int>(); } catch (...) { gy = -1; }
                try { gx = sliceIndex.at(1).get<int>(); } catch (...) { gx = -1; }
            } else if (sliceIndex.size() > 0 && sliceIndex.at(0).is_array()) {
                const Json& nested = sliceIndex.at(0);
                if (nested.size() >= 2) {
                    try { gy = nested.at(0).get<int>(); } catch (...) { gy = -1; }
                    try { gx = nested.at(1).get<int>(); } catch (...) { gx = -1; }
                }
            }
        }
        if (gx < 0 || gy < 0) {
            gx = SafeJsonInt(slidingMeta, "grid_x", -1);
            gy = SafeJsonInt(slidingMeta, "grid_y", -1);
        }
    } catch (...) {}
    return gx >= 0 && gy >= 0;
}

static Json CloneJsonTokenForOutput(const Json& token) {
    if (token.is_null()) return Json();
    if (token.is_boolean() || token.is_number() || token.is_string()) return token;
    return token;
}

static Json CloneMetadataForMergeOutput(const Json& metaIn) {
    Json result = Json::object();
    if (!metaIn.is_object()) return result;
    static const std::set<std::string> kSkip = { "global_bbox", "combine_flag", "slice_index", "is_rotated" };
    try {
        for (auto it = metaIn.begin(); it != metaIn.end(); ++it) {
            if (kSkip.count(it.key()) > 0) continue;
            result[it.key()] = CloneJsonTokenForOutput(it.value());
        }
    } catch (...) {}
    return result;
}

static Json CloneDetForMergeOutput(const Json& det) {
    Json result = Json::object();
    if (!det.is_object()) return result;
    static const std::set<std::string> kSkip = { "bbox", "with_bbox", "with_angle", "angle", "metadata" };
    try {
        for (auto it = det.begin(); it != det.end(); ++it) {
            if (kSkip.count(it.key()) > 0) continue;
            result[it.key()] = it.value();
        }
    } catch (...) {}
    return result;
}

static void InvalidateMergedLocalGeometriesSliding(Json& det) {
    if (!det.is_object()) return;
    det.erase("polygon");
    det.erase("poly");
    if (det.contains("extra_info") && det.at("extra_info").is_object()) {
        Json& ei = det.at("extra_info");
        ei.erase("polyline");
        if (ei.empty()) {
            det.erase("extra_info");
        }
    }
}

static Json MappedAabbDetForMerge(const Json& seedDet, const std::array<double, 4>& unionAabb, bool setCombineFlag) {
    const int x1 = RoundMidpointToEvenInt(unionAabb[0]);
    const int y1 = RoundMidpointToEvenInt(unionAabb[1]);
    const int x2 = RoundMidpointToEvenInt(unionAabb[2]);
    const int y2 = RoundMidpointToEvenInt(unionAabb[3]);
    const int w = std::max(1, x2 - x1);
    const int h = std::max(1, y2 - y1);

    Json d2 = CloneDetForMergeOutput(seedDet);
    d2["bbox"] = Json::array({ x1, y1, w, h });
    d2["with_bbox"] = true;
    d2["with_angle"] = false;
    d2["angle"] = -100.0;
    Json meta = CloneMetadataForMergeOutput(seedDet.value("metadata", Json::object()));
    meta["global_bbox"] = Json::array({ x1, y1, x2, y2 });
    if (setCombineFlag) meta["combine_flag"] = false;
    d2["metadata"] = std::move(meta);
    return d2;
}

static bool TryMapDetToGlobalWithTransform(
    const Json& det,
    const std::vector<double>& T_c2o,
    SlidingMappedDet& mapped,
    bool buildDetJson = true) {
    if (!det.is_object()) return false;
    if (!det.contains("bbox") || !det.at("bbox").is_array()) return false;
    const Json& bbox = det.at("bbox");
    if (bbox.size() < 4) return false;

    double score = 0.0;
    (void)TryReadDoubleToken(det.contains("score") ? det.at("score") : Json(), score);

    if (IsRotatedDetJson(det)) {
        double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0;
        if (!TryReadDoubleToken(bbox.at(0), cx) || !TryReadDoubleToken(bbox.at(1), cy) ||
            !TryReadDoubleToken(bbox.at(2), w) || !TryReadDoubleToken(bbox.at(3), h)) {
            return false;
        }
        if (!std::isfinite(cx) || !std::isfinite(cy) || !std::isfinite(w) || !std::isfinite(h) ||
            std::abs(w) <= 0.0 || std::abs(h) <= 0.0) {
            return false;
        }
        const double angleRad = ReadAngleRad(det, bbox);

        const double l00 = T_c2o[0], l01 = T_c2o[1];
        const double l10 = T_c2o[3], l11 = T_c2o[4];
        const cv::Point2f center = TransformPoint2x3(T_c2o, cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)));

        const double ux = std::cos(angleRad);
        const double uy = std::sin(angleRad);
        const double vx = -std::sin(angleRad);
        const double vy = std::cos(angleRad);

        const double tuxX = l00 * ux + l01 * uy;
        const double tuxY = l10 * ux + l11 * uy;
        const double tvxX = l00 * vx + l01 * vy;
        const double tvxY = l10 * vx + l11 * vy;
        const double nw = std::abs(w) * std::sqrt(tuxX * tuxX + tuxY * tuxY);
        const double nh = std::abs(h) * std::sqrt(tvxX * tvxX + tvxY * tvxY);
        const double nang = std::atan2(tuxY, tuxX);

        if (buildDetJson) {
            Json detOut = det;
            // 保留 mask_rle（用于 UI 可视化）；但删除原始 mask 指针结构，避免悬空指针透传。
            detOut.erase("mask");
            TransformDetPolygonsAndPolyline(detOut, T_c2o);
            detOut["bbox"] = Json::array({ center.x, center.y, nw, nh, nang });
            detOut["with_bbox"] = true;
            detOut["with_angle"] = true;
            detOut["angle"] = nang;
            mapped.Det = std::move(detOut);
        } else {
            mapped.Det = Json::object();
            mapped.Det["bbox"] = Json::array({ center.x, center.y, nw, nh, nang });
        }
        mapped.Aabb = RBoxAabb(center.x, center.y, nw, nh, nang);
        mapped.Score = score;
        return true;
    }

    double x = 0.0, y = 0.0, w = 0.0, h = 0.0;
    if (!TryReadDoubleToken(bbox.at(0), x) || !TryReadDoubleToken(bbox.at(1), y) ||
        !TryReadDoubleToken(bbox.at(2), w) || !TryReadDoubleToken(bbox.at(3), h)) {
        return false;
    }
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(w) || !std::isfinite(h) ||
        w <= 0.0 || h <= 0.0) {
        return false;
    }
    const std::array<cv::Point2f, 4> pts = {
        TransformPoint2x3(T_c2o, cv::Point2f(static_cast<float>(x), static_cast<float>(y))),
        TransformPoint2x3(T_c2o, cv::Point2f(static_cast<float>(x + w), static_cast<float>(y))),
        TransformPoint2x3(T_c2o, cv::Point2f(static_cast<float>(x + w), static_cast<float>(y + h))),
        TransformPoint2x3(T_c2o, cv::Point2f(static_cast<float>(x), static_cast<float>(y + h)))
    };
    const auto aabb = AabbFromPoints4(pts);
    if (buildDetJson) {
        const int x1 = RoundMidpointToEvenInt(aabb[0]);
        const int y1 = RoundMidpointToEvenInt(aabb[1]);
        const int x2 = RoundMidpointToEvenInt(aabb[2]);
        const int y2 = RoundMidpointToEvenInt(aabb[3]);
        Json detOut = det;
        detOut.erase("mask");
        TransformDetPolygonsAndPolyline(detOut, T_c2o);
        detOut["bbox"] = Json::array({
            x1,
            y1,
            std::max(1, x2 - x1),
            std::max(1, y2 - y1)
        });
        detOut["with_bbox"] = true;
        detOut["with_angle"] = false;
        detOut["angle"] = -100.0;
        mapped.Det = std::move(detOut);
    }
    mapped.Aabb = aabb;
    mapped.Score = score;
    return true;
}

static bool TryMapDetToGlobal(const Json& det, const ModuleImage& wrap, SlidingMappedDet& mapped) {
    return TryMapDetToGlobalWithTransform(det, BuildTC2O(wrap.TransformState), mapped, true);
}

static double NormalizeAngleLe90RadSliding(double aRad) {
    double x = std::fmod(aRad + CV_PI / 2.0, CV_PI);
    if (x < 0.0) x += CV_PI;
    return x - CV_PI / 2.0;
}

static std::array<double, 5> NormalizeRBoxLe90Sliding(double cx, double cy, double w, double h, double angRad) {
    double nw = std::max(1.0, std::abs(w));
    double nh = std::max(1.0, std::abs(h));
    double ang = angRad;
    if (nw < nh) {
        std::swap(nw, nh);
        ang += CV_PI / 2.0;
    }
    return { cx, cy, nw, nh, NormalizeAngleLe90RadSliding(ang) };
}

static std::array<double, 5> TransformLocalRBoxToGlobalSliding(const std::array<double, 5>& localRbox,
                                                               const std::vector<double>& t) {
    const double l00 = (t.size() >= 6) ? t[0] : 1.0;
    const double l01 = (t.size() >= 6) ? t[1] : 0.0;
    const double tx = (t.size() >= 6) ? t[2] : 0.0;
    const double l10 = (t.size() >= 6) ? t[3] : 0.0;
    const double l11 = (t.size() >= 6) ? t[4] : 1.0;
    const double ty = (t.size() >= 6) ? t[5] : 0.0;

    const double cx = localRbox[0];
    const double cy = localRbox[1];
    const double w = std::abs(localRbox[2]);
    const double h = std::abs(localRbox[3]);
    const double ang = localRbox[4];

    const double ncx = l00 * cx + l01 * cy + tx;
    const double ncy = l10 * cx + l11 * cy + ty;
    const double ux = std::cos(ang);
    const double uy = std::sin(ang);
    const double vx = -std::sin(ang);
    const double vy = std::cos(ang);
    const double tuxX = l00 * ux + l01 * uy;
    const double tuxY = l10 * ux + l11 * uy;
    const double tvxX = l00 * vx + l01 * vy;
    const double tvxY = l10 * vx + l11 * vy;
    const double scaleW = std::sqrt(tuxX * tuxX + tuxY * tuxY);
    const double scaleH = std::sqrt(tvxX * tvxX + tvxY * tvxY);
    return NormalizeRBoxLe90Sliding(
        ncx, ncy,
        w * std::max(scaleW, 1e-8),
        h * std::max(scaleH, 1e-8),
        std::atan2(tuxY, tuxX));
}

static bool IsPureTranslation2x3Sliding(const std::vector<double>& t) {
    if (t.size() < 6) return true;
    return std::abs(t[0] - 1.0) <= 1e-9 &&
           std::abs(t[1]) <= 1e-9 &&
           std::abs(t[3]) <= 1e-9 &&
           std::abs(t[4] - 1.0) <= 1e-9;
}

static std::vector<cv::Point2f> RBoxCornersSliding(const std::array<double, 5>& rbox) {
    const cv::RotatedRect rr(
        cv::Point2f(static_cast<float>(rbox[0]), static_cast<float>(rbox[1])),
        cv::Size2f(static_cast<float>(std::max(1.0, rbox[2])), static_cast<float>(std::max(1.0, rbox[3]))),
        static_cast<float>(rbox[4] * 180.0 / CV_PI));
    cv::Point2f ptsArr[4];
    rr.points(ptsArr);
    return std::vector<cv::Point2f>(ptsArr, ptsArr + 4);
}

static std::array<double, 5> FitRBoxFromPointsSliding(const std::vector<cv::Point2f>& pts) {
    const cv::RotatedRect rr = cv::minAreaRect(pts);
    return NormalizeRBoxLe90Sliding(
        static_cast<double>(rr.center.x),
        static_cast<double>(rr.center.y),
        static_cast<double>(rr.size.width),
        static_cast<double>(rr.size.height),
        static_cast<double>(rr.angle) * CV_PI / 180.0);
}

struct MinAreaGeomSliding final {
    std::array<double, 5> Rbox = { 0.0, 0.0, 0.0, 0.0, 0.0 };
    std::vector<cv::Point2f> Hull;
};

struct AlignedBinMaskSliding final {
    cv::Mat Mask;
    int X1 = 0;
    int Y1 = 0;
    int X2 = 0;
    int Y2 = 0;
    bool Valid = false;
};

static bool ExtractLocalMinAreaGeometrySliding(
    const Json& det,
    std::array<double, 5>& outRbox,
    std::vector<cv::Point2f>& outHull) {
    outHull.clear();
    if (!det.is_object() || IsRotatedDetJson(det)) return false;
    double bx = 0.0, by = 0.0, bwVal = 0.0, bhVal = 0.0;
    if (!TryReadBboxXywh(det, bx, by, bwVal, bhVal)) return false;
    bwVal = std::abs(bwVal);
    bhVal = std::abs(bhVal);
    if (bwVal <= 0.0 || bhVal <= 0.0) return false;

    cv::Mat srcMask;
    if (!TryDecodeDetMaskMatSliding(det, srcMask) || srcMask.empty()) return false;

    const int bw = std::max(1, static_cast<int>(std::llround(bwVal)));
    const int bh = std::max(1, static_cast<int>(std::llround(bhVal)));
    cv::Mat working;
    if (srcMask.rows != bh || srcMask.cols != bw) {
        cv::resize(srcMask, working, cv::Size(bw, bh), 0.0, 0.0, cv::INTER_LINEAR);
    } else {
        working = srcMask;
    }

    cv::Mat bin;
    cv::threshold(working, bin, 153.0, 255.0, cv::THRESH_BINARY);
    if (bin.type() != CV_8UC1) bin.convertTo(bin, CV_8UC1);

    const int kernelSize = std::min(2, std::min(bw, bh) / 30);
    static const cv::Mat kErodeKernel2x2 = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(2, 2));

    std::vector<cv::Point> ptsInt;
    if (kernelSize > 1) {
        // 2x2 腐蚀对 8 连通分量满足可分配性；腐蚀后仅剩单外轮廓且面积 > 100 时直接复用。
        cv::Mat eroded;
        cv::erode(bin, eroded, kErodeKernel2x2, cv::Point(-1, -1), 1);
        std::vector<std::vector<cv::Point>> erodedContours;
        cv::findContours(eroded, erodedContours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
        if (erodedContours.size() == 1 && cv::contourArea(erodedContours[0]) > 100.0) {
            ptsInt = std::move(erodedContours[0]);
        }
    }

    if (ptsInt.empty()) {
        std::vector<std::vector<cv::Point>> contours;
        cv::findContours(bin, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
        if (!contours.empty()) {
            size_t bestIdx = 0;
            double bestArea = cv::contourArea(contours[0]);
            double bestArc = cv::arcLength(contours[0], true);
            size_t bestLen = contours[0].size();
            for (size_t i = 1; i < contours.size(); i++) {
                const double a = cv::contourArea(contours[i]);
                const double arc = cv::arcLength(contours[i], true);
                const size_t len = contours[i].size();
                if (a > bestArea || (a == bestArea && (arc > bestArc || (arc == bestArc && len > bestLen)))) {
                    bestIdx = i;
                    bestArea = a;
                    bestArc = arc;
                    bestLen = len;
                }
            }
            const auto& largest = contours[bestIdx];
            if (kernelSize > 1 && bestArea > 100.0) {
                cv::Mat largestMask;
                if (contours.size() == 1) {
                    largestMask = bin;
                } else {
                    largestMask = cv::Mat::zeros(bh, bw, CV_8UC1);
                    cv::drawContours(largestMask, contours, static_cast<int>(bestIdx), cv::Scalar(255), cv::FILLED);
                }
                cv::Mat eroded;
                cv::erode(largestMask, eroded, kErodeKernel2x2, cv::Point(-1, -1), 1);
                std::vector<std::vector<cv::Point>> erodedContours;
                cv::findContours(eroded, erodedContours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
                if (!erodedContours.empty()) {
                    if (erodedContours.size() == 1) {
                        ptsInt = std::move(erodedContours[0]);
                    } else {
                        size_t totalPts = 0;
                        for (const auto& c : erodedContours) totalPts += c.size();
                        ptsInt.reserve(totalPts);
                        for (const auto& c : erodedContours) ptsInt.insert(ptsInt.end(), c.begin(), c.end());
                    }
                } else {
                    ptsInt = largest;
                }
            } else {
                ptsInt = largest;

            }
        } else {
            cv::Mat fallbackBin;
            cv::threshold(working, fallbackBin, 127.0, 255.0, cv::THRESH_BINARY);
            if (fallbackBin.type() != CV_8UC1) fallbackBin.convertTo(fallbackBin, CV_8UC1);
            std::vector<std::vector<cv::Point>> fbContours;
            cv::findContours(fallbackBin, fbContours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
            if (!fbContours.empty()) {
                if (fbContours.size() == 1) {
                    ptsInt = std::move(fbContours[0]);
                } else {
                    size_t totalPts = 0;
                    for (const auto& c : fbContours) totalPts += c.size();
                    ptsInt.reserve(totalPts);
                    for (const auto& c : fbContours) ptsInt.insert(ptsInt.end(), c.begin(), c.end());
                }
            }
        }
    }

    if (ptsInt.empty()) return false;

    std::vector<cv::Point> hullInt;
    cv::convexHull(ptsInt, hullInt, false, true);
    if (hullInt.empty()) return false;

    outHull.reserve(hullInt.size());
    for (const auto& p : hullInt) {
        outHull.emplace_back(static_cast<float>(bx + static_cast<double>(p.x)),
                             static_cast<float>(by + static_cast<double>(p.y)));
    }
    outRbox = FitRBoxFromPointsSliding(outHull);
    return true;
}

static bool ExtractGlobalMinAreaGeometrySliding(
    const Json& det,
    const std::vector<double>& tC2O,
    bool isPureTrans,
    MinAreaGeomSliding& outGeom) {
    outGeom = MinAreaGeomSliding();
    if (!det.is_object()) return false;

    const double tx = (tC2O.size() >= 6) ? tC2O[2] : 0.0;
    const double ty = (tC2O.size() >= 6) ? tC2O[5] : 0.0;

    std::array<double, 5> localRbox{};
    std::vector<cv::Point2f> localHull;
    if (ExtractLocalMinAreaGeometrySliding(det, localRbox, localHull)) {
        if (isPureTrans) {
            outGeom.Hull.reserve(localHull.size());
            for (const auto& p : localHull) {
                outGeom.Hull.emplace_back(static_cast<float>(static_cast<double>(p.x) + tx),
                                          static_cast<float>(static_cast<double>(p.y) + ty));
            }
            outGeom.Rbox = {
                localRbox[0] + tx,
                localRbox[1] + ty,
                localRbox[2],
                localRbox[3],
                localRbox[4]
            };
        } else {
            outGeom.Hull.reserve(localHull.size());
            for (const auto& p : localHull) {
                outGeom.Hull.push_back(TransformPoint2x3(tC2O, p));
            }
            outGeom.Rbox = TransformLocalRBoxToGlobalSliding(localRbox, tC2O);
        }
        return true;
    }

    if (!det.contains("bbox") || !det.at("bbox").is_array()) return false;
    const Json& bbox = det.at("bbox");
    if (bbox.size() < 4) return false;

    if (IsRotatedDetJson(det)) {
        double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0;
        if (!TryReadDoubleToken(bbox.at(0), cx) || !TryReadDoubleToken(bbox.at(1), cy) ||
            !TryReadDoubleToken(bbox.at(2), w) || !TryReadDoubleToken(bbox.at(3), h)) {
            return false;
        }
        const double ang = ReadAngleRad(det, bbox);
        outGeom.Rbox = TransformLocalRBoxToGlobalSliding({ cx, cy, std::abs(w), std::abs(h), ang }, tC2O);
        outGeom.Hull = RBoxCornersSliding(outGeom.Rbox);
        return true;
    }

    double x = 0.0, y = 0.0, w = 0.0, h = 0.0;
    if (!TryReadDoubleToken(bbox.at(0), x) || !TryReadDoubleToken(bbox.at(1), y) ||
        !TryReadDoubleToken(bbox.at(2), w) || !TryReadDoubleToken(bbox.at(3), h)) {
        return false;
    }
    outGeom.Hull = {
        TransformPoint2x3(tC2O, cv::Point2f(static_cast<float>(x), static_cast<float>(y))),
        TransformPoint2x3(tC2O, cv::Point2f(static_cast<float>(x + w), static_cast<float>(y))),
        TransformPoint2x3(tC2O, cv::Point2f(static_cast<float>(x + w), static_cast<float>(y + h))),
        TransformPoint2x3(tC2O, cv::Point2f(static_cast<float>(x), static_cast<float>(y + h)))
    };
    outGeom.Rbox = FitRBoxFromPointsSliding(outGeom.Hull);
    return true;
}

static Json BuildMinAreaRectOutputDetSliding(
    const Json& repDet,
    const std::array<double, 5>& rbox,
    const std::vector<double>* singleTransform = nullptr) {
    Json d2 = CloneDetForMergeOutput(repDet);
    d2.erase("mask_rle");
    d2.erase("_mask_identity");
    d2.erase("mask_array");
    d2.erase("mask");
    d2.erase("mask_min_area_rect");
    d2.erase("mask_area");
    if (singleTransform != nullptr) {
        TransformDetPolygonsAndPolyline(d2, *singleTransform);
    } else {
        InvalidateMergedLocalGeometriesSliding(d2);
    }
    d2["bbox"] = Json::array({ rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] });
    d2["with_bbox"] = true;
    d2["with_angle"] = true;
    d2["angle"] = rbox[4];
    d2["with_mask"] = false;
    d2["area"] = rbox[2] * rbox[3];

    Json meta = CloneMetadataForMergeOutput(repDet.value("metadata", Json::object()));
    meta["global_bbox"] = Json::array({ rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] });
    meta["is_rotated"] = true;
    meta["merge_mode"] = "min_area_rect";
    d2["metadata"] = std::move(meta);
    return d2;
}

/// pre_process/sliding_window, features/sliding_window
class SlidingWindowModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        (void)resultList;
        const std::vector<ModuleImage>& images = imageList;

        const int minSize = std::max(1, ReadInt("min_size", 1));
        const auto win = ReadInt2(Properties, "window_size", 640, 640);
        const auto ov = ReadInt2(Properties, "overlap", 0, 0);
        const int winW = std::max(minSize, win.first);
        const int winH = std::max(minSize, win.second);
        const int ovX = std::max(0, ov.first);
        const int ovY = std::max(0, ov.second);

        std::vector<ModuleImage> outImages;
        const bool emitResultEntries = IsCurrentOutputConnected(Context, 1);
        Json outResults = emitResultEntries ? Json::array() : Json();
        int outIndex = 0;

        for (size_t i = 0; i < images.size(); i++) {
            const ModuleImage& wrap = images[i];
            const cv::Mat& mat = wrap.ImageObject;
            if (mat.empty()) continue;

            const int H = mat.rows;
            const int W = mat.cols;
            const int smallW = std::min(winW, W);
            const int smallH = std::min(winH, H);

            int rowNum = 1;
            if (smallH < H) {
                const int effH = std::max(1, smallH - ovY);
                rowNum = H / effH;
                if (H % effH > 0) rowNum++;
            }
            int colNum = 1;
            if (smallW < W) {
                const int effW = std::max(1, smallW - ovX);
                colNum = W / effW;
                if (W % effW > 0) colNum++;
            }

            for (int r = 0; r < rowNum; r++) {
                for (int c = 0; c < colNum; c++) {
                    int startX = c * (smallW - ovX);
                    int startY = r * (smallH - ovY);
                    if (startX + smallW > W) startX = W - smallW;
                    if (startY + smallH > H) startY = H - smallH;
                    if (startX < 0) startX = 0;
                    if (startY < 0) startY = 0;

                    const int endX = startX + smallW;
                    const int endY = startY + smallH;
                    if ((endX - startX) < minSize || (endY - startY) < minSize) continue;

                    const cv::Rect rect(startX, startY, endX - startX, endY - startY);
                    // Use ROI view to avoid per-tile deep copy.
                    cv::Mat cropped = mat(rect);

                    const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                        ? wrap.TransformState
                        : TransformationState(W, H);
                    const std::vector<double> childA2x3 = { 1,0,-static_cast<double>(startX), 0,1,-static_cast<double>(startY) };
                    const TransformationState childState = parentState.DeriveChild(childA2x3, rect.width, rect.height);

                    ModuleImage::SlidingMetaInfo slidingMeta;
                    slidingMeta.Valid = true;
                    slidingMeta.GridX = c;
                    slidingMeta.GridY = r;
                    slidingMeta.GridCols = colNum;
                    slidingMeta.GridRows = rowNum;
                    slidingMeta.X = startX;
                    slidingMeta.Y = startY;
                    slidingMeta.W = rect.width;
                    slidingMeta.H = rect.height;

                    ModuleImage childWrap = wrap.DeriveCrop(cropped, childState);
                    childWrap.SlidingMeta = slidingMeta;
                    outImages.push_back(childWrap);

                    if (emitResultEntries) {
                        const Json extra = Json::object({{"sliding_meta", slidingMeta.ToJson()}});
                        outResults.push_back(MakeLocalResult(
                            outIndex, &outImages.back(), Json::array(), nullptr, wrap.OriginalIndex, &extra));
                        outIndex += 1;
                    }
                }
            }
        }

        GetFlowRelations()->RegisterImages(outImages);
        if (!emitResultEntries) outResults = Json::array();
        return ModuleIO(std::move(outImages), std::move(outResults), Json::array());
    }
};

struct WindowGeometrySliding final {
    MinAreaGeomSliding Rect;
    std::vector<cv::Point2f> Poly;
    std::array<double, 4> Aabb = { 0.0, 0.0, 0.0, 0.0 };
    bool IsRotated = false;
    bool HasMask = false;
    bool Valid = false;
};

static bool HasValidMaskPayloadSliding(const Json& det) {
    if (!det.is_object()) return false;
    if (det.contains("mask_rle") && det.at("mask_rle").is_object()) {
        const Json& mr = det.at("mask_rle");
        if (SafeJsonInt(mr, "width", 0) > 0 && SafeJsonInt(mr, "height", 0) > 0) return true;
        if (mr.contains("size") && mr.at("size").is_array() && mr.at("size").size() >= 2) {
            int s0 = 0, s1 = 0;
            try { s0 = mr.at("size").at(0).get<int>(); s1 = mr.at("size").at(1).get<int>(); } catch (...) {}
            if (s0 > 0 && s1 > 0) return true;
        }
    }
    if (det.contains("mask_array") && det.at("mask_array").is_array() && !det.at("mask_array").empty()) {
        const Json& row0 = det.at("mask_array").at(0);
        if (row0.is_array() && !row0.empty()) return true;
    }
    return false;
}

static std::array<double, 4> GetSlidingWindowGlobalRect(const ModuleImage& wrap) {
    // 滑窗偏移相对于父图，使用与检测框相同的逆变换回投四角。
    const auto& state = wrap.TransformState;
    const auto& size = state.OutputSize;
    const bool hasSize = size.size() >= 2 && size[0] > 0 && size[1] > 0;
    const double w = hasSize ? size[0] : (wrap.ImageObject.empty() ? state.OriginalWidth : wrap.ImageObject.cols);
    const double h = hasSize ? size[1] : (wrap.ImageObject.empty() ? state.OriginalHeight : wrap.ImageObject.rows);
    if (!std::isfinite(w) || !std::isfinite(h) || w <= 0.0 || h <= 0.0) return { 0.0, 0.0, 0.0, 0.0 };
    const std::vector<double> t = BuildTC2O(wrap.TransformState);
    const std::vector<cv::Point2f> corners = {
        TransformPoint2x3(t, cv::Point2f(0.0f, 0.0f)),
        TransformPoint2x3(t, cv::Point2f(static_cast<float>(w), 0.0f)),
        TransformPoint2x3(t, cv::Point2f(static_cast<float>(w), static_cast<float>(h))),
        TransformPoint2x3(t, cv::Point2f(0.0f, static_cast<float>(h)))
    };
    const std::array<double, 4> aabb = AabbFromPoints(corners);
    if (!std::isfinite(aabb[0]) || !std::isfinite(aabb[1]) || !std::isfinite(aabb[2]) || !std::isfinite(aabb[3])) {
        return { 0.0, 0.0, 0.0, 0.0 };
    }
    return aabb;
}

static bool ExtractWindowGeometrySlidingWithTransform(
    const Json& det,
    const std::vector<double>& T_c2o,
    WindowGeometrySliding& outGeom) {
    outGeom = WindowGeometrySliding();
    if (!det.is_object()) return false;
    SlidingMappedDet mapped;
    if (!TryMapDetToGlobalWithTransform(det, T_c2o, mapped, false)) return false;
    const bool isRot = IsRotatedDetJson(det);
    std::vector<cv::Point2f> poly;
    if (isRot && mapped.Det.contains("bbox") && mapped.Det.at("bbox").is_array() && mapped.Det.at("bbox").size() >= 5) {
        const Json& rb = mapped.Det.at("bbox");
        std::array<double, 5> rbox{};
        for (size_t k = 0; k < 5; k++) {
            if (!TryReadDoubleToken(rb.at(k), rbox[k]) || !std::isfinite(rbox[k])) return false;
        }
        poly = RBoxCornersSliding(rbox);
        outGeom.Aabb = AabbFromPoints(poly);
    } else {
        const auto& b = mapped.Aabb;
        for (double v : b) {
            if (!std::isfinite(v)) return false;
        }
        poly = {
            cv::Point2f(static_cast<float>(b[0]), static_cast<float>(b[1])),
            cv::Point2f(static_cast<float>(b[2]), static_cast<float>(b[1])),
            cv::Point2f(static_cast<float>(b[2]), static_cast<float>(b[3])),
            cv::Point2f(static_cast<float>(b[0]), static_cast<float>(b[3]))
        };
        outGeom.Aabb = b;
    }
    for (const auto& pt : poly) {
        if (!std::isfinite(pt.x) || !std::isfinite(pt.y)) return false;
    }
    outGeom.Poly = std::move(poly);
    outGeom.IsRotated = isRot;
    outGeom.HasMask = HasValidMaskPayloadSliding(det);
    outGeom.Valid = true;
    return true;
}

static void CollectSliceIndexTokenSliding(const Json& det, std::unordered_set<std::string>& seen, Json& sliceArr) {
    if (!det.is_object() || !det.contains("metadata") || !det.at("metadata").is_object()) return;
    const Json& meta = det.at("metadata");
    if (!meta.contains("slice_index") || meta.at("slice_index").is_null()) return;
    const Json& si = meta.at("slice_index");
    if (si.is_array() && si.empty()) return;
    const std::string key = si.dump();
    if (seen.insert(key).second) sliceArr.push_back(si);
}

static double ComputeIouPairInOverlapSliding(
    const WindowGeometrySliding& ga, const Json& da, int curIdx, int ia,
    const WindowGeometrySliding& gb, const Json& db, int nbIdx, int ib,
    double rx1, double ry1, double rx2, double ry2,
    int irx1, int iry1, int irx2, int iry2,
    const std::vector<cv::Point2f>& roiLocalPoly,
    std::unordered_map<int64_t, AlignedBinMaskSliding>& iouMaskCache) {
    const double cax1 = std::max(ga.Aabb[0], rx1);
    const double cay1 = std::max(ga.Aabb[1], ry1);
    const double cax2 = std::min(ga.Aabb[2], rx2);
    const double cay2 = std::min(ga.Aabb[3], ry2);
    if (cax2 <= cax1 || cay2 <= cay1) return 0.0;
    const double cbx1 = std::max(gb.Aabb[0], rx1);
    const double cby1 = std::max(gb.Aabb[1], ry1);
    const double cbx2 = std::min(gb.Aabb[2], rx2);
    const double cby2 = std::min(gb.Aabb[3], ry2);
    if (cbx2 <= cbx1 || cby2 <= cby1) return 0.0;
    if (cax2 <= cbx1 || cbx2 <= cax1 || cay2 <= cby1 || cby2 <= cay1) return 0.0;

    auto getBinMask = [&](int wIdx, int dIdx, const Json& detObj, const std::array<double, 4>& aabbG) -> const AlignedBinMaskSliding* {
        const int64_t key = PackWinDet(wIdx, dIdx);
        auto it = iouMaskCache.find(key);
        if (it != iouMaskCache.end()) {
            return it->second.Valid ? &it->second : nullptr;
        }
        AlignedBinMaskSliding entry;
        cv::Mat srcMask;
        if (TryDecodeDetMaskMatSliding(detObj, srcMask) && !srcMask.empty() &&
            std::isfinite(aabbG[0]) && std::isfinite(aabbG[1]) && std::isfinite(aabbG[2]) && std::isfinite(aabbG[3])) {
            try {
                const int x1i = RoundMidpointToEvenInt(aabbG[0]);
                const int y1i = RoundMidpointToEvenInt(aabbG[1]);
                const int x2i = RoundMidpointToEvenInt(aabbG[2]);
                const int y2i = RoundMidpointToEvenInt(aabbG[3]);
                const int bw = x2i - x1i;
                const int bh = y2i - y1i;
                if (bw > 0 && bh > 0) {
                    cv::Mat aligned;
                    if (srcMask.rows != bh || srcMask.cols != bw) {
                        cv::resize(srcMask, aligned, cv::Size(bw, bh), 0, 0, cv::INTER_LINEAR);
                    } else {
                        aligned = srcMask;
                    }
                    cv::Mat binM;
                    cv::threshold(aligned, binM, 127.0, 255.0, cv::THRESH_BINARY);
                    entry.Mask = std::move(binM);
                    entry.X1 = x1i;
                    entry.Y1 = y1i;
                    entry.X2 = x2i;
                    entry.Y2 = y2i;
                    entry.Valid = !entry.Mask.empty();
                }
            } catch (...) {
                entry = AlignedBinMaskSliding();
            }
        }
        auto ins = iouMaskCache.emplace(key, std::move(entry));
        return ins.first->second.Valid ? &ins.first->second : nullptr;
    };

    if (ga.HasMask && gb.HasMask) {
        const AlignedBinMaskSliding* ma = getBinMask(curIdx, ia, da, ga.Aabb);
        const AlignedBinMaskSliding* mb = getBinMask(nbIdx, ib, db, gb.Aabb);
        if (ma != nullptr && mb != nullptr) {
            const int arx1 = std::max(ma->X1, irx1);
            const int ary1 = std::max(ma->Y1, iry1);
            const int arx2 = std::min(ma->X2, irx2);
            const int ary2 = std::min(ma->Y2, iry2);
            const int brx1 = std::max(mb->X1, irx1);
            const int bry1 = std::max(mb->Y1, iry1);
            const int brx2 = std::min(mb->X2, irx2);
            const int bry2 = std::min(mb->Y2, iry2);
            if (arx2 <= arx1 || ary2 <= ary1 || brx2 <= brx1 || bry2 <= bry1) return 0.0;

            const cv::Mat subAr = ma->Mask(cv::Rect(arx1 - ma->X1, ary1 - ma->Y1, arx2 - arx1, ary2 - ary1));
            const cv::Mat subBr = mb->Mask(cv::Rect(brx1 - mb->X1, bry1 - mb->Y1, brx2 - brx1, bry2 - bry1));
            const int areaAr = cv::countNonZero(subAr);
            const int areaBr = cv::countNonZero(subBr);
            if (areaAr <= 0 || areaBr <= 0) return 0.0;

            const int ix1 = std::max(arx1, brx1);
            const int iy1 = std::max(ary1, bry1);
            const int ix2 = std::min(arx2, brx2);
            const int iy2 = std::min(ary2, bry2);
            int interPx = 0;
            if (ix2 > ix1 && iy2 > iy1) {
                const cv::Mat subA = ma->Mask(cv::Rect(ix1 - ma->X1, iy1 - ma->Y1, ix2 - ix1, iy2 - iy1));
                const cv::Mat subB = mb->Mask(cv::Rect(ix1 - mb->X1, iy1 - mb->Y1, ix2 - ix1, iy2 - iy1));
                cv::Mat ovMat;
                cv::bitwise_and(subA, subB, ovMat);
                interPx = cv::countNonZero(ovMat);
            }
            const int unionPx = areaAr + areaBr - interPx;
            return (unionPx > 0) ? (static_cast<double>(interPx) / static_cast<double>(unionPx)) : 0.0;
        }
    }

    if (ga.IsRotated || gb.IsRotated) {
        try {
            std::vector<cv::Point2f> paS(ga.Poly.size()), pbS(gb.Poly.size());
            for (size_t k = 0; k < ga.Poly.size(); k++) {
                paS[k] = cv::Point2f(ga.Poly[k].x - static_cast<float>(rx1), ga.Poly[k].y - static_cast<float>(ry1));
            }
            for (size_t k = 0; k < gb.Poly.size(); k++) {
                pbS[k] = cv::Point2f(gb.Poly[k].x - static_cast<float>(rx1), gb.Poly[k].y - static_cast<float>(ry1));
            }
            std::vector<cv::Point2f> clipA, clipB, interPoly;
            const double areaAr = static_cast<double>(cv::intersectConvexConvex(paS, roiLocalPoly, clipA));
            const double areaBr = static_cast<double>(cv::intersectConvexConvex(pbS, roiLocalPoly, clipB));
            if (areaAr > 0.0 && areaBr > 0.0 && clipA.size() >= 3 && clipB.size() >= 3) {
                const double interR = static_cast<double>(cv::intersectConvexConvex(clipA, clipB, interPoly));
                const double unionR = areaAr + areaBr - interR;
                return (unionR > 0.0) ? (interR / unionR) : 0.0;
            }
        } catch (...) {}
        return 0.0;
    }

    const double areaAr = (cax2 - cax1) * (cay2 - cay1);
    const double areaBr = (cbx2 - cbx1) * (cby2 - cby1);
    const double ix1 = std::max(cax1, cbx1);
    const double iy1 = std::max(cay1, cby1);
    const double ix2 = std::min(cax2, cbx2);
    const double iy2 = std::min(cay2, cby2);
    const double interR = std::max(0.0, ix2 - ix1) * std::max(0.0, iy2 - iy1);
    const double unionR = areaAr + areaBr - interR;
    return (unionR > 0.0) ? (interR / unionR) : 0.0;
}

/// pre_process/sliding_merge, features/sliding_merge（对齐 DlcvCsharpApi/SlidingMerge.cs）
static void AppendMinAreaGroupSliding(
    const std::vector<std::pair<int, int>>& members,
    const std::vector<ModuleImage>& wrappers,
    const std::vector<std::vector<Json>>& windowDets,
    const std::unordered_map<int, std::vector<WindowGeometrySliding>>& winGeoms,
    std::vector<Json>& outItems) {
    const Json* best = nullptr;
    double bestScore = -1.0, bestArea = -1.0;
    std::array<double, 5> box{};
    std::vector<cv::Point2f> points;
    std::unordered_set<std::string> seen;
    Json slices = Json::array();
    int bestWinIdx = -1;
    for (const auto& uid : members) {
        const auto& det = windowDets[uid.first][uid.second];
        const auto& geom = winGeoms.at(uid.first)[uid.second].Rect;
        double score = 0.0;
        (void)TryReadDoubleToken(det.contains("score") ? det.at("score") : Json(), score);
        const double area = geom.Rbox[2] * geom.Rbox[3];
        if (!best || score > bestScore || (score == bestScore && area > bestArea)) {
            best = &det;
            bestScore = score;
            bestArea = area;
            box = geom.Rbox;
            bestWinIdx = uid.first;
        }
        if (members.size() > 1) points.insert(points.end(), geom.Hull.begin(), geom.Hull.end());
        CollectSliceIndexTokenSliding(det, seen, slices);
    }
    if (!best) return;
    if (!points.empty()) box = FitRBoxFromPointsSliding(points);
    std::vector<double> singleTransform;
    if (members.size() == 1 && bestWinIdx >= 0 && static_cast<size_t>(bestWinIdx) < wrappers.size()) {
        singleTransform = BuildTC2O(wrappers[static_cast<size_t>(bestWinIdx)].TransformState);
    }
    Json result = BuildMinAreaRectOutputDetSliding(
        *best,
        box,
        singleTransform.empty() ? nullptr : &singleTransform);
    if (!slices.empty()) result["metadata"]["slice_index"] = std::move(slices);
    outItems.push_back(std::move(result));
}

class SlidingMergeModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json emptyResults = Json::array();
        const Json& inResults = resultList.is_array() ? resultList : emptyResults;
        return ProcessCore(imageList, inResults, nullptr);
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        const Json emptyResults = Json::array();
        const bool hasOwned = resultList.is_array();
        const Json& inResults = hasOwned ? resultList : emptyResults;
        return ProcessCore(imageList, inResults, hasOwned ? &resultList : nullptr);
    }

private:
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, const Json& inResults, Json* ownedResults) {
        const std::vector<ModuleImage>& wrappers = imageList;
        if (wrappers.empty()) {
            if (ownedResults != nullptr) {
                return ModuleIO(std::vector<ModuleImage>(), std::move(*ownedResults), Json::array());
            }
            return ModuleIO(std::vector<ModuleImage>(), inResults, Json::array());
        }

        const double iouThRaw = ReadDouble("iou_threshold", 0.2);
        const double iouTh = std::isfinite(iouThRaw) ? std::max(0.0, iouThRaw) : 0.2;
        const bool minRect = NormalizeTaskType(ReadString("merge_mode", "bbox")) == "min_area_rect";
        const bool mergeByCategory = ReadBool("merge_by_category", true);
        const bool dedupResults = ReadBool("dedup_results", true);

        auto relations = GetFlowRelations();
        relations->RegisterImages(wrappers);
        const ChannelMatcher matcher(wrappers, relations);
        const bool hasAnyId = matcher.HasAnyIdMatch(inResults);

        const int nWin = static_cast<int>(wrappers.size());
        std::vector<std::vector<Json>> windowDets(static_cast<size_t>(nWin));
        std::unordered_map<int, ModuleImage::SlidingMetaInfo> indexToSlidingMeta;
        Json otherResults = Json::array();

        Json::array_t* mutableInArr = (ownedResults != nullptr && ownedResults->is_array())
            ? &ownedResults->get_ref<Json::array_t&>() : nullptr;

        for (size_t entryIdx = 0; entryIdx < inResults.size(); ++entryIdx) {
            const Json& token = inResults.at(entryIdx);
            if (!token.is_object()) {
                otherResults.push_back(mutableInArr ? std::move((*mutableInArr)[entryIdx]) : token);
                continue;
            }
            const Json& entry = token;
            if (entry.value("type", "") != "local") {
                otherResults.push_back(mutableInArr ? std::move((*mutableInArr)[entryIdx]) : token);
                continue;
            }
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
            const Json& dets = entry.at("sample_results");

            const bool isFiltered = matcher.IsFilteredOther(entry, hasAnyId);
            ChannelMatchOptions opts;
            opts.StrictId = isFiltered;
            opts.PreferTransform = true;
            opts.TransformExclusive = true;
            opts.IndexExclusive = true;
            opts.FoldIndices = false;
            opts.AllowOriginFallback = !hasAnyId;

            const std::vector<int> positions = matcher.MatchPositions(entry, opts);
            if (!positions.empty()) {
                if (mutableInArr != nullptr && positions.size() == 1) {
                    const int pos = positions[0];
                    if (pos >= 0 && pos < nWin) {
                        auto& list = windowDets[static_cast<size_t>(pos)];
                        auto& mutableDets = (*mutableInArr)[entryIdx]["sample_results"].get_ref<Json::array_t&>();
                        for (auto& s : mutableDets) {
                            if (s.is_object()) list.push_back(std::move(s));
                        }
                    }
                } else {
                    for (int pos : positions) {
                        if (pos < 0 || pos >= nWin) continue;
                        auto& list = windowDets[static_cast<size_t>(pos)];
                        for (const auto& s : dets) {
                            if (s.is_object()) list.push_back(s);
                        }
                    }
                }
                continue;
            }

            const bool hasAnyKey = ParseEntryImageId(entry) > 0 ||
                (entry.contains("transform") && entry.at("transform").is_object() && !entry.at("transform").empty()) ||
                ParseEntryIndex(entry, -1) >= 0 ||
                ParseEntryOriginIndex(entry, -1) >= 0;
            if (!hasAnyKey) {
                otherResults.push_back(mutableInArr ? std::move((*mutableInArr)[entryIdx]) : token);
            }
        }

        bool hasSlidingMeta = false;
        for (int i = 0; i < nWin; i++) {
            const ModuleImage::SlidingMetaInfo& sm = wrappers[static_cast<size_t>(i)].SlidingMeta;
            int gx = 0, gy = 0;
            if (TryGetGridFromSlidingMeta(sm, gx, gy)) {
                hasSlidingMeta = true;
                indexToSlidingMeta[i] = sm;
            }
        }

        std::map<int, ModuleImage> originIdxToImgwrap;
        for (const auto& wrap : wrappers) {
            if (wrap.ImageObject.empty() && wrap.OriginalImage.empty()) continue;
            const cv::Mat originMat = wrap.OriginalImage.empty() ? wrap.ImageObject : wrap.OriginalImage;
            if (originMat.empty()) continue;
            const int oi = wrap.OriginalIndex;
            if (originIdxToImgwrap.find(oi) == originIdxToImgwrap.end()) {
                TransformationState st(originMat.cols, originMat.rows);
                const std::int64_t inheritedTarget = (wrap.ParentImageId > 0)
                    ? relations->ResolveTargetId(wrap.ParentImageId)
                    : 0;
                originIdxToImgwrap.emplace(
                    oi, ModuleImage(originMat, originMat, st, oi, std::string(), 0, inheritedTarget));
            }
        }

        auto appendGlobalForWindow = [&](int winIdx, std::vector<Json>& outItems) {
            const ModuleImage& wrap = wrappers[static_cast<size_t>(winIdx)];
            const auto& dets = windowDets[static_cast<size_t>(winIdx)];
            if (dets.empty()) return;
            const std::vector<double> tC2O = BuildTC2O(wrap.TransformState);
            const bool isPureTrans = minRect && IsPureTranslation2x3Sliding(tC2O);
            for (const auto& det : dets) {
                if (minRect) {
                    MinAreaGeomSliding geom;
                    if (ExtractGlobalMinAreaGeometrySliding(det, tC2O, isPureTrans, geom)) {
                        outItems.push_back(BuildMinAreaRectOutputDetSliding(det, geom.Rbox, &tC2O));
                    }
                    continue;
                }
                SlidingMappedDet mapped;
                if (!TryMapDetToGlobalWithTransform(det, tC2O, mapped, true)) continue;
                outItems.push_back(std::move(mapped.Det));
            }
        };

        auto buildOutput = [&](std::unordered_map<int, std::vector<Json>>& originIdxToItems) {
            std::vector<ModuleImage> outImages;
            outImages.reserve(originIdxToImgwrap.size());
            Json outRes = Json::array();
            outRes.get_ref<Json::array_t&>().reserve(originIdxToImgwrap.size() + otherResults.size());
            const Json nullTransform = Json();
            int outIdx = 0;
            for (const auto& kv : originIdxToImgwrap) {
                outImages.push_back(kv.second);
                Json samples = Json::array();
                auto it = originIdxToItems.find(kv.first);
                if (it != originIdxToItems.end()) {
                    auto& sampleArr = samples.get_ref<Json::array_t&>();
                    sampleArr.reserve(it->second.size());
                    for (auto& item : it->second) {
                        sampleArr.push_back(std::move(item));
                    }
                }
                outRes.push_back(MakeLocalResult(
                    outIdx, &outImages.back(), std::move(samples), &nullTransform, kv.first));
                outIdx += 1;
            }
            relations->RegisterImages(outImages);
            for (auto& t : otherResults) outRes.push_back(std::move(t));
            return ModuleIO(std::move(outImages), std::move(outRes), Json::array());
        };

        if (!dedupResults || !hasSlidingMeta) {
            std::unordered_map<int, std::vector<Json>> originIdxToItems;
            for (int i = 0; i < nWin; i++) {
                const int oi = wrappers[static_cast<size_t>(i)].OriginalIndex;
                appendGlobalForWindow(i, originIdxToItems[oi]);
            }
            return buildOutput(originIdxToItems);
        }

        std::unordered_map<int, std::vector<int>> groups;
        for (int i = 0; i < nWin; i++) {
            groups[wrappers[static_cast<size_t>(i)].OriginalIndex].push_back(i);
        }

        std::unordered_map<int, std::vector<Json>> originIdxToItems;

        for (const auto& g : groups) {
            const std::vector<int>& idxList = g.second;
            if (idxList.empty()) continue;
            if (idxList.size() == 1) {
                const int onlyIdx = idxList.front();
                appendGlobalForWindow(onlyIdx, originIdxToItems[g.first]);
                continue;
            }

            std::map<std::pair<int, int>, int> gridToIdx;
            for (int idx : idxList) {
                auto itMeta = indexToSlidingMeta.find(idx);
                if (itMeta == indexToSlidingMeta.end()) continue;
                int gx = 0, gy = 0;
                if (!TryGetGridFromSlidingMeta(itMeta->second, gx, gy)) continue;
                gridToIdx[{gx, gy}] = idx;
            }

            UnionFindPairs uf;
            std::unordered_map<int, std::array<double, 4>> winRects;
            std::unordered_map<int, std::vector<WindowGeometrySliding>> winGeoms;
            winRects.reserve(idxList.size());
            winGeoms.reserve(idxList.size());
            for (int idx : idxList) {
                const ModuleImage& wrap = wrappers[static_cast<size_t>(idx)];
                winRects[idx] = GetSlidingWindowGlobalRect(wrap);
                const auto& detsW = windowDets[static_cast<size_t>(idx)];
                const std::vector<double> transform = BuildTC2O(wrap.TransformState);
                const bool translation = minRect && IsPureTranslation2x3Sliding(transform);
                std::vector<WindowGeometrySliding> geomsW(detsW.size());
                for (size_t j = 0; j < detsW.size(); j++) {
                    auto& geom = geomsW[j];
                    if (!ExtractWindowGeometrySlidingWithTransform(detsW[j], transform, geom)) continue;
                    if (minRect) {
                        geom.Valid = ExtractGlobalMinAreaGeometrySliding(detsW[j], transform, translation, geom.Rect);
                    }
                }
                winGeoms[idx] = std::move(geomsW);
            }

            struct IouEdgeSliding final {
                double Iou = 0.0;
                int WinA = 0;
                int DetA = 0;
                int WinB = 0;
                int DetB = 0;
            };
            std::vector<IouEdgeSliding> iouEdges;
            std::unordered_map<int64_t, AlignedBinMaskSliding> iouMaskCache;
            std::vector<int> activeA;
            std::vector<int> activeB;

            for (const auto& kv : gridToIdx) {
                const int gx = kv.first.first;
                const int gy = kv.first.second;
                const int curIdx = kv.second;
                const auto& detsA = windowDets[static_cast<size_t>(curIdx)];
                const auto& geomsA = winGeoms.at(curIdx);
                if (detsA.empty()) continue;
                const auto& rA = winRects.at(curIdx);

                const std::array<std::pair<int, int>, 2> nbs = { std::make_pair(gx + 1, gy), std::make_pair(gx, gy + 1) };
                for (const auto& nbKey : nbs) {
                    auto itNb = gridToIdx.find(nbKey);
                    if (itNb == gridToIdx.end()) continue;
                    const int nbIdx = itNb->second;
                    const auto& detsB = windowDets[static_cast<size_t>(nbIdx)];
                    const auto& geomsB = winGeoms.at(nbIdx);
                    if (detsB.empty()) continue;
                    const auto& rB = winRects.at(nbIdx);

                    const double rx1 = std::max(rA[0], rB[0]);
                    const double ry1 = std::max(rA[1], rB[1]);
                    const double rx2 = std::min(rA[2], rB[2]);
                    const double ry2 = std::min(rA[3], rB[3]);
                    if (!std::isfinite(rx1) || !std::isfinite(ry1) || !std::isfinite(rx2) || !std::isfinite(ry2) ||
                        !(rx2 > rx1 && ry2 > ry1)) {
                        continue;
                    }

                    activeA.clear();
                    for (int ia = 0; ia < static_cast<int>(detsA.size()); ++ia) {
                        const auto& ga = geomsA[static_cast<size_t>(ia)];
                        if (!ga.Valid) continue;
                        if (std::min(ga.Aabb[2], rx2) > std::max(ga.Aabb[0], rx1) &&
                            std::min(ga.Aabb[3], ry2) > std::max(ga.Aabb[1], ry1)) {
                            activeA.push_back(ia);
                        }
                    }
                    if (activeA.empty()) continue;

                    activeB.clear();
                    for (int ib = 0; ib < static_cast<int>(detsB.size()); ++ib) {
                        const auto& gb = geomsB[static_cast<size_t>(ib)];
                        if (!gb.Valid) continue;
                        if (std::min(gb.Aabb[2], rx2) > std::max(gb.Aabb[0], rx1) &&
                            std::min(gb.Aabb[3], ry2) > std::max(gb.Aabb[1], ry1)) {
                            activeB.push_back(ib);
                        }
                    }
                    if (activeB.empty()) continue;

                    const int irx1 = RoundMidpointToEvenInt(rx1);
                    const int iry1 = RoundMidpointToEvenInt(ry1);
                    const int irx2 = RoundMidpointToEvenInt(rx2);
                    const int iry2 = RoundMidpointToEvenInt(ry2);
                    const float rwF = static_cast<float>(rx2 - rx1);
                    const float rhF = static_cast<float>(ry2 - ry1);
                    const std::vector<cv::Point2f> roiLocalPoly = {
                        cv::Point2f(0.0f, 0.0f),
                        cv::Point2f(rwF, 0.0f),
                        cv::Point2f(rwF, rhF),
                        cv::Point2f(0.0f, rhF)
                    };

                    for (int ia : activeA) {
                        for (int ib : activeB) {
                            if (mergeByCategory && !SameCategoryJson(detsA[static_cast<size_t>(ia)], detsB[static_cast<size_t>(ib)])) {
                                continue;
                            }
                            const double iouVal = ComputeIouPairInOverlapSliding(
                                geomsA[static_cast<size_t>(ia)], detsA[static_cast<size_t>(ia)], curIdx, ia,
                                geomsB[static_cast<size_t>(ib)], detsB[static_cast<size_t>(ib)], nbIdx, ib,
                                rx1, ry1, rx2, ry2, irx1, iry1, irx2, iry2, roiLocalPoly, iouMaskCache);
                            if (iouVal > iouTh) {
                                iouEdges.push_back(IouEdgeSliding{ iouVal, curIdx, ia, nbIdx, ib });
                            }
                        }
                    }
                }
            }

            std::sort(iouEdges.begin(), iouEdges.end(), [](const IouEdgeSliding& a, const IouEdgeSliding& b) {
                if (a.Iou != b.Iou) return a.Iou > b.Iou;
                if (a.WinA != b.WinA) return a.WinA < b.WinA;
                if (a.DetA != b.DetA) return a.DetA < b.DetA;
                if (a.WinB != b.WinB) return a.WinB < b.WinB;
                return a.DetB < b.DetB;
            });
            for (const auto& edge : iouEdges) {
                (void)uf.UnionIfDisjointWindows(PackWinDet(edge.WinA, edge.DetA), PackWinDet(edge.WinB, edge.DetB));
            }

            std::unordered_map<int64_t, std::vector<std::pair<int, int>>> rootToMembers;
            std::vector<int64_t> rootsInOrder;
            for (int idx : idxList) {
                const auto& geomsW = winGeoms.at(idx);
                for (int j = 0; j < static_cast<int>(geomsW.size()); j++) {
                    if (!geomsW[static_cast<size_t>(j)].Valid) continue;
                    const int64_t key = PackWinDet(idx, j);
                    uf.Add(key);
                    const int64_t root = uf.Find(key);
                    auto inserted = rootToMembers.emplace(root, std::vector<std::pair<int, int>>());
                    if (inserted.second) rootsInOrder.push_back(root);
                    inserted.first->second.push_back({ idx, j });
                }
            }

            std::vector<Json>& outItems = originIdxToItems[g.first];
            for (const int64_t root : rootsInOrder) {
                const auto& members = rootToMembers.at(root);
                if (minRect) {
                    AppendMinAreaGroupSliding(members, wrappers, windowDets, winGeoms, outItems);
                    continue;
                }
                bool hasAnyMask = false;
                bool hasAnyRot = false;
                for (const auto& uid : members) {
                    const auto& gm = winGeoms.at(uid.first)[static_cast<size_t>(uid.second)];
                    if (gm.HasMask) hasAnyMask = true;
                    if (gm.IsRotated) hasAnyRot = true;
                }
                if (!hasAnyMask && hasAnyRot) {
                    std::pair<int, int> bestUid{ -1, -1 };
                    double bestScore = -1.0;
                    std::vector<cv::Point2f> memberPts;
                    std::unordered_set<std::string> sliceSeen;
                    Json sliceArr = Json::array();
                    for (const auto& uid : members) {
                        const Json& d = windowDets[static_cast<size_t>(uid.first)][static_cast<size_t>(uid.second)];
                        const auto& gm = winGeoms.at(uid.first)[static_cast<size_t>(uid.second)];
                        memberPts.insert(memberPts.end(), gm.Poly.begin(), gm.Poly.end());
                        double sc = 0.0;
                        (void)TryReadDoubleToken(d.contains("score") ? d.at("score") : Json(), sc);
                        if (bestUid.first < 0 || sc > bestScore) {
                            bestScore = sc;
                            bestUid = uid;
                        }
                        CollectSliceIndexTokenSliding(d, sliceSeen, sliceArr);
                    }
                    if (bestUid.first < 0 || memberPts.empty()) continue;
                    const Json& repDet = windowDets[static_cast<size_t>(bestUid.first)][static_cast<size_t>(bestUid.second)];
                    SlidingMappedDet singleMapped;
                    Json outRot = Json::object();
                    if (members.size() == 1 && TryMapDetToGlobal(repDet, wrappers[static_cast<size_t>(bestUid.first)], singleMapped)) {
                        outRot = std::move(singleMapped.Det);
                    } else {
                        const std::array<double, 5> rbox = FitRBoxFromPointsSliding(memberPts);
                        outRot = CloneDetForMergeOutput(repDet);
                        outRot.erase("mask_rle");
                        outRot.erase("_mask_identity");
                        outRot.erase("mask_array");
                        outRot.erase("mask");
                        InvalidateMergedLocalGeometriesSliding(outRot);
                        outRot["bbox"] = Json::array({ rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] });
                        outRot["with_bbox"] = true;
                        outRot["with_angle"] = true;
                        outRot["angle"] = rbox[4];
                        outRot["with_mask"] = false;
                        outRot["area"] = rbox[2] * rbox[3];
                    }
                    Json meta = CloneMetadataForMergeOutput(outRot.value("metadata", Json::object()));
                    if (outRot.contains("bbox") && outRot.at("bbox").is_array()) {
                        meta["global_bbox"] = outRot.at("bbox");
                    }
                    meta["is_rotated"] = true;
                    if (!sliceArr.empty()) meta["slice_index"] = sliceArr;
                    outRot["metadata"] = std::move(meta);
                    outItems.push_back(std::move(outRot));
                    continue;
                }

                std::array<double, 4> unionAabb{ 0, 0, 0, 0 };
                bool hasUnion = false;
                bool hasBestScore = false;
                double mergedScore = 0.0;
                const Json* seedDet = nullptr;
                const Json* bestScoreDet = nullptr;
                std::vector<MaskPlacementSliding> maskPlacements;
                std::unordered_set<std::string> sliceSeen;
                Json sliceArr = Json::array();

                for (const auto& uid : members) {
                    const Json& det = windowDets[static_cast<size_t>(uid.first)][static_cast<size_t>(uid.second)];
                    const auto& aabb = winGeoms.at(uid.first)[static_cast<size_t>(uid.second)].Aabb;
                    if (seedDet == nullptr) seedDet = &det;
                    unionAabb = hasUnion ? CombineAabbPair(unionAabb, aabb) : aabb;
                    hasUnion = true;
                    double sc = 0.0;
                    (void)TryReadDoubleToken(det.contains("score") ? det.at("score") : Json(), sc);
                    if (!hasBestScore || sc > mergedScore) {
                        hasBestScore = true;
                        mergedScore = sc;
                        bestScoreDet = &det;
                    }
                    if (HasValidMaskPayloadSliding(det)) maskPlacements.push_back(MaskPlacementSliding{ det, aabb });
                    CollectSliceIndexTokenSliding(det, sliceSeen, sliceArr);
                }
                if (!hasUnion || seedDet == nullptr || !seedDet->is_object()) continue;
                const Json& catDet = (bestScoreDet != nullptr && bestScoreDet->is_object()) ? *bestScoreDet : *seedDet;
                Json mergedMaskRle = BuildMergedMaskRlePlacements(maskPlacements, unionAabb);
                const bool hasMergedRle = mergedMaskRle.is_object();
                Json merged = MappedAabbDetForMerge(*seedDet, unionAabb, true);
                if (members.size() == 1) {
                    const auto& singleWrap = wrappers[static_cast<size_t>(members[0].first)];
                    TransformDetPolygonsAndPolyline(merged, BuildTC2O(singleWrap.TransformState));
                } else {
                    InvalidateMergedLocalGeometriesSliding(merged);
                }
                merged.erase("mask_min_area_rect");
                merged["score"] = mergedScore;
                try { if (catDet.contains("category_id")) merged["category_id"] = catDet.at("category_id"); } catch (...) {}
                try { merged["category_name"] = catDet.value("category_name", std::string()); } catch (...) {}
                if (hasMergedRle) {
                    merged["with_mask"] = true;
                    const double maskArea = CalculateMaskArea(mergedMaskRle);
                    merged["area"] = maskArea;
                    if (merged.contains("mask_area")) merged["mask_area"] = maskArea;
                    merged["mask_rle"] = std::move(mergedMaskRle);
                    merged.erase("_mask_identity");
                    merged.erase("mask_array");
                } else {
                    merged["with_mask"] = false;
                    merged.erase("mask_area");
                    merged.erase("mask_rle");
                    merged.erase("_mask_identity");
                    merged.erase("mask_array");
                }
                if (!merged.contains("metadata") || !merged["metadata"].is_object()) merged["metadata"] = Json::object();
                merged["metadata"]["merge_mode"] = hasMergedRle ? "mask_union" : "bbox_union";
                if (!sliceArr.empty()) merged["metadata"]["slice_index"] = sliceArr;
                outItems.push_back(std::move(merged));
            }
        }

        return buildOutput(originIdxToItems);
    }
};

// 注册
DLCV_FLOW_REGISTER_MODULE("pre_process/sliding_window", SlidingWindowModule)
DLCV_FLOW_REGISTER_MODULE("features/sliding_window", SlidingWindowModule)
DLCV_FLOW_REGISTER_MODULE("post_process/sliding_merge", SlidingMergeModule)
DLCV_FLOW_REGISTER_MODULE("pre_process/sliding_merge", SlidingMergeModule)
DLCV_FLOW_REGISTER_MODULE("features/sliding_merge", SlidingMergeModule)

} // namespace flow
} // namespace dlcv_infer

