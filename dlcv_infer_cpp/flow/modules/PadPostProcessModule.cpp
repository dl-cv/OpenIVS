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
#include "flow/utils/MaskRleUtils.h"
#include "flow/utils/CategoryBlockText.h"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

/// post_process/pad_post_process
/// 焊盘补全：针对目标分类（默认 电容/电阻），依据主体最小外接矩形长轴自动补全缺失焊盘。
class PadPostProcessModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    bool UsesFlowItems() const override { return true; }
    bool PreserveInputImages() const override { return true; }

    std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) override {
        auto output = items;
        ProcessInPlace(output);
        return output;
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& images, Json&& results) override {
        // 仅让索引匹配器处理元数据，检测数组按本地条目的原顺序转移。
        std::vector<Json> samples;
        if (results.is_array()) for (auto& entry : results) {
            if (!entry.is_object() || entry.value("type", "") != "local") continue;
            auto it = entry.find("sample_results");
            samples.emplace_back(it != entry.end() && it->is_array() ? std::move(*it) : Json::array());
        }
        auto packed = PackItems(images, results, IncludeUnmatchedImages());
        for (size_t i = 0; i < samples.size(); ++i) packed.Items.at(i).Results = std::move(samples[i]);
        ProcessInPlace(packed.Items);
        return UnpackItems(packed.Items, &packed, PreserveInputImages());
    }

