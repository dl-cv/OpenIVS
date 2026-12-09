#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <iomanip>
#include <limits>
#include <map>
#include <memory>
#include <sstream>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "flow/ExecutionContext.h"
#include "flow/FlowTypes.h"

namespace dlcv_infer {
namespace flow {

inline std::int64_t AllocateFlowImageId() {
    return ModuleImage::AllocateImageId();
}

inline std::int64_t ParsePositiveImageId(const Json& value) {
    if (value.is_null() || value.is_boolean()) return 0;
    try {
        if (value.is_number_integer()) {
            const std::int64_t parsed = value.get<std::int64_t>();
            return parsed > 0 ? parsed : 0;
        }
        if (value.is_number_unsigned()) {
            const std::uint64_t parsed = value.get<std::uint64_t>();
            if (parsed > 0 && parsed <= static_cast<std::uint64_t>((std::numeric_limits<std::int64_t>::max)())) {
                return static_cast<std::int64_t>(parsed);
            }
            return 0;
        }
        if (value.is_number_float()) {
            const double d = value.get<double>();
            if (!std::isfinite(d) || d <= 0.0) return 0;
            const double rounded = std::floor(d);
            if (std::abs(d - rounded) > 1e-9) return 0;
            return static_cast<std::int64_t>(rounded);
        }
        if (value.is_string()) {
            const std::string raw = value.get<std::string>();
            if (raw.empty()) return 0;
            size_t pos = 0;
            const long long parsed = std::stoll(raw, &pos, 10);
            if (pos == raw.size() && parsed > 0) return static_cast<std::int64_t>(parsed);
        }
    } catch (...) {}
    return 0;
}

inline int ParseFlowInt(const Json& value, int defaultValue = -1) {
    if (value.is_null() || value.is_boolean()) return defaultValue;
    try {
        if (value.is_number_integer()) return value.get<int>();
        if (value.is_number_unsigned()) return static_cast<int>(value.get<std::uint64_t>());
        if (value.is_number_float()) {
            const double d = value.get<double>();
            if (!std::isfinite(d)) return defaultValue;
            return static_cast<int>(std::llround(d));
        }
        if (value.is_string()) {
            const std::string raw = value.get<std::string>();
            if (raw.empty()) return defaultValue;
            return std::stoi(raw);
        }
    } catch (...) {}
    return defaultValue;
}

inline std::int64_t ParseEntryImageId(const Json& entry) {
    if (!entry.is_object() || !entry.contains("image_id")) return 0;
    return ParsePositiveImageId(entry.at("image_id"));
}

inline int ParseEntryIndex(const Json& entry, int defaultValue = -1) {
    if (!entry.is_object() || !entry.contains("index")) return defaultValue;
    return ParseFlowInt(entry.at("index"), defaultValue);
}

inline int ParseEntryOriginIndex(const Json& entry, int defaultValue = -1) {
    if (!entry.is_object() || !entry.contains("origin_index")) return defaultValue;
    return ParseFlowInt(entry.at("origin_index"), defaultValue);
}

inline std::string ParseEntryUniqueId(const Json& entry) {
    if (!entry.is_object() || !entry.contains("unique_id")) return std::string();
    const Json& uid = entry.at("unique_id");
    if (uid.is_string()) return uid.get<std::string>();
    return std::string();
}

inline double RoundTransformNumber(double value) {
    if (!std::isfinite(value)) return 0.0;
    const double rounded = std::round(value * 1e6) / 1e6;
    return (rounded == 0.0) ? 0.0 : rounded;
}

inline std::string FormatTransformDouble(double value) {
    const double clean = RoundTransformNumber(value);
    std::ostringstream oss;
    oss << std::fixed << std::setprecision(6) << clean;
    return oss.str();
}

inline bool TryExtractAffine2x3(const Json& tf, double outAffine[6]) {
    if (!tf.is_object()) return false;
    if (tf.contains("affine_2x3") && tf.at("affine_2x3").is_array() && tf.at("affine_2x3").size() >= 6) {
        try {
            const Json& arr = tf.at("affine_2x3");
            for (int i = 0; i < 6; ++i) {
                if (!arr.at(static_cast<size_t>(i)).is_number()) return false;
                outAffine[i] = arr.at(static_cast<size_t>(i)).get<double>();
            }
            return true;
        } catch (...) {
            return false;
        }
    }
    if (tf.contains("affine_matrix") && tf.at("affine_matrix").is_array()) {
        try {
            const Json& mat = tf.at("affine_matrix");
            if (mat.size() == 2 && mat.at(0).is_array() && mat.at(0).size() >= 3 &&
                mat.at(1).is_array() && mat.at(1).size() >= 3) {
                for (int c = 0; c < 3; ++c) {
                    outAffine[c] = mat.at(0).at(static_cast<size_t>(c)).get<double>();
                    outAffine[3 + c] = mat.at(1).at(static_cast<size_t>(c)).get<double>();
                }
                return true;
            }
            if (mat.size() >= 6) {
                for (int i = 0; i < 6; ++i) {
                    outAffine[i] = mat.at(static_cast<size_t>(i)).get<double>();
                }
                return true;
            }
        } catch (...) {
            return false;
        }
    }
    return false;
}

inline std::string SerializeTransformSignature(const Json& tf) {
    if (!tf.is_object() || tf.empty()) return std::string();

    int ow = 0;
    int oh = 0;
    bool hasOriginalSize = false;
    if (tf.contains("original_width") || tf.contains("original_height")) {
        ow = tf.contains("original_width") ? ParseFlowInt(tf.at("original_width"), 0) : 0;
        oh = tf.contains("original_height") ? ParseFlowInt(tf.at("original_height"), 0) : 0;
        hasOriginalSize = true;
    } else if (tf.contains("original_size") && tf.at("original_size").is_array() && tf.at("original_size").size() >= 2) {
        ow = ParseFlowInt(tf.at("original_size").at(0), 0);
        oh = ParseFlowInt(tf.at("original_size").at(1), 0);
        hasOriginalSize = true;
    }

    int cb[4] = {0, 0, 0, 0};
    bool hasCropBox = false;
    if (tf.contains("crop_box") && tf.at("crop_box").is_array() && tf.at("crop_box").size() >= 4) {
        for (int i = 0; i < 4; ++i) cb[i] = ParseFlowInt(tf.at("crop_box").at(static_cast<size_t>(i)), 0);
        hasCropBox = true;
    }

    int os[2] = {0, 0};
    bool hasOutputSize = false;
    if (tf.contains("output_size") && tf.at("output_size").is_array() && tf.at("output_size").size() >= 2) {
        os[0] = ParseFlowInt(tf.at("output_size").at(0), 0);
        os[1] = ParseFlowInt(tf.at("output_size").at(1), 0);
        hasOutputSize = true;
    }

    double af[6] = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
    const bool hasAffine = TryExtractAffine2x3(tf, af);

    if (!hasOriginalSize && !hasCropBox && !hasOutputSize && !hasAffine) {
        try {
            return tf.dump();
        } catch (...) {
            return std::string();
        }
    }

    std::ostringstream oss;
    oss << "o:" << ow << "," << oh;
    if (hasCropBox) {
        oss << "|c:" << cb[0] << "," << cb[1] << "," << cb[2] << "," << cb[3];
    }
    if (hasOutputSize) {
        oss << "|s:" << os[0] << "," << os[1];
    }
    if (hasAffine) {
        oss << "|a:";
        for (int i = 0; i < 6; ++i) {
            if (i > 0) oss << ",";
            oss << FormatTransformDouble(af[i]);
        }
    }
    return oss.str();
}

inline std::string SerializeTransformSignature(const TransformationState& state) {
    std::ostringstream oss;
    oss << "o:" << state.OriginalWidth << "," << state.OriginalHeight;
    if (state.CropBox.size() >= 4) {
        oss << "|c:" << state.CropBox[0] << "," << state.CropBox[1]
            << "," << state.CropBox[2] << "," << state.CropBox[3];
    }
    if (state.OutputSize.size() >= 2) {
        oss << "|s:" << state.OutputSize[0] << "," << state.OutputSize[1];
    }
    if (state.AffineMatrix2x3.size() == 6) {
        oss << "|a:";
        for (int i = 0; i < 6; ++i) {
            if (i > 0) oss << ",";
            oss << FormatTransformDouble(state.AffineMatrix2x3[static_cast<size_t>(i)]);
        }
    }
    return oss.str();
}

inline bool HasEffectiveCrop(const Json& tf) {
    if (!tf.is_object() || tf.empty()) return false;
    int ow = 0;
    int oh = 0;
    if (tf.contains("original_width")) ow = ParseFlowInt(tf.at("original_width"), 0);
    if (tf.contains("original_height")) oh = ParseFlowInt(tf.at("original_height"), 0);
    if ((ow <= 0 || oh <= 0) && tf.contains("original_size") && tf.at("original_size").is_array() && tf.at("original_size").size() >= 2) {
        ow = ParseFlowInt(tf.at("original_size").at(0), ow);
        oh = ParseFlowInt(tf.at("original_size").at(1), oh);
    }

    if (tf.contains("crop_box") && tf.at("crop_box").is_array() && tf.at("crop_box").size() >= 4) {
        const int cx = ParseFlowInt(tf.at("crop_box").at(0), 0);
        const int cy = ParseFlowInt(tf.at("crop_box").at(1), 0);
        const int cw = ParseFlowInt(tf.at("crop_box").at(2), 0);
        const int ch = ParseFlowInt(tf.at("crop_box").at(3), 0);
        if (cx != 0 || cy != 0) return true;
        if ((ow > 0 && cw > 0 && cw != ow) || (oh > 0 && ch > 0 && ch != oh)) return true;
    }

    if (tf.contains("output_size") && tf.at("output_size").is_array() && tf.at("output_size").size() >= 2) {
        const int outW = ParseFlowInt(tf.at("output_size").at(0), 0);
        const int outH = ParseFlowInt(tf.at("output_size").at(1), 0);
        if ((ow > 0 && outW > 0 && outW != ow) || (oh > 0 && outH > 0 && outH != oh)) return true;
    }

    double af[6] = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
    if (TryExtractAffine2x3(tf, af)) {
        const double identity[6] = {1.0, 0.0, 0.0, 0.0, 1.0, 0.0};
        for (int i = 0; i < 6; ++i) {
            if (std::abs(af[i] - identity[i]) > 1e-6) return true;
        }
    }
    return false;
}

inline Json MakeLocalResult(int index,
                            const ModuleImage* wrap,
                            Json sampleResults = Json::array(),
                            const Json* transformOverride = nullptr,
                            int originIndexOverride = -1,
                            const Json* extraFields = nullptr) {
    Json entry = Json::object();
    entry["type"] = "local";
    entry["index"] = index;
    const int originIndex = originIndexOverride >= 0
        ? originIndexOverride
        : (wrap != nullptr ? wrap->OriginalIndex : index);
    entry["origin_index"] = originIndex;
    if (transformOverride != nullptr) {
        entry["transform"] = *transformOverride;
    } else if (wrap != nullptr) {
        entry["transform"] = wrap->TransformState.ToJson();
    } else {
        entry["transform"] = Json();
    }
    if (wrap != nullptr && wrap->ImageId > 0) {
        entry["image_id"] = wrap->ImageId;
    }
    entry["sample_results"] = sampleResults.is_array() ? std::move(sampleResults) : Json::array();
    if (extraFields != nullptr && extraFields->is_object()) {
        for (auto it = extraFields->begin(); it != extraFields->end(); ++it) {
            entry[it.key()] = it.value();
        }
    }
    return entry;
}

inline std::string ExtractTop1Category(const Json& entry) {
    if (!entry.is_object()) return std::string();
    std::string bestLabel;
    double bestScore = -(std::numeric_limits<double>::infinity)();
    if (entry.contains("sample_results") && entry.at("sample_results").is_array()) {
        for (const auto& det : entry.at("sample_results")) {
            if (!det.is_object() || !det.contains("category_name") || !det.at("category_name").is_string()) continue;
            const std::string cat = det.at("category_name").get<std::string>();
            if (cat.empty()) continue;
            double score = 0.0;
            try {
                if (det.contains("score") && det.at("score").is_number()) {
                    score = det.at("score").get<double>();
                }
            } catch (...) {
                score = 0.0;
            }
            if (bestLabel.empty() || score > bestScore) {
                bestScore = score;
                bestLabel = cat;
            }
        }
    }
    if (!bestLabel.empty()) return bestLabel;
    if (entry.contains("category_name") && entry.at("category_name").is_string()) {
        return entry.at("category_name").get<std::string>();
    }
    return std::string();
}

inline std::string MakeOriginTransformKey(int originIndex, const std::string& transformSig) {
    return std::to_string(originIndex) + "#" + transformSig;
}

class FlowRelations;

struct ChannelMatchOptions final {
    bool StrictId = false;
    bool PreferTransform = false;
    bool TransformExclusive = false;
    bool IndexExclusive = false;
    bool FoldIndices = false;
    bool AllowOriginFallback = true;
};

/// 流程级轻量整型关系表：维护每次执行中的 image_id -> parent_image_id / target_id 关系。
class FlowRelations final {
public:
    std::unordered_map<std::int64_t, std::int64_t> ParentOf;
    std::unordered_map<std::int64_t, std::int64_t> TargetOf;

