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
#include "flow/utils/CategoryBlockText.h"
#include "flow/utils/MaskRleUtils.h"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

static std::vector<std::string> ReadStringList(const Json& props, const std::string& key) {
    std::vector<std::string> out;
    if (!props.is_object() || !props.contains(key)) return out;
    try {
        const Json& v = props.at(key);
        if (v.is_array()) {
            for (const auto& it : v) if (it.is_string()) out.push_back(it.get<std::string>());
        } else if (v.is_string()) {
            out.push_back(v.get<std::string>());
        }
    } catch (...) {}
    return out;
}

static std::string ReplaceAll(std::string s, const std::string& from, const std::string& to) {
    if (from.empty()) return s;
    size_t pos = 0;
    while ((pos = s.find(from, pos)) != std::string::npos) {
        s.replace(pos, from.size(), to);
        pos += to.size();
    }
    return s;
}

static std::uint64_t ReadCurrentOutputMask(const ExecutionContext* ctx) {
    if (ctx == nullptr) return std::numeric_limits<std::uint64_t>::max();
    try {
        return ctx->Get<std::uint64_t>(
            "__graph_current_output_mask",
            std::numeric_limits<std::uint64_t>::max());
    } catch (...) {
        return std::numeric_limits<std::uint64_t>::max();
    }
}

static bool IsCurrentOutputConnected(const ExecutionContext* ctx, int outputIndex) {
    if (outputIndex < 0 || outputIndex >= 64) return true;
    const std::uint64_t mask = ReadCurrentOutputMask(ctx);
    if (mask == std::numeric_limits<std::uint64_t>::max()) return true;
    return ((mask >> outputIndex) & static_cast<std::uint64_t>(1)) != 0;
}

/// post_process/result_filter, features/result_filter
class ResultFilterModule final : public BaseModule {
public:
    ResultFilterModule(int nodeId,
                       const std::string& title = std::string(),
                       const Json& properties = Json::object(),
                       ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        RefreshCachedProperties();
    }

