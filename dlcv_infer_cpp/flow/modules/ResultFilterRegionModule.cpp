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
#include <functional>
#include <iterator>

namespace dlcv_infer {
namespace flow {

// -------------------- ResultFilterRegion --------------------
class ResultFilterRegionModule : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        return ProcessInternal(imageList, resultList,
                               /*hasForceOriginalOverride*/ false, /*forceOriginalOverride*/ false,
                               /*hasConvertOutputOverride*/ false, /*convertOutputOverride*/ false);
    }

protected:
    using Box = std::array<int, 4>; // [x1,y1,x2,y2]

    ModuleIO ProcessInternal(const std::vector<ModuleImage>& imageList,
                             const Json& resultList,
                             bool hasForceOriginalOverride,
                             bool forceOriginalOverride,
                             bool hasConvertOutputOverride,
                             bool convertOutputOverride) {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        const int x = ReadInt("x", 0);
        const int y = ReadInt("y", 0);
        const int w = std::max(1, ReadInt("w", 100));
        const int h = std::max(1, ReadInt("h", 100));

        std::string resultRegionMode = ToLowerCopy(ReadString("result_region_mode", "any_bbox"));
        if (resultRegionMode != "any_bbox" && resultRegionMode != "top1_bbox") {
            resultRegionMode = "any_bbox";
        }

        const ChannelMatcher matcher = MatchChannel(images);
        const bool hasAnyId = matcher.HasAnyIdMatch(results);

        const bool maskMode = ToLowerCopy(ReadString("filter_mode", "legacy")) == "mask";
        const auto pickWrapIndexForEntry = [&](const Json& entry, bool shapeAware = false) -> int {
            if (!entry.is_object()) return -1;
            const std::int64_t eid = ParseEntryImageId(entry);
            if (eid > 0) {
                ChannelMatchOptions idOpts;
                idOpts.StrictId = true;
                const int idPos = matcher.MatchPos(entry, idOpts);
                if (idPos >= 0) return idPos;
            }
            if (maskMode || shapeAware || EntryHasPolygon(entry)) {
                // Limit by original image before transform/index; branch indices may have been reassigned.
                const bool hasOrigin = entry.contains("origin_index") && !entry.at("origin_index").is_null();
                const int origin = hasOrigin ? entry.at("origin_index").get<int>() : -1;
                const int indexed = entry.value("index", -1);
                const std::string sig = entry.contains("transform") && entry.at("transform").is_object()
                    ? SerializeTransformSignature(entry.at("transform")) : "";
                std::vector<int> candidates, matching;
                for (int i = 0; i < static_cast<int>(images.size()); ++i) {
                    if (hasOrigin && images[i].OriginalIndex != origin) continue;
                    candidates.push_back(i);
                    if (!sig.empty() && SerializeTransformSignature(images[i].TransformState) == sig) matching.push_back(i);
                }
                if (candidates.empty()) return -1;
                if (std::find(matching.begin(), matching.end(), indexed) != matching.end()) return indexed;
                if (matching.size() == 1) return matching[0];
                if (std::find(candidates.begin(), candidates.end(), indexed) != candidates.end()) return indexed;
                if (hasOrigin) return candidates[0];
                if (maskMode) throw std::invalid_argument("Mask mode requires origin_index or a valid image index");
                return -1;
            }

            ChannelMatchOptions opts;
            opts.StrictId = hasAnyId;
            opts.PreferTransform = true;
            opts.AllowOriginFallback = !hasAnyId;
            return matcher.MatchPos(entry, opts);
        };

        if (maskMode) {
            return ProcessMask(images, results, [&](const Json& entry) { return pickWrapIndexForEntry(entry); });
        }

        bool forceOriginal = false;
        for (const auto& token : results) {
            if (!token.is_object()) continue;
            const Json& entry = token;
            if (!CaseEquals(entry.value("type", ""), "local")) continue;

            if (!entry.contains("transform") || entry.at("transform").is_null()) {
                forceOriginal = true;
                break;
            }
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;

            const int wrapIndex = pickWrapIndexForEntry(entry);
            if (wrapIndex < 0 || wrapIndex >= static_cast<int>(images.size())) continue;
            const ModuleImage& wrap = images[static_cast<size_t>(wrapIndex)];
            const int Wc = std::max(1, wrap.ImageObject.empty() ? 1 : wrap.ImageObject.cols);
            const int Hc = std::max(1, wrap.ImageObject.empty() ? 1 : wrap.ImageObject.rows);
            int W0 = wrap.TransformState.OriginalWidth;
            int H0 = wrap.TransformState.OriginalHeight;
            if (W0 <= 0) W0 = Wc;
            if (H0 <= 0) H0 = Hc;

            for (const auto& detToken : entry.at("sample_results")) {
                if (!detToken.is_object()) continue;
                double bx1 = 0.0, by1 = 0.0, bx2 = 0.0, by2 = 0.0;
                if (!TryExtractLegacyBounds(detToken, bx1, by1, bx2, by2)) continue;
                const Box bboxCur = ClampXYXY(bx1, by1, bx2, by2, Wc, Hc);
                (void)bboxCur;

                Box bboxMetaOri{};
                bool hasMetaOri = false;
                try {
                    if (detToken.contains("metadata") && detToken.at("metadata").is_object()) {
                        const Json& meta = detToken.at("metadata");
                        if (meta.contains("global_bbox") && meta.at("global_bbox").is_array()) {
                            if (TryParseGlobalBboxToAabb(meta.at("global_bbox"), bboxMetaOri)) {
                                bboxMetaOri = ClampXYXY(
                                    static_cast<double>(bboxMetaOri[0]), static_cast<double>(bboxMetaOri[1]),
                                    static_cast<double>(bboxMetaOri[2]), static_cast<double>(bboxMetaOri[3]), W0, H0);
                                hasMetaOri = true;
                            }
                        }
                    }
                } catch (...) { hasMetaOri = false; }

                if (hasMetaOri) {
                    if (std::abs(bboxMetaOri[0] - bboxCur[0]) > 1 ||
                        std::abs(bboxMetaOri[1] - bboxCur[1]) > 1 ||
                        std::abs(bboxMetaOri[2] - bboxCur[2]) > 1 ||
                        std::abs(bboxMetaOri[3] - bboxCur[3]) > 1 ||
                        bboxMetaOri[2] > Wc + 1 || bboxMetaOri[3] > Hc + 1) {
                        forceOriginal = true;
                        break;
                    }
                }

                if (bx2 > Wc + 1 || by2 > Hc + 1) {
                    forceOriginal = true;
                    break;
                }
            }
            if (forceOriginal) break;
        }

        if (hasForceOriginalOverride) {
            forceOriginal = forceOriginalOverride;
        }
        const bool convertOutputToOriginal = hasConvertOutputOverride ? convertOutputOverride : forceOriginal;

        const auto rrInput = ReadResultRegionInput();
        const bool resultRegionConnected = rrInput.first;
        const Json resultRegionResults = rrInput.second;

        struct LegacyRegion {
            Box BBox{};
            double Score = -std::numeric_limits<double>::infinity();
            const Json* Detection;
            const Json* Entry;
            bool HasPolygon;
            int ShapeWrapIndex;
            bool Prepared = false;
            RegionMask Shape;
        };
        std::unordered_map<int, std::vector<LegacyRegion>> regionsByWrapIndex, regionsByOrigin;
        const bool anyPolygonRegion = std::any_of(resultRegionResults.begin(), resultRegionResults.end(), EntryHasPolygon) ||
            std::any_of(results.begin(), results.end(), EntryHasPolygon);
        const auto addRegion = [&](std::vector<LegacyRegion>& candidates, const LegacyRegion& region) {
            if (resultRegionMode == "top1_bbox" && !candidates.empty()) {
                if (region.Score <= candidates.front().Score) return;
                candidates.clear();
            }
            candidates.push_back(region);
        };
        if (resultRegionConnected) {
            for (const auto& token : resultRegionResults) {
                if (!token.is_object()) continue;
                const Json& regionEntry = token;
                if (!CaseEquals(regionEntry.value("type", ""), "local")) continue;
                if (!regionEntry.contains("sample_results") || !regionEntry.at("sample_results").is_array()) continue;

                const int wrapIndex = pickWrapIndexForEntry(regionEntry, anyPolygonRegion);
                if (wrapIndex < 0 || wrapIndex >= static_cast<int>(images.size())) continue;
                const ModuleImage& wrap = images[static_cast<size_t>(wrapIndex)];
                const int Wc = std::max(1, wrap.ImageObject.empty() ? 1 : wrap.ImageObject.cols);
                const int Hc = std::max(1, wrap.ImageObject.empty() ? 1 : wrap.ImageObject.rows);
                int W0 = wrap.TransformState.OriginalWidth;
                int H0 = wrap.TransformState.OriginalHeight;
                if (W0 <= 0) W0 = Wc;
                if (H0 <= 0) H0 = Hc;

                for (const auto& detToken : regionEntry.at("sample_results")) {
                    if (!detToken.is_object()) continue;
                    double bx1 = 0.0, by1 = 0.0, bx2 = 0.0, by2 = 0.0;
                    if (!TryExtractLegacyBounds(detToken, bx1, by1, bx2, by2)) continue;

                    const Box bboxCur = ClampXYXY(bx1, by1, bx2, by2, Wc, Hc);
                    Box bboxUse = bboxCur;
                    if (forceOriginal) {
                        Box bboxMetaOri{};
                        bool hasMetaOri = false;
                        try {
                            if (detToken.contains("metadata") && detToken.at("metadata").is_object()) {
                                const Json& meta = detToken.at("metadata");
                                if (meta.contains("global_bbox") && meta.at("global_bbox").is_array()) {
                                    if (TryParseGlobalBboxToAabb(meta.at("global_bbox"), bboxMetaOri)) {
                                        bboxMetaOri = ClampXYXY(
                                            static_cast<double>(bboxMetaOri[0]), static_cast<double>(bboxMetaOri[1]),
                                            static_cast<double>(bboxMetaOri[2]), static_cast<double>(bboxMetaOri[3]), W0, H0);
                                        hasMetaOri = true;
                                    }
                                }
                            }
                        } catch (...) { hasMetaOri = false; }

                        if (hasMetaOri) {
                            bboxUse = bboxMetaOri;
                        } else {
                            bboxUse = MapAabbToOriginalAndClamp(wrap.TransformState, bboxCur, W0, H0);
                        }
                    }

                    double score;
                    if (!TryExtractScore(detToken, score)) score = -std::numeric_limits<double>::infinity();
                    const LegacyRegion region{bboxUse, score, &detToken, &regionEntry, HasResultPolygon(detToken), wrapIndex};
                    addRegion(regionsByWrapIndex[wrapIndex], region);
                    if (anyPolygonRegion) addRegion(regionsByOrigin[wrap.OriginalIndex], region);
                }
            }
        }

        struct EntryWithIndex {
            Json Entry;
            int OldIndex = -1;
        };

        std::vector<EntryWithIndex> insideEntries;
        std::vector<EntryWithIndex> outsideEntries;
        std::vector<Json> others;
        std::vector<unsigned char> inFlags(images.size(), 0);
        std::vector<unsigned char> outFlags(images.size(), 0);

        bool hasAnyInside = false;

        for (const auto& token : results) {
            if (!token.is_object()) {
                others.push_back(token);
                continue;
            }
            const Json& entry = token;
            if (!CaseEquals(entry.value("type", ""), "local")) {
                others.push_back(entry);
                continue;
            }
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                others.push_back(entry);
                continue;
            }

            const int wrapIndex = pickWrapIndexForEntry(entry, anyPolygonRegion);
            auto shapeRegions = anyPolygonRegion && wrapIndex >= 0 ? regionsByOrigin.find(images[static_cast<size_t>(wrapIndex)].OriginalIndex) : regionsByOrigin.end();
            const bool hasPolygonRegion = shapeRegions != regionsByOrigin.end() &&
                std::any_of(shapeRegions->second.begin(), shapeRegions->second.end(), [](const LegacyRegion& region) { return region.HasPolygon; });
            if (wrapIndex < 0 || wrapIndex >= static_cast<int>(images.size())) {
                others.push_back(entry);
                continue;
            }

            const ModuleImage& wrap = images[static_cast<size_t>(wrapIndex)];
            const int Wc = std::max(1, wrap.ImageObject.empty() ? 1 : wrap.ImageObject.cols);
            const int Hc = std::max(1, wrap.ImageObject.empty() ? 1 : wrap.ImageObject.rows);
            int W0 = wrap.TransformState.OriginalWidth;
            int H0 = wrap.TransformState.OriginalHeight;
            if (W0 <= 0) W0 = Wc;
            if (H0 <= 0) H0 = Hc;

            const bool useOriginal = forceOriginal;
            const Box fallbackRoi = useOriginal
                ? ClampXYXY(static_cast<double>(x), static_cast<double>(y), static_cast<double>(x + w), static_cast<double>(y + h), W0, H0)
                : ClampXYXY(static_cast<double>(x), static_cast<double>(y), static_cast<double>(x + w), static_cast<double>(y + h), Wc, Hc);

            std::vector<Box> activeRois;
            auto foundRegions = regionsByWrapIndex.find(wrapIndex);
            const bool forceOutsideByEmptyRegion = resultRegionConnected && foundRegions == regionsByWrapIndex.end();
            if (!resultRegionConnected) activeRois.push_back(fallbackRoi);
            else if (!forceOutsideByEmptyRegion) {
                for (const auto& region : foundRegions->second)
                    if (!region.HasPolygon) activeRois.push_back(region.BBox);
            }

            const int spaceW = useOriginal ? W0 : Wc;
            const int spaceH = useOriginal ? H0 : Hc;

            Json inArr = Json::array();
            Json outArr = Json::array();
            for (const auto& detToken : entry.at("sample_results")) {
                if (!detToken.is_object()) {
                    outArr.push_back(detToken);
                    continue;
                }
                const Json& det = detToken;

                double bx1 = 0.0, by1 = 0.0, bx2 = 0.0, by2 = 0.0;
                if (!TryExtractLegacyBounds(det, bx1, by1, bx2, by2)) {
                    outArr.push_back(det);
                    continue;
                }

                const Box bboxCur = ClampXYXY(bx1, by1, bx2, by2, Wc, Hc);
                const bool originalPolygon = HasResultPolygon(det) && !HasResultMask(det) &&
                    (!entry.contains("transform") || entry.at("transform").is_null());
                Box bboxUse = originalPolygon && useOriginal ? ClampXYXY(bx1, by1, bx2, by2, W0, H0) : bboxCur;
                if (useOriginal && !originalPolygon) {
                    Box bboxMetaOri{};
                    bool hasMetaOri = false;
                    try {
                        if (det.contains("metadata") && det.at("metadata").is_object()) {
                            const Json& meta = det.at("metadata");
                            if (meta.contains("global_bbox") && meta.at("global_bbox").is_array()) {
                                if (TryParseGlobalBboxToAabb(meta.at("global_bbox"), bboxMetaOri)) {
                                    bboxMetaOri = ClampXYXY(
                                        static_cast<double>(bboxMetaOri[0]), static_cast<double>(bboxMetaOri[1]),
                                        static_cast<double>(bboxMetaOri[2]), static_cast<double>(bboxMetaOri[3]), W0, H0);
                                    hasMetaOri = true;
                                }
                            }
                        }
                    } catch (...) { hasMetaOri = false; }

                    if (hasMetaOri) {
                        bboxUse = bboxMetaOri;
                    } else {
                        bboxUse = MapAabbToOriginalAndClamp(wrap.TransformState, bboxCur, W0, H0);
                    }
                }

                bool isIn = false;
                bool decided = false;
                if (forceOutsideByEmptyRegion) {
                    decided = true;
                    isIn = false;
                }

                const bool hasPolygon = HasResultPolygon(det);
                if (hasPolygon || hasPolygonRegion) {
                    const auto shape = PrepareRegionMask(det, entry, wrap, resultRegionConnected || useOriginal, true);
                    if (shape.Area) {
                        if (!resultRegionConnected) {
                            const cv::Rect box(fallbackRoi[0], fallbackRoi[1], fallbackRoi[2] - fallbackRoi[0], fallbackRoi[3] - fallbackRoi[1]);
                            const cv::Rect overlap = shape.Bounds & box;
                            isIn = !overlap.empty() && cv::countNonZero(shape.Pixels(cv::Rect(overlap.tl() - shape.Bounds.tl(), overlap.size()))) > 0;
                        } else if (shapeRegions != regionsByOrigin.end()) {
                            for (auto& region : shapeRegions->second) {
                                if (!hasPolygon && !region.HasPolygon) continue;
                                if (!region.Prepared) {
                                    region.Shape = PrepareRegionMask(*region.Detection, *region.Entry, images[static_cast<size_t>(region.ShapeWrapIndex)], true, true);
                                    region.Prepared = true;
                                }
                                if (region.Shape.Area && RegionMasksMatch(shape, region.Shape, "ios", 0)) {
                                    isIn = true;
                                    break;
                                }
                            }
                        }
                    }
                    decided = isIn || hasPolygon || activeRois.empty();
                }

                if (!decided && det.contains("mask_rle") && det.at("mask_rle").is_object()) {
                    try {
                        cv::Mat maskMat = MaskInfoToMat(det.at("mask_rle"));
                        if (!maskMat.empty()) {
                            isIn = false;
                            for (const auto& roi : activeRois) {
                                if (CheckMaskOverlapWithRegion(maskMat, bboxUse, roi, spaceW, spaceH)) {
                                    isIn = true;
                                    break;
                                }
                            }
                            decided = true;
                        }
                    } catch (...) {
                        decided = false;
                    }
                }

                if (!decided && det.contains("mask_array") && det.at("mask_array").is_array()) {
                    try {
                        cv::Mat maskArray = TryParseMaskArrayToMat(det.at("mask_array"));
                        if (!maskArray.empty()) {
                            isIn = false;
                            for (const auto& roi : activeRois) {
                                if (CheckMaskOverlapWithRegion(maskArray, bboxUse, roi, spaceW, spaceH)) {
                                    isIn = true;
                                    break;
                                }
                            }
                            decided = true;
                        }
                    } catch (...) {
                        decided = false;
                    }
                }

                if (!decided) {
                    isIn = false;
                    for (const auto& roi : activeRois) {
                        if (BboxIntersects(bboxUse, roi)) {
                            isIn = true;
                            break;
                        }
                    }
                }

                Json detOut = det;
                if (convertOutputToOriginal && useOriginal) {
                    detOut = ConvertDetToOriginal(det, bboxUse, entry);
                }

                if (isIn) {
                    inArr.push_back(detOut);
                    hasAnyInside = true;
                } else {
                    outArr.push_back(detOut);
                }
            }

            if (!inArr.empty()) {
                Json entryIn = entry;
                entryIn["sample_results"] = inArr;
                if (convertOutputToOriginal && useOriginal) {
                    entryIn["transform"] = nullptr;
                    entryIn["origin_index"] = wrap.OriginalIndex;
                }
                insideEntries.push_back(EntryWithIndex{ entryIn, wrapIndex });
                if (wrapIndex >= 0 && wrapIndex < static_cast<int>(inFlags.size())) inFlags[static_cast<size_t>(wrapIndex)] = 1;
            }
            if (!outArr.empty()) {
                Json entryOut = entry;
                entryOut["sample_results"] = outArr;
                if (convertOutputToOriginal && useOriginal) {
                    entryOut["transform"] = nullptr;
                    entryOut["origin_index"] = wrap.OriginalIndex;
                }
                outsideEntries.push_back(EntryWithIndex{ entryOut, wrapIndex });
                if (wrapIndex >= 0 && wrapIndex < static_cast<int>(outFlags.size())) outFlags[static_cast<size_t>(wrapIndex)] = 1;
            }
        }

