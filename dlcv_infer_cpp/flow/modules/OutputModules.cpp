#include "flow/BaseModule.h"
#include "flow/FlowPayloadTypes.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/FlowPlatformUtils.h"
#include "flow/utils/MaskRleUtils.h"
#include "flow/utils/ResultPolygon.h"

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cmath>
#include <cstdio>
#include <ctime>
#include <limits>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#endif

#include "opencv2/imgcodecs.hpp"
#include "opencv2/imgproc.hpp"

#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

static std::string NowTimestamp() {
    using namespace std::chrono;
    const auto now = system_clock::now();
    const auto t = system_clock::to_time_t(now);
    std::tm tm{};
#ifdef _WIN32
    localtime_s(&tm, &t);
#else
    localtime_r(&t, &tm);
#endif
    char buf[64] = {0};
    std::snprintf(buf, sizeof(buf), "%04d%02d%02d_%02d%02d%02d",
                  tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday,
                  tm.tm_hour, tm.tm_min, tm.tm_sec);
    return std::string(buf);
}

static std::string GetFileNameWithoutExt(const std::string& path) {
    size_t pos = path.find_last_of("\\/");
    std::string name = (pos == std::string::npos) ? path : path.substr(pos + 1);
    size_t dot = name.find_last_of('.');
    if (dot == std::string::npos) return name;
    return name.substr(0, dot);
}

static std::vector<double> BuildTC2O(const TransformationState& st) {
    // T_c2o = Inverse(AffineMatrix2x3), where AffineMatrix2x3 is Original -> Current
    if (st.AffineMatrix2x3.size() != 6) return {1,0,0, 0,1,0};
    return TransformationState::Inverse2x3(st.AffineMatrix2x3);
}

static std::vector<cv::Point2f> TransformPoints2x3(const std::vector<double>& T, const std::vector<cv::Point2f>& pts) {
    std::vector<cv::Point2f> out;
    out.reserve(pts.size());
    const double a = (T.size() >= 6) ? T[0] : 1.0;
    const double b = (T.size() >= 6) ? T[1] : 0.0;
    const double tx = (T.size() >= 6) ? T[2] : 0.0;
    const double c = (T.size() >= 6) ? T[3] : 0.0;
    const double d = (T.size() >= 6) ? T[4] : 1.0;
    const double ty = (T.size() >= 6) ? T[5] : 0.0;
    for (const auto& p : pts) {
        const double x = p.x;
        const double y = p.y;
        const double nx = a * x + b * y + tx;
        const double ny = c * x + d * y + ty;
        out.emplace_back(static_cast<float>(nx), static_cast<float>(ny));
    }
    return out;
}

static Json AABBFromPoly(const std::vector<cv::Point2f>& poly) {
    if (poly.empty()) return Json::array({0,0,0,0});
    float minx = poly[0].x, miny = poly[0].y, maxx = poly[0].x, maxy = poly[0].y;
    for (const auto& p : poly) {
        minx = std::min(minx, p.x);
        miny = std::min(miny, p.y);
        maxx = std::max(maxx, p.x);
        maxy = std::max(maxy, p.y);
    }
    const int x1 = static_cast<int>(std::floor(minx));
    const int y1 = static_cast<int>(std::floor(miny));
    const int x2 = static_cast<int>(std::ceil(maxx));
    const int y2 = static_cast<int>(std::ceil(maxy));
    return Json::array({ x1, y1, x2, y2 });
}

