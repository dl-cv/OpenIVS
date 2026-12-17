#pragma once

#include <climits>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>
#include <type_traits>
#include <unordered_map>
#include <utility>
#include <vector>

#include "flow/FlowTypes.h"

namespace dlcv_infer {
namespace flow {

namespace detail {

template <typename T>
inline const T& ForwardField(const T& v, std::false_type) noexcept {
    return v;
}

template <typename T>
inline T&& ForwardField(T& v, std::true_type) noexcept {
    return std::move(v);
}

} // namespace detail

struct FlowResultItem final {
    int CategoryId = 0;
    std::string CategoryName;
    double Score = 0.0;
    Json Bbox = Json::array();
    Json Metadata = Json::object();
    Json MaskRle = Json::object();
    Json Poly = Json::array();
    Json Extra = Json::object();
    // 内部去重用掩膜身份键（with_mask=false 省略 mask_rle/poly 时仍用于区分同框异掩膜目标，不输出到 JSON）
    std::string InternalMaskIdentity;

    Json ToJson() const & {
        return ToJsonImpl(*this);
    }

    Json ToJson() && {
        return ToJsonImpl(std::move(*this));
    }

private:
    template <typename Self>
    static Json ToJsonImpl(Self&& self) {
        using IsMove = std::integral_constant<bool, !std::is_lvalue_reference<Self>::value>;
        Json out = Json::object();
        out["category_id"] = self.CategoryId;
        out["category_name"] = detail::ForwardField(self.CategoryName, IsMove{});
        out["score"] = self.Score;
        if (self.Bbox.is_array()) out["bbox"] = detail::ForwardField(self.Bbox, IsMove{});
        if (self.Metadata.is_object() && !self.Metadata.empty()) {
            out["metadata"] = detail::ForwardField(self.Metadata, IsMove{});
        }
        if (self.MaskRle.is_object() && !self.MaskRle.empty()) {
            out["mask_rle"] = detail::ForwardField(self.MaskRle, IsMove{});
        }
        if (self.Poly.is_array() && !self.Poly.empty()) {
            out["poly"] = detail::ForwardField(self.Poly, IsMove{});
        }
        if (self.Extra.is_object()) {
            for (auto it = self.Extra.begin(); it != self.Extra.end(); ++it) {
                if (out.contains(it.key())) continue;
                out[it.key()] = detail::ForwardField(it.value(), IsMove{});
            }
        }
        return out;
    }

public:

    static FlowResultItem FromJson(const Json& src) {
        FlowResultItem out;
        if (!src.is_object()) return out;
        try { out.CategoryId = src.value("category_id", 0); } catch (...) { out.CategoryId = 0; }
        try { out.CategoryName = src.value("category_name", std::string()); } catch (...) { out.CategoryName.clear(); }
        try { out.Score = src.value("score", 0.0); } catch (...) { out.Score = 0.0; }
        try {
            if (src.contains("bbox") && src.at("bbox").is_array()) {
                out.Bbox = src.at("bbox");
            }
        } catch (...) {}
        try {
            if (src.contains("metadata") && src.at("metadata").is_object()) {
                out.Metadata = src.at("metadata");
            }
        } catch (...) {}
        try {
            if (src.contains("mask_rle") && src.at("mask_rle").is_object()) {
                out.MaskRle = src.at("mask_rle");
            }
        } catch (...) {}
        try {
            if (src.contains("poly") && src.at("poly").is_array()) {
                out.Poly = src.at("poly");
            }
        } catch (...) {}

        out.Extra = Json::object();
        for (auto it = src.begin(); it != src.end(); ++it) {
            const std::string& k = it.key();
            if (k == "category_id" || k == "category_name" || k == "score" ||
                k == "bbox" || k == "metadata" || k == "mask_rle" || k == "poly") {
                continue;
            }
            out.Extra[k] = it.value();
        }
        return out;
    }
};

inline Json FlowResultItemsToJsonArray(const std::vector<FlowResultItem>& items) {
    Json arr = Json::array();
    auto& vec = arr.get_ref<Json::array_t&>();
    vec.reserve(items.size());
    for (const auto& item : items) {
        vec.push_back(item.ToJson());
    }
    return arr;
}

inline Json FlowResultItemsToJsonArray(std::vector<FlowResultItem>&& items) {
    Json arr = Json::array();
    auto& vec = arr.get_ref<Json::array_t&>();
    vec.reserve(items.size());
    for (auto& item : items) {
        vec.push_back(std::move(item).ToJson());
    }
    return arr;
}

struct FlowByImageEntry final {
    int OriginIndex = -1;
    int OriginalWidth = 0;
    int OriginalHeight = 0;
    std::vector<FlowResultItem> Results;
    bool HasOk = false;
    bool Ok = false;
    Json Reason;
    Json ExtraInfo = Json::object();

