#pragma once

#include <map>
#include <string>
#include <vector>

#include "flow/ExecutionContext.h"
#include "flow/FlowIndex.h"
#include "flow/FlowTypes.h"

namespace dlcv_infer {
namespace flow {

/// <summary>
/// 模块基类：统一签名 Process(image_list, result_list) -> ModuleIO
/// 约定：
/// - image_list 以 ModuleImage 承载（含 TransformState 与 OriginalImage）
/// - result_list / template_list 用 nlohmann::json 数组承载（保持通用、便于扩展）
/// - ExtraInputsIn / ExtraOutputs 由 GraphExecutor 填充
/// - ScalarInputs/Outputs 用于标量端口（bool/int/string等），GraphExecutor 负责注入与导出
/// </summary>
class BaseModule {
public:
    int NodeId = 0;
    std::string Title;
    Json Properties = Json::object();
    ExecutionContext* Context = nullptr;

    // 额外输入/输出对，索引与执行器的“扩展端口对”对应
    std::vector<ModuleChannel> ExtraInputsIn;
    std::vector<ModuleChannel> ExtraOutputs;

    // 主对模版输入（JSON 数组）
    Json MainTemplateList = Json::array();

    // 标量输入/输出（按索引与名称）
    std::map<int, Json> ScalarInputsByIndex;
    std::map<std::string, Json> ScalarInputsByName;
    std::map<std::string, Json> ScalarOutputsByName;

    BaseModule(int nodeId,
               std::string title = std::string(),
               Json properties = Json::object(),
               ExecutionContext* context = nullptr)
        : NodeId(nodeId),
          Title(std::move(title)),
          Properties(std::move(properties)),
          Context(context) {}

    virtual ~BaseModule() = default;

    /// <summary>
    /// 可选：模型预加载。默认不做任何事；model/* 模块可覆写以提前加载模型。
    /// </summary>
    virtual void LoadModel() {}

    /// <summary>
    /// 属性被运行时覆盖后刷新模块缓存的属性解析结果。
    /// </summary>
    virtual void OnPropertiesUpdated() {}

    /// <summary>
    /// 绑定本次请求的执行上下文，供缓存节点跨请求复用。
    /// </summary>
    void BindExecutionContext(ExecutionContext* context) {
        Context = context;
    }

    /// <summary>
    /// 清理单次请求期间产生的输入/输出通道与上下文指针，保留已加载模型与属性缓存。
    /// </summary>
    void ResetPerRequestState() {
        ExtraInputsIn.clear();
        ExtraOutputs.clear();
        MainTemplateList = Json::array();
        ScalarInputsByIndex.clear();
        ScalarInputsByName.clear();
        ScalarOutputsByName.clear();
        Context = nullptr;
    }

    /// <summary>
    /// 可选：基于统一 FlowItem 序列处理，子类覆写 UsesFlowItems() 返回 true 并实现 ProcessItems 即可。
    /// </summary>
    virtual bool UsesFlowItems() const { return false; }
    virtual bool PreserveInputImages() const { return false; }
    virtual bool IncludeUnmatchedImages() const { return true; }

    virtual std::vector<FlowItem> ProcessItems(const std::vector<FlowItem>& items) {
        return items;
    }

    /// <summary>
    /// 默认透传或自动调度 ProcessItems：不改变原有 Process 签名，兼容所有既有模块。
    /// </summary>
    virtual ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) {
        if (UsesFlowItems()) {
            auto relations = GetFlowRelations();
            relations->RegisterImages(imageList);
            PackedFlowChannel packed = PackFlowItems(
                imageList, resultList, relations.get(), IncludeUnmatchedImages());
            const std::vector<FlowItem> outItems = ProcessItems(packed.Items);
            return UnpackFlowItems(outItems, &packed, PreserveInputImages(), relations.get());
        }
        return ModuleIO(imageList, resultList, Json::array());
    }

    /// <summary>
    /// 可选：接收可移动的 result_list，热点模块可覆写以减少 JSON 深拷贝。
    /// 默认回落到只读 Process。
    /// </summary>
    virtual ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) {
        return Process(imageList, resultList);
    }

protected:
    // ---- FlowIndex helpers ----
    std::shared_ptr<FlowRelations> GetFlowRelations() const {
        return FlowRelations::GetFromContext(Context);
    }