private:
    void ProcessInPlace(std::vector<FlowItem>& items) {
        const auto targetSet = ParseTargetCategories();
        const std::string bodyCat = ReadNonEmptyString("body_category", "noumenon");
        const std::string padCat = ReadNonEmptyString("pad_category", "pad");
        const double heightRatio = ReadPositiveDouble("height_ratio", 1.1);
        const double widthRatio = ReadPositiveDouble("width_ratio", 0.29);

        const std::vector<ModuleImage> emptyClsImages;
        const std::vector<ModuleImage>& clsImages = ExtraInputsIn.empty() ? emptyClsImages : ExtraInputsIn[0].ImageList;
        const Json emptyResults = Json::array();
        const Json& clsResults = (!ExtraInputsIn.empty() && ExtraInputsIn[0].ResultList.is_array())
            ? ExtraInputsIn[0].ResultList : emptyResults;
        const bool hasCls = !clsResults.empty();
        std::unique_ptr<FlowResultLookup> clsLookup;
        if (hasCls) {
            clsLookup.reset(new FlowResultLookup(LookupResults(clsResults, clsImages, true, true)));
        }

        for (size_t i = 0; i < items.size(); ++i) {
            FlowItem& item = items[i];
            if (!item.HasLocalEntry || !item.Results.is_array() || item.Results.empty()) {
                continue;
            }
            if (!targetSet.empty() && clsLookup) {
                const std::string labelKey = SafeNormalize(clsLookup->Top1Label(item, static_cast<int>(i)));
                if (labelKey.empty() || targetSet.count(labelKey) == 0) {
                    continue;
                }
            }
            int imgW = 0, imgH = 0;
            const bool hasSize = item.HasImage && !item.Image.ImageObject.empty() &&
                                 item.Image.ImageObject.cols > 0 && item.Image.ImageObject.rows > 0;
            if (hasSize) {
                imgW = item.Image.ImageObject.cols;
                imgH = item.Image.ImageObject.rows;
            }
            ProcessSampleResults(
                item.Results, SafeNormalize(bodyCat), SafeNormalize(padCat),
                padCat, heightRatio, widthRatio, hasSize, imgW, imgH);
        }
    }

    static constexpr double kPadPi = 3.14159265358979323846;

    struct PadItem {
        const Json* det;
        double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, ang = 0.0, area = 0.0, score = 0.0;
        bool isRbox = false;
    };

    struct PadProj {
        const PadItem* pad = nullptr;
        double pcU = 0.0, pcV = 0.0, uMin = 0.0, uMax = 0.0, vMin = 0.0, vMax = 0.0;
    };

    struct BodyInfo {
        const Json* det;
        double cx = 0.0, cy = 0.0, len = 0.0, height = 0.0, ux = 1.0, uy = 0.0, vx = 0.0, vy = 1.0;
        bool isRbox = false;
        std::vector<PadProj> posPads, negPads;
    };

    static std::string TrimCopy(const std::string& raw) {
        size_t s = 0, e = raw.size();
        while (s < e && std::isspace(static_cast<unsigned char>(raw[s]))) s++;
        while (e > s && std::isspace(static_cast<unsigned char>(raw[e - 1]))) e--;
        return raw.substr(s, e - s);
    }

    static std::string SafeNormalize(const std::string& raw) {
        try { return category_block::Normalize(raw); }
        catch (...) {
            std::string t = TrimCopy(raw);
            for (char& ch : t) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
            return t;
        }
    }

    static bool SafeDouble(const Json& t, double& out) {
        if (t.is_null() || t.is_boolean() || !t.is_number()) return false;
        try {
            const double v = t.get<double>();
            if (!std::isfinite(v)) return false;
            out = v;
            return true;
        } catch (...) { return false; }
    }

    static int SafeInt(const Json& t, int def) {
        if (t.is_null() || t.is_boolean() || !t.is_number()) return def;
        try { return static_cast<int>(t.get<double>()); }
        catch (...) { return def; }
    }

    static double SafeScore(const Json& det, double def) {
        double v = def;
        return (det.is_object() && det.contains("score") && SafeDouble(det.at("score"), v)) ? v : def;
    }

    std::unordered_set<std::string> ParseTargetCategories() const {
        std::unordered_set<std::string> out;
        if (!Properties.is_object() || !Properties.contains("target_categories")) {
            out.insert(SafeNormalize("电容"));
            out.insert(SafeNormalize("电阻"));
            return out;
        }
        const Json& raw = Properties.at("target_categories");
        if (raw.is_string()) {
            const std::string key = SafeNormalize(raw.get<std::string>());
            if (!key.empty()) out.insert(key);
        } else if (raw.is_array()) {
            for (const auto& item : raw) {
                if (item.is_null() || item.is_boolean()) continue;
                const std::string key = SafeNormalize(category_block::PythonString(item));
                if (!key.empty()) out.insert(key);
            }
        }
        return out;
    }

    std::string ReadNonEmptyString(const std::string& key, const std::string& def) const {
        if (Properties.is_object() && Properties.contains(key) && Properties.at(key).is_string()) {
            const std::string t = TrimCopy(Properties.at(key).get<std::string>());
            if (!t.empty()) return t;
        }
        return def;
    }

    double ReadPositiveDouble(const std::string& key, double def) const {
        if (!Properties.is_object() || !Properties.contains(key)) return def;
        const Json& v = Properties.at(key);
        if (v.is_null() || v.is_boolean()) return def;
        try {
            const double d = v.is_number() ? v.get<double>() : (v.is_string() ? std::stod(v.get<std::string>()) : -1.0);
            return (std::isfinite(d) && d > 0.0) ? d : def;
        } catch (...) { return def; }
    }

    static bool ParseBox(const Json& det, double& cx, double& cy, double& w, double& h, double& ang, bool& isRbox) {
        isRbox = false;
        ang = 0.0;
        if (!det.is_object() || !det.contains("bbox") || !det.at("bbox").is_array()) return false;
        const Json& bb = det.at("bbox");
        if (bb.size() >= 5) {
            if (SafeDouble(bb.at(0), cx) && SafeDouble(bb.at(1), cy) && SafeDouble(bb.at(2), w) &&
                SafeDouble(bb.at(3), h) && SafeDouble(bb.at(4), ang) && w > 0.0 && h > 0.0) {
                isRbox = true;
                return true;
            }
            return false;
        }
        if (bb.size() == 4) {
            const bool withAng = det.contains("with_angle") && det.at("with_angle").is_boolean() && det.at("with_angle").get<bool>();
            if (withAng && det.contains("angle") && SafeDouble(det.at("angle"), ang) && ang > -99.0) {
                if (SafeDouble(bb.at(0), cx) && SafeDouble(bb.at(1), cy) &&
                    SafeDouble(bb.at(2), w) && SafeDouble(bb.at(3), h) && w > 0.0 && h > 0.0) {
                    isRbox = true;
                    return true;
                }
                return false;
            }
            double bx = 0.0, by = 0.0;
            if (SafeDouble(bb.at(0), bx) && SafeDouble(bb.at(1), by) &&
                SafeDouble(bb.at(2), w) && SafeDouble(bb.at(3), h) && w > 0.0 && h > 0.0) {
                cx = bx + w * 0.5; cy = by + h * 0.5;
                return true;
            }
        }
        return false;
    }

    static Json BuildRboxDet(
        const std::string& padCat, int cid, double score,
        double cx, double cy, double rw, double rh, double rawAng,
        bool hasSize, int imgW, int imgH
    ) {
        if (hasSize) {
            cx = std::min(std::max(cx, 0.0), static_cast<double>(imgW));
            cy = std::min(std::max(cy, 0.0), static_cast<double>(imgH));
        }
        rw = std::max(1.0, rw); rh = std::max(1.0, rh);
        if (rw < rh) { std::swap(rw, rh); rawAng += kPadPi * 0.5; }
        double ang = std::fmod(rawAng + kPadPi * 0.5, kPadPi);
        if (ang < 0.0) ang += kPadPi;
        ang -= kPadPi * 0.5;
        return Json::object({
            {"category_id", cid}, {"category_name", padCat}, {"score", score}, {"area", rw * rh},
            {"bbox", Json::array({cx, cy, rw, rh, ang})},
            {"with_bbox", true}, {"with_angle", true}, {"angle", ang}, {"with_mask", false}
        });
    }

    static bool BuildBboxDet(
        const std::string& padCat, int cid, double score,
        double ncx, double ncy, double ux, double uy, double vx, double vy,
        double u0, double u1, double v0, double v1,
        bool hasSize, int imgW, int imgH, Json& outDet
    ) {
        const double cu = (u0 + u1) * 0.5, cv = (v0 + v1) * 0.5;
        const double hu = std::abs(u1 - u0) * 0.5, hv = std::abs(v1 - v0) * 0.5;
        const double cx = ncx + cu * ux + cv * vx, cy = ncy + cu * uy + cv * vy;
        const double hx = hu * std::abs(ux) + hv * std::abs(vx), hy = hu * std::abs(uy) + hv * std::abs(vy);
        int x1 = static_cast<int>(std::floor(cx - hx)), y1 = static_cast<int>(std::floor(cy - hy));
        int x2 = static_cast<int>(std::ceil(cx + hx)), y2 = static_cast<int>(std::ceil(cy + hy));
        if (hasSize) {
            x1 = std::max(0, x1); y1 = std::max(0, y1);
            x2 = std::min(imgW, x2); y2 = std::min(imgH, y2);
        }
        if (x2 <= x1 || y2 <= y1) return false;
        const double bw = static_cast<double>(x2 - x1), bh = static_cast<double>(y2 - y1);
        outDet = Json::object({
            {"category_id", cid}, {"category_name", padCat}, {"score", score}, {"area", bw * bh},
            {"bbox", Json::array({static_cast<double>(x1), static_cast<double>(y1), bw, bh})},
            {"with_bbox", true}, {"with_angle", false}, {"angle", -100.0}, {"with_mask", false}
        });
        return true;
    }

    static void ProcessSampleResults(
        Json& dets, const std::string& bodyKey, const std::string& padKey, const std::string& padCat,
        double heightRatio, double widthRatio, bool hasSize, int imgW, int imgH
    ) {
        std::vector<BodyInfo> bodies;
        std::vector<PadItem> pads;
        int fallbackCid = -1;

        for (const auto& det : dets) {
            double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, ang = 0.0;
            bool isRbox = false;
            if (!ParseBox(det, cx, cy, w, h, ang, isRbox) ||
                !det.contains("category_name") || !det.at("category_name").is_string()) continue;
            const std::string key = SafeNormalize(det.at("category_name").get<std::string>());
            if (key == bodyKey) {
                const double c = std::cos(ang), s = std::sin(ang);
                double ux = (w >= h) ? c : -s, uy = (w >= h) ? s : c;
                if (ux < -1e-6 || (std::abs(ux) <= 1e-6 && uy < 0.0)) { ux = -ux; uy = -uy; }
                bodies.push_back(BodyInfo{&det, cx, cy, std::max(w, h), std::min(w, h), ux, uy, -uy, ux, isRbox, {}, {}});
            } else if (key == padKey) {
                const int cid = det.contains("category_id") ? SafeInt(det.at("category_id"), -1) : -1;
                if (fallbackCid < 0 && cid >= 0) fallbackCid = cid;
                pads.push_back(PadItem{&det, cx, cy, w, h, ang, w * h, SafeScore(det, 0.0), isRbox});
            }
        }
        if (bodies.empty()) return;

        if (!pads.empty()) {
            for (auto& b : bodies) {
                if (b.len / std::max(1e-3, b.height) >= 1.15) continue;
                double sDu = 0.0, sDv = 0.0;
                for (const auto& p : pads) {
                    const double du = (p.cx - b.cx) * b.ux + (p.cy - b.cy) * b.uy;
                    const double dv = (p.cx - b.cx) * b.vx + (p.cy - b.cy) * b.vy;
                    if (std::abs(du) <= b.len * 1.5 && std::abs(dv) <= b.height * 1.5) {
                        sDu += std::abs(du); sDv += std::abs(dv);
                    }
                }
                if (sDv > sDu) {
                    const bool pos = b.vx > 1e-6 || (std::abs(b.vx) <= 1e-6 && b.vy >= 0.0);
                    const double nux = pos ? b.vx : -b.vx, nuy = pos ? b.vy : -b.vy;
                    b.ux = nux; b.uy = nuy; b.vx = -nuy; b.vy = nux;
                    std::swap(b.len, b.height);
                }
            }
        }

        for (const auto& p : pads) {
            const double pcos = std::cos(p.ang), psin = std::sin(p.ang);
            int bestIdx = -1;
            double bestDist = std::numeric_limits<double>::infinity();
            PadProj bestProj{};
            for (size_t bi = 0; bi < bodies.size(); bi++) {
                const auto& b = bodies[bi];
                const double pcU = (p.cx - b.cx) * b.ux + (p.cy - b.cy) * b.uy;
                const double pcV = (p.cx - b.cx) * b.vx + (p.cy - b.cy) * b.vy;
                if (std::abs(pcU) > b.len * 1.5 || std::abs(pcV) > b.height * 1.2) continue;
                const double d = std::pow(pcU / std::max(1e-3, b.len * 0.5), 2.0) +
                                 std::pow(pcV / std::max(1e-3, b.height * 0.5), 2.0);
                if (d < bestDist) {
                    const double hu = 0.5 * (p.w * std::abs(pcos * b.ux + psin * b.uy) + p.h * std::abs(-psin * b.ux + pcos * b.uy));
                    const double hv = 0.5 * (p.w * std::abs(pcos * b.vx + psin * b.vy) + p.h * std::abs(-psin * b.vx + pcos * b.vy));
                    bestDist = d; bestIdx = static_cast<int>(bi);
                    bestProj = PadProj{&p, pcU, pcV, pcU - hu, pcU + hu, pcV - hv, pcV + hv};
                }
            }
            if (bestIdx >= 0) {
                auto& target = bodies[static_cast<size_t>(bestIdx)];
                (bestProj.pcU >= 0.0 ? target.posPads : target.negPads).push_back(bestProj);
            }
        }

        const int padCid = (fallbackCid < 0) ? 0 : fallbackCid;
        std::vector<Json> generated;
        for (const auto& b : bodies) {
            if (!b.posPads.empty() && !b.negPads.empty()) continue;
            if (!b.posPads.empty() || !b.negPads.empty()) {
                const bool hasPos = !b.posPads.empty();
                const auto& refs = hasPos ? b.posPads : b.negPads;
                const PadProj* ref = &refs[0];
                for (size_t ri = 1; ri < refs.size(); ri++) {
                    if (refs[ri].pad->score > ref->pad->score ||
                        (std::abs(refs[ri].pad->score - ref->pad->score) <= 1e-12 && refs[ri].pad->area > ref->pad->area))
                        ref = &refs[ri];
                }
                const PadItem* rp = ref->pad;
                int cid = rp->det->contains("category_id") ? SafeInt(rp->det->at("category_id"), padCid) : padCid;
                if (cid < 0) cid = padCid;
                double score = SafeScore(*rp->det, 1.0);
                if (score <= 0.0) score = 1.0;
                if (b.isRbox || rp->isRbox) {
                    const double overlap = hasPos ? std::max(0.0, b.len * 0.5 - ref->uMin) : std::max(0.0, b.len * 0.5 + ref->uMax);
                    const double newU = hasPos ? -(ref->pcU + overlap) : (-ref->pcU + overlap);
                    const double pcos = std::cos(rp->ang), psin = std::sin(rp->ang);
                    const double du = pcos * b.ux + psin * b.uy, dv = pcos * b.vx + psin * b.vy;
                    const double newAng = std::atan2(-du * b.uy + dv * b.vy, -du * b.ux + dv * b.vx);
                    generated.push_back(BuildRboxDet(
                        padCat, cid, score, b.cx + newU * b.ux + ref->pcV * b.vx, b.cy + newU * b.uy + ref->pcV * b.vy,
                        rp->w, rp->h, newAng, hasSize, imgW, imgH));
                } else {
                    const double plen = std::max(1.0, ref->uMax - ref->uMin);
                    const double inner = hasPos ? std::max(b.len * 0.5, ref->uMin) : std::max(b.len * 0.5, -ref->uMax);
                    const double u0 = hasPos ? -(inner + plen) : inner, u1 = hasPos ? -inner : (inner + plen);
                    Json g;
                    if (BuildBboxDet(padCat, cid, score, b.cx, b.cy, b.ux, b.uy, b.vx, b.vy,
                                     u0, u1, ref->vMin, ref->vMax, hasSize, imgW, imgH, g)) {
                        generated.push_back(std::move(g));
                    }
                }
            } else {
                const double pw = std::max(1.0, b.len * widthRatio), ph = std::max(1.0, b.height * heightRatio);
                int cid = (padCid == 0 && pads.empty() && b.det->contains("category_id"))
                    ? std::max(0, SafeInt(b.det->at("category_id"), padCid)) : padCid;
                double score = SafeScore(*b.det, 1.0);
                if (score <= 0.0) score = 1.0;
                double baseAng = std::atan2(b.uy, b.ux);
                for (int side = 0; side < 2; side++) {
                    const double sign = (side == 0) ? 1.0 : -1.0;
                    if (b.isRbox) {
                        const double cu = sign * (b.len + pw) * 0.5;
                        generated.push_back(BuildRboxDet(
                            padCat, cid, score, b.cx + cu * b.ux, b.cy + cu * b.uy, pw, ph, baseAng, hasSize, imgW, imgH));
                    }
                    else {
                        const double u0 = (sign > 0) ? (b.len * 0.5) : (-b.len * 0.5 - pw);
                        const double u1 = (sign > 0) ? (b.len * 0.5 + pw) : (-b.len * 0.5);
                        Json g;
                        if (BuildBboxDet(padCat, cid, score, b.cx, b.cy, b.ux, b.uy, b.vx, b.vy,
                                         u0, u1, -ph * 0.5, ph * 0.5, hasSize, imgW, imgH, g)) {
                            generated.push_back(std::move(g));
                        }
                    }
                }
            }
        }
        for (auto& g : generated) dets.push_back(std::move(g));
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/pad_post_process", PadPostProcessModule);

} // namespace flow
} // namespace dlcv_infer