    Json ToJson() const {
        Json out = Json::object();
        out["origin_index"] = OriginIndex;
        out["original_size"] = Json::array({ OriginalWidth, OriginalHeight });
        out["results"] = FlowResultItemsToJsonArray(Results);
        if (ExtraInfo.is_object() && !ExtraInfo.empty()) out["extra_info"] = ExtraInfo;
        if (HasOk) {
            out["ok"] = Ok;
            out["reason"] = Reason.is_null() || (Reason.is_array() && Reason.empty())
                ? Json() : Reason;
        }
        return out;
    }

    static FlowByImageEntry FromJson(const Json& src) {
        FlowByImageEntry out;
        if (!src.is_object()) return out;
        if (src.contains("extra_info") && src.at("extra_info").is_object()) out.ExtraInfo = src.at("extra_info");
        try { out.OriginIndex = src.value("origin_index", -1); } catch (...) { out.OriginIndex = -1; }
        try {
            if (src.contains("original_size") && src.at("original_size").is_array() && src.at("original_size").size() >= 2) {
                out.OriginalWidth = src.at("original_size").at(0).get<int>();
                out.OriginalHeight = src.at("original_size").at(1).get<int>();
            }
        } catch (...) {
            out.OriginalWidth = 0;
            out.OriginalHeight = 0;
        }
        try {
            if (src.contains("results") && src.at("results").is_array()) {
                const auto& resultsArr = src.at("results");
                out.Results.reserve(resultsArr.size());
                for (const auto& one : resultsArr) {
                    out.Results.push_back(FlowResultItem::FromJson(one));
                }
            }
        } catch (...) {}
        try {
            if (src.contains("ok") && src.at("ok").is_boolean()) {
                out.HasOk = true;
                out.Ok = src.at("ok").get<bool>();
                out.Reason = src.contains("reason") ? src.at("reason") : Json();
            }
        } catch (...) {}
        return out;
    }
};

struct FlowFrontendPayload final {
    std::vector<FlowByImageEntry> ByImage;

    Json ToJson() const {
        Json byImage = Json::array();
        for (const auto& entry : ByImage) {
            byImage.push_back(entry.ToJson());
        }
        return Json::object({ {"by_image", byImage} });
    }

    static FlowFrontendPayload FromJson(const Json& src) {
        FlowFrontendPayload out;
        if (!src.is_object()) return out;
        try {
            if (src.contains("by_image") && src.at("by_image").is_array()) {
                for (const auto& item : src.at("by_image")) {
                    out.ByImage.push_back(FlowByImageEntry::FromJson(item));
                }
            }
        } catch (...) {}
        return out;
    }
};

struct FlowFrontendByNodePayload final {
    int NodeOrder = INT_MAX;
    int FallbackOrder = 0;
    FlowFrontendPayload Payload;
};

struct FlowInspectionStatus final {
    bool HasOk = false;
    bool Ok = false;
    Json Reason;
    Json ExtraInfo = Json::object();
};

struct FlowBatchResult final {
    std::vector<std::vector<FlowResultItem>> PerImageResults;
    std::vector<FlowInspectionStatus> PerImageStatuses;

    Json ToFlowRootJson() const & {
        return ToFlowRootJsonImpl(*this);
    }

