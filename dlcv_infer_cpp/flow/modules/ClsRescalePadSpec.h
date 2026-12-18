#pragma once
#include "flow/BaseModule.h"
#include <opencv2/imgproc.hpp>
#include <algorithm>
#include <cmath>
#include <cctype>
#include <climits>
#include <set>

namespace dlcv_infer { namespace flow { namespace detail {
struct ClsRescalePadSpec {
    int channels = 0, maxBatch = 0, minW, minH, maxW, maxH, loW, loH, hiW, hiH, divisor;
    double pad;

    static std::string TrimLower(std::string s) {
        auto a = s.find_first_not_of(" \t\r\n\v\f"), b = s.find_last_not_of(" \t\r\n\v\f");
        if (a == std::string::npos) return {};
        s = s.substr(a, b - a + 1);
        std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) { return char(std::tolower(c)); });
        return s;
    }

    static std::string ReadTaskType(const Json& info) try {
        bool hasTask = false; std::string task; const Json* p = &info;
        for (int d = 0; p->is_object(); ++d) {
            if (d >= 3) return {};
            auto ti = p->find("task_type");
            if (ti != p->end() && !ti->is_null()) { if (!ti->is_string()) return {}; auto ts = TrimLower(ti->get<std::string>()); if (hasTask && task != ts) return {}; hasTask = true; task = std::move(ts); }
            auto mi = p->find("model_info"); if (mi == p->end() || mi->is_null()) break; if (!mi->is_object()) return {}; p = &(*mi);
        }
        return hasTask ? task : std::string();
    } catch (const Json::exception&) { return {}; }

    static bool CanOmitInferMask(const Json& info) {
        static const std::set<std::string> box = {"目标检测","旋转框检测","det","detection","rotated_bbox","rotated_det"};
        return box.count(ReadTaskType(info)) > 0;
    }

    static bool HasSpatialOutput(const dlcv_infer::SampleResult& sr) {
        return std::any_of(sr.results.begin(), sr.results.end(), [](const dlcv_infer::ObjectResult& o) {
            return o.withMask || !o.mask.empty() || o.withBbox || o.withAngle || o.area > 0.0f ||
                (o.extraInfo.is_object() && o.extraInfo.contains("polyline") && o.extraInfo["polyline"].is_array() && !o.extraInfo["polyline"].empty());
        });
    }

    static bool SameJson(const Json& a, const Json& b) {
        if (a.is_number() && b.is_number()) {
            if (a.is_number_float() && b.is_number_float()) return a.get<double>() == b.get<double>();
            if (!a.is_number_float() && !b.is_number_float()) {
                if (a.is_number_unsigned() == b.is_number_unsigned()) return a.is_number_unsigned() ? (a.get<uint64_t>() == b.get<uint64_t>()) : (a.get<int64_t>() == b.get<int64_t>());
                const int64_t sv = a.is_number_unsigned() ? b.get<int64_t>() : a.get<int64_t>();
                const uint64_t uv = a.is_number_unsigned() ? a.get<uint64_t>() : b.get<uint64_t>();
                return sv >= 0 && static_cast<uint64_t>(sv) == uv;
            }
            const Json& iv = a.is_number_float() ? b : a;
            const double f = (a.is_number_float() ? a : b).get<double>();
            if (!std::isfinite(f) || std::trunc(f) != f) return false;
            return iv.is_number_unsigned()
                ? (f >= 0.0 && f < 18446744073709551616.0 && static_cast<uint64_t>(f) == iv.get<uint64_t>())
                : (f >= -9223372036854775808.0 && f < 9223372036854775808.0 && static_cast<int64_t>(f) == iv.get<int64_t>());
        }
        if (a.type() != b.type()) return false;
        if (a.is_array()) { if (a.size() != b.size()) return false; for (size_t i = 0; i < a.size(); ++i) if (!SameJson(a[i], b[i])) return false; return true; }
        if (a.is_object()) { if (a.size() != b.size()) return false; for (auto it = a.begin(); it != a.end(); ++it) { auto jt = b.find(it.key()); if (jt == b.end() || !SameJson(it.value(), jt.value())) return false; } return true; }
        return a == b;
    }

