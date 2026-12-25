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

static double SafeScore(const Json& v) {
    try {
        if (v.is_number()) return v.get<double>();
        if (v.is_string()) return std::stod(v.get<std::string>());
    } catch (...) {}
    return 0.0;
}

static std::string BuildImageSignature(const ModuleImage& im) {
    std::string tSig;
    try {
        tSig = im.TransformState.ToJson().dump();
    } catch (...) {
        tSig.clear();
    }
    return "module|" + std::to_string(im.OriginalIndex) + "|" + tSig;
}

static std::string PickFirstLabel(const Json& sampleResults, bool useTop1) {
    if (!sampleResults.is_array() || sampleResults.empty()) return std::string();

    if (!useTop1) {
        for (const auto& d : sampleResults) {
            if (!d.is_object()) continue;
            if (d.contains("category_name") && d.at("category_name").is_string()) {
                return d.at("category_name").get<std::string>();
            }
        }
        return std::string();
    }

    bool hasTop = false;
    double topScore = -std::numeric_limits<double>::infinity();
    std::string topLabel;
    for (const auto& d : sampleResults) {
        if (!d.is_object()) continue;
        if (!d.contains("category_name") || !d.at("category_name").is_string()) continue;
        const std::string label = d.at("category_name").get<std::string>();
        if (label.empty()) continue;
        const double sc = d.contains("score") ? SafeScore(d.at("score")) : 0.0;
        if (!hasTop || sc > topScore) {
            hasTop = true;
            topScore = sc;
            topLabel = label;
        }
    }
    return hasTop ? topLabel : std::string();
}

/// post_process/merge_results, features/merge_results
class MergeResultsModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json emptyResults = Json::array();
        const Json& inResults = resultList.is_array() ? resultList : emptyResults;
        return ProcessCore(imageList, inResults, nullptr);
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        const Json emptyResults = Json::array();
        const bool hasOwnedArray = resultList.is_array();
        const Json& inResults = hasOwnedArray ? resultList : emptyResults;
        return ProcessCore(imageList, inResults, hasOwnedArray ? &resultList : nullptr);
    }