    void OnPropertiesUpdated() override {
        RefreshCachedProperties();
    }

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
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, const Json& inResults, Json* ownedResults) {
        const auto& keepSet = _keepSet;

        PackedFlowChannel packed = PackItems(imageList, inResults, false);
        std::vector<FlowItem> passItems;
        std::vector<FlowItem> failItems;
        passItems.reserve(packed.Items.size());
        failItems.reserve(packed.Items.size());
        (void)ownedResults;

        for (auto& item : packed.Items) {
            if (!item.HasImage || item.Image.ImageObject.empty() || !item.HasLocalEntry) continue;
            Json sKeep = Json::array();
            Json sAlt = Json::array();
            auto& keepArr = sKeep.get_ref<Json::array_t&>();
            auto& altArr = sAlt.get_ref<Json::array_t&>();
            if (item.Results.is_array()) {
                auto& srcArr = item.Results.get_ref<Json::array_t&>();
                keepArr.reserve(srcArr.size());
                for (auto& s : srcArr) {
                    if (!s.is_object()) continue;
                    const std::string cat = s.value("category_name", "");
                    if (keepSet.empty() || keepSet.count(cat)) keepArr.push_back(std::move(s));
                    else altArr.push_back(std::move(s));
                }
            }
            if (!keepArr.empty()) passItems.push_back(item.WithResults(std::move(sKeep)));
            if (!altArr.empty()) failItems.push_back(item.WithResults(std::move(sAlt)));
        }

        SetExtraItems(0, failItems, nullptr);
        ModuleIO mainIo = UnpackItems(passItems, nullptr);
        bool hasPositive = false;
        for (const auto& t : mainIo.ResultList) {
            if (t.is_object() && t.contains("sample_results") && t.at("sample_results").is_array() && !t.at("sample_results").empty()) {
                hasPositive = true;
                break;
            }
        }
        this->ScalarOutputsByName["has_positive"] = hasPositive;
        return mainIo;
    }

    std::unordered_set<std::string> _keepSet;

    void RefreshCachedProperties() {
        const auto cats = ReadStringList(Properties, "categories");
        _keepSet.clear();
        _keepSet.insert(cats.begin(), cats.end());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/result_filter", ResultFilterModule);
DLCV_FLOW_REGISTER_MODULE("features/result_filter", ResultFilterModule);

/// post_process/multi_category_filter, features/multi_category_filter
/// 多类别筛选：按多个类别名将结果分流到多路输出，每路对应一个类别，最后一路输出“其他”。
/// 与 Python 侧 backend/multi_tasks/NewModules/multi_category_filter.py 行为保持一致。
class MultiCategoryFilterModule final : public BaseModule {
public:
    MultiCategoryFilterModule(int nodeId,
                              const std::string& title = std::string(),
                              const Json& properties = Json::object(),
                              ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        RefreshCachedProperties();
    }

    void OnPropertiesUpdated() override {
        RefreshCachedProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json emptyResults = Json::array();
        const Json& inResults = resultList.is_array() ? resultList : emptyResults;
        const auto& categories = _categories;

        if (categories.empty()) {
            ScalarOutputsByName["has_positive"] = false;
            ExtraOutputs.push_back(ModuleChannel(std::vector<ModuleImage>(), Json::array()));
            return ModuleIO(imageList, Json(inResults), Json::array());
        }

        const PackedFlowChannel packed = PackItems(imageList, inResults, false, true);
        std::vector<std::vector<FlowItem>> categoryBuckets(categories.size());
        std::vector<FlowItem> othersBucket;
        const auto& catLowerMap = _catLowerMap;

        for (const auto& item : packed.Items) {
            if (!item.HasLocalEntry) continue;
            std::unordered_map<int, Json> catDets;
            Json uncategorizedDets = Json::array();
            for (const auto& d : item.Results) {
                if (!d.is_object()) continue;
                std::string cn;
                if (d.contains("category_name") && d.at("category_name").is_string()) {
                    cn = d.at("category_name").get<std::string>();
                }
                if (cn.empty()) {
                    uncategorizedDets.push_back(d);
                    continue;
                }
                std::string cnLower = cn;
                for (auto& c : cnLower) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
                auto it = catLowerMap.find(cnLower);
                if (it == catLowerMap.end()) {
                    uncategorizedDets.push_back(d);
                    continue;
                }
                auto& bucketArr = catDets[it->second];
                if (!bucketArr.is_array()) bucketArr = Json::array();
                bucketArr.push_back(d);
            }

            for (auto& kv : catDets) {
                categoryBuckets[static_cast<size_t>(kv.first)].push_back(item.WithResults(std::move(kv.second)));
            }
            if (!uncategorizedDets.empty()) {
                othersBucket.push_back(item.WithResults(std::move(uncategorizedDets)));
            }
        }

        bool hasAny = false;
        ModuleIO mainIo = UnpackItems(categoryBuckets[0], &packed);
        if (!categoryBuckets[0].empty()) hasAny = true;

        for (size_t i = 1; i < categories.size(); ++i) {
            if (!categoryBuckets[i].empty()) hasAny = true;
            SetExtraItems(i - 1, categoryBuckets[i], &packed);
        }
        SetExtraItems(categories.size() - 1, othersBucket, &packed);

        ScalarOutputsByName["has_positive"] = hasAny;
        return mainIo;
    }

private:
    std::vector<std::string> _categories;
    std::unordered_map<std::string, int> _catLowerMap;

    void RefreshCachedProperties() {
        _categories = ReadCategories(Properties);
        _catLowerMap.clear();
        for (int i = 0; i < static_cast<int>(_categories.size()); i++) {
            std::string lower = _categories[static_cast<size_t>(i)];
            for (auto& c : lower) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            _catLowerMap[lower] = i;
        }
    }

    static std::vector<std::string> ReadCategories(const Json& props) {
        std::vector<std::string> out;
        if (!props.is_object() || !props.contains("categories")) return out;
        try {
            const Json& v = props.at("categories");
            if (!v.is_array()) return out;
            for (const auto& it : v) {
                if (it.is_null()) continue;
                std::string s;
                if (it.is_string()) s = it.get<std::string>();
                else s = it.dump();
                size_t start = s.find_first_not_of(" \t\r\n");
                if (start == std::string::npos) continue;
                size_t end = s.find_last_not_of(" \t\r\n");
                s = s.substr(start, end - start + 1);
                if (!s.empty()) out.push_back(s);
            }
        } catch (...) {}
        return out;
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/multi_category_filter", MultiCategoryFilterModule);
DLCV_FLOW_REGISTER_MODULE("features/multi_category_filter", MultiCategoryFilterModule);

/// post_process/result_filter_advanced, features/result_filter_advanced
class ResultFilterAdvancedModule final : public BaseModule {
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
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, const Json& inResults, Json* ownedResults) {
        const std::vector<ModuleImage>& inImages = imageList;

        const bool enableBBoxWh = ReadBool("enable_bbox_wh", false);
        const bool enableRBoxWh = ReadBool("enable_rbox_wh", false);
        const bool enableBBoxArea = ReadBool("enable_bbox_area", false);
        const bool enableMaskArea = ReadBool("enable_mask_area", false);

        auto readOpt = [&](const std::string& key) -> Json {
            if (Properties.is_object() && Properties.contains(key) && !Properties.at(key).is_null()) return Properties.at(key);
            return Json();
        };
        auto optD = [&](const Json& v, bool& has) -> double {
            has = false;
            try {
                if (v.is_number()) { has = true; return v.get<double>(); }
                if (v.is_string()) { has = true; return std::stod(v.get<std::string>()); }
            } catch (...) {}
            return 0.0;
        };

        bool has_bbox_w_min=false, has_bbox_w_max=false, has_bbox_h_min=false, has_bbox_h_max=false;
        bool has_rbox_w_min=false, has_rbox_w_max=false, has_rbox_h_min=false, has_rbox_h_max=false;
        bool has_bbox_area_min=false, has_bbox_area_max=false, has_mask_area_min=false, has_mask_area_max=false;

        const double bboxWMin = optD(readOpt("bbox_w_min"), has_bbox_w_min);
        const double bboxWMax = optD(readOpt("bbox_w_max"), has_bbox_w_max);
        const double bboxHMin = optD(readOpt("bbox_h_min"), has_bbox_h_min);
        const double bboxHMax = optD(readOpt("bbox_h_max"), has_bbox_h_max);

        const double rboxWMin = optD(readOpt("rbox_w_min"), has_rbox_w_min);
        const double rboxWMax = optD(readOpt("rbox_w_max"), has_rbox_w_max);
        const double rboxHMin = optD(readOpt("rbox_h_min"), has_rbox_h_min);
        const double rboxHMax = optD(readOpt("rbox_h_max"), has_rbox_h_max);

        const double bboxAreaMin = optD(readOpt("bbox_area_min"), has_bbox_area_min);
        const double bboxAreaMax = optD(readOpt("bbox_area_max"), has_bbox_area_max);
        const double maskAreaMin = optD(readOpt("mask_area_min"), has_mask_area_min);
        const double maskAreaMax = optD(readOpt("mask_area_max"), has_mask_area_max);
        const bool noFilter = !enableBBoxWh && !enableRBoxWh && !enableBBoxArea && !enableMaskArea;
        const bool emitFailBranch = IsCurrentOutputConnected(Context, 2) || IsCurrentOutputConnected(Context, 3);

        if (noFilter && !emitFailBranch) {
            bool hasPositive = false;
            for (const auto& t : inResults) {
                if (!t.is_object()) continue;
                if (!t.contains("sample_results") || !t.at("sample_results").is_array()) continue;
                if (!t.at("sample_results").empty()) {
                    hasPositive = true;
                    break;
                }
            }
            this->ScalarOutputsByName["has_positive"] = hasPositive;
            if (ownedResults != nullptr) {
                return ModuleIO(inImages, std::move(*ownedResults), Json::array());
            }
            return ModuleIO(inImages, inResults, Json::array());
        }

        std::unordered_map<const Json*, double> maskAreaCache;

        auto passOne = [&](const Json& so) -> bool {
            if (!so.is_object()) return false;
            if (!so.contains("bbox") || !so.at("bbox").is_array() || so.at("bbox").size() < 4) return false;
            const Json& bb = so.at("bbox");
            const bool isRot = (bb.size() >= 5) || (so.value("with_angle", false) && (so.value("angle", -100.0) > -99.0));
            const double w = std::abs(bb.at(2).get<double>());
            const double h = std::abs(bb.at(3).get<double>());
            const double area = w * h;

            if (!isRot && enableBBoxWh) {
                if (has_bbox_w_min && w < bboxWMin) return false;
                if (has_bbox_w_max && w > bboxWMax) return false;
                if (has_bbox_h_min && h < bboxHMin) return false;
                if (has_bbox_h_max && h > bboxHMax) return false;
            }
            if (isRot && enableRBoxWh) {
                if (has_rbox_w_min && w < rboxWMin) return false;
                if (has_rbox_w_max && w > rboxWMax) return false;
                if (has_rbox_h_min && h < rboxHMin) return false;
                if (has_rbox_h_max && h > rboxHMax) return false;
            }
            if (enableBBoxArea) {
                if (has_bbox_area_min && area < bboxAreaMin) return false;
                if (has_bbox_area_max && area > bboxAreaMax) return false;
            }
            if (enableMaskArea) {
                double marea = 0.0;
                bool hasMaskArea = false;
                if (so.contains("mask_area")) {
                    hasMaskArea = TryReadDouble(so.at("mask_area"), marea);
                }
                if (!hasMaskArea && so.contains("mask_rle") && so.at("mask_rle").is_object()) {
                    const Json& maskInfo = so.at("mask_rle");
                    const Json* maskKey = &maskInfo;
                    auto it = maskAreaCache.find(maskKey);
                    if (it != maskAreaCache.end()) {
                        marea = it->second;
                        hasMaskArea = true;
                    } else {
                        marea = CalculateMaskArea(maskInfo);
                        maskAreaCache.emplace(maskKey, marea);
                        hasMaskArea = true;
                    }
                }
                if (!hasMaskArea) marea = 0.0;
                if (has_mask_area_min && marea < maskAreaMin) return false;
                if (has_mask_area_max && marea > maskAreaMax) return false;
            }
            return true;
        };

        // 常见 batch 场景下 image_list 与 result_list 一一对应，优先走顺序快路径。
        bool alignedLocalFastPath = false;
        if (inResults.is_array() && !inImages.empty() && inImages.size() == inResults.size()) {
            alignedLocalFastPath = true;
            for (size_t i = 0; i < inResults.size(); i++) {
                const Json& obj = inResults.at(i);
                if (!obj.is_object() || obj.value("type", "") != "local") {
                    alignedLocalFastPath = false;
                    break;
                }
                const std::int64_t eid = ParseEntryImageId(obj);
                if (eid > 0 && inImages[i].ImageId != eid && inImages[i].TargetId != eid) {
                    alignedLocalFastPath = false;
                    break;
                }
            }
        }
        Json::array_t* movableAlignedEntries = nullptr;
        if (alignedLocalFastPath && ownedResults != nullptr && ownedResults->is_array() && ownedResults->size() == inImages.size()) {
            movableAlignedEntries = &ownedResults->get_ref<Json::array_t&>();
        }

        if (alignedLocalFastPath) {
            std::vector<ModuleImage> mainImages;
            Json mainResults = Json::array();
            std::vector<ModuleImage> altImages;
            Json altResults = Json::array();
            for (size_t i = 0; i < inImages.size(); i++) {
                const ModuleImage& imgObj = inImages[i];
                if (imgObj.ImageObject.empty()) continue;

                Json* mutableEntry = nullptr;
                const Json* entryPtr = nullptr;
                if (movableAlignedEntries != nullptr) {
                    mutableEntry = &(*movableAlignedEntries)[i];
                    entryPtr = mutableEntry;
                } else {
                    entryPtr = &inResults.at(i);
                }
                const Json& entry = *entryPtr;
                const bool hasSampleResults = entry.contains("sample_results") && entry.at("sample_results").is_array();
                Json passArr = Json::array();
                Json failArr = emitFailBranch ? Json::array() : Json();

                if (hasSampleResults) {
                    auto& passVec = passArr.get_ref<Json::array_t&>();
                    const size_t sampleCount = entry.at("sample_results").size();
                    passVec.reserve(sampleCount);
                    Json::array_t* failVec = nullptr;
                    if (emitFailBranch) {
                        failVec = &failArr.get_ref<Json::array_t&>();
                        failVec->reserve(sampleCount);
                    }
                    if (mutableEntry != nullptr) {
                        auto& samples = (*mutableEntry)["sample_results"].get_ref<Json::array_t&>();
                        for (auto& s : samples) {
                            if (!s.is_object()) continue;
                            if (noFilter || passOne(s)) {
                                passVec.push_back(std::move(s));
                            } else if (failVec != nullptr) {
                                failVec->push_back(std::move(s));
                            }
                        }
                    } else {
                        const Json& samples = entry.at("sample_results");
                        for (const auto& s : samples) {
                            if (!s.is_object()) continue;
                            if (noFilter || passOne(s)) {
                                passVec.push_back(s);
                            } else if (failVec != nullptr) {
                                failVec->push_back(s);
                            }
                        }
                    }
                }

                int originIndex = imgObj.OriginalIndex;
                if (entry.contains("origin_index")) {
                    originIndex = SafeIntFromJson(entry.at("origin_index"), originIndex);
                }

                Json transformOut = Json();
                if (entry.contains("transform") && entry.at("transform").is_object()) {
                    if (mutableEntry != nullptr && mutableEntry->contains("transform") && (*mutableEntry)["transform"].is_object()) {
                        transformOut = std::move((*mutableEntry)["transform"]);
                    } else {
                        transformOut = entry.at("transform");
                    }
                }

                if (!hasSampleResults || !passArr.empty()) {
                    mainImages.push_back(imgObj);
                    mainResults.push_back(MakeLocalResult(
                        static_cast<int>(mainResults.size()),
                        &imgObj,
                        hasSampleResults ? std::move(passArr) : Json::array(),
                        &transformOut,
                        originIndex));
                }

                if (emitFailBranch && hasSampleResults && !failArr.empty()) {
                    altImages.push_back(imgObj);
                    altResults.push_back(MakeLocalResult(
                        static_cast<int>(altResults.size()),
                        &imgObj,
                        std::move(failArr),
                        &transformOut,
                        originIndex));
                }
            }

            if (emitFailBranch) {
                this->ExtraOutputs.push_back(ModuleChannel(std::move(altImages), std::move(altResults)));
            }
            bool hasPositive = false;
            for (const auto& t : mainResults) {
                if (t.is_object() && t.contains("sample_results") && t.at("sample_results").is_array() && !t.at("sample_results").empty()) {
                    hasPositive = true;
                    break;
                }
            }
            this->ScalarOutputsByName["has_positive"] = hasPositive;
            return ModuleIO(std::move(mainImages), std::move(mainResults), Json::array());
        }

        const PackedFlowChannel packed = PackItems(inImages, inResults, false);
        std::vector<FlowItem> passItems;
        std::vector<FlowItem> failItems;
        for (const auto& item : packed.Items) {
            if (!item.HasImage || !item.HasLocalEntry) continue;
            Json passArr = Json::array();
            Json failArr = emitFailBranch ? Json::array() : Json();
            for (const auto& s : item.Results) {
                if (!s.is_object()) continue;
                if (noFilter || passOne(s)) passArr.push_back(s);
                else if (emitFailBranch) failArr.push_back(s);
            }
            if (!passArr.empty()) passItems.push_back(item.WithResults(std::move(passArr)));
            if (emitFailBranch && !failArr.empty()) failItems.push_back(item.WithResults(std::move(failArr)));
        }

        if (emitFailBranch) {
            SetExtraItems(0, failItems, nullptr);
        }
        ModuleIO mainIo = UnpackItems(passItems, nullptr);
        bool hasPositive = false;
        for (const auto& t : mainIo.ResultList) {
            if (t.is_object() && t.contains("sample_results") && t.at("sample_results").is_array() && !t.at("sample_results").empty()) {
                hasPositive = true;
                break;
            }
        }
        this->ScalarOutputsByName["has_positive"] = hasPositive;
        return mainIo;
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/result_filter_advanced", ResultFilterAdvancedModule);
DLCV_FLOW_REGISTER_MODULE("features/result_filter_advanced", ResultFilterAdvancedModule);

/// post_process/count_results, features/count_results
class CountResultsModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json emptyResults = Json::array();
        const Json& results = resultList.is_array() ? resultList : emptyResults;
        const bool onlyLocal = ReadBool("only_local", true);
        const bool legacyConfig = Properties.is_object() &&
            (Properties.contains("count_type") || Properties.contains("only_count"));
        const int defaultCount = legacyConfig ? 0 : 1;
        const int minCount = ReadNonNegativeInt("min_count", defaultCount);
        const int maxCount = ReadNonNegativeInt("max_count", defaultCount);

        if (!legacyConfig && minCount > maxCount) {
            throw std::invalid_argument("min_count must be less than or equal to max_count");
        }

        int total = 0;
        for (const auto& token : results) {
            if (!token.is_object()) continue;
            const bool isLocal = token.value("type", "") == "local";
            if (onlyLocal && !isLocal) continue;

            if (isLocal) {
                if (!token.contains("sample_results") || !token.at("sample_results").is_array()) continue;
                for (const auto& detection : token.at("sample_results")) {
                    if (detection.is_object() && total < std::numeric_limits<int>::max()) total++;
                }
            } else if (total < std::numeric_limits<int>::max()) {
                total++;
            }
        }

        bool ok = false;
        if (legacyConfig) {
            std::string countType = ReadString("count_type", "greater");
            countType.erase(countType.begin(), std::find_if(countType.begin(), countType.end(),
                [](unsigned char ch) { return !std::isspace(ch); }));
            countType.erase(std::find_if(countType.rbegin(), countType.rend(),
                [](unsigned char ch) { return !std::isspace(ch); }).base(), countType.end());
            std::transform(countType.begin(), countType.end(), countType.begin(),
                [](unsigned char ch) { return static_cast<char>(std::tolower(ch)); });
            const int onlyCount = ReadNonNegativeInt("only_count", 0);
            if (countType == "equal") ok = total == onlyCount;
            else if (countType == "greater") ok = total > minCount;
            else if (countType == "less") ok = total < maxCount;
            else ok = total >= minCount;
        } else {
            ok = minCount <= total && total <= maxCount;
        }

        ScalarOutputsByName["count"] = total;
        ScalarOutputsByName["ok"] = ok;
        ExtraOutputs.emplace_back(
            ok ? imageList : std::vector<ModuleImage>(),
            ok ? results : Json::array());
        ExtraOutputs.emplace_back(
            ok ? std::vector<ModuleImage>() : imageList,
            ok ? Json::array() : results);
        return ModuleIO(imageList, results, Json::array());
    }

private:
    int ReadNonNegativeInt(const std::string& key, int defaultValue) const {
        try {
            if (!Properties.is_object() || !Properties.contains(key)) return std::max(0, defaultValue);
            const Json& value = Properties.at(key);
            double number = 0.0;
            if (value.is_number()) number = value.get<double>();
            else if (value.is_string()) number = std::stod(value.get<std::string>());
            else return std::max(0, defaultValue);
            if (!std::isfinite(number)) return std::max(0, defaultValue);
            if (number <= 0.0) return 0;
            if (number >= static_cast<double>(std::numeric_limits<int>::max())) {
                return std::numeric_limits<int>::max();
            }
            return static_cast<int>(number);
        } catch (...) {
            return std::max(0, defaultValue);
        }
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/count_results", CountResultsModule);
DLCV_FLOW_REGISTER_MODULE("features/count_results", CountResultsModule);

/// post_process/text_replacement, features/text_replacement
class TextReplacementModule final : public BaseModule {
public:
    TextReplacementModule(int nodeId,
                          const std::string& title = std::string(),
                          const Json& properties = Json::object(),
                          ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        RefreshCachedProperties();
    }

    void OnPropertiesUpdated() override {
        RefreshCachedProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json emptyResults = Json::array();
        const Json& results = resultList.is_array() ? resultList : emptyResults;

        if (_mapping.empty()) {
            return ModuleIO(images, results, Json::array());
        }

        Json outResults = results;
        ApplyMappingInPlace(outResults);
        return ModuleIO(images, std::move(outResults), Json::array());
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json outResults = resultList.is_array() ? std::move(resultList) : Json::array();
        if (!_mapping.empty()) {
            ApplyMappingInPlace(outResults);
        }
        return ModuleIO(imageList, std::move(outResults), Json::array());
    }

private:
    void ApplyMappingInPlace(Json& outResults) const {
        if (!outResults.is_array()) return;
        for (auto& entry : outResults) {
            if (!entry.is_object()) continue;
            if (entry.value("type", "") != "local") continue;
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
            for (auto& d : entry["sample_results"]) {
                if (!d.is_object()) continue;
                auto itCat = d.find("category_name");
                if (itCat != d.end() && itCat->is_string()) {
                    std::string newCat = itCat->get<std::string>();
                    for (const auto& kv : _mapping) {
                        newCat = ReplaceAll(std::move(newCat), kv.first, kv.second);
                    }
                    *itCat = std::move(newCat);
                }
            }
        }
    }
    std::unordered_map<std::string, std::string> _mapping;

    void RefreshCachedProperties() {
        _mapping.clear();
        try {
            if (Properties.is_object() && Properties.contains("mapping")) {
                const Json& m = Properties.at("mapping");
                if (m.is_object()) {
                    for (auto it = m.begin(); it != m.end(); ++it) {
                        _mapping[it.key()] = it.value().is_string() ? it.value().get<std::string>() : it.value().dump();
                    }
                } else if (m.is_string()) {
                    const std::string s = m.get<std::string>();
                    try {
                        Json jo = Json::parse(s);
                        if (jo.is_object()) {
                            for (auto it = jo.begin(); it != jo.end(); ++it) {
                                _mapping[it.key()] = it.value().is_string() ? it.value().get<std::string>() : it.value().dump();
                            }
                        }
                    } catch (...) {}
                }
            }
        } catch (...) {}
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/text_replacement", TextReplacementModule);
DLCV_FLOW_REGISTER_MODULE("features/text_replacement", TextReplacementModule);

class CategoryBlockModule final : public BaseModule {
public:
    CategoryBlockModule(int nodeId,
                        const std::string& title = std::string(),
                        const Json& properties = Json::object(),
                        ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        RefreshCachedProperties();
    }

    void OnPropertiesUpdated() override {
        RefreshCachedProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json results = resultList.is_array() ? resultList : Json::array();
        if (_blockedCategories.empty()) return ModuleIO(imageList, results);
        Json output = Json::array();
        for (const auto& entry : results) {
            if (!entry.is_object() || !entry.contains("type") || entry.at("type") != "local" ||
                !entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                output.push_back(entry);
                continue;
            }
            Json filtered = Json::array();
            for (const auto& detection : entry.at("sample_results")) {
                if (!detection.is_object() || !_blockedCategories.count(category_block::Normalize(
                    category_block::PythonString(detection.contains("category_name") ? detection.at("category_name") : Json("")))))
                    filtered.push_back(detection);
            }
            Json copy = entry;
            copy["sample_results"] = std::move(filtered);
            output.push_back(std::move(copy));
        }
        return ModuleIO(imageList, std::move(output));
    }

private:
    std::unordered_set<std::string> _blockedCategories;

    void RefreshCachedProperties() {
        _blockedCategories.clear();
        const auto values = Properties.find("categories");
        if (values != Properties.end() && values->is_array()) {
            for (const auto& value : *values) {
                if (!value.is_string() && !value.is_number() && !value.is_boolean()) continue;
                auto name = category_block::Normalize(category_block::PythonString(value));
                if (!name.empty()) _blockedCategories.insert(std::move(name));
            }
        }
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/category_block", CategoryBlockModule);

} // namespace flow
} // namespace dlcv_infer
