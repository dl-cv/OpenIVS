#pragma once

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <map>
#include <memory>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"

namespace dlcv_infer {
namespace flow {

struct NodePublicOutput final {
    std::vector<ModuleImage> ImageList;
    Json ResultList = Json::array();
    Json TemplateList = Json::array();
    std::map<int, Json> ScalarsByIndex; // outputPortIndex -> value
};

struct CompiledGraphPlan;
struct GraphExecutionSession;

/// <summary>
/// GraphExecutor：按 nodes[*].inputs/outputs 的 link 进行最小路由，
/// 将多路输入聚合为主对和额外对（ExtraInputsIn），并将模块的 ExtraOutputs 对应到 outputs[*]。
/// 实现参考 OpenIVS/DlcvCsharpApi/MainProcess.cs 的 GraphExecutor。
/// </summary>
class GraphExecutor final {
public:
    struct NodeTiming final {
        int NodeId = -1;
        std::string NodeType;
        std::string NodeTitle;
        double ElapsedMs = 0.0;
    };

    struct UnregisteredNodeInfo final {
        int NodeId = -1;
        std::string NodeType;
        std::string NodeTitle;
    };

    GraphExecutor(std::vector<Json> nodes, ExecutionContext* context = nullptr);

    std::unordered_map<int, NodePublicOutput> Run();
    std::vector<NodeTiming> GetLastNodeTimings() const;
    std::vector<UnregisteredNodeInfo> GetLastUnregisteredNodes() const;

    /// <summary>
    /// 预加载模型：对 type 以 "model/" 开头的节点调用 module->LoadModel()，
    /// 并返回类似 C# 的 report：{code,message,models:[...]}。
    /// </summary>
    Json LoadModels();

    /// <summary>
    /// 一次性编译流程拓扑、排序顺序与静态路由表，避免每次推理重复排序与查表。
    /// </summary>
    static std::shared_ptr<const CompiledGraphPlan> Compile(const std::vector<Json>& nodes);

    /// <summary>
    /// 为已编译流程创建一套可复用的节点实例与每节点执行缓存。
    /// </summary>
    static std::unique_ptr<GraphExecutionSession> CreateSession(const CompiledGraphPlan& plan);

    /// <summary>
    /// 使用已加载/已缓存的模型与会话执行预加载并生成兼容 report。
    /// </summary>
    static Json LoadModels(const CompiledGraphPlan& plan, GraphExecutionSession& session, ExecutionContext* context);

    /// <summary>
    /// 使用预编译计划与复用会话执行一次推理；完成后内部不会自动 Reset，需由调用方调用 ResetPerRequest()。
    /// </summary>
    static std::unordered_map<int, NodePublicOutput> RunCompiled(
        const CompiledGraphPlan& plan,
        GraphExecutionSession& session,
        ExecutionContext* context);

private:
    std::vector<Json> _nodes;
    ExecutionContext* _context = nullptr;

    std::vector<NodeTiming> _lastNodeTimings;
    std::vector<UnregisteredNodeInfo> _lastUnregisteredNodes;
    std::vector<std::unique_ptr<BaseModule>> _modelLoadHolds;

    static int SafeToInt(const Json& v, int dv);
    static std::string SafeToString(const Json& v, const std::string& dv);
    static std::vector<Json> AsArrayOfObjects(const Json& v);

    static void NormalizeBboxProperties(Json& props);
    static std::unordered_map<int, std::pair<int, int>> BuildLinkSourceMap(const std::vector<Json>& nodesOrdered);

    static bool IsScalarPortType(const std::string& tLower);
    static std::string ToLower(std::string s);
};

struct CompiledChannelBinding final {
    int PairIdx = 0;
    int ExtraSlotIdx = -1; // >=0 when PairIdx > 0
    int ChannelKind = 0;   // 0=image_chan, 1=result_chan, 2=template_chan/template
    int SrcNodeIdx = -1;
    int SrcOutIdx = 0;
    int SrcPairIdx = 0;
    bool MoveNow = false;
};

struct CompiledScalarInBinding final {
    int InputIdx = -1;
    int SrcNodeIdx = -1;
    int SrcOutIdx = 0;
    std::string InName;
};

struct CompiledScalarOutMeta final {
    int OutputIdx = -1;
    std::string Name;
    int Kind = 2; // 0=bool, 1=int, 2=string/scalar
};

struct CompiledNodePlan final {
    int NodeIndex = 0;
    int NodeId = 0;
    int Order = 0;
    std::string Type;
    std::string Title;
    Json RawProperties = Json::object();
    Json BaseProperties = Json::object();
    bool IsModelNode = false;
    bool MultiInputEnabled = false;
    int MaxInputPairIdx = -1;
    Json ModelMetaTemplate = Json::object();
    ModuleRegistry::Factory Factory;
    std::vector<CompiledChannelBinding> ChannelInputs;
    int NumExtraPairs = 0;
    std::vector<CompiledScalarInBinding> ScalarInputs;
    std::vector<CompiledScalarOutMeta> ScalarOutputs;
    std::uint64_t OutputMask = 0;
    bool DownstreamNeedsMaskAlways = true;
    bool DownstreamReachesOutput = true;
};

struct CompiledGraphPlan final {
    std::vector<CompiledNodePlan> Nodes;
};

struct GraphExecutionSession final {
    std::vector<std::unique_ptr<BaseModule>> Modules;
    bool HasCustomInferParams = false;
    bool PropertiesDirty = false;
    Json LastInferParams = Json::object();
    bool HasSessionMaskPolicy = false;
    std::vector<uint8_t> SessionDownstreamNeedsMaskAlways;
    std::vector<uint8_t> SessionDownstreamReachesOutput;
    std::vector<GraphExecutor::NodeTiming> LastNodeTimings;
    std::vector<GraphExecutor::UnregisteredNodeInfo> LastUnregisteredNodes;

