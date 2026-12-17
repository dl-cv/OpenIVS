#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/FlowModuleHelpers.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <exception>
#include <iomanip>
#include <limits>
#include <sstream>
#include <stdexcept>
#include <string>
#include <system_error>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "opencv2/imgproc.hpp"
#include "flow/utils/MaskRleUtils.h"
#include "flow/utils/ResultPolygon.h"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

class MaskToRBoxModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        Json outResults = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(outResults));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json outResults = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(outResults));
    }

private:
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json outResults) {
        const std::vector<ModuleImage>& images = imageList;
        if (!outResults.is_array()) outResults = Json::array();
        auto& outEntries = outResults.get_ref<Json::array_t&>();

        auto NormalizeAngleLe90Rad = [](double aRad) -> double {
            double x = aRad;
            x = std::fmod(x + kPi / 2.0, kPi);
            if (x < 0) x += kPi;
            x -= kPi / 2.0;
            return x;
        };

        struct WorkItem final {
            size_t EntrySlot = 0;
            Json* DetPtr = nullptr;
            float OffsetX = 0.0f;
            float OffsetY = 0.0f;
            const Json* MaskInfoPtr = nullptr;
            bool Valid = false;
            cv::RotatedRect Rect;
        };

        std::vector<WorkItem> workItems;
        std::vector<size_t> maskComputeIndices;
        std::vector<bool> entryHasSamples(outEntries.size(), false);
        workItems.reserve(outEntries.size() * 2);

        for (size_t entryIdx = 0; entryIdx < outEntries.size(); ++entryIdx) {
            Json& entry = outEntries[entryIdx];
            if (!entry.is_object() || entry.value("type", "") != "local") {
                continue;
            }
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                continue;
            }
            entryHasSamples[entryIdx] = true;
            auto& srcDetArr = entry["sample_results"].get_ref<Json::array_t&>();
            for (auto& dToken : srcDetArr) {
                if (!dToken.is_object()) continue;
                Json& d = dToken;

                const bool hasPrecomputedRect = d.contains("mask_min_area_rect")
                    && d.at("mask_min_area_rect").is_array()
                    && d.at("mask_min_area_rect").size() >= 5;
                if (!hasPrecomputedRect && (!d.contains("mask_rle") || !d.at("mask_rle").is_object())) {
                    continue; // 与 C# 对齐：无 mask_rle 直接跳过该条
                }
                if (!d.contains("bbox") || !d.at("bbox").is_array() || d.at("bbox").size() < 4) continue;
                const Json& bbox = d.at("bbox");

                WorkItem item;
                item.EntrySlot = entryIdx;
                item.DetPtr = &d;
                try {
                    item.OffsetX = static_cast<float>(bbox.at(0).get<double>());
                    item.OffsetY = static_cast<float>(bbox.at(1).get<double>());
                } catch (...) {
                    continue;
                }

                if (hasPrecomputedRect) {
                    try {
                        const Json& maskRect = d.at("mask_min_area_rect");
                        item.Rect = cv::RotatedRect(
                            cv::Point2f(
                                static_cast<float>(maskRect.at(0).get<double>()),
                                static_cast<float>(maskRect.at(1).get<double>())),
                            cv::Size2f(
                                static_cast<float>(std::abs(maskRect.at(2).get<double>())),
                                static_cast<float>(std::abs(maskRect.at(3).get<double>()))),
                            static_cast<float>(maskRect.at(4).get<double>()));
                        item.Valid = true;
                    } catch (...) {
                        continue;
                    }
                } else {
                    item.MaskInfoPtr = &d.at("mask_rle");
                    maskComputeIndices.push_back(workItems.size());
                }
                workItems.push_back(item);
            }
        }

        auto evaluateMaskWorkItem = [](WorkItem& item) {
            item.Valid = (item.MaskInfoPtr != nullptr) &&
                TryComputeMinAreaRectFromMaskInfo(*item.MaskInfoPtr, item.Rect);
        };

        if (maskComputeIndices.size() >= 16) {
            struct ThreadJoinGuard final {
                std::vector<std::thread>& Threads;
                ~ThreadJoinGuard() {
                    for (auto& th : Threads) {
                        if (th.joinable()) th.join();
                    }
                }
            };
            const unsigned int hw = std::thread::hardware_concurrency();
            const size_t maxWorkers = std::min<size_t>(8, hw > 0 ? static_cast<size_t>(hw) : 4);
            const size_t total = maskComputeIndices.size();
            const size_t workerCount = std::min(maxWorkers, std::max<size_t>(1, total / 4));
            if (workerCount > 1) {
                std::vector<std::thread> workers;
                workers.reserve(workerCount);
                std::vector<std::exception_ptr> workerExceptions(workerCount);
                ThreadJoinGuard joinGuard{ workers };
                const size_t chunkSize = (total + workerCount - 1) / workerCount;
                size_t coveredEnd = 0;
                for (size_t w = 0; w < workerCount; ++w) {
                    const size_t beginIdx = w * chunkSize;
                    if (beginIdx >= total) break;
                    const size_t endIdx = std::min(total, beginIdx + chunkSize);
                    try {
                        workers.emplace_back([&, w, beginIdx, endIdx]() {
                            try {
                                for (size_t m = beginIdx; m < endIdx; ++m) {
                                    evaluateMaskWorkItem(workItems[maskComputeIndices[m]]);
                                }
                            } catch (...) {
                                workerExceptions[w] = std::current_exception();
                            }
                        });
                        coveredEnd = endIdx;
                    } catch (const std::system_error&) {
                        // 线程派生受限时，由当前线程串行完成剩余分片。
                        break;
                    }
                }
                for (size_t m = coveredEnd; m < total; ++m) {
                    evaluateMaskWorkItem(workItems[maskComputeIndices[m]]);
                }
                for (auto& th : workers) {
                    if (th.joinable()) th.join();
                }
                for (const auto& ex : workerExceptions) {
                    if (ex) std::rethrow_exception(ex);
                }
            } else {
                for (size_t idx : maskComputeIndices) {
                    evaluateMaskWorkItem(workItems[idx]);
                }
            }
        } else {
            for (size_t idx : maskComputeIndices) {
                evaluateMaskWorkItem(workItems[idx]);
            }
        }

        std::vector<Json> newDetsBySlot(outEntries.size());
        for (size_t i = 0; i < outEntries.size(); ++i) {
            if (entryHasSamples[i]) {
                newDetsBySlot[i] = Json::array();
            }
        }

        for (auto& item : workItems) {
            if (!item.Valid || item.DetPtr == nullptr) continue;

            cv::RotatedRect rr = item.Rect;
            rr.center += cv::Point2f(item.OffsetX, item.OffsetY);

            float rw = rr.size.width;
            float rh = rr.size.height;
            float angDeg = rr.angle;
            if (rw < rh) {
                std::swap(rw, rh);
                angDeg += 90.0f;
            }
            const double angRad = NormalizeAngleLe90Rad(static_cast<double>(angDeg) * kPi / 180.0);

            Json& d = *item.DetPtr;
            d.erase("mask_rle");
            d.erase("_mask_identity");
            d.erase("mask");
            d.erase("mask_min_area_rect");
            d.erase("mask_area");
            d["bbox"] = Json::array({ rr.center.x, rr.center.y, rw, rh, angRad });
            d["with_angle"] = true;
            d["angle"] = angRad;
            newDetsBySlot[item.EntrySlot].get_ref<Json::array_t&>().push_back(std::move(d));
        }

        for (size_t i = 0; i < outEntries.size(); ++i) {
            if (entryHasSamples[i]) {
                outEntries[i]["sample_results"] = std::move(newDetsBySlot[i]);
            }
        }

        return ModuleIO(images, std::move(outResults), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/mask_to_rbox", MaskToRBoxModule);
DLCV_FLOW_REGISTER_MODULE("features/mask_to_rbox", MaskToRBoxModule);

/// post_process/rbox_correction, features/rbox_correction
class RBoxCorrectionModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        const int fillVal = ReadInt("fill_value", 0);

        auto relations = GetFlowRelations();
        relations->RegisterImages(images);
        const ChannelMatcher matcher(images, relations);
        const bool hasAnyId = matcher.HasAnyIdMatch(results);
        ChannelMatchOptions matchOpts;
        matchOpts.StrictId = hasAnyId;
        matchOpts.AllowOriginFallback = !hasAnyId;

        std::unordered_map<int, std::vector<const Json*>> imgIdxToEntries;
        for (const auto& token : results) {
            if (!token.is_object() || token.value("type", "") != "local") continue;
            const int idx = matcher.MatchPos(token, matchOpts);
            if (idx >= 0) imgIdxToEntries[idx].push_back(&token);
        }

        std::vector<ModuleImage> outImages;
        outImages.reserve(images.size());

        std::unordered_map<int, int> inIdxToOutIdx;
        std::unordered_map<int, std::vector<double>> imgA;
        std::unordered_map<int, TransformationState> imgState;

        for (int i = 0; i < static_cast<int>(images.size()); i++) {
            const ModuleImage& wrap = images[static_cast<size_t>(i)];
            if (wrap.ImageObject.empty()) { continue; }

            double refAngleRad = 0.0;
            bool found = false;
            auto it = imgIdxToEntries.find(i);
            if (it != imgIdxToEntries.end()) {
                for (const Json* entryPtr : it->second) {
                    if (entryPtr == nullptr || !entryPtr->contains("transform") || !entryPtr->at("transform").is_object()) continue;
                    try {
                        const Json& a23 = entryPtr->at("transform").at("affine_2x3");
                        if (a23.is_array() && a23.size() >= 6) {
                            const double a = a23.at(0).get<double>();
                            const double c = a23.at(3).get<double>();
                            refAngleRad = std::atan2(c, a);
                            found = true;
                            break;
                        }
                    } catch (...) {}
                }
            }
            if (!found) {
                inIdxToOutIdx[i] = static_cast<int>(outImages.size());
                outImages.push_back(wrap);
                continue;
            }

            const double rotDeg = -refAngleRad * 180.0 / kPi;
            const cv::Mat baseImg = wrap.ImageObject;
            const int w = baseImg.cols;
            const int h = baseImg.rows;
            const cv::Point2f center(static_cast<float>(w / 2.0), static_cast<float>(h / 2.0));
            cv::Mat rotMat = cv::getRotationMatrix2D(center, rotDeg, 1.0);

            cv::Mat rotated;
            cv::warpAffine(baseImg, rotated, rotMat, cv::Size(w, h), cv::INTER_LINEAR, cv::BORDER_CONSTANT, cv::Scalar(fillVal, fillVal, fillVal));

            std::vector<double> A = {
                rotMat.at<double>(0,0), rotMat.at<double>(0,1), rotMat.at<double>(0,2),
                rotMat.at<double>(1,0), rotMat.at<double>(1,1), rotMat.at<double>(1,2)
            };

            const TransformationState parentState = (wrap.TransformState.OriginalWidth > 0 && wrap.TransformState.OriginalHeight > 0)
                ? wrap.TransformState
                : TransformationState(w, h);
            const TransformationState childState = parentState.DeriveChild(A, w, h);
            imgA[i] = A;
            imgState[i] = childState;

            inIdxToOutIdx[i] = static_cast<int>(outImages.size());
            outImages.push_back(wrap.DeriveTransform(rotated, childState));
        }

        relations->RegisterImages(outImages);

        // 更新结果坐标（只做 bbox 坐标变换；mask 不再保证一致，移除）
        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object()) { outResults.push_back(token); continue; }
            Json entry = token;
            if (entry.value("type", "") != "local") { outResults.push_back(entry); continue; }
            const int idx = matcher.MatchPos(entry, matchOpts);
            if (idx < 0 || !imgA.count(idx) || !imgState.count(idx)) { outResults.push_back(entry); continue; }
            const std::vector<double>& A = imgA[idx];
            entry["transform"] = imgState[idx].ToJson();
            auto itOut = inIdxToOutIdx.find(idx);
            if (itOut != inIdxToOutIdx.end() && itOut->second >= 0 &&
                static_cast<size_t>(itOut->second) < outImages.size()) {
                entry["index"] = itOut->second;
                entry["image_id"] = outImages[static_cast<size_t>(itOut->second)].ImageId;
            }
            if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                Json newSrs = Json::array();
                for (auto so : entry.at("sample_results")) {
                    if (!so.is_object()) { newSrs.push_back(so); continue; }
                    if (so.contains("bbox") && so.at("bbox").is_array() && so.at("bbox").size() >= 4) {
                        Json bb = so.at("bbox");
                        const bool isRot = (bb.size() >= 5) || (so.value("with_angle", false) && so.value("angle", -100.0) > -99.0);
                        if (isRot) {
                            const double cx = bb.at(0).get<double>();
                            const double cy = bb.at(1).get<double>();
                            const double w = bb.at(2).get<double>();
                            const double h = bb.at(3).get<double>();
                            double ang = so.value("angle", -100.0);
                            if (bb.size() >= 5) ang = bb.at(4).get<double>();
                            const cv::Point2f nc(
                                static_cast<float>(A[0] * cx + A[1] * cy + A[2]),
                                static_cast<float>(A[3] * cx + A[4] * cy + A[5]));
                            so["bbox"] = Json::array({ nc.x, nc.y, w, h, ang });
                            so["with_angle"] = true;
                            so["angle"] = ang;
                        } else {
                            const double x = bb.at(0).get<double>();
                            const double y = bb.at(1).get<double>();
                            const double w = bb.at(2).get<double>();
                            const double h = bb.at(3).get<double>();
                            auto P = [&](double px, double py) -> cv::Point2f {
                                return cv::Point2f(static_cast<float>(A[0] * px + A[1] * py + A[2]),
                                                   static_cast<float>(A[3] * px + A[4] * py + A[5]));
                            };
                            std::vector<cv::Point2f> pts = { P(x,y), P(x+w,y), P(x+w,y+h), P(x,y+h) };
                            float minx=pts[0].x,miny=pts[0].y,maxx=pts[0].x,maxy=pts[0].y;
                            for (const auto& p : pts) { minx=std::min(minx,p.x); miny=std::min(miny,p.y); maxx=std::max(maxx,p.x); maxy=std::max(maxy,p.y); }
                            so["bbox"] = Json::array({ minx, miny, std::max(1.0f, maxx-minx), std::max(1.0f, maxy-miny) });
                            so["with_angle"] = false;
                            so["angle"] = -100.0;
                        }
                    }
                    TransformDetPolygonsAndPolyline(so, A);
                    so.erase("mask_rle");
                    so.erase("_mask_identity");
                    so.erase("mask");
                    newSrs.push_back(so);
                }
                entry["sample_results"] = newSrs;
            }
            outResults.push_back(entry);
        }

        return ModuleIO(std::move(outImages), std::move(outResults), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/rbox_correction", RBoxCorrectionModule);
DLCV_FLOW_REGISTER_MODULE("features/rbox_correction", RBoxCorrectionModule);

} // namespace flow
} // namespace dlcv_infer