    Json ToFlowRootJson() && {
        return ToFlowRootJsonImpl(std::move(*this));
    }

private:
    template <typename Self>
    static Json ToFlowRootJsonImpl(Self&& self) {
        using IsMove = std::integral_constant<bool, !std::is_lvalue_reference<Self>::value>;
        Json out = Json::object();
        if (self.PerImageResults.size() <= 1) {
            out["result_list"] = self.PerImageResults.empty()
                ? Json::array()
                : FlowResultItemsToJsonArray(detail::ForwardField(self.PerImageResults[0], IsMove{}));
            if (!self.PerImageStatuses.empty() && !self.PerImageStatuses[0].ExtraInfo.empty()) {
                out["extra_info"] = detail::ForwardField(self.PerImageStatuses[0].ExtraInfo, IsMove{});
            }
            if (!self.PerImageStatuses.empty() && self.PerImageStatuses[0].HasOk) {
                out["ok"] = self.PerImageStatuses[0].Ok;
                auto& reason = self.PerImageStatuses[0].Reason;
                out["reason"] = reason.is_null() || (reason.is_array() && reason.empty())
                    ? Json()
                    : Json(detail::ForwardField(reason, IsMove{}));
            }
            return out;
        }

        Json batch = Json::array();
        auto& batchVec = batch.get_ref<Json::array_t&>();
        batchVec.reserve(self.PerImageResults.size());
        for (size_t i = 0; i < self.PerImageResults.size(); ++i) {
            Json one = Json::object({
                {"result_list", FlowResultItemsToJsonArray(detail::ForwardField(self.PerImageResults[i], IsMove{}))}
            });
            if (i < self.PerImageStatuses.size() && !self.PerImageStatuses[i].ExtraInfo.empty()) {
                one["extra_info"] = detail::ForwardField(self.PerImageStatuses[i].ExtraInfo, IsMove{});
            }
            if (i < self.PerImageStatuses.size() && self.PerImageStatuses[i].HasOk) {
                one["ok"] = self.PerImageStatuses[i].Ok;
                auto& reason = self.PerImageStatuses[i].Reason;
                one["reason"] = reason.is_array() && !reason.empty()
                    ? Json(detail::ForwardField(reason, IsMove{}))
                    : Json();
            }
            batchVec.push_back(std::move(one));
        }
        out["result_list"] = std::move(batch);
        return out;
    }
};

namespace detail {

inline bool IsValidUtf8(const std::string& s) {
    const unsigned char* p = reinterpret_cast<const unsigned char*>(s.data());
    const size_t n = s.size();
    size_t i = 0;
    while (i < n) {
        const unsigned char b0 = p[i];
        if (b0 < 0x80) {
            ++i;
            continue;
        }
        if (b0 >= 0xC2 && b0 <= 0xDF) {
            if (i + 1 >= n) return false;
            const unsigned char b1 = p[i + 1];
            if ((b1 & 0xC0) != 0x80) return false;
            i += 2;
        } else if (b0 >= 0xE0 && b0 <= 0xEF) {
            if (i + 2 >= n) return false;
            const unsigned char b1 = p[i + 1];
            const unsigned char b2 = p[i + 2];
            if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80) return false;
            if (b0 == 0xE0 && b1 < 0xA0) return false;
            if (b0 == 0xED && b1 >= 0xA0) return false;
            i += 3;
        } else if (b0 >= 0xF0 && b0 <= 0xF4) {
            if (i + 3 >= n) return false;
            const unsigned char b1 = p[i + 1];
            const unsigned char b2 = p[i + 2];
            const unsigned char b3 = p[i + 3];
            if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80 || (b3 & 0xC0) != 0x80) return false;
            if (b0 == 0xF0 && b1 < 0x90) return false;
            if (b0 == 0xF4 && b1 > 0x8F) return false;
            i += 4;
        } else {
            return false;
        }
    }
    return true;
}

inline bool IsJsonValidUtf8(const Json& v) {
    if (v.is_string()) {
        return IsValidUtf8(v.get_ref<const std::string&>());
    }
    if (v.is_array()) {
        for (const auto& elem : v) {
            if (!IsJsonValidUtf8(elem)) return false;
        }
        return true;
    }
    if (v.is_object()) {
        for (auto it = v.begin(); it != v.end(); ++it) {
            if (!IsValidUtf8(it.key()) || !IsJsonValidUtf8(it.value())) return false;
        }
        return true;
    }
    return true;
}

inline void HashCombine(std::uint64_t& seed, std::uint64_t value) {
    seed ^= value + 0x9e3779b97f4a7c15ULL + (seed << 6) + (seed >> 2);
}

inline void HashBytes(std::uint64_t& seed, const void* data, size_t size) {
    const auto* bytes = static_cast<const unsigned char*>(data);
    std::uint64_t h = 1469598103934665603ULL;
    for (size_t i = 0; i < size; ++i) {
        h ^= static_cast<std::uint64_t>(bytes[i]);
        h *= 1099511628211ULL;
    }
    HashCombine(seed, h);
}

inline bool IsJsonNullOrNonFiniteFloat(const Json& v) {
    return v.is_null() || (v.is_number_float() && !std::isfinite(v.get<double>()));
}

inline std::uint64_t DoubleToBits(double val) {
    std::uint64_t bits = 0;
    static_assert(sizeof(bits) == sizeof(val), "double size mismatch");
    std::memcpy(&bits, &val, sizeof(bits));
    return bits;
}

inline bool DoubleBitEqual(double a, double b) {
    return DoubleToBits(a) == DoubleToBits(b);
}

inline void HashFiniteDoubleValue(std::uint64_t& seed, double val) {
    if (!std::isfinite(val)) {
        HashCombine(seed, 0x01ULL);
        return;
    }
    HashCombine(seed, 0x13ULL);
    HashCombine(seed, DoubleToBits(val));
}

inline void HashJsonValue(std::uint64_t& seed, const Json& v) {
    if (IsJsonNullOrNonFiniteFloat(v)) {
        HashCombine(seed, 0x01ULL);
    } else if (v.is_boolean()) {
        HashCombine(seed, v.get<bool>() ? 0x02ULL : 0x03ULL);
    } else if (v.is_number_unsigned()) {
        const std::uint64_t uv = v.get<std::uint64_t>();
        if (uv <= static_cast<std::uint64_t>((std::numeric_limits<std::int64_t>::max)())) {
            HashCombine(seed, 0x10ULL);
            HashCombine(seed, uv);
        } else {
            HashCombine(seed, 0x11ULL);
            HashCombine(seed, uv);
        }
    } else if (v.is_number_integer()) {
        const std::int64_t iv = v.get<std::int64_t>();
        if (iv >= 0) {
            HashCombine(seed, 0x10ULL);
            HashCombine(seed, static_cast<std::uint64_t>(iv));
        } else {
            HashCombine(seed, 0x12ULL);
            HashCombine(seed, static_cast<std::uint64_t>(iv));
        }
    } else if (v.is_number_float()) {
        HashFiniteDoubleValue(seed, v.get<double>());
    } else if (v.is_string()) {
        const std::string& s = v.get_ref<const std::string&>();
        HashCombine(seed, 0x04ULL);
        HashBytes(seed, s.data(), s.size());
    } else if (v.is_array()) {
        HashCombine(seed, 0x05ULL);
        HashCombine(seed, static_cast<std::uint64_t>(v.size()));
        for (const auto& elem : v) {
            HashJsonValue(seed, elem);
        }
    } else if (v.is_object()) {
        HashCombine(seed, 0x06ULL);
        HashCombine(seed, static_cast<std::uint64_t>(v.size()));
        for (auto it = v.begin(); it != v.end(); ++it) {
            HashBytes(seed, it.key().data(), it.key().size());
            HashJsonValue(seed, it.value());
        }
    }
}

inline bool AreJsonValuesDumpEqual(const Json& a, const Json& b) {
    const bool aNull = IsJsonNullOrNonFiniteFloat(a);
    const bool bNull = IsJsonNullOrNonFiniteFloat(b);
    if (aNull || bNull) return aNull && bNull;

    if (a.is_boolean() || b.is_boolean()) {
        return a.is_boolean() && b.is_boolean() && (a.get<bool>() == b.get<bool>());
    }
    if (a.is_number_float() || b.is_number_float()) {
        return a.is_number_float() && b.is_number_float() && DoubleBitEqual(a.get<double>(), b.get<double>());
    }
    const bool aUnsigned = a.is_number_unsigned();
    const bool bUnsigned = b.is_number_unsigned();
    const bool aSigned = !aUnsigned && a.is_number_integer();
    const bool bSigned = !bUnsigned && b.is_number_integer();
    if (aUnsigned || aSigned || bUnsigned || bSigned) {
        if (!(aUnsigned || aSigned) || !(bUnsigned || bSigned)) return false;
        if (aUnsigned && bUnsigned) return a.get<std::uint64_t>() == b.get<std::uint64_t>();
        if (aSigned && bSigned) return a.get<std::int64_t>() == b.get<std::int64_t>();
        if (aUnsigned) {
            const std::int64_t bi = b.get<std::int64_t>();
            return bi >= 0 && a.get<std::uint64_t>() == static_cast<std::uint64_t>(bi);
        }
        const std::int64_t ai = a.get<std::int64_t>();
        return ai >= 0 && static_cast<std::uint64_t>(ai) == b.get<std::uint64_t>();
    }
    if (a.is_string() || b.is_string()) {
        return a.is_string() && b.is_string() &&
               a.get_ref<const std::string&>() == b.get_ref<const std::string&>();
    }
    if (a.is_array() || b.is_array()) {
        if (!a.is_array() || !b.is_array() || a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i) {
            if (!AreJsonValuesDumpEqual(a[i], b[i])) return false;
        }
        return true;
    }
    if (a.is_object() || b.is_object()) {
        if (!a.is_object() || !b.is_object() || a.size() != b.size()) return false;
        for (auto it = a.begin(); it != a.end(); ++it) {
            const auto bIt = b.find(it.key());
            if (bIt == b.end() || !AreJsonValuesDumpEqual(it.value(), *bIt)) return false;
        }
        return true;
    }
    return a == b;
}

inline bool IsStandardTopLevelKey(const std::string& key) {
    return key == "category_id" || key == "category_name" || key == "score" ||
           key == "bbox" || key == "metadata" || key == "mask_rle" || key == "poly";
}

inline const Json* FindExtraKey(const FlowResultItem& item, const char* key) {
    if (!item.Extra.is_object()) return nullptr;
    const auto it = item.Extra.find(key);
    return (it != item.Extra.end()) ? &(*it) : nullptr;
}

inline const Json* EffectiveBboxField(const FlowResultItem& item) {
    if (item.Bbox.is_array()) return &item.Bbox;
    return FindExtraKey(item, "bbox");
}

inline const Json* EffectiveMetadataField(const FlowResultItem& item) {
    if (item.Metadata.is_object() && !item.Metadata.empty()) return &item.Metadata;
    return FindExtraKey(item, "metadata");
}

inline const Json* EffectiveMaskRleField(const FlowResultItem& item) {
    if (item.MaskRle.is_object() && !item.MaskRle.empty()) return &item.MaskRle;
    return FindExtraKey(item, "mask_rle");
}

inline const Json* EffectivePolyField(const FlowResultItem& item) {
    if (item.Poly.is_array() && !item.Poly.empty()) return &item.Poly;
    return FindExtraKey(item, "poly");
}

inline bool CanDedupFlowResultItem(const FlowResultItem& item) {
    if (!IsValidUtf8(item.CategoryName)) return false;
    if (const Json* p = EffectiveBboxField(item)) {
        if (!IsJsonValidUtf8(*p)) return false;
    }
    if (const Json* p = EffectiveMetadataField(item)) {
        if (!IsJsonValidUtf8(*p)) return false;
    }
    if (const Json* p = EffectiveMaskRleField(item)) {
        if (!IsJsonValidUtf8(*p)) return false;
    }
    if (const Json* p = EffectivePolyField(item)) {
        if (!IsJsonValidUtf8(*p)) return false;
    }
    if (item.Extra.is_object() && !item.Extra.empty()) {
        for (auto it = item.Extra.begin(); it != item.Extra.end(); ++it) {
            if (IsStandardTopLevelKey(it.key())) continue;
            if (!IsValidUtf8(it.key()) || !IsJsonValidUtf8(it.value())) return false;
        }
    }
    return true;
}

} // namespace detail