    void RegisterImage(const ModuleImage& image) {
        const std::int64_t iid = image.ImageId;
        if (iid <= 0) return;
        const std::int64_t pid = image.ParentImageId;
        if (pid > 0 && pid != iid) {
            ParentOf[iid] = pid;
        }
        const std::int64_t rawTarget = image.TargetId > 0 ? image.TargetId : iid;
        const std::int64_t resolvedTarget = ResolveTargetId(rawTarget);
        TargetOf[iid] = resolvedTarget > 0 ? resolvedTarget : rawTarget;
    }

    void RegisterImages(const std::vector<ModuleImage>& images) {
        for (const auto& img : images) {
            RegisterImage(img);
        }
    }

    std::int64_t ResolveTargetId(std::int64_t imageId) const {
        if (imageId <= 0) return 0;
        std::int64_t cur = imageId;
        for (int depth = 0; depth < 16; ++depth) {
            auto it = TargetOf.find(cur);
            if (it == TargetOf.end() || it->second <= 0 || it->second == cur) break;
            cur = it->second;
        }
        return cur;
    }

    std::vector<std::int64_t> IterAncestorIds(std::int64_t imageId, std::int64_t fallbackParentId = 0) const {
        std::vector<std::int64_t> ancestors;
        if (imageId <= 0 && fallbackParentId <= 0) return ancestors;
        std::unordered_set<std::int64_t> visited;
        std::int64_t cur = imageId;
        bool first = true;

        while ((cur > 0 && visited.find(cur) == visited.end()) || (first && fallbackParentId > 0)) {
            if (cur > 0) visited.insert(cur);
            std::int64_t parent = 0;
            if (cur > 0) {
                auto it = ParentOf.find(cur);
                if (it != ParentOf.end() && it->second > 0) parent = it->second;
            }
            if (parent <= 0 && first && fallbackParentId > 0) {
                parent = fallbackParentId;
            }
            if (parent <= 0 && cur > 0) {
                const std::int64_t canonical = ResolveTargetId(cur);
                if (canonical > 0 && canonical != cur) {
                    auto itCan = ParentOf.find(canonical);
                    if (itCan != ParentOf.end() && itCan->second > 0) parent = itCan->second;
                }
            }
            first = false;
            if (parent <= 0 || visited.find(parent) != visited.end()) break;
            ancestors.push_back(parent);
            const std::int64_t pt = ResolveTargetId(parent);
            if (pt > 0 && pt != parent && visited.find(pt) == visited.end()) {
                ancestors.push_back(pt);
            }
            cur = parent;
        }
        return ancestors;
    }

