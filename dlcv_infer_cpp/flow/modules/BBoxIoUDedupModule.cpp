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
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

/// post_process/bbox_iou_dedup, features/bbox_iou_dedup
class BBoxIoUDedupModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
private:
    struct BoxGeometry {
        bool IsRotated = false;
        std::array<double, 4> Xyxy = {0.0, 0.0, 0.0, 0.0};
        std::vector<cv::Point2f> Polygon;
        std::array<double, 4> Aabb = {0.0, 0.0, 0.0, 0.0};
        double Area = 0.0;
    };

    struct Candidate {
        int EntryIndex = -1;
        int DetIndex = -1;
        bool IsRotated = false;
        std::array<double, 4> Xyxy = {0.0, 0.0, 0.0, 0.0};
        std::vector<cv::Point2f> Polygon;
        std::array<double, 4> Aabb = {0.0, 0.0, 0.0, 0.0};
        double Area = 0.0;
        bool HasScore = false;
        double Score = 0.0;
    };

public:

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
    struct CachedEntryTransform {
        bool Active = false;
        bool HasRotOrShear = false;
        std::array<double, 6> CurrentToOriginal = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
    };

    static std::string FastCategoryPart(const Json& det, const char* key) {
        if (!det.is_object()) return "null";
        const auto it = det.find(key);
        if (it == det.end() || it->is_null()) return "null";
        if (it->is_number_integer()) return std::to_string(it->get<std::int64_t>());
        if (it->is_string()) {
            const std::string& s = it->get_ref<const std::string&>();
            return std::to_string(s.size()) + ":" + s;
        }
        return SerializeTokenCompact(*it);
    }

    static CachedEntryTransform BuildEntryTransform(const Json* transform) {
        CachedEntryTransform cache;
        if (transform == nullptr || transform->is_null() || IsIdentityTransform(*transform)) {
            return cache;
        }
        if (!TryBuildCurrentToOriginal(*transform, cache.CurrentToOriginal)) {
            return cache;
        }
        cache.Active = true;
        cache.HasRotOrShear = std::abs(cache.CurrentToOriginal[1]) > 1e-6 ||
                              std::abs(cache.CurrentToOriginal[3]) > 1e-6;
        return cache;
    }

    static BoxGeometry TransformGeometryWithCache(const BoxGeometry& geom, const CachedEntryTransform& tf) {
        if (!tf.Active) return geom;
        const auto& t = tf.CurrentToOriginal;
        if (geom.IsRotated || tf.HasRotOrShear) {
            const std::vector<cv::Point2f> srcPoly = !geom.Polygon.empty() ? geom.Polygon : XyxyToPolygon(geom.Xyxy);
            std::vector<cv::Point2f> dstPoly(4);
            for (size_t i = 0; i < 4; ++i) {
                const double gx = t[0] * srcPoly[i].x + t[1] * srcPoly[i].y + t[2];
                const double gy = t[3] * srcPoly[i].x + t[4] * srcPoly[i].y + t[5];
                dstPoly[i] = cv::Point2f(static_cast<float>(gx), static_cast<float>(gy));
            }
            EnsureClockwise(dstPoly);
            const double area = cv::contourArea(dstPoly);
            if (area <= 0.0 || !std::isfinite(area)) return geom;
            BoxGeometry out;
            out.IsRotated = true;
            out.Polygon = std::move(dstPoly);
            out.Aabb = PolygonAabb(out.Polygon);
            out.Area = area;
            return out;
        }

        const double gx0 = t[0] * geom.Xyxy[0] + t[1] * geom.Xyxy[1] + t[2];
        const double gy0 = t[3] * geom.Xyxy[0] + t[4] * geom.Xyxy[1] + t[5];
        const double gx1 = t[0] * geom.Xyxy[2] + t[1] * geom.Xyxy[1] + t[2];
        const double gy1 = t[3] * geom.Xyxy[2] + t[4] * geom.Xyxy[1] + t[5];
        const double gx2 = t[0] * geom.Xyxy[2] + t[1] * geom.Xyxy[3] + t[2];
        const double gy2 = t[3] * geom.Xyxy[2] + t[4] * geom.Xyxy[3] + t[5];
        const double gx3 = t[0] * geom.Xyxy[0] + t[1] * geom.Xyxy[3] + t[2];
        const double gy3 = t[3] * geom.Xyxy[0] + t[4] * geom.Xyxy[3] + t[5];
        BoxGeometry out;
        out.IsRotated = false;
        out.Xyxy = {
            std::min(std::min(gx0, gx1), std::min(gx2, gx3)),
            std::min(std::min(gy0, gy1), std::min(gy2, gy3)),
            std::max(std::max(gx0, gx1), std::max(gx2, gx3)),
            std::max(std::max(gy0, gy1), std::max(gy2, gy3))
        };
        out.Aabb = out.Xyxy;
        out.Area = BBoxArea(out.Xyxy);
        return out;
    }

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, const Json& results, Json* ownedResults) {
        const std::vector<ModuleImage>& images = imageList;

        const std::string metric = NormalizeMetric(ReadString("metric", "iou"));
        const double threshold = Clamp01(ReadDouble("iou_threshold", 0.2));
        const std::string keepStrategy = NormalizeKeepStrategy(ReadString("keep_strategy", "large_area"));
        const bool perCategory = ReadBool("per_category", true);
        const bool crossModel = ReadBool("cross_model", true);
        const std::unordered_map<int, std::string> imageGroups = crossModel ? BuildImageGroupsByIndex(images) : std::unordered_map<int, std::string>();
        std::string singleImageGroup;
        if (!imageGroups.empty()) {
            std::vector<std::string> uniqueGroups;
            for (const auto& kv : imageGroups) {
                if (std::find(uniqueGroups.begin(), uniqueGroups.end(), kv.second) == uniqueGroups.end()) {
                    uniqueGroups.push_back(kv.second);
                }
            }
            if (uniqueGroups.size() == 1) singleImageGroup = uniqueGroups.front();
        }

        std::vector<std::vector<uint8_t>> keepFlags(results.size());
        std::unordered_map<std::string, std::vector<Candidate>> grouped;

        for (int entryIdx = 0; entryIdx < static_cast<int>(results.size()); entryIdx++) {
            const Json& entry = results.at(static_cast<size_t>(entryIdx));
            if (!entry.is_object()) continue;
            if (entry.value("type", "") != "local") continue;
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;

            const Json& dets = entry.at("sample_results");
            keepFlags[static_cast<size_t>(entryIdx)].assign(dets.size(), 1);

            const int idx = entry.contains("index") ? SafeIntFromJson(entry.at("index"), -1) : -1;
            const int originIdx = entry.contains("origin_index") ? SafeIntFromJson(entry.at("origin_index"), idx) : idx;
            const Json* transformPtr = entry.contains("transform") ? &entry.at("transform") : nullptr;
            const std::string entryGroupKey = crossModel
                ? BuildCrossModelGroupKey(entry, imageGroups, singleImageGroup)
                : BuildStrictGroupKey(idx, originIdx, TransformGroupKey(transformPtr));
            const CachedEntryTransform entryTf = crossModel ? BuildEntryTransform(transformPtr) : CachedEntryTransform();

            for (int detIdx = 0; detIdx < static_cast<int>(dets.size()); detIdx++) {
                const Json& det = dets.at(static_cast<size_t>(detIdx));
                if (!det.is_object()) continue;

                BoxGeometry geom;
                if (!TryExtractBoxGeometry(det, geom)) continue;
                if (crossModel && entryTf.Active) {
                    geom = TransformGeometryWithCache(geom, entryTf);
                }

                const double area = geom.Area;
                if (area <= 0.0 || !std::isfinite(area)) continue;

                std::string groupKey;
                if (perCategory) {
                    groupKey = entryGroupKey + "|" + FastCategoryPart(det, "category_id") + "|" + FastCategoryPart(det, "category_name");
                } else {
                    groupKey = entryGroupKey + "|__all__";
                }

                double score = 0.0;
                const bool hasScore = TryExtractScore(det, score);
                grouped[groupKey].push_back(Candidate{
                    entryIdx, detIdx, geom.IsRotated, geom.Xyxy, std::move(geom.Polygon), geom.Aabb, area, hasScore, score
                });
            }
        }

        struct GridCellKey {
            std::int64_t X = 0;
            std::int64_t Y = 0;
            bool operator==(const GridCellKey& other) const noexcept {
                return X == other.X && Y == other.Y;
            }
        };
        struct GridCellKeyHash {
            size_t operator()(const GridCellKey& k) const noexcept {
                std::uint64_t h = static_cast<std::uint64_t>(k.X) * 0x9e3779b97f4a7c15ULL;
                h ^= static_cast<std::uint64_t>(k.Y) + 0x9e3779b97f4a7c15ULL + (h << 6) + (h >> 2);
                return static_cast<size_t>(h);
            }
        };

        int removedCount = 0;
        for (auto& kv : grouped) {
            std::vector<Candidate>& items = kv.second;
            std::sort(items.begin(), items.end(), [&keepStrategy](const Candidate& a, const Candidate& b) {
                if (keepStrategy == "small_area") {
                    if (a.Area != b.Area) return a.Area < b.Area;
                } else if (keepStrategy == "high_confidence") {
                    if (a.HasScore != b.HasScore) return a.HasScore;
                    if (a.HasScore && a.Score != b.Score) return a.Score > b.Score;
                } else {
                    if (a.Area != b.Area) return a.Area > b.Area;
                }
                if (a.EntryIndex != b.EntryIndex) return a.EntryIndex < b.EntryIndex;
                return a.DetIndex < b.DetIndex;
            });

            std::vector<Candidate> keptItems;
            keptItems.reserve(items.size());

            const bool useGrid = items.size() >= 64;
            double cellW = 64.0;
            double cellH = 64.0;
            if (useGrid) {
                double sumW = 0.0;
                double sumH = 0.0;
                for (const auto& item : items) {
                    sumW += std::max(1.0, item.Aabb[2] - item.Aabb[0]);
                    sumH += std::max(1.0, item.Aabb[3] - item.Aabb[1]);
                }
                cellW = std::max(16.0, std::min(4096.0, sumW / static_cast<double>(items.size())));
                cellH = std::max(16.0, std::min(4096.0, sumH / static_cast<double>(items.size())));
            }

            std::unordered_map<GridCellKey, std::vector<size_t>, GridCellKeyHash> grid;
            std::vector<size_t> overflowKept;
            std::vector<int> visitStamp(useGrid ? items.size() : 0, 0);
            int curStamp = 0;

            auto tryComputeCellBounds = [&](const std::array<double, 4>& aabb,
                                            std::int64_t& gx0, std::int64_t& gy0,
                                            std::int64_t& gx1, std::int64_t& gy1) -> bool {
                constexpr double kMaxCoord = 1e12;
                if (!std::isfinite(aabb[0]) || !std::isfinite(aabb[1]) ||
                    !std::isfinite(aabb[2]) || !std::isfinite(aabb[3]) ||
                    std::abs(aabb[0]) > kMaxCoord || std::abs(aabb[1]) > kMaxCoord ||
                    std::abs(aabb[2]) > kMaxCoord || std::abs(aabb[3]) > kMaxCoord) {
                    return false;
                }
                gx0 = static_cast<std::int64_t>(std::floor(aabb[0] / cellW));
                gy0 = static_cast<std::int64_t>(std::floor(aabb[1] / cellH));
                gx1 = static_cast<std::int64_t>(std::floor(aabb[2] / cellW));
                gy1 = static_cast<std::int64_t>(std::floor(aabb[3] / cellH));
                if (gx1 < gx0 || gy1 < gy0) return false;
                const std::int64_t spanX = gx1 - gx0 + 1;
                const std::int64_t spanY = gy1 - gy0 + 1;
                return spanX <= 64 && spanY <= 64 && (spanX * spanY) <= 64;
            };

            for (auto& item : items) {
                bool shouldDrop = false;
                if (!useGrid) {
                    for (const auto& kept : keptItems) {
                        if (IsCandidateOverlapExceeded(item, kept, threshold, metric)) {
                            shouldDrop = true;
                            break;
                        }
                    }
                } else {
                    std::int64_t gx0 = 0, gy0 = 0, gx1 = 0, gy1 = 0;
                    if (!tryComputeCellBounds(item.Aabb, gx0, gy0, gx1, gy1)) {
                        for (const auto& kept : keptItems) {
                            if (IsCandidateOverlapExceeded(item, kept, threshold, metric)) {
                                shouldDrop = true;
                                break;
                            }
                        }
                    } else {
                        for (size_t keptIdx : overflowKept) {
                            if (IsCandidateOverlapExceeded(item, keptItems[keptIdx], threshold, metric)) {
                                shouldDrop = true;
                                break;
                            }
                        }
                        if (!shouldDrop) {
                            ++curStamp;
                            for (std::int64_t gy = gy0; gy <= gy1 && !shouldDrop; ++gy) {
                                for (std::int64_t gx = gx0; gx <= gx1 && !shouldDrop; ++gx) {
                                    const auto itCell = grid.find(GridCellKey{ gx, gy });
                                    if (itCell == grid.end()) continue;
                                    for (size_t keptIdx : itCell->second) {
                                        if (visitStamp[keptIdx] == curStamp) continue;
                                        visitStamp[keptIdx] = curStamp;
                                        if (IsCandidateOverlapExceeded(item, keptItems[keptIdx], threshold, metric)) {
                                            shouldDrop = true;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (shouldDrop) {
                    if (item.EntryIndex >= 0 && static_cast<size_t>(item.EntryIndex) < keepFlags.size()) {
                        auto& flags = keepFlags[static_cast<size_t>(item.EntryIndex)];
                        if (item.DetIndex >= 0 && static_cast<size_t>(item.DetIndex) < flags.size()) {
                            flags[static_cast<size_t>(item.DetIndex)] = 0;
                        }
                    }
                    removedCount++;
                    continue;
                }

                const size_t newKeptIdx = keptItems.size();
                keptItems.push_back(std::move(item));
                if (useGrid) {
                    std::int64_t gx0 = 0, gy0 = 0, gx1 = 0, gy1 = 0;
                    if (!tryComputeCellBounds(keptItems[newKeptIdx].Aabb, gx0, gy0, gx1, gy1)) {
                        overflowKept.push_back(newKeptIdx);
                    } else {
                        for (std::int64_t gy = gy0; gy <= gy1; ++gy) {
                            for (std::int64_t gx = gx0; gx <= gx1; ++gx) {
                                grid[GridCellKey{ gx, gy }].push_back(newKeptIdx);
                            }
                        }
                    }
                }
            }
        }

        int keptCount = 0;
        Json outResults = Json::array();
        auto& outArr = outResults.get_ref<Json::array_t&>();
        outArr.reserve(results.size());
        Json::array_t* mutableEntries = (ownedResults != nullptr && ownedResults->is_array())
            ? &ownedResults->get_ref<Json::array_t&>() : nullptr;

        for (int entryIdx = 0; entryIdx < static_cast<int>(results.size()); entryIdx++) {
            const size_t eIdx = static_cast<size_t>(entryIdx);
            const Json& token = results.at(eIdx);
            if (!token.is_object() || token.value("type", "") != "local") {
                outArr.push_back(mutableEntries ? std::move((*mutableEntries)[eIdx]) : token);
                continue;
            }

            if (!token.contains("sample_results") || !token.at("sample_results").is_array()) {
                outArr.push_back(mutableEntries ? std::move((*mutableEntries)[eIdx]) : token);
                continue;
            }

            const Json& dets = token.at("sample_results");
            const std::vector<uint8_t>& flags = keepFlags[eIdx];
            if (flags.empty() && !dets.empty()) {
                keptCount += static_cast<int>(dets.size());
                outArr.push_back(mutableEntries ? std::move((*mutableEntries)[eIdx]) : token);
                continue;
            }

            Json newDets = Json::array();
            auto& newDetArr = newDets.get_ref<Json::array_t&>();
            newDetArr.reserve(dets.size());
            if (mutableEntries != nullptr) {
                auto& mutableDets = (*mutableEntries)[eIdx]["sample_results"].get_ref<Json::array_t&>();
                for (size_t detIdx = 0; detIdx < mutableDets.size(); detIdx++) {
                    if (detIdx < flags.size() && flags[detIdx] != 0) {
                        newDetArr.push_back(std::move(mutableDets[detIdx]));
                    }
                }
            } else {
                for (size_t detIdx = 0; detIdx < dets.size(); detIdx++) {
                    if (detIdx < flags.size() && flags[detIdx] != 0) {
                        newDetArr.push_back(dets.at(detIdx));
                    }
                }
            }
            keptCount += static_cast<int>(newDetArr.size());

            if (newDetArr.size() == dets.size() && mutableEntries != nullptr) {
                (*mutableEntries)[eIdx]["sample_results"] = std::move(newDets);
                outArr.push_back(std::move((*mutableEntries)[eIdx]));
                continue;
            }
            if (newDetArr.size() == dets.size()) {
                outArr.push_back(token);
                continue;
            }

            Json newEntry = mutableEntries ? std::move((*mutableEntries)[eIdx]) : token;
            newEntry["sample_results"] = std::move(newDets);
            outArr.push_back(std::move(newEntry));
        }

        this->ScalarOutputsByName["kept_count"] = keptCount;
        this->ScalarOutputsByName["removed_count"] = removedCount;
        return ModuleIO(images, std::move(outResults), Json::array());
    }

private:
    static std::unordered_map<int, std::string> BuildImageGroupsByIndex(const std::vector<ModuleImage>& images) {
        std::unordered_map<int, std::string> groups;
        for (int i = 0; i < static_cast<int>(images.size()); ++i) {
            const std::string fingerprint = ImageFingerprint(images[static_cast<size_t>(i)]);
            if (!fingerprint.empty()) {
                groups[i] = fingerprint;
            }
        }
        return groups;
    }

    static std::string BuildCrossModelGroupKey(const Json& entry,
                                               const std::unordered_map<int, std::string>& imageGroups,
                                               const std::string& singleImageGroup) {
        const int idx = entry.contains("index") ? SafeIntFromJson(entry.at("index"), -1) : -1;
        const int originIdx = entry.contains("origin_index") ? SafeIntFromJson(entry.at("origin_index"), idx) : idx;

        auto it = imageGroups.find(originIdx);
        if (it != imageGroups.end()) return std::string("image|") + it->second;
        it = imageGroups.find(idx);
        if (it != imageGroups.end()) return std::string("image|") + it->second;

        if (!singleImageGroup.empty()) return std::string("image|") + singleImageGroup;
        const std::string transformSig = TransformGroupKey(entry.contains("transform") ? &entry.at("transform") : nullptr);
        return BuildStrictGroupKey(idx, originIdx, transformSig);
    }

    static std::string BuildStrictGroupKey(int idx, int originIdx, const std::string& transformSig) {
        return std::to_string(idx) + "|" + std::to_string(originIdx) + "|" + transformSig;
    }

    static std::string ImageFingerprint(const ModuleImage& image) {
        const cv::Mat* mat = !image.OriginalImage.empty() ? &image.OriginalImage : &image.ImageObject;
        if (mat == nullptr || mat->empty()) return std::string();

        uint64_t hash = 1469598103934665603ULL;
        const std::string header = std::to_string(mat->rows) + "x" +
            std::to_string(mat->cols) + "x" +
            std::to_string(mat->channels()) + ":" +
            std::to_string(mat->type());
        UpdateHash(hash, reinterpret_cast<const unsigned char*>(header.data()), header.size());

        constexpr int patchH = 8;
        constexpr int patchW = 8;
        const std::array<std::pair<int, int>, 5> coords = {
            std::make_pair(0, 0),
            std::make_pair(0, std::max(0, mat->cols - patchW)),
            std::make_pair(std::max(0, mat->rows - patchH), 0),
            std::make_pair(std::max(0, mat->rows - patchH), std::max(0, mat->cols - patchW)),
            std::make_pair(std::max(0, mat->rows / 2 - patchH / 2), std::max(0, mat->cols / 2 - patchW / 2))
        };

        for (const auto& coord : coords) {
            const int yy = coord.first;
            const int xx = coord.second;
            const int width = std::min(patchW, mat->cols - xx);
            const int height = std::min(patchH, mat->rows - yy);
            if (width <= 0 || height <= 0) continue;

            cv::Mat patch = (*mat)(cv::Rect(xx, yy, width, height)).clone();
            if (patch.empty()) continue;
            const size_t byteCount = patch.total() * patch.elemSize();
            UpdateHash(hash, patch.ptr<unsigned char>(0), byteCount);
        }

        return std::to_string(hash);
    }

    static void UpdateHash(uint64_t& hash, const unsigned char* data, size_t size) {
        if (data == nullptr || size == 0) return;
        for (size_t i = 0; i < size; ++i) {
            hash ^= static_cast<uint64_t>(data[i]);
            hash *= 1099511628211ULL;
        }
    }

    static void EnsureClockwise(std::vector<cv::Point2f>& pts) {
        if (pts.size() != 4) return;
        double signedArea2 = 0.0;
        for (size_t i = 0; i < 4; ++i) {
            const size_t j = (i + 1) % 4;
            signedArea2 += static_cast<double>(pts[i].x) * pts[j].y - static_cast<double>(pts[j].x) * pts[i].y;
        }
        if (signedArea2 < 0.0) {
            std::reverse(pts.begin(), pts.end());
        }
    }

    static std::vector<cv::Point2f> RBoxToPolygon(double cx, double cy, double w, double h, double angleRad) {
        const double cosA = std::cos(angleRad);
        const double sinA = std::sin(angleRad);
        const double hw = w * 0.5;
        const double hh = h * 0.5;
        std::vector<cv::Point2f> pts = {
            cv::Point2f(static_cast<float>(cx - hw * cosA + hh * sinA), static_cast<float>(cy - hw * sinA - hh * cosA)),
            cv::Point2f(static_cast<float>(cx + hw * cosA + hh * sinA), static_cast<float>(cy + hw * sinA - hh * cosA)),
            cv::Point2f(static_cast<float>(cx + hw * cosA - hh * sinA), static_cast<float>(cy + hw * sinA + hh * cosA)),
            cv::Point2f(static_cast<float>(cx - hw * cosA - hh * sinA), static_cast<float>(cy - hw * sinA + hh * cosA))
        };
        EnsureClockwise(pts);
        return pts;
    }

    static std::vector<cv::Point2f> XyxyToPolygon(const std::array<double, 4>& xyxy) {
        return {
            cv::Point2f(static_cast<float>(xyxy[0]), static_cast<float>(xyxy[1])),
            cv::Point2f(static_cast<float>(xyxy[2]), static_cast<float>(xyxy[1])),
            cv::Point2f(static_cast<float>(xyxy[2]), static_cast<float>(xyxy[3])),
            cv::Point2f(static_cast<float>(xyxy[0]), static_cast<float>(xyxy[3]))
        };
    }

    static std::array<double, 4> PolygonAabb(const std::vector<cv::Point2f>& pts) {
        double minX = pts[0].x, minY = pts[0].y, maxX = pts[0].x, maxY = pts[0].y;
        for (size_t i = 1; i < pts.size(); ++i) {
            minX = std::min(minX, static_cast<double>(pts[i].x));
            minY = std::min(minY, static_cast<double>(pts[i].y));
            maxX = std::max(maxX, static_cast<double>(pts[i].x));
            maxY = std::max(maxY, static_cast<double>(pts[i].y));
        }
        return {minX, minY, maxX, maxY};
    }

    static bool TryExtractBoxGeometry(const Json& det, BoxGeometry& geom) {
        if (!det.is_object() || !det.contains("bbox")) return false;
        const Json& bb = det.at("bbox");
        if (bb.is_array()) {
            if (bb.size() == 5) {
                double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, ang = 0.0;
                if (!TryReadDouble(bb.at(0), cx) || !TryReadDouble(bb.at(1), cy) ||
                    !TryReadDouble(bb.at(2), w) || !TryReadDouble(bb.at(3), h) ||
                    !TryReadDouble(bb.at(4), ang)) {
                    return false;
                }
                if (!std::isfinite(cx) || !std::isfinite(cy) || !std::isfinite(w) || !std::isfinite(h) || !std::isfinite(ang)) {
                    return false;
                }
                if (w <= 0.0 || h <= 0.0) return false;
                geom.IsRotated = true;
                geom.Polygon = RBoxToPolygon(cx, cy, w, h, ang);
                geom.Aabb = PolygonAabb(geom.Polygon);
                geom.Area = w * h;
                return true;
            }
            if (bb.size() == 4) {
                const bool withAngle = det.contains("with_angle") && det.at("with_angle").is_boolean() && det.at("with_angle").get<bool>();
                double ang = 0.0;
                if (withAngle && det.contains("angle") && !det.at("angle").is_boolean() &&
                    TryReadDouble(det.at("angle"), ang) && std::isfinite(ang) && ang > -99.0) {
                    double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0;
                    if (!TryReadDouble(bb.at(0), cx) || !TryReadDouble(bb.at(1), cy) ||
                        !TryReadDouble(bb.at(2), w) || !TryReadDouble(bb.at(3), h)) {
                        return false;
                    }
                    if (!std::isfinite(cx) || !std::isfinite(cy) || !std::isfinite(w) || !std::isfinite(h)) {
                        return false;
                    }
                    if (w <= 0.0 || h <= 0.0) return false;
                    geom.IsRotated = true;
                    geom.Polygon = RBoxToPolygon(cx, cy, w, h, ang);
                    geom.Aabb = PolygonAabb(geom.Polygon);
                    geom.Area = w * h;
                    return true;
                }
                std::array<double, 4> xyxy = {0.0, 0.0, 0.0, 0.0};
                if (!TryExtractBboxXyxy(det, xyxy)) return false;
                geom.IsRotated = false;
                geom.Xyxy = xyxy;
                geom.Aabb = xyxy;
                geom.Area = BBoxArea(xyxy);
                return true;
            }
            return false;
        }
        if (bb.is_object() && bb.contains("cx") && bb.contains("cy") && bb.contains("w") && bb.contains("h")) {
            double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, ang = 0.0;
            if (!TryReadDouble(bb.at("cx"), cx) || !TryReadDouble(bb.at("cy"), cy) ||
                !TryReadDouble(bb.at("w"), w) || !TryReadDouble(bb.at("h"), h)) {
                return false;
            }
            if (bb.contains("angle") && !bb.at("angle").is_null()) {
                if (!TryReadDouble(bb.at("angle"), ang)) return false;
            } else if (bb.contains("theta") && !bb.at("theta").is_null()) {
                if (!TryReadDouble(bb.at("theta"), ang)) return false;
            }
            if (!std::isfinite(cx) || !std::isfinite(cy) || !std::isfinite(w) || !std::isfinite(h) || !std::isfinite(ang)) {
                return false;
            }
            if (w <= 0.0 || h <= 0.0) return false;
            geom.IsRotated = true;
            geom.Polygon = RBoxToPolygon(cx, cy, w, h, ang);
            geom.Aabb = PolygonAabb(geom.Polygon);
            geom.Area = w * h;
            return true;
        }
        return false;
    }

    static bool TryExtractBboxXyxy(const Json& det, std::array<double, 4>& bbox) {
        if (!det.is_object() || !det.contains("bbox") || !det.at("bbox").is_array()) return false;
        const Json& arr = det.at("bbox");
        if (arr.size() != 4) return false;

        double x = 0.0, y = 0.0, w = 0.0, h = 0.0;
        if (!TryReadDouble(arr.at(0), x) || !TryReadDouble(arr.at(1), y) ||
            !TryReadDouble(arr.at(2), w) || !TryReadDouble(arr.at(3), h)) {
            return false;
        }
        if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(w) || !std::isfinite(h)) {
            return false;
        }

        double x1 = x;
        double y1 = y;
        double x2 = x + w;
        double y2 = y + h;
        if (x2 < x1) std::swap(x1, x2);
        if (y2 < y1) std::swap(y1, y2);
        if (x2 <= x1 || y2 <= y1) return false;

        bbox = {x1, y1, x2, y2};
        return true;
    }

    static BoxGeometry TransformGeometryToGlobal(const BoxGeometry& geom, const Json* transform) {
        if (transform == nullptr || transform->is_null() || IsIdentityTransform(*transform)) return geom;

        std::array<double, 6> t = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
        if (!TryBuildCurrentToOriginal(*transform, t)) return geom;

        const bool hasRotOrShear = std::abs(t[1]) > 1e-6 || std::abs(t[3]) > 1e-6;
        if (geom.IsRotated || hasRotOrShear) {
            const std::vector<cv::Point2f> srcPoly = !geom.Polygon.empty() ? geom.Polygon : XyxyToPolygon(geom.Xyxy);
            std::vector<cv::Point2f> dstPoly(4);
            for (size_t i = 0; i < 4; ++i) {
                const double gx = t[0] * srcPoly[i].x + t[1] * srcPoly[i].y + t[2];
                const double gy = t[3] * srcPoly[i].x + t[4] * srcPoly[i].y + t[5];
                dstPoly[i] = cv::Point2f(static_cast<float>(gx), static_cast<float>(gy));
            }
            EnsureClockwise(dstPoly);
            const double area = cv::contourArea(dstPoly);
            if (area <= 0.0 || !std::isfinite(area)) return geom;
            BoxGeometry out;
            out.IsRotated = true;
            out.Polygon = std::move(dstPoly);
            out.Aabb = PolygonAabb(out.Polygon);
            out.Area = area;
            return out;
        }

        auto mapPoint = [&t](double x, double y) -> std::pair<double, double> {
            return {
                t[0] * x + t[1] * y + t[2],
                t[3] * x + t[4] * y + t[5]
            };
        };
        const std::array<std::pair<double, double>, 4> points = {
            mapPoint(geom.Xyxy[0], geom.Xyxy[1]),
            mapPoint(geom.Xyxy[2], geom.Xyxy[1]),
            mapPoint(geom.Xyxy[2], geom.Xyxy[3]),
            mapPoint(geom.Xyxy[0], geom.Xyxy[3])
        };
        double minX = points[0].first, minY = points[0].second;
        double maxX = points[0].first, maxY = points[0].second;
        for (size_t i = 1; i < points.size(); ++i) {
            minX = std::min(minX, points[i].first);
            minY = std::min(minY, points[i].second);
            maxX = std::max(maxX, points[i].first);
            maxY = std::max(maxY, points[i].second);
        }
        BoxGeometry out;
        out.IsRotated = false;
        out.Xyxy = {minX, minY, maxX, maxY};
        out.Aabb = out.Xyxy;
        out.Area = BBoxArea(out.Xyxy);
        return out;
    }

    static bool IsCandidateOverlapExceeded(const Candidate& cand,
                                           const Candidate& kept,
                                           double threshold,
                                           const std::string& metric) {
        const auto& a1 = cand.Aabb;
        const auto& a2 = kept.Aabb;
        if (a1[2] <= a2[0] || a2[2] <= a1[0] || a1[3] <= a2[1] || a2[3] <= a1[1]) {
            return false;
        }

        if (!cand.IsRotated && !kept.IsRotated) {
            return IsOverlapExceeded(cand.Xyxy, kept.Xyxy, threshold, metric);
        }

        const std::vector<cv::Point2f> poly1 = !cand.Polygon.empty() ? cand.Polygon : XyxyToPolygon(cand.Xyxy);
        const std::vector<cv::Point2f> poly2 = !kept.Polygon.empty() ? kept.Polygon : XyxyToPolygon(kept.Xyxy);
        const double area1 = cand.Area;
        const double area2 = kept.Area;
        const double minArea = std::min(area1, area2);
        if (minArea <= 0.0) return false;

        double interArea = 0.0;
        try {
            std::vector<cv::Point2f> interPoly;
            interArea = cv::intersectConvexConvex(poly1, poly2, interPoly);
            if (!std::isfinite(interArea)) interArea = 0.0;
            interArea = std::max(0.0, std::min(interArea, minArea));
        } catch (...) {
            return IsOverlapExceeded(a1, a2, threshold, metric);
        }

        if (metric == "ios") {
            return (interArea / minArea) > threshold;
        }
        const double unionArea = area1 + area2 - interArea;
        if (unionArea <= 0.0) return false;
        return (interArea / unionArea) > threshold;
    }

    static bool TryBuildCurrentToOriginal(const Json& transform, std::array<double, 6>& currentToOriginal) {
        if (!transform.is_object()) return false;

        std::array<double, 6> originalToCurrent = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
        if (transform.contains("affine_2x3") &&
            transform.at("affine_2x3").is_array() &&
            transform.at("affine_2x3").size() >= 6) {
            const Json& flat = transform.at("affine_2x3");
            for (size_t i = 0; i < 6; ++i) {
                originalToCurrent[i] = SafeDoubleFromJson(flat.at(i), 0.0);
            }
        } else {
            int cropX = 0, cropY = 0, cropW = 0, cropH = 0;
            if (!TryReadCropBox(transform, cropX, cropY, cropW, cropH)) return false;
            if (!transform.contains("affine_matrix") ||
                !transform.at("affine_matrix").is_array() ||
                transform.at("affine_matrix").size() < 2) {
                return false;
            }

            const Json& matrix = transform.at("affine_matrix");
            if (!matrix.at(0).is_array() || !matrix.at(1).is_array() ||
                matrix.at(0).size() < 3 || matrix.at(1).size() < 3) {
                return false;
            }

            const double a00 = SafeDoubleFromJson(matrix.at(0).at(0), 0.0);
            const double a01 = SafeDoubleFromJson(matrix.at(0).at(1), 0.0);
            const double a02 = SafeDoubleFromJson(matrix.at(0).at(2), 0.0);
            const double a10 = SafeDoubleFromJson(matrix.at(1).at(0), 0.0);
            const double a11 = SafeDoubleFromJson(matrix.at(1).at(1), 0.0);
            const double a12 = SafeDoubleFromJson(matrix.at(1).at(2), 0.0);
            originalToCurrent = {
                a00,
                a01,
                a02 - a00 * cropX - a01 * cropY,
                a10,
                a11,
                a12 - a10 * cropX - a11 * cropY
            };
        }

        return InvertAffine2x3(originalToCurrent, currentToOriginal);
    }

    static bool InvertAffine2x3(const std::array<double, 6>& a, std::array<double, 6>& inv) {
        const double det = a[0] * a[4] - a[1] * a[3];
        if (std::abs(det) < 1e-12) return false;

        const double invDet = 1.0 / det;
        const double ia = a[4] * invDet;
        const double ib = -a[1] * invDet;
        const double ic = -a[3] * invDet;
        const double id = a[0] * invDet;
        const double itx = -(ia * a[2] + ib * a[5]);
        const double ity = -(ic * a[2] + id * a[5]);
        inv = {ia, ib, itx, ic, id, ity};
        return true;
    }

    static double BBoxArea(const std::array<double, 4>& bbox) {
        return std::max(0.0, bbox[2] - bbox[0]) * std::max(0.0, bbox[3] - bbox[1]);
    }

    static std::string NormalizeMetric(std::string metricRaw) {
        auto trim = [](std::string& s) {
            while (!s.empty() && std::isspace(static_cast<unsigned char>(s.front()))) s.erase(s.begin());
            while (!s.empty() && std::isspace(static_cast<unsigned char>(s.back()))) s.pop_back();
        };
        trim(metricRaw);
        std::transform(metricRaw.begin(), metricRaw.end(), metricRaw.begin(), [](unsigned char c){ return static_cast<char>(std::tolower(c)); });
        if (metricRaw == "ios") return "ios";
        return "iou";
    }

    static std::string NormalizeKeepStrategy(std::string strategyRaw) {
        while (!strategyRaw.empty() && std::isspace(static_cast<unsigned char>(strategyRaw.front()))) strategyRaw.erase(strategyRaw.begin());
        while (!strategyRaw.empty() && std::isspace(static_cast<unsigned char>(strategyRaw.back()))) strategyRaw.pop_back();
        std::transform(strategyRaw.begin(), strategyRaw.end(), strategyRaw.begin(), [](unsigned char c){ return static_cast<char>(std::tolower(c)); });
        if (strategyRaw == "small_area" || strategyRaw == "high_confidence") return strategyRaw;
        return "large_area";
    }

    static bool TryExtractScore(const Json& det, double& score) {
        score = 0.0;
        if (!det.is_object() || !det.contains("score")) return false;
        const Json& token = det.at("score");
        if (token.is_null() || token.is_boolean()) return false;
        double parsed = 0.0;
        if (!TryReadDouble(token, parsed) || !std::isfinite(parsed)) return false;
        score = parsed;
        return true;
    }

    static double Clamp01(double v) {
        if (std::isnan(v) || std::isinf(v)) return 0.0;
        if (v < 0.0) return 0.0;
        if (v > 1.0) return 1.0;
        return v;
    }

    static bool IsOverlapExceeded(const std::array<double, 4>& a,
                                  const std::array<double, 4>& b,
                                  double threshold,
                                  const std::string& metric) {
        if (metric == "ios") return ComputeIoS(a, b) > threshold;
        return ComputeIoU(a, b) > threshold;
    }

    static double ComputeIoU(const std::array<double, 4>& a, const std::array<double, 4>& b) {
        const double inter = IntersectionArea(a, b);
        if (inter <= 0.0) return 0.0;
        const double areaA = BBoxArea(a);
        const double areaB = BBoxArea(b);
        const double uni = areaA + areaB - inter;
        if (uni <= 0.0) return 0.0;
        return inter / uni;
    }

    static double ComputeIoS(const std::array<double, 4>& a, const std::array<double, 4>& b) {
        const double inter = IntersectionArea(a, b);
        if (inter <= 0.0) return 0.0;
        const double areaA = BBoxArea(a);
        const double areaB = BBoxArea(b);
        const double smaller = std::min(areaA, areaB);
        if (smaller <= 0.0) return 0.0;
        return inter / smaller;
    }

    static double IntersectionArea(const std::array<double, 4>& a, const std::array<double, 4>& b) {
        const double x1 = std::max(a[0], b[0]);
        const double y1 = std::max(a[1], b[1]);
        const double x2 = std::min(a[2], b[2]);
        const double y2 = std::min(a[3], b[3]);
        const double w = std::max(0.0, x2 - x1);
        const double h = std::max(0.0, y2 - y1);
        return w * h;
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/bbox_iou_dedup", BBoxIoUDedupModule);
DLCV_FLOW_REGISTER_MODULE("features/bbox_iou_dedup", BBoxIoUDedupModule);

} // namespace flow
} // namespace dlcv_infer