inline std::uint64_t HashFlowResultItem(const FlowResultItem& item) {
    std::uint64_t h = 0x517cc1b727220a95ULL;
    detail::HashCombine(h, static_cast<std::uint64_t>(item.CategoryId));
    detail::HashBytes(h, item.CategoryName.data(), item.CategoryName.size());
    detail::HashFiniteDoubleValue(h, item.Score);
    if (const Json* p = detail::EffectiveBboxField(item)) {
        detail::HashCombine(h, 0xA1ULL);
        detail::HashJsonValue(h, *p);
    }
    if (const Json* p = detail::EffectiveMetadataField(item)) {
        detail::HashCombine(h, 0xA2ULL);
        detail::HashJsonValue(h, *p);
    }
    if (const Json* p = detail::EffectiveMaskRleField(item)) {
        detail::HashCombine(h, 0xA3ULL);
        detail::HashJsonValue(h, *p);
    }
    if (const Json* p = detail::EffectivePolyField(item)) {
        detail::HashCombine(h, 0xA4ULL);
        detail::HashJsonValue(h, *p);
    }
    if (!item.InternalMaskIdentity.empty()) {
        detail::HashCombine(h, 0xA6ULL);
        detail::HashBytes(h, item.InternalMaskIdentity.data(), item.InternalMaskIdentity.size());
    }
    if (item.Extra.is_object() && !item.Extra.empty()) {
        bool hasEffectiveExtra = false;
        for (auto it = item.Extra.begin(); it != item.Extra.end(); ++it) {
            if (detail::IsStandardTopLevelKey(it.key())) continue;
            if (!hasEffectiveExtra) {
                detail::HashCombine(h, 0xA5ULL);
                hasEffectiveExtra = true;
            }
            detail::HashBytes(h, it.key().data(), it.key().size());
            detail::HashJsonValue(h, it.value());
        }
    }
    return h;
}

