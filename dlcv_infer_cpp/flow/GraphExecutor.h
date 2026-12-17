#pragma once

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