    bool SharesLineageWithAny(std::int64_t imageId,
                              const std::unordered_set<std::int64_t>& otherIds) const {
        if (imageId <= 0 || otherIds.empty()) return false;
        const std::vector<std::int64_t> ancVec = IterAncestorIds(imageId);
        const std::unordered_set<std::int64_t> ancestors(ancVec.begin(), ancVec.end());
        const std::int64_t canonicalId = ResolveTargetId(imageId);

        for (std::int64_t oid : otherIds) {
            if (ancestors.find(oid) != ancestors.end()) return true;
            const std::vector<std::int64_t> otherAnc = IterAncestorIds(oid);
            for (std::int64_t oa : otherAnc) {
                if (oa == imageId || (canonicalId > 0 && oa == canonicalId) ||
                    ancestors.find(oa) != ancestors.end()) {
                    return true;
                }
            }
        }
        return false;
    }

    bool AreGroupsRelated(const std::vector<ModuleImage>& imagesA,
                          const std::vector<ModuleImage>& imagesB) const {
        if (imagesA.empty() || imagesB.empty()) return false;
        std::unordered_set<std::int64_t> targetsA;
        std::unordered_set<std::int64_t> targetsB;

        for (const auto& img : imagesA) {
            if (img.ImageId > 0) {
                const std::int64_t rawT = img.TargetId > 0 ? img.TargetId : img.ImageId;
                const std::int64_t t = ResolveTargetId(rawT);
                targetsA.insert(t > 0 ? t : rawT);
            }
        }
        for (const auto& img : imagesB) {
            if (img.ImageId > 0) {
                const std::int64_t rawT = img.TargetId > 0 ? img.TargetId : img.ImageId;
                const std::int64_t t = ResolveTargetId(rawT);
                targetsB.insert(t > 0 ? t : rawT);
            }
        }
        if (targetsA.empty() || targetsB.empty()) return false;
        for (std::int64_t t : targetsA) {
            if (targetsB.find(t) != targetsB.end()) return true;
        }
        for (const auto& img : imagesB) {
            for (std::int64_t aid : IterAncestorIds(img.ImageId, img.ParentImageId)) {
                if (targetsA.find(aid) != targetsA.end()) return true;
            }
        }
        for (const auto& img : imagesA) {
            for (std::int64_t aid : IterAncestorIds(img.ImageId, img.ParentImageId)) {
                if (targetsB.find(aid) != targetsB.end()) return true;
            }
        }
        return false;
    }

    void StampChannelOutputs(const std::vector<ModuleImage>& images, Json& results, bool syncIndex = false);