static Json RBoxValuesLocalToGlobal(double cx, double cy, double w, double h, double ang, const std::vector<double>& T) {
    const double l00 = (T.size() >= 6) ? T[0] : 1.0;
    const double l01 = (T.size() >= 6) ? T[1] : 0.0;
    const double l10 = (T.size() >= 6) ? T[3] : 0.0;
    const double l11 = (T.size() >= 6) ? T[4] : 1.0;

    const double ncx = l00 * cx + l01 * cy + ((T.size() >= 6) ? T[2] : 0.0);
    const double ncy = l10 * cx + l11 * cy + ((T.size() >= 6) ? T[5] : 0.0);

    // 常见场景：仅平移/等比缩放（无旋转剪切），直接走轻量路径。
    if (std::abs(l01) < 1e-9 && std::abs(l10) < 1e-9 && l00 > 0.0 && l11 > 0.0) {
        return Json::array({ ncx, ncy, w * l00, h * l11, ang });
    }

    const double c = std::cos(ang);
    const double s = std::sin(ang);
    // unit vectors
    const double ux = c, uy = s;
    const double vx = -s, vy = c;
    // transformed axes
    const double tux_x = l00 * ux + l01 * uy;
    const double tux_y = l10 * ux + l11 * uy;
    const double tvx_x = l00 * vx + l01 * vy;
    const double tvx_y = l10 * vx + l11 * vy;
    const double scale_w = std::sqrt(tux_x * tux_x + tux_y * tux_y);
    const double scale_h = std::sqrt(tvx_x * tvx_x + tvx_y * tvx_y);
    const double nw = w * scale_w;
    const double nh = h * scale_h;
    const double nang = std::atan2(tux_y, tux_x);

    return Json::array({ ncx, ncy, nw, nh, nang });
}

static std::uint64_t GetCurrentOutputMask(const ExecutionContext* ctx) {
    if (ctx == nullptr) return std::numeric_limits<std::uint64_t>::max();
    try {
        return ctx->Get<std::uint64_t>(
            "__graph_current_output_mask",
            std::numeric_limits<std::uint64_t>::max());
    } catch (...) {
        return std::numeric_limits<std::uint64_t>::max();
    }
}

static bool HasCurrentNodeOutputConsumer(const ExecutionContext* ctx) {
    const std::uint64_t mask = GetCurrentOutputMask(ctx);
    return mask != 0;
}

/// output/save_image
class SaveImageModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json emptyResults = Json::array();
        const Json& results = resultList.is_array() ? resultList : emptyResults;

        std::string saveDir = ReadString("save_path", std::string());
        std::string suffix = ReadString("suffix", std::string("_out"));
        std::string fmt = ReadString("format", std::string("png"));
        const bool saveAffineImage = ReadBool("save_affine_img", true);
        if (!saveDir.empty()) {
            try { EnsureDirExists(saveDir); } catch (...) {}
        }

        const ChannelMatcher matcher = MatchChannel(images);
        const bool hasAnyId = matcher.HasAnyIdMatch(results);
        std::vector<std::string> baseNameByImage(images.size());
        ChannelMatchOptions nameOpts;
        nameOpts.StrictId = hasAnyId;
        nameOpts.AllowOriginFallback = !hasAnyId;
        for (const auto& r : results) {
            if (!r.is_object() || !r.contains("filename") || !r.at("filename").is_string()) continue;
            const std::string fn = GetFileNameWithoutExt(r.at("filename").get<std::string>());
            if (fn.empty()) continue;
            const int pos = matcher.MatchPos(r, nameOpts);
            if (pos >= 0 && static_cast<size_t>(pos) < images.size() && baseNameByImage[static_cast<size_t>(pos)].empty()) {
                baseNameByImage[static_cast<size_t>(pos)] = fn;
            }
        }

        for (size_t i = 0; i < images.size(); i++) {
            const cv::Mat& mat = saveAffineImage && !images[i].AffineImage.empty()
                ? images[i].AffineImage
                : images[i].ImageObject;
            if (mat.empty()) continue;

            std::string baseName = baseNameByImage[i];
            if (baseName.empty()) baseName = NowTimestamp();

            const std::string fileName = baseName + suffix + "." + (fmt.empty() ? "png" : fmt);
            if (!saveDir.empty()) {
                const std::string full = JoinPath(saveDir, fileName);
                try {
                    const int ch = mat.channels();
                    if (ch == 4) {
                        cv::Mat bgr;
                        cv::cvtColor(mat, bgr, cv::COLOR_RGBA2BGR);
                        cv::imwrite(full, bgr);
                    } else if (ch == 1) {
                        cv::Mat bgr;
                        cv::cvtColor(mat, bgr, cv::COLOR_GRAY2BGR);
                        cv::imwrite(full, bgr);
                    } else {
                        cv::Mat bgr;
                        cv::cvtColor(mat, bgr, cv::COLOR_RGB2BGR);
                        cv::imwrite(full, bgr);
                    }
                } catch (...) {
                }
            }
        }

        return ModuleIO(images, results, Json::array());
    }
};

