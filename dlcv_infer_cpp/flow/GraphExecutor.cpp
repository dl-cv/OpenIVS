#include "flow/GraphExecutor.h"
#include "dlcv_infer.h"
#include "flow/modules/ModelModules.h"

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <stdexcept>

#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

// Debug 构建默认开启；Release 下由环境变量 DLCV_FLOW_DEBUG=1 打开。
static bool IsFlowDebugLogEnabled() {
#if defined(_DEBUG)
    return true;
#else
    static const bool s_enabled = []() {
#if defined(_MSC_VER)
        char buf[8] = {0};
        size_t len = 0;
        if (getenv_s(&len, buf, sizeof(buf), "DLCV_FLOW_DEBUG") != 0) return false;
        if (len == 0) return false;
        return buf[0] == '1' || buf[0] == 'Y' || buf[0] == 'y' || buf[0] == 'T' || buf[0] == 't';
#else
        const char* p = std::getenv("DLCV_FLOW_DEBUG");
        if (p == nullptr) return false;
        return p[0] == '1' || p[0] == 'Y' || p[0] == 'y' || p[0] == 'T' || p[0] == 't';
#endif
    }();
    return s_enabled;
#endif
}

// 源码为 UTF-8，stderr 需走 convertUtf8ToGbk 转到控制台码页，避免中文乱码。
static void LogModuleDebug(const char* stage, const std::string& type, int nodeId, const std::string& title) {
    if (!IsFlowDebugLogEnabled()) return;
    char utf8buf[512] = {0};
    if (title.empty()) {
        std::snprintf(utf8buf, sizeof(utf8buf),
                      "[flow][DEBUG][%s] 模块已注册: type=\"%s\" node_id=%d\n",
                      stage ? stage : "?", type.c_str(), nodeId);
    } else {
        std::snprintf(utf8buf, sizeof(utf8buf),
                      "[flow][DEBUG][%s] 模块已注册: type=\"%s\" node_id=%d title=\"%s\"\n",
                      stage ? stage : "?", type.c_str(), nodeId, title.c_str());
    }
    const std::string out = dlcv_infer::convertUtf8ToGbk(std::string(utf8buf));
    std::fputs(out.c_str(), stderr);
    std::fflush(stderr);
}

static void LogModuleNotRegistered(const char* stage, const std::string& type, int nodeId, const std::string& title) {
    char utf8buf[1024] = {0};
    if (title.empty()) {
        std::snprintf(utf8buf, sizeof(utf8buf),
                      "[flow][WARN][%s] 模块未注册，已跳过该节点: type=\"%s\" node_id=%d。"
                      "请检查模型/流程 JSON 中的 type 是否正确，或对应模块是否被编译/链接进入当前程序。\n",
                      stage ? stage : "?", type.c_str(), nodeId);
    } else {
        std::snprintf(utf8buf, sizeof(utf8buf),
                      "[flow][WARN][%s] 模块未注册，已跳过该节点: type=\"%s\" node_id=%d title=\"%s\"。"
                      "请检查模型/流程 JSON 中的 type 是否正确，或对应模块是否被编译/链接进入当前程序。\n",
                      stage ? stage : "?", type.c_str(), nodeId, title.c_str());
    }
    const std::string out = dlcv_infer::convertUtf8ToGbk(std::string(utf8buf));
    std::fputs(out.c_str(), stderr);
    std::fflush(stderr);
}

static int ReadNodeOrder(const Json& node) {
    try {
        if (node.is_object() && node.contains("order")) {
            const auto& v = node.at("order");
            if (v.is_number_integer()) return v.get<int>();
            if (v.is_number()) return static_cast<int>(v.get<double>());
        }
    } catch (...) {}
    return INT32_MAX - 1;
}

static std::string GetFileNameOnlyForModelMeta(const std::string& path) {
    if (path.empty()) return std::string();
    const size_t pos = path.find_last_of("/\\");
    return pos == std::string::npos ? path : path.substr(pos + 1);
}

GraphExecutor::GraphExecutor(std::vector<Json> nodes, ExecutionContext* context)
    : _nodes(std::move(nodes)), _context(context) {
    if (_context == nullptr) {
        // 注意：GraphExecutor 不拥有 context 生命周期；但为方便使用，允许传入 nullptr 代表“自带一个”
        static thread_local ExecutionContext s_ctx;
        _context = &s_ctx;
    }
}

int GraphExecutor::SafeToInt(const Json& v, int dv) {
    try {
        if (v.is_number_integer()) return v.get<int>();
        if (v.is_number()) return static_cast<int>(std::llround(v.get<double>()));
        if (v.is_string()) return std::stoi(v.get<std::string>());
    } catch (...) {}
    return dv;
}