    static std::shared_ptr<FlowRelations> GetFromContext(ExecutionContext* context) {
        if (context == nullptr) {
            return std::make_shared<FlowRelations>();
        }
        auto existing = context->Get<std::shared_ptr<FlowRelations>>("flow_relations", nullptr);
        if (existing) return existing;
        auto created = std::make_shared<FlowRelations>();
        context->Set<std::shared_ptr<FlowRelations>>("flow_relations", created);
        return created;
    }
};

inline std::int64_t ResolveCanonicalTargetId(const FlowRelations* relations,
                                             std::int64_t imageId,
                                             const ModuleImage* wrap = nullptr) {
    if (wrap != nullptr) {
        const std::int64_t wrapId = wrap->ImageId;
        if (imageId <= 0 || wrapId == imageId) {
            const std::int64_t wtid = wrap->TargetId > 0 ? wrap->TargetId : wrapId;
            if (wtid > 0) {
                if (relations != nullptr) {
                    const std::int64_t resolved = relations->ResolveTargetId(wtid);
                    return resolved > 0 ? resolved : wtid;
                }
                return wtid;
            }
        }
    }
    if (relations != nullptr && imageId > 0) {
        return relations->ResolveTargetId(imageId);
    }
    return imageId > 0 ? imageId : 0;
}

/// 单通道图像与结果匹配器：按 image_id -> target_id -> unique_id -> 历史连法回退。
class ChannelMatcher final {
public:
    ChannelMatcher(const std::vector<ModuleImage>& wrappers, const FlowRelations* relations = nullptr)
        : WrappersRef(wrappers), RelationsPtr(relations) {
        InitIndexes();
    }

    ChannelMatcher(const std::vector<ModuleImage>& wrappers, std::shared_ptr<const FlowRelations> relations)
        : WrappersRef(wrappers), RelationsHolder(std::move(relations)), RelationsPtr(RelationsHolder.get()) {
        InitIndexes();
    }

    bool HasAnyIdMatch(const Json& results) const {
        if (!results.is_array() || WrapperIds.empty()) return false;
        for (const auto& entry : results) {
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
            const std::int64_t eid = ParseEntryImageId(entry);
            if (eid <= 0) continue;
            if (ByImageId.find(eid) != ByImageId.end()) return true;
            const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, eid);
            if (tid > 0) {
                auto itTarget = ByTargetId.find(tid);
                if (itTarget != ByTargetId.end() && itTarget->second.size() == 1) return true;
            }
        }
        return false;
    }

    bool IsFilteredOther(const Json& entry, bool anyIdMatched) const {
        const std::int64_t eid = ParseEntryImageId(entry);
        return eid > 0 && (
            anyIdMatched ||
            (RelationsPtr != nullptr && RelationsPtr->SharesLineageWithAny(eid, WrapperIds))
        );
    }

    std::vector<int> MatchPositions(const Json& entry,
                                    const ChannelMatchOptions& opts = ChannelMatchOptions()) const {
        if (!entry.is_object() || WrappersRef.empty()) return {};

        const std::int64_t eid = ParseEntryImageId(entry);
        if (eid > 0) {
            auto itId = ByImageId.find(eid);
            if (itId != ByImageId.end()) return itId->second;
            const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, eid);
            if (tid > 0) {
                auto itTarget = ByTargetId.find(tid);
                if (itTarget != ByTargetId.end() && itTarget->second.size() == 1) return itTarget->second;
            }
        }

        const std::string uid = ParseEntryUniqueId(entry);
        if (!uid.empty()) {
            auto itUid = ByUniqueId.find(uid);
            if (itUid != ByUniqueId.end()) return itUid->second;
        }

        if (opts.StrictId && eid > 0) {
            return {};
        }

        const int idx = ParseEntryIndex(entry, -1);
        const int oidx = ParseEntryOriginIndex(entry, -1);

        std::string entryTransformSig;
        bool transformSigComputed = false;
        auto getTransformSig = [&]() -> const std::string& {
            if (!transformSigComputed) {
                transformSigComputed = true;
                if (entry.contains("transform")) {
                    entryTransformSig = SerializeTransformSignature(entry.at("transform"));
                }
            }
            return entryTransformSig;
        };

        auto matchByTransform = [&]() -> std::vector<int> {
            const std::string& sig = getTransformSig();
            if (sig.empty()) return {};
            EnsureTransformCaches();
            if (oidx >= 0) {
                auto itOt = ByOriginTransformSig.find(MakeOriginTransformKey(oidx, sig));
                if (itOt != ByOriginTransformSig.end()) return itOt->second;
                if (ByOrigin.find(oidx) != ByOrigin.end()) return {};
            }
            auto itSig = ByTransformSig.find(sig);
            if (itSig != ByTransformSig.end()) return itSig->second;
            return {};
        };

        if (opts.PreferTransform) {
            auto tfMatches = matchByTransform();
            if (!tfMatches.empty()) return tfMatches;
            if (opts.TransformExclusive && !getTransformSig().empty()) return {};
        }

        if (idx >= 0) {
            if (idx < static_cast<int>(WrappersRef.size())) {
                if (oidx < 0 ||
                    WrappersRef[static_cast<size_t>(idx)].OriginalIndex == oidx ||
                    ByOrigin.find(oidx) == ByOrigin.end()) {
                    return {idx};
                }
            } else if (opts.FoldIndices && !WrappersRef.empty()) {
                return {idx % static_cast<int>(WrappersRef.size())};
            }
            if (opts.IndexExclusive) return {};
        }

        if (!opts.PreferTransform) {
            auto tfMatches = matchByTransform();
            if (!tfMatches.empty()) return tfMatches;
        }

        if (opts.AllowOriginFallback && oidx >= 0) {
            auto itOrigin = ByOrigin.find(oidx);
            if (itOrigin != ByOrigin.end()) return itOrigin->second;
        }

        return {};
    }

    int MatchPos(const Json& entry, const ChannelMatchOptions& opts = ChannelMatchOptions()) const {
        const std::vector<int> positions = MatchPositions(entry, opts);
        return positions.empty() ? -1 : positions.front();
    }

    const std::vector<ModuleImage>& Wrappers() const { return WrappersRef; }

private:
    const std::vector<ModuleImage>& WrappersRef;
    std::shared_ptr<const FlowRelations> RelationsHolder;
    const FlowRelations* RelationsPtr = nullptr;