    static ClsRescalePadSpec Parse(const Json& info) try {
        auto known = [](const Json& o, const std::set<std::string>& ok) { for (auto it = o.begin(); it != o.end(); ++it) if (!ok.count(it.key())) return false; return true; };
        auto valid = [](const Json& v, size_t n) { return v.is_array() && v.size() == n && std::all_of(v.begin(), v.end(), [](const Json& x) { return x.is_number_integer() && x > 0 && x <= INT_MAX; }); };
        static const std::set<std::string> sKeys = {"min_shape","max_shape","opt_shape"}, rKeys = {"type","min_size","max_size","keep_ratio","scale_factor","interpolation"},
            pKeys = {"type","size_divisor","pad_value"}, tail = {"Normalize","NormalizeMean","ToNHWCHalf","ImageToTensor","DefaultFormatBundle","Collect","PackInputs"};
        auto checkPipe = [&](const Json& st, int& mnW, int& mnH, int& mxW, int& mxH, int& dv, double& pd) {
            if (!st.is_array()) return false;
            size_t i = st.at(0).at("type") == "LoadImageFromFile" ? 1 : 0;
            const auto &r = st.at(i), &p = st.at(i + 1);
            for (i += 2; i < st.size(); ++i) if (!tail.count(st.at(i).at("type").get<std::string>())) return false;
            const auto &mn = r.at("min_size"), &mx = r.at("max_size"), &div = p.at("size_divisor");
            if (r.contains("scale_factor") && !r.at("scale_factor").is_number()) return false;
            const double sc = r.value("scale_factor", 1.0); const auto ip = r.value("interpolation", std::string("bilinear")); const auto pv = p.value("pad_value", Json(0));
            if (r.at("type") != "Rescale" || r.at("keep_ratio") != true || !known(r, rKeys) || sc != 1.0 || (ip != "linear" && ip != "bilinear") ||
                p.at("type") != "Padding" || !known(p, pKeys) || !valid(mn,2) || !valid(mx,2) || mn[0] > mx[0] || mn[1] > mx[1] ||
                !div.is_number_integer() || div <= 0 || div > INT_MAX || !pv.is_number() || !(pv >= 0 && pv <= 255)) return false;
            mnW = mn[0]; mnH = mn[1]; mxW = mx[0]; mxH = mx[1]; dv = div; pd = pv; return true;
        };
        const std::string task = ReadTaskType(info);
        if (task != "分类" && task != "cls") return {};
        const Json *stepsPtr = nullptr, *shapePtr = nullptr, *cur = &info;
        int mnW = 0, mnH = 0, mxW = 0, mxH = 0, dv = 0; double pd = 0;
        for (int d = 0; cur->is_object(); ++d) {
            if (d >= 3) return {};
            auto pi = cur->find("pipeline");
            if (pi != cur->end() && !pi->is_null()) { if (!checkPipe(*pi, mnW, mnH, mxW, mxH, dv, pd) || (stepsPtr && !SameJson(*stepsPtr, *pi))) return {}; stepsPtr = &(*pi); }
            auto si = cur->find("input_shapes");
            if (si != cur->end() && !si->is_null()) {
                if (!si->is_object()) return {};
                const bool direct = si->contains("min_shape") || si->contains("max_shape");
                if (!direct && (si->size() != 1 || !si->begin()->is_object())) return {};
                const Json* cand = direct ? &(*si) : &(*si->begin());
                if (!known(*cand, sKeys) || !valid(cand->at("min_shape"), 4) || !valid(cand->at("max_shape"), 4)) return {};
                const auto &clo = cand->at("min_shape"), &chi = cand->at("max_shape");
                if (clo[0] != 1 || chi[0] <= 1 || clo[1] != chi[1] || (clo[1] != 1 && clo[1] != 3) || clo[2] > chi[2] || clo[3] > chi[3] || chi[2] < 8 || chi[2] > 65536 || chi[3] < 8 || chi[3] > 65536) return {};
                if (cand->contains("opt_shape")) { const auto& copt = cand->at("opt_shape"); if (!valid(copt, 4)) return {}; for (size_t k = 0; k < 4; ++k) if (copt[k] < clo[k] || copt[k] > chi[k]) return {}; }
                if (shapePtr && *shapePtr != *cand) return {}; shapePtr = cand;
            }
            auto mi = cur->find("model_info"); if (mi == cur->end() || mi->is_null()) break; if (!mi->is_object()) return {}; cur = &(*mi);
        }
        if (!stepsPtr || !shapePtr) return {};
        const auto &lo = shapePtr->at("min_shape"), &hi = shapePtr->at("max_shape");
        return {lo[1], hi[0], mnW, mnH, mxW, mxH, lo[3], lo[2], hi[3], hi[2], dv, pd};
    } catch (const Json::exception&) { return {}; }