/// output/preview
class PreviewModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        if (!ReadBool("show_affine_img", true)) {
            return ModuleIO(imageList, resultList.is_array() ? resultList : Json::array(), Json::array());
        }
        std::vector<ModuleImage> previewImages = imageList;
        for (auto& image : previewImages) {
            if (!image.AffineImage.empty()) image.ImageObject = image.AffineImage;
        }
        return ModuleIO(std::move(previewImages), resultList.is_array() ? resultList : Json::array(), Json::array());
    }
};

/// output/return_json
static bool CanUseAlignedFastPath(const std::vector<ModuleImage>& images, const Json& results) {
    if (!results.is_array()) return false;
    if (images.empty() || images.size() != results.size()) return false;

    for (size_t i = 0; i < results.size(); i++) {
        const auto& entry = results.at(i);
        if (!entry.is_object()) return false;
        if (!entry.contains("type") || !entry.at("type").is_string()) return false;
        if (entry.at("type").get<std::string>() != "local") return false;
        const std::int64_t eid = ParseEntryImageId(entry);
        if (eid > 0) {
            if (images[i].ImageId != eid && images[i].TargetId != eid) return false;
        } else {
            const int idx = ParseEntryIndex(entry, static_cast<int>(i));
            if (idx != static_cast<int>(i)) return false;
        }
    }
    return true;
}

static bool IsAxisAlignedTransform(const std::vector<double>& T_c2o) {
    if (T_c2o.size() < 6) return false;
    return std::abs(T_c2o[1]) < 1e-9 && std::abs(T_c2o[3]) < 1e-9;
}

static Json AABBFromLocalBboxFast(const Json& bboxLocal, const std::vector<double>& T_c2o, bool isAxisAlignedTransform) {
    if (!bboxLocal.is_array() || bboxLocal.size() < 4 || T_c2o.size() < 6) return Json();
    try {
        const double bx = bboxLocal[0].get<double>();
        const double by = bboxLocal[1].get<double>();
        const double bw = bboxLocal[2].get<double>();
        const double bh = bboxLocal[3].get<double>();

        const double x1 = bx;
        const double y1 = by;
        const double x2 = bx + bw;
        const double y2 = by + bh;

        double minX = 0.0;
        double minY = 0.0;
        double maxX = 0.0;
        double maxY = 0.0;

        if (isAxisAlignedTransform) {
            const double gx1 = T_c2o[0] * x1 + T_c2o[2];
            const double gx2 = T_c2o[0] * x2 + T_c2o[2];
            const double gy1 = T_c2o[4] * y1 + T_c2o[5];
            const double gy2 = T_c2o[4] * y2 + T_c2o[5];
            minX = std::min(gx1, gx2);
            maxX = std::max(gx1, gx2);
            minY = std::min(gy1, gy2);
            maxY = std::max(gy1, gy2);
        } else {
            const auto tx = [&T_c2o](double x, double y) {
                const double gx = T_c2o[0] * x + T_c2o[1] * y + T_c2o[2];
                const double gy = T_c2o[3] * x + T_c2o[4] * y + T_c2o[5];
                return std::pair<double, double>(gx, gy);
            };

            auto p0 = tx(x1, y1);
            auto p1 = tx(x2, y1);
            auto p2 = tx(x2, y2);
            auto p3 = tx(x1, y2);

            minX = std::min(std::min(p0.first, p1.first), std::min(p2.first, p3.first));
            minY = std::min(std::min(p0.second, p1.second), std::min(p2.second, p3.second));
            maxX = std::max(std::max(p0.first, p1.first), std::max(p2.first, p3.first));
            maxY = std::max(std::max(p0.second, p1.second), std::max(p2.second, p3.second));
        }

        return Json::array({
            static_cast<int>(std::floor(minX)),
            static_cast<int>(std::floor(minY)),
            static_cast<int>(std::ceil(maxX)),
            static_cast<int>(std::ceil(maxY))
        });
    } catch (...) {
        return Json();
    }
}