    void InitIndexes() {
        const size_t n = WrappersRef.size();
        for (size_t i = 0; i < n; ++i) {
            const int pos = static_cast<int>(i);
            const ModuleImage& wrap = WrappersRef[i];
            if (wrap.ImageId > 0) {
                ByImageId[wrap.ImageId].push_back(pos);
                WrapperIds.insert(wrap.ImageId);
                const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, wrap.ImageId, &wrap);
                if (tid > 0) {
                    ByTargetId[tid].push_back(pos);
                }
            }
            if (!wrap.UniqueId.empty()) {
                ByUniqueId[wrap.UniqueId].push_back(pos);
            }
            ByOrigin[wrap.OriginalIndex].push_back(pos);
        }
    }

    std::unordered_map<std::int64_t, std::vector<int>> ByImageId;
    std::unordered_map<std::int64_t, std::vector<int>> ByTargetId;
    std::unordered_map<std::string, std::vector<int>> ByUniqueId;
    std::unordered_map<int, std::vector<int>> ByOrigin;
    std::unordered_set<std::int64_t> WrapperIds;

    mutable bool TransformCachesBuilt = false;
    mutable std::unordered_map<std::string, std::vector<int>> ByTransformSig;
    mutable std::unordered_map<std::string, std::vector<int>> ByOriginTransformSig;

    void EnsureTransformCaches() const {
        if (TransformCachesBuilt) return;
        TransformCachesBuilt = true;
        for (size_t i = 0; i < WrappersRef.size(); ++i) {
            const int pos = static_cast<int>(i);
            const ModuleImage& wrap = WrappersRef[i];
            const std::string sig = SerializeTransformSignature(wrap.TransformState);
            if (sig.empty()) continue;
            ByTransformSig[sig].push_back(pos);
            ByOriginTransformSig[MakeOriginTransformKey(wrap.OriginalIndex, sig)].push_back(pos);
        }
    }
};

inline void FlowRelations::StampChannelOutputs(const std::vector<ModuleImage>& images, Json& results, bool syncIndex) {
    RegisterImages(images);
    if (!results.is_array() || results.empty() || images.empty()) return;

    bool hasRealIds = false;
    for (const auto& img : images) {
        if (img.ImageId > 0) {
            hasRealIds = true;
            break;
        }
    }
    if (!hasRealIds) return;

    if (!syncIndex) {
        bool needsStamp = false;
        for (const auto& entry : results) {
            if (entry.is_object() && entry.value("type", std::string()) == "local" &&
                ParseEntryImageId(entry) <= 0) {
                needsStamp = true;
                break;
            }
        }
        if (!needsStamp) return;
    }

    ChannelMatcher matcher(images, this);
    ChannelMatchOptions opts;
    opts.StrictId = false;
    opts.PreferTransform = false;
    opts.TransformExclusive = false;
    opts.IndexExclusive = false;
    opts.FoldIndices = true;
    opts.AllowOriginFallback = true;

    for (auto& entry : results) {
        if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
        const std::int64_t existingId = ParseEntryImageId(entry);
        if (existingId > 0) {
            if (syncIndex) {
                ChannelMatchOptions idOpts = opts;
                idOpts.StrictId = true;
                const int pos = matcher.MatchPos(entry, idOpts);
                if (pos >= 0) entry["index"] = pos;
            }
            continue;
        }
        const int pos = matcher.MatchPos(entry, opts);
        if (pos >= 0 && static_cast<size_t>(pos) < images.size()) {
            const ModuleImage& matched = images[static_cast<size_t>(pos)];
            if (matched.ImageId > 0) {
                entry["image_id"] = matched.ImageId;
            }
            if (syncIndex) {
                entry["index"] = pos;
            }
        }
    }
}

/// 统一流程项：将单帧图像与其 local 结果记录打包为一个强关联单元。
struct FlowItem final {
    bool HasImage = false;
    ModuleImage Image;
    bool HasLocalEntry = false;
    Json Results = Json::array();
    Json Meta = Json::object();
    std::int64_t ExplicitImageId = 0;
    int EntryIndex = -1;
    bool HasExplicitOriginIndex = false;
    int ExplicitOriginIndex = -1;
    Json Transform = Json();

    std::int64_t ImageId() const {
        if (HasImage && Image.ImageId > 0) return Image.ImageId;
        return ExplicitImageId;
    }

    int OriginIndex() const {
        if (HasExplicitOriginIndex) return ExplicitOriginIndex;
        if (HasImage) return Image.OriginalIndex;
        return EntryIndex >= 0 ? EntryIndex : 0;
    }

    std::string UniqueId() const {
        const std::string metaUid = ParseEntryUniqueId(Meta);
        if (!metaUid.empty()) return metaUid;
        if (HasImage) return Image.UniqueId;
        return std::string();
    }

    FlowItem WithResults(Json newResults, const Json* metaUpdates = nullptr) const {
        FlowItem copy = *this;
        copy.HasLocalEntry = true;
        copy.Results = newResults.is_array() ? std::move(newResults) : Json::array();
        if (metaUpdates != nullptr && metaUpdates->is_object()) {
            for (auto it = metaUpdates->begin(); it != metaUpdates->end(); ++it) {
                copy.Meta[it.key()] = it.value();
            }
        }
        return copy;
    }

    Json ToEntry(int outputIndex) const {
        Json entry = Meta.is_object() ? Meta : Json::object();
        entry["type"] = "local";
        entry["index"] = outputIndex >= 0 ? outputIndex : (EntryIndex >= 0 ? EntryIndex : 0);
        entry["origin_index"] = OriginIndex();
        if (!Transform.is_null()) {
            entry["transform"] = Transform;
        } else if (HasImage) {
            entry["transform"] = Image.TransformState.ToJson();
        } else if (!entry.contains("transform")) {
            entry["transform"] = Json();
        }
        const std::int64_t iid = ImageId();
        if (iid > 0) {
            entry["image_id"] = iid;
        }
        entry["sample_results"] = Results.is_array() ? Results : Json::array();
        return entry;
    }
};

struct PackedFlowChannel final {
    std::vector<FlowItem> Items;
    Json NonLocalResults = Json::array();
    std::vector<ModuleImage> InputImages;
};

