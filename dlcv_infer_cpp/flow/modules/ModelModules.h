#pragma once

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <unordered_map>

#include "dlcv_infer.h"
#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"

namespace dlcv_infer {
namespace flow {

using BoundModelMap = std::unordered_map<int, std::shared_ptr<dlcv_infer::Model>>;

namespace detail {

inline void RemoveArchiveModelIndexes(Json& pipelineRoot) {
    if (!pipelineRoot.is_object() || !pipelineRoot.contains("nodes") ||
        !pipelineRoot.at("nodes").is_array()) {
        return;
    }
    for (auto& node : pipelineRoot.at("nodes")) {
        if (!node.is_object() || node.value("type", std::string()).rfind("model/", 0) != 0 ||
            !node.contains("properties") || !node.at("properties").is_object()) {
            continue;
        }
        node.at("properties").erase("model_index");
    }
}

inline int ReadModelIndexProperty(const Json& properties) {
    if (!properties.is_object() || !properties.contains("model_index")) return -1;

    const Json& value = properties.at("model_index");
    if (value.is_number_unsigned()) {
        const std::uint64_t index = value.get<std::uint64_t>();
        if (index <= static_cast<std::uint64_t>(std::numeric_limits<int>::max())) {
            return static_cast<int>(index);
        }
    } else if (value.is_number_integer()) {
        const std::int64_t index = value.get<std::int64_t>();
        if (index >= 0 && index <= static_cast<std::int64_t>(std::numeric_limits<int>::max())) {
            return static_cast<int>(index);
        }
    }
    throw std::invalid_argument("model_index 必须是 int 范围内的非负 JSON 整数");
}

inline int ReadCapabilityIntLike(const Json& v, int dv) {
    try {
        if (v.is_number_integer()) return v.get<int>();
        if (v.is_number()) return static_cast<int>(std::llround(v.get<double>()));
        if (v.is_string()) return std::stoi(v.get<std::string>());
    } catch (...) {}
    return dv;
}

inline int FindMaxBatchSizeRecursively(const Json& token, int current) {
    int best = std::max(1, current);
    try {
        if (token.is_object()) {
            if (token.contains("max_batch_size")) {
                best = std::max(best, std::max(1, ReadCapabilityIntLike(token.at("max_batch_size"), 1)));
            }
            if (token.contains("max_batch")) {
                best = std::max(best, std::max(1, ReadCapabilityIntLike(token.at("max_batch"), 1)));
            }
            if (token.contains("batch_size")) {
                best = std::max(best, std::max(1, ReadCapabilityIntLike(token.at("batch_size"), 1)));
            }
            if (token.contains("max_shape")) {
                const Json& ms = token.at("max_shape");
                if (ms.is_array() && !ms.empty()) {
                    best = std::max(best, std::max(1, ReadCapabilityIntLike(ms.at(0), 1)));
                }
            }
            for (auto it = token.begin(); it != token.end(); ++it) {
                const std::string& key = it.key();
                // 跳过嵌套子流程结构，避免将子阶段批量上限误认为当前模型能力
                if (key == "pipeline" || key == "nodes" || key == "subflows") {
                    continue;
                }
                best = std::max(best, FindMaxBatchSizeRecursively(it.value(), best));
            }
        } else if (token.is_array()) {
            for (const auto& one : token) {
                best = std::max(best, FindMaxBatchSizeRecursively(one, best));
            }
        }
    } catch (...) {}
    return std::max(1, best);
}

inline int ReadBatchLimitFromFields(const Json& obj) {
    if (!obj.is_object()) return 0;
    int best = 0;
    if (obj.contains("max_batch_size")) {
        best = std::max(best, ReadCapabilityIntLike(obj.at("max_batch_size"), 0));
    }
    if (obj.contains("max_batch")) {
        best = std::max(best, ReadCapabilityIntLike(obj.at("max_batch"), 0));
    }
    if (obj.contains("batch_size")) {
        best = std::max(best, ReadCapabilityIntLike(obj.at("batch_size"), 0));
    }
    if (obj.contains("max_shape")) {
        const Json& ms = obj.at("max_shape");
        if (ms.is_array() && !ms.empty()) {
            best = std::max(best, ReadCapabilityIntLike(ms.at(0), 0));
        }
    }
    if (obj.contains("input_shapes")) {
        const Json& shapes = obj.at("input_shapes");
        if (shapes.is_object()) {
            best = std::max(best, ReadBatchLimitFromFields(shapes));
            for (auto it = shapes.begin(); it != shapes.end(); ++it) {
                if (it.value().is_object()) {
                    best = std::max(best, ReadBatchLimitFromFields(it.value()));
                } else if (it.value().is_array() && !it.value().empty() && it.key() == "max_shape") {
                    best = std::max(best, ReadCapabilityIntLike(it.value().at(0), 0));
                }
            }
        } else if (shapes.is_array()) {
            for (const auto& entry : shapes) {
                best = std::max(best, ReadBatchLimitFromFields(entry));
            }
        }
    }
    return best;
}

inline int FindModelBatchLimit(const Json& info) {
    int best = ReadBatchLimitFromFields(info);
    if (info.is_object() && info.contains("model_info") && info.at("model_info").is_object()) {
        const Json& mi = info.at("model_info");
        best = std::max(best, ReadBatchLimitFromFields(mi));
        if (mi.contains("model_info") && mi.at("model_info").is_object()) {
            best = std::max(best, ReadBatchLimitFromFields(mi.at("model_info")));
        }
    }
    if (best > 0) return best;

    return FindMaxBatchSizeRecursively(info, 1);
}

inline bool ReadModelSupportsVariableSizeBatch(const Json& info) {
    auto checkObj = [](const Json& obj, bool& outVal) -> bool {
        if (!obj.is_object()) return false;
        const auto it = obj.find("supports_variable_size_batch");
        if (it == obj.end()) return false;
        return TryParseBoolJson(*it, outVal, true);
    };

    bool parsed = false;
    if (checkObj(info, parsed)) return parsed;
    if (info.is_object() && info.contains("model_info") && info.at("model_info").is_object()) {
        const Json& mi = info.at("model_info");
        if (checkObj(mi, parsed)) return parsed;
        if (mi.contains("model_info") && checkObj(mi.at("model_info"), parsed)) {
            return parsed;
        }
    }
    return false;
}

inline bool ShouldPreserveMaskInFlowPolicy(
    bool hasDownstreamMaskPolicy,
    bool downstreamNeedsMaskAlways,
    bool downstreamReachesOutput,
    const ExecutionContext* context) {
    if (!hasDownstreamMaskPolicy || downstreamNeedsMaskAlways) {
        return true;
    }
    if (!downstreamReachesOutput) {
        return false;
    }
    if (context != nullptr) {
        if (const Json* inferParams = context->GetPtr<Json>("infer_params")) {
            if (inferParams->is_object()) {
                const auto it = inferParams->find("with_mask");
                if (it != inferParams->end()) {
                    bool parsed = true;
                    if (TryParseBoolJson(*it, parsed, true)) {
                        return parsed;
                    }
                }
            }
        }
    }
    return true;
}

inline std::string MakeDetBucketKey(bool supportsVarBatch, const cv::Mat& mat) {
    const int h = std::max(0, mat.rows);
    const int w = std::max(0, mat.cols);
    const int c = std::max(1, mat.channels());
    const int d = mat.depth();
    return supportsVarBatch
        ? ("var_" + std::to_string(c) + "_d" + std::to_string(d))
        : (std::to_string(h) + "x" + std::to_string(w) + "x" + std::to_string(c) + "_d" + std::to_string(d));
}

} // namespace detail
class DLCV_INFER_CPP_API ModelLifecycleReadGuard final {
public:
    ModelLifecycleReadGuard();
    ~ModelLifecycleReadGuard();
    ModelLifecycleReadGuard(const ModelLifecycleReadGuard&) = delete;
    ModelLifecycleReadGuard& operator=(const ModelLifecycleReadGuard&) = delete;

private:
    bool _ownsSharedLock = false;
};

class DLCV_INFER_CPP_API ModelLifecycleWriteGuard final {
public:
    ModelLifecycleWriteGuard();
    ~ModelLifecycleWriteGuard();
    ModelLifecycleWriteGuard(const ModelLifecycleWriteGuard&) = delete;
    ModelLifecycleWriteGuard& operator=(const ModelLifecycleWriteGuard&) = delete;

private:
    bool _ownsExclusiveLock = false;
};

struct ModelBinaryStore final {
    uint64_t StoreId = 0;
    std::unordered_map<std::string, std::shared_ptr<const std::vector<unsigned char>>> Buffers;
    std::unordered_map<std::string, std::string> Aliases;
};

class ModelPool;

class ModelPoolLease final {
public:
    ModelPoolLease() = default;
    DLCV_INFER_CPP_API ~ModelPoolLease();
    DLCV_INFER_CPP_API ModelPoolLease(ModelPoolLease&& other) noexcept;
    DLCV_INFER_CPP_API ModelPoolLease& operator=(ModelPoolLease&& other) noexcept;
    ModelPoolLease(const ModelPoolLease&) = delete;
    ModelPoolLease& operator=(const ModelPoolLease&) = delete;