private:
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, const Json& resultList, Json* movableMainResults) {
        struct GroupRef final {
            const std::vector<ModuleImage>* Images;
            const Json* Results;
            Json* MutableResults = nullptr;
        };

        std::vector<GroupRef> groups;
        groups.reserve(1 + ExtraInputsIn.size());
        groups.push_back(GroupRef{ &imageList, &resultList, movableMainResults });
        for (auto& ch : ExtraInputsIn) {
            Json* mutableResults = ch.ResultList.is_array() ? &ch.ResultList : nullptr;
            groups.push_back(GroupRef{ &ch.ImageList, &ch.ResultList, mutableResults });
        }

        // 按 image_id 去重保留各自图像帧，不改写 ModuleImage.OriginalIndex 与 entry.origin_index；
        // 仅刷新兼容 index 到合并后图像位置，并在缺失时补齐 image_id / origin_index。
        std::vector<ModuleImage> mergedImages;
        Json mergedResults = Json::array();
        auto& mergedResultsArr = mergedResults.get_ref<Json::array_t&>();
        std::unordered_map<std::int64_t, int> globalIndexByImageId;
        std::unordered_map<std::uint64_t, int> globalIndexByInstance;

        size_t estimatedImageCount = 0;
        size_t estimatedResultCount = 0;
        for (const auto& g : groups) {
            if (g.Images != nullptr) estimatedImageCount += g.Images->size();
            if (g.Results != nullptr && g.Results->is_array()) estimatedResultCount += g.Results->size();
        }
        mergedImages.reserve(estimatedImageCount);
        mergedResultsArr.reserve(estimatedResultCount);

        for (const auto& g : groups) {
            if (g.Images == nullptr) continue;
            const auto& imgs = *(g.Images);
            const Json* res = (g.Results != nullptr && g.Results->is_array()) ? g.Results : nullptr;

            std::vector<int> localToGlobal(imgs.size(), -1);
            for (size_t i = 0; i < imgs.size(); i++) {
                const ModuleImage& im = imgs[i];
                if (im.ImageObject.empty()) continue;

                int globalIdx = -1;
                if (im.ImageId > 0) {
                    auto itId = globalIndexByImageId.find(im.ImageId);
                    if (itId != globalIndexByImageId.end()) globalIdx = itId->second;
                }
                if (globalIdx < 0 && im.InstanceId > 0) {
                    auto itInst = globalIndexByInstance.find(im.InstanceId);
                    if (itInst != globalIndexByInstance.end()) globalIdx = itInst->second;
                }
                if (globalIdx < 0) {
                    globalIdx = static_cast<int>(mergedImages.size());
                    if (im.ImageId > 0) globalIndexByImageId.emplace(im.ImageId, globalIdx);
                    if (im.InstanceId > 0) globalIndexByInstance.emplace(im.InstanceId, globalIdx);
                    mergedImages.push_back(im);
                }
                localToGlobal[i] = globalIdx;
            }
            if (res == nullptr) continue;

            auto appendMappedToken = [&](Json token) {
                if (!token.is_object()) return;
                if (token.value("type", "") != "local") {
                    mergedResultsArr.push_back(std::move(token));
                    return;
                }

                const std::int64_t eid = ParseEntryImageId(token);
                const ModuleImage* mappedImg = nullptr;
                int mappedPos = -1;
                if (eid > 0) {
                    auto itId = globalIndexByImageId.find(eid);
                    if (itId != globalIndexByImageId.end()) {
                        mappedPos = itId->second;
                    }
                }
                if (mappedPos < 0) {
                    const int idx = ParseEntryIndex(token, -1);
                    if (idx >= 0 && static_cast<size_t>(idx) < localToGlobal.size() && localToGlobal[static_cast<size_t>(idx)] >= 0) {
                        mappedPos = localToGlobal[static_cast<size_t>(idx)];
                    } else if (imgs.size() == 1 && !localToGlobal.empty() && localToGlobal[0] >= 0) {
                        mappedPos = localToGlobal[0];
                    }
                }
                if (mappedPos >= 0 && static_cast<size_t>(mappedPos) < mergedImages.size()) {
                    mappedImg = &mergedImages[static_cast<size_t>(mappedPos)];
                    token["index"] = mappedPos;
                    if (eid <= 0 && mappedImg->ImageId > 0) {
                        token["image_id"] = mappedImg->ImageId;
                    }
                }
                if (!token.contains("origin_index") || token.at("origin_index").is_null()) {
                    if (mappedImg != nullptr) {
                        token["origin_index"] = mappedImg->OriginalIndex;
                    } else {
                        const int fallbackIdx = ParseEntryIndex(token, -1);
                        if (fallbackIdx >= 0) token["origin_index"] = fallbackIdx;
                    }
                }
                mergedResultsArr.push_back(std::move(token));
            };

            const bool canMoveTokens = (g.MutableResults != nullptr && g.MutableResults->is_array() && g.MutableResults == res);
            if (canMoveTokens) {
                auto& srcArr = g.MutableResults->get_ref<Json::array_t&>();
                for (auto& token : srcArr) {
                    appendMappedToken(std::move(token));
                }
            } else {
                for (const auto& token : *res) {
                    appendMappedToken(token);
                }
            }
        }

        GetFlowRelations()->RegisterImages(mergedImages);
        return ModuleIO(std::move(mergedImages), std::move(mergedResults), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/merge_results", MergeResultsModule);
DLCV_FLOW_REGISTER_MODULE("features/merge_results", MergeResultsModule);

/// post_process/result_label_merge, features/result_label_merge
class ResultLabelMergeModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& imagesA = imageList;
        const Json resultsA = resultList.is_array() ? resultList : Json::array();
        const std::vector<ModuleImage> emptyImages;
        const std::vector<ModuleImage>& imagesB = ExtraInputsIn.empty() ? emptyImages : ExtraInputsIn[0].ImageList;
        const Json resultsB = (!ExtraInputsIn.empty() && ExtraInputsIn[0].ResultList.is_array())
            ? ExtraInputsIn[0].ResultList
            : Json::array();

        if (imagesA.empty() && resultsA.empty() && imagesB.empty() && resultsB.empty()) {
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }

        if (ExtraInputsIn.empty()) {
            throw std::runtime_error("结果标签合并需要第2路输入（image_2/results_2）");
        }

        auto relations = GetFlowRelations();
        relations->RegisterImages(imagesA);
        relations->RegisterImages(imagesB);

        const bool related = relations->AreGroupsRelated(imagesA, imagesB);
        if (!related) {
            if (imagesA.size() != imagesB.size()) {
                throw std::runtime_error(
                    "两路输入图像数量不一致: " + std::to_string(imagesA.size()) + " vs " + std::to_string(imagesB.size()));
            }
            for (size_t i = 0; i < imagesA.size(); i++) {
                if (BuildImageSignature(imagesA[i]) != BuildImageSignature(imagesB[i])) {
                    throw std::runtime_error("两路输入不是同一组图像，index=" + std::to_string(i));
                }
            }
        }

        const std::string fixedText = ReadString("fixed_text", std::string());
        const bool useTop1 = ReadBool("use_first_score_top1", true);

        const FlowResultLookup lookupA(resultsA, imagesA, relations, true, true);

        Json outResults = Json::array();
        int fallbackIdx = 0;
        for (const auto& token : resultsB) {
            if (!token.is_object() || token.value("type", "") != "local") {
                outResults.push_back(token);
                continue;
            }

            Json entry = token;
            const std::vector<const Json*> matches = lookupA.MatchEntries(entry, &imagesB, fallbackIdx);
            fallbackIdx++;

            std::string prefix;
            for (const Json* matched : matches) {
                if (matched == nullptr) continue;
                const Json sampleResults = (matched->contains("sample_results") && matched->at("sample_results").is_array())
                    ? matched->at("sample_results")
                    : Json::array();
                prefix = PickFirstLabel(sampleResults, useTop1);
                if (!prefix.empty()) break;
            }
            if (prefix.empty() || !entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                outResults.push_back(entry);
                continue;
            }

            Json newDets = Json::array();
            for (const auto& dToken : entry.at("sample_results")) {
                if (!dToken.is_object()) {
                    newDets.push_back(dToken);
                    continue;
                }
                Json d = dToken;
                if (d.contains("category_name") && d.at("category_name").is_string()) {
                    const std::string cat = d.at("category_name").get<std::string>();
                    d["category_name"] = prefix + fixedText + cat;
                }
                newDets.push_back(d);
            }
            entry["sample_results"] = newDets;
            outResults.push_back(entry);
        }

        return ModuleIO(imagesB, outResults, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/result_label_merge", ResultLabelMergeModule);
DLCV_FLOW_REGISTER_MODULE("features/result_label_merge", ResultLabelMergeModule);

/// post_process/cross_model_label_merge, features/cross_model_label_merge
class CrossModelLabelMergeModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    bool UsesFlowItems() const override { return true; }
    bool PreserveInputImages() const override { return true; }

    std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) override {
        if (ExtraInputsIn.empty()) return items;

        std::vector<FlowResultLookup> otherLookups;
        otherLookups.reserve(ExtraInputsIn.size());
        for (const auto& ch : ExtraInputsIn) {
            if (!ch.ResultList.is_array()) continue;
            otherLookups.push_back(LookupResults(ch.ResultList, ch.ImageList, false, false));
        }
        if (otherLookups.empty()) return items;

        const std::string fixedText = ReadString("fixed_text", std::string());
        std::vector<FlowItem> outItems;
        outItems.reserve(items.size());

        for (size_t i = 0; i < items.size(); ++i) {
            const FlowItem& item = items[i];
            if (!item.HasLocalEntry) {
                outItems.push_back(item);
                continue;
            }

            std::string baseLabel;
            if (item.Meta.is_object() && item.Meta.contains("category_name")) {
                baseLabel = NormalizeCategoryName(item.Meta.at("category_name"));
            }
            if (baseLabel.empty()) {
                for (const auto& det : item.Results) {
                    if (!det.is_object() || !det.contains("category_name")) continue;
                    baseLabel = NormalizeCategoryName(det.at("category_name"));
                    if (!baseLabel.empty()) break;
                }
            }
            if (baseLabel.empty()) {
                outItems.push_back(item);
                continue;
            }

            std::vector<std::string> suffixes;
            bool hasSnapDelta = item.Meta.is_object() && item.Meta.contains("angle_snap_delta_rad");
            bool foundSnapDelta = false;
            double snapDeltaRad = 0.0;
            for (const auto& lookup : otherLookups) {
                for (const Json* matched : lookup.MatchEntries(item, static_cast<int>(i))) {
                    if (matched == nullptr) continue;
                    if (!hasSnapDelta && !foundSnapDelta && matched->is_object() &&
                        matched->contains("angle_snap_delta_rad") &&
                        IsFiniteJsonNumberStrict(matched->at("angle_snap_delta_rad"))) {
                        const double v = matched->at("angle_snap_delta_rad").get<double>();
                        if (v != 0.0) {
                            snapDeltaRad = v;
                            foundSnapDelta = true;
                        }
                    }
                    const std::string suffix = ExtractFirstCategoryName(*matched);
                    if (!suffix.empty()) {
                        suffixes.push_back(suffix);
                        break;
                    }
                }
            }
            if (suffixes.empty() && !foundSnapDelta) {
                outItems.push_back(item);
                continue;
            }

            const std::string mergedLabel = suffixes.empty() ? baseLabel : MergeCategoryNames(baseLabel, suffixes, fixedText);
            bool changed = false;
            Json metaUpdates = Json::object();
            if (!suffixes.empty() && item.Meta.is_object() && item.Meta.contains("category_name") && item.Meta.at("category_name").is_string()) {
                metaUpdates["category_name"] = mergedLabel;
                changed = true;
            }
            if (foundSnapDelta) {
                metaUpdates["angle_snap_delta_rad"] = snapDeltaRad;
                changed = true;
            }

            Json newSampleResults = Json::array();
            bool sampleChanged = false;
            for (const auto& detToken : item.Results) {
                if (!detToken.is_object()) {
                    newSampleResults.push_back(detToken);
                    continue;
                }
                const bool needLabel = !suffixes.empty() && detToken.contains("category_name") && detToken.at("category_name").is_string();
                if (needLabel || foundSnapDelta) {
                    Json det = detToken;
                    bool detChanged = false;
                    if (needLabel) {
                        det["category_name"] = mergedLabel;
                        detChanged = true;
                    }
                    if (foundSnapDelta && SnapRotatedBboxInPlace(det, snapDeltaRad)) {
                        detChanged = true;
                    }
                    if (detChanged) {
                        newSampleResults.push_back(std::move(det));
                        sampleChanged = true;
                    } else {
                        newSampleResults.push_back(detToken);
                    }
                } else {
                    newSampleResults.push_back(detToken);
                }
            }
            if (sampleChanged) changed = true;

            outItems.push_back(changed
                ? item.WithResults(sampleChanged ? std::move(newSampleResults) : item.Results,
                                   metaUpdates.empty() ? nullptr : &metaUpdates)
                : item);
        }

        return outItems;
    }

private:
    static std::string NormalizeCategoryName(const Json& token) {
        if (!token.is_string()) return std::string();
        const std::string s = token.get<std::string>();
        for (char c : s) {
            if (!std::isspace(static_cast<unsigned char>(c))) return s;
        }
        return std::string();
    }

    static std::string ExtractFirstCategoryName(const Json& entry) {
        if (!entry.is_object()) return std::string();
        if (entry.contains("category_name")) {
            const std::string name = NormalizeCategoryName(entry.at("category_name"));
            if (!name.empty()) return name;
        }
        if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
            return std::string();
        }
        for (const auto& detToken : entry.at("sample_results")) {
            if (!detToken.is_object() || !detToken.contains("category_name")) continue;
            const std::string detName = NormalizeCategoryName(detToken.at("category_name"));
            if (!detName.empty()) return detName;
        }
        return std::string();
    }

    static std::string MergeCategoryNames(
        const std::string& baseName,
        const std::vector<std::string>& suffixes,
        const std::string& fixedText
    ) {
        std::string out = baseName;
        for (const auto& s : suffixes) {
            if (!s.empty()) {
                out += fixedText;
                out += s;
            }
        }
        return out;
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/cross_model_label_merge", CrossModelLabelMergeModule);
DLCV_FLOW_REGISTER_MODULE("features/cross_model_label_merge", CrossModelLabelMergeModule);

/// post_process/result_category_override, features/result_category_override
/// 行为：按统一 FlowResultLookup 将第二路结果的类别名覆盖主结果。
class ResultCategoryOverrideModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    bool UsesFlowItems() const override { return true; }
    bool PreserveInputImages() const override { return true; }

    std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) override {
        if (ExtraInputsIn.empty() || !ExtraInputsIn[0].ResultList.is_array() || ExtraInputsIn[0].ResultList.empty()) {
            return items;
        }

        const FlowResultLookup lookup = LookupResults(
            ExtraInputsIn[0].ResultList, ExtraInputsIn[0].ImageList, true, true);
        if (lookup.Empty()) return items;

        std::vector<FlowItem> outItems;
        outItems.reserve(items.size());
        for (size_t i = 0; i < items.size(); ++i) {
            const FlowItem& item = items[i];
            if (!item.HasLocalEntry) {
                outItems.push_back(item);
                continue;
            }

            std::string overrideName;
            for (const Json* matched : lookup.MatchEntries(item, static_cast<int>(i))) {
                if (matched == nullptr) continue;
                overrideName = ExtractEntryCategoryName(*matched);
                if (!overrideName.empty()) break;
            }
            if (overrideName.empty()) {
                outItems.push_back(item);
                continue;
            }

            bool changed = false;
            Json metaUpdates = Json::object();
            if (item.Meta.is_object() && item.Meta.contains("category_name") && item.Meta.at("category_name").is_string()) {
                metaUpdates["category_name"] = overrideName;
                changed = true;
            }

            bool sampleChanged = false;
            Json newSampleResults = OverrideSampleResults(item.Results, overrideName, sampleChanged);
            if (sampleChanged) changed = true;

            if (changed) {
                outItems.push_back(item.WithResults(
                    sampleChanged ? std::move(newSampleResults) : item.Results,
                    metaUpdates.empty() ? nullptr : &metaUpdates));
            } else {
                outItems.push_back(item);
            }
        }
        return outItems;
    }

private:
    static std::string NormalizeCategoryName(const Json& token) {
        if (!token.is_string()) return std::string();
        const std::string s = token.get<std::string>();
        for (char c : s) {
            if (!std::isspace(static_cast<unsigned char>(c))) return s;
        }
        return std::string();
    }

    static std::string ExtractEntryCategoryName(const Json& entry) {
        if (!entry.is_object()) return std::string();
        if (entry.contains("category_name")) {
            const std::string name = NormalizeCategoryName(entry.at("category_name"));
            if (!name.empty()) return name;
        }
        if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
            return std::string();
        }
        for (const auto& detToken : entry.at("sample_results")) {
            if (!detToken.is_object() || !detToken.contains("category_name")) continue;
            const std::string detName = NormalizeCategoryName(detToken.at("category_name"));
            if (!detName.empty()) return detName;
        }
        return std::string();
    }

    static Json OverrideSampleResults(const Json& sampleResults, const std::string& overrideName, bool& changed) {
        changed = false;
        Json out = Json::array();
        if (!sampleResults.is_array()) return out;

        for (const auto& detToken : sampleResults) {
            if (!detToken.is_object()) {
                out.push_back(detToken);
                continue;
            }
            if (detToken.contains("category_name") && detToken.at("category_name").is_string()) {
                Json detCopy = detToken;
                detCopy["category_name"] = overrideName;
                out.push_back(std::move(detCopy));
                changed = true;
            } else {
                out.push_back(detToken);
            }
        }
        return out;
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/result_category_override", ResultCategoryOverrideModule);
DLCV_FLOW_REGISTER_MODULE("features/result_category_override", ResultCategoryOverrideModule);

} // namespace flow
} // namespace dlcv_infer
