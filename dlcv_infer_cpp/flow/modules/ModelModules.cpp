#include "flow/modules/ModelModules.h"
#include "flow/GraphExecutor.h"
#include "ClsRescalePadSpec.h"

#include <algorithm>
#include <cmath>
#include <limits>
#include <mutex>
#include <shared_mutex>
#include <stdexcept>
#include <typeinfo>
#include <unordered_map>
#include <unordered_set>
#include <utility>

#include "opencv2/imgproc.hpp"

#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

namespace {

std::shared_mutex g_modelLifecycleMutex;
thread_local unsigned int g_modelLifecycleReadDepth = 0;
thread_local unsigned int g_modelLifecycleWriteDepth = 0;

} // namespace

ModelLifecycleReadGuard::ModelLifecycleReadGuard() {
    if (g_modelLifecycleWriteDepth > 0) {
        ++g_modelLifecycleReadDepth;
        return;
    }
    if (g_modelLifecycleReadDepth == 0) {
        g_modelLifecycleMutex.lock_shared();
        _ownsSharedLock = true;
    }
    ++g_modelLifecycleReadDepth;
}

ModelLifecycleReadGuard::~ModelLifecycleReadGuard() {
    if (g_modelLifecycleReadDepth == 0) return;
    --g_modelLifecycleReadDepth;
    if (_ownsSharedLock) g_modelLifecycleMutex.unlock_shared();
}

ModelLifecycleWriteGuard::ModelLifecycleWriteGuard() {
    if (g_modelLifecycleWriteDepth > 0) {
        ++g_modelLifecycleWriteDepth;
        return;
    }
    if (g_modelLifecycleReadDepth > 0) {
        throw std::logic_error("FreeAllModels cannot run during a model operation on the same thread");
    }
    g_modelLifecycleMutex.lock();
    g_modelLifecycleWriteDepth = 1;
    _ownsExclusiveLock = true;
}

ModelLifecycleWriteGuard::~ModelLifecycleWriteGuard() {
    if (g_modelLifecycleWriteDepth == 0) return;
    --g_modelLifecycleWriteDepth;
    if (_ownsExclusiveLock) g_modelLifecycleMutex.unlock();
}

ModelPoolLease::ModelPoolLease(
    std::shared_ptr<dlcv_infer::Model> model,
    std::string key,
    std::uint64_t entryIdentity)
    : _model(std::move(model)),
      _key(std::move(key)),
      _entryIdentity(entryIdentity) {}

ModelPoolLease::~ModelPoolLease() {
    Reset();
}

ModelPoolLease::ModelPoolLease(ModelPoolLease&& other) noexcept
    : _model(std::move(other._model)),
      _key(std::move(other._key)),
      _entryIdentity(other._entryIdentity) {
    other._entryIdentity = 0;
    other._key.clear();
}

ModelPoolLease& ModelPoolLease::operator=(ModelPoolLease&& other) noexcept {
    if (this == &other) return *this;
    Reset();
    _model = std::move(other._model);
    _key = std::move(other._key);
    _entryIdentity = other._entryIdentity;
    other._entryIdentity = 0;
    other._key.clear();
    return *this;
}

void ModelPoolLease::Reset() noexcept {
    try {
        ModelLifecycleReadGuard lifecycleGuard;
        if (!_key.empty() && _entryIdentity != 0) {
            ModelPool::Instance().ReleaseByKey(_key, _entryIdentity);
        }
        _entryIdentity = 0;
        _key.clear();
        _model.reset();
    } catch (...) {
        _entryIdentity = 0;
        _key.clear();
        _model.reset();
    }
}

bool ModelPoolLease::IsCurrent() const {
    if (!_model || _key.empty() || _entryIdentity == 0) return false;
    auto& pool = ModelPool::Instance();
    std::lock_guard<std::mutex> lock(pool._mu);
    const auto it = pool._cache.find(_key);
    return it != pool._cache.end() && it->second.identity == _entryIdentity;
}

std::string ModelPool::MakeKey(const std::string& modelIdentityUtf8, int deviceId) {
    return modelIdentityUtf8 + "|dev:" + std::to_string(deviceId);
}

std::string ModelPool::MakeBinaryKey(uint64_t storeId, const std::string& bufferKey, int deviceId) {
    return "memory:" + std::to_string(storeId) + ":" + bufferKey + "|dev:" + std::to_string(deviceId);
}

ModelPool& ModelPool::Instance() {
    static ModelPool s;
    return s;
}