    DLCV_INFER_CPP_API void Reset() noexcept;
    const std::shared_ptr<dlcv_infer::Model>& Model() const { return _model; }
    const std::string& Key() const { return _key; }
    explicit operator bool() const { return _model != nullptr; }

private:
    friend class ModelPool;
    friend class FlowGraphModel;
    bool IsCurrent() const;
    DLCV_INFER_CPP_API ModelPoolLease(
        std::shared_ptr<dlcv_infer::Model> model,
        std::string key,
        std::uint64_t entryIdentity);

    std::shared_ptr<dlcv_infer::Model> _model;
    std::string _key;
    std::uint64_t _entryIdentity = 0;
};

struct ModelPoolStats {
    size_t totalEntries = 0;
    size_t activeEntries = 0;
    size_t idleEntries = 0;
};

DLCV_INFER_CPP_API ModelPoolStats GetModelPoolStats();

/// <summary>
/// 模型池：按 model_path+device_id 缓存 dlcv_infer::Model，避免重复加载。
/// 约定：FlowGraph 内部字符串使用 UTF-8；创建 Model 时会转换为 GBK 以兼容现有 Model 构造。
/// </summary>
class ModelPool final {
public:
    static ModelPool& Instance();

    /// 获取模型，增加该 key 的引用计数。
    /// 若缓存中已存在且有效，直接返回并 +1。
    /// 若不存在，创建新的 Model 对象，refCount = 1。
    ModelPoolLease Acquire(
        const std::string& modelPathUtf8,
        int deviceId);