inline PackedFlowChannel PackFlowItems(const std::vector<ModuleImage>& images,
                                       const Json& results,
                                       const FlowRelations* relations = nullptr,
                                       bool includeUnmatchedImages = true,
                                       bool foldIndices = false) {
    PackedFlowChannel packed;
    packed.InputImages = images;
    ChannelMatcher matcher(images, relations);
    const bool hasAnyId = matcher.HasAnyIdMatch(results);

    std::vector<bool> matchedImageFlags(images.size(), false);
    if (results.is_array()) {
        for (const auto& entry : results) {
            if (!entry.is_object()) continue;
            if (entry.value("type", std::string()) != "local") {
                packed.NonLocalResults.push_back(entry);
                continue;
            }
            ChannelMatchOptions opts;
            opts.StrictId = matcher.IsFilteredOther(entry, hasAnyId);
            opts.PreferTransform = false;
            opts.TransformExclusive = false;
            opts.IndexExclusive = false;
            opts.FoldIndices = foldIndices || true;
            opts.AllowOriginFallback = true;
            const int pos = matcher.MatchPos(entry, opts);
            FlowItem item;
            if (pos >= 0 && static_cast<size_t>(pos) < images.size()) {
                item.HasImage = true;
                item.Image = images[static_cast<size_t>(pos)];
                matchedImageFlags[static_cast<size_t>(pos)] = true;
            }
            item.HasLocalEntry = true;
            item.Results = (entry.contains("sample_results") && entry.at("sample_results").is_array())
                ? entry.at("sample_results")
                : Json::array();
            item.ExplicitImageId = ParseEntryImageId(entry);
            item.EntryIndex = ParseEntryIndex(entry, -1);
            if (entry.contains("origin_index") && !entry.at("origin_index").is_null()) {
                const int parsedOrigin = ParseEntryOriginIndex(entry, -1);
                if (parsedOrigin >= 0) {
                    item.HasExplicitOriginIndex = true;
                    item.ExplicitOriginIndex = parsedOrigin;
                }
            }
            if (entry.contains("transform")) {
                item.Transform = entry.at("transform");
            }
            item.Meta = Json::object();
            for (auto it = entry.begin(); it != entry.end(); ++it) {
                const std::string& key = it.key();
                if (key == "type" || key == "index" || key == "origin_index" ||
                    key == "transform" || key == "image_id" || key == "sample_results") {
                    continue;
                }
                item.Meta[key] = it.value();
            }
            packed.Items.push_back(std::move(item));
        }
    }

    if (includeUnmatchedImages) {
        for (size_t i = 0; i < images.size(); ++i) {
            if (matchedImageFlags[i]) continue;
            FlowItem item;
            item.HasImage = true;
            item.Image = images[i];
            item.HasLocalEntry = false;
            item.EntryIndex = static_cast<int>(i);
            item.Transform = images[i].TransformState.ToJson();
            packed.Items.push_back(std::move(item));
        }
    }

    return packed;
}

inline ModuleIO UnpackFlowItems(const std::vector<FlowItem>& items,
                                const PackedFlowChannel* packed = nullptr,
                                bool preserveInputImages = false,
                                FlowRelations* relations = nullptr) {
    std::vector<ModuleImage> outImages;
    std::unordered_map<std::int64_t, int> idToPos;
    std::unordered_map<std::uint64_t, int> instanceToPos;

    auto registerOutImage = [&](const ModuleImage& img) -> int {
        if (img.ImageId > 0) {
            auto it = idToPos.find(img.ImageId);
            if (it != idToPos.end()) return it->second;
            const int pos = static_cast<int>(outImages.size());
            idToPos[img.ImageId] = pos;
            if (img.InstanceId > 0) instanceToPos[img.InstanceId] = pos;
            outImages.push_back(img);
            return pos;
        }
        if (img.InstanceId > 0) {
            auto it = instanceToPos.find(img.InstanceId);
            if (it != instanceToPos.end()) return it->second;
            const int pos = static_cast<int>(outImages.size());
            instanceToPos[img.InstanceId] = pos;
            outImages.push_back(img);
            return pos;
        }
        const int pos = static_cast<int>(outImages.size());
        outImages.push_back(img);
        return pos;
    };

    if (preserveInputImages && packed != nullptr) {
        outImages.reserve(packed->InputImages.size());
        for (const auto& img : packed->InputImages) {
            registerOutImage(img);
        }
    }

    Json outResults = Json::array();
    if (packed != nullptr && packed->NonLocalResults.is_array()) {
        for (const auto& nonLocal : packed->NonLocalResults) {
            outResults.push_back(nonLocal);
        }
    }

    for (const auto& item : items) {
        int outPos = -1;
        if (item.HasImage) {
            outPos = registerOutImage(item.Image);
        } else if (item.ExplicitImageId > 0) {
            auto it = idToPos.find(item.ExplicitImageId);
            if (it != idToPos.end()) outPos = it->second;
        }
        if (item.HasLocalEntry) {
            const int entryPos = outPos >= 0 ? outPos : (item.EntryIndex >= 0 ? item.EntryIndex : 0);
            outResults.push_back(item.ToEntry(entryPos));
        }
    }

    if (relations != nullptr) {
        relations->RegisterImages(outImages);
    }

    return ModuleIO(std::move(outImages), std::move(outResults), Json::array());
}

/// 跨分支结果查询器：按 image_id -> 同目标 target_id -> 祖先父图 -> unique_id -> 惰性旧回退匹配。
class FlowResultLookup final {
public:
    FlowResultLookup(const Json& sourceResults,
                     const std::vector<ModuleImage>& sourceImages,
                     const FlowRelations* relations = nullptr,
                     bool allowParent = true,
                     bool allowLegacyFallback = true)
        : RelationsPtr(relations),
          AllowParent(allowParent),
          AllowLegacyFallback(allowLegacyFallback) {
        InitFromSources(sourceResults, sourceImages);
    }

    FlowResultLookup(const Json& sourceResults,
                     const std::vector<ModuleImage>& sourceImages,
                     std::shared_ptr<const FlowRelations> relations,
                     bool allowParent = true,
                     bool allowLegacyFallback = true)
        : RelationsHolder(std::move(relations)),
          RelationsPtr(RelationsHolder.get()),
          AllowParent(allowParent),
          AllowLegacyFallback(allowLegacyFallback) {
        InitFromSources(sourceResults, sourceImages);
    }

    bool Empty() const { return OrderedEntries.empty(); }
    bool HasAnyExplicitImageIds() const { return HasExplicitImageIds; }

