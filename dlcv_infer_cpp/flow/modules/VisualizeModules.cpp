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
#include "flow/utils/ResultPolygon.h"

namespace dlcv_infer {
namespace flow {

class VisualizeOnOriginalModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        const bool blackBg = ReadBool("black_background", false);
        const bool displayBbox = ReadBool("display_bbox", true);
        const bool displayText = ReadBool("display_text", true);
        const bool displayScore = ReadBool("display_score", true);
        const double fontScale = ReadDouble("font_scale", 0.5);
        const int fontThickness = std::max(1, ReadInt("font_thickness", 1));
        const cv::Scalar bboxColor = ReadColorBgr(Properties, "bbox_color", cv::Scalar(0, 255, 0));
        const cv::Scalar bboxColorRot = ReadColorBgr(Properties, "bbox_color_rot", cv::Scalar(0, 128, 255));

        // origin_index -> canvas
        std::unordered_map<int, cv::Mat> canvasMap;
        std::unordered_map<int, int> areaMap;
        for (const auto& wrap : images) {
            if (wrap.ImageObject.empty() && wrap.OriginalImage.empty()) continue;
            const int originIndex = wrap.OriginalIndex;
            const cv::Mat originMat = wrap.OriginalImage.empty() ? wrap.ImageObject : wrap.OriginalImage;
            if (originMat.empty()) continue;
            const int area = originMat.cols * originMat.rows;
            if (!areaMap.count(originIndex) || area > areaMap[originIndex]) {
                areaMap[originIndex] = area;
                if (blackBg) canvasMap[originIndex] = cv::Mat(originMat.rows, originMat.cols, originMat.type(), cv::Scalar(0,0,0));
                else canvasMap[originIndex] = originMat.clone();
            }
        }

