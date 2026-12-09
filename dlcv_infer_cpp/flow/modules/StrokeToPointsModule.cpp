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

namespace dlcv_infer {
namespace flow {

// -------------------- StrokeToPoints (简化版) --------------------
class StrokeToPointsModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        // counts_dict: { category_name: count }
        std::unordered_map<std::string, int> counts;
        try {
            if (Properties.is_object() && Properties.contains("counts_dict") && Properties.at("counts_dict").is_object()) {
                for (auto it = Properties.at("counts_dict").begin(); it != Properties.at("counts_dict").end(); ++it) {
                    try { counts[it.key()] = it.value().get<int>(); } catch (...) {}
                }
            }
        } catch (...) {}
        const int pointW = std::max(1, ReadInt("point_width", 10));
        const int pointH = std::max(1, ReadInt("point_height", 10));
        if (counts.empty()) return ModuleIO(images, Json::array(), Json::array());

        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object()) continue;
            Json entry = token;
            if (entry.value("type", "") != "local") continue;

            int W = 0, H = 0;
            try {
                if (entry.contains("transform") && entry.at("transform").is_object()) {
                    const Json& t = entry.at("transform");
                    if (t.contains("output_size") && t.at("output_size").is_array() && t.at("output_size").size() >= 2) {
                        W = t.at("output_size").at(0).get<int>();
                        H = t.at("output_size").at(1).get<int>();
                    }
                }
            } catch (...) {}
            if ((W <= 0 || H <= 0) && entry.contains("index")) {
                const int idx = entry.value("index", 0);
                if (idx >= 0 && idx < static_cast<int>(images.size()) && !images[static_cast<size_t>(idx)].ImageObject.empty()) {
                    W = images[static_cast<size_t>(idx)].ImageObject.cols;
                    H = images[static_cast<size_t>(idx)].ImageObject.rows;
                }
            }
            if (W <= 0 || H <= 0) {
                try {
                    if (entry.contains("transform") && entry.at("transform").is_object()) {
                        W = entry.at("transform").value("original_width", 0);
                        H = entry.at("transform").value("original_height", 0);
                    }
                } catch (...) {}
            }
            if (W <= 0 || H <= 0) continue;

            std::unordered_map<std::string, cv::Mat> maskByCat;
            if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                for (const auto& s : entry.at("sample_results")) {
                    if (!s.is_object()) continue;
                    const std::string cat = s.value("category_name", "");
                    if (cat.empty() || !counts.count(cat)) continue;
                    if (!s.contains("mask_rle") || !s.at("mask_rle").is_object()) continue;

                    cv::Mat localMask = MaskInfoToMat(s.at("mask_rle"));
                    if (localMask.empty()) continue;

                    int x0 = 0, y0 = 0, roiW = localMask.cols, roiH = localMask.rows;
                    try {
                        if (s.contains("bbox") && s.at("bbox").is_array() && s.at("bbox").size() >= 4) {
                            const Json& bb = s.at("bbox");
                            if (bb.size() == 4) {
                                x0 = static_cast<int>(std::llround(bb.at(0).get<double>()));
                                y0 = static_cast<int>(std::llround(bb.at(1).get<double>()));
                                roiW = std::max(0, static_cast<int>(std::llround(std::abs(bb.at(2).get<double>()))));
                                roiH = std::max(0, static_cast<int>(std::llround(std::abs(bb.at(3).get<double>()))));
                            } else {
                                const double cx = bb.at(0).get<double>();
                                const double cy = bb.at(1).get<double>();
                                roiW = std::max(0, static_cast<int>(std::llround(std::abs(bb.at(2).get<double>()))));
                                roiH = std::max(0, static_cast<int>(std::llround(std::abs(bb.at(3).get<double>()))));
                                x0 = static_cast<int>(std::llround(cx - roiW / 2.0));
                                y0 = static_cast<int>(std::llround(cy - roiH / 2.0));
                            }
                        }
                    } catch (...) {}
                    if (roiW <= 0 || roiH <= 0) continue;

                    cv::Mat patch = localMask;
                    if (patch.cols != roiW || patch.rows != roiH) {
                        cv::Mat resized;
                        cv::resize(patch, resized, cv::Size(roiW, roiH), 0, 0, cv::INTER_NEAREST);
                        patch = resized;
                    }

                    int ix0 = std::max(0, x0);
                    int iy0 = std::max(0, y0);
                    int ix1 = std::min(W, x0 + patch.cols);
                    int iy1 = std::min(H, y0 + patch.rows);
                    const int rw = ix1 - ix0;
                    const int rh = iy1 - iy0;
                    if (rw <= 0 || rh <= 0) continue;
                    const int sx0 = ix0 - x0;
                    const int sy0 = iy0 - y0;

                    if (!maskByCat.count(cat)) {
                        maskByCat[cat] = cv::Mat(H, W, CV_8UC1, cv::Scalar(0));
                    }
                    cv::Mat& dst = maskByCat[cat];
                    cv::Mat roiDst = dst(cv::Rect(ix0, iy0, rw, rh));
                    cv::Mat roiSrc = patch(cv::Rect(sx0, sy0, rw, rh));
                    cv::bitwise_or(roiDst, roiSrc, roiDst);
                }
            }

            Json pointsItems = Json::array();
            for (const auto& kv : counts) {
                const std::string& cat = kv.first;
                const int cnt = std::max(0, kv.second);
                if (cnt <= 0) continue;
                if (!maskByCat.count(cat)) continue;
                cv::Mat& m = maskByCat[cat];
                std::vector<cv::Point> pts;
                cv::findNonZero(m, pts);
                if (pts.empty()) continue;
                const int step = std::max(1, static_cast<int>(pts.size() / static_cast<size_t>(cnt)));
                for (int i = 0; i < cnt; i++) {
                    const cv::Point p = pts[static_cast<size_t>((i * step) % static_cast<int>(pts.size()))];
                    int bx = p.x - pointW / 2;
                    int by = p.y - pointH / 2;
                    bx = std::max(0, std::min(W - 1, bx));
                    by = std::max(0, std::min(H - 1, by));
                    Json det = Json::object();
                    det["category_id"] = 0;
                    det["category_name"] = cat;
                    det["score"] = 1.0;
                    det["bbox"] = Json::array({ bx, by, pointW, pointH });
                    det["with_bbox"] = true;
                    det["with_mask"] = false;
                    det["with_angle"] = false;
                    det["angle"] = -100.0;
                    pointsItems.push_back(det);
                }
            }

            entry["sample_results"] = pointsItems;
            outResults.push_back(entry);
        }

        return ModuleIO(images, outResults, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("features/stroke_to_points", StrokeToPointsModule);

} // namespace flow
} // namespace dlcv_infer