    static int ChunkLimit(int batch, int64_t bytes) {
        return bytes > 0 ? std::max(1, int(std::min<int64_t>(batch, 268435456LL / bytes))) : batch;
    }

    bool TryPlan(const cv::Mat& src, int& nwOut, int& nhOut, int& pwOut, int& phOut, int64_t& bytesOut) const {
        nwOut = nhOut = pwOut = phOut = 0; bytesOut = 0;
        const int w = src.cols, h = src.rows, ch = std::max(1, src.channels());
        if (!channels || src.depth() != CV_8U || (ch != channels && ch != 1) || w <= 0 || h <= 0 || w > 16777216 || h > 16777216) return false;
        auto rd = [](float x) { return int64_t(std::round(x)); };
        auto nw = std::max<int64_t>(minW, std::min<int64_t>(w, maxW)), nh = std::max<int64_t>(minH, std::min<int64_t>(h, maxH));
        float sc = std::min(float(nw) / w, float(nh) / h); nw = rd(w * sc); nh = rd(h * sc);
        if (nw < minW) { nw = minW; nh = rd(h * nw / float(w)); } if (nh < minH) { nh = minH; nw = rd(w * nh / float(h)); }
        if (nw > maxW) { nw = maxW; nh = rd(h * nw / float(w)); } if (nh > maxH) { nh = maxH; nw = rd(w * nh / float(h)); }
        const auto pw = (nw + divisor - 1) / divisor * divisor, ph = (nh + divisor - 1) / divisor * divisor, maxCh = int64_t(std::max(ch, channels));
        if (nw < 1 || nh < 1 || pw > 16777216 || ph > 16777216 || pw * ph > 268435456LL / maxCh || pw < std::max(loW, minW) || ph < std::max(loH, minH) || pw > std::min(hiW, maxW) || ph > std::min(hiH, maxH)) return false;
        nwOut = int(nw); nhOut = int(nh); pwOut = int(pw); phOut = int(ph); bytesOut = pw * ph * maxCh; return true;
    }

    cv::Mat Apply(const cv::Mat& src) const {
        int nw = 0, nh = 0, pw = 0, ph = 0; int64_t bytes = 0;
        if (!TryPlan(src, nw, nh, pw, ph, bytes) || (nw == src.cols && nh == src.rows && nw == pw && nh == ph)) return src;
        cv::Mat dst(ph, pw, src.type());
        cv::Mat body = dst(cv::Rect(0, 0, nw, nh));
        if (nw != src.cols || nh != src.rows) cv::resize(src, body, cv::Size(nw, nh), 0, 0, cv::INTER_LINEAR);
        else src.copyTo(body);
        if (pw > nw) dst(cv::Rect(nw, 0, pw - nw, nh)).setTo(cv::Scalar::all(pad));
        if (ph > nh) dst(cv::Rect(0, nh, pw, ph - nh)).setTo(cv::Scalar::all(pad));
        return dst;
    }
};
}}}
