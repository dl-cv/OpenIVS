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

namespace dlcv_infer {
namespace flow {

static std::unordered_set<std::string> ToLabelSet(const Json& v) {
    std::unordered_set<std::string> set;
    try {
        if (v.is_array()) {
            for (const auto& it : v) {
                if (it.is_string()) {
                    const std::string s = it.get<std::string>();
                    if (!s.empty()) set.insert(s);
                }
            }
        } else if (v.is_string()) {
            const std::string s = v.get<std::string>();
            if (!s.empty()) set.insert(s);
        }
    } catch (...) {}
    return set;
}

static void GetRotationAffineCcwDeg(int angleCcw, int w, int h, std::vector<double>& A, int& newW, int& newH) {
    const int a = ((angleCcw % 360) + 360) % 360;
    if (a == 90) {
        // (x,y)->(y, W-1-x)
        A = { 0, 1, 0, -1, 0, static_cast<double>(w - 1) };
        newW = h; newH = w;
    } else if (a == 180) {
        A = { -1, 0, static_cast<double>(w - 1), 0, -1, static_cast<double>(h - 1) };
        newW = w; newH = h;
    } else if (a == 270) {
        // (x,y)->(H-1-y, x)
        A = { 0, -1, static_cast<double>(h - 1), 1, 0, 0 };
        newW = h; newH = w;
    } else {
        A = { 1,0,0, 0,1,0 };
        newW = w; newH = h;
    }
}

/// features/image_rotate_by_cls
class ImageRotateByClsModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json resultsDet = resultList.is_array() ? resultList : Json::array();

        if (images.empty()) {
            return ModuleIO(std::vector<ModuleImage>(), resultsDet, Json::array());
        }

        const auto set90 = ToLabelSet(Properties.value("rotate90_labels", Json::array()));
        const auto set180 = ToLabelSet(Properties.value("rotate180_labels", Json::array()));
        const auto set270 = ToLabelSet(Properties.value("rotate270_labels", Json::array()));
        const bool rotateAffineImage = ReadBool("rotate_affine_img", true);

        const std::vector<ModuleImage> emptyClsImages;
        const std::vector<ModuleImage>& clsImages = ExtraInputsIn.empty() ? emptyClsImages : ExtraInputsIn[0].ImageList;
        const Json clsResults = (!ExtraInputsIn.empty() && ExtraInputsIn[0].ResultList.is_array())
            ? ExtraInputsIn[0].ResultList
            : Json::array();

        auto relations = GetFlowRelations();
        relations->RegisterImages(images);
        relations->RegisterImages(clsImages);
        const FlowResultLookup clsLookup(clsResults, clsImages, relations, true, true);
        const FlowResultLookup detLookup(resultsDet, images, relations, true, true);

        std::vector<ModuleImage> outImages;
        outImages.reserve(images.size());
        std::unordered_map<int, int> inIdxToOutIdx;
        std::unordered_map<int, TransformationState> imgNewStates;
        std::unordered_map<int, std::vector<double>> imgAffine; // current->new
        std::unordered_map<int, int> imgAngleDeg;

        for (int i = 0; i < static_cast<int>(images.size()); i++) {
            const ModuleImage& wrap = images[static_cast<size_t>(i)];

            std::string label = clsLookup.Top1Label(wrap, i);
            if (label.empty()) {
                label = detLookup.Top1Label(wrap, i);
            }

            int angleCcw = 0;
            if (!label.empty()) {
                if (set90.count(label)) angleCcw = 90;
                else if (set180.count(label)) angleCcw = 180;
                else if (set270.count(label)) angleCcw = 270;
            }

            if (angleCcw % 360 == 0) {
                inIdxToOutIdx[i] = static_cast<int>(outImages.size());
                outImages.push_back(wrap);
                continue;
            }

            if (rotateAffineImage && !wrap.AffineImage.empty()) {
                const cv::Mat& affineImg = wrap.AffineImage;
                std::vector<double> affineA;
                int affineW = affineImg.cols;
                int affineH = affineImg.rows;
                int newAffineW = affineW;
                int newAffineH = affineH;
                GetRotationAffineCcwDeg(angleCcw, affineW, affineH, affineA, newAffineW, newAffineH);

                cv::Mat matA(2, 3, CV_64FC1);
                matA.at<double>(0,0)=affineA[0]; matA.at<double>(0,1)=affineA[1]; matA.at<double>(0,2)=affineA[2];
                matA.at<double>(1,0)=affineA[3]; matA.at<double>(1,1)=affineA[4]; matA.at<double>(1,2)=affineA[5];
                cv::Mat rotatedAffine;
                cv::warpAffine(affineImg, rotatedAffine, matA, cv::Size(newAffineW, newAffineH));

                ModuleImage child = wrap;
                child.AffineImage = rotatedAffine;
                inIdxToOutIdx[i] = static_cast<int>(outImages.size());
                outImages.push_back(std::move(child));
                continue;
            }

            if (wrap.ImageObject.empty()) continue;
            const cv::Mat baseImg = wrap.ImageObject;
            const int w = baseImg.cols;
            const int h = baseImg.rows;

            std::vector<double> A;
            int newW = w, newH = h;
            GetRotationAffineCcwDeg(angleCcw, w, h, A, newW, newH);
            imgAffine[i] = A;
            imgAngleDeg[i] = angleCcw;

            cv::Mat matA(2, 3, CV_64FC1);
            matA.at<double>(0,0)=A[0]; matA.at<double>(0,1)=A[1]; matA.at<double>(0,2)=A[2];
            matA.at<double>(1,0)=A[3]; matA.at<double>(1,1)=A[4]; matA.at<double>(1,2)=A[5];
            cv::Mat rotated;
            cv::warpAffine(baseImg, rotated, matA, cv::Size(newW, newH));

            const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                ? wrap.TransformState
                : TransformationState(w, h);
            const TransformationState childState = parentState.DeriveChild(A, newW, newH);
            imgNewStates[i] = childState;

            inIdxToOutIdx[i] = static_cast<int>(outImages.size());
            outImages.push_back(wrap.DeriveTransform(rotated, childState));
        }

