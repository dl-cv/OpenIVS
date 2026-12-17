#pragma once
#include "flow/BaseModule.h"
#include <opencv2/imgproc.hpp>
#include <algorithm>
#include <cmath>
#include <cctype>
#include <set>

namespace dlcv_infer { namespace flow { namespace detail {
struct ClsRescalePadSpec {
    int channels = 0, minW, minH, maxW, maxH, loW, loH, hiW, hiH, divisor;
    double pad;
    float factor;

    static ClsRescalePadSpec Parse(const Json& info) try {
        auto field = [&](const char* key) -> const Json& {
            const Json* p = &info;
            for (int depth = 0; depth < 16; ++depth) {
                if (!p->is_object()) break;
                auto it = p->find(key);
                if (it != p->end() && !it->is_null()) return *it;
                p = &p->at("model_info");
            }
            return p->at(key);
        };
        auto known = [](const Json& obj, const std::set<std::string>& allowed) {
            for (auto it = obj.begin(); it != obj.end(); ++it)
                if (!allowed.count(it.key())) return false;
            return true;
        };
        auto task = field("task_type").get<std::string>();
        task.erase(task.find_last_not_of(" \t\r\n\v\f") + 1);
        task.erase(0, task.find_first_not_of(" \t\r\n\v\f"));
        std::transform(task.begin(), task.end(), task.begin(), [](unsigned char ch) { return char(std::tolower(ch)); });
        if (task != "分类" && task != "cls") return {};
        const auto& shapes = field("input_shapes");
        const auto& steps = field("pipeline");
        if (!shapes.is_object() || !steps.is_array()) return {};
        static const std::set<std::string> shapeKeys = {"min_shape","max_shape","opt_shape"};
        static const std::set<std::string> rescaleKeys = {"type","min_size","max_size","keep_ratio","scale_factor","interpolation"};
        static const std::set<std::string> padKeys = {"type","size_divisor","pad_value"};
        const bool direct = shapes.contains("min_shape") || shapes.contains("max_shape");
        if (direct ? !known(shapes, shapeKeys) : (shapes.size() != 1 || !shapes.begin()->is_object())) return {};
        const auto& shape = direct ? shapes : *shapes.begin();
        const auto& lo = shape.at("min_shape"), &hi = shape.at("max_shape");
        size_t i = steps.at(0).at("type") == "LoadImageFromFile" ? 1 : 0;
        const auto& r = steps.at(i), &p = steps.at(i + 1);
        static const std::set<std::string> tail = {"Normalize","NormalizeMean","ToNHWCHalf","ImageToTensor","DefaultFormatBundle","Collect","PackInputs"};
        for (i += 2; i < steps.size(); ++i)
            if (!tail.count(steps.at(i).at("type").get<std::string>())) return {};
        const auto& mn = r.at("min_size"), &mx = r.at("max_size");
        if (r.contains("scale_factor") && !r.at("scale_factor").is_number()) return {};
        double scale = r.value("scale_factor", 1.0);
        auto interp = r.value("interpolation", std::string("bilinear"));
        if (r.at("type") != "Rescale" || r.at("keep_ratio") != true || !known(r, rescaleKeys) ||
            !(std::abs(scale - 1) <= 1e-6) || (interp != "linear" && interp != "bilinear") ||
            p.at("type") != "Padding" || !known(p, padKeys)) return {};
        auto valid = [](const Json& v, size_t n) {
            return v.is_array() && v.size() == n && std::all_of(v.begin(), v.end(), [](const Json& x) {
                return x.is_number_integer() && x > 0 && x <= INT_MAX;
            });
        };
        const auto& div = p.at("size_divisor");
        const auto pad = p.value("pad_value", Json(0));
        if (!valid(lo,4) || !valid(hi,4) || !valid(mn,2) || !valid(mx,2) || lo[0] != 1 || hi[0] <= 1 ||
            lo[1] != hi[1] || (lo[1] != 1 && lo[1] != 3) || lo[2] > hi[2] || lo[3] > hi[3] ||
            mn[0] > mx[0] || mn[1] > mx[1] || !div.is_number_integer() || div <= 0 || div > INT_MAX ||
            !pad.is_number() || !(pad >= 0 && pad <= 255)) return {};
        return {lo[1], mn[0], mn[1], mx[0], mx[1], lo[3], lo[2], hi[3], hi[2], div, pad, float(scale)};
    } catch (const Json::exception&) { return {}; }

    cv::Mat Apply(const cv::Mat& src) const {
        if (!channels || src.depth() != CV_8U || (src.channels() != channels && src.channels() != 1)) return src;
        const int w = src.cols, h = src.rows;
        auto round = [](float x) { return int64_t(std::round(x)); };
        auto nw = std::max<int64_t>(minW, std::min<int64_t>(round(w * factor), maxW));
        auto nh = std::max<int64_t>(minH, std::min<int64_t>(round(h * factor), maxH));
        float scale = std::min(float(nw) / w, float(nh) / h);
        nw = round(w * scale); nh = round(h * scale);
        if (nw < minW) { nw = minW; nh = round(h * nw / float(w)); }
        if (nh < minH) { nh = minH; nw = round(w * nh / float(h)); }
        if (nw > maxW) { nw = maxW; nh = round(h * nw / float(w)); }
        if (nh > maxH) { nh = maxH; nw = round(w * nh / float(h)); }
        const auto pw = (nw + divisor - 1) / divisor * divisor, ph = (nh + divisor - 1) / divisor * divisor;
        if (nw < 1 || nh < 1 || pw < std::max(loW, minW) || ph < std::max(loH, minH) ||
            pw > std::min(hiW, maxW) || ph > std::min(hiH, maxH)) return src;
        cv::Mat resized, padded;
        if (nw == w && nh == h) resized = src;
        else cv::resize(src, resized, cv::Size(int(nw), int(nh)), 0, 0, cv::INTER_LINEAR);
        if (nw == pw && nh == ph) return resized;
        cv::copyMakeBorder(resized, padded, 0, int(ph-nh), 0, int(pw-nw), cv::BORDER_CONSTANT | cv::BORDER_ISOLATED, cv::Scalar::all(pad));
        return padded;
    }
};
}}}
