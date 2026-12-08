#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"
#include "flow/utils/CategoryBlockText.h"

#include <array>
#include <algorithm>
#include <cctype>
#include <cstdint>
#include <cmath>
#include <cstdio>
#include <limits>
#include <iomanip>
#include <locale>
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

static constexpr double kPi = 3.14159265358979323846;

class ImageAngleModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    static std::string AngleLabel(const ModuleImage& image, int places) {
        // 本地运行时以空数组表示未发生变换的单位矩阵。
        const auto m = image.TransformState.AffineMatrix2x3.empty()
            ? std::vector<double>{1, 0, 0, 0, 1, 0} : image.TransformState.AffineMatrix2x3;
        if (m.size() != 6 || !std::all_of(m.begin(), m.end(), [](double v) { return std::isfinite(v); }))
            throw std::invalid_argument("获取图像角度需要有限的 2×3 变换矩阵");
        const double xx = m[0] * m[0] + m[3] * m[3];
        const double yy = m[1] * m[1] + m[4] * m[4];
        const double xy = m[0] * m[1] + m[3] * m[4];
        const double scale = (xx + yy) / 2;
        if (!(scale > 0) || !std::isfinite(scale) || !(m[0] * m[4] - m[1] * m[3] > 0) ||
            std::abs(xx / scale - 1) > 1e-6 || std::abs(yy / scale - 1) > 1e-6 || std::abs(xy / scale) > 1e-6)
            throw std::invalid_argument("获取图像角度仅支持旋转、平移和正等比缩放矩阵");
        double angle = std::atan2(m[1], m[0]) * 180 / kPi;
        if (angle < 0) angle += 360;
        // 用十二位十进制定点整数消除半值附近噪声，再按目标位数半入舍入。
        const int64_t ticks = static_cast<int64_t>(std::round(angle * 1e12));
        const int64_t divisor = places == 0 ? 1000000000000LL : places == 1 ? 100000000000LL : 10000000000LL;
        const int units = places == 0 ? 1 : places == 1 ? 10 : 100;
        const auto rounded = ((ticks + divisor / 2) / divisor) % (360 * units);
        std::ostringstream label;
        label.imbue(std::locale::classic());
        label << std::fixed << std::setprecision(places) << static_cast<double>(rounded) / units;
        return label.str();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json placesValue = Properties.value("decimal_places", Json(0));
        if (!placesValue.is_number_integer() || placesValue < 0 || placesValue > 2)
            throw std::invalid_argument("小数位数必须是 0～2 的整数");
        const int places = placesValue.get<int>();
        Json output = resultList.is_array() ? resultList : Json::array();
        for (auto& entry : output) {
            if (!entry.is_object() || !entry.contains("type") || entry.at("type") != "local" ||
                !entry.contains("sample_results") || !entry.at("sample_results").is_array() || entry.at("sample_results").empty()) continue;
            if (!entry.contains("index") || !entry.at("index").is_number_integer() ||
                entry.at("index") < 0 || entry.at("index") >= imageList.size())
                throw std::invalid_argument("获取图像角度：结果 index 无法定位输入图像");
            const auto label = AngleLabel(imageList.at(entry.at("index").get<size_t>()), places);
            for (auto& detection : entry["sample_results"])
                if (detection.is_object()) detection["category_name"] = label;
            if (entry.contains("category_name")) entry["category_name"] = label;
        }
        return ModuleIO(imageList, std::move(output));
    }
};

DLCV_FLOW_REGISTER_MODULE("post_process/image_angle", ImageAngleModule);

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

static std::string FormatAffineKey(const std::vector<double>& a) {
    if (a.size() < 6) return std::string();
    char buf[256] = {0};
    std::snprintf(buf, sizeof(buf), "T:%.4f,%.4f,%.2f,%.4f,%.4f,%.2f", a[0], a[1], a[2], a[3], a[4], a[5]);
    return std::string(buf);
}

static std::string SerializeTransform(const TransformationState* st, int index, int originIndex) {
    if (st == nullptr || st->AffineMatrix2x3.size() < 6) {
        return "idx:" + std::to_string(index) + "|org:" + std::to_string(originIndex) + "|T:null";
    }
    return "idx:" + std::to_string(index) + "|org:" + std::to_string(originIndex) + "|" + FormatAffineKey(st->AffineMatrix2x3);
}

static std::string SerializeTransformSigFromJson(const Json& tObj) {
    if (!tObj.is_object() || !tObj.contains("affine_2x3") || !tObj.at("affine_2x3").is_array()) return std::string();
    const Json& a = tObj.at("affine_2x3");
    if (a.size() < 6) return std::string();
    std::vector<double> v(6, 0.0);
    for (size_t i = 0; i < 6; i++) { try { v[i] = a.at(i).get<double>(); } catch (...) { v[i] = 0.0; } }
    return FormatAffineKey(v);
}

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

static std::string SerializeTokenCompact(const Json& token) {
    try {
        if (token.is_null()) return "null";
        return token.dump();
    } catch (...) {
        return "null";
    }
}

static int SafeIntFromJson(const Json& token, int defaultValue) {
    try {
        if (token.is_number_integer()) return token.get<int>();
        if (token.is_number()) return static_cast<int>(std::llround(token.get<double>()));
        if (token.is_string()) return std::stoi(token.get<std::string>());
    } catch (...) {}
    return defaultValue;
}

static double SafeDoubleFromJson(const Json& token, double defaultValue) {
    try {
        if (token.is_number()) return token.get<double>();
        if (token.is_string()) return std::stod(token.get<std::string>());
    } catch (...) {}
    return defaultValue;
}

static bool TryReadOriginalSize(const Json& transform, int& width, int& height) {
    width = 0;
    height = 0;
    if (!transform.is_object()) return false;

    try {
        if (transform.contains("original_size") &&
            transform.at("original_size").is_array() &&
            transform.at("original_size").size() >= 2) {
            width = SafeIntFromJson(transform.at("original_size").at(0), 0);
            height = SafeIntFromJson(transform.at("original_size").at(1), 0);
            return width > 0 && height > 0;
        }
    } catch (...) {}

    try {
        width = transform.contains("original_width") ? SafeIntFromJson(transform.at("original_width"), 0) : 0;
        height = transform.contains("original_height") ? SafeIntFromJson(transform.at("original_height"), 0) : 0;
    } catch (...) {
        width = 0;
        height = 0;
    }
    return width > 0 && height > 0;
}

static bool TryReadCropBox(const Json& transform, int& x, int& y, int& width, int& height) {
    x = 0;
    y = 0;
    width = 0;
    height = 0;
    if (!transform.is_object() ||
        !transform.contains("crop_box") ||
        !transform.at("crop_box").is_array() ||
        transform.at("crop_box").size() < 4) {
        return false;
    }

    const Json& crop = transform.at("crop_box");
    x = SafeIntFromJson(crop.at(0), 0);
    y = SafeIntFromJson(crop.at(1), 0);
    width = SafeIntFromJson(crop.at(2), 0);
    height = SafeIntFromJson(crop.at(3), 0);
    return width > 0 && height > 0;
}

static bool TryReadOutputSize(const Json& transform, int& width, int& height) {
    width = 0;
    height = 0;
    if (!transform.is_object() ||
        !transform.contains("output_size") ||
        !transform.at("output_size").is_array() ||
        transform.at("output_size").size() < 2) {
        return false;
    }

    const Json& output = transform.at("output_size");
    width = SafeIntFromJson(output.at(0), 0);
    height = SafeIntFromJson(output.at(1), 0);
    return width > 0 && height > 0;
}

static bool TryReadAffine(const Json& transform, std::array<double, 6>& affine) {
    affine = {0.0, 0.0, 0.0, 0.0, 0.0, 0.0};
    if (!transform.is_object()) return false;

    if (transform.contains("affine_2x3") &&
        transform.at("affine_2x3").is_array() &&
        transform.at("affine_2x3").size() >= 6) {
        const Json& flat = transform.at("affine_2x3");
        for (size_t i = 0; i < 6; ++i) {
            affine[i] = SafeDoubleFromJson(flat.at(i), 0.0);
        }
        return true;
    }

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

    affine[0] = SafeDoubleFromJson(matrix.at(0).at(0), 0.0);
    affine[1] = SafeDoubleFromJson(matrix.at(0).at(1), 0.0);
    affine[2] = SafeDoubleFromJson(matrix.at(0).at(2), 0.0);
    affine[3] = SafeDoubleFromJson(matrix.at(1).at(0), 0.0);
    affine[4] = SafeDoubleFromJson(matrix.at(1).at(1), 0.0);
    affine[5] = SafeDoubleFromJson(matrix.at(1).at(2), 0.0);
    return true;
}

static bool IsIdentityAffine(const std::array<double, 6>& affine) {
    constexpr double eps = 1e-6;
    return std::abs(affine[0] - 1.0) < eps &&
           std::abs(affine[1]) < eps &&
           std::abs(affine[2]) < eps &&
           std::abs(affine[3]) < eps &&
           std::abs(affine[4] - 1.0) < eps &&
           std::abs(affine[5]) < eps;
}

static bool IsIdentityTransform(const Json& transform) {
    if (!transform.is_object()) return false;

    int originalW = 0, originalH = 0;
    int cropX = 0, cropY = 0, cropW = 0, cropH = 0;
    int outputW = 0, outputH = 0;
    std::array<double, 6> affine = {0.0, 0.0, 0.0, 0.0, 0.0, 0.0};
    const bool hasOriginalSize = TryReadOriginalSize(transform, originalW, originalH);
    const bool hasCrop = TryReadCropBox(transform, cropX, cropY, cropW, cropH);
    const bool hasOutput = TryReadOutputSize(transform, outputW, outputH);
    const bool hasAffine = TryReadAffine(transform, affine);

    if (!hasCrop && !hasAffine) {
        return hasOriginalSize;
    }

    if (hasCrop) {
        if (cropX != 0 || cropY != 0) return false;
        if (hasOutput && (outputW != cropW || outputH != cropH)) return false;
        if (hasOriginalSize && (cropW != originalW || cropH != originalH)) return false;
    } else if (hasOutput && hasOriginalSize && (outputW != originalW || outputH != originalH)) {
        return false;
    }

    if (hasAffine && !IsIdentityAffine(affine)) return false;
    return hasAffine || hasCrop;
}

static std::string TransformGroupKey(const Json* token) {
    if (token == nullptr || token->is_null()) return "__global__";
    if (IsIdentityTransform(*token)) return "__global__";
    return SerializeTokenCompact(*token);
}

