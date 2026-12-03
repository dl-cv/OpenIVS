#include "flow/modules/ModelModules.h"

#include <algorithm>
#include <cmath>
#include <limits>
#include <mutex>
#include <shared_mutex>
#include <stdexcept>
#include <unordered_map>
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

static void TryAddParam(Json& p, const Json& props, const std::string& key) {
    if (!props.is_object() || !props.contains(key)) return;
    const Json& v = props.at(key);
    if (v.is_null()) return;

    // 尽量保持类型：bool/int/double/string
    if (v.is_boolean()) { p[key] = v.get<bool>(); return; }
    if (v.is_number_integer()) { p[key] = v.get<long long>(); return; }
    if (v.is_number()) { p[key] = v.get<double>(); return; }
    if (v.is_string()) {
        const std::string s = v.get<std::string>();
        // 尝试数字/布尔解析，失败则作为字符串
        if (s == "true" || s == "True" || s == "TRUE") { p[key] = true; return; }
        if (s == "false" || s == "False" || s == "FALSE") { p[key] = false; return; }
        try { size_t idx = 0; double dv = std::stod(s, &idx); if (idx == s.size()) { p[key] = dv; return; } } catch (...) {}
        p[key] = s;
        return;
    }
    // 兜底：直接塞入 JSON
    p[key] = v;
}

static Json ConvertToLocalSamples(
    const dlcv_infer::Result& res,
    bool includeMask,
    bool emitMaskRle,
    bool emitMaskDerivedMeta) {
    Json list = Json::array();
    if (res.sampleResults.empty()) return list;
    const auto& sr = res.sampleResults[0];
    std::unordered_map<std::string, std::string> categoryNameCache;
    categoryNameCache.reserve(16);
    for (const auto& obj : sr.results) {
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
        o["with_mask"] = withMask;
        o["with_angle"] = obj.withAngle;
        o["angle"] = obj.withAngle ? obj.angle : -100.0;
        if (obj.extraInfo.is_object() && !obj.extraInfo.empty()) {
            o["extra_info"] = obj.extraInfo;
        }

        if (withMask && !obj.mask.empty()) {
            if (emitMaskDerivedMeta) {
                double maskArea = static_cast<double>(obj.area);
                if (maskArea <= 0.0) {
                    try {
                        if (obj.mask.channels() == 1) {
                            maskArea = static_cast<double>(cv::countNonZero(obj.mask));
                        } else {
                            cv::Mat gray;
                            cv::cvtColor(obj.mask, gray, cv::COLOR_BGR2GRAY);
                            maskArea = static_cast<double>(cv::countNonZero(gray));
                        }
                    } catch (...) {
                        maskArea = 0.0;
                    }
                }
                o["mask_area"] = maskArea;
                cv::RotatedRect rr;
                if (TryComputeMinAreaRect(obj.mask, rr)) {
                    o["mask_min_area_rect"] = Json::array({
                        rr.center.x,
                        rr.center.y,
                        rr.size.width,
                        rr.size.height,
                        rr.angle
                    });
                }
            }
            if (emitMaskRle) {
                try {
                    o["mask_rle"] = MatToMaskInfo(obj.mask);
                } catch (...) {
                    // ignore
                }
            }
        }
        list.push_back(o);
    }
    return list;
}