        std::vector<ModuleImage> outImagesIn;
        std::vector<ModuleImage> outImagesOut;
        for (int i = 0; i < static_cast<int>(images.size()); i++) {
            if (i >= 0 && i < static_cast<int>(inFlags.size()) && inFlags[static_cast<size_t>(i)] != 0) {
                outImagesIn.push_back(images[static_cast<size_t>(i)]);
            }
            if (i >= 0 && i < static_cast<int>(outFlags.size()) && outFlags[static_cast<size_t>(i)] != 0) {
                outImagesOut.push_back(images[static_cast<size_t>(i)]);
            }
        }

        std::unordered_map<int, int> inReindex;
        std::unordered_map<int, int> outReindex;
        int ptr = 0;
        for (int i = 0; i < static_cast<int>(inFlags.size()); i++) {
            if (inFlags[static_cast<size_t>(i)] != 0) inReindex[i] = ptr++;
        }
        ptr = 0;
        for (int i = 0; i < static_cast<int>(outFlags.size()); i++) {
            if (outFlags[static_cast<size_t>(i)] != 0) outReindex[i] = ptr++;
        }

        Json outResultsIn = Json::array();
        for (auto& item : insideEntries) {
            Json entry = item.Entry;
            auto it = inReindex.find(item.OldIndex);
            if (it != inReindex.end()) entry["index"] = it->second;
            outResultsIn.push_back(entry);
        }