ModelPoolLease ModelPool::Acquire(
    const std::string& modelPathUtf8,
    int deviceId) {
    ModelLifecycleReadGuard lifecycleGuard;
    if (modelPathUtf8.empty()) {
        throw std::invalid_argument("model_path is empty");
    }
    const std::string key = ModelPool::MakeKey(modelPathUtf8, deviceId);
    {
        std::lock_guard<std::mutex> lk(_mu);
        const auto it = _cache.find(key);
        if (it != _cache.end() && it->second.model) {
            it->second.refCount++;
            return ModelPoolLease(it->second.model, key, it->second.identity);
        }
    }

    // FlowGraph 内部按 UTF-8 存储；现有 dlcv_infer::Model 构造函数按“输入为 GBK”处理
    const std::string gbkPath = dlcv_infer::convertUtf8ToGbk(modelPathUtf8);
    auto model = std::make_shared<dlcv_infer::Model>(gbkPath, deviceId);
    std::lock_guard<std::mutex> lk(_mu);
    const auto existing = _cache.find(key);
    if (existing != _cache.end() && existing->second.model) {
        ++existing->second.refCount;
        return ModelPoolLease(existing->second.model, key, existing->second.identity);
    }
    Entry entry;
    entry.model = model;
    entry.refCount = 1;
    entry.identity = ++_entrySequence;
    if (entry.identity == 0) entry.identity = ++_entrySequence;
    const std::uint64_t entryIdentity = entry.identity;
    _cache[key] = std::move(entry);
    return ModelPoolLease(std::move(model), key, entryIdentity);
}

ModelPoolLease ModelPool::AcquireBinary(
    const std::shared_ptr<const ModelBinaryStore>& store,
    const std::string& bufferKey,
    const std::string& modelName,
    int deviceId) {
    ModelLifecycleReadGuard lifecycleGuard;
    if (!store) {
        throw std::invalid_argument("流程模型字节存储为空");
    }
    const auto bufferIt = store->Buffers.find(bufferKey);
    if (bufferIt == store->Buffers.end() || !bufferIt->second || bufferIt->second->empty()) {
        throw std::runtime_error("流程模型中未找到子模型数据: " + modelName);
    }

    const std::string key = ModelPool::MakeBinaryKey(store->StoreId, bufferKey, deviceId);
    {
        std::lock_guard<std::mutex> lk(_mu);
        const auto it = _cache.find(key);
        if (it != _cache.end() && it->second.model) {
            ++it->second.refCount;
            return ModelPoolLease(it->second.model, key, it->second.identity);
        }
    }
    std::shared_ptr<dlcv_infer::Model> model(
        new dlcv_infer::Model(bufferIt->second, modelName, deviceId));
    std::lock_guard<std::mutex> lk(_mu);
    const auto existing = _cache.find(key);
    if (existing != _cache.end() && existing->second.model) {
        ++existing->second.refCount;
        return ModelPoolLease(existing->second.model, key, existing->second.identity);
    }
    Entry entry;
    entry.model = model;
    entry.refCount = 1;
    entry.identity = ++_entrySequence;
    if (entry.identity == 0) entry.identity = ++_entrySequence;
    const auto identity = entry.identity;
    _cache.emplace(key, std::move(entry));
    return ModelPoolLease(std::move(model), key, identity);
}

ModelPoolLease ModelPool::RetainByKey(const std::string& key) {
    ModelLifecycleReadGuard lifecycleGuard;
    std::lock_guard<std::mutex> lk(_mu);
    const auto it = _cache.find(key);
    if (it == _cache.end() || !it->second.model) return ModelPoolLease();
    ++it->second.refCount;
    return ModelPoolLease(it->second.model, key, it->second.identity);
}

void ModelPool::ReleaseByKey(const std::string& key, std::uint64_t entryIdentity) {
    if (key.empty() || entryIdentity == 0) return;
    std::shared_ptr<dlcv_infer::Model> releasedModel;
    {
        std::lock_guard<std::mutex> lk(_mu);
        const auto it = _cache.find(key);
        if (it == _cache.end() || it->second.identity != entryIdentity) return;
        if (--it->second.refCount <= 0) {
            releasedModel = std::move(it->second.model);
            _cache.erase(it);
        }
    }
}

void ModelPool::Clear() {
    std::lock_guard<std::mutex> lk(_mu);
    _cache.clear();
}