    ChannelMatcher MatchChannel(const std::vector<ModuleImage>& images) const {
        auto relations = GetFlowRelations();
        relations->RegisterImages(images);
        return ChannelMatcher(images, std::move(relations));
    }

    PackedFlowChannel PackItems(const std::vector<ModuleImage>& images,
                                const Json& results,
                                bool includeUnmatchedImages = true,
                                bool foldIndices = false) const {
        auto relations = GetFlowRelations();
        relations->RegisterImages(images);
        return PackFlowItems(images, results, relations.get(), includeUnmatchedImages, foldIndices);
    }

    ModuleIO UnpackItems(const std::vector<FlowItem>& items,
                         const PackedFlowChannel* packed = nullptr,
                         bool preserveInputImages = false) const {
        auto relations = GetFlowRelations();
        return UnpackFlowItems(items, packed, preserveInputImages, relations.get());
    }

    void SetExtraItems(size_t slotIndex,
                       const std::vector<FlowItem>& items,
                       const PackedFlowChannel* packed = nullptr,
                       bool preserveInputImages = false) {
        ModuleIO io = UnpackItems(items, packed, preserveInputImages);
        if (ExtraOutputs.size() <= slotIndex) {
            ExtraOutputs.resize(slotIndex + 1);
        }
        ExtraOutputs[slotIndex] = ModuleChannel(
            std::move(io.ImageList), std::move(io.ResultList), std::move(io.TemplateList));
    }

    FlowResultLookup LookupResults(const Json& sourceResults,
                                   const std::vector<ModuleImage>& sourceImages,
                                   bool allowParent = true,
                                   bool allowLegacyFallback = true) const {
        auto relations = GetFlowRelations();
        relations->RegisterImages(sourceImages);
        return FlowResultLookup(sourceResults, sourceImages, std::move(relations), allowParent, allowLegacyFallback);
    }

    // ---- Properties helpers (best-effort) ----
    std::string ReadString(const std::string& key, const std::string& dv) const {
        try {
            if (Properties.is_object() && Properties.contains(key)) {
                const auto& v = Properties.at(key);
                if (v.is_string()) {
                    const std::string s = v.get<std::string>();
                    return s.empty() ? dv : s;
                }
                if (!v.is_null()) return v.dump();
            }
        } catch (...) {}
        return dv;
    }

    int ReadInt(const std::string& key, int dv) const {
        try {
            if (Properties.is_object() && Properties.contains(key)) {
                const auto& v = Properties.at(key);
                if (v.is_number_integer()) return v.get<int>();
                if (v.is_number()) return static_cast<int>(std::llround(v.get<double>()));
                if (v.is_string()) return std::stoi(v.get<std::string>());
            }
        } catch (...) {}
        return dv;
    }

    double ReadDouble(const std::string& key, double dv) const {
        try {
            if (Properties.is_object() && Properties.contains(key)) {
                const auto& v = Properties.at(key);
                if (v.is_number()) return v.get<double>();
                if (v.is_string()) return std::stod(v.get<std::string>());
            }
        } catch (...) {}
        return dv;
    }

    bool ReadBool(const std::string& key, bool dv) const {
        try {
            if (Properties.is_object() && Properties.contains(key)) {
                const auto& v = Properties.at(key);
                if (v.is_boolean()) return v.get<bool>();
                if (v.is_number_integer()) return v.get<int>() != 0;
                if (v.is_string()) {
                    const auto s = v.get<std::string>();
                    if (s == "1" || s == "true" || s == "True" || s == "TRUE") return true;
                    if (s == "0" || s == "false" || s == "False" || s == "FALSE") return false;
                }
            }
        } catch (...) {}
        return dv;
    }
};

/// <summary>
/// 输入模块基类：忽略输入，由 Generate 产生首对输出
/// </summary>
class BaseInputModule : public BaseModule {
public:
    using BaseModule::BaseModule;
    virtual ~BaseInputModule() = default;

    virtual ModuleIO Generate() {
        return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
    }

    ModuleIO Process(const std::vector<ModuleImage>& /*imageList*/, const Json& /*resultList*/) override {
        return Generate();
    }
};

} // namespace flow
} // namespace dlcv_infer

