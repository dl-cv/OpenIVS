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
#include <map>
#include <tuple>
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

    static bool GetCells(const std::array<double, 4>& box, std::vector<uint64_t>& cells) {
        cells.clear();
        int p[4];
        for (int i = 0; i < 4; ++i) {
            if (!(std::abs(box[i]) < 1e10)) return false;
            p[i] = static_cast<int>(std::floor(box[i] / 256));
        }
        if (p[2] < p[0] || p[3] < p[1] || int64_t(p[2] - p[0] + 1) * (p[3] - p[1] + 1) > 256) return false;
        for (int y = p[1]; y <= p[3]; ++y)
            for (int x = p[0]; x <= p[2]; ++x)
                cells.push_back((uint64_t(uint32_t(y)) << 32) | uint32_t(x));
        return true;
    }

public:

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json empty = Json::array();
        const Json& results = resultList.is_array() ? resultList : empty;

        std::string metric = NormalizeMetric(ReadString("metric", "iou"));
        const double threshold = Clamp01(ReadDouble("iou_threshold", 0.2));
        const std::string keepStrategy = NormalizeKeepStrategy(ReadString("keep_strategy", "large_area"));
        const bool perCategory = ReadBool("per_category", true);
        const bool crossModel = ReadBool("cross_model", true);
        const ImageGroupIndex imageGroups = crossModel ? BuildImageGroups(images) : ImageGroupIndex{};

        std::unordered_map<int, std::vector<bool>> keepFlags;
        std::unordered_map<std::string, std::vector<Candidate>> grouped;

        for (int entryIdx = 0; entryIdx < static_cast<int>(results.size()); entryIdx++) {
            const Json& entry = results.at(static_cast<size_t>(entryIdx));
            if (!entry.is_object()) continue;
            if (entry.value("type", "") != "local") continue;
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;

            const Json& dets = entry.at("sample_results");
            keepFlags[entryIdx] = std::vector<bool>(dets.size(), true);

            const int idx = entry.contains("index") ? SafeIntFromJson(entry.at("index"), -1) : -1;
            const int originIdx = entry.contains("origin_index") ? SafeIntFromJson(entry.at("origin_index"), idx) : idx;
            const std::string transformSig = TransformGroupKey(entry.contains("transform") ? &entry.at("transform") : nullptr);
            const std::string entryGroupKey = crossModel
                ? BuildCrossModelGroupKey(entry, imageGroups)
                : BuildStrictGroupKey(idx, originIdx, transformSig);

            for (int detIdx = 0; detIdx < static_cast<int>(dets.size()); detIdx++) {
                const Json& det = dets.at(static_cast<size_t>(detIdx));
                if (!det.is_object()) continue;

                BoxGeometry geom;
                if (!TryExtractBoxGeometry(det, geom)) continue;
                if (crossModel) {
                    geom = TransformGeometryToGlobal(geom, entry.contains("transform") ? &entry.at("transform") : nullptr);
                }

                const double area = geom.Area;
                if (area <= 0.0 || !std::isfinite(area)) continue;

                std::string groupKey;
                if (perCategory) {
                    const std::string catId = det.contains("category_id") ? SerializeTokenCompact(det.at("category_id")) : "null";
                    const std::string catName = det.contains("category_name") ? SerializeTokenCompact(det.at("category_name")) : "null";
                    groupKey = entryGroupKey + "|" + catId + "|" + catName;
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

            std::vector<const Candidate*> keptItems;
            std::unordered_map<uint64_t, std::vector<size_t>> grid;
            std::vector<uint64_t> cells;
            const bool useGrid = items.size() > 64;
            const size_t blocks = useGrid ? (items.size() + 63) / 64 : 0;
            std::vector<size_t> large, visitedStamp(blocks);
            std::vector<uint64_t> bits(blocks);
            size_t stamp = 0;
            for (const auto& item : items) {
                bool shouldDrop = false;
                const bool indexed = useGrid && GetCells(item.Aabb, cells);
                bool scan = !indexed || keptItems.size() <= 64;
                size_t first = blocks, end = 0;
                if (!scan) {
                    ++stamp;
                    // 每次查询仅重置命中的位图块，保持原候选顺序。
                    auto mark = [&](const std::vector<size_t>& bucket) {
                        for (size_t index : bucket) {
                            const size_t block = index >> 6;
                            if (visitedStamp[block] != stamp) {
                                visitedStamp[block] = stamp;
                                bits[block] = 0;
                                first = std::min(first, block);
                                end = std::max(end, block + 1);
                            }
                            bits[block] |= uint64_t(1) << (index & 63);
                        }
                    };
                    mark(large);
                    size_t visits = large.size();
                    for (auto cell : cells) {
                        auto it = grid.find(cell);
                        if (it == grid.end()) continue;
                        visits += it->second.size();
                        if (visits >= keptItems.size()) { scan = true; break; }
                        mark(it->second);
                    }
                }
                const size_t count = scan ? keptItems.size() : end * 64;
                for (size_t i = scan ? 0 : first * 64; i < count; ++i) {
                    if (!scan) {
                        const size_t block = i >> 6;
                        if (visitedStamp[block] != stamp) { i |= 63; continue; }
                        if (!(bits[block] & (uint64_t(1) << (i & 63)))) continue;
                    }
                    const auto& kept = *keptItems[i];
                    if (IsCandidateOverlapExceeded(item, kept, threshold, metric)) {
                        shouldDrop = true;
                        break;
                    }
                }

                if (shouldDrop) {
                    auto it = keepFlags.find(item.EntryIndex);
                    if (it != keepFlags.end()) {
                        std::vector<bool>& flags = it->second;
                        if (item.DetIndex >= 0 && item.DetIndex < static_cast<int>(flags.size())) {
                            flags[static_cast<size_t>(item.DetIndex)] = false;
                        }
                    }
                    removedCount++;
                    continue;
                }

                if (indexed) {
                    for (auto cell : cells) grid[cell].push_back(keptItems.size());
                } else if (useGrid) large.push_back(keptItems.size());
                keptItems.push_back(&item);
            }
        }

        int keptCount = 0;
        Json outResults = Json::array();
        for (int entryIdx = 0; entryIdx < static_cast<int>(results.size()); entryIdx++) {
            const Json& token = results.at(static_cast<size_t>(entryIdx));
            if (!token.is_object() || token.value("type", "") != "local") {
                outResults.push_back(token);
                continue;
            }

            if (!token.contains("sample_results") || !token.at("sample_results").is_array()) {
                outResults.push_back(token);
                continue;
            }

            const Json& dets = token.at("sample_results");
            auto it = keepFlags.find(entryIdx);
            if (it == keepFlags.end()) {
                keptCount += static_cast<int>(dets.size());
                outResults.push_back(token);
                continue;
            }

            const std::vector<bool>& flags = it->second;
            if (std::find(flags.begin(), flags.end(), false) == flags.end()) {
                keptCount += static_cast<int>(dets.size());
                outResults.push_back(token);
                continue;
            }
            Json newDets = Json::array();
            for (int detIdx = 0; detIdx < static_cast<int>(dets.size()); detIdx++) {
                if (detIdx < static_cast<int>(flags.size()) && flags[static_cast<size_t>(detIdx)]) {
                    newDets.push_back(dets.at(static_cast<size_t>(detIdx)));
                }
            }
            keptCount += static_cast<int>(newDets.size());

            Json newEntry = Json::object();
            for (auto p = token.begin(); p != token.end(); ++p)
                if (p.key() != "sample_results") newEntry[p.key()] = p.value();
            newEntry["sample_results"] = std::move(newDets);
            outResults.push_back(std::move(newEntry));
        }

        this->ScalarOutputsByName["kept_count"] = keptCount;
        this->ScalarOutputsByName["removed_count"] = removedCount;
        return ModuleIO(images, std::move(outResults), Json::array());
    }

private:
    struct ImageGroupIndex {
        std::unordered_map<std::int64_t, std::string> ByImageId;
        std::unordered_map<int, std::string> ByOriginIndex;
        std::unordered_map<int, std::string> ByIndex;
        std::unordered_map<int, int> OriginIndexBySlot;
        std::unordered_set<std::int64_t> AmbiguousImageIds;
        std::unordered_set<int> AmbiguousOriginIndices;
        std::string SingleImageGroup;
    };

    static ImageGroupIndex BuildImageGroups(const std::vector<ModuleImage>& images) {
        ImageGroupIndex index;
        std::map<std::tuple<uintptr_t, int, int, size_t, int>, std::string> cache;
        auto insertUnique = [](auto& map, auto& ambiguous, auto key, const std::string& fingerprint) {
            if (ambiguous.count(key) > 0) return;
            auto it = map.find(key);
            if (it == map.end()) {
                map.emplace(key, fingerprint);
            } else if (it->second != fingerprint) {
                map.erase(it);
                ambiguous.insert(key);
            }
        };

        std::string singleCandidate;
        bool multipleFingerprints = false;
        for (int i = 0; i < static_cast<int>(images.size()); ++i) {
            const auto& image = images[i];
            const auto& mat = image.OriginalImage.empty() ? image.ImageObject : image.OriginalImage;
            if (mat.empty()) continue;
            auto key = std::make_tuple(reinterpret_cast<uintptr_t>(mat.data), mat.cols, mat.rows, mat.step[0], mat.type());
            auto inserted = cache.try_emplace(key);
            if (inserted.second) inserted.first->second = ImageFingerprint(image);
            const auto& fingerprint = inserted.first->second;
            if (fingerprint.empty()) continue;

            index.ByIndex[i] = fingerprint;
            index.OriginIndexBySlot[i] = image.OriginalIndex;
            if (image.ImageId > 0) {
                insertUnique(index.ByImageId, index.AmbiguousImageIds, image.ImageId, fingerprint);
            }
            if (image.OriginalIndex >= 0) {
                insertUnique(index.ByOriginIndex, index.AmbiguousOriginIndices, image.OriginalIndex, fingerprint);
            }
            if (singleCandidate.empty()) {
                singleCandidate = fingerprint;
            } else if (singleCandidate != fingerprint) {
                multipleFingerprints = true;
            }
        }
        if (!multipleFingerprints && !singleCandidate.empty()) {
            index.SingleImageGroup = std::move(singleCandidate);
        }
        return index;
    }

    static std::string BuildCrossModelGroupKey(const Json& entry, const ImageGroupIndex& imageGroups) {
        const std::int64_t imageId = ParseEntryImageId(entry);
        if (imageId > 0) {
            auto itId = imageGroups.ByImageId.find(imageId);
            if (itId != imageGroups.ByImageId.end()) return std::string("image|") + itId->second;
        }

        const int idx = entry.contains("index") ? SafeIntFromJson(entry.at("index"), -1) : -1;
        const bool hasOriginIdx = entry.contains("origin_index") && !entry.at("origin_index").is_null();
        const int originIdx = hasOriginIdx ? SafeIntFromJson(entry.at("origin_index"), -1) : idx;

        if (originIdx >= 0) {
            auto itOrig = imageGroups.ByOriginIndex.find(originIdx);
            if (itOrig != imageGroups.ByOriginIndex.end()) return std::string("image|") + itOrig->second;
        }
        if (idx >= 0) {
            auto itIdx = imageGroups.ByIndex.find(idx);
            if (itIdx != imageGroups.ByIndex.end()) {
                auto itSlotOrig = imageGroups.OriginIndexBySlot.find(idx);
                const int slotOrig = itSlotOrig != imageGroups.OriginIndexBySlot.end() ? itSlotOrig->second : -1;
                if (!hasOriginIdx || originIdx < 0 || slotOrig == originIdx) {
                    return std::string("image|") + itIdx->second;
                }
            }
        }
        // 兼容未显式区分 OriginalIndex（均保持默认 0）的合成测试或多图调用。
        if (originIdx >= 0 && imageGroups.AmbiguousOriginIndices.count(0) > 0) {
            auto itFallback = imageGroups.ByIndex.find(originIdx);
            auto itSlotOrig = imageGroups.OriginIndexBySlot.find(originIdx);
            if (itFallback != imageGroups.ByIndex.end() &&
                itSlotOrig != imageGroups.OriginIndexBySlot.end() &&
                itSlotOrig->second == 0) {
                return std::string("image|") + itFallback->second;
            }
        }

        if (!imageGroups.SingleImageGroup.empty()) return std::string("image|") + imageGroups.SingleImageGroup;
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