        relations->RegisterImages(outImages);

        // 更新检测结果坐标（仅处理 resultsDet；分类结果不透传）
        const ChannelMatcher matcher(images, relations);
        const bool hasAnyId = matcher.HasAnyIdMatch(resultsDet);
        Json outResults = Json::array();
        for (const auto& token : resultsDet) {
            if (!token.is_object()) { outResults.push_back(token); continue; }
            Json entry = token;
            if (entry.value("type", "") != "local") { outResults.push_back(entry); continue; }

            ChannelMatchOptions opts;
            opts.StrictId = hasAnyId;
            opts.PreferTransform = false;
            opts.AllowOriginFallback = !hasAnyId;
            const int idx = matcher.MatchPos(entry, opts);

            if (idx < 0 || idx >= static_cast<int>(images.size()) || !imgAffine.count(idx) || !imgNewStates.count(idx)) {
                outResults.push_back(entry);
                continue;
            }

            const std::vector<double>& A = imgAffine[idx];
            entry["transform"] = imgNewStates[idx].ToJson();
            auto itOut = inIdxToOutIdx.find(idx);
            if (itOut != inIdxToOutIdx.end() && itOut->second >= 0 &&
                static_cast<size_t>(itOut->second) < outImages.size()) {
                entry["index"] = itOut->second;
                entry["image_id"] = outImages[static_cast<size_t>(itOut->second)].ImageId;
            }

            if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                Json newSamples = Json::array();
                for (auto so : entry.at("sample_results")) {
                    if (!so.is_object()) { newSamples.push_back(so); continue; }
                    if (!so.contains("bbox") || !so.at("bbox").is_array() || so.at("bbox").size() < 4) {
                        newSamples.push_back(so); continue;
                    }
                    Json bbox = so.at("bbox");
                    bool withAngle = false;
                    double ang = -100.0;
                    try { withAngle = so.value("with_angle", false); } catch (...) { withAngle = false; }
                    try { ang = so.value("angle", -100.0); } catch (...) { ang = -100.0; }
                    if ((!withAngle || ang <= -99.0) && bbox.size() >= 5) { try { ang = bbox.at(4).get<double>(); withAngle = true; } catch (...) {} }

                    if (withAngle && ang > -99.0) {
                        // rotated bbox: transform center + angle
                        double cx = bbox.at(0).get<double>();
                        double cy = bbox.at(1).get<double>();
                        double ww = bbox.at(2).get<double>();
                        double hh = bbox.at(3).get<double>();
                        const cv::Point2f nc = Apply2x3(A, cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)));
                        const double rotRad = (static_cast<double>(imgAngleDeg[idx]) * kPi / 180.0);
                        const double newAng = std::fmod(ang + rotRad + kPi, 2.0 * kPi) - kPi;
                        if (bbox.size() >= 5) {
                            so["bbox"] = Json::array({ nc.x, nc.y, ww, hh, newAng });
                        } else {
                            so["bbox"] = Json::array({ nc.x, nc.y, ww, hh });
                        }
                        so["with_angle"] = true;
                        so["angle"] = newAng;
                        newSamples.push_back(so);
                    } else {
                        // axis bbox: transform 4 corners then AABB
                        const double x = bbox.at(0).get<double>();
                        const double y = bbox.at(1).get<double>();
                        const double ww = bbox.at(2).get<double>();
                        const double hh = bbox.at(3).get<double>();
                        std::vector<cv::Point2f> pts = {
                            Apply2x3(A, cv::Point2f(static_cast<float>(x), static_cast<float>(y))),
                            Apply2x3(A, cv::Point2f(static_cast<float>(x+ww), static_cast<float>(y))),
                            Apply2x3(A, cv::Point2f(static_cast<float>(x+ww), static_cast<float>(y+hh))),
                            Apply2x3(A, cv::Point2f(static_cast<float>(x), static_cast<float>(y+hh))),
                        };
                        float minx = pts[0].x, miny = pts[0].y, maxx = pts[0].x, maxy = pts[0].y;
                        for (const auto& p : pts) {
                            minx = std::min(minx, p.x); miny = std::min(miny, p.y);
                            maxx = std::max(maxx, p.x); maxy = std::max(maxy, p.y);
                        }
                        so["bbox"] = Json::array({ minx, miny, std::max(1.0f, maxx - minx), std::max(1.0f, maxy - miny) });
                        so["with_bbox"] = true;
                        so["with_angle"] = false;
                        so["angle"] = -100.0;
                        newSamples.push_back(so);
                    }
                }
                entry["sample_results"] = newSamples;
            }

            outResults.push_back(entry);
        }

        return ModuleIO(std::move(outImages), std::move(outResults), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("pre_process/image_rotate_by_cls", ImageRotateByClsModule);
DLCV_FLOW_REGISTER_MODULE("features/image_rotate_by_cls", ImageRotateByClsModule);

} // namespace flow
} // namespace dlcv_infer