        Json outResultsOut = Json::array();
        for (auto& item : outsideEntries) {
            Json entry = item.Entry;
            auto it = outReindex.find(item.OldIndex);
            if (it != outReindex.end()) entry["index"] = it->second;
            outResultsOut.push_back(entry);
        }

        for (const auto& other : others) {
            outResultsIn.push_back(other);
            outResultsOut.push_back(other);
        }

        this->ExtraOutputs.push_back(ModuleChannel(outImagesOut, outResultsOut));
        this->ScalarOutputsByName["has_positive"] = hasAnyInside;
        return ModuleIO(std::move(outImagesIn), std::move(outResultsIn), Json::array());
    }

private:
    static std::string ToLowerCopy(const std::string& s) {
        std::string out = s;
        std::transform(out.begin(), out.end(), out.begin(), [](unsigned char c) {
            return static_cast<char>(std::tolower(c));
        });
        return out;
    }

    static bool CaseEquals(const std::string& a, const std::string& b) {
        return ToLowerCopy(a) == ToLowerCopy(b);
    }

    static bool TryToDouble(const Json& token, double& outVal) {
        try {
            if (token.is_number()) {
                outVal = token.get<double>();
                return true;
            }
            if (token.is_string()) {
                outVal = std::stod(token.get<std::string>());
                return true;
            }
        } catch (...) {}
        return false;
    }

    static Box ClampXYXY(double x1, double y1, double x2, double y2, int W, int H) {
        W = std::max(1, W);
        H = std::max(1, H);
        const double a1 = std::min(x1, x2);
        const double a2 = std::max(x1, x2);
        const double b1 = std::min(y1, y2);
        const double b2 = std::max(y1, y2);

        const int ix1 = static_cast<int>(std::max(0.0, std::min(static_cast<double>(W - 1), std::floor(a1))));
        const int iy1 = static_cast<int>(std::max(0.0, std::min(static_cast<double>(H - 1), std::floor(b1))));
        const int ix2 = static_cast<int>(std::max(static_cast<double>(ix1 + 1), std::min(static_cast<double>(W), std::ceil(a2))));
        const int iy2 = static_cast<int>(std::max(static_cast<double>(iy1 + 1), std::min(static_cast<double>(H), std::ceil(b2))));
        return Box{ ix1, iy1, ix2, iy2 };
    }

    static bool BboxIntersects(const Box& a, const Box& b) {
        const int iw = std::min(a[2], b[2]) - std::max(a[0], b[0]);
        const int ih = std::min(a[3], b[3]) - std::max(a[1], b[1]);
        return iw > 0 && ih > 0;
    }

    static bool TryExtractBboxAabbCurrent(const Json& det, double& x1, double& y1, double& x2, double& y2) {
        x1 = y1 = x2 = y2 = 0.0;
        if (!det.is_object()) return false;
        if (!det.contains("bbox") || !det.at("bbox").is_array() || det.at("bbox").size() < 4) return false;
        const Json& bbox = det.at("bbox");

        bool withAngle = false;
        double angle = -100.0;
        try { withAngle = det.value("with_angle", false); } catch (...) { withAngle = false; }
        try {
            if (det.contains("angle")) {
                double av = 0.0;
                if (TryToDouble(det.at("angle"), av)) angle = av;
            }
        } catch (...) { angle = -100.0; }

        if (withAngle && angle != -100.0) {
            double cx = 0.0, cy = 0.0, bw = 0.0, bh = 0.0;
            if (!TryToDouble(bbox.at(0), cx) || !TryToDouble(bbox.at(1), cy) ||
                !TryToDouble(bbox.at(2), bw) || !TryToDouble(bbox.at(3), bh)) {
                return false;
            }
            bw = std::abs(bw);
            bh = std::abs(bh);
            if (bw <= 0.0 || bh <= 0.0) return false;
            const double angRad = std::abs(angle) > 3.2 ? (angle * kPi / 180.0) : angle;
            const double c = std::cos(angRad);
            const double s = std::sin(angRad);
            const double hw = bw / 2.0;
            const double hh = bh / 2.0;
            const std::array<std::array<double, 2>, 4> offs{{
                { -hw, -hh }, { hw, -hh }, { hw, hh }, { -hw, hh }
            }};
            double minX = 1e100, minY = 1e100, maxX = -1e100, maxY = -1e100;
            for (const auto& off : offs) {
                const double px = cx + c * off[0] - s * off[1];
                const double py = cy + s * off[0] + c * off[1];
                minX = std::min(minX, px);
                minY = std::min(minY, py);
                maxX = std::max(maxX, px);
                maxY = std::max(maxY, py);
            }
            x1 = minX; y1 = minY; x2 = maxX; y2 = maxY;
            return true;
        }

        double bx = 0.0, by = 0.0, bw = 0.0, bh = 0.0;
        if (!TryToDouble(bbox.at(0), bx) || !TryToDouble(bbox.at(1), by) ||
            !TryToDouble(bbox.at(2), bw) || !TryToDouble(bbox.at(3), bh)) {
            return false;
        }
        bw = std::abs(bw);
        bh = std::abs(bh);
        x1 = bx;
        y1 = by;
        x2 = bx + bw;
        y2 = by + bh;
        return true;
    }

    static bool TryParseGlobalBboxToAabb(const Json& gb, Box& outBox) {
        if (!gb.is_array()) return false;
        try {
            if (gb.size() == 4) {
                double a0 = 0.0, a1 = 0.0, a2 = 0.0, a3 = 0.0;
                if (!TryToDouble(gb.at(0), a0) || !TryToDouble(gb.at(1), a1) ||
                    !TryToDouble(gb.at(2), a2) || !TryToDouble(gb.at(3), a3)) {
                    return false;
                }
                if (a2 > a0 && a3 > a1) {
                    outBox = Box{
                        static_cast<int>(std::floor(a0)),
                        static_cast<int>(std::floor(a1)),
                        static_cast<int>(std::ceil(a2)),
                        static_cast<int>(std::ceil(a3))
                    };
                } else {
                    const double w = std::abs(a2);
                    const double h = std::abs(a3);
                    outBox = Box{
                        static_cast<int>(std::floor(a0)),
                        static_cast<int>(std::floor(a1)),
                        static_cast<int>(std::ceil(a0 + w)),
                        static_cast<int>(std::ceil(a1 + h))
                    };
                }
                return true;
            }
            if (gb.size() == 5) {
                double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, angle = 0.0;
                if (!TryToDouble(gb.at(0), cx) || !TryToDouble(gb.at(1), cy) ||
                    !TryToDouble(gb.at(2), w) || !TryToDouble(gb.at(3), h) ||
                    !TryToDouble(gb.at(4), angle)) {
                    return false;
                }
                w = std::abs(w);
                h = std::abs(h);
                if (w <= 0.0 || h <= 0.0) return false;
                const double angRad = std::abs(angle) > 3.2 ? (angle * kPi / 180.0) : angle;
                const double c = std::cos(angRad);
                const double s = std::sin(angRad);
                const double hw = w / 2.0;
                const double hh = h / 2.0;
                const std::array<std::array<double, 2>, 4> offs{{
                    { -hw, -hh }, { hw, -hh }, { hw, hh }, { -hw, hh }
                }};
                double minX = 1e100, minY = 1e100, maxX = -1e100, maxY = -1e100;
                for (const auto& off : offs) {
                    const double px = cx + c * off[0] - s * off[1];
                    const double py = cy + s * off[0] + c * off[1];
                    minX = std::min(minX, px);
                    minY = std::min(minY, py);
                    maxX = std::max(maxX, px);
                    maxY = std::max(maxY, py);
                }
                outBox = Box{
                    static_cast<int>(std::floor(minX)),
                    static_cast<int>(std::floor(minY)),
                    static_cast<int>(std::ceil(maxX)),
                    static_cast<int>(std::ceil(maxY))
                };
                return true;
            }
        } catch (...) {}
        return false;
    }

    static Box MapAabbToOriginalAndClamp(const TransformationState& st, const Box& bboxCur, int W0, int H0) {
        if (st.AffineMatrix2x3.size() != 6) {
            return ClampXYXY(
                static_cast<double>(bboxCur[0]), static_cast<double>(bboxCur[1]),
                static_cast<double>(bboxCur[2]), static_cast<double>(bboxCur[3]), W0, H0);
        }

        const std::vector<double> inv = TransformationState::Inverse2x3(st.AffineMatrix2x3);
        int x0 = 0;
        int y0 = 0;
        bool hasCropOffset = false;
        if (st.CropBox.size() >= 4) {
            x0 = st.CropBox[0];
            y0 = st.CropBox[1];
            hasCropOffset = (x0 != 0 || y0 != 0);
        }

        const std::array<std::array<double, 2>, 4> pts{{
            { static_cast<double>(bboxCur[0]), static_cast<double>(bboxCur[1]) },
            { static_cast<double>(bboxCur[2]), static_cast<double>(bboxCur[1]) },
            { static_cast<double>(bboxCur[2]), static_cast<double>(bboxCur[3]) },
            { static_cast<double>(bboxCur[0]), static_cast<double>(bboxCur[3]) }
        }};

        double minX = 1e100, minY = 1e100, maxX = -1e100, maxY = -1e100;
        for (const auto& p : pts) {
            const double x = p[0];
            const double y = p[1];
            double ox = inv[0] * x + inv[1] * y + inv[2];
            double oy = inv[3] * x + inv[4] * y + inv[5];
            if (hasCropOffset) {
                ox += x0;
                oy += y0;
            }
            minX = std::min(minX, ox);
            minY = std::min(minY, oy);
            maxX = std::max(maxX, ox);
            maxY = std::max(maxY, oy);
        }
        return ClampXYXY(minX, minY, maxX, maxY, W0, H0);
    }

    static bool ClampBboxAndCropMask(const Box& bboxXYXY,
                                     const cv::Mat& maskMat,
                                     int W,
                                     int H,
                                     Box& clampedBox,
                                     cv::Mat& croppedMask) {
        W = std::max(1, W);
        H = std::max(1, H);
        const int x1 = bboxXYXY[0];
        const int y1 = bboxXYXY[1];
        const int x2 = bboxXYXY[2];
        const int y2 = bboxXYXY[3];

        const int nx1 = std::max(0, std::min(W - 1, x1));
        const int ny1 = std::max(0, std::min(H - 1, y1));
        const int nx2 = std::max(nx1 + 1, std::min(W, x2));
        const int ny2 = std::max(ny1 + 1, std::min(H, y2));
        clampedBox = Box{ nx1, ny1, nx2, ny2 };

        if (maskMat.empty()) {
            croppedMask.release();
            return true;
        }

        try {
            const int dh0 = y2 - y1;
            const int dw0 = x2 - x1;
            if (dh0 <= 0 || dw0 <= 0) {
                croppedMask.release();
                return true;
            }
            if (maskMat.rows != dh0 || maskMat.cols != dw0) {
                croppedMask.release();
                return true;
            }

            const int cutL = std::max(0, nx1 - x1);
            const int cutT = std::max(0, ny1 - y1);
            const int cutR = std::max(0, x2 - nx2);
            const int cutB = std::max(0, y2 - ny2);

            const int rw = maskMat.cols - cutL - cutR;
            const int rh = maskMat.rows - cutT - cutB;
            if (rw <= 0 || rh <= 0) {
                croppedMask.release();
                return true;
            }

            const cv::Rect cropRect(cutL, cutT, rw, rh);
            croppedMask = maskMat(cropRect).clone();
            return true;
        } catch (...) {
            croppedMask.release();
            return true;
        }
    }

    static bool CheckMaskOverlapWithRegion(const cv::Mat& maskMat0,
                                           const Box& bboxXYXY,
                                           const Box& roiXYXY,
                                           int W,
                                           int H) {
        if (maskMat0.empty()) return false;
        Box clampedBbox{};
        cv::Mat croppedMask;
        if (!ClampBboxAndCropMask(bboxXYXY, maskMat0, W, H, clampedBbox, croppedMask)) return false;

        cv::Mat workMask = croppedMask.empty() ? maskMat0 : croppedMask;
        const int bw = clampedBbox[2] - clampedBbox[0];
        const int bh = clampedBbox[3] - clampedBbox[1];
        if (bw <= 0 || bh <= 0) return false;

        cv::Mat resized;
        if (workMask.cols != bw || workMask.rows != bh) {
            cv::resize(workMask, resized, cv::Size(bw, bh), 0, 0, cv::INTER_NEAREST);
            workMask = resized;
        }

        const int ix1 = std::max(clampedBbox[0], roiXYXY[0]);
        const int iy1 = std::max(clampedBbox[1], roiXYXY[1]);
        const int ix2 = std::min(clampedBbox[2], roiXYXY[2]);
        const int iy2 = std::min(clampedBbox[3], roiXYXY[3]);
        if (ix2 <= ix1 || iy2 <= iy1) return false;

        int lx1 = ix1 - clampedBbox[0];
        int ly1 = iy1 - clampedBbox[1];
        int lx2 = ix2 - clampedBbox[0];
        int ly2 = iy2 - clampedBbox[1];
        lx1 = std::max(0, std::min(bw, lx1));
        ly1 = std::max(0, std::min(bh, ly1));
        lx2 = std::max(lx1 + 1, std::min(bw, lx2));
        ly2 = std::max(ly1 + 1, std::min(bh, ly2));
        if (lx2 <= lx1 || ly2 <= ly1) return false;

        const cv::Rect roiSrc(lx1, ly1, lx2 - lx1, ly2 - ly1);
        cv::Mat sub = workMask(roiSrc);
        return cv::countNonZero(sub) > 0;
    }

    static cv::Mat TryParseMaskArrayToMat(const Json& token) {
        if (!token.is_array() || token.empty()) return cv::Mat();
        if (!token.at(0).is_array()) return cv::Mat();
        const int H = static_cast<int>(token.size());
        const int W = static_cast<int>(token.at(0).size());
        if (H <= 0 || W <= 0) return cv::Mat();

        cv::Mat mask(H, W, CV_8UC1, cv::Scalar(0));
        for (int y = 0; y < H; y++) {
            if (!token.at(static_cast<size_t>(y)).is_array() ||
                static_cast<int>(token.at(static_cast<size_t>(y)).size()) != W) {
                return cv::Mat();
            }
            for (int x = 0; x < W; x++) {
                double dv = 0.0;
                if (TryToDouble(token.at(static_cast<size_t>(y)).at(static_cast<size_t>(x)), dv) && dv > 0.0) {
                    mask.at<unsigned char>(y, x) = 255;
                }
            }
        }
        return mask;
    }

    static bool TryExtractScore(const Json& det, double& scoreOut) {
        if (!det.is_object()) return false;
        static const std::array<const char*, 3> kScoreKeys = { "score", "conf", "confidence" };
        for (const char* key : kScoreKeys) {
            try {
                if (!det.contains(key) || det.at(key).is_null()) continue;
                double v = 0.0;
                if (!TryToDouble(det.at(key), v)) continue;
                if (std::isnan(v) || std::isinf(v)) continue;
                scoreOut = v;
                return true;
            } catch (...) {}
        }
        return false;
    }

    static Json ConvertDetToOriginal(const Json& det, const Box& bboxOriXYXY, const Json& entry) {
        if (!det.is_object()) return det;
        Json d2 = det;
        const int ox1 = bboxOriXYXY[0];
        const int oy1 = bboxOriXYXY[1];
        const int ox2 = bboxOriXYXY[2];
        const int oy2 = bboxOriXYXY[3];
        const int ow = std::max(1, ox2 - ox1);
        const int oh = std::max(1, oy2 - oy1);
        d2["bbox"] = Json::array({ ox1, oy1, ow, oh });
        if (entry.contains("transform") && !entry.at("transform").is_null() && HasResultPolygon(det) && !HasResultMask(det)) {
            d2["polygon"] = MapResultPolygon(ReadResultPolygon(det), PolygonToOriginalTransform(entry.at("transform")));
        }
        try {
            Json meta = Json::object();
            if (d2.contains("metadata") && d2.at("metadata").is_object()) {
                meta = d2.at("metadata");
            }
            meta["global_bbox"] = Json::array({ ox1, oy1, ox2, oy2 });
            d2["metadata"] = std::move(meta);
        } catch (...) {}
        return d2;
    }

    // Mask 模式不回退 bbox/矩形 ROI；临时原图 mask 不改变输出几何。
    struct RegionMask {
        cv::Rect Bounds;
        cv::Mat Pixels;
        int Area = 0;
    };

    ModuleIO ProcessMask(const std::vector<ModuleImage>& images, const Json& results,
                         const std::function<int(const Json&)>& pickWrap) {
        const auto input = ReadResultRegionInput();
        if (!input.first) throw std::invalid_argument("Mask mode requires result_region input");
        const std::string metric = ToLowerCopy(ReadString("metric", "ios"));
        if (metric != "ios" && metric != "iou") throw std::invalid_argument("Mask metric must be ios or iou");
        double threshold = 0.5;
        if (Properties.contains("overlap_threshold") && !TryToDouble(Properties.at("overlap_threshold"), threshold))
            throw std::invalid_argument("Invalid mask overlap_threshold");
        if (!std::isfinite(threshold) || threshold < 0 || threshold > 1)
            throw std::invalid_argument("Mask overlap_threshold must be in [0, 1]");
        const bool top1 = ToLowerCopy(ReadString("result_region_mode", "any_bbox")) == "top1_bbox";
        std::unordered_map<int, std::vector<RegionMask>> regions;
        std::unordered_map<int, double> scores;
        for (const auto& entry : input.second) {
            if (!entry.is_object() || !CaseEquals(entry.value("type", ""), "local")) continue;
            const int index = pickWrap(entry);
            if (index < 0) continue;
            const auto& wrap = images.at(index);
            for (const auto& det : entry.value("sample_results", Json::array())) {
                if (!det.is_object()) continue;
                auto mask = PrepareRegionMask(det, entry, wrap);
                if (!mask.Area) continue;
                double score = -std::numeric_limits<double>::infinity();
                TryExtractScore(det, score);
                auto& list = regions[wrap.OriginalIndex];
                if (top1 && !list.empty() && score <= scores[wrap.OriginalIndex]) continue;
                if (top1) list.clear();
                list.push_back(std::move(mask));
                scores[wrap.OriginalIndex] = score;
            }
        }
        std::array<std::vector<std::pair<Json, int>>, 2> branchEntries;
        std::array<std::vector<bool>, 2> flags{std::vector<bool>(images.size()), std::vector<bool>(images.size())};
        Json others = Json::array();
        for (const auto& entry : results) {
            if (!entry.is_object() || !CaseEquals(entry.value("type", ""), "local") ||
                !entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                others.push_back(entry); continue;
            }
            const int index = pickWrap(entry);
            if (index < 0) throw std::invalid_argument("Mask mode cannot locate target image");
            const auto& wrap = images.at(index);
            std::array<Json, 2> split{Json::array(), Json::array()};
            for (const auto& det : entry.at("sample_results")) {
                if (!det.is_object()) continue;
                const auto mask = PrepareRegionMask(det, entry, wrap);
                bool inside = false;
                auto found = regions.find(wrap.OriginalIndex);
                if (mask.Area && found != regions.end()) {
                    for (const auto& region : found->second) {
                        if (RegionMasksMatch(mask, region, metric, threshold)) { inside = true; break; }
                    }
                }
                split[inside ? 0 : 1].push_back(det);
            }
            for (int branch = 0; branch < 2; ++branch) {
                if (split[branch].empty()) continue;
                Json copy = entry;
                copy["sample_results"] = std::move(split[branch]);
                branchEntries[branch].emplace_back(std::move(copy), index);
                flags[branch][index] = true;
            }
        }
        std::array<ModuleIO, 2> outputs;
        for (int branch = 0; branch < 2; ++branch) {
            std::vector<int> indices(images.size(), -1);
            for (size_t i = 0; i < images.size(); ++i) {
                if (!flags[branch][i]) continue;
                indices[i] = static_cast<int>(outputs[branch].ImageList.size());
                outputs[branch].ImageList.push_back(images[i]);
            }
            for (auto& item : branchEntries[branch]) {
                item.first["index"] = indices[item.second];
                outputs[branch].ResultList.push_back(std::move(item.first));
            }
            for (const auto& other : others) outputs[branch].ResultList.push_back(other);
        }
        ExtraOutputs.emplace_back(std::move(outputs[1].ImageList), std::move(outputs[1].ResultList));
        ScalarOutputsByName["has_positive"] = !branchEntries[0].empty();
        return std::move(outputs[0]);
    }

    static bool EntryHasPolygon(const Json& entry) {
        if (entry.contains("sample_results") && entry.at("sample_results").is_array())
            for (const auto& det : entry.at("sample_results")) if (HasResultPolygon(det)) return true;
        return false;
    }

    static double RoundPolygonCoordinate(double value) { return std::nearbyint(value); }

    static void PolygonBounds(const std::vector<cv::Point2d>& points, double& x1, double& y1, double& x2, double& y2) {
        x1 = x2 = points.front().x;
        y1 = y2 = points.front().y;
        for (const auto& point : points) {
            x1 = std::min(x1, point.x); y1 = std::min(y1, point.y);
            x2 = std::max(x2, point.x); y2 = std::max(y2, point.y);
        }
    }

    static bool TryExtractLegacyBounds(const Json& det, double& x1, double& y1, double& x2, double& y2) {
        if (TryExtractBboxAabbCurrent(det, x1, y1, x2, y2)) return true;
        if (HasResultMask(det)) return false;
        const auto points = ReadResultPolygon(det);
        if (points.empty()) return false;
        PolygonBounds(points, x1, y1, x2, y2);
        x1 = RoundPolygonCoordinate(x1); y1 = RoundPolygonCoordinate(y1);
        x2 = RoundPolygonCoordinate(x2) + 1; y2 = RoundPolygonCoordinate(y2) + 1;
        return true;
    }

    static RegionMask PrepareRegionMask(const Json& det, const Json& entry, const ModuleImage& wrap, bool original = true, bool legacy = false) {
        cv::Mat mask;
        std::vector<cv::Point2d> polygon;
        bool useBbox = false;
        const bool hasRle = det.contains("mask_rle") && !det.at("mask_rle").is_null();
        if (det.contains("mask_array") && !det.at("mask_array").is_null() && !(legacy && hasRle)) {
            const auto& rows = det.at("mask_array");
            if (!rows.is_array()) throw std::invalid_argument("Mask array must be two-dimensional uint8");
            if (rows.empty()) return {};
            if (!rows.at(0).is_array()) throw std::invalid_argument("Mask array must be two-dimensional uint8");
            if (rows.at(0).empty()) return {};
            mask.create(static_cast<int>(rows.size()), static_cast<int>(rows.at(0).size()), CV_8UC1);
            for (int y = 0; y < mask.rows; ++y) {
                const auto& row = rows.at(y);
                if (!row.is_array() || row.size() != static_cast<size_t>(mask.cols)) throw std::invalid_argument("Invalid mask row");
                for (int x = 0; x < mask.cols; ++x) {
                    double value = 0;
                    if (!TryToDouble(row.at(x), value) || !std::isfinite(value) || value < 0 || value > 255 || value != std::floor(value))
                        throw std::invalid_argument("Mask array must be uint8");
                    mask.at<unsigned char>(y,x) = value > 127 ? 255 : 0;
                }
            }
        } else if (hasRle) {
            mask = MaskInfoToMat(det.at("mask_rle"));
            if (mask.empty()) return {};
            cv::threshold(mask, mask, 127, 255, cv::THRESH_BINARY);
        } else if (HasResultPolygon(det)) {
            polygon = ReadResultPolygon(det);
            if (polygon.empty()) return {};
        } else useBbox = true;
        if (!useBbox && polygon.empty() && !cv::countNonZero(mask)) return {};
        int W = wrap.TransformState.OriginalWidth, H = wrap.TransformState.OriginalHeight;
        int sourceW = W, sourceH = H;
        cv::Matx23d inverse(1,0,0,0,1,0);
        if (entry.contains("transform") && !entry.at("transform").is_null()) {
            const auto& t = entry.at("transform");
            if (!t.is_object()) throw std::invalid_argument("Invalid mask transform");
            // Native affine_2x3 已融合裁剪；Python affine_matrix 需组合 crop_box。
            const bool native = t.contains("original_width");
            const int tw = native ? t.at("original_width").get<int>() : t.at("original_size").at(0).get<int>();
            const int th = native ? t.at("original_height").get<int>() : t.at("original_size").at(1).get<int>();
            if (tw != W || th != H) throw std::invalid_argument("Mask original sizes differ");
            if (t.contains("output_size")) {
                sourceW = t.at("output_size").at(0).get<int>(); sourceH = t.at("output_size").at(1).get<int>();
            } else if (!native) throw std::invalid_argument("Missing mask output_size");
            cv::Matx23d a(1,0,0,0,1,0);
            if (native) {
                if (t.contains("affine_2x3")) {
                    const auto flat = t.at("affine_2x3").get<std::vector<double>>();
                    if (flat.size() != 6) throw std::invalid_argument("Invalid mask affine");
                    for (int i = 0; i < 6; ++i) a.val[i] = flat[i];
                }
            } else {
                const auto& rows = t.at("affine_matrix");
                for (int i = 0; i < 6; ++i) a.val[i] = rows.at(i/3).at(i%3).get<double>();
                const double cx = t.at("crop_box").at(0).get<double>(), cy = t.at("crop_box").at(1).get<double>();
                a(0,2) -= a(0,0)*cx + a(0,1)*cy; a(1,2) -= a(1,0)*cx + a(1,1)*cy;
            }
            for (double v : a.val) if (!std::isfinite(v)) throw std::invalid_argument("Invalid mask affine");
            const double determinant = a(0,0)*a(1,1)-a(0,1)*a(1,0);
            if (determinant == 0 || !std::isfinite(determinant)) throw std::invalid_argument("Singular mask transform");
            cv::invertAffineTransform(a, inverse);
            for (double v : inverse.val) if (!std::isfinite(v)) throw std::invalid_argument("Invalid inverse mask transform");
        }
        if (!original) {
            W = sourceW;
            H = sourceH;
            inverse = cv::Matx23d(1,0,0,0,1,0);
        }
        if (std::min({W,H,sourceW,sourceH}) <= 0) throw std::invalid_argument("Invalid mask image size");
        int x1 = 0, y1 = 0, x2 = sourceW, y2 = sourceH;
        if (!polygon.empty()) {
            double bx1, by1, bx2, by2;
            PolygonBounds(polygon, bx1, by1, bx2, by2);
            const auto bound = [](double v, int size) { return static_cast<int>(std::max(0.0, std::min(v, static_cast<double>(size)))); };
            x1 = bound(RoundPolygonCoordinate(bx1), sourceW); y1 = bound(RoundPolygonCoordinate(by1), sourceH);
            x2 = bound(RoundPolygonCoordinate(bx2) + 1, sourceW); y2 = bound(RoundPolygonCoordinate(by2) + 1, sourceH);
            if (x2 <= x1 || y2 <= y1) return {};
            const auto coord = [](double value, int offset) {
                return static_cast<int>(RoundPolygonCoordinate(value) - offset);
            };
            std::vector<cv::Point> points;
            points.reserve(polygon.size());
            for (const auto& point : polygon) points.emplace_back(coord(point.x, x1), coord(point.y, y1));
            mask = cv::Mat(y2 - y1, x2 - x1, CV_8UC1, cv::Scalar(0));
            cv::fillPoly(mask, std::vector<std::vector<cv::Point>>{std::move(points)}, cv::Scalar(255));
        } else if (useBbox) {
            if (!det.contains("bbox") || !det.at("bbox").is_array() || det.at("bbox").size() < 4) return {};
            const auto& bbox = det.at("bbox");
            for (int i = 0; i < 4; ++i)
                if (!bbox.at(i).is_number() || !std::isfinite(bbox.at(i).get<double>())) return {};
            double bx1,by1,bx2,by2;
            if (bbox.at(2).get<double>() <= 0 || bbox.at(3).get<double>() <= 0 ||
                !TryExtractBboxAabbCurrent(det,bx1,by1,bx2,by2) ||
                !std::isfinite(bx1) || !std::isfinite(by1) || !std::isfinite(bx2) || !std::isfinite(by2)) return {};
            // 先裁到当前图，避免为图外的大框分配临时 Mask。
            x1 = static_cast<int>(std::max(0.0,std::min(static_cast<double>(sourceW),std::floor(bx1))));
            y1 = static_cast<int>(std::max(0.0,std::min(static_cast<double>(sourceH),std::floor(by1))));
            x2 = static_cast<int>(std::max(0.0,std::min(static_cast<double>(sourceW),std::ceil(bx2))));
            y2 = static_cast<int>(std::max(0.0,std::min(static_cast<double>(sourceH),std::ceil(by2))));
            if (x2 <= x1 || y2 <= y1) return {};
            mask = cv::Mat(y2-y1,x2-x1,CV_8UC1,cv::Scalar(255));
        } else if (mask.cols != sourceW || mask.rows != sourceH) {
            double bx1,by1,bx2,by2;
            if (!det.contains("bbox") || !det.at("bbox").is_array() || det.at("bbox").size() < 4 ||
                det.at("bbox").at(2).get<double>() <= 0 || det.at("bbox").at(3).get<double>() <= 0 ||
                !TryExtractBboxAabbCurrent(det,bx1,by1,bx2,by2) ||
                !std::isfinite(bx1) || !std::isfinite(by1) || !std::isfinite(bx2) || !std::isfinite(by2))
                throw std::invalid_argument("Local mask requires a valid XYWH bbox");
            x1 = static_cast<int>(std::floor(bx1)); y1 = static_cast<int>(std::floor(by1));
            x2 = static_cast<int>(std::ceil(bx2)); y2 = static_cast<int>(std::ceil(by2));
            if (mask.cols != x2-x1 || mask.rows != y2-y1)
                cv::resize(mask, mask, cv::Size(x2-x1,y2-y1),0,0,cv::INTER_NEAREST);
        }
        const int sx = std::max(0,x1), sy = std::max(0,y1), ex = std::min(sourceW,x2), ey = std::min(sourceH,y2);
        if (ex <= sx || ey <= sy) return {};
        const cv::Mat clipped = mask(cv::Rect(sx-x1,sy-y1,ex-sx,ey-sy));
        if (inverse(0,0) == 1 && inverse(0,1) == 0 && inverse(1,0) == 0 && inverse(1,1) == 1 && inverse(0,2) == 0 && inverse(1,2) == 0)
            return {cv::Rect(sx, sy, ex - sx, ey - sy), clipped, cv::countNonZero(clipped)};
        inverse(0,2) += inverse(0,0)*sx + inverse(0,1)*sy;
        inverse(1,2) += inverse(1,0)*sx + inverse(1,1)*sy;
        double minX = std::numeric_limits<double>::infinity(), minY = minX, maxX = -minX, maxY = -minX;
        for (double px : {-0.5, clipped.cols-0.5}) for (double py : {-0.5, clipped.rows-0.5}) {
            const double ox = inverse(0,0)*px+inverse(0,1)*py+inverse(0,2), oy = inverse(1,0)*px+inverse(1,1)*py+inverse(1,2);
            minX = std::min(minX,ox); maxX = std::max(maxX,ox); minY = std::min(minY,oy); maxY = std::max(maxY,oy);
        }
        const int ox1 = std::max(0,static_cast<int>(std::floor(minX+0.5))), oy1 = std::max(0,static_cast<int>(std::floor(minY+0.5)));
        const int ox2 = std::min(W,static_cast<int>(std::ceil(maxX+0.5))), oy2 = std::min(H,static_cast<int>(std::ceil(maxY+0.5)));
        if (ox2 <= ox1 || oy2 <= oy1) return {};
        inverse(0,2) -= ox1; inverse(1,2) -= oy1;
        RegionMask result;
        result.Bounds = cv::Rect(ox1,oy1,ox2-ox1,oy2-oy1);
        cv::warpAffine(clipped,result.Pixels,inverse,result.Bounds.size(),cv::INTER_NEAREST,cv::BORDER_CONSTANT,cv::Scalar(0));
        result.Area = cv::countNonZero(result.Pixels);
        return result;
    }

    static bool RegionMasksMatch(const RegionMask& a, const RegionMask& b, const std::string& metric, double threshold) {
        const cv::Rect overlap = a.Bounds & b.Bounds;
        if (overlap.empty()) return false;
        const cv::Mat ar = a.Pixels(cv::Rect(overlap.tl() - a.Bounds.tl(), overlap.size()));
        const cv::Mat br = b.Pixels(cv::Rect(overlap.tl() - b.Bounds.tl(), overlap.size()));
        if (threshold == 0) {
            for (int y = 0; y < ar.rows; ++y) {
                const auto* ap = ar.ptr<unsigned char>(y);
                const auto* bp = br.ptr<unsigned char>(y);
                for (int x = 0; x < ar.cols; ++x) if (ap[x] & bp[x]) return true;
            }
            return false;
        }
        cv::Mat intersectionMask;
        cv::bitwise_and(ar, br, intersectionMask);
        const int intersection = cv::countNonZero(intersectionMask);
        const double denominator = metric == "ios" ? std::min(a.Area,b.Area) : static_cast<double>(a.Area)+b.Area-intersection;
        return intersection > 0 && intersection/denominator >= threshold;
    }

    std::pair<bool, Json> ReadResultRegionInput() const {
        if (ExtraInputsIn.empty()) {
            return { false, Json::array() };
        }
        try {
            const ModuleChannel& ch = ExtraInputsIn[0];
            return { true, ch.ResultList.is_array() ? ch.ResultList : Json::array() };
        } catch (...) {
            return { true, Json::array() };
        }
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/result_filter_region", ResultFilterRegionModule);
DLCV_FLOW_REGISTER_MODULE("features/result_filter_region", ResultFilterRegionModule);

class ResultFilterRegionGlobalModule final : public ResultFilterRegionModule {
public:
    using ResultFilterRegionModule::ResultFilterRegionModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        // 对齐 C#：global 变体强制按原图坐标判定，但不改写输出坐标系。
        return ProcessInternal(imageList, resultList,
                               /*hasForceOriginalOverride*/ true, /*forceOriginalOverride*/ true,
                               /*hasConvertOutputOverride*/ true, /*convertOutputOverride*/ false);
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/result_filter_region_global", ResultFilterRegionGlobalModule);
DLCV_FLOW_REGISTER_MODULE("features/result_filter_region_global", ResultFilterRegionGlobalModule);

} // namespace flow
} // namespace dlcv_infer