static void InitializeByImageEntry(const ModuleImage& wrap, FlowByImageEntry& outEntry) {
    const cv::Mat& ori = wrap.OriginalImage.empty() ? wrap.ImageObject : wrap.OriginalImage;
    outEntry.OriginIndex = wrap.OriginalIndex;
    outEntry.OriginalWidth = ori.empty() ? 0 : ori.cols;
    outEntry.OriginalHeight = ori.empty() ? 0 : ori.rows;
}

static Json MapExtraInfoToGlobal(const Json& detection, const std::vector<double>& T_c2o) {
    if (!detection.contains("extra_info") || detection.at("extra_info").is_null()) return Json();
    if (!detection.at("extra_info").is_object()) {
        throw std::invalid_argument(std::string("extra_info 必须为对象或 null，实际类型为 ") + detection.at("extra_info").type_name());
    }

    Json extraInfo = detection.at("extra_info");
    if (!extraInfo.contains("polyline") || !extraInfo.at("polyline").is_array()) {
        return extraInfo;
    }

    std::vector<cv::Point2f> localPoints;
    try {
        for (const auto& point : extraInfo.at("polyline")) {
            if (!point.is_array() || point.size() < 2) return extraInfo;
            localPoints.emplace_back(point.at(0).get<float>(), point.at(1).get<float>());
        }
    } catch (...) {
        return extraInfo;
    }
    if (localPoints.size() < 2) return extraInfo;

    const std::vector<cv::Point2f> globalPoints = TransformPoints2x3(T_c2o, localPoints);
    Json polyline = Json::array();
    for (const auto& point : globalPoints) {
        polyline.push_back(Json::array({ point.x, point.y }));
    }
    extraInfo["polyline"] = std::move(polyline);
    return extraInfo;
}

// 局部掩膜数组（mask_array，与 bbox 同尺寸）缺少 RLE 时转成 RLE，
// 让只有 mask_array 的节点在最终输出也携带掩码，供界面按 bbox 还原显示。
static Json MaskArrayToMaskInfo(const Json& maskArray) {
    if (!maskArray.is_array() || maskArray.empty()) return Json();
    const size_t height = maskArray.size();
    size_t width = 0;
    for (size_t y = 0; y < height; ++y) {
        if (!maskArray.at(y).is_array()) return Json();
        if (y == 0) {
            width = maskArray.at(y).size();
        } else if (maskArray.at(y).size() != width) {
            return Json();
        }
    }
    if (width == 0) return Json();

    cv::Mat mask(static_cast<int>(height), static_cast<int>(width), CV_8UC1, cv::Scalar(0));
    for (size_t y = 0; y < height; ++y) {
        const Json& row = maskArray.at(y);
        for (size_t x = 0; x < width; ++x) {
            int value = 0;
            try {
                value = row.at(x).get<int>();
            } catch (...) {
                return Json();
            }
            if (value < 0) value = 0;
            else if (value > 255) value = 255;
            mask.at<unsigned char>(static_cast<int>(y), static_cast<int>(x)) = static_cast<unsigned char>(value);
        }
    }
    return MatToMaskInfo(mask);
}