static bool TryReadDouble(const Json& token, double& outVal) {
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
        struct LocalResultIndex final {
            bool IsLocal = false;
            int Index = -1;
            int OriginIndex = -1;
        };

        auto readLocalResultIndex = [](const Json& token) -> LocalResultIndex {
            LocalResultIndex out;
            if (!token.is_object()) return out;
            if (token.value("type", "") != "local") return out;
            out.IsLocal = true;
            out.Index = token.contains("index") ? SafeIntFromJson(token.at("index"), -1) : -1;
            out.OriginIndex = token.contains("origin_index")
                ? SafeIntFromJson(token.at("origin_index"), out.Index)
                : out.Index;
            return out;
        };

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

        std::vector<ModuleImage> mergedImages;
        Json mergedResults = Json::array();
        auto& mergedResultsArr = mergedResults.get_ref<Json::array_t&>();
        std::unordered_map<std::string, int> globalIndexBySource;
        const auto sourceKey = [](const ModuleImage& image) {
            // 按包装器实例去重：同一包装器出现在分类、OCR 等分支时复用编号，
            // 不同包装器即使共用底层原图也保持独立，避免合并后套用其它分支的变换。
            return std::to_string(image.InstanceId);
        };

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

            for (int i = 0; i < static_cast<int>(imgs.size()); i++) {
                const ModuleImage& im = imgs[static_cast<size_t>(i)];
                if (im.ImageObject.empty()) continue;

                const std::string key = sourceKey(im);
                int globalIdx = -1;
                auto found = globalIndexBySource.find(key);
                if (found != globalIndexBySource.end()) {
                    globalIdx = found->second;
                } else {
                    globalIdx = static_cast<int>(mergedImages.size());
                    globalIndexBySource.emplace(key, globalIdx);

                    // 同一源图可能在分类、OCR 等分支中重复出现。这里只追加一次并复用编号，
                    // 避免下游按 origin_index 聚合时把同一原图拆成多张逻辑原图。
                    ModuleImage newWrap(im.ImageObject, im.OriginalImage, im.TransformState, globalIdx);
                    newWrap.UniqueId = im.UniqueId;
                    mergedImages.push_back(newWrap);
                }
                localToGlobal[static_cast<size_t>(i)] = globalIdx;
            }
            if (res == nullptr) continue;

            auto appendMappedToken = [&](Json token) {
                if (!token.is_object()) return;
                const LocalResultIndex localIndex = readLocalResultIndex(token);
                if (!localIndex.IsLocal) {
                    mergedResultsArr.push_back(std::move(token));
                    return;
                }
                int idx = localIndex.Index;
                int oidx = localIndex.OriginIndex;
                Json& r2 = token;

                if (imgs.size() == 1 && !localToGlobal.empty() && localToGlobal[0] >= 0) {
                    r2["index"] = localToGlobal[0];
                    r2["origin_index"] = localToGlobal[0];
                } else {
                    if (idx >= 0 && idx < static_cast<int>(localToGlobal.size()) && localToGlobal[static_cast<size_t>(idx)] >= 0) {
                        r2["index"] = localToGlobal[static_cast<size_t>(idx)];
                    }
                    if (oidx >= 0 && oidx < static_cast<int>(localToGlobal.size()) && localToGlobal[static_cast<size_t>(oidx)] >= 0) {
                        r2["origin_index"] = localToGlobal[static_cast<size_t>(oidx)];
                    }
                    if (!r2.contains("origin_index") && r2.contains("index")) r2["origin_index"] = r2["index"];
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

        return ModuleIO(std::move(mergedImages), std::move(mergedResults), Json::array());
    }
};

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
        const std::vector<ModuleImage>& inImages = imageList;
        const Json emptyResults = Json::array();
        const Json& inResults = resultList.is_array() ? resultList : emptyResults;

        const auto& keepSet = _keepSet;

        std::vector<ModuleImage> mainImages;
        Json mainResults = Json::array();
        std::vector<ModuleImage> altImages;
        Json altResults = Json::array();

        // image key map
        std::unordered_map<std::string, ModuleImage> keyToImage;
        for (int i = 0; i < static_cast<int>(inImages.size()); i++) {
            const ModuleImage& wrap = inImages[static_cast<size_t>(i)];
            if (wrap.ImageObject.empty()) continue;
            const std::string key = SerializeTransform(&wrap.TransformState, i, wrap.OriginalIndex);
            keyToImage[key] = wrap;
        }

        for (const auto& t : inResults) {
            if (!t.is_object()) continue;
            const Json& r = t;
            const int idx = r.contains("index") ? r.at("index").get<int>() : -1;
            const int originIndex = r.contains("origin_index") ? r.at("origin_index").get<int>() : idx;
            TransformationState st;
            try { if (r.contains("transform") && r.at("transform").is_object()) st = TransformationState::FromJson(r.at("transform")); } catch (...) {}
            const std::string key = SerializeTransform(&st, idx, originIndex);

            std::vector<Json> sKeep;
            std::vector<Json> sAlt;
            if (r.contains("sample_results") && r.at("sample_results").is_array()) {
                for (const auto& s : r.at("sample_results")) {
                    if (!s.is_object()) continue;
                    const std::string cat = s.value("category_name", "");
                    if (keepSet.empty() || keepSet.count(cat)) sKeep.push_back(s);
                    else sAlt.push_back(s);
                }
            }

            auto itImg = keyToImage.find(key);
            if (itImg == keyToImage.end()) continue;
            const ModuleImage imgObj = itImg->second;

            if (!sKeep.empty() || !r.contains("sample_results")) {
                mainImages.push_back(imgObj);
                Json e = Json::object();
                e["type"] = "local";
                e["index"] = static_cast<int>(mainResults.size());
                e["origin_index"] = originIndex;
                e["transform"] = st.ToJson();
                Json arr = Json::array();
                for (const auto& x : sKeep) arr.push_back(x);
                e["sample_results"] = arr;
                mainResults.push_back(e);
            }
            if (!sAlt.empty()) {
                altImages.push_back(imgObj);
                Json e2 = Json::object();
                e2["type"] = "local";
                e2["index"] = static_cast<int>(altResults.size());
                e2["origin_index"] = originIndex;
                e2["transform"] = st.ToJson();
                Json arr2 = Json::array();
                for (const auto& x : sAlt) arr2.push_back(x);
                e2["sample_results"] = arr2;
                altResults.push_back(e2);
            }
        }

        // extra output
        this->ExtraOutputs.push_back(ModuleChannel(altImages, altResults));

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

private:
    std::unordered_set<std::string> _keepSet;

    void RefreshCachedProperties() {
        const auto cats = ReadStringList(Properties, "categories");
        _keepSet.clear();
        _keepSet.insert(cats.begin(), cats.end());
    }
};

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

        const int imageCount = static_cast<int>(imageList.size());

        // 构建图像索引映射（与 Python 侧 _pick_wrapper_index 一致）
        std::unordered_map<int, int> indexToWrapperIndex;  // folded index -> wrapper index
        std::unordered_map<int, int> originToWrapperIndex; // folded origin -> wrapper index
        std::unordered_map<std::string, std::vector<int>> sigToIndices;
        for (int i = 0; i < imageCount; i++) {
            const auto& wrap = imageList[static_cast<size_t>(i)];
            const int idxFolded = FoldAliasIndex(i, imageCount);
            const int originFolded = FoldAliasIndex(wrap.OriginalIndex, imageCount);
            indexToWrapperIndex[idxFolded] = i;
            originToWrapperIndex[originFolded] = i;

            const std::string sig = SerializeTransformKey(wrap.TransformState);
            if (!sig.empty()) {
                sigToIndices[sig].push_back(i);
            }
        }

        // 为每个类别和 others 准备桶
        std::vector<std::vector<std::pair<Json, int>>> categoryBuckets(categories.size());
        std::vector<std::pair<Json, int>> othersBucket;
        std::vector<Json> nonLocalOthers;

        const auto& catLowerMap = _catLowerMap;

        for (const auto& entry : inResults) {
            if (!entry.is_object()) continue;
            if (!entry.contains("type") || !entry.at("type").is_string() ||
                entry.at("type").get<std::string>() != "local") {
                nonLocalOthers.push_back(entry);
                continue;
            }
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                nonLocalOthers.push_back(entry);
                continue;
            }
            const auto& sampleResults = entry.at("sample_results");

            const int wrapperIndex = PickWrapperIndex(entry, imageCount, indexToWrapperIndex, originToWrapperIndex, sigToIndices);

            std::unordered_map<int, std::vector<Json>> catDets;
            std::vector<Json> uncategorizedDets;
            for (const auto& d : sampleResults) {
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
                catDets[it->second].push_back(d);
            }

            for (const auto& kv : catDets) {
                Json e = entry;
                e["sample_results"] = Json(kv.second);
                categoryBuckets[kv.first].emplace_back(std::move(e), wrapperIndex);
            }

            if (!uncategorizedDets.empty()) {
                Json e = entry;
                e["sample_results"] = Json(uncategorizedDets);
                othersBucket.emplace_back(std::move(e), wrapperIndex);
            }
        }

        // 构建每个类别的输出
        std::vector<std::pair<std::vector<ModuleImage>, Json>> categoryOutputs;
        categoryOutputs.reserve(categories.size());
        for (int i = 0; i < static_cast<int>(categories.size()); i++) {
            categoryOutputs.push_back(BuildImagesAndResults(categoryBuckets[i], imageList, imageCount, nonLocalOthers));
        }
        auto othersOutput = BuildImagesAndResults(othersBucket, imageList, imageCount, nonLocalOthers);

        auto& mainOutput = categoryOutputs[0];

        // ExtraOutputs = 其他类别
        for (int i = 1; i < static_cast<int>(categoryOutputs.size()); i++) {
            ExtraOutputs.push_back(ModuleChannel(std::move(categoryOutputs[i].first), std::move(categoryOutputs[i].second)));
        }
        // others 放在最后一个 pair
        ExtraOutputs.push_back(ModuleChannel(std::move(othersOutput.first), std::move(othersOutput.second)));

        // 标量输出：是否存在任何匹配
        bool hasAny = false;
        for (const auto& out : categoryOutputs) {
            if (out.second.is_array() && !out.second.empty()) {
                hasAny = true;
                break;
            }
        }
        ScalarOutputsByName["has_positive"] = hasAny;

        return ModuleIO(std::move(mainOutput.first), std::move(mainOutput.second), Json::array());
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
                // trim
                size_t start = s.find_first_not_of(" \t\r\n");
                if (start == std::string::npos) continue;
                size_t end = s.find_last_not_of(" \t\r\n");
                s = s.substr(start, end - start + 1);
                if (!s.empty()) out.push_back(s);
            }
        } catch (...) {}
        return out;
    }

    static int FoldAliasIndex(int rawIndex, int imageCount) {
        if (imageCount <= 0) return rawIndex >= 0 ? rawIndex : 0;
        if (rawIndex < 0) return 0;
        return rawIndex % imageCount;
    }

    static int FoldIndex(const Json& value, int imageCount) {
        if (imageCount <= 0 || value.is_boolean()) return -1;
        try {
            int iv = -1;
            if (value.is_number_integer()) iv = value.get<int>();
            else if (value.is_number()) iv = static_cast<int>(std::llround(value.get<double>()));
            else if (value.is_string()) iv = std::stoi(value.get<std::string>());
            else return -1;
            if (iv < 0) return -1;
            return iv % imageCount;
        } catch (...) { return -1; }
    }

    static std::string SerializeTransformKey(const TransformationState& st) {
        return SerializeTransformKey(st.ToJson());
    }

    static std::string SerializeTransformKey(const Json& tObj) {
        if (!tObj.is_object()) return std::string();
        try {
            Json normalized = Json::object();
            std::vector<std::string> keys;
            for (auto it = tObj.begin(); it != tObj.end(); ++it) keys.push_back(it.key());
            std::sort(keys.begin(), keys.end());
            for (const auto& k : keys) normalized[k] = NormalizeTransformJson(tObj.at(k));
            return normalized.dump();
        } catch (...) {
            return tObj.dump();
        }
    }

    static Json NormalizeTransformJson(const Json& token) {
        if (token.is_object()) {
            Json normalized = Json::object();
            std::vector<std::string> keys;
            for (auto it = token.begin(); it != token.end(); ++it) keys.push_back(it.key());
            std::sort(keys.begin(), keys.end());
            for (const auto& k : keys) normalized[k] = NormalizeTransformJson(token.at(k));
            return normalized;
        }
        if (token.is_array()) {
            Json normalized = Json::array();
            for (const auto& item : token) normalized.push_back(NormalizeTransformJson(item));
            return normalized;
        }
        if (token.is_number_float()) {
            return Json(std::round(token.get<double>() * 1e6) / 1e6);
        }
        return token;
    }

    static int PickWrapperIndex(
        const Json& entry,
        int imageCount,
        const std::unordered_map<int, int>& indexToWrapperIndex,
        const std::unordered_map<int, int>& originToWrapperIndex,
        const std::unordered_map<std::string, std::vector<int>>& sigToIndices) {
        int idx = FoldIndex(entry.value("index", Json()), imageCount);
        if (idx >= 0 && indexToWrapperIndex.find(idx) != indexToWrapperIndex.end()) return idx;

        int oidx = FoldIndex(entry.value("origin_index", Json()), imageCount);
        if (oidx >= 0) {
            auto it = originToWrapperIndex.find(oidx);
            if (it != originToWrapperIndex.end()) return it->second;
        }

        if (entry.contains("transform") && entry.at("transform").is_object()) {
            const std::string sig = SerializeTransformKey(entry.at("transform"));
            if (!sig.empty()) {
                auto it = sigToIndices.find(sig);
                if (it != sigToIndices.end() && it->second.size() == 1) return it->second[0];
            }
        }
        return -1;
    }

    static std::pair<std::vector<ModuleImage>, Json> BuildImagesAndResults(
        const std::vector<std::pair<Json, int>>& bucket,
        const std::vector<ModuleImage>& wrappers,
        int imageCount,
        const std::vector<Json>& nonLocalOthers) {

        std::vector<bool> flags(wrappers.size(), false);
        std::unordered_set<std::string> transFlags;
        std::unordered_set<int> indexFlags;
        std::unordered_set<int> originFlags;

        for (const auto& t : bucket) {
            const Json& e = t.first;
            const int wi = t.second;
            if (wi >= 0) {
                flags[static_cast<size_t>(wi)] = true;
                continue;
            }

            if (e.contains("transform") && e.at("transform").is_object()) {
                const std::string sig = SerializeTransformKey(e.at("transform"));
                if (!sig.empty()) {
                    transFlags.insert(sig);
                    continue;
                }
            }

            const int idx = FoldIndex(e.value("index", Json()), imageCount);
            if (idx >= 0) {
                indexFlags.insert(idx);
                continue;
            }
            const int oidx = FoldIndex(e.value("origin_index", Json()), imageCount);
            if (oidx >= 0) originFlags.insert(oidx);
        }

        for (size_t i = 0; i < wrappers.size(); i++) {
            if (flags[i]) continue;
            const auto& wrap = wrappers[i];
            const std::string sig = SerializeTransformKey(wrap.TransformState);
            const int wrappedOrigin = FoldAliasIndex(wrap.OriginalIndex, imageCount);
            if (!sig.empty() && transFlags.count(sig)) flags[i] = true;
            else if (indexFlags.count(static_cast<int>(i))) flags[i] = true;
            else if (originFlags.count(wrappedOrigin)) flags[i] = true;
        }

        std::vector<ModuleImage> outImages;
        std::unordered_map<int, int> reindex;
        for (size_t i = 0; i < wrappers.size(); i++) {
            if (flags[i]) {
                reindex[static_cast<int>(i)] = static_cast<int>(outImages.size());
                outImages.push_back(wrappers[i]);
            }
        }

        Json outResults = Json::array();
        for (const auto& t : bucket) {
            Json e = t.first;
            const int wi = t.second;
            if (wi >= 0) {
                auto it = reindex.find(wi);
                if (it != reindex.end()) e["index"] = it->second;
            }
            outResults.push_back(std::move(e));
        }
        for (const auto& e : nonLocalOthers) {
            outResults.push_back(e);
        }

        return std::make_pair(std::move(outImages), std::move(outResults));
    }
};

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

        std::vector<ModuleImage> mainImages;
        Json mainResults = Json::array();
        std::vector<ModuleImage> altImages;
        Json altResults = Json::array();
        std::unordered_map<const Json*, double> maskAreaCache;

        // map entry->image by (idx, origin, transform sig)
        std::unordered_map<int, int> originToIdx;
        std::unordered_map<std::string, int> sigToIdx;
        for (int i = 0; i < static_cast<int>(inImages.size()); i++) {
            originToIdx[inImages[static_cast<size_t>(i)].OriginalIndex] = i;
            if (inImages[static_cast<size_t>(i)].TransformState.AffineMatrix2x3.size() >= 6) {
                sigToIdx[FormatAffineKey(inImages[static_cast<size_t>(i)].TransformState.AffineMatrix2x3)] = i;
            }
        }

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
                if (!obj.is_object()) {
                    alignedLocalFastPath = false;
                    break;
                }
                if (obj.value("type", "") != "local") {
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
                    Json e = Json::object();
                    e["type"] = "local";
                    e["index"] = static_cast<int>(mainResults.size());
                    e["origin_index"] = originIndex;
                    e["transform"] = transformOut;
                    e["sample_results"] = hasSampleResults ? std::move(passArr) : Json::array();
                    mainResults.push_back(std::move(e));
                }

                if (emitFailBranch && hasSampleResults && !failArr.empty()) {
                    altImages.push_back(imgObj);
                    Json e2 = Json::object();
                    e2["type"] = "local";
                    e2["index"] = static_cast<int>(altResults.size());
                    e2["origin_index"] = originIndex;
                    e2["transform"] = transformOut;
                    e2["sample_results"] = std::move(failArr);
                    altResults.push_back(std::move(e2));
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

        std::vector<bool> passFlags(inImages.size(), false);
        std::vector<bool> failFlags(inImages.size(), false);
        std::vector<Json> passEntries;
        std::vector<Json> failEntries;

        for (const auto& token : inResults) {
            if (!token.is_object()) continue;
            const Json& entry = token;
            if (entry.value("type", "") != "local") continue;

            int idx = entry.contains("index") ? entry.at("index").get<int>() : -1;
            int originIndex = entry.contains("origin_index") ? entry.at("origin_index").get<int>() : idx;
            std::string sig;
            try { if (entry.contains("transform") && entry.at("transform").is_object()) sig = SerializeTransformSigFromJson(entry.at("transform")); } catch (...) {}
            int imgIdx = (idx >= 0 && idx < static_cast<int>(inImages.size())) ? idx : -1;
            if (imgIdx < 0 && originToIdx.count(originIndex)) imgIdx = originToIdx[originIndex];
            if (imgIdx < 0 && !sig.empty() && sigToIdx.count(sig)) imgIdx = sigToIdx[sig];
            if (imgIdx < 0 || imgIdx >= static_cast<int>(inImages.size())) continue;

            Json passArr = Json::array();
            Json failArr = emitFailBranch ? Json::array() : Json();
            if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                const Json& samples = entry.at("sample_results");
                auto& passVec = passArr.get_ref<Json::array_t&>();
                passVec.reserve(samples.size());
                Json::array_t* failVec = nullptr;
                if (emitFailBranch) {
                    failVec = &failArr.get_ref<Json::array_t&>();
                    failVec->reserve(samples.size());
                }
                for (const auto& s : entry.at("sample_results")) {
                    if (!s.is_object()) continue;
                    if (noFilter || passOne(s)) passVec.push_back(s);
                    else if (failVec != nullptr) failVec->push_back(s);
                }
            }

            Json transformOut = Json();
            if (entry.contains("transform") && entry.at("transform").is_object()) {
                transformOut = entry.at("transform");
            }

            if (!passArr.empty()) {
                passFlags[imgIdx] = true;
                Json e = Json::object();
                e["type"] = "local";
                e["index"] = imgIdx;
                e["origin_index"] = originIndex;
                e["transform"] = transformOut;
                e["sample_results"] = std::move(passArr);
                passEntries.push_back(std::move(e));
            }
            if (emitFailBranch && !failArr.empty()) {
                failFlags[imgIdx] = true;
                Json e2 = Json::object();
                e2["type"] = "local";
                e2["index"] = imgIdx;
                e2["origin_index"] = originIndex;
                e2["transform"] = transformOut;
                e2["sample_results"] = std::move(failArr);
                failEntries.push_back(std::move(e2));
            }
        }

        auto buildReindexMap = [](const std::vector<bool>& flags) -> std::unordered_map<int, int> {
            std::unordered_map<int, int> mp;
            int newIdx = 0;
            for (int i = 0; i < static_cast<int>(flags.size()); ++i) {
                if (flags[i]) {
                    mp[i] = newIdx++;
                }
            }
            return mp;
        };

        auto passReindex = buildReindexMap(passFlags);
        auto failReindex = buildReindexMap(failFlags);

        for (int i = 0; i < static_cast<int>(inImages.size()); ++i) {
            if (passFlags[i]) mainImages.push_back(inImages[i]);
            if (failFlags[i]) altImages.push_back(inImages[i]);
        }

        for (auto& e : passEntries) {
            int imgIdx = -1;
            try { if (e.contains("index")) imgIdx = e.at("index").get<int>(); } catch (...) {}
            if (imgIdx >= 0) {
                auto it = passReindex.find(imgIdx);
                if (it != passReindex.end()) {
                    e["index"] = it->second;
                }
            }
            mainResults.push_back(std::move(e));
        }
        for (auto& e : failEntries) {
            int imgIdx = -1;
            try { if (e.contains("index")) imgIdx = e.at("index").get<int>(); } catch (...) {}
            if (imgIdx >= 0) {
                auto it = failReindex.find(imgIdx);
                if (it != failReindex.end()) {
                    e["index"] = it->second;
                }
            }
            altResults.push_back(std::move(e));
        }

        if (emitFailBranch) {
            this->ExtraOutputs.push_back(ModuleChannel(std::move(altImages), std::move(altResults)));
        }
        bool hasPositive = false;
        for (const auto& t : mainResults) {
            if (t.is_object() && t.contains("sample_results") && t.at("sample_results").is_array() && !t.at("sample_results").empty()) { hasPositive = true; break; }
        }
        this->ScalarOutputsByName["has_positive"] = hasPositive;
        return ModuleIO(std::move(mainImages), std::move(mainResults), Json::array());
    }
};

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

        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object()) { outResults.push_back(token); continue; }
            Json entry = token;
            if (entry.value("type", "") != "local") { outResults.push_back(entry); continue; }
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) { outResults.push_back(entry); continue; }
            Json newDets = Json::array();
            for (const auto& dToken : entry.at("sample_results")) {
                if (!dToken.is_object()) { newDets.push_back(dToken); continue; }
                Json d = dToken;
                if (d.contains("category_name") && d.at("category_name").is_string()) {
                    std::string cat = d.at("category_name").get<std::string>();
                    std::string newCat = cat;
                    for (const auto& kv : _mapping) {
                        newCat = ReplaceAll(newCat, kv.first, kv.second);
                    }
                    d["category_name"] = newCat;
                }
                newDets.push_back(d);
            }
            entry["sample_results"] = newDets;
            outResults.push_back(entry);
        }
        return ModuleIO(images, outResults, Json::array());
    }

private:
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

/// post_process/result_category_override, features/result_category_override
/// 行为：按图像索引将第二路结果的类别名一一对应覆盖主结果。
/// 匹配优先级：index > origin_index > transform 签名。
/// 若某条主结果找不到对应替换标签，保持原类别不变。
class ResultCategoryOverrideModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        // Python: extra_inputs_in[1]["result_list"]；C++ 执行器聚合后对应 ExtraInputsIn[0].ResultList。
        Json replaceResults = Json::array();
        if (!ExtraInputsIn.empty() && ExtraInputsIn[0].ResultList.is_array()) {
            replaceResults = ExtraInputsIn[0].ResultList;
        }

        // 构建替换标签映射
        std::map<int, std::string> indexMap;
        std::map<int, std::string> originMap;
        std::map<std::string, std::string> transformMap;
        BuildOverrideMap(replaceResults, indexMap, originMap, transformMap);
        if (indexMap.empty() && originMap.empty() && transformMap.empty()) {
            return ModuleIO(images, results, Json::array());
        }

        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object()) {
                outResults.push_back(token);
                continue;
            }

            const Json& entry = token;
            // 非 local 条目透传
            if (!entry.contains("type") || entry.at("type") != "local") {
                outResults.push_back(entry);
                continue;
            }

            const std::string overrideName = ResolveOverrideName(entry, indexMap, originMap, transformMap);
            if (overrideName.empty()) {
                outResults.push_back(entry);
                continue;
            }

            bool changed = false;
            Json entryCopy = entry;

            if (entry.contains("category_name") && entry.at("category_name").is_string()) {
                entryCopy["category_name"] = overrideName;
                changed = true;
            }

            if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                bool sampleChanged = false;
                Json newSampleResults = OverrideSampleResults(entry.at("sample_results"), overrideName, sampleChanged);
                if (sampleChanged) {
                    entryCopy["sample_results"] = std::move(newSampleResults);
                    changed = true;
                }
            }

            outResults.push_back(changed ? entryCopy : entry);
        }

        return ModuleIO(images, outResults, Json::array());
    }

