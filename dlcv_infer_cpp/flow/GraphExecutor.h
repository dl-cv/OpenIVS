#pragma once

#include <algorithm>
#include <cctype>
#include <cstdint>
#include <map>
#include <memory>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"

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

    Json PropertiesWithOverrides(const Json& overrides) const {
        Json merged = RawProperties;
        // 模型属性会透传给底层。入口只能覆盖已有的同名模型参数。
        for (auto it = overrides.begin(); it != overrides.end(); ++it) {
            if (!IsModelNode || merged.contains(it.key())) merged[it.key()] = it.value();
        }
        return merged;
    }
};

struct CompiledGraphPlan final {
    std::vector<CompiledNodePlan> Nodes;
};

inline Json ExtractEffectivePropOverrides(const Json& inferParams) {
    Json out = Json::object();
    if (!inferParams.is_object() || inferParams.empty()) return out;
    for (auto it = inferParams.begin(); it != inferParams.end(); ++it) {
        std::string keyLower = it.key();
        std::transform(keyLower.begin(), keyLower.end(), keyLower.begin(), [](unsigned char ch) {
            return static_cast<char>(std::tolower(ch));
        });
        if (keyLower == "with_mask" || keyLower == "threshold" || keyLower == "batch_size") {
            continue;
        }
        const Json& value = it.value();
        if (value.is_primitive() || value.is_null()) {
            out[it.key()] = value;
        }
    }
    return out;
}

// 每次执行单独持有，避免会话复用时沿用上一次的属性覆盖或掩膜。
struct FlowMaskPolicy final {
    // Preserve 仅表示输出请求，Required 表示下游计算必须读取掩膜。
    enum Need { Skip, DedupOnly, Preserve, Required };
    static constexpr size_t MaxDeferredBytes = 64u * 1024u * 1024u;

    bool EmitMask = true;
    std::unordered_map<int, Need> Models;
    std::vector<cv::Mat> Deferred;
    std::unordered_set<int> NativeProducers;
    size_t DeferredBytes = 0;

    static bool IsDisabled(const Json& v) {
        if (v.is_boolean()) return !v.get<bool>();
        if (v.is_number()) return v == 0;
        if (!v.is_string()) return false;
        std::string s = v.get<std::string>();
        std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
        return s == "0" || s == "false";
    }

    static bool ShouldEmitMask(const Json& params) {
        return !params.is_object() || !params.contains("with_mask") || !IsDisabled(params.at("with_mask"));
    }

    // 仅对需要标准掩膜的分支编码。内置节点不采信外部节点提供的索引。
    void RouteMasks(Json& results, int sourceId, bool acceptNative) const {
        const bool native = NativeProducers.count(sourceId) != 0;
        if (native != acceptNative) Materialize(results, native);
    }

    void Materialize(Json& results, bool native = true) const {
        if (!results.is_array()) return;
        for (auto& entry : results) {
            auto samples = entry.find("sample_results");
            if (samples == entry.end() || !samples->is_array()) continue;
            for (auto& det : *samples) {
                auto index = det.find("_flow_mask_index");
                if (index == det.end()) continue;
                if (native && index->is_number_unsigned() && index->get<size_t>() < Deferred.size())
                    det["mask_rle"] = MatToMaskInfo(Deferred[index->get<size_t>()]);
                det.erase("_flow_mask_index");
            }
        }
    }

    bool TryDefer(cv::Mat& mask, size_t& outIndex) {
        const size_t bytes = mask.total() * mask.elemSize();
        if (bytes > MaxDeferredBytes - DeferredBytes) return false;
        if (mask.isSubmatrix()) mask = mask.clone();
        outIndex = Deferred.size();
        Deferred.push_back(std::move(mask));
        DeferredBytes += bytes;
        return true;
    }

    FlowMaskPolicy(const CompiledGraphPlan& plan, const Json& params, bool publicOutputs = false)
        : EmitMask(ShouldEmitMask(params)) {
        static const std::unordered_set<std::string> passthrough = {
            "post_process/result_filter", "features/result_filter",
            "post_process/multi_category_filter", "features/multi_category_filter",
            "post_process/bbox_iou_dedup", "features/bbox_iou_dedup",
            "post_process/merge_results", "features/merge_results",
            "post_process/image_angle", "post_process/cross_model_label_merge", "features/cross_model_label_merge",
            "post_process/text_replacement", "features/text_replacement",
            "post_process/count_results", "features/count_results",
            "post_process/category_block", "post_process/category_count_check",
            "post_process/region_category_check", "post_process/defect_check",
            "post_process/sequence_check", "post_process/wire_sequence_check", "post_process/offset_distance",
            "post_process/pad_post_process", "pre_process/sliding_window", "features/sliding_window",
            "model/det", "model/rotated_bbox", "model/instance_seg", "model/semantic_seg", "model/cls", "model/ocr",
            "output/preview", "output/save_image"
        };
        std::vector<Need> needs(plan.Nodes.size(), Skip);
        for (size_t i = plan.Nodes.size(); i-- > 0;) {
            const auto& node = plan.Nodes[i];
            if (node.IsModelNode) {
                Need need = needs[i];
                if (node.Type == "model/instance_seg") {
                    if (need == DedupOnly) need = Skip;
                } else if (publicOutputs) {
                    // 公开执行保留其他模型的中间结果，不使用聚合阶段的临时掩膜索引。
                    need = Preserve;
                }
                if (!Models.emplace(node.NodeId, need).second) Models[node.NodeId] = Required;
            }
            const auto& type = node.Type;
            Need input = needs[i];
            const bool imageGeneration = type == "pre_process/image_generation" || type == "features/image_generation";
            if (type == "output/return_json") {
                input = (std::max)(input, EmitMask ? Preserve : DedupOnly);
            } else if (imageGeneration || type == "post_process/result_filter_advanced" || type == "features/result_filter_advanced") {
                const char* key = imageGeneration ? "mask_mode" : "enable_mask_area";
                const auto& props = params.is_object() && params.contains(key) && params.at(key).is_primitive()
                    ? params : node.BaseProperties;
                if (props.is_object() && props.contains(key) && !props.at(key).is_null() && !IsDisabled(props.at(key)))
                    input = Required;
            } else if (!passthrough.count(type)) {
                // mask_to_rbox、contour_smooth、poly_filter 和未知模块一律保守处理。
                input = Required;
            }
            for (const auto& edge : node.ChannelInputs) {
                if (edge.ChannelKind != 1) continue;
                if (edge.SrcNodeIdx < 0 || static_cast<size_t>(edge.SrcNodeIdx) >= i) {
                    Models.clear(); // 非拓扑顺序无法安全推断
                    return;
                }
                auto& src = needs[edge.SrcNodeIdx];
                src = (std::max)(src, input);
            }
        }
    }
};

struct GraphExecutionSession final {
    std::vector<std::unique_ptr<BaseModule>> Modules;
    bool HasCustomInferParams = false;
    bool PropertiesDirty = false;
    Json LastInferParams = Json::object();
    std::vector<GraphExecutor::NodeTiming> LastNodeTimings;
    std::vector<GraphExecutor::UnregisteredNodeInfo> LastUnregisteredNodes;

    void ResetPerRequest() {
        for (auto& module : Modules) {
            if (module) module->ResetPerRequestState();
        }
    }
};

} // namespace flow
} // namespace dlcv_infer