std::string GraphExecutor::SafeToString(const Json& v, const std::string& dv) {
    try {
        if (v.is_string()) return v.get<std::string>();
        if (!v.is_null()) return v.dump();
    } catch (...) {}
    return dv;
}

std::vector<Json> GraphExecutor::AsArrayOfObjects(const Json& v) {
    std::vector<Json> out;
    if (!v.is_array()) return out;
    out.reserve(v.size());
    for (const auto& it : v) {
        if (it.is_object()) out.push_back(it);
    }
    return out;
}

std::string GraphExecutor::ToLower(std::string s) {
    for (size_t i = 0; i < s.size(); i++) {
        s[i] = static_cast<char>(std::tolower(static_cast<unsigned char>(s[i])));
    }
    return s;
}

bool GraphExecutor::IsScalarPortType(const std::string& tLower) {
    return (tLower == "bool" || tLower == "boolean" ||
            tLower == "int" || tLower == "integer" ||
            tLower == "str" || tLower == "string" ||
            tLower == "scalar");
}

static void ApplyInferParamOverrides(Json& props, const Json& inferParams) {
    if (!props.is_object() || !inferParams.is_object()) return;
    for (auto it = inferParams.begin(); it != inferParams.end(); ++it) {
        // with_mask 只控制最终返回格式；threshold 只筛选流程最终对外结果。
        // threshold 不能覆盖节点属性，模型节点必须使用流程文件中自身的阈值。
        std::string keyLower = it.key();
        std::transform(keyLower.begin(), keyLower.end(), keyLower.begin(), [](unsigned char ch) {
            return static_cast<char>(std::tolower(ch));
        });
        if (keyLower == "with_mask" || keyLower == "threshold") {
            continue;
        }

        const Json& value = it.value();
        // 推理参数只透传基础配置，避免把复杂结构误覆盖到节点属性。
        if (value.is_primitive() || value.is_null()) {
            props[it.key()] = value;
        }
    }
}