private:
    static std::string NormalizeCategoryName(const Json& token) {
        if (!token.is_string()) return std::string();
        std::string s = token.get<std::string>();
        bool hasNonSpace = false;
        for (char c : s) {
            if (!std::isspace(static_cast<unsigned char>(c))) {
                hasNonSpace = true;
                break;
            }
        }
        return hasNonSpace ? s : std::string();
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
            if (!detToken.is_object()) continue;
            const Json& det = detToken;
            if (!det.contains("category_name")) continue;
            const std::string detName = NormalizeCategoryName(det.at("category_name"));
            if (!detName.empty()) return detName;
        }
        return std::string();
    }

    static void BuildOverrideMap(
        const Json& replaceResults,
        std::map<int, std::string>& indexMap,
        std::map<int, std::string>& originMap,
        std::map<std::string, std::string>& transformMap
    ) {
        if (!replaceResults.is_array()) return;
        for (const auto& token : replaceResults) {
            if (!token.is_object()) continue;
            const Json& entry = token;
            if (!entry.contains("type") || entry.at("type") != "local") continue;

            const std::string label = ExtractEntryCategoryName(entry);
            if (label.empty()) continue;

            if (entry.contains("index") && entry.at("index").is_number()) {
                try {
                    int idx = entry.at("index").get<int>();
                    if (idx >= 0) indexMap[idx] = label;
                } catch (...) {}
            }
            if (entry.contains("origin_index") && entry.at("origin_index").is_number()) {
                try {
                    int oidx = entry.at("origin_index").get<int>();
                    if (oidx >= 0) originMap[oidx] = label;
                } catch (...) {}
            }
            if (entry.contains("transform") && entry.at("transform").is_object()) {
                try {
                    transformMap[entry.at("transform").dump()] = label;
                } catch (...) {}
            }
        }
    }

    static std::string ResolveOverrideName(
        const Json& entry,
        const std::map<int, std::string>& indexMap,
        const std::map<int, std::string>& originMap,
        const std::map<std::string, std::string>& transformMap
    ) {
        if (!entry.is_object()) return std::string();

        // 1) index
        if (entry.contains("index") && entry.at("index").is_number()) {
            try {
                int idx = entry.at("index").get<int>();
                if (idx >= 0) {
                    auto it = indexMap.find(idx);
                    if (it != indexMap.end()) return it->second;
                }
            } catch (...) {}
        }

        // 2) origin_index
        if (entry.contains("origin_index") && entry.at("origin_index").is_number()) {
            try {
                int oidx = entry.at("origin_index").get<int>();
                if (oidx >= 0) {
                    auto it = originMap.find(oidx);
                    if (it != originMap.end()) return it->second;
                }
            } catch (...) {}
        }

        // 3) transform
        if (entry.contains("transform") && entry.at("transform").is_object()) {
            try {
                auto it = transformMap.find(entry.at("transform").dump());
                if (it != transformMap.end()) return it->second;
            } catch (...) {}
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
            const Json& det = detToken;
            if (det.contains("category_name") && det.at("category_name").is_string()) {
                Json detCopy = det;
                detCopy["category_name"] = overrideName;
                out.push_back(std::move(detCopy));
                changed = true;
            } else {
                out.push_back(det);
            }
        }
        return out;
    }
};

/// post_process/mask_to_rbox, features/mask_to_rbox
class PolyFilterModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const Json results = resultList.is_array() ? resultList : Json::array();
        const std::string direction = NormalizeDirection(ReadString("direction", "up"));
        const bool fitLine = ReadBool("fit_line", false);
        const double maskThreshold = ReadDouble("mask_threshold", 127.0);
        const int leftClip = ReadNonNegativeInt({"left_clip", "left_crop", "left_trim"});
        const int rightClip = ReadNonNegativeInt({"right_clip", "right_crop", "right_trim"});

        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object() || token.value("type", "") != "local" ||
                !token.contains("sample_results") || !token.at("sample_results").is_array()) {
                outResults.push_back(token);
                continue;
            }

            Json entry = token;
            Json detections = Json::array();
            for (const auto& detToken : token.at("sample_results")) {
                if (!detToken.is_object()) {
                    detections.push_back(detToken);
                    continue;
                }

                Json det = detToken;
                cv::Mat sourceMask;
                std::array<double, 4> bboxXyxy{};
                std::string sourceType;
                if (!BuildSourceMask(detToken, maskThreshold, sourceMask, bboxXyxy, sourceType)) {
                    detections.push_back(detToken);
                    continue;
                }

                std::vector<cv::Point2d> polyline;
                std::vector<cv::Point2d> fitPoints;
                std::array<double, 4> bboxXywh{};
                if (!MaskToPolyline(sourceMask, bboxXyxy, direction, leftClip, rightClip,
                                    polyline, fitPoints, bboxXywh)) {
                    detections.push_back(detToken);
                    continue;
                }

                for (const char* key : {"polygon", "poly", "mask_array", "mask_rle", "mask"}) {
                    det.erase(key);
                }
                if (det.contains("with_mask")) det["with_mask"] = false;

                std::string mode = "boundary_line";
                std::array<double, 5> rbox{};
                if (fitLine && FitPolylineToRBox(fitPoints, rbox)) {
                    det.erase("polyline");
                    if (det.contains("extra_info") && det.at("extra_info").is_object()) {
                        det["extra_info"].erase("polyline");
                        if (det["extra_info"].empty()) det.erase("extra_info");
                    }
                    det["bbox"] = Json::array({rbox[0], rbox[1], rbox[2], rbox[3], rbox[4]});
                    mode = "line_fit_rbox";
                } else {
                    Json extraInfo = det.contains("extra_info") && det.at("extra_info").is_object()
                        ? det.at("extra_info") : Json::object();
                    Json points = Json::array();
                    for (const auto& point : polyline) points.push_back(Json::array({point.x, point.y}));
                    extraInfo["polyline"] = std::move(points);
                    det["extra_info"] = std::move(extraInfo);
                    det["bbox"] = Json::array({bboxXywh[0], bboxXywh[1], bboxXywh[2], bboxXywh[3]});
                }

                Json metadata = det.contains("metadata") && det.at("metadata").is_object()
                    ? det.at("metadata") : Json::object();
                metadata["poly_filter_direction"] = direction;
                metadata["poly_filter_source"] = sourceType;
                metadata["poly_filter_mode"] = mode;
                det["metadata"] = std::move(metadata);
                detections.push_back(std::move(det));
            }
            entry["sample_results"] = std::move(detections);
            outResults.push_back(std::move(entry));
        }
        return ModuleIO(imageList, std::move(outResults), Json::array());
    }

private:
    static std::string NormalizeDirection(std::string value) {
        std::transform(value.begin(), value.end(), value.begin(), [](unsigned char c) {
            return static_cast<char>(std::tolower(c));
        });
        if (value == "down" || value == "bottom" || value == "lower" || value == "lower_half") return "down";
        if (value == "left") return "left";
        if (value == "right") return "right";
        return "up";
    }

    int ReadNonNegativeInt(std::initializer_list<const char*> keys) const {
        if (!Properties.is_object()) return 0;
        for (const char* key : keys) {
            if (!Properties.contains(key)) continue;
            const double value = SafeDoubleFromJson(Properties.at(key), 0.0);
            if (!std::isfinite(value) || value <= 0.0) return 0;
            return value >= static_cast<double>(std::numeric_limits<int>::max())
                ? std::numeric_limits<int>::max() : static_cast<int>(value);
        }
        return 0;
    }

    static bool ParseRing(const Json& token, std::vector<cv::Point2f>& ring) {
        ring.clear();
        if (!token.is_array()) return false;
        for (const auto& point : token) {
            try {
                if (point.is_array() && point.size() >= 2) {
                    ring.emplace_back(point.at(0).get<float>(), point.at(1).get<float>());
                } else if (point.is_object() && point.contains("x") && point.contains("y")) {
                    ring.emplace_back(point.at("x").get<float>(), point.at("y").get<float>());
                }
            } catch (...) {}
        }
        return ring.size() >= 3;
    }

    static std::vector<std::vector<cv::Point2f>> ExtractPolygonRings(const Json& det) {
        std::vector<std::vector<cv::Point2f>> rings;
        std::vector<cv::Point2f> ring;
        if (det.contains("polygon") && ParseRing(det.at("polygon"), ring)) rings.push_back(ring);
        if (det.contains("poly") && det.at("poly").is_array()) {
            if (ParseRing(det.at("poly"), ring)) {
                rings.push_back(ring);
            } else {
                for (const auto& item : det.at("poly")) {
                    if (ParseRing(item, ring)) rings.push_back(ring);
                }
            }
        }
        return rings;
    }

    static bool ParseBboxToXyxy(const Json& token, std::array<double, 4>& bbox) {
        if (!token.is_array()) return false;
        try {
            if (token.size() == 4) {
                const double x = token.at(0).get<double>();
                const double y = token.at(1).get<double>();
                const double width = token.at(2).get<double>();
                const double height = token.at(3).get<double>();
                if (width <= 0.0 || height <= 0.0) return false;
                bbox = {x, y, x + width, y + height};
                return true;
            }
            if (token.size() >= 5) {
                const cv::RotatedRect rect(
                    cv::Point2f(token.at(0).get<float>(), token.at(1).get<float>()),
                    cv::Size2f(std::max(1.0f, token.at(2).get<float>()),
                               std::max(1.0f, token.at(3).get<float>())),
                    token.at(4).get<float>() * 180.0f / static_cast<float>(kPi));
                cv::Point2f points[4];
                rect.points(points);
                double minX = points[0].x, minY = points[0].y;
                double maxX = points[0].x, maxY = points[0].y;
                for (int i = 1; i < 4; i++) {
                    minX = std::min(minX, static_cast<double>(points[i].x));
                    minY = std::min(minY, static_cast<double>(points[i].y));
                    maxX = std::max(maxX, static_cast<double>(points[i].x));
                    maxY = std::max(maxY, static_cast<double>(points[i].y));
                }
                bbox = {minX, minY, maxX, maxY};
                return true;
            }
        } catch (...) {}
        return false;
    }

    static cv::Mat EnsureMaskSizeAndBinary(const cv::Mat& source, int width, int height, double threshold) {
        if (source.empty() || width <= 0 || height <= 0) return cv::Mat();
        cv::Mat gray;
        if (source.channels() == 1) gray = source;
        else if (source.channels() == 3) cv::cvtColor(source, gray, cv::COLOR_BGR2GRAY);
        else if (source.channels() == 4) cv::cvtColor(source, gray, cv::COLOR_BGRA2GRAY);
        else return cv::Mat();

        cv::Mat resized;
        if (gray.cols != width || gray.rows != height) {
            cv::resize(gray, resized, cv::Size(width, height), 0.0, 0.0, cv::INTER_LINEAR);
        } else {
            resized = gray;
        }

        const double appliedThreshold = resized.depth() == CV_8U && threshold <= 1.0
            ? std::max(0.0, std::min(255.0, threshold * 255.0)) : threshold;
        cv::Mat binary;
        cv::threshold(resized, binary, appliedThreshold, 255.0, cv::THRESH_BINARY);
        if (binary.type() != CV_8UC1) binary.convertTo(binary, CV_8UC1);
        return binary;
    }

    static bool BuildMaskFromPolygon(const std::vector<cv::Point2f>& ring, cv::Mat& mask,
                                     std::array<double, 4>& bbox) {
        if (ring.size() < 3) return false;
        float minX = ring[0].x, minY = ring[0].y, maxX = ring[0].x, maxY = ring[0].y;
        for (const auto& point : ring) {
            minX = std::min(minX, point.x);
            minY = std::min(minY, point.y);
            maxX = std::max(maxX, point.x);
            maxY = std::max(maxY, point.y);
        }
        const int x1 = static_cast<int>(std::floor(minX));
        const int y1 = static_cast<int>(std::floor(minY));
        const int x2 = static_cast<int>(std::ceil(maxX));
        const int y2 = static_cast<int>(std::ceil(maxY));
        if (x2 <= x1 || y2 <= y1) return false;

        std::vector<cv::Point> local;
        local.reserve(ring.size());
        for (const auto& point : ring) {
            local.emplace_back(cvRound(point.x - static_cast<float>(x1)),
                               cvRound(point.y - static_cast<float>(y1)));
        }
        mask = cv::Mat::zeros(y2 - y1, x2 - x1, CV_8UC1);
        cv::fillPoly(mask, std::vector<std::vector<cv::Point>>{local}, cv::Scalar(255));
        bbox = {static_cast<double>(x1), static_cast<double>(y1),
                static_cast<double>(x2), static_cast<double>(y2)};
        return !mask.empty();
    }

    static bool BuildMaskFromArray(const Json& token, int width, int height, double threshold, cv::Mat& mask) {
        if (!token.is_array() || token.empty() || !token.at(0).is_array() || token.at(0).empty()) return false;
        const int sourceHeight = static_cast<int>(token.size());
        const int sourceWidth = static_cast<int>(token.at(0).size());
        cv::Mat source = cv::Mat::zeros(sourceHeight, sourceWidth, CV_32FC1);
        for (int y = 0; y < sourceHeight; y++) {
            if (!token.at(static_cast<size_t>(y)).is_array()) continue;
            const auto& row = token.at(static_cast<size_t>(y));
            const int rowWidth = std::min(sourceWidth, static_cast<int>(row.size()));
            for (int x = 0; x < rowWidth; x++) {
                source.at<float>(y, x) = static_cast<float>(SafeDoubleFromJson(row.at(static_cast<size_t>(x)), 0.0));
            }
        }
        mask = EnsureMaskSizeAndBinary(source, width, height, threshold);
        return !mask.empty();
    }

    static bool BuildSourceMask(const Json& det, double threshold, cv::Mat& mask,
                                std::array<double, 4>& bbox, std::string& sourceType) {
        auto rings = ExtractPolygonRings(det);
        if (!rings.empty()) {
            auto largest = std::max_element(rings.begin(), rings.end(), [](const auto& lhs, const auto& rhs) {
                return std::abs(cv::contourArea(lhs)) < std::abs(cv::contourArea(rhs));
            });
            if (largest != rings.end() && BuildMaskFromPolygon(*largest, mask, bbox)) {
                sourceType = "polygon";
                return true;
            }
        }

        if (!det.contains("bbox") || !ParseBboxToXyxy(det.at("bbox"), bbox)) return false;
        const int width = std::max(1, cvRound(bbox[2] - bbox[0]));
        const int height = std::max(1, cvRound(bbox[3] - bbox[1]));
        if (det.contains("mask_rle")) {
            try {
                cv::Mat decoded = MaskInfoToMat(det.at("mask_rle"));
                mask = EnsureMaskSizeAndBinary(decoded, width, height, threshold);
                if (!mask.empty()) {
                    sourceType = "mask_rle";
                    return true;
                }
            } catch (...) {}
        }
        if (det.contains("mask_array") && BuildMaskFromArray(det.at("mask_array"), width, height, threshold, mask)) {
            sourceType = "mask_array";
            return true;
        }
        return false;
    }

    static cv::Mat KeepLargestComponent(const cv::Mat& input) {
        if (input.empty()) return cv::Mat();
        cv::Mat binary;
        cv::threshold(input, binary, 0.0, 255.0, cv::THRESH_BINARY);
        cv::Mat labels, stats, centroids;
        const int count = cv::connectedComponentsWithStats(binary, labels, stats, centroids, 8, CV_32S);
        if (count <= 2) return binary;

        int bestLabel = 1;
        int bestArea = 0;
        for (int label = 1; label < count; label++) {
            const int area = stats.at<int>(label, cv::CC_STAT_AREA);
            if (area > bestArea) {
                bestArea = area;
                bestLabel = label;
            }
        }
        cv::Mat output = cv::Mat::zeros(binary.size(), CV_8UC1);
        output.setTo(255, labels == bestLabel);
        return output;
    }

    static double Median(std::vector<double> values) {
        if (values.empty()) return 0.0;
        std::sort(values.begin(), values.end());
        const size_t middle = values.size() / 2;
        return values.size() % 2 == 0 ? (values[middle - 1] + values[middle]) * 0.5 : values[middle];
    }

    static void TrimEdgeOutliers(std::vector<double>& primary, std::vector<double>& edge, double maxJump) {
        if (primary.size() != edge.size() || edge.size() <= 2) return;
        size_t start = 0;
        size_t end = edge.size() - 1;
        while (end - start + 1 >= 3) {
            bool changed = false;
            const size_t leftEnd = std::min(end, start + 5);
            if (leftEnd >= start + 1) {
                std::vector<double> reference(edge.begin() + static_cast<std::ptrdiff_t>(start + 1),
                                              edge.begin() + static_cast<std::ptrdiff_t>(leftEnd + 1));
                if (std::abs(edge[start] - Median(reference)) > maxJump) {
                    ++start;
                    changed = true;
                }
            }
            if (end - start + 1 < 3) break;
            const size_t rightStart = end > 5 ? std::max(start, end - 5) : start;
            if (rightStart <= end - 1) {
                std::vector<double> reference(edge.begin() + static_cast<std::ptrdiff_t>(rightStart),
                                              edge.begin() + static_cast<std::ptrdiff_t>(end));
                if (std::abs(edge[end] - Median(reference)) > maxJump) {
                    --end;
                    changed = true;
                }
            }
            if (!changed) break;
        }
        if (start == 0 && end + 1 == edge.size()) return;
        primary = std::vector<double>(primary.begin() + static_cast<std::ptrdiff_t>(start),
                                      primary.begin() + static_cast<std::ptrdiff_t>(end + 1));
        edge = std::vector<double>(edge.begin() + static_cast<std::ptrdiff_t>(start),
                                   edge.begin() + static_cast<std::ptrdiff_t>(end + 1));
    }

    static void MedianDeSpike(std::vector<double>& values, double maxJump) {
        if (values.size() <= 2) return;
        const std::vector<double> original = values;
        for (size_t i = 0; i < values.size(); i++) {
            const size_t low = i > 2 ? i - 2 : 0;
            const size_t high = std::min(values.size() - 1, i + 2);
            std::vector<double> reference;
            for (size_t j = low; j <= high; j++) if (j != i) reference.push_back(original[j]);
            if (!reference.empty() && std::abs(original[i] - Median(reference)) > maxJump) {
                values[i] = Median(reference);
            }
        }
    }

    static std::vector<cv::Point2d> SimplifyPolyline(const std::vector<cv::Point2d>& source) {
        if (source.size() <= 2) return source;
        std::vector<cv::Point2d> output;
        output.reserve(source.size());
        output.push_back(source.front());
        for (size_t i = 1; i + 1 < source.size(); i++) {
            const auto& previous = output.back();
            const auto& current = source[i];
            const auto& next = source[i + 1];
            const double cross = (current.x - previous.x) * (next.y - current.y) -
                                 (current.y - previous.y) * (next.x - current.x);
            if (std::abs(cross) > 1e-6) output.push_back(current);
        }
        output.push_back(source.back());
        return output;
    }

    static bool MaskToPolyline(const cv::Mat& input, const std::array<double, 4>& bbox,
                               const std::string& direction, int leftClip, int rightClip,
                               std::vector<cv::Point2d>& polyline, std::vector<cv::Point2d>& fitPoints,
                               std::array<double, 4>& bboxXywh) {
        const cv::Mat mask = KeepLargestComponent(input);
        if (mask.empty()) return false;
        const bool verticalBoundary = direction == "up" || direction == "down";
        std::vector<double> primary;
        std::vector<double> edge;
        if (verticalBoundary) {
            for (int x = 0; x < mask.cols; x++) {
                int minY = mask.rows;
                int maxY = -1;
                for (int y = 0; y < mask.rows; y++) {
                    if (mask.at<uint8_t>(y, x) == 0) continue;
                    minY = std::min(minY, y);
                    maxY = std::max(maxY, y);
                }
                if (maxY < 0) continue;
                primary.push_back(bbox[0] + x);
                edge.push_back(bbox[1] + (direction == "down" ? maxY : minY));
            }
        } else {
            for (int y = 0; y < mask.rows; y++) {
                int minX = mask.cols;
                int maxX = -1;
                for (int x = 0; x < mask.cols; x++) {
                    if (mask.at<uint8_t>(y, x) == 0) continue;
                    minX = std::min(minX, x);
                    maxX = std::max(maxX, x);
                }
                if (maxX < 0) continue;
                primary.push_back(bbox[1] + y);
                edge.push_back(bbox[0] + (direction == "right" ? maxX : minX));
            }
        }
        if (primary.size() < 2) return false;

        const double maxJump = std::max(3.0, (verticalBoundary ? mask.rows : mask.cols) * 0.18);
        TrimEdgeOutliers(primary, edge, maxJump);
        if (primary.size() < 2) return false;
        MedianDeSpike(edge, maxJump);

        std::vector<cv::Point2d> allPoints;
        allPoints.reserve(primary.size());
        for (size_t i = 0; i < primary.size(); i++) {
            allPoints.emplace_back(verticalBoundary ? primary[i] : edge[i],
                                   verticalBoundary ? edge[i] : primary[i]);
        }
        if (leftClip > 0 || rightClip > 0) {
            const double low = primary.front() + std::max(0, leftClip);
            const double high = primary.back() - std::max(0, rightClip);
            if (low > high) return false;

            std::vector<cv::Point2d> clippedPoints;
            clippedPoints.reserve(allPoints.size());
            for (const auto& point : allPoints) {
                const double value = verticalBoundary ? point.x : point.y;
                if (value >= low && value <= high) clippedPoints.push_back(point);
            }
            allPoints = std::move(clippedPoints);
        }
        if (allPoints.size() < 2) return false;

        fitPoints = allPoints;
        polyline = SimplifyPolyline(allPoints);
        if (polyline.size() < 2) return false;

        double minX = polyline.front().x, minY = polyline.front().y;
        double maxX = minX, maxY = minY;
        for (const auto& point : polyline) {
            minX = std::min(minX, point.x);
            minY = std::min(minY, point.y);
            maxX = std::max(maxX, point.x);
            maxY = std::max(maxY, point.y);
        }
        bboxXywh = {minX, minY, std::max(1.0, maxX - minX + 1.0), std::max(1.0, maxY - minY + 1.0)};
        return true;
    }

    static bool FitPolylineToRBox(const std::vector<cv::Point2d>& points, std::array<double, 5>& rbox) {
        if (points.size() < 2) return false;
        std::vector<cv::Point2f> input;
        input.reserve(points.size());
        for (const auto& point : points) input.emplace_back(static_cast<float>(point.x), static_cast<float>(point.y));
        cv::Vec4f line;
        try {
            cv::fitLine(input, line, cv::DIST_L2, 0.0, 0.01, 0.01);
        } catch (...) {
            return false;
        }
        double vx = line[0];
        double vy = line[1];
        const double norm = std::sqrt(vx * vx + vy * vy);
        if (norm <= 1e-9) return false;
        vx /= norm;
        vy /= norm;
        if (vx < 0.0 || (std::abs(vx) <= 1e-9 && vy < 0.0)) {
            vx = -vx;
            vy = -vy;
        }
        const double x0 = line[2];
        const double y0 = line[3];
        double minProjection = std::numeric_limits<double>::max();
        double maxProjection = std::numeric_limits<double>::lowest();
        for (const auto& point : points) {
            const double projection = (point.x - x0) * vx + (point.y - y0) * vy;
            minProjection = std::min(minProjection, projection);
            maxProjection = std::max(maxProjection, projection);
        }
        const double middle = (minProjection + maxProjection) * 0.5;
        double angle = std::atan2(vy, vx);
        while (angle < -kPi / 2.0) angle += kPi;
        while (angle >= kPi / 2.0) angle -= kPi;
        rbox = {x0 + vx * middle, y0 + vy * middle,
                std::max(1.0, maxProjection - minProjection), 3.0, angle};
        return true;
    }
};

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
        std::unordered_map<const Json*, cv::RotatedRect> rectCache;

        auto NormalizeAngleLe90Rad = [](double aRad) -> double {
            double x = aRad;
            x = std::fmod(x + kPi / 2.0, kPi);
            if (x < 0) x += kPi;
            x -= kPi / 2.0;
            return x;
        };

        for (auto& entryToken : outEntries) {
            if (!entryToken.is_object() || entryToken.value("type", "") != "local") {
                continue;
            }
            Json& entry = entryToken;
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
                continue;
            }
            Json newDets = Json::array();
            auto& newDetArr = newDets.get_ref<Json::array_t&>();
            auto& srcDetArr = entry["sample_results"].get_ref<Json::array_t&>();
            newDetArr.reserve(srcDetArr.size());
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
                const float offsetX = static_cast<float>(bbox.at(0).get<double>());
                const float offsetY = static_cast<float>(bbox.at(1).get<double>());

                cv::RotatedRect rr;
                if (hasPrecomputedRect) {
                    try {
                        const Json& maskRect = d.at("mask_min_area_rect");
                        rr = cv::RotatedRect(
                            cv::Point2f(
                                static_cast<float>(maskRect.at(0).get<double>()),
                                static_cast<float>(maskRect.at(1).get<double>())),
                            cv::Size2f(
                                static_cast<float>(std::abs(maskRect.at(2).get<double>())),
                                static_cast<float>(std::abs(maskRect.at(3).get<double>()))),
                            static_cast<float>(maskRect.at(4).get<double>()));
                    } catch (...) {
                        continue;
                    }
                } else {
                    const Json& maskInfo = d.at("mask_rle");
                    const Json* maskKey = &maskInfo;
                    auto it = rectCache.find(maskKey);
                    if (it != rectCache.end()) {
                        rr = it->second;
                    } else {
                        if (!TryComputeMinAreaRectFromMaskInfo(maskInfo, rr)) continue;
                        rectCache.emplace(maskKey, rr);
                    }
                }
                rr.center += cv::Point2f(offsetX, offsetY);

                float rw = rr.size.width;
                float rh = rr.size.height;
                float angDeg = rr.angle;
                if (rw < rh) {
                    std::swap(rw, rh);
                    angDeg += 90.0f;
                }
                double angRad = NormalizeAngleLe90Rad(static_cast<double>(angDeg) * kPi / 180.0);

                d.erase("mask_rle");
                d.erase("mask");
                d.erase("mask_min_area_rect");
                d.erase("mask_area");
                d["bbox"] = Json::array({ rr.center.x, rr.center.y, rw, rh, angRad });
                d["with_angle"] = true;
                d["angle"] = angRad;
                newDetArr.push_back(std::move(d));
            }
            entry["sample_results"] = std::move(newDets);
        }

        return ModuleIO(images, std::move(outResults), Json::array());
    }
};