    ModelPoolLease AcquireBinary(
        const std::shared_ptr<const ModelBinaryStore>& store,
        const std::string& bufferKey,
        const std::string& modelName,
        int deviceId);

    ModelPoolLease RetainByKey(const std::string& key);
    static std::string MakeBinaryKey(uint64_t storeId, const std::string& bufferKey, int deviceId);

    /// 清空缓存，后续加载会重新创建模型对象。
    void Clear();
    ModelPoolStats GetStats();

    static std::string MakeKey(const std::string& modelIdentityUtf8, int deviceId);

private:
    struct Entry {
        std::shared_ptr<dlcv_infer::Model> model;
        int refCount = 0;
        std::uint64_t identity = 0;
    };

    ModelPool() = default;
    friend class ModelPoolLease;
    void ReleaseByKey(const std::string& key, std::uint64_t entryIdentity);

    std::mutex _mu;
    std::unordered_map<std::string, Entry> _cache;
    std::uint64_t _entrySequence = 0;
};

/// <summary>
/// 模型模块最小骨架：统一从输入 images 取 ModuleImage(Mat) 调用 dlcv_infer::Model。
/// </summary>
class BaseModelModule : public BaseModule {
protected:
    std::string _modelPathUtf8;
    int _modelIndex = -1;
    std::string _modelBufferKey;
    int _deviceId = 0;
    int _resolvedDeviceId = 0;
    int _configuredBatchSize = 0;
    mutable bool _cachedCapabilitiesLoaded = false;
    mutable int _cachedModelBatchLimit = 0;
    mutable bool _cachedSupportsVariableSizeBatch = false;
    bool _hasDownstreamMaskPolicy = false;
    bool _downstreamNeedsMaskAlways = true;
    bool _downstreamReachesOutput = true;
    std::shared_ptr<dlcv_infer::Model> _model;
    ModelPoolLease _modelLease;

    void RefreshBaseProperties() {
        _configuredBatchSize = ReadInt("batch_size", 0);
    }

    void EnsureModelCapabilitiesLoaded() const;
    int ResolveEffectiveBatchLimit() const;
    bool SupportsVariableSizeBatch() const;
    bool ShouldEmitMaskIdentityInFlow() const {
        return !_hasDownstreamMaskPolicy || _downstreamReachesOutput;
    }