    void ResetPerRequest() {
        for (auto& module : Modules) {
            if (module) module->ResetPerRequestState();
        }
    }
};

namespace detail {

inline std::string TrimLowerAscii(const std::string& input) {
    size_t start = 0;
    while (start < input.size() && std::isspace(static_cast<unsigned char>(input[start])) != 0) {
        ++start;
    }
    size_t end = input.size();
    while (end > start && std::isspace(static_cast<unsigned char>(input[end - 1])) != 0) {
        --end;
    }
    std::string out = input.substr(start, end - start);
    for (char& ch : out) {
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    }
    return out;
}

inline bool ReadOptionalBoolProp(const Json& props, const char* key, bool defaultVal) {
    if (!props.is_object()) return defaultVal;
    const auto it = props.find(key);
    if (it == props.end() || it->is_null()) return defaultVal;
    bool parsed = defaultVal;
    if (TryParseBoolJson(*it, parsed, true)) return parsed;
    if (it->is_string() && TrimLowerAscii(it->get_ref<const std::string&>()).empty()) {
        return defaultVal;
    }
    // 非空且无法解析时按保守策略返回 true，避免静态分析漏判下游掩膜需求
    return true;
}

inline bool IsMaskConsumingModule(const std::string& typeLower, const Json& props) {
    if (typeLower.empty()) return true;
    if (typeLower == "post_process/mask_to_rbox" || typeLower == "features/mask_to_rbox" ||
        typeLower == "post_process/sliding_merge" || typeLower == "pre_process/sliding_merge" ||
        typeLower == "features/sliding_merge" ||
        typeLower == "post_process/contour_smooth" || typeLower == "features/contour_smooth" ||
        typeLower == "pre_process/blob_analysis" || typeLower == "post_process/blob_analysis" ||
        typeLower == "features/blob_analysis" ||
        typeLower == "post_process/poly_filter" || typeLower == "features/poly_filter" ||
        typeLower == "post_process/foreground_background_statistics" ||
        typeLower == "features/foreground_background_statistics" ||
        typeLower == "post_process/ring_width_std" || typeLower == "features/ring_width_std" ||
        typeLower == "other/shape_fit" || typeLower == "post_process/shape_fit" ||
        typeLower == "features/shape_fit" ||
        typeLower == "post_process/stroke_to_points" || typeLower == "features/stroke_to_points" ||
        typeLower == "pre_process/curve_text_affine" || typeLower == "post_process/curve_text_affine" ||
        typeLower == "features/curve_text_affine" ||
        typeLower == "post_process/image_rotate_by_classification" ||
        typeLower == "features/image_rotate_by_classification" ||
        typeLower == "post_process/result_filter_region" || typeLower == "features/result_filter_region" ||
        typeLower == "post_process/result_filter_region_global" ||
        typeLower == "features/result_filter_region_global" ||
        typeLower == "pre_process/circular_region" || typeLower == "post_process/circular_region" ||
        typeLower == "features/circular_region" ||
        typeLower == "post_process/component_size_measure" || typeLower == "features/component_size_measure" ||
        typeLower == "output/visualize" || typeLower == "output/visualize_local" || typeLower == "visualize" ||
        typeLower == "other/instance_crop") {
        return true;
    }
    if (typeLower == "pre_process/image_generation" || typeLower == "features/image_generation") {
        return ReadOptionalBoolProp(props, "mask_mode", false);
    }
    if (typeLower == "post_process/result_filter_advanced" || typeLower == "features/result_filter_advanced") {
        return ReadOptionalBoolProp(props, "enable_mask_area", false);
    }
    if (typeLower == "output/return_json" || typeLower == "output/save_image" || typeLower == "output/preview" ||
        typeLower == "post_process/merge_results" || typeLower == "features/merge_results" ||
        typeLower == "post_process/result_label_merge" || typeLower == "features/result_label_merge" ||
        typeLower == "post_process/cross_model_label_merge" || typeLower == "features/cross_model_label_merge" ||
        typeLower == "post_process/result_category_override" || typeLower == "features/result_category_override" ||
        typeLower == "post_process/bbox_iou_dedup" || typeLower == "features/bbox_iou_dedup" ||
        typeLower == "post_process/text_replacement" || typeLower == "features/text_replacement" ||
        typeLower == "post_process/category_override" || typeLower == "post_process/category_block" ||
        typeLower == "post_process/result_filter" || typeLower == "features/result_filter" ||
        typeLower == "post_process/multi_category_filter" || typeLower == "features/multi_category_filter" ||
        typeLower == "post_process/count_results" || typeLower == "features/count_results" ||
        typeLower == "post_process/pad_post_process" || typeLower == "features/pad_post_process" ||
        typeLower == "post_process/rbox_correction" || typeLower == "features/rbox_correction" ||
        typeLower == "post_process/category_count_check" || typeLower == "post_process/defect_check" ||
        typeLower == "post_process/offset_distance" || typeLower == "post_process/region_category_check" ||
        typeLower == "post_process/sequence_check" || typeLower == "post_process/wire_sequence_check" ||
        typeLower == "pre_process/sliding_window" || typeLower == "features/sliding_window" ||
        typeLower == "pre_process/image_flip" || typeLower == "features/image_flip" ||
        typeLower == "pre_process/coordinate_crop" || typeLower == "features/coordinate_crop" ||
        typeLower == "pre_process/rect_image_correction" ||
        typeLower == "pre_process/image_rescale" || typeLower == "features/image_rescale" ||
        typeLower == "post_process/image_angle" ||
        typeLower == "features/template_from_results" || typeLower == "features/template_save" ||
        typeLower == "features/template_load" || typeLower == "features/template_match" ||
        typeLower == "features/printed_template_match" || typeLower == "features/barcode_reader" ||
        typeLower == "input/image" || typeLower == "input/frontend_image" || typeLower == "input/build_results" ||
        typeLower == "model/det" || typeLower == "model/rotated_bbox" ||
        typeLower == "model/instance_seg" || typeLower == "model/semantic_seg" ||
        typeLower == "model/cls" || typeLower == "model/ocr") {
        return false;
    }
    return true;
}

inline void ComputeDownstreamMaskRequirements(
    const std::vector<CompiledNodePlan>& nodes,
    const std::vector<std::unique_ptr<BaseModule>>* sessionModules,
    std::vector<uint8_t>& reqAlways,
    std::vector<uint8_t>& reachesOut,
    const std::vector<Json>* overrideProps = nullptr) {
    reqAlways.assign(nodes.size(), 0);
    reachesOut.assign(nodes.size(), 0);
    if (nodes.empty()) return;
    const size_t n = nodes.size();

    for (size_t i = 0; i < n; ++i) {
        const std::string lowerType = TrimLowerAscii(nodes[i].Type);
        const Json& props = (overrideProps != nullptr && i < overrideProps->size())
            ? (*overrideProps)[i]
            : ((sessionModules != nullptr && i < sessionModules->size() && (*sessionModules)[i])
                ? (*sessionModules)[i]->Properties
                : nodes[i].BaseProperties);
        if (IsMaskConsumingModule(lowerType, props)) {
            reqAlways[i] = 1;
        }
        if (lowerType == "output/return_json") {
            reachesOut[i] = 1;
        }
    }

    for (size_t rev = n; rev > 0; --rev) {
        const size_t i = rev - 1;
        const bool selfAlways = (reqAlways[i] != 0);
        const bool selfOut = (reachesOut[i] != 0);
        if (!selfAlways && !selfOut) {
            continue;
        }

        for (const auto& binding : nodes[i].ChannelInputs) {
            if (binding.ChannelKind != 1) continue; // 1 = result_chan
            const int src = binding.SrcNodeIdx;
            if (src >= 0 && static_cast<size_t>(src) < i) {
                if (selfAlways) reqAlways[static_cast<size_t>(src)] = 1;
                if (selfOut) reachesOut[static_cast<size_t>(src)] = 1;
            }
        }
    }
}

inline Json ExtractEffectivePropOverrides(const Json& inferParams) {
    Json out = Json::object();
    if (!inferParams.is_object() || inferParams.empty()) return out;
    for (auto it = inferParams.begin(); it != inferParams.end(); ++it) {
        std::string keyLower = TrimLowerAscii(it.key());
        if (keyLower == "with_mask" || keyLower == "threshold") {
            continue;
        }
        const Json& value = it.value();
        if (value.is_primitive() || value.is_null()) {
            out[it.key()] = value;
        }
    }
    return out;
}

inline void ApplyInferParamOverrides(Json& props, const Json& inferParams) {
    if (!props.is_object() || !inferParams.is_object()) return;
    for (auto it = inferParams.begin(); it != inferParams.end(); ++it) {
        std::string keyLower = TrimLowerAscii(it.key());
        if (keyLower == "with_mask" || keyLower == "threshold") {
            continue;
        }
        const Json& value = it.value();
        if (value.is_primitive() || value.is_null()) {
            props[it.key()] = value;
        }
    }
}

inline void NormalizeBboxPropertiesJson(Json& props) {
    if (!props.is_object()) return;
    if (!(props.contains("bbox_x1") && props.contains("bbox_y1") &&
          props.contains("bbox_x2") && props.contains("bbox_y2"))) {
        return;
    }

    double x1 = 0.0, y1 = 0.0, x2 = 0.0, y2 = 0.0;
    try { x1 = props.at("bbox_x1").get<double>(); } catch (...) { return; }
    try { y1 = props.at("bbox_y1").get<double>(); } catch (...) { return; }
    try { x2 = props.at("bbox_x2").get<double>(); } catch (...) { return; }
    try { y2 = props.at("bbox_y2").get<double>(); } catch (...) { return; }

    const double bx = std::min(x1, x2);
    const double by = std::min(y1, y2);
    const double bw = std::abs(x2 - x1);
    const double bh = std::abs(y2 - y1);

    if (!props.contains("bbox_x")) props["bbox_x"] = bx;
    if (!props.contains("bbox_y")) props["bbox_y"] = by;
    if (!props.contains("bbox_w")) props["bbox_w"] = bw;
    if (!props.contains("bbox_h")) props["bbox_h"] = bh;
}

inline void RefreshSessionPropertiesAndMaskPolicy(
    const CompiledGraphPlan& plan,
    GraphExecutionSession& session,
    const Json* inferParamsPtr) {
    Json effectiveOverrides = inferParamsPtr ? ExtractEffectivePropOverrides(*inferParamsPtr) : Json::object();
    const bool hasOverrides = !effectiveOverrides.empty();
    if (!(hasOverrides || session.HasCustomInferParams || session.PropertiesDirty)) {
        return;
    }
    const bool needRefresh = session.PropertiesDirty || (!hasOverrides) || (effectiveOverrides != session.LastInferParams);
    if (!needRefresh) {
        return;
    }

    std::vector<Json> newProps(plan.Nodes.size());
    for (size_t i = 0; i < plan.Nodes.size(); i++) {
        const CompiledNodePlan& np = plan.Nodes[i];
        if (hasOverrides) {
            Json merged = np.RawProperties;
            ApplyInferParamOverrides(merged, effectiveOverrides);
            try { NormalizeBboxPropertiesJson(merged); } catch (...) {}
            newProps[i] = std::move(merged);
        } else {
            newProps[i] = np.BaseProperties;
        }
    }

    std::vector<uint8_t> newReqAlways;
    std::vector<uint8_t> newReachesOut;
    if (hasOverrides) {
        ComputeDownstreamMaskRequirements(
            plan.Nodes,
            nullptr,
            newReqAlways,
            newReachesOut,
            &newProps);
    }

    std::vector<Json> prevProps(plan.Nodes.size());
    std::vector<size_t> updatedIndices;
    updatedIndices.reserve(plan.Nodes.size());
    session.PropertiesDirty = true;
    try {
        for (size_t i = 0; i < plan.Nodes.size(); i++) {
            BaseModule* mod = (i < session.Modules.size()) ? session.Modules[i].get() : nullptr;
            if (!mod) continue;
            prevProps[i] = std::move(mod->Properties);
            mod->Properties = std::move(newProps[i]);
            updatedIndices.push_back(i);
            mod->OnPropertiesUpdated();
        }
    } catch (...) {
        for (size_t rev = updatedIndices.size(); rev > 0; --rev) {
            const size_t j = updatedIndices[rev - 1];
            BaseModule* mod = session.Modules[j].get();
            mod->Properties = std::move(prevProps[j]);
            try { mod->OnPropertiesUpdated(); } catch (...) {}
        }
        throw;
    }

    session.HasCustomInferParams = hasOverrides;
    session.LastInferParams = std::move(effectiveOverrides);
    if (hasOverrides) {
        session.SessionDownstreamNeedsMaskAlways = std::move(newReqAlways);
        session.SessionDownstreamReachesOutput = std::move(newReachesOut);
        session.HasSessionMaskPolicy = true;
    } else {
        session.SessionDownstreamNeedsMaskAlways.clear();
        session.SessionDownstreamReachesOutput.clear();
        session.HasSessionMaskPolicy = false;
    }
    session.PropertiesDirty = false;
}

} // namespace detail

} // namespace flow
} // namespace dlcv_infer