ModelPoolStats ModelPool::GetStats() {
    std::lock_guard<std::mutex> lk(_mu);
    ModelPoolStats stats;
    stats.totalEntries = _cache.size();
    for (const auto& item : _cache) {
        if (item.second.refCount > 0) {
            ++stats.activeEntries;
        } else {
            ++stats.idleEntries;
        }
    }
    return stats;
}

ModelPoolStats GetModelPoolStats() {
    return ModelPool::Instance().GetStats();
}

static std::string GetFileNameOnlyLocal(const std::string& path) {
    if (path.empty()) return std::string();
    const size_t pos = path.find_last_of("/\\");
    if (pos == std::string::npos) return path;
    return path.substr(pos + 1);
}

void BaseModelModule::LoadModel() {
    if (_model || _modelLease) return;

    int deviceId = _deviceId;
    try {
        if (Context != nullptr) {
            deviceId = Context->Get<int>("device_id", deviceId);
        }
    } catch (...) {}

    _resolvedDeviceId = deviceId;
    if (_modelIndex >= 0) {
        if (Context != nullptr) {
            const auto boundModels = Context->Get<std::shared_ptr<const BoundModelMap>>(
                "bound_models_by_index", std::shared_ptr<const BoundModelMap>());
            if (boundModels) {
                const auto it = boundModels->find(_modelIndex);
                if (it != boundModels->end() && it->second) {
                    _model = it->second;
                    return;
                }
            }
        }

        auto model = std::make_shared<dlcv_infer::Model>();
        model->modelIndex = _modelIndex;
        model->OwnModelIndex = false;
        (void)model->GetModelInfo();
        _model = std::move(model);
        return;
    }
    if (!_modelBufferKey.empty()) {
        if (Context == nullptr) {
            throw std::runtime_error("流程模型缺少执行上下文");
        }
        const auto store = Context->Get<std::shared_ptr<const ModelBinaryStore>>(
            "model_binary_store",
            std::shared_ptr<const ModelBinaryStore>());
        std::string modelName = ReadString("model_name", std::string());
        if (modelName.empty()) modelName = GetFileNameOnlyLocal(_modelPathUtf8);
        if (modelName.empty()) modelName = _modelBufferKey;
        _modelLease = ModelPool::Instance().AcquireBinary(store, _modelBufferKey, modelName, deviceId);
        return;
    }

    _modelLease = ModelPool::Instance().Acquire(_modelPathUtf8, deviceId);
}

// 模型参数默认透传，移除流程资源、图像输入和由执行器计算的批次。
static Json ModelInferParams(const Json& properties) {
    Json params = Json::object();
    if (!properties.is_object()) return params;
    static const std::unordered_set<std::string> reserved = {
        "model_path", "model_path_original", "model_index", "model_name", "model_buffer_key",
        "model_bytes", "model_data", "device_id", "rpc_mode", "use_affine_img", "frontend_preview",
        "img", "ref_img_path", "image", "results", "node_id", "max_shape", "max_batch_size", "batch_size"
    };
    for (auto it = properties.begin(); it != properties.end(); ++it) {
        if (it.value().is_null() || it.key().rfind("_", 0) == 0 || reserved.count(it.key())) continue;
        params[it.key()] = it.value();
    }
    return params;
}

static Json ConvertSampleResultToLocalSamples(
    dlcv_infer::SampleResult& sr, bool includeMask, FlowMaskPolicy* deferred) {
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
            if (deferred && deferred->TryDefer(obj.mask, deferredIndex)) {
                o["_flow_mask_index"] = deferredIndex;
                o["with_mask"] = false;
            } else {
                o["with_mask"] = withMask;
                o["mask_rle"] = MatToMaskInfo(obj.mask);
            }
        } else {
            o["with_mask"] = withMask && !deferred;
        }
        obj.mask.release();
        list.push_back(std::move(o));
    }
    return list;
}

static int ReadIntLike(const Json& v, int dv) {
    try {
        if (v.is_number_integer()) return v.get<int>();
        if (v.is_number()) return static_cast<int>(std::llround(v.get<double>()));
        if (v.is_string()) return std::stoi(v.get<std::string>());
    } catch (...) {}
    return dv;
}