    bool ShouldPreserveMaskInFlow() const {
        return detail::ShouldPreserveMaskInFlowPolicy(
            _hasDownstreamMaskPolicy,
            _downstreamNeedsMaskAlways,
            _downstreamReachesOutput,
            Context);
    }

public:
    BaseModelModule(int nodeId,
                    const std::string& title = std::string(),
                    const Json& properties = Json::object(),
                    ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        _modelPathUtf8 = ReadString("model_path", std::string());
        _modelIndex = detail::ReadModelIndexProperty(Properties);
        _modelBufferKey = ReadString("model_buffer_key", std::string());
        _deviceId = ReadInt("device_id", 0);
        _resolvedDeviceId = _deviceId;
        RefreshBaseProperties();
    }

    ~BaseModelModule() = default;

    void LoadModel() override;
    void SetDownstreamMaskPolicy(bool needsMaskAlways, bool reachesOutput) {
        _hasDownstreamMaskPolicy = true;
        _downstreamNeedsMaskAlways = needsMaskAlways;
        _downstreamReachesOutput = reachesOutput;
    }
    void OnPropertiesUpdated() override {
        RefreshBaseProperties();
    }
    const std::string& ModelPathUtf8() const { return _modelPathUtf8; }
    const std::string& ModelPoolKey() const { return _modelLease.Key(); }
    int ResolvedDeviceId() const { return _resolvedDeviceId; }
    const std::shared_ptr<dlcv_infer::Model>& LoadedModel() const {
        return _model ? _model : _modelLease.Model();
    }
};

/// <summary>
/// model/det：检测/旋转框检测/实例分割等均可通过参数配置；此处做通用直通调用。
/// </summary>
class DetModelModule : public BaseModelModule {
protected:
    Json _baseInferParams = Json::object();
    bool _includeMask = true;
    Json _cachedInferParams = Json::object();
    int _cachedInferParamsBatch = -1;

    virtual bool IsClsModel() const { return false; }
    void RefreshDetProperties(bool isClsModel);

public:
    DetModelModule(int nodeId,
                   const std::string& title = std::string(),
                   const Json& properties = Json::object(),
                   ExecutionContext* context = nullptr)
        : BaseModelModule(nodeId, title, properties, context) {
        RefreshDetProperties(false);
    }

    void OnPropertiesUpdated() override {
        BaseModelModule::OnPropertiesUpdated();
        RefreshDetProperties(IsClsModel());
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override;
};

class RotatedBBoxModelModule : public DetModelModule { public: using DetModelModule::DetModelModule; };
class InstanceSegModelModule : public DetModelModule { public: using DetModelModule::DetModelModule; };
class SemanticSegModelModule : public DetModelModule { public: using DetModelModule::DetModelModule; };

/// <summary>
/// 分类模型：复用 det 骨架，并确保 bbox 至少覆盖整图（对齐 C# ClsModel）。
/// </summary>
class ClsModelModule : public DetModelModule {
private:
    bool _useAffineImage = true;
    int _topK = 1;

    bool IsClsModel() const override { return true; }
    void RefreshClsProperties() {
        _useAffineImage = ReadBool("use_affine_img", true);
        _topK = std::max(0, ReadInt("top_k", 1));
    }

public:
    ClsModelModule(int nodeId,
                   const std::string& title = std::string(),
                   const Json& properties = Json::object(),
                   ExecutionContext* context = nullptr)
        : DetModelModule(nodeId, title, properties, context) {
        RefreshDetProperties(true);
        RefreshClsProperties();
    }

    void OnPropertiesUpdated() override {
        DetModelModule::OnPropertiesUpdated();
        RefreshClsProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override;
};

/// <summary>
/// OCR 模型：默认整串输出，逐字符模式保留解码顺序。
/// </summary>
class OcrModelModule : public DetModelModule {
private:
    bool _useAffineImage = true;

    void RefreshOcrProperties() {
        _useAffineImage = ReadBool("use_affine_img", true);
        if (_baseInferParams.contains("character_mode")) _baseInferParams["character_mode"] = ReadBool("character_mode", false);
    }

public:
    OcrModelModule(int nodeId,
                   const std::string& title = std::string(),
                   const Json& properties = Json::object(),
                   ExecutionContext* context = nullptr)
        : DetModelModule(nodeId, title, properties, context) {
        RefreshOcrProperties();
    }

    void OnPropertiesUpdated() override {
        DetModelModule::OnPropertiesUpdated();
        RefreshOcrProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override;
};

} // namespace flow
} // namespace dlcv_infer