    std::vector<const Json*> MatchEntries(const FlowItem& item, int targetIndex = -1) const {
        if (OrderedEntries.empty()) return {};
        const ModuleImage* wrap = item.HasImage ? &item.Image : nullptr;
        const std::int64_t iid = item.ImageId();
        const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, iid, wrap);
        const std::int64_t pid = (wrap != nullptr) ? wrap->ParentImageId : 0;
        const std::string uid = item.UniqueId();
        const int idx = item.EntryIndex >= 0 ? item.EntryIndex : targetIndex;
        const int oidx = (item.HasExplicitOriginIndex || wrap != nullptr) ? item.OriginIndex() : -1;
        const bool hasExplicitId = item.ExplicitImageId > 0 || (wrap != nullptr && wrap->ImageId > 0 && !item.HasLocalEntry);
        const Json* rawTf = !item.Transform.is_null() ? &item.Transform : nullptr;
        return MatchByKeys(iid, tid, pid, uid, idx, oidx, hasExplicitId, rawTf, wrap);
    }

    std::vector<const Json*> MatchEntries(const ModuleImage& image, int targetIndex = -1) const {
        if (OrderedEntries.empty()) return {};
        const std::int64_t iid = image.ImageId;
        const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, iid, &image);
        return MatchByKeys(iid, tid, image.ParentImageId, image.UniqueId,
                           targetIndex, image.OriginalIndex, iid > 0, nullptr, &image);
    }

    std::vector<const Json*> MatchEntries(const Json& entry,
                                          const std::vector<ModuleImage>* images = nullptr,
                                          int targetIndex = -1) const {
        if (OrderedEntries.empty() || !entry.is_object()) return {};
        const std::int64_t explicitEid = ParseEntryImageId(entry);
        const int idx = ParseEntryIndex(entry, targetIndex);
        const int oidx = ParseEntryOriginIndex(entry, -1);
        const ModuleImage* wrap = ResolveQueryImage(explicitEid, idx, images);
        const std::int64_t iid = explicitEid > 0 ? explicitEid : (wrap != nullptr ? wrap->ImageId : 0);
        const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, iid, wrap);
        const std::int64_t pid = wrap != nullptr ? wrap->ParentImageId : 0;
        std::string uid = ParseEntryUniqueId(entry);
        if (uid.empty() && wrap != nullptr) uid = wrap->UniqueId;
        const Json* rawTf = entry.contains("transform") ? &entry.at("transform") : nullptr;
        return MatchByKeys(iid, tid, pid, uid, idx, oidx, explicitEid > 0, rawTf, wrap);
    }

    std::string Top1Label(const FlowItem& item, int targetIndex = -1) const {
        return PickTop1FromMatches(MatchEntries(item, targetIndex));
    }

    std::string Top1Label(const ModuleImage& image, int targetIndex = -1) const {
        return PickTop1FromMatches(MatchEntries(image, targetIndex));
    }

    std::string Top1Label(const Json& entry,
                          const std::vector<ModuleImage>* images = nullptr,
                          int targetIndex = -1) const {
        return PickTop1FromMatches(MatchEntries(entry, images, targetIndex));
    }

