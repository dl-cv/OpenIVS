#pragma once

#include <set>
#include <typeinfo>
#include "flow/GraphExecutor.h"
#include "ModelModules.h"
#include "ClsRescalePadSpec.h"

namespace dlcv_infer { namespace flow { namespace detail {

// 一个节点的一次执行共用同一策略。旧模型重试只改变推理参数，不改变输出约定。
struct ModelMaskInference {
    bool includeMask;
    bool inferWithMask;
    bool& forceInferMask;
    std::shared_ptr<FlowMaskPolicy> deferred;
    bool contour = false;

    template<class ReadInfo>
    ModelMaskInference(const std::type_info& type, int nodeId, ExecutionContext* context,
                       bool nodeMask, bool& force, ReadInfo readInfo)
        : forceInferMask(force) {
        const bool instance = type == typeid(InstanceSegModelModule);
        auto policy = context ? context->Get<std::shared_ptr<FlowMaskPolicy>>("flow_mask_policy") : nullptr;
        auto need = FlowMaskPolicy::Preserve;
        if (policy) {
            auto it = policy->Models.find(nodeId);
            need = it == policy->Models.end() ? FlowMaskPolicy::Required : it->second;
        } else if (instance && context && !FlowMaskPolicy::ShouldEmitMask(context->Get<Json>("infer_params"))) {
            need = FlowMaskPolicy::Skip;
        }

        if (instance) {
            includeMask = need == FlowMaskPolicy::Required || (nodeMask && need == FlowMaskPolicy::Preserve);
        } else {
            includeMask = nodeMask && need != FlowMaskPolicy::Skip;
            if (need == FlowMaskPolicy::DedupOnly) deferred = policy;
        }

        contour = policy && policy->ContourMaskProducers.count(nodeId) && need == FlowMaskPolicy::Required;
        if (contour) deferred = policy;
        inferWithMask = includeMask || force || !CanOmitInferMask(type, readInfo);
    }

    template<class ReadInfo>
    static bool CanOmitInferMask(const std::type_info& type, ReadInfo readInfo) {
        if (type == typeid(InstanceSegModelModule)) return true;
        if (type != typeid(DetModelModule) && type != typeid(RotatedBBoxModelModule)) return false;
        static const std::set<std::string> box = {"目标检测", "旋转框检测", "det", "detection", "rotated_bbox", "rotated_det"};
        return box.count(ClsRescalePadSpec::ReadTaskType(readInfo())) > 0;
    }

    void PrepareParams(const Json& base, int batch, Json& params, int& cachedBatch) const {
        if (cachedBatch != batch || params.at("with_mask") != inferWithMask) {
            params = base;
            params["batch_size"] = batch;
            params["with_mask"] = inferWithMask;
            cachedBatch = batch;
        }
    }

    static bool NeedsMaskFallback(const std::vector<SampleResult>& samples) {
        for (const auto& sample : samples) {
            for (const auto& o : sample.results) {
                if (o.area <= 0 || !o.withBbox || o.bbox.size() < 4 || o.bbox[2] <= 0 || o.bbox[3] <= 0)
                    return true;
            }
        }
        return false;
    }

    template<class ModelType, class AddTiming>
    Result Infer(ModelType& model, const std::vector<cv::Mat>& images, Json& params,
                 bool single, AddTiming addTiming) {
        Json singleParams;
        if (single) {
            singleParams = params;
            singleParams["batch_size"] = 1;
        }
        Json& request = single ? singleParams : params;
        auto res = model.InferBatchPreservingOriginalMask(images, request);
        addTiming();
        if (!inferWithMask && NeedsMaskFallback(res.sampleResults)) {
            res.sampleResults.clear();
            forceInferMask = inferWithMask = true;
            params["with_mask"] = true;
            if (single) request["with_mask"] = true;
            res = model.InferBatchPreservingOriginalMask(images, request);
            addTiming();
        }
        return res;
    }

    Json ConvertSampleResultToLocalSamples(SampleResult& sr, bool restored = false) const {
        Json list = Json::array();
        list.get_ref<Json::array_t&>().reserve(sr.results.size());
        std::unordered_map<std::string, std::string> categoryNameCache;
        categoryNameCache.reserve(16);
        for (auto& obj : sr.results) {
            Json o = Json::object();
            o["category_id"] = obj.categoryId;
            // dlcv_infer::Model 侧把 categoryName 从 UTF-8 转为 GBK 了；FlowGraph 内统一使用 UTF-8
            auto itCachedName = categoryNameCache.find(obj.categoryName);
            if (itCachedName == categoryNameCache.end()) {
                const std::string utf8Name = dlcv_infer::convertGbkToUtf8(obj.categoryName);
                itCachedName = categoryNameCache.emplace(obj.categoryName, utf8Name).first;
            }
            o["category_name"] = itCachedName->second;
            o["score"] = obj.score;
            o["area"] = obj.area;
            o["bbox"] = obj.bbox;
            o["with_bbox"] = obj.withBbox;
            const bool withMask = includeMask && obj.withMask;
            o["with_angle"] = obj.withAngle;
            o["angle"] = obj.withAngle ? obj.angle : -100.0;
            if (obj.extraInfo.is_object() && !obj.extraInfo.empty()) {
                o["extra_info"] = obj.extraInfo;
            }

            size_t deferredIndex = 0;
            if (withMask && !obj.mask.empty()) {
                if (contour && !restored && obj.mask.type() == CV_8UC1) {
                    const auto values = FixedStretchResizeSpec::ClassifyMask(obj.mask);
                    if (values != FixedStretchResizeSpec::MaskValues::Binary) {
                        cv::Mat binary;
                        cv::threshold(obj.mask, binary, values == FixedStretchResizeSpec::MaskValues::Unit ? 0 : 127,
                                      255, cv::THRESH_BINARY);
                        obj.mask = std::move(binary);
                    }
                }
                if (deferred && (!contour || obj.mask.type() == CV_8UC1) && deferred->TryDefer(obj.mask, deferredIndex)) {
                    o["_flow_mask_index"] = deferredIndex;
                    o["with_mask"] = contour;
                } else {
                    o["with_mask"] = withMask;
                    o["mask_rle"] = MatToMaskInfo(obj.mask);
                }
            } else {
                o["with_mask"] = withMask && (!deferred || contour);
            }
            obj.mask.release();
            list.push_back(std::move(o));
        }
        return list;
    }
};

}}} // namespace dlcv_infer::flow::detail