static void AppendOutResultItemTyped(
    const Json& d,
    const std::vector<double>& T_c2o,
    bool isAxisAlignedTransform,
    bool includeMask,
    const Json* polygonEntry,
    std::vector<FlowResultItem>& outResults) {
    if (!d.is_object()) return;

    FlowResultItem item;
    item.CategoryId = d.value("category_id", 0);
    item.CategoryName = d.value("category_name", std::string());
    item.Score = d.value("score", 0.0);
    if (d.contains("metadata") && d.at("metadata").is_object()) {
        item.Metadata = d.at("metadata");
    }

    const bool polygonOnly = HasResultPolygon(d) && !HasResultMask(d);
    std::vector<double> polygonTransform;
    if (polygonOnly && polygonEntry && polygonEntry->contains("transform")) {
        polygonTransform = PolygonToOriginalTransform(polygonEntry->at("transform"));
        isAxisAlignedTransform = IsAxisAlignedTransform(polygonTransform);
    }
    const auto& geometryTransform = polygonTransform.empty() ? T_c2o : polygonTransform;

    if (d.contains("bbox") && d.at("bbox").is_array()) {
        const Json& bboxLocal = d.at("bbox");
        double rotAngle = -100.0;
        bool isRot = (bboxLocal.size() == 5);
        if (isRot) {
            rotAngle = bboxLocal.at(4).get<double>();
        } else if (bboxLocal.size() == 4 && d.value("with_angle", false)) {
            try {
                if (d.contains("angle") && d.at("angle").is_number()) {
                    rotAngle = d.at("angle").get<double>();
                }
            } catch (...) {
                rotAngle = -100.0;
            }
            if (rotAngle != -100.0) {
                isRot = true;
            }
        }
        if (isRot && bboxLocal.size() >= 4) {
            Json rboxG = RBoxValuesLocalToGlobal(
                bboxLocal.at(0).get<double>(),
                bboxLocal.at(1).get<double>(),
                bboxLocal.at(2).get<double>(),
                bboxLocal.at(3).get<double>(),
                rotAngle,
                geometryTransform);
            if (!rboxG.is_null()) {
                item.Bbox = std::move(rboxG);
                item.Metadata["is_rotated"] = true;
            }
        } else if (bboxLocal.size() >= 4) {
            Json bboxGlobal = AABBFromLocalBboxFast(bboxLocal, geometryTransform, isAxisAlignedTransform);
            if (!bboxGlobal.is_null()) {
                item.Bbox = std::move(bboxGlobal);
                item.Metadata["is_rotated"] = false;
            }
        }
    }

    if (includeMask) {
        if (d.contains("mask_rle") && d.at("mask_rle").is_object()) {
            item.MaskRle = d.at("mask_rle");
        } else if (d.contains("mask_array") && !d.at("mask_array").is_null()) {
            const Json maskInfo = MaskArrayToMaskInfo(d.at("mask_array"));
            if (maskInfo.is_object() && !maskInfo.empty()) item.MaskRle = maskInfo;
        } else if (polygonOnly) {
            const auto polygon = ReadResultPolygon(d);
            if (!polygon.empty()) item.Poly.push_back(MapResultPolygon(polygon, geometryTransform));
        }
    } else {
        if (d.contains("mask_rle") && d.at("mask_rle").is_object()) {
            item.InternalMaskIdentity = MaskInfoToIdentity(d.at("mask_rle"));
        } else if (d.contains("_mask_identity") && d.at("_mask_identity").is_string()) {
            item.InternalMaskIdentity = d.at("_mask_identity").get<std::string>();
        } else if (d.contains("mask_array") && !d.at("mask_array").is_null()) {
            const Json maskInfo = MaskArrayToMaskInfo(d.at("mask_array"));
            if (maskInfo.is_object() && !maskInfo.empty()) {
                item.InternalMaskIdentity = MaskInfoToIdentity(maskInfo);
            }
        } else if (polygonOnly) {
            const auto polygon = ReadResultPolygon(d);
            if (!polygon.empty()) {
                item.InternalMaskIdentity = "poly:" + MapResultPolygon(polygon, geometryTransform).dump();
            }
        }
    }

    if (d.contains("area")) {
        item.Extra["area"] = d.at("area");
    }
    const Json extraInfo = MapExtraInfoToGlobal(d, geometryTransform);
    if (extraInfo.is_object() && !extraInfo.empty()) {
        item.Extra["extra_info"] = extraInfo;
    }

    outResults.push_back(std::move(item));
}

static std::vector<FlowResultItem> BuildOutResultItemsTyped(const ModuleImage& wrap, const Json& entry, bool includeMask) {
    const auto& dets = entry.at("sample_results");
    std::vector<FlowResultItem> outResults;
    if (!dets.is_array() || dets.empty()) return outResults;

    const std::vector<double> T_c2o = BuildTC2O(wrap.TransformState);
    const bool isAxisAlignedTransform = IsAxisAlignedTransform(T_c2o);
    outResults.reserve(dets.size());
    for (const auto& d : dets) {
        AppendOutResultItemTyped(d, T_c2o, isAxisAlignedTransform, includeMask, &entry, outResults);
    }
    return outResults;
}