private:
    std::shared_ptr<const FlowRelations> RelationsHolder;
    const FlowRelations* RelationsPtr = nullptr;
    bool AllowParent = true;
    bool AllowLegacyFallback = true;
    bool HasExplicitImageIds = false;

    void InitFromSources(const Json& sourceResults, const std::vector<ModuleImage>& sourceImages) {
        std::unique_ptr<ChannelMatcher> matcher;
        if (!sourceImages.empty()) {
            matcher.reset(new ChannelMatcher(sourceImages, RelationsPtr));
        }

        if (!sourceResults.is_array()) return;
        for (const auto& entry : sourceResults) {
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
            const size_t entryIdx = OrderedEntries.size();
            OrderedEntries.push_back(entry);

            const std::int64_t explicitEid = ParseEntryImageId(entry);
            const ModuleImage* matchedWrap = nullptr;
            if (matcher) {
                ChannelMatchOptions opts;
                opts.StrictId = explicitEid > 0;
                opts.FoldIndices = true;
                const int pos = matcher->MatchPos(entry, opts);
                if (pos >= 0 && static_cast<size_t>(pos) < sourceImages.size()) {
                    matchedWrap = &sourceImages[static_cast<size_t>(pos)];
                }
            }

            if (explicitEid > 0) {
                HasExplicitImageIds = true;
                ByImageId[explicitEid].push_back(entryIdx);
                const std::int64_t tid = ResolveCanonicalTargetId(RelationsPtr, explicitEid, matchedWrap);
                if (tid > 0) {
                    ByTargetId[tid].push_back(entryIdx);
                }
            }

            std::string uid = ParseEntryUniqueId(entry);
            if (uid.empty() && matchedWrap != nullptr) {
                uid = matchedWrap->UniqueId;
            }
            if (!uid.empty()) {
                ByUniqueId[uid].push_back(entryIdx);
            }
        }
    }

    std::vector<Json> OrderedEntries;
    std::unordered_map<std::int64_t, std::vector<size_t>> ByImageId;
    std::unordered_map<std::int64_t, std::vector<size_t>> ByTargetId;
    std::unordered_map<std::string, std::vector<size_t>> ByUniqueId;

    mutable bool LegacyBuilt = false;
    mutable bool HasSourceTransform = false;
    mutable std::unordered_map<int, std::vector<size_t>> ByIndex;
    mutable std::unordered_map<int, std::vector<size_t>> ByOrigin;
    mutable std::unordered_map<int, int> OriginCounts;
    mutable std::unordered_map<int, bool> OriginHasCrop;
    mutable std::unordered_map<std::string, std::vector<size_t>> ByOriginTransform;
    mutable std::unordered_set<std::string> AmbiguousOriginTransforms;
    mutable std::unordered_map<std::string, std::vector<size_t>> ByTransform;
    mutable std::unordered_set<std::string> AmbiguousTransforms;

    mutable std::map<std::pair<const void*, size_t>, std::unordered_map<std::int64_t, const ModuleImage*>> QueryImageMaps;

    const ModuleImage* ResolveQueryImage(std::int64_t explicitEid,
                                         int idx,
                                         const std::vector<ModuleImage>* images) const {
        if (images == nullptr || images->empty()) return nullptr;
        if (explicitEid > 0) {
            const std::pair<const void*, size_t> cacheKey(images->data(), images->size());
            auto itMap = QueryImageMaps.find(cacheKey);
            if (itMap == QueryImageMaps.end()) {
                std::unordered_map<std::int64_t, const ModuleImage*> idMap;
                idMap.reserve(images->size());
                for (const auto& img : *images) {
                    if (img.ImageId > 0) idMap[img.ImageId] = &img;
                }
                itMap = QueryImageMaps.emplace(cacheKey, std::move(idMap)).first;
            }
            auto itImg = itMap->second.find(explicitEid);
            return (itImg != itMap->second.end()) ? itImg->second : nullptr;
        }
        if (idx >= 0 && static_cast<size_t>(idx) < images->size()) {
            return &(*images)[static_cast<size_t>(idx)];
        }
        return nullptr;
    }

    void EnsureLegacyIndexes() const {
        if (LegacyBuilt) return;
        LegacyBuilt = true;
        for (size_t i = 0; i < OrderedEntries.size(); ++i) {
            const Json& entry = OrderedEntries[i];
            const int idx = ParseEntryIndex(entry, -1);
            if (idx >= 0) ByIndex[idx].push_back(i);
            const int oidx = ParseEntryOriginIndex(entry, -1);
            if (oidx >= 0) {
                ByOrigin[oidx].push_back(i);
                OriginCounts[oidx] += 1;
            }
            if (entry.contains("transform")) {
                const Json& tf = entry.at("transform");
                const std::string sig = SerializeTransformSignature(tf);
                if (!sig.empty()) {
                    HasSourceTransform = true;
                    if (oidx >= 0) {
                        if (HasEffectiveCrop(tf)) {
                            OriginHasCrop[oidx] = true;
                        }
                        const std::string otKey = MakeOriginTransformKey(oidx, sig);
                        if (AmbiguousOriginTransforms.find(otKey) == AmbiguousOriginTransforms.end()) {
                            auto itOt = ByOriginTransform.find(otKey);
                            if (itOt != ByOriginTransform.end()) {
                                ByOriginTransform.erase(itOt);
                                AmbiguousOriginTransforms.insert(otKey);
                            } else {
                                ByOriginTransform[otKey].push_back(i);
                            }
                        }
                    }
                    if (AmbiguousTransforms.find(sig) == AmbiguousTransforms.end()) {
                        auto itSig = ByTransform.find(sig);
                        if (itSig != ByTransform.end()) {
                            ByTransform.erase(itSig);
                            AmbiguousTransforms.insert(sig);
                        } else {
                            ByTransform[sig].push_back(i);
                        }
                    }
                }
            }
        }
    }

    std::vector<const Json*> CollectByIndices(const std::vector<size_t>& indices) const {
        std::vector<const Json*> out;
        out.reserve(indices.size());
        for (size_t i : indices) {
            if (i < OrderedEntries.size()) out.push_back(&OrderedEntries[i]);
        }
        return out;
    }

    std::vector<const Json*> MatchByKeys(std::int64_t imageId,
                                         std::int64_t targetId,
                                         std::int64_t parentId,
                                         const std::string& uid,
                                         int idx,
                                         int oidx,
                                         bool effectiveExplicitId,
                                         const Json* rawTransform,
                                         const ModuleImage* wrap) const {
        if (imageId > 0) {
            auto itId = ByImageId.find(imageId);
            if (itId != ByImageId.end()) return CollectByIndices(itId->second);
        }
        if (targetId > 0) {
            auto itTarget = ByTargetId.find(targetId);
            if (itTarget != ByTargetId.end()) return CollectByIndices(itTarget->second);
        }
        if (AllowParent && imageId > 0) {
            std::vector<std::int64_t> ancestors;
            if (RelationsPtr != nullptr) {
                ancestors = RelationsPtr->IterAncestorIds(imageId, parentId);
            } else if (parentId > 0) {
                ancestors.push_back(parentId);
            }
            for (std::int64_t aid : ancestors) {
                auto itAid = ByImageId.find(aid);
                if (itAid != ByImageId.end()) return CollectByIndices(itAid->second);
                const std::int64_t atid = ResolveCanonicalTargetId(RelationsPtr, aid);
                if (atid > 0) {
                    auto itAt = ByTargetId.find(atid);
                    if (itAt != ByTargetId.end()) return CollectByIndices(itAt->second);
                }
            }
        }
        if (!uid.empty()) {
            auto itUid = ByUniqueId.find(uid);
            if (itUid != ByUniqueId.end()) return CollectByIndices(itUid->second);
        }
        if ((HasExplicitImageIds && effectiveExplicitId) || !AllowLegacyFallback) {
            return {};
        }

        EnsureLegacyIndexes();
        if (HasSourceTransform) {
            std::string sig = (rawTransform != nullptr) ? SerializeTransformSignature(*rawTransform) : std::string();
            if (sig.empty() && wrap != nullptr) {
                sig = SerializeTransformSignature(wrap->TransformState);
            }
            if (!sig.empty()) {
                if (oidx >= 0) {
                    const std::string otKey = MakeOriginTransformKey(oidx, sig);
                    auto itOt = ByOriginTransform.find(otKey);
                    if (itOt != ByOriginTransform.end()) return CollectByIndices(itOt->second);
                    if (AmbiguousOriginTransforms.find(otKey) == AmbiguousOriginTransforms.end()) {
                        auto itCount = OriginCounts.find(oidx);
                        auto itCrop = OriginHasCrop.find(oidx);
                        const bool hasCrop = (itCrop != OriginHasCrop.end() && itCrop->second);
                        if (AllowParent && itCount != OriginCounts.end() && itCount->second == 1 && !hasCrop) {
                            auto itO = ByOrigin.find(oidx);
                            if (itO != ByOrigin.end()) return CollectByIndices(itO->second);
                        }
                        return {};
                    }
                } else {
                    auto itSig = ByTransform.find(sig);
                    if (itSig != ByTransform.end()) return CollectByIndices(itSig->second);
                    if (AmbiguousTransforms.find(sig) == AmbiguousTransforms.end()) {
                        return {};
                    }
                }
            }
        }

        if (idx >= 0) {
            auto itIdx = ByIndex.find(idx);
            if (itIdx != ByIndex.end()) return CollectByIndices(itIdx->second);
        }
        if (oidx >= 0) {
            auto itO = ByOrigin.find(oidx);
            if (itO != ByOrigin.end()) return CollectByIndices(itO->second);
        }
        return {};
    }

    static std::string PickTop1FromMatches(const std::vector<const Json*>& matches) {
        for (const Json* entry : matches) {
            if (entry == nullptr) continue;
            const std::string label = ExtractTop1Category(*entry);
            if (!label.empty()) return label;
        }
        return std::string();
    }
};

} // namespace flow
} // namespace dlcv_infer
