#pragma once

#include <climits>
#include <string>
#include <vector>

#include "flow/FlowTypes.h"

namespace dlcv_infer {
namespace flow {

struct FlowResultItem final {
    int CategoryId = 0;
    std::string CategoryName;
    double Score = 0.0;
    Json Bbox = Json::array();
    Json Metadata = Json::object();
    Json MaskRle = Json::object();
    Json Poly = Json::array();
    Json Extra = Json::object();

    Json ToJson() const & {
        Json out = Json::object();
        out["category_id"] = CategoryId;
        out["category_name"] = CategoryName;
        out["score"] = Score;
        if (Bbox.is_array()) out["bbox"] = Bbox;
        if (Metadata.is_object() && !Metadata.empty()) out["metadata"] = Metadata;
        if (MaskRle.is_object() && !MaskRle.empty()) out["mask_rle"] = MaskRle;
        if (Poly.is_array() && !Poly.empty()) out["poly"] = Poly;
        if (Extra.is_object()) {
            for (auto it = Extra.begin(); it != Extra.end(); ++it) {
                if (out.contains(it.key())) continue;
                out[it.key()] = it.value();
            }
        }
        return out;
    }

    Json ToJson() && {
        Json out = Json::object();
        out["category_id"] = CategoryId;
        out["category_name"] = std::move(CategoryName);
        out["score"] = Score;
        if (Bbox.is_array()) out["bbox"] = std::move(Bbox);
        if (Metadata.is_object() && !Metadata.empty()) out["metadata"] = std::move(Metadata);
        if (MaskRle.is_object() && !MaskRle.empty()) out["mask_rle"] = std::move(MaskRle);
        if (Poly.is_array() && !Poly.empty()) out["poly"] = std::move(Poly);
        if (Extra.is_object()) {
            for (auto it = Extra.begin(); it != Extra.end(); ++it) {
                if (out.contains(it.key())) continue;
                out[it.key()] = std::move(it.value());
            }
        }
        return out;
    }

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
        Json out = Json::object();
        if (PerImageResults.size() <= 1) {
            out["result_list"] = PerImageResults.empty()
                ? Json::array() : FlowResultItemsToJsonArray(PerImageResults[0]);
            if (!PerImageStatuses.empty() && !PerImageStatuses[0].ExtraInfo.empty())
                out["extra_info"] = PerImageStatuses[0].ExtraInfo;
            if (!PerImageStatuses.empty() && PerImageStatuses[0].HasOk) {
                out["ok"] = PerImageStatuses[0].Ok;
                const Json& reason = PerImageStatuses[0].Reason;
                out["reason"] = reason.is_null() || (reason.is_array() && reason.empty())
                    ? Json() : reason;
            }
            return out;
        }

        Json batch = Json::array();
        auto& batchVec = batch.get_ref<Json::array_t&>();
        batchVec.reserve(PerImageResults.size());
        for (size_t i = 0; i < PerImageResults.size(); ++i) {
            Json one = Json::object({ {"result_list", FlowResultItemsToJsonArray(PerImageResults[i])} });
            if (i < PerImageStatuses.size() && !PerImageStatuses[i].ExtraInfo.empty())
                one["extra_info"] = PerImageStatuses[i].ExtraInfo;
            if (i < PerImageStatuses.size() && PerImageStatuses[i].HasOk) {
                one["ok"] = PerImageStatuses[i].Ok;
                one["reason"] = PerImageStatuses[i].Reason.is_array() && !PerImageStatuses[i].Reason.empty()
                    ? PerImageStatuses[i].Reason : Json();
            }
            batchVec.push_back(std::move(one));
        }
        out["result_list"] = std::move(batch);
        return out;
    }

    Json ToFlowRootJson() && {
        Json out = Json::object();
        if (PerImageResults.size() <= 1) {
            out["result_list"] = PerImageResults.empty()
                ? Json::array() : FlowResultItemsToJsonArray(std::move(PerImageResults[0]));
            if (!PerImageStatuses.empty() && !PerImageStatuses[0].ExtraInfo.empty())
                out["extra_info"] = std::move(PerImageStatuses[0].ExtraInfo);
            if (!PerImageStatuses.empty() && PerImageStatuses[0].HasOk) {
                out["ok"] = PerImageStatuses[0].Ok;
                Json& reason = PerImageStatuses[0].Reason;
                out["reason"] = reason.is_null() || (reason.is_array() && reason.empty())
                    ? Json() : std::move(reason);
            }
            return out;
        }

        Json batch = Json::array();
        auto& batchVec = batch.get_ref<Json::array_t&>();
        batchVec.reserve(PerImageResults.size());
        for (size_t i = 0; i < PerImageResults.size(); ++i) {
            Json one = Json::object({ {"result_list", FlowResultItemsToJsonArray(std::move(PerImageResults[i]))} });
            if (i < PerImageStatuses.size() && !PerImageStatuses[i].ExtraInfo.empty())
                one["extra_info"] = std::move(PerImageStatuses[i].ExtraInfo);
            if (i < PerImageStatuses.size() && PerImageStatuses[i].HasOk) {
                one["ok"] = PerImageStatuses[i].Ok;
                one["reason"] = PerImageStatuses[i].Reason.is_array() && !PerImageStatuses[i].Reason.empty()
                    ? std::move(PerImageStatuses[i].Reason) : Json();
            }
            batchVec.push_back(std::move(one));
        }
        out["result_list"] = std::move(batch);
        return out;
    }
};

} // namespace flow
} // namespace dlcv_infer