        for (const auto& token : results) {
            if (!token.is_object()) continue;
            const Json& entry = token;
            const int originIndex = entry.value("origin_index", entry.value("index", 0));
            if (!canvasMap.count(originIndex)) continue;
            cv::Mat& target = canvasMap[originIndex];
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;

            const std::vector<double> inv2x3 = (entry.contains("transform") && entry.at("transform").is_object())
                ? Inverse2x3FromTransform(entry.at("transform"))
                : std::vector<double>{1,0,0,0,1,0};

            for (const auto& s : entry.at("sample_results")) {
                if (!s.is_object()) continue;
                if (!displayBbox) continue;
                if (!s.contains("bbox") || !s.at("bbox").is_array() || s.at("bbox").size() < 4) continue;
                const Json& bb = s.at("bbox");
                bool withAngle = s.value("with_angle", false);
                double ang = s.value("angle", -100.0);
                if ((!withAngle || ang <= -99.0) && bb.size() >= 5) { try { ang = bb.at(4).get<double>(); withAngle = true; } catch (...) {} }
                std::vector<cv::Point> pts;
                if (withAngle && ang > -99.0) {
                    const double cx = bb.at(0).get<double>();
                    const double cy = bb.at(1).get<double>();
                    const double w = std::abs(bb.at(2).get<double>());
                    const double h = std::abs(bb.at(3).get<double>());
                    const double hw = w / 2.0, hh = h / 2.0;
                    const double c = std::cos(ang), sn = std::sin(ang);
                    const double dx[4] = { -hw, hw, hw, -hw };
                    const double dy[4] = { -hh, -hh, hh, hh };
                    for (int i = 0; i < 4; i++) {
                        const double x = cx + c * dx[i] - sn * dy[i];
                        const double y = cy + sn * dx[i] + c * dy[i];
                        const cv::Point2f g = Apply2x3(inv2x3, cv::Point2f(static_cast<float>(x), static_cast<float>(y)));
                        pts.push_back(cv::Point(static_cast<int>(std::llround(g.x)), static_cast<int>(std::llround(g.y))));
                    }
                    cv::polylines(target, pts, true, bboxColorRot, 2, cv::LINE_AA);
                } else {
                    const double x = bb.at(0).get<double>();
                    const double y = bb.at(1).get<double>();
                    const double w = bb.at(2).get<double>();
                    const double h = bb.at(3).get<double>();
                    const cv::Point2f p1 = Apply2x3(inv2x3, cv::Point2f(static_cast<float>(x), static_cast<float>(y)));
                    const cv::Point2f p2 = Apply2x3(inv2x3, cv::Point2f(static_cast<float>(x+w), static_cast<float>(y)));
                    const cv::Point2f p3 = Apply2x3(inv2x3, cv::Point2f(static_cast<float>(x+w), static_cast<float>(y+h)));
                    const cv::Point2f p4 = Apply2x3(inv2x3, cv::Point2f(static_cast<float>(x), static_cast<float>(y+h)));
                    pts = { cv::Point((int)std::llround(p1.x),(int)std::llround(p1.y)),
                            cv::Point((int)std::llround(p2.x),(int)std::llround(p2.y)),
                            cv::Point((int)std::llround(p3.x),(int)std::llround(p3.y)),
                            cv::Point((int)std::llround(p4.x),(int)std::llround(p4.y)) };
                    cv::polylines(target, pts, true, bboxColor, 2, cv::LINE_AA);
                }

                const auto polyline = ReadExtraInfoPolyline(s);
                if (polyline.size() >= 2) {
                    std::vector<cv::Point> mapped;
                    mapped.reserve(polyline.size());
                    for (const auto& point : polyline) {
                        const cv::Point2f global = Apply2x3(inv2x3, point);
                        mapped.emplace_back(static_cast<int>(std::llround(global.x)),
                                            static_cast<int>(std::llround(global.y)));
                    }
                    cv::polylines(target, mapped, false, bboxColor, 2, cv::LINE_AA);
                }

                if (displayText) {
                    std::string label = s.value("category_name", "");
                    if (displayScore) {
                        try {
                            const double sc = s.value("score", 0.0);
                            char buf[64]; std::snprintf(buf, sizeof(buf), " %.2f", sc);
                            label += std::string(buf);
                        } catch (...) {}
                    }
                    if (!label.empty() && !pts.empty()) {
                        int minx = pts[0].x, miny = pts[0].y;
                        for (const auto& p : pts) { minx = std::min(minx, p.x); miny = std::min(miny, p.y); }
                        cv::putText(target, label, cv::Point(minx, std::max(0, miny - 4)),
                                    cv::FONT_HERSHEY_SIMPLEX, fontScale, cv::Scalar(0,0,0), fontThickness + 1, cv::LINE_AA);
                        cv::putText(target, label, cv::Point(minx, std::max(0, miny - 4)),
                                    cv::FONT_HERSHEY_SIMPLEX, fontScale, cv::Scalar(255,255,255), fontThickness, cv::LINE_AA);
                    }
                }
            }
        }

        std::vector<ModuleImage> outImages;
        for (const auto& kv : canvasMap) {
            const int originIndex = kv.first;
            const cv::Mat& mat = kv.second;
            if (mat.empty()) continue;
            TransformationState st(mat.cols, mat.rows);
            ModuleImage wrap(mat, mat, st, originIndex);
            outImages.push_back(wrap);
        }