static Json ConvertSampleResultToLocalSamples(
    const dlcv_infer::SampleResult& sr,
    bool includeMask,
    bool emitMaskRle,
    bool emitMaskDerivedMeta) {
    Json list = Json::array();
    std::unordered_map<std::string, std::string> categoryNameCache;
    categoryNameCache.reserve(16);
    for (const auto& obj : sr.results) {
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
        o["with_mask"] = withMask;
        o["with_angle"] = obj.withAngle;
        o["angle"] = obj.withAngle ? obj.angle : -100.0;
        if (obj.extraInfo.is_object() && !obj.extraInfo.empty()) {
            o["extra_info"] = obj.extraInfo;
        }

        if (withMask && !obj.mask.empty()) {
            if (emitMaskDerivedMeta) {
                double maskArea = static_cast<double>(obj.area);
                if (maskArea <= 0.0) {
                    try {
                        if (obj.mask.channels() == 1) {
                            maskArea = static_cast<double>(cv::countNonZero(obj.mask));
                        } else {
                            cv::Mat gray;
                            cv::cvtColor(obj.mask, gray, cv::COLOR_BGR2GRAY);
                            maskArea = static_cast<double>(cv::countNonZero(gray));
                        }
                    } catch (...) {
                        maskArea = 0.0;
                    }
                }
                o["mask_area"] = maskArea;
                cv::RotatedRect rr;
                if (TryComputeMinAreaRect(obj.mask, rr)) {
                    o["mask_min_area_rect"] = Json::array({
                        rr.center.x,
                        rr.center.y,
                        rr.size.width,
                        rr.size.height,
                        rr.angle
                    });
                }
            }
            if (emitMaskRle) {
                try {
                    o["mask_rle"] = MatToMaskInfo(obj.mask);
                } catch (...) {
                    // ignore
                }
            }
        }
        list.push_back(o);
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

static int GetCachedModelBatchLimit(const std::shared_ptr<dlcv_infer::Model>& model) {
    if (!model) return 1;
    static std::mutex s_mu;
    static std::unordered_map<int, int> s_modelLimit;

    const int modelIndex = model->modelIndex;
    {
        std::lock_guard<std::mutex> lk(s_mu);
        auto it = s_modelLimit.find(modelIndex);
        if (it != s_modelLimit.end()) return std::max(1, it->second);
    }

    int limit = 1;
    try {
        const Json info = model->GetModelInfo();
        limit = FindMaxBatchSizeRecursively(info, 1);
    } catch (...) {
        limit = 1;
    }
    limit = std::max(1, limit);

    {
        std::lock_guard<std::mutex> lk(s_mu);
        s_modelLimit[modelIndex] = limit;
    }
    return limit;
}

static int ResolveEffectiveBatchLimit(const std::shared_ptr<dlcv_infer::Model>& model, const Json& props) {
    int cfg = 0;
    try {
        if (props.is_object() && props.contains("batch_size")) {
            cfg = ReadIntLike(props.at("batch_size"), 0);
        }
    } catch (...) {
        cfg = 0;
    }
    const int modelLimit = GetCachedModelBatchLimit(model);
    if (cfg <= 0) return modelLimit;
    return std::max(1, std::min(modelLimit, cfg));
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

bool DetModelModule::ShouldUseMultiLane() const {
    if (!ExtraInputsIn.empty()) return true;
    return ReadBool("multi_input", false);
}

std::map<int, ModuleChannel> DetModelModule::GatherLaneInputs(
    const std::vector<ModuleImage>& imageList,
    const Json& resultList,
    int& targetMaxLane) const {
    std::map<int, ModuleChannel> lanes;
    ModuleChannel ch0;
    ch0.ImageList = imageList;
    ch0.ResultList = resultList.is_array() ? resultList : Json::array();
    lanes[0] = std::move(ch0);

    int maxLane = 0;
    for (size_t i = 0; i < ExtraInputsIn.size(); i++) {
        const int laneIdx = (i < ExtraInputPairIndices.size() && ExtraInputPairIndices[i] > 0)
            ? ExtraInputPairIndices[i]
            : static_cast<int>(i + 1);
        if (laneIdx > maxLane) maxLane = laneIdx;
        lanes[laneIdx] = ExtraInputsIn[i];
    }
    const bool multiEnabled = ReadBool("multi_input", false);
    targetMaxLane = std::max(maxLane, multiEnabled ? 1 : 0);
    return lanes;
}

void DetModelModule::FlattenValidImagesForBatch(
    const std::map<int, ModuleChannel>& laneInputs,
    int targetMaxLane,
    std::vector<ModuleImage>& combinedImages,
    std::vector<std::pair<int, int>>& flatToLaneLocal) {
    combinedImages.clear();
    flatToLaneLocal.clear();
    for (int laneId = 0; laneId <= targetMaxLane; laneId++) {
        auto it = laneInputs.find(laneId);
        if (it == laneInputs.end()) continue;
        int localValidIdx = 0;
        for (const auto& img : it->second.ImageList) {
            if (img.ImageObject.empty()) continue;
            combinedImages.push_back(img);
            flatToLaneLocal.emplace_back(laneId, localValidIdx);
            localValidIdx += 1;
        }
    }
}

void DetModelModule::SplitBatchOutputsByLane(
    const ModuleIO& combinedIo,
    int targetMaxLane,
    const std::vector<std::pair<int, int>>& flatToLaneLocal,
    std::map<int, std::vector<ModuleImage>>& laneOutImages,
    std::map<int, Json>& laneGenResults) {
    laneOutImages.clear();
    laneGenResults.clear();
    for (int laneId = 0; laneId <= targetMaxLane; laneId++) {
        laneOutImages[laneId] = std::vector<ModuleImage>();
        laneGenResults[laneId] = Json::array();
    }
    for (size_t flatIdx = 0; flatIdx < combinedIo.ImageList.size() && flatIdx < flatToLaneLocal.size(); flatIdx++) {
        const int laneId = flatToLaneLocal[flatIdx].first;
        laneOutImages[laneId].push_back(combinedIo.ImageList[flatIdx]);
    }
    if (combinedIo.ResultList.is_array()) {
        int fallbackIdx = 0;
        for (const auto& entry : combinedIo.ResultList) {
            if (!entry.is_object()) {
                fallbackIdx += 1;
                continue;
            }
            const int flatIdx = entry.value("index", fallbackIdx);
            fallbackIdx += 1;
            if (flatIdx < 0 || flatIdx >= static_cast<int>(flatToLaneLocal.size())) continue;
            const auto& mapped = flatToLaneLocal[static_cast<size_t>(flatIdx)];
            Json cloned = entry;
            cloned["index"] = mapped.second;
            laneGenResults[mapped.first].push_back(std::move(cloned));
        }
    }
}

ModuleIO DetModelModule::Process(const std::vector<ModuleImage>& imageList, const Json& resultList) {
    if (!ShouldUseMultiLane()) {
        ExtraOutputs.clear();
        return ProcessSingleLane(imageList, resultList);
    }

    int targetMaxLane = 0;
    const auto laneInputs = GatherLaneInputs(imageList, resultList, targetMaxLane);
    std::vector<ModuleImage> combinedImages;
    std::vector<std::pair<int, int>> flatToLaneLocal;
    FlattenValidImagesForBatch(laneInputs, targetMaxLane, combinedImages, flatToLaneLocal);

    ModuleIO combinedIo = combinedImages.empty()
        ? ModuleIO{ {}, Json::array() }
        : ProcessSingleLane(combinedImages, Json::array());

    std::map<int, std::vector<ModuleImage>> laneOutImages;
    std::map<int, Json> laneGenResults;
    SplitBatchOutputsByLane(combinedIo, targetMaxLane, flatToLaneLocal, laneOutImages, laneGenResults);

    ExtraOutputs.clear();
    for (int laneId = 1; laneId <= targetMaxLane; laneId++) {
        ModuleChannel ch;
        ch.ImageList = std::move(laneOutImages[laneId]);
        ch.ResultList = std::move(laneGenResults[laneId]);
        ExtraOutputs.push_back(std::move(ch));
    }
    return ModuleIO(std::move(laneOutImages[0]), std::move(laneGenResults[0]), Json::array());
}

ModuleIO DetModelModule::ProcessSingleLane(const std::vector<ModuleImage>& imageList, const Json& /*resultList*/) {
    const std::vector<ModuleImage>& images = imageList;
    std::vector<ModuleImage> outImages;
    Json outResults = Json::array();
    if (images.empty()) {
        return ModuleIO{ std::move(outImages), std::move(outResults) };
    }

    LoadModel();

    // 透传推理参数（与 C# 对齐）
    Json p = Json::object();
    TryAddParam(p, this->Properties, "threshold");
    // 分类未配置阈值时关闭 SDK 分数过滤，避免最高分类被模型内阈值清空。
    if (dynamic_cast<ClsModelModule*>(this) != nullptr && !p.contains("threshold")) p["threshold"] = 0.0;
    TryAddParam(p, this->Properties, "iou_threshold");
    TryAddParam(p, this->Properties, "top_k");
    TryAddParam(p, this->Properties, "with_mask");
    TryAddParam(p, this->Properties, "return_polygon");
    TryAddParam(p, this->Properties, "epsilon");
    TryAddParam(p, this->Properties, "batch_size");
    const bool includeMask = p.value("with_mask", true);
    // 入口 infer_params.with_mask 只控制最终返回格式，不能关闭流程内部 mask_rle。
    // 否则 mask_to_rbox 等后处理节点会拿不到分割 mask 并丢失结果。
    const bool emitMaskRle = includeMask;
    const bool emitMaskDerivedMeta = false;

    const int effectiveBatch = ResolveEffectiveBatchLimit(LoadedModel(), this->Properties);
    p["batch_size"] = effectiveBatch;

    std::vector<cv::Mat> rgbInputs;
    std::vector<ModuleImage> wraps;
    std::vector<int> sourceIndices;
    std::unordered_map<std::string, std::vector<int>> buckets;
    std::unordered_map<std::string, int> bucketAreas;

    // 1) 收集可用输入并按 shape 分桶
    for (size_t i = 0; i < images.size(); i++) {
        const ModuleImage& wrap = images[i];
        const cv::Mat& mat = wrap.ImageObject;
        if (mat.empty()) continue;

        // 调用方负责准备通道顺序；流程模型节点直接透传输入 Mat。
        cv::Mat rgbMat = mat;

        const int localIdx = static_cast<int>(rgbInputs.size());
        rgbInputs.push_back(rgbMat);
        wraps.push_back(wrap);
        sourceIndices.push_back(static_cast<int>(i));

        const int h = std::max(0, rgbMat.rows);
        const int w = std::max(0, rgbMat.cols);
        const int c = std::max(1, rgbMat.channels());
        const std::string key = std::to_string(h) + "x" + std::to_string(w) + "x" + std::to_string(c);
        auto it = buckets.find(key);
        if (it == buckets.end()) {
            buckets[key] = std::vector<int>();
            bucketAreas[key] = h * w;
        }
        buckets[key].push_back(localIdx);
    }

    std::vector<Json> sampleByLocal(rgbInputs.size(), Json::array());
    dlcv_infer::json paramsToPass = p.empty() ? dlcv_infer::json(nullptr) : dlcv_infer::json(p);

    // 2) 按桶面积从大到小执行 batch，并回填到 local 下标
    std::vector<std::string> bucketKeys;
    bucketKeys.reserve(buckets.size());
    for (const auto& kv : buckets) bucketKeys.push_back(kv.first);
    std::sort(bucketKeys.begin(), bucketKeys.end(), [&bucketAreas](const std::string& a, const std::string& b) {
        const int aa = bucketAreas.count(a) ? bucketAreas.at(a) : 0;
        const int bb = bucketAreas.count(b) ? bucketAreas.at(b) : 0;
        if (aa != bb) return aa > bb;
        return a < b;
    });

    for (const auto& key : bucketKeys) {
        const auto& localIndices = buckets[key];
        for (int start = 0; start < static_cast<int>(localIndices.size()); start += effectiveBatch) {
            const int take = std::min(effectiveBatch, static_cast<int>(localIndices.size()) - start);
            std::vector<int> chunkLocals;
            std::vector<cv::Mat> chunkMats;
            chunkLocals.reserve(static_cast<size_t>(take));
            chunkMats.reserve(static_cast<size_t>(take));
            for (int k = 0; k < take; k++) {
                const int localIdx = localIndices[static_cast<size_t>(start + k)];
                chunkLocals.push_back(localIdx);
                chunkMats.push_back(rgbInputs[static_cast<size_t>(localIdx)]);
            }

            dlcv_infer::Result res = LoadedModel()->InferBatch(chunkMats, paramsToPass);
            try {
                if (Context != nullptr) {
                    double prev = Context->Get<double>("flow_dlcv_infer_ms_acc", 0.0);
                    double sdkMs = 0.0;
                    double totalMs = 0.0;
                    dlcv_infer::Model::GetLastInferTiming(sdkMs, totalMs);
                    if (sdkMs <= 0.0) sdkMs = totalMs;
                    if (sdkMs > 0.0) {
                        Context->Set<double>("flow_dlcv_infer_ms_acc", prev + sdkMs);
                    }
                }
            } catch (...) {}
            const auto& batchSamples = res.sampleResults;
            for (int k = 0; k < static_cast<int>(chunkLocals.size()); k++) {
                const int localIdx = chunkLocals[static_cast<size_t>(k)];
                if (k < static_cast<int>(batchSamples.size())) {
                    sampleByLocal[static_cast<size_t>(localIdx)] =
                        ConvertSampleResultToLocalSamples(
                            batchSamples[static_cast<size_t>(k)],
                            includeMask,
                            emitMaskRle,
                            emitMaskDerivedMeta);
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

        Json entry = Json::object();
        entry["type"] = "local";
        entry["index"] = outIndex;
        entry["origin_index"] = wrap.OriginalIndex;
        entry["transform"] = wrap.TransformState.ToJson();
        entry["sample_results"] = sampleByLocal[static_cast<size_t>(localIdx)];
        outResults.push_back(entry);
        outIndex += 1;
    }

    return ModuleIO(std::move(outImages), std::move(outResults), Json::array());
}

static void EnsureBboxForAllSamples(std::vector<ModuleImage>& imagesOut, Json& resultsOut) {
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

        for (auto& s : samples) {
            if (!s.is_object()) continue;
            Json& so = s;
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

static ModuleIO FinalizeClsLane(
    std::vector<ModuleImage> imagesOut,
    Json resultsOut,
    const Json& inResultList,
    int topK) {
    if (!resultsOut.is_array()) resultsOut = Json::array();
    if (imagesOut.empty() && (!inResultList.is_array() || inResultList.empty())) {
        return ModuleIO{ std::move(imagesOut), std::move(resultsOut), Json::array() };
    }

    std::unordered_map<int, std::string> categoryByIndex;
    for (auto& token : resultsOut) {
        if (!token.is_object()) continue;
        Json& entry = token;
        if (!entry.contains("sample_results") || !entry["sample_results"].is_array()) continue;
        Json& samples = entry["sample_results"];
        if (topK > 0) KeepTopKByScore(samples, topK);

        std::string categoryName;
        double bestScore = -std::numeric_limits<double>::infinity();
        for (const auto& sample : samples) {
            if (!sample.is_object()) continue;
            const std::string name = sample.value("category_name", std::string());
            if (name.empty()) continue;
            const double score = ReadScoreForSort(sample);
            if (categoryName.empty() || score > bestScore) {
                categoryName = name;
                bestScore = score;
            }
        }
        if (!categoryName.empty()) {
            categoryByIndex[entry.value("index", -1)] = categoryName;
        }
    }

    EnsureBboxForAllSamples(imagesOut, resultsOut);

    if (inResultList.is_array() && !inResultList.empty()) {
        Json overlaidResults = Json::array();
        for (const auto& token : inResultList) {
            Json overlaid = token;
            if (overlaid.is_object() && overlaid.value("type", std::string()) == "local") {
                const int index = overlaid.value("index", -1);
                const auto categoryIt = categoryByIndex.find(index);
                if (categoryIt != categoryByIndex.end()
                    && overlaid.contains("sample_results")
                    && overlaid["sample_results"].is_array()) {
                    for (auto& sample : overlaid["sample_results"]) {
                        if (sample.is_object()) sample["category_name"] = categoryIt->second;
                    }
                }
            }
            overlaidResults.push_back(std::move(overlaid));
        }
        return ModuleIO{ std::move(imagesOut), std::move(overlaidResults), Json::array() };
    }

    return ModuleIO{ std::move(imagesOut), std::move(resultsOut), Json::array() };
}

ModuleIO ClsModelModule::Process(const std::vector<ModuleImage>& imageList, const Json& resultList) {
    const bool useAffineImage = ReadBool("use_affine_img", true);
    const int topK = std::max(0, ReadInt("top_k", 1));
    if (!ShouldUseMultiLane()) {
        ExtraOutputs.clear();
        if (imageList.empty()) {
            return ModuleIO{ {}, (resultList.is_array() && !resultList.empty()) ? resultList : Json::array() };
        }
        std::vector<ModuleImage> inferImages = imageList;
        if (useAffineImage) {
            for (auto& image : inferImages) {
                if (!image.AffineImage.empty()) image.ImageObject = image.AffineImage;
            }
        }
        ModuleIO baseIo = DetModelModule::ProcessSingleLane(inferImages, Json::array());
        if (useAffineImage) {
            const size_t count = std::min(baseIo.ImageList.size(), imageList.size());
            for (size_t i = 0; i < count; i++) baseIo.ImageList[i] = imageList[i];
        }
        return FinalizeClsLane(std::move(baseIo.ImageList), std::move(baseIo.ResultList), resultList, topK);
    }

    int targetMaxLane = 0;
    const auto laneInputs = GatherLaneInputs(imageList, resultList, targetMaxLane);
    std::vector<ModuleImage> combinedSourceImages;
    std::vector<std::pair<int, int>> flatToLaneLocal;
    FlattenValidImagesForBatch(laneInputs, targetMaxLane, combinedSourceImages, flatToLaneLocal);

    std::vector<ModuleImage> combinedInferImages = combinedSourceImages;
    if (useAffineImage) {
        for (auto& image : combinedInferImages) {
            if (!image.AffineImage.empty()) image.ImageObject = image.AffineImage;
        }
    }

    ModuleIO combinedIo = combinedInferImages.empty()
        ? ModuleIO{ {}, Json::array() }
        : DetModelModule::ProcessSingleLane(combinedInferImages, Json::array());

    if (useAffineImage) {
        const size_t count = std::min(combinedIo.ImageList.size(), combinedSourceImages.size());
        for (size_t i = 0; i < count; i++) combinedIo.ImageList[i] = combinedSourceImages[i];
    }

    std::map<int, std::vector<ModuleImage>> laneOutImages;
    std::map<int, Json> laneGenResults;
    SplitBatchOutputsByLane(combinedIo, targetMaxLane, flatToLaneLocal, laneOutImages, laneGenResults);

    ExtraOutputs.clear();
    ModuleIO mainIo;
    for (int laneId = 0; laneId <= targetMaxLane; laneId++) {
        const auto inIt = laneInputs.find(laneId);
        const Json inRes = (inIt != laneInputs.end()) ? inIt->second.ResultList : Json::array();
        ModuleIO laneIo = FinalizeClsLane(
            std::move(laneOutImages[laneId]),
            std::move(laneGenResults[laneId]),
            inRes,
            topK);
        if (laneId == 0) {
            mainIo = std::move(laneIo);
        } else {
            ModuleChannel ch;
            ch.ImageList = std::move(laneIo.ImageList);
            ch.ResultList = std::move(laneIo.ResultList);
            ExtraOutputs.push_back(std::move(ch));
        }
    }
    return mainIo;
}

static ModuleIO FinalizeOcrLane(
    std::vector<ModuleImage> imagesOut,
    Json resultsOut,
    const Json& inResultList) {
    if (!resultsOut.is_array()) resultsOut = Json::array();
    if (imagesOut.empty() && (!inResultList.is_array() || inResultList.empty())) {
        return ModuleIO{ std::move(imagesOut), std::move(resultsOut), Json::array() };
    }

    EnsureBboxForAllSamples(imagesOut, resultsOut);

    std::unordered_map<int, std::string> ocrTextByIndex;
    for (const auto& token : resultsOut) {
        if (!token.is_object() || !token.contains("sample_results") || !token.at("sample_results").is_array()) continue;

        std::string bestText;
        double bestScore = -std::numeric_limits<double>::infinity();
        for (const auto& sample : token.at("sample_results")) {
            if (!sample.is_object()) continue;
            const std::string text = sample.value("category_name", std::string());
            if (text.empty()) continue;
            const double score = ReadScoreForSort(sample);
            if (bestText.empty() || score > bestScore) {
                bestText = text;
                bestScore = score;
            }
        }
        if (!bestText.empty()) {
            ocrTextByIndex[token.value("index", -1)] = bestText;
        }
    }

    if (inResultList.is_array() && !inResultList.empty()) {
        Json overlaidResults = Json::array();
        for (const auto& token : inResultList) {
            Json overlaid = token;
            if (overlaid.is_object() && overlaid.value("type", std::string()) == "local") {
                const int index = overlaid.value("index", -1);
                const auto textIt = ocrTextByIndex.find(index);
                if (textIt != ocrTextByIndex.end()
                    && overlaid.contains("sample_results")
                    && overlaid["sample_results"].is_array()) {
                    for (auto& sample : overlaid["sample_results"]) {
                        if (sample.is_object()) sample["category_name"] = textIt->second;
                    }
                }
            }
            overlaidResults.push_back(std::move(overlaid));
        }
        return ModuleIO{ std::move(imagesOut), std::move(overlaidResults), Json::array() };
    }

    return ModuleIO{ std::move(imagesOut), std::move(resultsOut), Json::array() };
}

ModuleIO OcrModelModule::Process(const std::vector<ModuleImage>& imageList, const Json& resultList) {
    const bool useAffineImage = ReadBool("use_affine_img", true);
    if (!ShouldUseMultiLane()) {
        ExtraOutputs.clear();
        if (imageList.empty()) {
            return ModuleIO{ {}, (resultList.is_array() && !resultList.empty()) ? resultList : Json::array() };
        }
        std::vector<ModuleImage> inferImages = imageList;
        if (useAffineImage) {
            for (auto& image : inferImages) {
                if (!image.AffineImage.empty()) image.ImageObject = image.AffineImage;
            }
        }
        ModuleIO baseIo = DetModelModule::ProcessSingleLane(inferImages, Json::array());
        if (useAffineImage) {
            const size_t count = std::min(baseIo.ImageList.size(), imageList.size());
            for (size_t i = 0; i < count; i++) baseIo.ImageList[i] = imageList[i];
        }
        return FinalizeOcrLane(std::move(baseIo.ImageList), std::move(baseIo.ResultList), resultList);
    }

    int targetMaxLane = 0;
    const auto laneInputs = GatherLaneInputs(imageList, resultList, targetMaxLane);
    std::vector<ModuleImage> combinedSourceImages;
    std::vector<std::pair<int, int>> flatToLaneLocal;
    FlattenValidImagesForBatch(laneInputs, targetMaxLane, combinedSourceImages, flatToLaneLocal);

    std::vector<ModuleImage> combinedInferImages = combinedSourceImages;
    if (useAffineImage) {
        for (auto& image : combinedInferImages) {
            if (!image.AffineImage.empty()) image.ImageObject = image.AffineImage;
        }
    }

    ModuleIO combinedIo = combinedInferImages.empty()
        ? ModuleIO{ {}, Json::array() }
        : DetModelModule::ProcessSingleLane(combinedInferImages, Json::array());

    if (useAffineImage) {
        const size_t count = std::min(combinedIo.ImageList.size(), combinedSourceImages.size());
        for (size_t i = 0; i < count; i++) combinedIo.ImageList[i] = combinedSourceImages[i];
    }

    std::map<int, std::vector<ModuleImage>> laneOutImages;
    std::map<int, Json> laneGenResults;
    SplitBatchOutputsByLane(combinedIo, targetMaxLane, flatToLaneLocal, laneOutImages, laneGenResults);

    ExtraOutputs.clear();
    ModuleIO mainIo;
    for (int laneId = 0; laneId <= targetMaxLane; laneId++) {
        const auto inIt = laneInputs.find(laneId);
        const Json inRes = (inIt != laneInputs.end()) ? inIt->second.ResultList : Json::array();
        ModuleIO laneIo = FinalizeOcrLane(
            std::move(laneOutImages[laneId]),
            std::move(laneGenResults[laneId]),
            inRes);
        if (laneId == 0) {
            mainIo = std::move(laneIo);
        } else {
            ModuleChannel ch;
            ch.ImageList = std::move(laneIo.ImageList);
            ch.ResultList = std::move(laneIo.ResultList);
            ExtraOutputs.push_back(std::move(ch));
        }
    }
    return mainIo;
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