static std::vector<FlowResultItem> BuildOutResultItemsTyped(const ModuleImage& wrap, const std::vector<const Json*>& dets,
    bool includeMask, const std::unordered_map<const Json*, const Json*>& polygonEntries) {
    std::vector<FlowResultItem> outResults;
    if (dets.empty()) return outResults;

    const std::vector<double> T_c2o = BuildTC2O(wrap.TransformState);
    const bool isAxisAlignedTransform = IsAxisAlignedTransform(T_c2o);
    outResults.reserve(dets.size());
    for (const Json* d : dets) {
        if (d == nullptr) continue;
        const auto entry = polygonEntries.find(d);
        AppendOutResultItemTyped(*d, T_c2o, isAxisAlignedTransform, includeMask,
            entry == polygonEntries.end() ? nullptr : entry->second, outResults);
    }
    return outResults;
}

static FlowInspectionStatus ReadInspectionStatus(const Json& entry) {
    FlowInspectionStatus status;
    try {
        if (entry.is_object() && entry.contains("extra_info") && entry.at("extra_info").is_object())
            status.ExtraInfo = entry.at("extra_info");
        if (entry.is_object() && entry.contains("ok") && entry.at("ok").is_boolean()) {
            status.HasOk = true;
            status.Ok = entry.at("ok").get<bool>();
            status.Reason = entry.contains("reason") ? entry.at("reason") : Json();
        }
    } catch (...) {}
    return status;
}

static void MergeInspectionStatus(FlowInspectionStatus& target, const FlowInspectionStatus& source) {
    target.ExtraInfo.update(source.ExtraInfo);
    if (!source.HasOk) return;
    if (!target.HasOk) {
        target.HasOk = true;
        target.Ok = source.Ok;
        target.Reason = source.Reason;
        return;
    }
    target.Ok = target.Ok && source.Ok;
    Json merged = Json::array();
    const auto appendReasons = [&merged](const Json& reasons) {
        if (reasons.is_array()) {
            for (const auto& reason : reasons) {
                if (std::find(merged.begin(), merged.end(), reason) == merged.end()) merged.push_back(reason);
            }
        } else if (!reasons.is_null() &&
                   std::find(merged.begin(), merged.end(), reasons) == merged.end()) {
            merged.push_back(reasons);
        }
    };
    appendReasons(target.Reason);
    appendReasons(source.Reason);
    target.Reason = merged.empty() ? Json() : std::move(merged);
}

static void ApplyInspectionStatus(const FlowInspectionStatus& status, FlowByImageEntry& entry) {
    entry.ExtraInfo = status.ExtraInfo;
    if (!status.HasOk) return;
    entry.HasOk = true;
    entry.Ok = status.Ok;
    entry.Reason = status.Reason;
}

class ReturnJsonModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json emptyResults = Json::array();
        const Json& results = resultList.is_array() ? resultList : emptyResults;
        return ProcessCore(imageList, results, nullptr);
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        const Json emptyResults = Json::array();
        const bool hasOwnedArray = resultList.is_array();
        const Json& results = hasOwnedArray ? resultList : emptyResults;
        return ProcessCore(imageList, results, hasOwnedArray ? &resultList : nullptr);
    }