void GraphExecutor::NormalizeBboxProperties(Json& props) {
    if (!props.is_object()) return;
    if (!(props.contains("bbox_x1") && props.contains("bbox_y1") && props.contains("bbox_x2") && props.contains("bbox_y2"))) return;

    double x1, y1, x2, y2;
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

std::unordered_map<int, std::pair<int, int>> GraphExecutor::BuildLinkSourceMap(const std::vector<Json>& nodesOrdered) {
    std::unordered_map<int, std::pair<int, int>> map; // linkId -> (srcNodeId, srcOutIdx)
    for (const auto& n : nodesOrdered) {
        if (!n.is_object()) continue;
        const int nid = n.contains("id") ? SafeToInt(n.at("id"), -1) : -1;
        if (nid < 0) continue;
        if (!n.contains("outputs")) continue;
        const auto outPorts = AsArrayOfObjects(n.at("outputs"));
        for (int oi = 0; oi < static_cast<int>(outPorts.size()); oi++) {
            const auto& o = outPorts[static_cast<size_t>(oi)];
            if (!o.is_object()) continue;
            if (!o.contains("links")) continue;
            const auto& lv = o.at("links");
            if (!lv.is_array()) continue;
            for (const auto& lidObj : lv) {
                const int lid = SafeToInt(lidObj, -1);
                if (lid >= 0 && map.find(lid) == map.end()) {
                    map[lid] = std::make_pair(nid, oi);
                }
            }
        }
    }
    return map;
}

static std::uint64_t BuildOutputChannelKey(int nodeIdx, int srcPairIdx, int chKind) {
    return (static_cast<std::uint64_t>(static_cast<std::uint32_t>(nodeIdx)) << 32) |
           ((static_cast<std::uint64_t>(static_cast<std::uint32_t>(srcPairIdx)) & 0x0FFFFFFFULL) << 4) |
           static_cast<std::uint64_t>(static_cast<unsigned int>(chKind) & 0xFU);
}

static Json ExtractEffectivePropOverrides(const Json& inferParams) {
    Json out = Json::object();
    if (!inferParams.is_object() || inferParams.empty()) return out;
    for (auto it = inferParams.begin(); it != inferParams.end(); ++it) {
        std::string keyLower = it.key();
        std::transform(keyLower.begin(), keyLower.end(), keyLower.begin(), [](unsigned char ch) {
            return static_cast<char>(std::tolower(ch));
        });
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

static bool IsSingleImageMultiLaneModel(const std::string& nodeType, const std::vector<Json>& inMetaList) {
    auto toLowerCopy = [](std::string s) {
        for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        return s;
    };
    const std::string t = toLowerCopy(nodeType);
    if (t != "model/det" && t != "model/rotated_bbox" && t != "model/instance_seg" && t != "model/semantic_seg") {
        return false;
    }
    for (const auto& p : inMetaList) {
        if (!p.is_object()) continue;
        const std::string pt = p.contains("type") && p.at("type").is_string() ? toLowerCopy(p.at("type").get<std::string>()) : "";
        if (pt == "result_chan" || pt == "list") return false;
    }
    return true;
}

static void ComputeCompiledMaskRequirements(std::vector<CompiledNodePlan>& nodes) {
    std::vector<uint8_t> reqAlways;
    std::vector<uint8_t> reachesOut;
    detail::ComputeDownstreamMaskRequirements(nodes, nullptr, reqAlways, reachesOut);
    for (size_t i = 0; i < nodes.size(); ++i) {
        nodes[i].DownstreamNeedsMaskAlways = (reqAlways[i] != 0);
        nodes[i].DownstreamReachesOutput = (reachesOut[i] != 0);
    }
}

std::shared_ptr<const CompiledGraphPlan> GraphExecutor::Compile(const std::vector<Json>& nodes) {
    auto plan = std::make_shared<CompiledGraphPlan>();

    // 1) 一次性排序：按 order，其次按 id
    std::vector<Json> ordered = nodes;
    std::sort(ordered.begin(), ordered.end(), [](const Json& a, const Json& b) {
        const int ao = ReadNodeOrder(a);
        const int bo = ReadNodeOrder(b);
        if (ao != bo) return ao < bo;
        int aid = 0, bid = 0;
        try { if (a.is_object() && a.contains("id")) aid = GraphExecutor::SafeToInt(a.at("id"), 0); } catch (...) {}
        try { if (b.is_object() && b.contains("id")) bid = GraphExecutor::SafeToInt(b.at("id"), 0); } catch (...) {}
        return aid < bid;
    });

    // 2) linkId -> (srcNodeId, srcOutIdx)
    const auto linkToSource = BuildLinkSourceMap(ordered);

    std::unordered_map<int, int> nodeIdToPlanIdx;
    nodeIdToPlanIdx.reserve(ordered.size());
    for (int i = 0; i < static_cast<int>(ordered.size()); i++) {
        const Json& node = ordered[static_cast<size_t>(i)];
        if (!node.is_object()) continue;
        const int nodeId = node.contains("id") ? SafeToInt(node.at("id"), i) : i;
        const int planIdx = static_cast<int>(plan->Nodes.size());
        nodeIdToPlanIdx[nodeId] = planIdx;

        CompiledNodePlan np;
        np.NodeIndex = planIdx;
        np.NodeId = nodeId;
        np.Order = ReadNodeOrder(node);
        np.Type = node.contains("type") ? SafeToString(node.at("type"), "") : "";
        np.Title = node.contains("title") ? SafeToString(node.at("title"), "") : "";
        np.IsModelNode = (ToLower(np.Type).rfind("model/", 0) == 0);

        try {
            if (node.contains("properties") && node.at("properties").is_object()) {
                np.RawProperties = node.at("properties");
            }
        } catch (...) { np.RawProperties = Json::object(); }
        np.BaseProperties = np.RawProperties;
        try { NormalizeBboxProperties(np.BaseProperties); } catch (...) {}
        try {
            if (np.BaseProperties.is_object() && np.BaseProperties.contains("multi_input")) {
                const auto& mv = np.BaseProperties.at("multi_input");
                if (mv.is_boolean()) np.MultiInputEnabled = mv.get<bool>();
                else if (mv.is_string()) np.MultiInputEnabled = (ToLower(mv.get<std::string>()) == "true");
                else if (mv.is_number_integer()) np.MultiInputEnabled = (mv.get<int>() != 0);
            }
        } catch (...) {}

        np.Factory = np.Type.empty() ? ModuleRegistry::Factory() : ModuleRegistry::Get(np.Type);

        if (np.IsModelNode) {
            std::string modelPath;
            try {
                if (np.BaseProperties.is_object() && np.BaseProperties.contains("model_path")) {
                    modelPath = SafeToString(np.BaseProperties.at("model_path"), "");
                }
            } catch (...) { modelPath.clear(); }

            Json item = Json::object();
            item["node_id"] = np.NodeId;
            item["type"] = np.Type;
            item["title"] = np.Title;
            item["model_path"] = modelPath;
            item["order"] = np.Order;
            try {
                if (np.BaseProperties.contains("model_path_original") && np.BaseProperties.at("model_path_original").is_string()) {
                    item["model_path_original"] = np.BaseProperties.at("model_path_original");
                }
                if (np.BaseProperties.contains("model_name") && np.BaseProperties.at("model_name").is_string()) {
                    item["model_name"] = np.BaseProperties.at("model_name");
                }
            } catch (...) {}
            if (!item.contains("model_path_original")) item["model_path_original"] = modelPath;
            if (!item.contains("model_name")) {
                const std::string name = GetFileNameOnlyForModelMeta(item.at("model_path_original").get<std::string>());
                item["model_name"] = name.empty()
                    ? item.at("model_path_original").get<std::string>()
                    : name;
            }
            np.ModelMetaTemplate = std::move(item);
        }

        // 预解析输出掩码与标量输出定义
        try {
            if (node.contains("outputs")) {
                const auto outPorts = AsArrayOfObjects(node.at("outputs"));
                for (int oi = 0; oi < static_cast<int>(outPorts.size()); oi++) {
                    const auto& meta = outPorts[static_cast<size_t>(oi)];
                    if (!meta.is_object()) continue;
                    if (oi < 64 && meta.contains("links")) {
                        const Json& links = meta.at("links");
                        if (links.is_array() && !links.empty()) {
                            np.OutputMask |= (static_cast<std::uint64_t>(1) << oi);
                        }
                    }
                    const std::string otype = meta.contains("type") ? ToLower(SafeToString(meta.at("type"), "")) : "";
                    if (IsScalarPortType(otype)) {
                        CompiledScalarOutMeta sout;
                        sout.OutputIdx = oi;
                        if (meta.contains("name") && meta.at("name").is_string()) {
                            sout.Name = meta.at("name").get<std::string>();
                        }
                        if (otype == "bool" || otype == "boolean") sout.Kind = 0;
                        else if (otype == "int" || otype == "integer") sout.Kind = 1;
                        else sout.Kind = 2;
                        np.ScalarOutputs.push_back(std::move(sout));
                    }
                }
            }
        } catch (...) {}

        plan->Nodes.push_back(std::move(np));
    }

    // 3) 解析输入连线并标记每个 (srcNodeIdx, srcPairIdx, ChannelKind) 的最后消费者
    std::unordered_map<std::uint64_t, std::pair<int, int>> lastConsumer;
    int orderedCursor = 0;
    for (int planIdx = 0; planIdx < static_cast<int>(plan->Nodes.size()); planIdx++) {
        while (orderedCursor < static_cast<int>(ordered.size()) && !ordered[static_cast<size_t>(orderedCursor)].is_object()) {
            orderedCursor++;
        }
        const Json& node = ordered[static_cast<size_t>(orderedCursor++)];
        CompiledNodePlan& np = plan->Nodes[static_cast<size_t>(planIdx)];
        if (!node.contains("inputs")) continue;

        const auto inMetaList = AsArrayOfObjects(node.at("inputs"));
        const bool singleImageMultiLane = IsSingleImageMultiLaneModel(np.Type, inMetaList);
        int lastExtraPairIdx = -1;
        int currentExtraSlotIdx = -1;

        for (int ii = 0; ii < static_cast<int>(inMetaList.size()); ii++) {
            const auto& inp = inMetaList[static_cast<size_t>(ii)];
            if (!inp.is_object()) continue;

            const int linkId = inp.contains("link") ? SafeToInt(inp.at("link"), -1) : -1;
            if (linkId < 0) continue;
            auto itSrc = linkToSource.find(linkId);
            if (itSrc == linkToSource.end()) continue;
            auto itSrcIdx = nodeIdToPlanIdx.find(itSrc->second.first);
            if (itSrcIdx == nodeIdToPlanIdx.end()) continue;

            const int srcNodeIdx = itSrcIdx->second;
            const int srcOutIdx = itSrc->second.second;
            const std::string dtypeLower = ToLower(inp.contains("type") ? SafeToString(inp.at("type"), "") : "");

            if (IsScalarPortType(dtypeLower)) {
                CompiledScalarInBinding sb;
                sb.InputIdx = ii;
                sb.SrcNodeIdx = srcNodeIdx;
                sb.SrcOutIdx = srcOutIdx;
                if (inp.contains("name") && inp.at("name").is_string()) {
                    sb.InName = inp.at("name").get<std::string>();
                }
                np.ScalarInputs.push_back(std::move(sb));
                continue;
            }

            int chKind = -1;
            if (dtypeLower == "image_chan") chKind = 0;
            else if (dtypeLower == "result_chan") chKind = 1;
            else if (dtypeLower == "template_chan" || dtypeLower == "template") chKind = 2;
            if (chKind < 0) continue;

            const int pairIdx = (singleImageMultiLane && dtypeLower == "image_chan") ? ii : (ii / 2);
            if (pairIdx > np.MaxInputPairIdx) np.MaxInputPairIdx = pairIdx;
            int extraSlotIdx = -1;
            if (pairIdx > 0) {
                if (np.IsModelNode) {
                    extraSlotIdx = pairIdx - 1;
                    np.NumExtraPairs = (std::max)(np.NumExtraPairs, pairIdx);
                } else {
                    if (pairIdx != lastExtraPairIdx) {
                        lastExtraPairIdx = pairIdx;
                        currentExtraSlotIdx = np.NumExtraPairs++;
                    }
                    extraSlotIdx = currentExtraSlotIdx;
                }
            }

            CompiledChannelBinding cb;
            cb.PairIdx = pairIdx;
            cb.ExtraSlotIdx = extraSlotIdx;
            cb.ChannelKind = chKind;
            cb.SrcNodeIdx = srcNodeIdx;
            cb.SrcOutIdx = srcOutIdx;
            cb.SrcPairIdx = srcOutIdx / 2;
            cb.MoveNow = false;
            const int bindIdx = static_cast<int>(np.ChannelInputs.size());
            np.ChannelInputs.push_back(cb);

            // 按 (srcNodeIdx, srcPairIdx, ChannelKind) 追踪最后一个消费者：
            // 同一通道对上的 image_chan / result_chan 各自独立移动，且同一通道成员多路引用时不会提前被移空。
            lastConsumer[BuildOutputChannelKey(srcNodeIdx, cb.SrcPairIdx, chKind)] = std::make_pair(planIdx, bindIdx);
        }
    }

    for (const auto& kv : lastConsumer) {
        const int nodeIdx = kv.second.first;
        const int bindIdx = kv.second.second;
        plan->Nodes[static_cast<size_t>(nodeIdx)].ChannelInputs[static_cast<size_t>(bindIdx)].MoveNow = true;
    }

    ComputeCompiledMaskRequirements(plan->Nodes);

    return plan;
}

std::unique_ptr<GraphExecutionSession> GraphExecutor::CreateSession(const CompiledGraphPlan& plan) {
    auto session = std::make_unique<GraphExecutionSession>();
    session->Modules.resize(plan.Nodes.size());
    for (size_t i = 0; i < plan.Nodes.size(); i++) {
        const CompiledNodePlan& np = plan.Nodes[i];
        auto factory = np.Factory ? np.Factory : (np.Type.empty() ? ModuleRegistry::Factory() : ModuleRegistry::Get(np.Type));
        if (!factory) continue;
        session->Modules[i] = factory(np.NodeId, np.Title, np.BaseProperties, nullptr);
    }
    return session;
}

std::unordered_map<int, NodePublicOutput> GraphExecutor::RunCompiled(
    const CompiledGraphPlan& plan,
    GraphExecutionSession& session,
    ExecutionContext* context) {

    ExecutionContext* ctx = context;
    if (ctx == nullptr) {
        static thread_local ExecutionContext s_ctx;
        ctx = &s_ctx;
    }

    session.LastNodeTimings.clear();
    session.LastUnregisteredNodes.clear();

    const Json* inferParamsPtr = ctx->GetPtr<Json>("infer_params");
    Json effectiveOverrides = inferParamsPtr ? ExtractEffectivePropOverrides(*inferParamsPtr) : Json::object();
    const bool hasOverrides = !effectiveOverrides.empty();
    if (hasOverrides || session.HasCustomInferParams || session.PropertiesDirty) {
        const bool needRefresh = session.PropertiesDirty || (!hasOverrides) || (effectiveOverrides != session.LastInferParams);
        if (needRefresh) {
            std::vector<Json> newProps(plan.Nodes.size());
            for (size_t i = 0; i < plan.Nodes.size(); i++) {
                const CompiledNodePlan& np = plan.Nodes[i];
                if (hasOverrides) {
                    Json merged = np.RawProperties;
                    ApplyInferParamOverrides(merged, effectiveOverrides);
                    try { NormalizeBboxProperties(merged); } catch (...) {}
                    newProps[i] = std::move(merged);
                } else {
                    newProps[i] = np.BaseProperties;
                }
            }

            std::vector<uint8_t> newReqAlways;
            std::vector<uint8_t> newReachesOut;
            if (hasOverrides) {
                detail::ComputeDownstreamMaskRequirements(
                    plan.Nodes,
                    nullptr,
                    newReqAlways,
                    newReachesOut,
                    &newProps);
            }

            session.PropertiesDirty = true;
            for (size_t i = 0; i < plan.Nodes.size(); i++) {
                BaseModule* mod = session.Modules[i].get();
                if (!mod) continue;
                mod->Properties = std::move(newProps[i]);
                mod->OnPropertiesUpdated();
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
    }

    struct NodeExecOutput final {
        ModuleChannel Main;
        std::vector<ModuleChannel> Extra;
    };

    const size_t n = plan.Nodes.size();
    auto flowRelations = FlowRelations::GetFromContext(ctx);
    std::vector<bool> nodeExecuted(n, false);
    std::vector<NodeExecOutput> nodeExecOutputs(n);
    std::vector<std::map<int, Json>> nodeScalars(n);
    std::unordered_map<int, NodePublicOutput> publicOutputs;
    publicOutputs.reserve(n);
    session.LastNodeTimings.reserve(n);

    for (size_t i = 0; i < n; i++) {
        const CompiledNodePlan& np = plan.Nodes[i];
        BaseModule* module = (i < session.Modules.size()) ? session.Modules[i].get() : nullptr;
        if (!module) {
            if (!np.Factory) {
                LogModuleNotRegistered("run", np.Type, np.NodeId, np.Title);
                UnregisteredNodeInfo info;
                info.NodeId = np.NodeId;
                info.NodeType = np.Type;
                info.NodeTitle = np.Title;
                session.LastUnregisteredNodes.push_back(std::move(info));
            }
            continue;
        }

        module->BindExecutionContext(ctx);
        if (auto* modelModule = dynamic_cast<BaseModelModule*>(module)) {
            const bool needsAlways = (session.HasSessionMaskPolicy && i < session.SessionDownstreamNeedsMaskAlways.size())
                ? (session.SessionDownstreamNeedsMaskAlways[i] != 0)
                : np.DownstreamNeedsMaskAlways;
            const bool reachesOut = (session.HasSessionMaskPolicy && i < session.SessionDownstreamReachesOutput.size())
                ? (session.SessionDownstreamReachesOutput[i] != 0)
                : np.DownstreamReachesOutput;
            modelModule->SetDownstreamMaskPolicy(needsAlways, reachesOut);
        }
        module->ExtraOutputs.clear();
        module->ScalarOutputsByName.clear();

        ModuleChannel mainCh;
        std::vector<ModuleChannel> extraChannels(static_cast<size_t>(np.NumExtraPairs));

        for (const auto& cb : np.ChannelInputs) {
            if (cb.SrcNodeIdx < 0 || static_cast<size_t>(cb.SrcNodeIdx) >= n) continue;
            if (!nodeExecuted[static_cast<size_t>(cb.SrcNodeIdx)]) continue;

            NodeExecOutput& srcOut = nodeExecOutputs[static_cast<size_t>(cb.SrcNodeIdx)];
            ModuleChannel* picked = nullptr;
            if (cb.SrcPairIdx == 0) {
                picked = &srcOut.Main;
            } else {
                const int ei = cb.SrcPairIdx - 1;
                if (ei >= 0 && ei < static_cast<int>(srcOut.Extra.size())) {
                    picked = &srcOut.Extra[static_cast<size_t>(ei)];
                }
            }
            if (picked == nullptr) continue;

            ModuleChannel& dst = (cb.PairIdx <= 0)
                ? mainCh
                : extraChannels[static_cast<size_t>(cb.ExtraSlotIdx)];

            if (cb.ChannelKind == 0) {
                if (cb.MoveNow) dst.ImageList = std::move(picked->ImageList);
                else dst.ImageList = picked->ImageList;
            } else if (cb.ChannelKind == 1) {
                if (cb.MoveNow) dst.ResultList = std::move(picked->ResultList);
                else dst.ResultList = picked->ResultList;
            } else if (cb.ChannelKind == 2) {
                if (cb.MoveNow) dst.TemplateList = std::move(picked->TemplateList);
                else dst.TemplateList = picked->TemplateList;
            }
        }

        const bool runMultiLaneModel = np.IsModelNode && (np.MultiInputEnabled || np.MaxInputPairIdx > 0);
        if (!runMultiLaneModel) {
            module->ExtraInputsIn = std::move(extraChannels);
            module->MainTemplateList = std::move(mainCh.TemplateList);
        } else {
            module->ExtraInputsIn.clear();
            module->MainTemplateList.clear();
        }

        module->ScalarInputsByIndex.clear();
        module->ScalarInputsByName.clear();
        for (const auto& sb : np.ScalarInputs) {
            if (sb.SrcNodeIdx < 0 || static_cast<size_t>(sb.SrcNodeIdx) >= n) continue;
            if (!nodeExecuted[static_cast<size_t>(sb.SrcNodeIdx)]) continue;
            const auto& srcScalars = nodeScalars[static_cast<size_t>(sb.SrcNodeIdx)];
            auto itVal = srcScalars.find(sb.SrcOutIdx);
            if (itVal == srcScalars.end()) continue;
            module->ScalarInputsByIndex[sb.InputIdx] = itVal->second;
            if (!sb.InName.empty()) {
                module->ScalarInputsByName[sb.InName] = itVal->second;
            }
        }

        ctx->Set<std::uint64_t>("__graph_current_output_mask", np.OutputMask);

        const auto nodeStart = std::chrono::steady_clock::now();
        ModuleIO io;
        std::vector<ModuleChannel> extraLanes;
        if (runMultiLaneModel) {
            const int laneEnd = (std::max)((std::max)(np.MaxInputPairIdx, 0), np.MultiInputEnabled ? 1 : 0);
            extraLanes.reserve(static_cast<size_t>(laneEnd));
            for (int lane = 0; lane <= laneEnd; lane++) {
                ModuleChannel laneCh;
                if (lane == 0) {
                    laneCh = std::move(mainCh);
                } else if (lane - 1 < static_cast<int>(extraChannels.size())) {
                    laneCh = std::move(extraChannels[static_cast<size_t>(lane - 1)]);
                }
                module->MainTemplateList = laneCh.TemplateList;
                ModuleIO laneIo = !laneCh.ImageList.empty()
                    ? module->ProcessOwned(laneCh.ImageList, std::move(laneCh.ResultList))
                    : ModuleIO(std::move(laneCh.ImageList), std::move(laneCh.ResultList), std::move(laneCh.TemplateList));
                if (lane == 0) {
                    io = std::move(laneIo);
                } else {
                    extraLanes.emplace_back(std::move(laneIo.ImageList), std::move(laneIo.ResultList), std::move(laneIo.TemplateList));
                }
            }
        } else {
            io = module->ProcessOwned(mainCh.ImageList, std::move(mainCh.ResultList));
        }
        const auto nodeEnd = std::chrono::steady_clock::now();
        const double elapsedMs = std::chrono::duration<double, std::milli>(nodeEnd - nodeStart).count();

        NodeTiming timing;
        timing.NodeId = np.NodeId;
        timing.NodeType = np.Type;
        timing.NodeTitle = np.Title;
        timing.ElapsedMs = elapsedMs > 0.0 ? elapsedMs : 0.0;
        session.LastNodeTimings.push_back(std::move(timing));

        NodeExecOutput nodeOut;
        nodeOut.Main = ModuleChannel(std::move(io.ImageList), std::move(io.ResultList), std::move(io.TemplateList));
        nodeOut.Extra = runMultiLaneModel ? std::move(extraLanes) : std::move(module->ExtraOutputs);
        flowRelations->StampChannelOutputs(nodeOut.Main.ImageList, nodeOut.Main.ResultList, false);
        for (auto& extraCh : nodeOut.Extra) {
            flowRelations->StampChannelOutputs(extraCh.ImageList, extraCh.ResultList, false);
        }
        nodeExecOutputs[i] = std::move(nodeOut);
        nodeExecuted[i] = true;

        NodePublicOutput pub;
        for (const auto& sout : np.ScalarOutputs) {
            Json val;
            bool has = false;
            if (!sout.Name.empty()) {
                auto it = module->ScalarOutputsByName.find(sout.Name);
                if (it != module->ScalarOutputsByName.end()) { val = it->second; has = true; }
            }
            if (!has) {
                auto it2 = module->ScalarOutputsByName.find(std::to_string(sout.OutputIdx));
                if (it2 != module->ScalarOutputsByName.end()) { val = it2->second; has = true; }
            }

            Json normalizedVal;
            if (sout.Kind == 0) {
                bool b = false;
                try { b = val.is_boolean() ? val.get<bool>() : (val.is_number_integer() ? (val.get<int>() != 0) : (val.is_string() ? (val.get<std::string>() == "true" || val.get<std::string>() == "1") : false)); } catch (...) { b = false; }
                normalizedVal = b;
            } else if (sout.Kind == 1) {
                int x = 0;
                try { x = val.is_number_integer() ? val.get<int>() : (val.is_number() ? static_cast<int>(std::llround(val.get<double>())) : (val.is_string() ? std::stoi(val.get<std::string>()) : 0)); } catch (...) { x = 0; }
                normalizedVal = x;
            } else {
                std::string s;
                try { s = val.is_string() ? val.get<std::string>() : val.dump(); } catch (...) { s = ""; }
                normalizedVal = s;
            }
            pub.ScalarsByIndex[sout.OutputIdx] = normalizedVal;
            nodeScalars[i][sout.OutputIdx] = std::move(normalizedVal);
        }

        publicOutputs[np.NodeId] = std::move(pub);
    }

    return publicOutputs;
}

Json GraphExecutor::LoadModels(const CompiledGraphPlan& plan, GraphExecutionSession& session, ExecutionContext* context) {
    session.LastUnregisteredNodes.clear();
    Json loadedModelMeta = Json::array();
    Json report = Json::object();
    Json items = Json::array();
    int failCount = 0;

    for (size_t i = 0; i < plan.Nodes.size(); i++) {
        const CompiledNodePlan& np = plan.Nodes[i];
        BaseModule* module = (i < session.Modules.size()) ? session.Modules[i].get() : nullptr;

        if (!np.IsModelNode) {
            if (np.Type.empty()) continue;
            if (!module && !np.Factory) {
                LogModuleNotRegistered("load", np.Type, np.NodeId, np.Title);
                UnregisteredNodeInfo info;
                info.NodeId = np.NodeId;
                info.NodeType = np.Type;
                info.NodeTitle = np.Title;
                session.LastUnregisteredNodes.push_back(std::move(info));
            } else {
                LogModuleDebug("load", np.Type, np.NodeId, np.Title);
            }
            continue;
        }

        Json item = np.ModelMetaTemplate;
        if (!np.Factory && !module) {
            LogModuleNotRegistered("load", np.Type, np.NodeId, np.Title);
            UnregisteredNodeInfo info;
            info.NodeId = np.NodeId;
            info.NodeType = np.Type;
            info.NodeTitle = np.Title;
            session.LastUnregisteredNodes.push_back(std::move(info));

            failCount++;
            item["status_code"] = 1;
            item["status_message"] = "module_not_registered";
            item.erase("model_pool_key");
            items.push_back(item);
            continue;
        }
        LogModuleDebug("load", np.Type, np.NodeId, np.Title);

        try {
            if (!module) throw std::runtime_error("module_factory_returned_null");
            module->BindExecutionContext(context);
            module->LoadModel();
            const auto* modelModule = dynamic_cast<const BaseModelModule*>(module);
            if (modelModule == nullptr || !modelModule->LoadedModel()) {
                throw std::runtime_error("model_module_did_not_expose_loaded_model");
            }
            item["model_index"] = modelModule->LoadedModel()->modelIndex;
            item["model_pool_key"] = modelModule->ModelPoolKey();
            item["model_info"] = modelModule->LoadedModel()->GetModelInfo();
            item["device_id"] = modelModule->ResolvedDeviceId();
            item["status_code"] = 0;
            item["status_message"] = "ok";
            loadedModelMeta.push_back(item);
        } catch (const std::exception& ex) {
            failCount++;
            item["status_code"] = 1;
            item["status_message"] = std::string(ex.what());
        } catch (...) {
            failCount++;
            item["status_code"] = 1;
            item["status_message"] = "unknown_exception";
        }
        if (module) module->BindExecutionContext(nullptr);

        Json publicItem = item;
        publicItem.erase("model_pool_key");
        items.push_back(std::move(publicItem));
    }

    for (const auto& info : session.LastUnregisteredNodes) {
        if (info.NodeType.rfind("model/", 0) == 0) continue;
        Json item = Json::object();
        item["node_id"] = info.NodeId;
        item["type"] = info.NodeType;
        item["title"] = info.NodeTitle;
        item["status_code"] = 1;
        item["status_message"] = "module_not_registered";
        items.push_back(std::move(item));
        failCount++;
    }

    report["code"] = (failCount == 0) ? 0 : 1;
    report["message"] = (failCount == 0) ? "all models loaded" : ("models loaded with " + std::to_string(failCount) + " error(s)");
    report["models"] = items;
    if (context != nullptr) context->Set<Json>("loaded_model_meta", std::move(loadedModelMeta));
    return report;
}

std::unordered_map<int, NodePublicOutput> GraphExecutor::Run() {
    auto plan = Compile(_nodes);
    auto session = CreateSession(*plan);
    auto out = RunCompiled(*plan, *session, _context);
    _lastNodeTimings = std::move(session->LastNodeTimings);
    _lastUnregisteredNodes = std::move(session->LastUnregisteredNodes);
    session->ResetPerRequest();
    return out;
}

std::vector<GraphExecutor::NodeTiming> GraphExecutor::GetLastNodeTimings() const {
    return _lastNodeTimings;
}

std::vector<GraphExecutor::UnregisteredNodeInfo> GraphExecutor::GetLastUnregisteredNodes() const {
    return _lastUnregisteredNodes;
}

Json GraphExecutor::LoadModels() {
    _modelLoadHolds.clear();
    auto plan = Compile(_nodes);
    auto session = CreateSession(*plan);
    Json report = LoadModels(*plan, *session, _context);
    _lastUnregisteredNodes = std::move(session->LastUnregisteredNodes);
    for (size_t i = 0; i < plan->Nodes.size() && i < session->Modules.size(); i++) {
        if (plan->Nodes[i].IsModelNode && session->Modules[i]) {
            _modelLoadHolds.push_back(std::move(session->Modules[i]));
        }
    }
    return report;
}

} // namespace flow
} // namespace dlcv_infer