static int FindMaxBatchSizeRecursively(const Json& token, int current) {
    int best = std::max(1, current);
    try {
        if (token.is_object()) {
            if (token.contains("max_batch_size")) {
                best = std::max(best, std::max(1, ReadIntLike(token.at("max_batch_size"), 1)));
            }
            if (token.contains("max_batch")) {
                best = std::max(best, std::max(1, ReadIntLike(token.at("max_batch"), 1)));
            }
            if (token.contains("batch_size")) {
                best = std::max(best, std::max(1, ReadIntLike(token.at("batch_size"), 1)));
            }
            if (token.contains("max_shape")) {
                const Json& ms = token.at("max_shape");
                if (ms.is_array() && !ms.empty()) {
                    best = std::max(best, std::max(1, ReadIntLike(ms.at(0), 1)));
                }
            }
            for (auto it = token.begin(); it != token.end(); ++it) {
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

int BaseModelModule::ResolveEffectiveBatchLimit() const {
    if (_cachedModelBatchLimit <= 0) {
        const auto model = LoadedModel();
        if (model) {
            try {
                const Json info = model->GetModelInfo();
                _stretch = detail::FixedStretchResizeSpec::Parse(info);
                bool isPlain = false;
                try { (void)model->GetDvsModelInfo(); } catch (const std::runtime_error& ex) { isPlain = std::string(ex.what()) == "GetDvsModelInfo 仅支持流程模型"; } catch (...) {}
                if (!isPlain) _stretch.Channels = 0;
                _cachedModelBatchLimit = _stretch.ResolveBatch(FindMaxBatchSizeRecursively(info, 1));
            } catch (...) { _cachedModelBatchLimit = 1; }
        }
    }
    return _stretch.ResolveBatch(_cachedModelBatchLimit, _configuredBatchSize);
}

void DetModelModule::RefreshDetProperties(bool isClsModel) {
    Json p = ModelInferParams(Properties);
    // 旧流程允许将数值和开关存为字符串。新参数保留原始 JSON 类型。
    for (const auto* key : {"threshold", "iou_threshold", "epsilon"}) {
        if (p.contains(key) && p.at(key).is_string()) p[key] = ReadDouble(key, 0.0);
    }
    if (p.contains("top_k") && p.at("top_k").is_string()) p["top_k"] = ReadInt("top_k", 1);
    if (p.contains("return_polygon")) p["return_polygon"] = ReadBool("return_polygon", false);
    if (isClsModel && !p.contains("threshold")) p["threshold"] = 0.0;
    _includeMask = ReadBool("with_mask", true);
    if (p.contains("with_mask")) p["with_mask"] = _includeMask;
    _baseInferParams = std::move(p);
    _cachedInferParams = Json::object();
    _cachedInferParamsBatch = -1;
}

static double ReadScoreForSort(const Json& token) {
    try {
        if (token.is_object() && token.contains("score")) {
            const Json& score = token.at("score");
            if (score.is_number()) return score.get<double>();
            if (score.is_string()) return std::stod(score.get<std::string>());
        }
    } catch (...) {}
    return 0.0;
}

static void KeepTopKByScore(Json& samples, int topK) {
    if (!samples.is_array() || topK <= 0 || static_cast<int>(samples.size()) <= topK) return;

    std::vector<Json> ordered;
    ordered.reserve(samples.size());
    for (const auto& sample : samples) {
        ordered.push_back(sample);
    }

    std::stable_sort(ordered.begin(), ordered.end(), [](const Json& a, const Json& b) {
        return ReadScoreForSort(a) > ReadScoreForSort(b);
    });

    Json trimmed = Json::array();
    for (int i = 0; i < topK && i < static_cast<int>(ordered.size()); i++) {
        trimmed.push_back(ordered[static_cast<size_t>(i)]);
    }
    samples = std::move(trimmed);
}

ModuleIO DetModelModule::Process(const std::vector<ModuleImage>& imageList, const Json& /*resultList*/) {
    const std::vector<ModuleImage>& images = imageList;
    std::vector<ModuleImage> outImages;
    Json outResults = Json::array();
    if (images.empty()) {
        return ModuleIO{ std::move(outImages), std::move(outResults) };
    }

    LoadModel();

    auto policy = Context ? Context->Get<std::shared_ptr<FlowMaskPolicy>>("flow_mask_policy") : nullptr;
    auto need = FlowMaskPolicy::Preserve;
    if (policy) {
        const auto it = policy->Models.find(NodeId);
        if (it != policy->Models.end()) need = it->second;
    }
    const bool includeMask = _includeMask && need != FlowMaskPolicy::Skip;
    FlowMaskPolicy* deferred = need == FlowMaskPolicy::DedupOnly ? policy.get() : nullptr;

    int effectiveBatch = ResolveEffectiveBatchLimit();
    auto safeInfo = [&]() -> Json { try { return LoadedModel()->GetModelInfo(); } catch (...) { return Json::object(); } };
    const auto& ti = typeid(*this);
    const bool boxType = ti == typeid(DetModelModule) || ti == typeid(RotatedBBoxModelModule);
    bool inferWithMask = includeMask || forceInferMask || !boxType || !detail::ClsRescalePadSpec::CanOmitInferMask(safeInfo());
    detail::ClsRescalePadSpec spec{};
    const bool allValid = images.size() >= 2 && std::all_of(images.begin(), images.end(), [](const ModuleImage& img) { return !img.ImageObject.empty(); });
    if (IsClsModel() && effectiveBatch > 1 && allValid) spec = detail::ClsRescalePadSpec::Parse(safeInfo());
    if (spec.maxBatch > 0) effectiveBatch = std::min(effectiveBatch, spec.maxBatch);
    if (_cachedInferParamsBatch != effectiveBatch || _cachedInferParams.at("with_mask") != inferWithMask) {
        _cachedInferParams = _baseInferParams;
        _cachedInferParams["batch_size"] = effectiveBatch;
        _cachedInferParams["with_mask"] = inferWithMask;
        _cachedInferParamsBatch = effectiveBatch;
    }
    const bool allowStretch = effectiveBatch > 1 &&
        !dynamic_cast<const SemanticSegModelModule*>(this) &&
        !dynamic_cast<const ClsModelModule*>(this) &&
        !dynamic_cast<const OcrModelModule*>(this) &&
        !(_cachedInferParams.contains("return_polygon") && _cachedInferParams.at("return_polygon").is_boolean() &&
          _cachedInferParams.at("return_polygon").get<bool>());
    detail::FixedStretchResizeSpec activeStretch = allowStretch ? _stretch : detail::FixedStretchResizeSpec();
    if (dynamic_cast<const InstanceSegModelModule*>(this) && activeStretch.IsValid()) activeStretch.AllowRotated = false;
    std::vector<cv::Mat> rgbInputs;
    std::vector<ModuleImage> wraps;
    std::vector<int> sourceIndices;
    std::unordered_map<std::string, std::vector<int>> buckets;
    std::unordered_map<std::string, int64_t> bucketAreas, bucketBytes;

    // 1) 收集可用输入并仅按目标 shape 分桶，零临时图像预分配。
    for (size_t i = 0; i < images.size(); i++) {
        const ModuleImage& wrap = images[i];
        const cv::Mat& mat = wrap.ImageObject;
        if (mat.empty()) continue;

        int64_t bytes = 0;
        std::string key;
        int64_t area = 0;
        if (activeStretch.IsValid()) {
            key = activeStretch.BucketKey(mat);
            area = static_cast<int64_t>(mat.rows) * mat.cols;
        } else {
            int nw = 0, nh = 0, pw = 0, ph = 0;
            const bool planned = spec.TryPlan(mat, nw, nh, pw, ph, bytes);
            const int h = planned ? ph : std::max(0, mat.rows);
            const int w = planned ? pw : std::max(0, mat.cols);
            const int c = std::max(1, mat.channels());
            key = std::to_string(h) + "x" + std::to_string(w) + "x" + std::to_string(c);
            area = static_cast<int64_t>(h) * w;
        }
        const int localIdx = static_cast<int>(rgbInputs.size());
        rgbInputs.push_back(mat);
        wraps.push_back(wrap);
        sourceIndices.push_back(static_cast<int>(i));

        auto it = buckets.find(key);
        if (it == buckets.end()) {
            buckets[key] = std::vector<int>();
            bucketAreas[key] = area;
            bucketBytes[key] = 0;
        }
        if (bytes > bucketBytes[key]) bucketBytes[key] = bytes;
        buckets[key].push_back(localIdx);
    }

    std::vector<Json> sampleByLocal(rgbInputs.size(), Json::array());
    const dlcv_infer::json& paramsToPass = _cachedInferParams;

    // 2) 按桶面积从大到小执行 batch，并回填到 local 下标
    std::vector<std::string> bucketKeys;
    bucketKeys.reserve(buckets.size());
    for (const auto& kv : buckets) bucketKeys.push_back(kv.first);
    std::sort(bucketKeys.begin(), bucketKeys.end(), [&bucketAreas](const std::string& a, const std::string& b) {
        const int64_t aa = bucketAreas.count(a) ? bucketAreas.at(a) : 0;
        const int64_t bb = bucketAreas.count(b) ? bucketAreas.at(b) : 0;
        if (aa != bb) return aa > bb;
        return a < b;
    });

    auto addTiming = [&]() {
        try {
            if (Context != nullptr) {
                double prev = Context->Get<double>("flow_dlcv_infer_ms_acc", 0.0), sdkMs = 0.0, totalMs = 0.0;
                dlcv_infer::Model::GetLastInferTiming(sdkMs, totalMs);
                if (sdkMs <= 0.0) sdkMs = totalMs;
                if (sdkMs > 0.0) Context->Set<double>("flow_dlcv_infer_ms_acc", prev + sdkMs);
            }
        } catch (...) {}
    };
    for (const auto& key : bucketKeys) {
        if (activeStretch.IsValid()) {
            activeStretch.RunBucket(rgbInputs, buckets[key], effectiveBatch, includeMask, [&](const std::vector<cv::Mat>& chunkMats, bool retry) {
                Json single;
                if (retry) {
                    single = _cachedInferParams;
                    single["batch_size"] = 1;
                }
                const auto& chunkParams = retry ? single : _cachedInferParams;
                dlcv_infer::Result res = LoadedModel()->InferBatchPreservingOriginalMask(chunkMats, chunkParams);
                addTiming();
                if (!inferWithMask && std::any_of(res.sampleResults.begin(), res.sampleResults.end(), [](const dlcv_infer::SampleResult& sr) {
                    return std::any_of(sr.results.begin(), sr.results.end(), [](const dlcv_infer::ObjectResult& o) { return o.area <= 0.0f || !o.withBbox || o.bbox.size() < 4 || o.bbox[2] <= 0 || o.bbox[3] <= 0; });
                })) {
                    res.sampleResults.clear();
                    forceInferMask = true; inferWithMask = true; _cachedInferParams["with_mask"] = true;
                    Json retryParams = _cachedInferParams;
                    if (retry) retryParams["batch_size"] = 1;
                    res = LoadedModel()->InferBatchPreservingOriginalMask(chunkMats, retryParams);
                    addTiming();
                }
                return std::move(res.sampleResults);
            }, [&](int localIdx, SampleResult& sample) {
                sampleByLocal[localIdx] = ConvertSampleResultToLocalSamples(sample, includeMask, deferred);
            });
            continue;
        }
        const auto& localIndices = buckets[key];
        const int chunkStep = detail::ClsRescalePadSpec::ChunkLimit(effectiveBatch, bucketBytes[key]);
        for (int start = 0; start < static_cast<int>(localIndices.size()); start += chunkStep) {
            const int take = std::min(chunkStep, static_cast<int>(localIndices.size()) - start);
            std::vector<int> chunkLocals;
            std::vector<cv::Mat> chunkMats;
            chunkLocals.reserve(static_cast<size_t>(take));
            chunkMats.reserve(static_cast<size_t>(take));
            for (int k = 0; k < take; k++) {
                const int localIdx = localIndices[static_cast<size_t>(start + k)];
                chunkLocals.push_back(localIdx);
                chunkMats.push_back(spec.Apply(rgbInputs[static_cast<size_t>(localIdx)]));
            }
            dlcv_infer::Result res = LoadedModel()->InferBatchPreservingOriginalMask(chunkMats, paramsToPass);
            addTiming();
            if (!inferWithMask && std::any_of(res.sampleResults.begin(), res.sampleResults.end(), [](const dlcv_infer::SampleResult& sr) {
                return std::any_of(sr.results.begin(), sr.results.end(), [](const dlcv_infer::ObjectResult& o) { return o.area <= 0.0f || !o.withBbox || o.bbox.size() < 4 || o.bbox[2] <= 0 || o.bbox[3] <= 0; });
            })) {
                res.sampleResults.clear();
                forceInferMask = true; inferWithMask = true; _cachedInferParams["with_mask"] = true;
                res = LoadedModel()->InferBatchPreservingOriginalMask(chunkMats, _cachedInferParams);
                addTiming();
            }
            auto& batchSamples = res.sampleResults;
            for (int k = 0; k < static_cast<int>(chunkLocals.size()); k++) {
                const int localIdx = chunkLocals[static_cast<size_t>(k)];
                if (k < static_cast<int>(batchSamples.size())) {
                    auto& sr = batchSamples[static_cast<size_t>(k)];
                    const bool spatial = chunkMats[static_cast<size_t>(k)].data != wraps[static_cast<size_t>(localIdx)].ImageObject.data &&
                        detail::ClsRescalePadSpec::HasSpatialOutput(sr);
                    if (spatial) {
                        sr.results.clear();
                        auto fb = LoadedModel()->InferBatchPreservingOriginalMask({wraps[static_cast<size_t>(localIdx)].ImageObject}, paramsToPass);
                        addTiming();
                        sampleByLocal[static_cast<size_t>(localIdx)] = fb.sampleResults.empty() ? Json::array() : ConvertSampleResultToLocalSamples(fb.sampleResults[0], includeMask, deferred);
                    } else sampleByLocal[static_cast<size_t>(localIdx)] = ConvertSampleResultToLocalSamples(sr, includeMask, deferred);
                } else {
                    sampleByLocal[static_cast<size_t>(localIdx)] = Json::array();
                }
            }
        }
    }

    // 3) 按原输入顺序回填结果
    int outIndex = 0;
    for (int localIdx = 0; localIdx < static_cast<int>(rgbInputs.size()); localIdx++) {
        const int srcIdx = sourceIndices[static_cast<size_t>(localIdx)];
        const ModuleImage& wrap = wraps[static_cast<size_t>(localIdx)];
        outImages.push_back(images[static_cast<size_t>(srcIdx)]);
        outResults.push_back(MakeLocalResult(
            outIndex, &wrap, std::move(sampleByLocal[static_cast<size_t>(localIdx)])));
        outIndex += 1;
    }

    return ModuleIO(std::move(outImages), std::move(outResults), Json::array());
}

static void EnsureBboxForAllSamples(const std::vector<ModuleImage>& imagesOut, Json& resultsOut, bool characterMode = false) {
    if (!resultsOut.is_array()) return;
    const size_t n = std::min(resultsOut.size(), imagesOut.size());
    for (size_t i = 0; i < n; i++) {
        if (!resultsOut.at(i).is_object()) continue;
        Json& entry = resultsOut.at(i);
        if (!entry.contains("sample_results") || !entry["sample_results"].is_array()) continue;
        Json& samples = entry["sample_results"];

        const cv::Mat& imgMat = imagesOut[i].ImageObject;
        const int iw = imgMat.empty() ? 1 : std::max(1, imgMat.cols);
        const int ih = imgMat.empty() ? 1 : std::max(1, imgMat.rows);

        size_t index = 0;
        for (auto& s : samples) {
            if (!s.is_object()) continue;
            Json& so = s;
            if (characterMode) {
                if (!so.value("with_bbox", false)) {
                    throw std::runtime_error("OCR character_mode requires an inference engine with character boxes");
                }
                // 拉直图与原 ROI 尺寸可能不同，字符框按原 ROI 回投。
                const double width = static_cast<double>(iw) / samples.size();
                so["bbox"] = Json::array({ index++ * width, 0, width, ih });
                so["area"] = width * ih;
                continue;
            }
            bool withBbox = false;
            try { withBbox = so.contains("with_bbox") ? so["with_bbox"].get<bool>() : false; } catch (...) { withBbox = false; }
            bool validDims = false;
            try {
                if (so.contains("bbox") && so["bbox"].is_array() && so["bbox"].size() >= 4) {
                    const double bw = std::abs(so["bbox"][2].get<double>());
                    const double bh = std::abs(so["bbox"][3].get<double>());
                    validDims = (bw > 0.0 && bh > 0.0);
                }
            } catch (...) { validDims = false; }

            if (!withBbox || !validDims) {
                so["bbox"] = Json::array({ 0, 0, iw, ih });
                so["with_bbox"] = true;
                so["with_angle"] = false;
                so["angle"] = -100.0;
            }
        }
    }
}

ModuleIO ClsModelModule::Process(const std::vector<ModuleImage>& imageList, const Json& resultList) {
    if (imageList.empty()) {
        return ModuleIO{ {}, (resultList.is_array() && !resultList.empty()) ? resultList : Json::array() };
    }
    const bool useAffineImage = _useAffineImage;
    std::vector<ModuleImage> inferImages = imageList;
    std::vector<size_t> nonEmptyIdx;
    for (size_t i = 0; i < inferImages.size(); ++i) {
        if (useAffineImage && !inferImages[i].AffineImage.empty()) inferImages[i].ImageObject = inferImages[i].AffineImage;
        if (useAffineImage && !inferImages[i].ImageObject.empty()) nonEmptyIdx.push_back(i);
    }

    ModuleIO baseIo = DetModelModule::Process(inferImages, resultList);
    const int topK = _topK;
    if (baseIo.ResultList.is_array() && topK > 0) {
        for (auto& token : baseIo.ResultList) {
            if (!token.is_object()) continue;
            if (token.contains("sample_results") && token["sample_results"].is_array()) {
                KeepTopKByScore(token["sample_results"], topK);
            }
        }
    }

    if (useAffineImage) {
        const size_t count = std::min(baseIo.ImageList.size(), nonEmptyIdx.size());
        for (size_t i = 0; i < count; i++) baseIo.ImageList[i] = imageList[nonEmptyIdx[i]];
    }
    EnsureBboxForAllSamples(baseIo.ImageList, baseIo.ResultList);

    if (resultList.is_array() && !resultList.empty()) {
        FlowResultLookup clsLookup = LookupResults(baseIo.ResultList, baseIo.ImageList, false, true);
        Json overlaidResults = Json::array();
        int fallbackIdx = 0;
        for (const auto& token : resultList) {
            Json overlaid = token;
            if (overlaid.is_object() && overlaid.value("type", std::string()) == "local") {
                const std::string label = clsLookup.Top1Label(overlaid, &imageList, fallbackIdx);
                if (!label.empty()
                    && overlaid.contains("sample_results")
                    && overlaid["sample_results"].is_array()) {
                    for (auto& sample : overlaid["sample_results"]) {
                        if (sample.is_object()) sample["category_name"] = label;
                    }
                }
                fallbackIdx++;
            }
            overlaidResults.push_back(std::move(overlaid));
        }
        baseIo.ResultList = std::move(overlaidResults);
    }

    return baseIo;
}

ModuleIO OcrModelModule::Process(const std::vector<ModuleImage>& imageList, const Json& resultList) {
    const bool characterMode = _baseInferParams.value("character_mode", false);
    if (characterMode && imageList.empty()) return ModuleIO{};
    if (imageList.empty()) {
        return ModuleIO{ {}, (resultList.is_array() && !resultList.empty()) ? resultList : Json::array() };
    }
    const bool useAffineImage = _useAffineImage;
    std::vector<ModuleImage> inferImages = imageList;
    if (useAffineImage) {
        for (auto& image : inferImages) {
            if (!image.AffineImage.empty()) image.ImageObject = image.AffineImage;
        }
    }

    ModuleIO baseIo = DetModelModule::Process(inferImages, resultList);
    if (!characterMode) EnsureBboxForAllSamples(baseIo.ImageList, baseIo.ResultList);
    if (useAffineImage) {
        // 检测模块跳过空图，按有效输入顺序恢复对应的原区域。
        size_t out = 0;
        for (size_t i = 0; i < inferImages.size(); ++i) {
            if (!inferImages[i].ImageObject.empty()) baseIo.ImageList.at(out++) = imageList[i];
        }
    }
    if (characterMode) {
        EnsureBboxForAllSamples(baseIo.ImageList, baseIo.ResultList, true);
        return baseIo;
    }

    if (resultList.is_array() && !resultList.empty()) {
        FlowResultLookup ocrLookup = LookupResults(baseIo.ResultList, baseIo.ImageList, false, true);
        Json overlaidResults = Json::array();
        int fallbackIdx = 0;
        for (const auto& token : resultList) {
            Json overlaid = token;
            if (overlaid.is_object() && overlaid.value("type", std::string()) == "local") {
                const std::string label = ocrLookup.Top1Label(overlaid, &imageList, fallbackIdx);
                if (!label.empty()
                    && overlaid.contains("sample_results")
                    && overlaid["sample_results"].is_array()) {
                    for (auto& sample : overlaid["sample_results"]) {
                        if (sample.is_object()) sample["category_name"] = label;
                    }
                }
                fallbackIdx++;
            }
            overlaidResults.push_back(std::move(overlaid));
        }
        baseIo.ResultList = std::move(overlaidResults);
    }

    return baseIo;
}

// 注册
DLCV_FLOW_REGISTER_MODULE("model/det", DetModelModule)
DLCV_FLOW_REGISTER_MODULE("model/rotated_bbox", RotatedBBoxModelModule)
DLCV_FLOW_REGISTER_MODULE("model/instance_seg", InstanceSegModelModule)
DLCV_FLOW_REGISTER_MODULE("model/semantic_seg", SemanticSegModelModule)
DLCV_FLOW_REGISTER_MODULE("model/cls", ClsModelModule)
DLCV_FLOW_REGISTER_MODULE("model/ocr", OcrModelModule)

} // namespace flow
} // namespace dlcv_infer