        return ModuleIO(std::move(outImages), results, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("output/visualize", VisualizeOnOriginalModule);

class VisualizeOnLocalModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();
        const cv::Scalar bboxColor = ReadColorBgr(Properties, "bbox_color", cv::Scalar(0, 255, 0));
        const cv::Scalar bboxColorRot = ReadColorBgr(Properties, "bbox_color_rot", cv::Scalar(0, 128, 255));
        const double fontScale = ReadDouble("font_scale", 0.5);
        const int fontThickness = std::max(1, ReadInt("font_thickness", 1));

        const ChannelMatcher matcher = MatchChannel(images);
        const bool hasAnyId = matcher.HasAnyIdMatch(results);
        std::vector<std::vector<const Json*>> entriesByImage(images.size());
        for (const auto& token : results) {
            if (!token.is_object() || token.value("type", "") != "local") continue;
            ChannelMatchOptions opts;
            opts.StrictId = hasAnyId;
            opts.AllowOriginFallback = !hasAnyId;
            for (int pos : matcher.MatchPositions(token, opts)) {
                if (pos >= 0 && static_cast<size_t>(pos) < images.size()) {
                    entriesByImage[static_cast<size_t>(pos)].push_back(&token);
                }
            }
        }

        std::vector<ModuleImage> outImages;
        for (int i = 0; i < static_cast<int>(images.size()); i++) {
            const ModuleImage& wrap = images[static_cast<size_t>(i)];
            if (wrap.ImageObject.empty()) continue;
            cv::Mat canvas = wrap.ImageObject.clone();
            for (const Json* entryPtr : entriesByImage[static_cast<size_t>(i)]) {
                if (entryPtr == nullptr) continue;
                const Json& entry = *entryPtr;
                if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
                for (const auto& s : entry.at("sample_results")) {
                    if (!s.is_object()) continue;
                    if (!s.contains("bbox") || !s.at("bbox").is_array() || s.at("bbox").size() < 4) continue;
                    const Json& bb = s.at("bbox");
                    std::vector<cv::Point> bboxPoints;
                    if (bb.size() >= 5) {
                        const double cx = bb.at(0).get<double>();
                        const double cy = bb.at(1).get<double>();
                        const double halfW = std::max(1.0, std::abs(bb.at(2).get<double>())) / 2.0;
                        const double halfH = std::max(1.0, std::abs(bb.at(3).get<double>())) / 2.0;
                        const double angle = bb.at(4).get<double>();
                        const double c = std::cos(angle), sn = std::sin(angle);
                        const double dx[4] = {-halfW, halfW, halfW, -halfW};
                        const double dy[4] = {-halfH, -halfH, halfH, halfH};
                        for (int k = 0; k < 4; k++) {
                            bboxPoints.emplace_back(
                                static_cast<int>(std::llround(cx + c * dx[k] - sn * dy[k])),
                                static_cast<int>(std::llround(cy + sn * dx[k] + c * dy[k])));
                        }
                        cv::polylines(canvas, bboxPoints, true, bboxColorRot, 2, cv::LINE_AA);
                    } else {
                        const int x = static_cast<int>(std::llround(bb.at(0).get<double>()));
                        const int y = static_cast<int>(std::llround(bb.at(1).get<double>()));
                        const int w = std::max(1, static_cast<int>(std::llround(bb.at(2).get<double>())));
                        const int h = std::max(1, static_cast<int>(std::llround(bb.at(3).get<double>())));
                        cv::rectangle(canvas, cv::Rect(x, y, w, h), bboxColor, 2);
                        bboxPoints.emplace_back(x, y);
                    }

                    const auto polyline = ReadExtraInfoPolyline(s);
                    if (polyline.size() >= 2) {
                        std::vector<cv::Point> points;
                        points.reserve(polyline.size());
                        for (const auto& point : polyline) {
                            points.emplace_back(static_cast<int>(std::llround(point.x)),
                                                static_cast<int>(std::llround(point.y)));
                        }
                        cv::polylines(canvas, points, false, bboxColor, 2, cv::LINE_AA);
                    }

                    const std::string label = s.value("category_name", "");
                    if (!label.empty() && !bboxPoints.empty()) {
                        int x = bboxPoints.front().x;
                        int y = bboxPoints.front().y;
                        for (const auto& point : bboxPoints) {
                            x = std::min(x, point.x);
                            y = std::min(y, point.y);
                        }
                        cv::putText(canvas, label, cv::Point(x, std::max(0, y - 4)),
                                    cv::FONT_HERSHEY_SIMPLEX, fontScale, cv::Scalar(0,0,0), fontThickness + 1, cv::LINE_AA);
                        cv::putText(canvas, label, cv::Point(x, std::max(0, y - 4)),
                                    cv::FONT_HERSHEY_SIMPLEX, fontScale, cv::Scalar(255,255,255), fontThickness, cv::LINE_AA);
                    }
                }
            }
            outImages.push_back(wrap.DeriveTransform(canvas, wrap.TransformState));
        }
        GetFlowRelations()->RegisterImages(outImages);
        return ModuleIO(std::move(outImages), results, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("output/visualize_local", VisualizeOnLocalModule);

} // namespace flow
} // namespace dlcv_infer