/// post_process/rbox_correction, features/rbox_correction
class RBoxCorrectionModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        const int fillVal = ReadInt("fill_value", 0);

        // 先按 index 建立 entry 列表
        std::unordered_map<int, std::vector<Json>> imgIdxToEntries;
        for (const auto& token : results) {
            if (!token.is_object()) continue;
            const Json& e = token;
            if (e.value("type", "") != "local") continue;
            const int idx = e.value("index", -1);
            if (idx >= 0) imgIdxToEntries[idx].push_back(e);
        }

        std::vector<ModuleImage> outImages;
        outImages.reserve(images.size());

        std::unordered_map<int, std::vector<double>> imgA;
        std::unordered_map<int, TransformationState> imgState;

        for (int i = 0; i < static_cast<int>(images.size()); i++) {
            const ModuleImage& wrap = images[static_cast<size_t>(i)];
            if (wrap.ImageObject.empty()) { continue; }

            double refAngleRad = 0.0;
            bool found = false;
            auto it = imgIdxToEntries.find(i);
            if (it != imgIdxToEntries.end()) {
                for (const auto& entry : it->second) {
                    if (!entry.contains("transform") || !entry.at("transform").is_object()) continue;
                    try {
                        const Json& a23 = entry.at("transform").at("affine_2x3");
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

            ModuleImage child(rotated,
                              wrap.OriginalImage.empty() ? baseImg : wrap.OriginalImage,
                              childState,
                              wrap.OriginalIndex);
            child.UniqueId = wrap.UniqueId;
            outImages.push_back(child);
        }

        // 更新结果坐标（只做 bbox 坐标变换；mask 不再保证一致，移除）
        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object()) { outResults.push_back(token); continue; }
            Json entry = token;
            if (entry.value("type", "") != "local") { outResults.push_back(entry); continue; }
            const int idx = entry.value("index", -1);
            if (idx < 0 || !imgA.count(idx) || !imgState.count(idx)) { outResults.push_back(entry); continue; }
            const std::vector<double>& A = imgA[idx];
            entry["transform"] = imgState[idx].ToJson();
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
                    so.erase("mask_rle");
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

/// post_process/bbox_iou_dedup, features/bbox_iou_dedup
class BBoxIoUDedupModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
private:
    struct Candidate {
        int EntryIndex = -1;
        int DetIndex = -1;
        std::array<double, 4> BBox = {0.0, 0.0, 0.0, 0.0};
        double Area = 0.0;
        bool HasScore = false;
        double Score = 0.0;
    };

public:

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        std::string metric = NormalizeMetric(ReadString("metric", "iou"));
        const double threshold = Clamp01(ReadDouble("iou_threshold", 0.5));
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
                ? BuildCrossModelGroupKey(entry, imageGroups, singleImageGroup)
                : BuildStrictGroupKey(idx, originIdx, transformSig);

            for (int detIdx = 0; detIdx < static_cast<int>(dets.size()); detIdx++) {
                const Json& det = dets.at(static_cast<size_t>(detIdx));
                if (!det.is_object()) continue;

                std::array<double, 4> bbox = {0.0, 0.0, 0.0, 0.0};
                if (!TryExtractBboxXyxy(det, bbox)) continue;
                if (crossModel) {
                    bbox = BBoxToGlobalXyxy(bbox, entry.contains("transform") ? &entry.at("transform") : nullptr);
                }

                const double area = BBoxArea(bbox);
                if (area <= 0.0) continue;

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
                grouped[groupKey].push_back(Candidate{entryIdx, detIdx, bbox, area, hasScore, score});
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

            std::vector<std::array<double, 4>> keptBoxes;
            for (const auto& item : items) {
                bool shouldDrop = false;
                for (const auto& kept : keptBoxes) {
                    if (IsOverlapExceeded(item.BBox, kept, threshold, metric)) {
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

                keptBoxes.push_back(item.BBox);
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
            Json newDets = Json::array();
            for (int detIdx = 0; detIdx < static_cast<int>(dets.size()); detIdx++) {
                if (detIdx < static_cast<int>(flags.size()) && flags[static_cast<size_t>(detIdx)]) {
                    newDets.push_back(dets.at(static_cast<size_t>(detIdx)));
                }
            }
            keptCount += static_cast<int>(newDets.size());

            if (newDets.size() == dets.size()) {
                outResults.push_back(token);
                continue;
            }

            Json newEntry = token;
            newEntry["sample_results"] = newDets;
            outResults.push_back(newEntry);
        }

        this->ScalarOutputsByName["kept_count"] = keptCount;
        this->ScalarOutputsByName["removed_count"] = removedCount;
        return ModuleIO(images, outResults, Json::array());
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

    static bool TryExtractBboxXyxy(const Json& det, std::array<double, 4>& bbox) {
        if (!det.is_object() || !det.contains("bbox") || !det.at("bbox").is_array()) return false;
        const Json& arr = det.at("bbox");
        if (arr.size() != 4) return false;

        double x = 0.0, y = 0.0, w = 0.0, h = 0.0;
        if (!TryReadDouble(arr.at(0), x) || !TryReadDouble(arr.at(1), y) ||
            !TryReadDouble(arr.at(2), w) || !TryReadDouble(arr.at(3), h)) {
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

    static std::array<double, 4> BBoxToGlobalXyxy(const std::array<double, 4>& bboxLocal, const Json* transform) {
        if (transform == nullptr || transform->is_null() || IsIdentityTransform(*transform)) return bboxLocal;

        std::array<double, 6> currentToOriginal = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
        if (!TryBuildCurrentToOriginal(*transform, currentToOriginal)) return bboxLocal;

        auto mapPoint = [&currentToOriginal](double x, double y) -> std::pair<double, double> {
            return {
                currentToOriginal[0] * x + currentToOriginal[1] * y + currentToOriginal[2],
                currentToOriginal[3] * x + currentToOriginal[4] * y + currentToOriginal[5]
            };
        };

        const std::array<std::pair<double, double>, 4> points = {
            mapPoint(bboxLocal[0], bboxLocal[1]),
            mapPoint(bboxLocal[2], bboxLocal[1]),
            mapPoint(bboxLocal[2], bboxLocal[3]),
            mapPoint(bboxLocal[0], bboxLocal[3])
        };

        double minX = points[0].first;
        double minY = points[0].second;
        double maxX = points[0].first;
        double maxY = points[0].second;
        for (size_t i = 1; i < points.size(); ++i) {
            minX = std::min(minX, points[i].first);
            minY = std::min(minY, points[i].second);
            maxX = std::max(maxX, points[i].first);
            maxY = std::max(maxY, points[i].second);
        }
        return {minX, minY, maxX, maxY};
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


/// post_process/cross_model_label_merge, features/cross_model_label_merge
class CrossModelLabelMergeModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& baseImages = imageList;
        const Json baseResults = resultList.is_array() ? resultList : Json::array();

        std::vector<std::pair<const std::vector<ModuleImage>*, const Json*>> groups;
        groups.reserve(1 + ExtraInputsIn.size());
        groups.push_back({ &baseImages, &baseResults });
        for (const auto& ch : ExtraInputsIn) {
            groups.push_back({ &ch.ImageList, ch.ResultList.is_array() ? &ch.ResultList : nullptr });
        }

        if (groups.empty()) {
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }

        const std::string fixedText = ReadString("fixed_text", std::string());

        std::vector<std::unordered_map<std::string, Json>> groupMaps;
        groupMaps.reserve(groups.size());
        for (const auto& g : groups) {
            groupMaps.push_back(BuildUidToResultMap(g.first, g.second));
        }

        Json outResults = Json::array();
        for (const auto& token : baseResults) {
            if (!token.is_object() || token.value("type", "") != "local") {
                outResults.push_back(token);
                continue;
            }

            Json entry = token;
            const std::string baseLabel = ExtractFirstCategoryName(entry);
            if (baseLabel.empty()) {
                outResults.push_back(entry);
                continue;
            }

            std::string entryUid;
            if (entry.contains("index") && entry.at("index").is_number()) {
                try {
                    int idx = entry.at("index").get<int>();
                    if (idx >= 0 && idx < static_cast<int>(baseImages.size())) {
                        entryUid = baseImages[static_cast<size_t>(idx)].UniqueId;
                    }
                } catch (...) {}
            }

            if (entryUid.empty()) {
                outResults.push_back(entry);
                continue;
            }

            std::vector<std::string> suffixes;
            for (size_t i = 1; i < groupMaps.size(); ++i) {
                auto it = groupMaps[i].find(entryUid);
                if (it == groupMaps[i].end()) continue;
                const std::string suffix = ExtractFirstCategoryName(it->second);
                if (!suffix.empty()) suffixes.push_back(suffix);
            }

            if (suffixes.empty()) {
                outResults.push_back(entry);
                continue;
            }

            const std::string mergedLabel = MergeCategoryNames(baseLabel, suffixes, fixedText);

            bool changed = false;
            Json entryCopy = entry;

            if (entry.contains("category_name") && entry.at("category_name").is_string()) {
                entryCopy["category_name"] = mergedLabel;
                changed = true;
            }

            if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
                bool sampleChanged = false;
                Json newSampleResults = Json::array();
                for (const auto& detToken : entry.at("sample_results")) {
                    if (!detToken.is_object()) {
                        newSampleResults.push_back(detToken);
                        continue;
                    }
                    Json det = detToken;
                    if (det.contains("category_name") && det.at("category_name").is_string()) {
                        det["category_name"] = mergedLabel;
                        newSampleResults.push_back(std::move(det));
                        sampleChanged = true;
                    } else {
                        newSampleResults.push_back(detToken);
                    }
                }
                if (sampleChanged) {
                    entryCopy["sample_results"] = std::move(newSampleResults);
                    changed = true;
                }
            }

            outResults.push_back(changed ? entryCopy : entry);
        }

        return ModuleIO(baseImages, outResults, Json::array());
    }

private:
    static std::string NormalizeCategoryName(const Json& token) {
        if (!token.is_string()) return std::string();
        std::string s = token.get<std::string>();
        bool hasNonSpace = false;
        for (char c : s) {
            if (!std::isspace(static_cast<unsigned char>(c))) {
                hasNonSpace = true;
                break;
            }
        }
        return hasNonSpace ? s : std::string();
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
            if (!detToken.is_object()) continue;
            const Json& det = detToken;
            if (!det.contains("category_name")) continue;
            const std::string detName = NormalizeCategoryName(det.at("category_name"));
            if (!detName.empty()) return detName;
        }
        return std::string();
    }

    static std::unordered_map<std::string, Json> BuildUidToResultMap(
        const std::vector<ModuleImage>* images,
        const Json* results
    ) {
        std::unordered_map<std::string, Json> uidToEntry;
        if (images == nullptr || results == nullptr || !results->is_array()) {
            return uidToEntry;
        }

        std::unordered_map<int, std::string> indexToUid;
        std::unordered_map<int, std::string> originToUid;
        for (int i = 0; i < static_cast<int>(images->size()); ++i) {
            const std::string& uid = (*images)[static_cast<size_t>(i)].UniqueId;
            if (!uid.empty()) {
                indexToUid[i] = uid;
                originToUid[(*images)[static_cast<size_t>(i)].OriginalIndex] = uid;
            }
        }

        for (const auto& token : *results) {
            if (!token.is_object()) continue;
            const Json& entry = token;
            if (entry.value("type", "") != "local") continue;

            std::string matchedUid;
            if (entry.contains("index") && entry.at("index").is_number()) {
                try {
                    int idx = entry.at("index").get<int>();
                    auto it = indexToUid.find(idx);
                    if (it != indexToUid.end()) matchedUid = it->second;
                } catch (...) {}
            }

            if (matchedUid.empty() && entry.contains("origin_index") && entry.at("origin_index").is_number()) {
                try {
                    int oidx = entry.at("origin_index").get<int>();
                    auto it = originToUid.find(oidx);
                    if (it != originToUid.end()) matchedUid = it->second;
                } catch (...) {}
            }

            if (!matchedUid.empty() && uidToEntry.find(matchedUid) == uidToEntry.end()) {
                uidToEntry[matchedUid] = entry;
            }
        }

        return uidToEntry;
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

/// post_process/region_category_check
class RegionCategoryCheckModule final : public BaseModule {
public:
    RegionCategoryCheckModule(int nodeId,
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
        Json results = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json results = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

private:
    struct Rule final {
        double X = 0.0;
        double Y = 0.0;
        double Width = 0.0;
        double Height = 0.0;
        std::string Category;
        int Expect = 0;
    };

    std::vector<Rule> _rules;
    std::string _matchMode = "center_in_region";
    double _iouThreshold = 0.3;
    bool _generateVirtual = true;
    bool _markOutside = true;

    void RefreshCachedProperties() {
        _rules = ParseRules();
        _matchMode = ReadString("match_mode", "center_in_region");
        _iouThreshold = ReadDouble("iou_threshold", 0.3);
        _generateVirtual = ReadBool("generate_virtual_box", true);
        _markOutside = ReadBool("mark_outside_as_excess", true);
    }

    static double ParseNumber(const Json& value, double defaultValue) {
        try {
            if (value.is_number()) return value.get<double>();
            if (value.is_string()) return std::stod(value.get<std::string>());
        } catch (...) {}
        return defaultValue;
    }

    static int ParseExpect(const Json& value) {
        const double number = ParseNumber(value, 0.0);
        if (!std::isfinite(number)) return 0;
        if (number >= static_cast<double>(std::numeric_limits<int>::max())) {
            return std::numeric_limits<int>::max();
        }
        if (number <= static_cast<double>(std::numeric_limits<int>::min())) {
            return std::numeric_limits<int>::min();
        }
        return static_cast<int>(number);
    }

    std::vector<Rule> ParseRules() const {
        Json raw = Json::array();
        try {
            if (Properties.is_object() && Properties.contains("rules")) raw = Properties.at("rules");
            if (raw.is_string()) raw = Json::parse(raw.get<std::string>());
        } catch (...) {
            return {};
        }

        if (raw.is_object()) raw = Json::array({ raw });
        if (!raw.is_array()) return {};

        std::vector<Rule> rules;
        for (const auto& item : raw) {
            if (!item.is_object()) continue;
            Rule rule;
            if (item.contains("x")) rule.X = ParseNumber(item.at("x"), 0.0);
            if (item.contains("y")) rule.Y = ParseNumber(item.at("y"), 0.0);
            if (item.contains("w")) rule.Width = ParseNumber(item.at("w"), 0.0);
            if (item.contains("h")) rule.Height = ParseNumber(item.at("h"), 0.0);
            if (item.contains("category") && !item.at("category").is_null()) {
                rule.Category = item.at("category").is_string()
                    ? item.at("category").get<std::string>()
                    : item.at("category").dump();
            }
            if (item.contains("expect")) rule.Expect = ParseExpect(item.at("expect"));
            rules.push_back(std::move(rule));
        }
        return rules;
    }

    static bool IsInRegion(
        const Json& detection,
        const Rule& rule,
        const std::string& mode,
        double iouThreshold
    ) {
        if (!detection.is_object() || !detection.contains("bbox")) return false;
        const Json& bbox = detection.at("bbox");
        if (!bbox.is_array() || bbox.size() != 4) return false;

        const double x = ParseNumber(bbox.at(0), std::numeric_limits<double>::quiet_NaN());
        const double y = ParseNumber(bbox.at(1), std::numeric_limits<double>::quiet_NaN());
        const double width = ParseNumber(bbox.at(2), std::numeric_limits<double>::quiet_NaN());
        const double height = ParseNumber(bbox.at(3), std::numeric_limits<double>::quiet_NaN());
        if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(width) || !std::isfinite(height)) {
            return false;
        }

        const double x2 = x + width;
        const double y2 = y + height;
        const double regionX2 = rule.X + rule.Width;
        const double regionY2 = rule.Y + rule.Height;

        if (mode == "center_in_region") {
            const double centerX = x + width / 2.0;
            const double centerY = y + height / 2.0;
            return rule.X <= centerX && centerX <= regionX2 &&
                rule.Y <= centerY && centerY <= regionY2;
        }

        if (mode == "iou") {
            const double intersectionWidth = std::max(0.0, std::min(x2, regionX2) - std::max(x, rule.X));
            const double intersectionHeight = std::max(0.0, std::min(y2, regionY2) - std::max(y, rule.Y));
            const double intersectionArea = intersectionWidth * intersectionHeight;
            const double boxArea = std::max(1e-8, width * height);
            return intersectionArea / boxArea >= iouThreshold;
        }

        return !(x2 <= rule.X || x >= regionX2 || y2 <= rule.Y || y >= regionY2);
    }

    static std::string ReadCategoryName(const Json& detection) {
        try {
            if (!detection.is_object() || !detection.contains("category_name")) return std::string();
            const Json& value = detection.at("category_name");
            if (value.is_string()) return value.get<std::string>();
            if (!value.is_null()) return value.dump();
        } catch (...) {}
        return std::string();
    }

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        const std::vector<Rule>& rules = _rules;
        const std::string& matchMode = _matchMode;
        const double iouThreshold = _iouThreshold;
        const bool generateVirtual = _generateVirtual;
        const bool markOutside = _markOutside;
        bool allOk = true;
        std::vector<std::string> allReasons;

        for (auto& entry : results) {
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;

            Json detections = entry.contains("sample_results") && entry.at("sample_results").is_array()
                ? entry.at("sample_results")
                : Json::array();
            const size_t sourceCount = detections.size();
            std::vector<std::string> violations;

            for (const auto& rule : rules) {
                std::vector<size_t> inRegion;
                std::vector<size_t> outside;

                for (size_t detectionIndex = 0; detectionIndex < sourceCount; detectionIndex++) {
                    const Json& detection = detections.at(detectionIndex);
                    if (!detection.is_object() || ReadCategoryName(detection) != rule.Category) continue;
                    if (IsInRegion(detection, rule, matchMode, iouThreshold)) {
                        inRegion.push_back(detectionIndex);
                    } else {
                        outside.push_back(detectionIndex);
                    }
                }

                if (static_cast<int>(inRegion.size()) < rule.Expect) {
                    const int shortCount = rule.Expect - static_cast<int>(inRegion.size());
                    for (int i = 0; i < shortCount; i++) {
                        const std::string reason = rule.Category + " 缺失";
                        if (generateVirtual) {
                            Json virtualDetection = Json::object();
                            virtualDetection["category_name"] = rule.Category;
                            virtualDetection["score"] = 0;
                            virtualDetection["bbox"] = Json::array({ rule.X, rule.Y, rule.Width, rule.Height });
                            virtualDetection["reason"] = reason;
                            virtualDetection["is_virtual"] = true;
                            detections.push_back(std::move(virtualDetection));
                        }
                        violations.push_back(reason);
                    }
                }

                if (static_cast<int>(inRegion.size()) > rule.Expect) {
                    const std::string reason = rule.Category + " 区域内超量";
                    const size_t firstExcess = rule.Expect > 0 ? static_cast<size_t>(rule.Expect) : 0;
                    for (size_t i = firstExcess; i < inRegion.size(); i++) {
                        Json& detection = detections.at(inRegion[i]);
                        detection["reason"] = reason;
                        detection["is_virtual"] = false;
                    }
                    violations.push_back(reason);
                }

                if (markOutside && !outside.empty()) {
                    const std::string reason = rule.Category + " 区域外检出";
                    for (size_t detectionIndex : outside) {
                        Json& detection = detections.at(detectionIndex);
                        detection["reason"] = reason;
                        detection["is_virtual"] = false;
                    }
                    violations.push_back(reason);
                }
            }

            const bool moduleOk = violations.empty();
            bool entryOk = moduleOk;
            if (entry.contains("ok") && entry.at("ok").is_boolean()) {
                const bool existingOk = entry.at("ok").get<bool>();
                entryOk = moduleOk ? existingOk : false;
            }

            Json entryReasons = Json::array();
            if (entry.contains("reason") && entry.at("reason").is_array()) {
                entryReasons = entry.at("reason");
            }
            for (const auto& reason : violations) entryReasons.push_back(reason);

            entry["ok"] = entryOk;
            entry["reason"] = entryReasons.empty() ? Json(nullptr) : std::move(entryReasons);
            entry["sample_results"] = std::move(detections);

            if (!entryOk) {
                allOk = false;
                const Json& reasons = entry.at("reason");
                if (reasons.is_array()) {
                    for (const auto& reason : reasons) {
                        if (reason.is_null()) continue;
                        allReasons.push_back(reason.is_string() ? reason.get<std::string>() : reason.dump());
                    }
                }
            }
        }

        ScalarOutputsByName["ok"] = allOk;
        std::string reasonText;
        for (size_t i = 0; i < allReasons.size(); i++) {
            if (i > 0) reasonText += "; ";
            reasonText += allReasons[i];
        }
        ScalarOutputsByName["reason"] = reasonText;

        return ModuleIO(imageList, results, Json::array());
    }
};

/// post_process/category_count_check
class CategoryCountCheckModule final : public BaseModule {
public:
    CategoryCountCheckModule(int nodeId,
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
        Json results = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json results = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

private:
    struct Rule final {
        std::string Category;
        std::string Operator;
        int Expect = 0;
    };

    std::vector<Rule> _rules;

    void RefreshCachedProperties() {
        _rules = ParseRules();
    }

    static int ParseExpect(const Json& value) {
        try {
            double number = 0.0;
            if (value.is_number()) number = value.get<double>();
            else if (value.is_string()) number = std::stod(value.get<std::string>());
            else return 1;
            if (!std::isfinite(number)) return 1;
            if (number <= 0.0) return 0;
            if (number >= static_cast<double>(std::numeric_limits<int>::max())) {
                return std::numeric_limits<int>::max();
            }
            return static_cast<int>(number);
        } catch (...) {
            return 1;
        }
    }

    std::vector<Rule> ParseRules() const {
        Json raw = Json::array();
        try {
            if (Properties.is_object() && Properties.contains("rules")) raw = Properties.at("rules");
            if (raw.is_string()) raw = Json::parse(raw.get<std::string>());
        } catch (...) {
            return {};
        }
        if (!raw.is_array()) return {};

        std::vector<Rule> rules;
        for (const auto& item : raw) {
            if (!item.is_object()) continue;
            Rule rule;
            try {
                if (item.contains("category")) {
                    const Json& value = item.at("category");
                    rule.Category = value.is_string() ? value.get<std::string>() : value.dump();
                }
            } catch (...) {}
            try {
                if (item.contains("operator")) {
                    const Json& value = item.at("operator");
                    rule.Operator = value.is_string() ? value.get<std::string>() : value.dump();
                }
            } catch (...) {}
            if (rule.Operator != "gt" && rule.Operator != "lt" && rule.Operator != "equal") {
                rule.Operator = "equal";
            }
            rule.Expect = item.contains("expect") ? ParseExpect(item.at("expect")) : 0;
            rules.push_back(std::move(rule));
        }
        return rules;
    }

    static int CountMatching(const Json& detections, const std::string& category) {
        if (!detections.is_array()) return 0;
        int count = 0;
        for (const auto& detection : detections) {
            if (!detection.is_object()) continue;
            if (category.empty() || detection.value("category_name", std::string()) == category) {
                if (count < std::numeric_limits<int>::max()) count++;
            }
        }
        return count;
    }

    static bool Evaluate(int count, const Rule& rule) {
        if (rule.Operator == "gt") return count > rule.Expect;
        if (rule.Operator == "lt") return count < rule.Expect;
        return count == rule.Expect;
    }

    static std::string FormatReason(const Rule& rule, int actual) {
        const std::string category = rule.Category.empty() ? "全部类别" : rule.Category;
        const char* op = rule.Operator == "gt" ? ">" : (rule.Operator == "lt" ? "<" : "=");
        return "类别" + category + "期望" + op + std::to_string(rule.Expect) + ",实际" + std::to_string(actual);
    }

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        const std::vector<Rule>& rules = _rules;
        bool allOk = true;
        std::vector<std::string> allReasons;
        std::unordered_map<int, std::vector<size_t>> groups;

        for (size_t i = 0; i < results.size(); ++i) {
            const Json& entry = results.at(i);
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
            int key = -1;
            try {
                const int originIndex = entry.value("origin_index", -1);
                const int index = entry.value("index", -1);
                key = originIndex >= 0 ? originIndex : (index >= 0 ? index : -1);
            } catch (...) {}
            groups[key].push_back(i);
        }

        for (const auto& group : groups) {
            Json detections = Json::array();
            for (size_t index : group.second) {
                const Json& entry = results.at(index);
                if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
                for (const auto& detection : entry.at("sample_results")) detections.push_back(detection);
            }

            bool moduleOk = true;
            std::vector<std::string> groupReasons;
            for (const Rule& rule : rules) {
                const int count = CountMatching(detections, rule.Category);
                if (!Evaluate(count, rule)) {
                    moduleOk = false;
                    groupReasons.push_back(FormatReason(rule, count));
                }
            }

            for (size_t index : group.second) {
                Json& entry = results.at(index);
                Json reasons = Json::array();
                if (entry.contains("reason")) {
                    const Json& existingReason = entry.at("reason");
                    if (existingReason.is_array()) reasons = existingReason;
                    else if (!existingReason.is_null()) {
                        reasons.push_back(existingReason.is_string() ? existingReason : Json(existingReason.dump()));
                    }
                }

                const bool hasExistingOk = entry.contains("ok") && !entry.at("ok").is_null();
                bool entryOk = moduleOk;
                if (hasExistingOk && moduleOk) {
                    entryOk = entry.at("ok").is_boolean() ? entry.at("ok").get<bool>() : true;
                }
                if (!moduleOk) {
                    entryOk = false;
                    for (const std::string& reason : groupReasons) {
                        if (std::find(reasons.begin(), reasons.end(), Json(reason)) == reasons.end()) reasons.push_back(reason);
                    }
                }

                entry["ok"] = entryOk;
                entry["reason"] = reasons.empty() ? Json() : reasons;
                if (!entryOk) {
                    allOk = false;
                    for (const auto& reason : reasons) {
                        if (!reason.is_string()) continue;
                        const std::string text = reason.get<std::string>();
                        if (std::find(allReasons.begin(), allReasons.end(), text) == allReasons.end()) allReasons.push_back(text);
                    }
                }
            }
        }

        ScalarOutputsByName["ok"] = allOk;
        std::string reasonText;
        for (size_t i = 0; i < allReasons.size(); ++i) {
            if (i > 0) reasonText += "; ";
            reasonText += allReasons[i];
        }
        ScalarOutputsByName["reason"] = reasonText;
        return ModuleIO(imageList, std::move(results), Json::array());
    }
};

/// post_process/defect_check
class DefectCheckModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        Json results = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json results = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

private:
    static int ReadNonNegativeInt(const Json& entry, const char* field) {
        if (!entry.is_object() || !entry.contains(field)) return -1;
        const Json& token = entry.at(field);
        if (token.is_null() || token.is_boolean()) return -1;
        try {
            const int value = token.get<int>();
            return value >= 0 ? value : -1;
        } catch (...) {
            return -1;
        }
    }

    static int ResolveGroupKey(const Json& entry) {
        const int originIndex = ReadNonNegativeInt(entry, "origin_index");
        if (originIndex >= 0) return originIndex;
        const int index = ReadNonNegativeInt(entry, "index");
        return index >= 0 ? index : -1;
    }

    static void AddUnique(std::vector<std::string>& items, const std::string& value) {
        if (!value.empty() && std::find(items.begin(), items.end(), value) == items.end()) {
            items.push_back(value);
        }
    }

    static int CountDetections(const Json& results, const std::vector<size_t>& indices) {
        int total = 0;
        for (size_t idx : indices) {
            const Json& entry = results.at(idx);
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
            for (const auto& det : entry.at("sample_results")) {
                if (det.is_object() && total < std::numeric_limits<int>::max()) {
                    total++;
                }
            }
        }
        return total;
    }

    static std::vector<std::string> CollectExistingReasons(
        const Json& results,
        const std::vector<size_t>& indices,
        bool& existingFailed) {
        existingFailed = false;
        std::vector<std::string> reasons;
        for (size_t idx : indices) {
            const Json& entry = results.at(idx);
            if (entry.contains("ok") && entry.at("ok").is_boolean() && !entry.at("ok").get<bool>()) {
                existingFailed = true;
            }
            if (!entry.contains("reason") || entry.at("reason").is_null()) continue;
            const Json& rawReason = entry.at("reason");
            if (rawReason.is_array()) {
                for (const auto& item : rawReason) {
                    if (item.is_null()) continue;
                    AddUnique(reasons, item.is_string() ? item.get<std::string>() : item.dump());
                }
            } else {
                AddUnique(reasons, rawReason.is_string() ? rawReason.get<std::string>() : rawReason.dump());
            }
        }
        return reasons;
    }

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        std::unordered_map<int, std::vector<size_t>> groups;
        std::vector<int> groupOrder;

        for (size_t i = 0; i < results.size(); ++i) {
            const Json& entry = results.at(i);
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
            const int key = ResolveGroupKey(entry);
            auto it = groups.find(key);
            if (it == groups.end()) {
                groupOrder.push_back(key);
                groups[key].push_back(i);
            } else {
                it->second.push_back(i);
            }
        }

        for (size_t i = 0; i < imageList.size(); ++i) {
            const ModuleImage& wrap = imageList[i];
            const int originIndex = wrap.OriginalIndex >= 0 ? wrap.OriginalIndex : static_cast<int>(i);
            if (groups.find(originIndex) != groups.end() || groups.find(static_cast<int>(i)) != groups.end()) {
                continue;
            }
            Json emptyEntry = Json::object({
                {"type", "local"},
                {"index", static_cast<int>(i)},
                {"origin_index", originIndex},
                {"transform", wrap.TransformState.ToJson()},
                {"sample_results", Json::array()},
                {"ok", Json()},
                {"reason", Json()}
            });
            const size_t newIndex = results.size();
            results.push_back(std::move(emptyEntry));
            groups[originIndex].push_back(newIndex);
            groupOrder.push_back(originIndex);
        }

        bool allOk = true;
        std::vector<std::string> allReasons;

        for (int key : groupOrder) {
            const std::vector<size_t>& indices = groups.at(key);
            const int detCount = CountDetections(results, indices);
            bool existingFailed = false;
            std::vector<std::string> combinedReasons = CollectExistingReasons(results, indices, existingFailed);

            const bool moduleOk = (detCount == 0);
            const bool groupOk = moduleOk && !existingFailed;
            if (!moduleOk) {
                AddUnique(combinedReasons, "检测到 " + std::to_string(detCount) + " 个缺陷");
            }

            Json reasonJson = Json();
            if (!combinedReasons.empty()) {
                reasonJson = Json::array();
                for (const std::string& item : combinedReasons) {
                    reasonJson.push_back(item);
                }
            }

            for (size_t idx : indices) {
                Json& entry = results.at(idx);
                entry["ok"] = groupOk;
                entry["reason"] = reasonJson;
            }

            if (!groupOk) {
                allOk = false;
            }
            for (const std::string& item : combinedReasons) {
                AddUnique(allReasons, item);
            }
        }

        ScalarOutputsByName["ok"] = allOk;
        std::string reasonText;
        for (size_t i = 0; i < allReasons.size(); ++i) {
            if (i > 0) reasonText += "; ";
            reasonText += allReasons[i];
        }
        ScalarOutputsByName["reason"] = reasonText;
        return ModuleIO(imageList, std::move(results), Json::array());
    }
};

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

/// post_process/pad_post_process
/// 焊盘补全：针对目标分类（默认 电容/电阻），依据主体最小外接矩形长轴自动补全缺失焊盘。
class PadPostProcessModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        const std::unordered_set<std::string> targetSet = ParseTargetCategories();
        const std::string bodyCategory = ReadNonEmptyString("body_category", "noumenon");
        const std::string padCategory = ReadNonEmptyString("pad_category", "pad");
        const double heightRatio = ReadPositiveDouble("height_ratio", 1.1);
        const double widthRatio = ReadPositiveDouble("width_ratio", 0.29);

        const std::string bodyKey = SafeNormalize(bodyCategory);
        const std::string padKey = SafeNormalize(padCategory);

        Json clsResults = Json::array();
        if (!ExtraInputsIn.empty() && ExtraInputsIn[0].ResultList.is_array()) {
            clsResults = ExtraInputsIn[0].ResultList;
        }
        const bool hasClsStream = !clsResults.empty();

        std::map<int, std::string> indexMap;
        std::map<int, std::string> originMap;
        std::map<std::string, std::string> transformMap;
        if (hasClsStream) {
            BuildClsMaps(clsResults, indexMap, originMap, transformMap);
        }

        Json outResults = Json::array();
        for (const auto& token : results) {
            if (!token.is_object() || token.value("type", std::string()) != "local") {
                outResults.push_back(token);
                continue;
            }
            const Json& entry = token;
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array() ||
                entry.at("sample_results").empty()) {
                outResults.push_back(entry);
                continue;
            }

            int imgW = 0;
            int imgH = 0;
            const bool hasImageSize = ResolveImageSize(entry, images, imgW, imgH);
            if (!ShouldProcessEntry(entry, targetSet, hasClsStream, indexMap, originMap, transformMap,
                                    bodyKey, padKey, hasImageSize, imgW, imgH)) {
                outResults.push_back(entry);
                continue;
            }

            bool changed = false;
            Json newDets = ProcessSampleResults(
                entry.at("sample_results"),
                bodyKey,
                padKey,
                padCategory,
                heightRatio,
                widthRatio,
                hasImageSize,
                imgW,
                imgH,
                changed);

            if (!changed) {
                outResults.push_back(entry);
                continue;
            }

            Json entryCopy = entry;
            entryCopy["sample_results"] = std::move(newDets);
            outResults.push_back(std::move(entryCopy));
        }

        return ModuleIO(images, std::move(outResults), Json::array());
    }

private:
    struct PadCandidate {
        Json det;
        cv::RotatedRect rect;
        std::array<cv::Point2d, 4> boxPts{};
        cv::Point2d center{};
        double area = 0.0;
        double score = 0.0;
    };

    struct AttachedPadInfo {
        PadCandidate pad;
        double uMin = 0.0;
        double uMax = 0.0;
        double vMin = 0.0;
        double vMax = 0.0;
    };

    struct BodyInfo {
        Json det;
        cv::Point2d center{};
        double length = 1.0;
        double height = 1.0;
        cv::Point2d uAxis{};
        cv::Point2d vAxis{};
        std::vector<AttachedPadInfo> posPads;
        std::vector<AttachedPadInfo> negPads;
    };

    static std::string TrimCopy(const std::string& raw) {
        size_t start = 0;
        while (start < raw.size() && std::isspace(static_cast<unsigned char>(raw[start]))) start++;
        size_t end = raw.size();
        while (end > start && std::isspace(static_cast<unsigned char>(raw[end - 1]))) end--;
        return raw.substr(start, end - start);
    }

    static std::string SafeNormalize(const std::string& raw) {
        try {
            return category_block::Normalize(raw);
        } catch (...) {
            std::string trimmed = TrimCopy(raw);
            for (char& ch : trimmed) {
                ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
            }
            return trimmed;
        }
    }

    static int SafeInt(const Json& token, int defaultValue) {
        if (token.is_null() || token.is_boolean()) return defaultValue;
        try {
            if (token.is_number_integer()) return token.get<int>();
            if (token.is_number_unsigned()) return static_cast<int>(token.get<unsigned long long>());
            if (token.is_number_float()) return static_cast<int>(token.get<double>());
        } catch (...) {}
        return defaultValue;
    }

    static double SafeScore(const Json& det, double defaultValue) {
        if (!det.is_object() || !det.contains("score")) return defaultValue;
        const Json& token = det.at("score");
        if (token.is_null() || token.is_boolean() || !token.is_number()) return defaultValue;
        try {
            double val = token.get<double>();
            return std::isfinite(val) ? val : defaultValue;
        } catch (...) {
            return defaultValue;
        }
    }

    static bool SafeBool(const Json& obj, const char* key, bool defaultValue) {
        if (!obj.is_object() || !obj.contains(key)) return defaultValue;
        const Json& val = obj.at(key);
        return val.is_boolean() ? val.get<bool>() : defaultValue;
    }

    static std::string SafeString(const Json& obj, const char* key) {
        if (!obj.is_object() || !obj.contains(key)) return std::string();
        const Json& val = obj.at(key);
        return val.is_string() ? TrimCopy(val.get<std::string>()) : std::string();
    }

    static bool SafeDouble(const Json& token, double& outVal) {
        if (token.is_null() || token.is_boolean() || !token.is_number()) return false;
        try {
            double v = token.get<double>();
            if (!std::isfinite(v)) return false;
            outVal = v;
            return true;
        } catch (...) {
            return false;
        }
    }

    static bool HasValidPolygon(const Json& det) {
        if (!det.is_object()) return false;
        std::vector<cv::Point2f> pts;
        if (det.contains("polygon") && TryExtractPolygonPoints(det.at("polygon"), pts)) return true;
        if (det.contains("poly") && TryExtractPolygonPoints(det.at("poly"), pts)) return true;
        return false;
    }

    static Json CanonicalizeJson(const Json& token) {
        if (token.is_object()) {
            Json out = Json::object();
            for (auto it = token.begin(); it != token.end(); ++it) {
                out[it.key()] = CanonicalizeJson(it.value());
            }
            return out;
        }
        if (token.is_array()) {
            Json out = Json::array();
            for (const auto& item : token) {
                out.push_back(CanonicalizeJson(item));
            }
            return out;
        }
        double num = 0.0;
        if (SafeDouble(token, num)) {
            return Json(std::round(num * 1e6) / 1e6);
        }
        return token;
    }

    static std::string SerializeTransform(const Json& obj) {
        if (!obj.is_object() || !obj.contains("transform") || !obj.at("transform").is_object()) {
            return std::string();
        }
        try {
            return CanonicalizeJson(obj.at("transform")).dump();
        } catch (...) {
            return std::string();
        }
    }

    std::unordered_set<std::string> ParseTargetCategories() const {
        std::unordered_set<std::string> out;
        if (!Properties.is_object() || !Properties.contains("target_categories")) {
            out.insert(SafeNormalize("电容"));
            out.insert(SafeNormalize("电阻"));
            return out;
        }
        const Json& raw = Properties.at("target_categories");
        if (raw.is_null()) return out;
        if (raw.is_string()) {
            const std::string key = SafeNormalize(raw.get<std::string>());
            if (!key.empty()) out.insert(key);
            return out;
        }
        if (raw.is_array()) {
            for (const auto& item : raw) {
                if (item.is_null() || item.is_boolean()) continue;
                const std::string key = SafeNormalize(category_block::PythonString(item));
                if (!key.empty()) out.insert(key);
            }
        }
        return out;
    }

    std::string ReadNonEmptyString(const std::string& key, const std::string& defaultValue) const {
        if (Properties.is_object() && Properties.contains(key) && Properties.at(key).is_string()) {
            const std::string trimmed = TrimCopy(Properties.at(key).get<std::string>());
            if (!trimmed.empty()) return trimmed;
        }
        return defaultValue;
    }

    double ReadPositiveDouble(const std::string& key, double defaultValue) const {
        if (!Properties.is_object() || !Properties.contains(key)) return defaultValue;
        const Json& value = Properties.at(key);
        if (value.is_null() || value.is_boolean()) return defaultValue;
        try {
            double num = 0.0;
            if (value.is_number()) num = value.get<double>();
            else if (value.is_string()) num = std::stod(value.get<std::string>());
            else return defaultValue;
            if (!std::isfinite(num) || num <= 0.0) return defaultValue;
            return num;
        } catch (...) {
            return defaultValue;
        }
    }

    static std::string ExtractTop1CategoryName(const Json& entry) {
        if (!entry.is_object()) return std::string();
        if (entry.contains("category_name") && entry.at("category_name").is_string()) {
            const std::string t = TrimCopy(entry.at("category_name").get<std::string>());
            if (!t.empty()) return t;
        }
        if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) {
            return std::string();
        }
        std::string bestName;
        double bestScore = -std::numeric_limits<double>::infinity();
        for (const auto& det : entry.at("sample_results")) {
            if (!det.is_object() || !det.contains("category_name") || !det.at("category_name").is_string()) {
                continue;
            }
            const std::string cname = TrimCopy(det.at("category_name").get<std::string>());
            if (cname.empty()) continue;
            const double sc = SafeScore(det, 0.0);
            if (bestName.empty() || sc > bestScore) {
                bestScore = sc;
                bestName = cname;
            }
        }
        return bestName;
    }

    static void BuildClsMaps(
        const Json& clsResults,
        std::map<int, std::string>& indexMap,
        std::map<int, std::string>& originMap,
        std::map<std::string, std::string>& transformMap
    ) {
        if (!clsResults.is_array()) return;
        for (const auto& entry : clsResults) {
            if (!entry.is_object() || SafeString(entry, "type") != "local") continue;
            const std::string label = ExtractTop1CategoryName(entry);
            if (label.empty()) continue;

            const int idx = entry.contains("index") ? SafeInt(entry.at("index"), -1) : -1;
            if (idx >= 0 && indexMap.find(idx) == indexMap.end()) indexMap[idx] = label;

            const int oidx = entry.contains("origin_index") ? SafeInt(entry.at("origin_index"), -1) : -1;
            if (oidx >= 0 && originMap.find(oidx) == originMap.end()) originMap[oidx] = label;

            const std::string sig = SerializeTransform(entry);
            if (!sig.empty() && transformMap.find(sig) == transformMap.end()) {
                transformMap[sig] = label;
            }
        }
    }

    static std::string ResolveClsLabel(
        const Json& entry,
        const std::map<int, std::string>& indexMap,
        const std::map<int, std::string>& originMap,
        const std::map<std::string, std::string>& transformMap
    ) {
        if (!entry.is_object()) return std::string();
        const std::string sig = SerializeTransform(entry);
        if (!sig.empty()) {
            auto it = transformMap.find(sig);
            if (it != transformMap.end()) return it->second;
        }
        if (entry.contains("index")) {
            const int idx = SafeInt(entry.at("index"), -1);
            auto it = indexMap.find(idx);
            if (idx >= 0 && it != indexMap.end()) return it->second;
        }
        if (entry.contains("origin_index")) {
            const int oidx = SafeInt(entry.at("origin_index"), -1);
            auto it = originMap.find(oidx);
            if (oidx >= 0 && it != originMap.end()) return it->second;
        }
        return std::string();
    }

    static bool ResolveImageSize(const Json& entry, const std::vector<ModuleImage>& images, int& outW, int& outH) {
        outW = 0;
        outH = 0;
        if (images.empty() || !entry.is_object()) return false;

        const ModuleImage* matched = nullptr;
        const int idx = entry.contains("index") ? SafeInt(entry.at("index"), -1) : -1;
        if (idx >= 0 && static_cast<size_t>(idx) < images.size()) {
            matched = &images[static_cast<size_t>(idx)];
        } else {
            const int oidx = entry.contains("origin_index") ? SafeInt(entry.at("origin_index"), -1) : -1;
            if (oidx >= 0) {
                for (const auto& img : images) {
                    if (img.OriginalIndex == oidx) {
                        matched = &img;
                        break;
                    }
                }
                if (matched == nullptr && static_cast<size_t>(oidx) < images.size()) {
                    matched = &images[static_cast<size_t>(oidx)];
                }
            }
        }
        if (matched == nullptr || matched->ImageObject.empty()) return false;
        outW = matched->ImageObject.cols;
        outH = matched->ImageObject.rows;
        return outW > 0 && outH > 0;
    }

    static bool IsClassificationItem(
        const Json& det,
        const std::string& bodyKey,
        const std::string& padKey,
        bool hasImageSize,
        int imgW,
        int imgH
    ) {
        if (!det.is_object() || !det.contains("category_name") || !det.at("category_name").is_string()) {
            return false;
        }
        const std::string key = SafeNormalize(det.at("category_name").get<std::string>());
        if (key.empty() || key == bodyKey || key == padKey) return false;

        if (SafeBool(det, "with_mask", false)) return false;
        if (det.contains("mask_rle") && det.at("mask_rle").is_object()) return false;
        if (det.contains("mask_array") && !det.at("mask_array").is_null()) return false;
        if ((det.contains("polygon") && !det.at("polygon").is_null()) ||
            (det.contains("poly") && !det.at("poly").is_null())) {
            return false;
        }

        if (!det.contains("bbox") || det.at("bbox").is_null() ||
            (det.at("bbox").is_array() && det.at("bbox").empty())) {
            return true;
        }

        const Json& bbox = det.at("bbox");
        if (hasImageSize && bbox.is_array() && bbox.size() >= 4 && !SafeBool(det, "with_angle", false)) {
            double x = 0.0, y = 0.0, w = 0.0, h = 0.0, ang = 0.0;
            if (SafeDouble(bbox.at(0), x) &&
                SafeDouble(bbox.at(1), y) &&
                SafeDouble(bbox.at(2), w) &&
                SafeDouble(bbox.at(3), h) &&
                (bbox.size() < 5 || SafeDouble(bbox.at(4), ang))) {
                const bool fullCenter = std::abs(x - imgW * 0.5) <= 2.0 && std::abs(y - imgH * 0.5) <= 2.0;
                const bool fullOrigin = std::abs(x) <= 2.0 && std::abs(y) <= 2.0;
                if ((fullCenter || fullOrigin) &&
                    std::abs(w - imgW) <= 2.0 &&
                    std::abs(h - imgH) <= 2.0 &&
                    std::abs(ang) <= 1e-3) {
                    return true;
                }
            }
        }
        return false;
    }

    static bool ShouldProcessEntry(
        const Json& entry,
        const std::unordered_set<std::string>& targetSet,
        bool hasClsStream,
        const std::map<int, std::string>& indexMap,
        const std::map<int, std::string>& originMap,
        const std::map<std::string, std::string>& transformMap,
        const std::string& bodyKey,
        const std::string& padKey,
        bool hasImageSize,
        int imgW,
        int imgH
    ) {
        if (targetSet.empty()) return true;
        if (hasClsStream) {
            const std::string label = ResolveClsLabel(entry, indexMap, originMap, transformMap);
            return !label.empty() && targetSet.count(SafeNormalize(label)) > 0;
        }

        const Json& dets = entry.at("sample_results");
        std::string bestClsKey;
        double bestClsScore = -std::numeric_limits<double>::infinity();
        for (const auto& det : dets) {
            if (!det.is_object()) continue;
            if (IsClassificationItem(det, bodyKey, padKey, hasImageSize, imgW, imgH)) {
                const double sc = SafeScore(det, 0.0);
                if (bestClsKey.empty() || sc > bestClsScore) {
                    bestClsScore = sc;
                    bestClsKey = SafeNormalize(det.at("category_name").get<std::string>());
                }
            }
        }
        if (!bestClsKey.empty()) {
            return targetSet.count(bestClsKey) > 0;
        }
        return true;
    }

    static bool TryExtractPolygonPoints(const Json& raw, std::vector<cv::Point2f>& points) {
        if (!raw.is_array() || raw.empty()) return false;
        const Json* targetRing = &raw;
        if (raw.at(0).is_array() && !raw.at(0).empty() && raw.at(0).at(0).is_array()) {
            const Json* bestRing = nullptr;
            for (const auto& ring : raw) {
                if (ring.is_array() && ring.size() >= 3 &&
                    (bestRing == nullptr || ring.size() > bestRing->size())) {
                    bestRing = &ring;
                }
            }
            if (bestRing == nullptr) return false;
            targetRing = bestRing;
        }
        if (targetRing->size() < 3) return false;

        std::vector<cv::Point2f> pts;
        pts.reserve(targetRing->size());
        for (const auto& pt : *targetRing) {
            if (!pt.is_array() || pt.size() < 2) return false;
            try {
                const float x = pt.at(0).get<float>();
                const float y = pt.at(1).get<float>();
                if (!std::isfinite(x) || !std::isfinite(y)) return false;
                pts.emplace_back(x, y);
            } catch (...) {
                return false;
            }
        }
        if (pts.size() < 3) return false;
        points = std::move(pts);
        return true;
    }

    static bool TryExtractMinAreaRect(const Json& det, cv::RotatedRect& rect) {
        if (!det.is_object()) return false;
        const bool hasBbox = det.contains("bbox") && det.at("bbox").is_array();
        const Json* bboxPtr = hasBbox ? &det.at("bbox") : nullptr;

        if (bboxPtr != nullptr && bboxPtr->size() == 4 &&
            !SafeBool(det, "with_angle", false) &&
            det.contains("mask_rle") && det.at("mask_rle").is_object()) {
            double bx = 0.0, by = 0.0, bwRaw = 0.0, bhRaw = 0.0;
            if (SafeDouble(bboxPtr->at(0), bx) &&
                SafeDouble(bboxPtr->at(1), by) &&
                SafeDouble(bboxPtr->at(2), bwRaw) &&
                SafeDouble(bboxPtr->at(3), bhRaw) &&
                bwRaw > 0.0 && bhRaw > 0.0) {
                try {
                    cv::Mat decoded = MaskInfoToMat(det.at("mask_rle"));
                    if (!decoded.empty()) {
                        cv::Mat bin;
                        cv::threshold(decoded, bin, 127.0, 255.0, cv::THRESH_BINARY);
                        std::vector<std::vector<cv::Point>> contours;
                        cv::findContours(bin, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_NONE);
                        if (!contours.empty()) {
                            size_t bestIdx = 0;
                            double bestArea = cv::contourArea(contours[0]);
                            for (size_t i = 1; i < contours.size(); i++) {
                                const double area = cv::contourArea(contours[i]);
                                if (area > bestArea) {
                                    bestArea = area;
                                    bestIdx = i;
                                }
                            }
                            if (!contours[bestIdx].empty()) {
                                const int mw = std::max(1, decoded.cols);
                                const int mh = std::max(1, decoded.rows);
                                const double fx1 = std::floor(bx);
                                const double fy1 = std::floor(by);
                                const double cx2 = std::ceil(bx + bwRaw);
                                const double cy2 = std::ceil(by + bhRaw);
                                double ox = bx, oy = by, sx = bwRaw / mw, sy = bhRaw / mh;
                                if (mw == std::max(1, static_cast<int>(cx2 - fx1)) &&
                                    mh == std::max(1, static_cast<int>(cy2 - fy1))) {
                                    ox = fx1;
                                    oy = fy1;
                                    sx = 1.0;
                                    sy = 1.0;
                                }

                                std::vector<cv::Point2f> pts;
                                pts.reserve(contours[bestIdx].size());
                                for (const auto& p : contours[bestIdx]) {
                                    pts.emplace_back(
                                        static_cast<float>(ox + (p.x + 0.5) * sx),
                                        static_cast<float>(oy + (p.y + 0.5) * sy));
                                }
                                cv::RotatedRect rr = cv::minAreaRect(pts);
                                const double rad = static_cast<double>(rr.angle) * kPi / 180.0;
                                const double stepW = std::hypot(sx * std::cos(rad), sy * std::sin(rad));
                                const double stepH = std::hypot(sx * std::sin(rad), sy * std::cos(rad));
                                const float rwAdj = static_cast<float>(rr.size.width + stepW);
                                const float rhAdj = static_cast<float>(rr.size.height + stepH);
                                if (rwAdj > 0.0f && rhAdj > 0.0f) {
                                    rect = cv::RotatedRect(rr.center, cv::Size2f(rwAdj, rhAdj), rr.angle);
                                    return true;
                                }
                            }
                        }
                    }
                } catch (...) {}
            }
        }

        std::vector<cv::Point2f> polyPts;
        if ((det.contains("polygon") && TryExtractPolygonPoints(det.at("polygon"), polyPts)) ||
            (det.contains("poly") && TryExtractPolygonPoints(det.at("poly"), polyPts))) {
            cv::RotatedRect rr = cv::minAreaRect(polyPts);
            if (rr.size.width > 0.0f && rr.size.height > 0.0f) {
                rect = rr;
                return true;
            }
        }

        if (bboxPtr != nullptr && bboxPtr->size() >= 5) {
            double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, angRad = 0.0;
            if (SafeDouble(bboxPtr->at(0), cx) &&
                SafeDouble(bboxPtr->at(1), cy) &&
                SafeDouble(bboxPtr->at(2), w) &&
                SafeDouble(bboxPtr->at(3), h) &&
                SafeDouble(bboxPtr->at(4), angRad) &&
                w > 0.0 && h > 0.0) {
                rect = cv::RotatedRect(
                    cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)),
                    cv::Size2f(static_cast<float>(w), static_cast<float>(h)),
                    static_cast<float>(angRad * 180.0 / kPi));
                return true;
            }
        }

        if (bboxPtr != nullptr && bboxPtr->size() == 4 && SafeBool(det, "with_angle", false)) {
            double cx = 0.0, cy = 0.0, w = 0.0, h = 0.0, angRad = 0.0;
            if (SafeDouble(bboxPtr->at(0), cx) &&
                SafeDouble(bboxPtr->at(1), cy) &&
                SafeDouble(bboxPtr->at(2), w) &&
                SafeDouble(bboxPtr->at(3), h) &&
                det.contains("angle") && SafeDouble(det.at("angle"), angRad) &&
                w > 0.0 && h > 0.0 && angRad > -99.0) {
                rect = cv::RotatedRect(
                    cv::Point2f(static_cast<float>(cx), static_cast<float>(cy)),
                    cv::Size2f(static_cast<float>(w), static_cast<float>(h)),
                    static_cast<float>(angRad * 180.0 / kPi));
                return true;
            }
        }

        if (bboxPtr != nullptr && bboxPtr->size() == 4) {
            double bx = 0.0, by = 0.0, bw = 0.0, bh = 0.0;
            if (SafeDouble(bboxPtr->at(0), bx) &&
                SafeDouble(bboxPtr->at(1), by) &&
                SafeDouble(bboxPtr->at(2), bw) &&
                SafeDouble(bboxPtr->at(3), bh) &&
                bw > 0.0 && bh > 0.0) {
                rect = cv::RotatedRect(
                    cv::Point2f(static_cast<float>(bx + bw * 0.5), static_cast<float>(by + bh * 0.5)),
                    cv::Size2f(static_cast<float>(bw), static_cast<float>(bh)),
                    0.0f);
                return true;
            }
        }

        return false;
    }

    static void CanonicalAxes(
        const cv::RotatedRect& rect,
        cv::Point2d& center,
        double& length,
        double& height,
        cv::Point2d& uAxis,
        cv::Point2d& vAxis
    ) {
        const double ang = static_cast<double>(rect.angle) * kPi / 180.0;
        const cv::Point2d axW(std::cos(ang), std::sin(ang));
        const cv::Point2d axH(-std::sin(ang), std::cos(ang));

        const double w = rect.size.width;
        const double h = rect.size.height;
        if (w >= h) {
            length = w;
            height = h;
            uAxis = axW;
            vAxis = axH;
        } else {
            length = h;
            height = w;
            uAxis = axH;
            vAxis = cv::Point2d(-axW.x, -axW.y);
        }

        if (uAxis.x < -1e-6 || (std::abs(uAxis.x) <= 1e-6 && uAxis.y < 0.0)) {
            uAxis = cv::Point2d(-uAxis.x, -uAxis.y);
            vAxis = cv::Point2d(-vAxis.x, -vAxis.y);
        }

        center = cv::Point2d(rect.center.x, rect.center.y);
        length = std::max(1e-3, length);
        height = std::max(1e-3, height);
    }

    static double Dot(const cv::Point2d& a, const cv::Point2d& b) {
        return a.x * b.x + a.y * b.y;
    }

    static bool HasValidMask(const Json& det) {
        return det.is_object() && det.contains("mask_rle") && det.at("mask_rle").is_object() &&
               det.at("mask_rle").contains("runs") && det.at("mask_rle").at("runs").is_array();
    }

    static bool IsRotatedBoxDet(const Json& det) {
        if (!det.is_object()) return false;
        if (det.contains("bbox") && det.at("bbox").is_array() && det.at("bbox").size() >= 5) return true;
        double ang = -100.0;
        return SafeBool(det, "with_angle", false) && det.contains("angle") && SafeDouble(det.at("angle"), ang) && ang > -99.0;
    }

    static double NormalizeAngleLe90Rad(double angRad) {
        double x = std::fmod(angRad + kPi * 0.5, kPi);
        if (x < 0.0) x += kPi;
        return x - kPi * 0.5;
    }

    static std::array<cv::Point2d, 4> MakeQuadFromUv(
        const cv::Point2d& center,
        const cv::Point2d& uAxis,
        const cv::Point2d& vAxis,
        double u0,
        double u1,
        double v0,
        double v1
    ) {
        return {
            cv::Point2d(center.x + u0 * uAxis.x + v0 * vAxis.x, center.y + u0 * uAxis.y + v0 * vAxis.y),
            cv::Point2d(center.x + u1 * uAxis.x + v0 * vAxis.x, center.y + u1 * uAxis.y + v0 * vAxis.y),
            cv::Point2d(center.x + u1 * uAxis.x + v1 * vAxis.x, center.y + u1 * uAxis.y + v1 * vAxis.y),
            cv::Point2d(center.x + u0 * uAxis.x + v1 * vAxis.x, center.y + u0 * uAxis.y + v1 * vAxis.y)
        };
    }

    static bool BuildPadDetection(
        const std::array<cv::Point2d, 4>& quad,
        const cv::Point2d& uAxis,
        double uLen,
        double vLen,
        const std::string& padCategory,
        int padCategoryId,
        double padScore,
        bool useMask,
        bool useRbox,
        bool usePolygon,
        bool hasImageSize,
        int imgW,
        int imgH,
        const cv::Point2d& nc,
        const cv::Point2d& vAxis,
        double u0,
        double u1,
        double v0,
        double v1,
        Json& outDet,
        bool hasRboxOverride = false,
        const cv::Point2d& rboxCenter = cv::Point2d(),
        double rboxAngleRad = 0.0
    ) {
        double minX = quad[0].x, maxX = quad[0].x;
        double minY = quad[0].y, maxY = quad[0].y;
        for (int i = 1; i < 4; i++) {
            minX = std::min(minX, quad[i].x);
            maxX = std::max(maxX, quad[i].x);
            minY = std::min(minY, quad[i].y);
            maxY = std::max(maxY, quad[i].y);
        }

        int x1 = static_cast<int>(std::floor(minX));
        int y1 = static_cast<int>(std::floor(minY));
        int x2 = static_cast<int>(std::ceil(maxX));
        int y2 = static_cast<int>(std::ceil(maxY));

        if (hasImageSize) {
            x1 = std::max(0, x1);
            y1 = std::max(0, y1);
            x2 = std::min(imgW, x2);
            y2 = std::min(imgH, y2);
        }

        if (x2 <= x1 || y2 <= y1) return false;

        if (useMask) {
            const int bw = x2 - x1;
            const int bh = y2 - y1;
            const double uLo = std::min(u0, u1);
            const double uHi = std::max(u0, u1);
            const double vLo = std::min(v0, v1);
            const double vHi = std::max(v0, v1);
            cv::Mat mask = cv::Mat::zeros(bh, bw, CV_8UC1);
            int minRx = bw, maxRx = -1, minRy = bh, maxRy = -1;
            for (int py = 0; py < bh; py++) {
                const double dy = y1 + py + 0.5 - nc.y;
                uchar* rowPtr = mask.ptr<uchar>(py);
                for (int px = 0; px < bw; px++) {
                    const double dx = x1 + px + 0.5 - nc.x;
                    const double u = dx * uAxis.x + dy * uAxis.y;
                    const double v = dx * vAxis.x + dy * vAxis.y;
                    if (u >= uLo - 1e-9 && u <= uHi + 1e-9 && v >= vLo - 1e-9 && v <= vHi + 1e-9) {
                        rowPtr[px] = 255;
                        if (px < minRx) minRx = px;
                        if (px > maxRx) maxRx = px;
                        if (py < minRy) minRy = py;
                        if (py > maxRy) maxRy = py;
                    }
                }
            }
            if (maxRx < minRx || maxRy < minRy) return false;
            const int tightW = maxRx - minRx + 1;
            const int tightH = maxRy - minRy + 1;
            cv::Mat tightMask = mask(cv::Rect(minRx, minRy, tightW, tightH)).clone();
            const int area = cv::countNonZero(tightMask);
            if (area <= 0) return false;

            const int outX1 = x1 + minRx;
            const int outY1 = y1 + minRy;
            outDet = Json::object({
                {"category_id", padCategoryId},
                {"category_name", padCategory},
                {"score", padScore},
                {"area", area},
                {"bbox", Json::array({static_cast<double>(outX1), static_cast<double>(outY1),
                                      static_cast<double>(tightW), static_cast<double>(tightH)})},
                {"with_bbox", true},
                {"with_angle", false},
                {"angle", -100.0},
                {"with_mask", true},
                {"mask_rle", MatToMaskInfo(tightMask)}
            });
            return true;
        }

        if (useRbox) {
            double cx = 0.0, cy = 0.0;
            if (hasRboxOverride) {
                cx = rboxCenter.x;
                cy = rboxCenter.y;
            } else {
                for (int i = 0; i < 4; i++) {
                    cx += quad[i].x;
                    cy += quad[i].y;
                }
                cx *= 0.25;
                cy *= 0.25;
            }
            if (hasImageSize) {
                cx = std::min(std::max(cx, 0.0), static_cast<double>(imgW));
                cy = std::min(std::max(cy, 0.0), static_cast<double>(imgH));
            }
            double rw = std::max(1.0, uLen);
            double rh = std::max(1.0, vLen);
            double rawAng = hasRboxOverride ? rboxAngleRad : std::atan2(uAxis.y, uAxis.x);
            if (rw < rh) {
                std::swap(rw, rh);
                rawAng += kPi * 0.5;
            }
            const double angRad = NormalizeAngleLe90Rad(rawAng);
            outDet = Json::object({
                {"category_id", padCategoryId},
                {"category_name", padCategory},
                {"score", padScore},
                {"area", rw * rh},
                {"bbox", Json::array({cx, cy, rw, rh, angRad})},
                {"with_bbox", true},
                {"with_angle", true},
                {"angle", angRad},
                {"with_mask", false}
            });
            return true;
        }

        if (usePolygon) {
            std::vector<cv::Point2f> contour(4);
            Json polyArr = Json::array();
            for (int i = 0; i < 4; i++) {
                double px = quad[static_cast<size_t>(i)].x;
                double py = quad[static_cast<size_t>(i)].y;
                if (hasImageSize) {
                    px = std::min(std::max(px, 0.0), static_cast<double>(imgW));
                    py = std::min(std::max(py, 0.0), static_cast<double>(imgH));
                }
                contour[static_cast<size_t>(i)] = cv::Point2f(static_cast<float>(px), static_cast<float>(py));
                polyArr.push_back(Json::array({px, py}));
            }
            const double polyArea = cv::contourArea(contour);
            const double boxW = static_cast<double>(x2 - x1);
            const double boxH = static_cast<double>(y2 - y1);
            outDet = Json::object({
                {"category_id", padCategoryId},
                {"category_name", padCategory},
                {"score", padScore},
                {"area", polyArea > 0.0 ? polyArea : boxW * boxH},
                {"bbox", Json::array({static_cast<double>(x1), static_cast<double>(y1), boxW, boxH})},
                {"with_bbox", true},
                {"with_angle", false},
                {"angle", -100.0},
                {"with_mask", false},
                {"polygon", std::move(polyArr)}
            });
            return true;
        }

        const double boxW = static_cast<double>(x2 - x1);
        const double boxH = static_cast<double>(y2 - y1);
        outDet = Json::object({
            {"category_id", padCategoryId},
            {"category_name", padCategory},
            {"score", padScore},
            {"area", boxW * boxH},
            {"bbox", Json::array({static_cast<double>(x1), static_cast<double>(y1), boxW, boxH})},
            {"with_bbox", true},
            {"with_angle", false},
            {"angle", -100.0},
            {"with_mask", false}
        });
        return true;
    }

    static Json ProcessSampleResults(
        const Json& dets,
        const std::string& bodyKey,
        const std::string& padKey,
        const std::string& padCategory,
        double heightRatio,
        double widthRatio,
        bool hasImageSize,
        int imgW,
        int imgH,
        bool& changed
    ) {
        changed = false;
        std::vector<BodyInfo> bodies;
        std::vector<PadCandidate> pads;

        for (const auto& det : dets) {
            if (!det.is_object() || !det.contains("category_name") || !det.at("category_name").is_string()) {
                continue;
            }
            const std::string key = SafeNormalize(det.at("category_name").get<std::string>());
            if (key == bodyKey) {
                cv::RotatedRect rect;
                if (TryExtractMinAreaRect(det, rect)) {
                    BodyInfo b;
                    b.det = det;
                    CanonicalAxes(rect, b.center, b.length, b.height, b.uAxis, b.vAxis);
                    bodies.push_back(std::move(b));
                }
            } else if (key == padKey) {
                cv::RotatedRect rect;
                if (TryExtractMinAreaRect(det, rect)) {
                    PadCandidate p;
                    p.det = det;
                    p.rect = rect;
                    cv::Point2f fPts[4];
                    rect.points(fPts);
                    for (int k = 0; k < 4; k++) {
                        p.boxPts[static_cast<size_t>(k)] = cv::Point2d(fPts[k].x, fPts[k].y);
                    }
                    p.center = cv::Point2d(rect.center.x, rect.center.y);
                    p.area = static_cast<double>(rect.size.width) * static_cast<double>(rect.size.height);
                    p.score = SafeScore(det, 0.0);
                    pads.push_back(std::move(p));
                }
            }
        }

        if (bodies.empty()) return dets;

        if (!pads.empty()) {
            for (auto& body : bodies) {
                if (body.length / std::max(1e-3, body.height) >= 1.15) continue;
                int nearbyCount = 0;
                double sumDu = 0.0;
                double sumDv = 0.0;
                for (const auto& pad : pads) {
                    const cv::Point2d rel = pad.center - body.center;
                    const double du = Dot(rel, body.uAxis);
                    const double dv = Dot(rel, body.vAxis);
                    if (std::abs(du) <= body.length * 1.5 && std::abs(dv) <= body.height * 1.5) {
                        nearbyCount++;
                        sumDu += std::abs(du);
                        sumDv += std::abs(dv);
                    }
                }
                if (nearbyCount > 0 && sumDv > sumDu) {
                    cv::Point2d newU = body.vAxis;
                    cv::Point2d newV(-body.uAxis.x, -body.uAxis.y);
                    if (newU.x < -1e-6 || (std::abs(newU.x) <= 1e-6 && newU.y < 0.0)) {
                        newU = cv::Point2d(-newU.x, -newU.y);
                        newV = cv::Point2d(-newV.x, -newV.y);
                    }
                    body.uAxis = newU;
                    body.vAxis = newV;
                    std::swap(body.length, body.height);
                }
            }
        }

        for (const auto& pad : pads) {
            int bestBodyIdx = -1;
            double bestDist = std::numeric_limits<double>::infinity();
            double bestPcU = 0.0, bestUMin = 0.0, bestUMax = 0.0, bestVMin = 0.0, bestVMax = 0.0;

            for (size_t bi = 0; bi < bodies.size(); bi++) {
                const BodyInfo& body = bodies[bi];
                const cv::Point2d relC = pad.center - body.center;
                const double pcU = Dot(relC, body.uAxis);
                const double pcV = Dot(relC, body.vAxis);
                if (std::abs(pcU) > body.length * 1.5 || std::abs(pcV) > body.height * 1.2) {
                    continue;
                }

                const double uHalf = std::max(1e-3, body.length * 0.5);
                const double vHalf = std::max(1e-3, body.height * 0.5);
                const double normDist = (pcU / uHalf) * (pcU / uHalf) + (pcV / vHalf) * (pcV / vHalf);
                if (normDist < bestDist) {
                    double uMin = std::numeric_limits<double>::infinity();
                    double uMax = -std::numeric_limits<double>::infinity();
                    double vMin = std::numeric_limits<double>::infinity();
                    double vMax = -std::numeric_limits<double>::infinity();
                    for (int k = 0; k < 4; k++) {
                        const cv::Point2d relP = pad.boxPts[static_cast<size_t>(k)] - body.center;
                        const double u = Dot(relP, body.uAxis);
                        const double v = Dot(relP, body.vAxis);
                        uMin = std::min(uMin, u);
                        uMax = std::max(uMax, u);
                        vMin = std::min(vMin, v);
                        vMax = std::max(vMax, v);
                    }
                    bestDist = normDist;
                    bestBodyIdx = static_cast<int>(bi);
                    bestPcU = pcU;
                    bestUMin = uMin;
                    bestUMax = uMax;
                    bestVMin = vMin;
                    bestVMax = vMax;
                }
            }

            if (bestBodyIdx >= 0) {
                AttachedPadInfo attached;
                attached.pad = pad;
                attached.uMin = bestUMin;
                attached.uMax = bestUMax;
                attached.vMin = bestVMin;
                attached.vMax = bestVMax;
                if (bestPcU >= 0.0) {
                    bodies[static_cast<size_t>(bestBodyIdx)].posPads.push_back(std::move(attached));
                } else {
                    bodies[static_cast<size_t>(bestBodyIdx)].negPads.push_back(std::move(attached));
                }
            }
        }

        int fallbackPadCatId = 0;
        for (const auto& pad : pads) {
            if (pad.det.contains("category_id")) {
                const int cid = SafeInt(pad.det.at("category_id"), -1);
                if (cid >= 0) {
                    fallbackPadCatId = cid;
                    break;
                }
            }
        }

        bool anyMaskInEntry = false;
        for (const auto& b : bodies) {
            if (HasValidMask(b.det)) { anyMaskInEntry = true; break; }
        }
        if (!anyMaskInEntry) {
            for (const auto& p : pads) {
                if (HasValidMask(p.det)) { anyMaskInEntry = true; break; }
            }
        }

        std::vector<Json> generated;
        for (const auto& body : bodies) {
            if (!body.posPads.empty() && !body.negPads.empty()) continue;

            const bool useMask = anyMaskInEntry || HasValidMask(body.det);
            const bool useRbox = !useMask && IsRotatedBoxDet(body.det);
            const bool usePolygon = !useMask && !useRbox && HasValidPolygon(body.det);

            if (!body.posPads.empty() || !body.negPads.empty()) {
                const auto& refList = !body.posPads.empty() ? body.posPads : body.negPads;
                const AttachedPadInfo* refInfo = &refList[0];
                for (size_t ri = 1; ri < refList.size(); ri++) {
                    const AttachedPadInfo& cand = refList[ri];
                    if (cand.pad.score > refInfo->pad.score ||
                        (std::abs(cand.pad.score - refInfo->pad.score) <= 1e-12 && cand.pad.area > refInfo->pad.area)) {
                        refInfo = &cand;
                    }
                }

                const bool refUseMask = useMask || HasValidMask(refInfo->pad.det);
                const bool refUseRbox = !refUseMask && (useRbox || IsRotatedBoxDet(refInfo->pad.det));
                const bool refUsePolygon = !refUseMask && !refUseRbox && (usePolygon || HasValidPolygon(refInfo->pad.det));

                const double padULen = std::max(1.0, refInfo->uMax - refInfo->uMin);
                double u0 = 0.0, u1 = 0.0;
                if (!body.posPads.empty()) {
                    const double innerMag = std::max(body.length * 0.5, refInfo->uMin);
                    const double outerMag = innerMag + padULen;
                    u0 = -outerMag;
                    u1 = -innerMag;
                } else {
                    const double innerMag = std::max(body.length * 0.5, -refInfo->uMax);
                    const double outerMag = innerMag + padULen;
                    u0 = innerMag;
                    u1 = outerMag;
                }

                const auto quad = MakeQuadFromUv(body.center, body.uAxis, body.vAxis,
                                                 u0, u1, refInfo->vMin, refInfo->vMax);
                int cid = refInfo->pad.det.contains("category_id")
                    ? SafeInt(refInfo->pad.det.at("category_id"), fallbackPadCatId)
                    : fallbackPadCatId;
                if (cid < 0) cid = fallbackPadCatId;
                double padScore = SafeScore(refInfo->pad.det, 1.0);
                if (padScore <= 0.0) padScore = 1.0;

                double outULen = std::abs(u1 - u0);
                double outVLen = std::max(1.0, std::abs(refInfo->vMax - refInfo->vMin));
                bool hasRboxOverride = false;
                cv::Point2d rboxCenter;
                double rboxAngleRad = 0.0;
                if (refUseRbox) {
                    const cv::RotatedRect& refRect = refInfo->pad.rect;
                    const double prw = std::max(1.0, static_cast<double>(refRect.size.width));
                    const double prh = std::max(1.0, static_cast<double>(refRect.size.height));
                    const double pangRad = static_cast<double>(refRect.angle) * kPi / 180.0;
                    const cv::Point2d relPc = refInfo->pad.center - body.center;
                    const double pcU = Dot(relPc, body.uAxis);
                    const double pcV = Dot(relPc, body.vAxis);
                    double newU = 0.0;
                    if (!body.posPads.empty()) {
                        const double overlap = std::max(0.0, body.length * 0.5 - refInfo->uMin);
                        newU = -(pcU + overlap);
                    } else {
                        const double overlap = std::max(0.0, body.length * 0.5 - (-refInfo->uMax));
                        newU = (-pcU) + overlap;
                    }
                    rboxCenter = body.center + newU * body.uAxis + pcV * body.vAxis;
                    const cv::Point2d refDir(std::cos(pangRad), std::sin(pangRad));
                    const double duDir = Dot(refDir, body.uAxis);
                    const double dvDir = Dot(refDir, body.vAxis);
                    const cv::Point2d reflDir = (-duDir) * body.uAxis + dvDir * body.vAxis;
                    rboxAngleRad = std::atan2(reflDir.y, reflDir.x);
                    outULen = prw;
                    outVLen = prh;
                    hasRboxOverride = true;
                }

                Json newDet;
                if (BuildPadDetection(
                    quad,
                    body.uAxis,
                    outULen,
                    outVLen,
                    padCategory,
                    cid,
                    padScore,
                    refUseMask,
                    refUseRbox,
                    refUsePolygon,
                    hasImageSize,
                    imgW,
                    imgH,
                    body.center,
                    body.vAxis,
                    u0,
                    u1,
                    refInfo->vMin,
                    refInfo->vMax,
                    newDet,
                    hasRboxOverride,
                    rboxCenter,
                    rboxAngleRad)) {
                    generated.push_back(std::move(newDet));
                }
            } else {
                const double pw = std::max(1.0, body.length * widthRatio);
                const double ph = std::max(1.0, body.height * heightRatio);
                int cid = fallbackPadCatId;
                if (cid == 0 && pads.empty() && body.det.contains("category_id")) {
                    const int bodyCid = SafeInt(body.det.at("category_id"), -1);
                    if (bodyCid >= 0) cid = bodyCid;
                }
                double padScore = SafeScore(body.det, 1.0);
                if (padScore <= 0.0) padScore = 1.0;

                for (int side = 0; side < 2; side++) {
                    const double u0 = (side == 0) ? (body.length * 0.5) : (-body.length * 0.5 - pw);
                    const double u1 = (side == 0) ? (body.length * 0.5 + pw) : (-body.length * 0.5);
                    const auto quad = MakeQuadFromUv(body.center, body.uAxis, body.vAxis,
                                                     u0, u1, -ph * 0.5, ph * 0.5);
                    Json newDet;
                    if (BuildPadDetection(
                        quad,
                        body.uAxis,
                        pw,
                        ph,
                        padCategory,
                        cid,
                        padScore,
                        useMask,
                        useRbox,
                        usePolygon,
                        hasImageSize,
                        imgW,
                        imgH,
                        body.center,
                        body.vAxis,
                        u0,
                        u1,
                        -ph * 0.5,
                        ph * 0.5,
                        newDet)) {
                        generated.push_back(std::move(newDet));
                    }
                }
            }
        }

        if (generated.empty()) return dets;

        changed = true;
        Json outDets = dets;
        for (auto& g : generated) {
            outDets.push_back(std::move(g));
        }
        return outDets;
    }
};