inline bool AreFlowResultItemsEqual(const FlowResultItem& a, const FlowResultItem& b) {
    if (a.CategoryId != b.CategoryId || a.CategoryName != b.CategoryName) return false;
    const bool aScoreFinite = std::isfinite(a.Score);
    const bool bScoreFinite = std::isfinite(b.Score);
    if (!aScoreFinite || !bScoreFinite) {
        if (aScoreFinite != bScoreFinite) return false;
    } else if (!detail::DoubleBitEqual(a.Score, b.Score)) {
        return false;
    }

    if (a.InternalMaskIdentity != b.InternalMaskIdentity) return false;

    const auto eqEffective = [](const Json* pa, const Json* pb) -> bool {
        if ((pa != nullptr) != (pb != nullptr)) return false;
        return pa == nullptr || detail::AreJsonValuesDumpEqual(*pa, *pb);
    };
    if (!eqEffective(detail::EffectiveBboxField(a), detail::EffectiveBboxField(b))) return false;
    if (!eqEffective(detail::EffectiveMetadataField(a), detail::EffectiveMetadataField(b))) return false;
    if (!eqEffective(detail::EffectiveMaskRleField(a), detail::EffectiveMaskRleField(b))) return false;
    if (!eqEffective(detail::EffectivePolyField(a), detail::EffectivePolyField(b))) return false;

    const bool aHasExtra = a.Extra.is_object() && !a.Extra.empty();
    const bool bHasExtra = b.Extra.is_object() && !b.Extra.empty();
    if (!aHasExtra && !bHasExtra) return true;

    size_t aEffectiveCount = 0;
    if (aHasExtra) {
        for (auto it = a.Extra.begin(); it != a.Extra.end(); ++it) {
            if (detail::IsStandardTopLevelKey(it.key())) continue;
            ++aEffectiveCount;
            if (!bHasExtra) return false;
            const auto bIt = b.Extra.find(it.key());
            if (bIt == b.Extra.end() || !detail::AreJsonValuesDumpEqual(*bIt, it.value())) {
                return false;
            }
        }
    }
    size_t bEffectiveCount = 0;
    if (bHasExtra) {
        for (auto it = b.Extra.begin(); it != b.Extra.end(); ++it) {
            if (!detail::IsStandardTopLevelKey(it.key())) ++bEffectiveCount;
        }
    }
    return aEffectiveCount == bEffectiveCount;
}

struct FlowResultDedupIndex final {
    static constexpr size_t kInvalidIdx = static_cast<size_t>(-1);
    std::unordered_map<std::uint64_t, size_t> HeadByHash;
    std::vector<size_t> NextSameHash;

    bool TryAppendUnique(std::vector<FlowResultItem>& target, FlowResultItem item) {
        if (!detail::CanDedupFlowResultItem(item)) {
            target.push_back(std::move(item));
            NextSameHash.push_back(kInvalidIdx);
            return true;
        }
        const std::uint64_t h = HashFlowResultItem(item);
        const auto itHead = HeadByHash.find(h);
        if (itHead != HeadByHash.end()) {
            size_t idx = itHead->second;
            while (idx != kInvalidIdx) {
                if (AreFlowResultItemsEqual(target[idx], item)) {
                    return false;
                }
                idx = NextSameHash[idx];
            }
        }
        const size_t newIdx = target.size();
        target.push_back(std::move(item));
        NextSameHash.push_back(itHead != HeadByHash.end() ? itHead->second : kInvalidIdx);
        HeadByHash[h] = newIdx;
        return true;
    }
};

} // namespace flow
} // namespace dlcv_infer

