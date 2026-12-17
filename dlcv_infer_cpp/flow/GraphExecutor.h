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
};

struct CompiledGraphPlan final {
    std::vector<CompiledNodePlan> Nodes;
};

// 每次执行单独持有，避免会话复用时沿用上一次的属性覆盖或掩膜。
struct FlowMaskPolicy final {
    enum Need { Skip, DedupOnly, Preserve };
    static constexpr size_t MaxDeferredBytes = 64u * 1024u * 1024u;

    bool EmitMask = true;
    std::unordered_map<int, Need> Models;
    std::vector<cv::Mat> Deferred;
    size_t DeferredBytes = 0;

    static bool IsDisabled(const Json& v) {
        if (v.is_boolean()) return !v.get<bool>();
        if (v.is_number_unsigned()) return v.get<uint64_t>() == 0;
        if (v.is_number_integer()) return v.get<int64_t>() == 0;
        if (!v.is_string()) return false;
        std::string s = v.get<std::string>();
        std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
        return s == "0" || s == "false";
    }

    static bool ShouldEmitMask(const Json& params) {
        return !params.is_object() || !params.contains("with_mask") || !IsDisabled(params.at("with_mask"));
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

    FlowMaskPolicy(const CompiledGraphPlan& plan, const Json& params)
        : EmitMask(ShouldEmitMask(params)) {
        static const std::unordered_set<std::string> passthrough = {
            "post_process/result_filter", "features/result_filter",
            "post_process/multi_category_filter", "features/multi_category_filter",
            "post_process/bbox_iou_dedup", "features/bbox_iou_dedup",
            "post_process/merge_results", "features/merge_results",
            "post_process/text_replacement", "features/text_replacement",
            "post_process/count_results", "features/count_results",
            "post_process/category_block", "post_process/category_count_check",
            "post_process/region_category_check", "post_process/defect_check",
            "output/preview", "output/save_image"
        };
        std::vector<Need> needs(plan.Nodes.size(), Skip);
        for (size_t i = plan.Nodes.size(); i-- > 0;) {
            const auto& node = plan.Nodes[i];
            if (node.IsModelNode) {
                if (!Models.emplace(node.NodeId, needs[i]).second) Models[node.NodeId] = Preserve;
            }
            const auto& type = node.Type;
            Need input = needs[i];
            if (type == "output/return_json") {
                input = (std::max)(input, EmitMask ? Preserve : DedupOnly);
            } else if (type == "post_process/result_filter_advanced" || type == "features/result_filter_advanced") {
                // 与执行器一样只覆盖基础属性。无法确定关闭时保留掩膜。
                const char* key = "enable_mask_area";
                const auto& props = params.is_object() && params.contains(key) && params.at(key).is_primitive()
                    ? params : node.BaseProperties;
                if (props.is_object() && props.contains(key) && !IsDisabled(props.at(key))) input = Preserve;
            } else if (!passthrough.count(type)) {
                // mask_to_rbox、contour_smooth、poly_filter 和未知模块一律保守处理。
                input = Preserve;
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