// 注册
DLCV_FLOW_REGISTER_MODULE("post_process/merge_results", MergeResultsModule)
DLCV_FLOW_REGISTER_MODULE("features/merge_results", MergeResultsModule)
DLCV_FLOW_REGISTER_MODULE("post_process/result_filter", ResultFilterModule)
DLCV_FLOW_REGISTER_MODULE("features/result_filter", ResultFilterModule)
DLCV_FLOW_REGISTER_MODULE("post_process/multi_category_filter", MultiCategoryFilterModule)
DLCV_FLOW_REGISTER_MODULE("features/multi_category_filter", MultiCategoryFilterModule)
DLCV_FLOW_REGISTER_MODULE("post_process/result_filter_advanced", ResultFilterAdvancedModule)
DLCV_FLOW_REGISTER_MODULE("features/result_filter_advanced", ResultFilterAdvancedModule)
DLCV_FLOW_REGISTER_MODULE("post_process/region_category_check", RegionCategoryCheckModule)
DLCV_FLOW_REGISTER_MODULE("post_process/category_count_check", CategoryCountCheckModule)
DLCV_FLOW_REGISTER_MODULE("post_process/defect_check", DefectCheckModule)
DLCV_FLOW_REGISTER_MODULE("post_process/pad_post_process", PadPostProcessModule)
DLCV_FLOW_REGISTER_MODULE("post_process/count_results", CountResultsModule)
DLCV_FLOW_REGISTER_MODULE("features/count_results", CountResultsModule)
DLCV_FLOW_REGISTER_MODULE("post_process/text_replacement", TextReplacementModule)
DLCV_FLOW_REGISTER_MODULE("features/text_replacement", TextReplacementModule)
DLCV_FLOW_REGISTER_MODULE("post_process/result_category_override", ResultCategoryOverrideModule)
DLCV_FLOW_REGISTER_MODULE("features/result_category_override", ResultCategoryOverrideModule)
DLCV_FLOW_REGISTER_MODULE("post_process/poly_filter", PolyFilterModule)
DLCV_FLOW_REGISTER_MODULE("features/poly_filter", PolyFilterModule)
DLCV_FLOW_REGISTER_MODULE("post_process/mask_to_rbox", MaskToRBoxModule)
DLCV_FLOW_REGISTER_MODULE("features/mask_to_rbox", MaskToRBoxModule)
DLCV_FLOW_REGISTER_MODULE("post_process/rbox_correction", RBoxCorrectionModule)
DLCV_FLOW_REGISTER_MODULE("features/rbox_correction", RBoxCorrectionModule)
DLCV_FLOW_REGISTER_MODULE("post_process/bbox_iou_dedup", BBoxIoUDedupModule)
DLCV_FLOW_REGISTER_MODULE("features/bbox_iou_dedup", BBoxIoUDedupModule)
DLCV_FLOW_REGISTER_MODULE("post_process/cross_model_label_merge", CrossModelLabelMergeModule)
DLCV_FLOW_REGISTER_MODULE("features/cross_model_label_merge", CrossModelLabelMergeModule)

} // namespace flow
} // namespace dlcv_infer