private:
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, const Json& results, Json* ownedResults) {
        const std::vector<ModuleImage>& images = imageList;
        FlowFrontendPayload payload;
        payload.ByImage.reserve(images.size());
        const Json* inferParamsPtr = Context ? Context->GetPtr<Json>("infer_params") : nullptr;
        bool includeMask = true;
        if (inferParamsPtr != nullptr && inferParamsPtr->is_object()) {
            const auto itWm = inferParamsPtr->find("with_mask");
            if (itWm != inferParamsPtr->end()) {
                bool parsed = true;
                if (TryParseBoolJson(*itWm, parsed, true)) {
                    includeMask = parsed;
                }
            }
        }

        if (CanUseAlignedFastPath(images, results)) {
            for (size_t i = 0; i < images.size(); i++) {
                const ModuleImage& wrap = images[i];
                FlowByImageEntry byImageEntry;
                InitializeByImageEntry(wrap, byImageEntry);
                try {
                    const auto& entry = results.at(i);
                    if (entry.is_object()) {
                        ApplyInspectionStatus(ReadInspectionStatus(entry), byImageEntry);
                        if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                            byImageEntry.Results = BuildOutResultItemsTyped(wrap, entry, includeMask);
                        }
                    }
                } catch (...) {}
                payload.ByImage.push_back(std::move(byImageEntry));
            }
        } else {
            const ChannelMatcher matcher = MatchChannel(images);
            const bool hasAnyId = matcher.HasAnyIdMatch(results);

            std::vector<std::vector<const Json*>> detsByImage(images.size());
            std::vector<FlowInspectionStatus> statusByImage(images.size());
            std::vector<bool> hasStatusByImage(images.size(), false);
            std::unordered_map<const Json*, const Json*> polygonEntries;

            for (const auto& entry : results) {
                if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
                const bool isFiltered = matcher.IsFilteredOther(entry, hasAnyId);
                ChannelMatchOptions opts;
                opts.StrictId = isFiltered;
                opts.PreferTransform = false;
                opts.FoldIndices = false;
                opts.AllowOriginFallback = !hasAnyId;
                const std::vector<int> matchedPositions = matcher.MatchPositions(entry, opts);
                if (matchedPositions.empty()) continue;

                const FlowInspectionStatus status = ReadInspectionStatus(entry);
                const bool hasSamples = entry.contains("sample_results") && entry.at("sample_results").is_array();
                std::vector<const Json*> detList;
                if (hasSamples) {
                    detList.reserve(entry.at("sample_results").size());
                    for (const auto& d : entry.at("sample_results")) {
                        if (!d.is_object()) continue;
                        detList.push_back(&d);
                        if (HasResultPolygon(d) && !HasResultMask(d)) {
                            polygonEntries.emplace(&d, &entry);
                        }
                    }
                }

                for (int pos : matchedPositions) {
                    if (pos < 0 || static_cast<size_t>(pos) >= images.size()) continue;
                    const size_t idxPos = static_cast<size_t>(pos);
                    MergeInspectionStatus(statusByImage[idxPos], status);
                    hasStatusByImage[idxPos] = true;
                    if (!detList.empty()) {
                        auto& dst = detsByImage[idxPos];
                        dst.insert(dst.end(), detList.begin(), detList.end());
                    }
                }
            }

            // 遍历图像，还原坐标
            for (size_t i = 0; i < images.size(); i++) {
                const ModuleImage& wrap = images[i];
                FlowByImageEntry byImageEntry;
                InitializeByImageEntry(wrap, byImageEntry);
                if (!detsByImage[i].empty()) {
                    byImageEntry.Results = BuildOutResultItemsTyped(wrap, detsByImage[i], includeMask, polygonEntries);
                }
                if (hasStatusByImage[i]) {
                    ApplyInspectionStatus(statusByImage[i], byImageEntry);
                }
                payload.ByImage.push_back(std::move(byImageEntry));
            }
        }

        // 写入 Context（就地追加，避免多输出节点场景下 O(P^2) 复制）
        if (Context != nullptr) {
            try {
                auto& typedByNode = Context->GetOrCreate<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                FlowFrontendByNodePayload current;
                current.NodeOrder = NodeId;
                current.FallbackOrder = static_cast<int>(typedByNode.size());
                current.Payload = std::move(payload);
                typedByNode.push_back(std::move(current));
            } catch (...) {}
        }
        if (!HasCurrentNodeOutputConsumer(Context)) {
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }
        if (ownedResults != nullptr) {
            return ModuleIO(images, std::move(*ownedResults), Json::array());
        }
        return ModuleIO(images, results, Json::array());
    }
};

// 注册
DLCV_FLOW_REGISTER_MODULE("output/save_image", SaveImageModule)
DLCV_FLOW_REGISTER_MODULE("output/preview", PreviewModule)
DLCV_FLOW_REGISTER_MODULE("output/return_json", ReturnJsonModule)

} // namespace flow
} // namespace dlcv_infer

