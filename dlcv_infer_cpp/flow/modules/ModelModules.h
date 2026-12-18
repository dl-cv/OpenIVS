#pragma once

#include <algorithm>
#include <cmath>
#include <opencv2/imgproc.hpp>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <limits>
#include <locale>
#include <sstream>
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

struct FixedStretchResizeSpec {
    cv::Size Target;
    int Channels = 0, MaxN = std::numeric_limits<int>::max();
    bool AllowRotated = false;
    bool IsValid() const { return Channels != 0; }

    int ResolveBatch(int fallback, int configured = 0) const {
        int n = std::max(1, std::min(fallback, MaxN));
        return configured > 0 ? std::max(1, std::min(n, configured)) : n;
    }

    static bool HasPolygon(const Json& e) {
        return e.contains("polygon") || e.contains("poly") || e.contains("polyline");
    }

    static bool IsUnsafeRawSample(const Json& sample) {
        auto hasGeometry = [](const Json& e) {
            return HasPolygon(e) || (e.contains("extra_info") && HasPolygon(e.at("extra_info")));
        };
        if (hasGeometry(sample)) return true;
        if (!sample.contains("results") || !sample.at("results").is_array()) return false;
        for (const auto& obj : sample.at("results")) {
            if (!obj.is_object() || hasGeometry(obj) || !obj.contains("bbox") ||
                !obj.at("bbox").is_array() || obj.at("bbox").size() < 4) return true;
            if (obj.contains("with_bbox") && obj.at("with_bbox") != true) return true;
            if (obj.contains("with_angle") && obj.at("with_angle") == true) continue;
            auto angle = obj.find("angle");
            if (angle == obj.end()) continue;
            if (angle->is_number() && angle->get<double>() > -99) return true;
            if (angle->is_string()) {
                std::istringstream input(angle->get_ref<const std::string&>());
                input.imbue(std::locale::classic());
                double value;
                if ((input >> value) && (input >> std::ws).eof() && value > -99) return true;
            }
        }
        return false;
    }

    static bool NeedsMaskFallback(const std::vector<SampleResult>& samples) {
        for (const auto& sample : samples)
            for (const auto& o : sample.results)
                if (o.area <= 0 || !o.withBbox || o.bbox.size() < 4 || o.bbox[2] <= 0 || o.bbox[3] <= 0) return true;
        return false;
    }

    static FixedStretchResizeSpec Parse(const Json& root) {
        FixedStretchResizeSpec spec;
        if (!root.is_object()) return spec;
        auto num = [](const Json& t) { return t.is_number_integer() && t.get<double>() > 0 && t.get<double>() <= std::numeric_limits<int>::max() ? t.get<int>() : 0; };
        std::vector<const Json*> layers, tensors;
        const Json *firstTensor = nullptr, *pipeline = nullptr, *firstOpt = nullptr;
        bool bad = false; int tensorMaxN = std::numeric_limits<int>::max();
        auto recordShape = [&](const Json& s) {
            if (!s.is_array() || s.size() != 4) { bad = true; spec.MaxN = 1; return; }
            int n = num(s[0]);
            if (n < 1) { bad = true; spec.MaxN = 1; return; }
            spec.MaxN = std::min(spec.MaxN, n); tensorMaxN = std::min(tensorMaxN, n);
        };
        for (const Json* node = &root; node;) {
            if (layers.size() == 64) { bad = true; break; }
            layers.push_back(node);
            if (node->contains("max_shape") && !node->at("max_shape").is_null()) recordShape(node->at("max_shape"));
            if (node->contains("pipeline") && !node->at("pipeline").is_null())
                if (!pipeline) pipeline = &node->at("pipeline"); else if (*pipeline != node->at("pipeline")) bad = true;
            if (node->contains("input_shapes") && !node->at("input_shapes").is_null()) {
                const auto& sh = node->at("input_shapes"); const Json* tensor = nullptr;
                if (sh.is_object() && sh.contains("max_shape")) {
                    tensor = &sh; recordShape(sh.at("max_shape"));
                    for (auto it = sh.begin(); it != sh.end(); ++it) {
                        const auto& k = it.key();
                        if (k != "min_shape" && k != "max_shape" && k != "opt_shape" && k != "in_channels" &&
                            k != "input_layout" && k != "max_batch_size" && k != "max_batch" && k != "batch_size") { bad = true; spec.MaxN = 1; }
                    }
                } else if (sh.is_object()) {
                    for (auto it = sh.begin(); it != sh.end(); ++it) if (it.value().is_object()) { tensors.push_back(&it.value()); if (it.value().contains("max_shape")) recordShape(it.value().at("max_shape")); }
                    if (sh.size() == 1 && sh.begin()->is_object() && sh.begin()->contains("max_shape")) tensor = &(*sh.begin()); else { bad = true; spec.MaxN = 1; }
                } else { bad = true; spec.MaxN = 1; }
                if (tensor) {
                    if (tensor == &sh) tensors.push_back(tensor);
                    if (!firstTensor) firstTensor = tensor;
                    else if (tensor->at("max_shape") != firstTensor->at("max_shape") || tensor->contains("min_shape") != firstTensor->contains("min_shape") ||
                             (tensor->contains("min_shape") && tensor->at("min_shape") != firstTensor->at("min_shape"))) bad = true;
                }
            }
            if (!node->contains("model_info") || node->at("model_info").is_null()) break;
            if (!node->at("model_info").is_object()) { bad = true; break; }
            node = &node->at("model_info");
        }
        layers.insert(layers.end(), tensors.begin(), tensors.end());
        for (auto layer : layers) {
            if (layer->contains("opt_shape") && !layer->at("opt_shape").is_null())
                if (!firstOpt) firstOpt = &layer->at("opt_shape"); else if (*firstOpt != layer->at("opt_shape")) bad = true;
            for (auto key : {"max_batch_size", "max_batch", "batch_size"}) if (layer->contains(key) && !layer->at(key).is_null()) {
                int v = num(layer->at(key));
                if (v < 1) { bad = true; spec.MaxN = 1; } else { if (tensorMaxN < std::numeric_limits<int>::max() && v > tensorMaxN) bad = true; spec.MaxN = std::min(spec.MaxN, v); }
            }
        }
        if (bad || !firstTensor || spec.MaxN <= 1 || !firstTensor->at("max_shape").is_array() || firstTensor->at("max_shape").size() != 4) return spec;
        const auto& hi = firstTensor->at("max_shape");
        int c = num(hi[1]), h = num(hi[2]), w = num(hi[3]);
        auto shapeOk = [&](const Json& s) { return s.is_array() && s.size() == 4 && num(s[0]) >= 1 && num(s[0]) <= tensorMaxN && num(s[1]) == c && num(s[2]) == h && num(s[3]) == w; };
        auto matches = [&](const Json& obj, const char* key, Json dims) {
            if (!obj.contains(key) || obj.at(key) != dims) return false;
            for (const auto& d : obj.at(key)) if (!num(d)) return false;
            return true;
        };
        if ((c != 1 && c != 3) || !w || !h || !matches(*firstTensor, "min_shape", {1,c,h,w}) || (firstOpt && !shapeOk(*firstOpt)) || !pipeline || !pipeline->is_array()) return spec;
        bool hasHoriz = false, hasRot = false;
        for (auto layer : layers) {
            if ((layer->contains("in_channels") && !layer->at("in_channels").is_null() && num(layer->at("in_channels")) != c) ||
                (layer->contains("input_layout") && !layer->at("input_layout").is_null() && layer->at("input_layout") != "NCHW") ||
                (layer->contains("input_shape") && !layer->at("input_shape").is_null() && !shapeOk(layer->at("input_shape"))) ||
                (layer->contains("max_shape") && !layer->at("max_shape").is_null() && layer->at("max_shape") != firstTensor->at("max_shape")) ||
                (layer->contains("min_shape") && !layer->at("min_shape").is_null() && layer->at("min_shape") != firstTensor->at("min_shape"))) return spec;
            if (layer->contains("task_type") && !layer->at("task_type").is_null()) {
                if (!layer->at("task_type").is_string()) return spec;
                const auto& t = layer->at("task_type").get_ref<const std::string&>();
                if (t == "目标检测" || t == "实例分割" || t == "det" || t == "detection" || t == "instance_seg") hasHoriz = true;
                else if (t == "旋转框检测" || t == "rotated_bbox" || t == "rotated_det") hasRot = true;
                else return spec;
            }
        }
        if (hasHoriz && hasRot) return spec;
        spec.AllowRotated = hasRot;
        int stage = 0, seen = 0;
        for (const auto& op : *pipeline) {
            if (!op.contains("type") || stage == 2) return spec;
            const auto& type = op.at("type");
            if (stage == 0 && type == "LoadImageFromFile") { if (seen & 1) return spec; seen |= 1; continue; }
            if (stage == 0 && type == "Resize") {
                if (!op.contains("keep_ratio") || !op.at("keep_ratio").is_boolean() || op.at("keep_ratio") != false || !matches(op, "size", {w,h})) return spec;
                for (auto key : {"interpolation", "interp"}) if (op.contains(key) && op.at(key) != "linear" && op.at(key) != "bilinear") return spec;
                for (auto key : {"ocr_mode", "antialias"}) if (op.contains(key) && (!op.at(key).is_boolean() || op.at(key) != false)) return spec;
                for (auto key : {"scale_factor", "ratio_range", "max_size", "short_edge", "long_edge", "pad", "multiscale_mode", "img_scale", "limited_max_width", "limited_min_width"}) if (op.contains(key)) return spec;
                stage = 1;
            } else if (stage == 0) return spec;
            else if (type == "Pad") {
                auto mode = op.value("mode", Json("size_divisor")); int d = op.contains("size_divisor") ? num(op.at("size_divisor")) : 0;
                if ((seen & 8) || op.contains("size") || op.contains("pad_to_square") || (mode == "target" ? !matches(op, "target_size", {w,h}) : mode != "size_divisor" || !d || w % d || h % d)) return spec;
                seen |= 8;
            } else if (type == "Collect" || type == "PackInputs") stage = 2;
            else {
                int bit = (type == "Normalize" || type == "NormalizeMean" || type == "ToNHWCHalf") ? 2 : (type == "ImageToTensor" ? 4 : (type == "DefaultFormatBundle" ? 16 : 0));
                if (!bit || (seen & bit)) return spec; seen |= bit;
            }
        }
        if (stage >= 1) { spec.Target = cv::Size(w,h); spec.Channels = c; }
        return spec;
    }

    std::string BucketKey(const cv::Mat& m) const {
        int c = m.channels();
        if (IsValid() && m.depth() == CV_8U && (c == Channels || (c == 1 && Channels == 3)))
            return "fix_" + std::to_string(c);
        return std::to_string(m.rows) + "x" + std::to_string(m.cols) + "x" + std::to_string(c);
    }

    bool Prepare(std::vector<cv::Mat>& chunk) const {
        if (!IsValid() || chunk.size() < 2 || std::all_of(chunk.begin(), chunk.end(),
            [&](const cv::Mat& m) { return m.size() == chunk.front().size(); })) return false;
        for (auto& m : chunk) if (m.size() != Target) cv::resize(m, m, Target, 0, 0, cv::INTER_LINEAR);
        return true;
    }

    bool TryRestoreSample(SampleResult& sample, cv::Size original, bool preserveMask = true) const {
        double sx = double(original.width) / Target.width, sy = double(original.height) / Target.height;
        auto snap = [](double v) { double r = std::round(v); return std::abs(v - r) <= 1e-9 ? r : v; };
        if (HasPolygon(sample.extraInfo)) return false;
        for (auto& o : sample.results) {
            auto& b = o.bbox;
            if (!o.withBbox || b.size() != 4 || HasPolygon(o.extraInfo) || (!o.withAngle && o.angle > -99) || !std::isfinite(o.angle)) return false;
            for (double v : b) if (!std::isfinite(v)) return false;
            double x = b[0], y = b[1], w = b[2], h = b[3], angle = o.angle;
            bool mask = o.withMask && !o.mask.empty();
            double area = o.area * sx * sy;
            if (o.withAngle) {
                if (!AllowRotated || angle <= -99 || mask) return false;
                double nw = std::abs(w) * sx, nh = std::abs(h) * sy;
                if (int64_t(original.width) * Target.height != int64_t(original.height) * Target.width) {
                    // 两组平行边中，沿较长边投影得到较小的外接矩形。
                    double cs = std::cos(angle), sn = std::sin(angle);
                    double ux = nw * cs, uy = std::abs(w) * sy * sn, vx = -std::abs(h) * sx * sn, vy = nh * cs;
                    double u2 = ux * ux + uy * uy, v2 = vx * vx + vy * vy, len = std::sqrt(std::max(u2, v2));
                    angle = u2 >= v2 ? std::atan2(uy, ux) : std::atan2(vy, vx);
                    nw = len == 0 ? 0 : len + std::abs(ux * vx + uy * vy) / len;
                    nh = len == 0 ? 0 : std::abs(ux * vy - uy * vx) / len;
                    if (nw < nh) { std::swap(nw, nh); angle += CV_PI / 2; }
                }
                angle -= CV_PI * std::floor(angle / CV_PI + 0.5);
                float af = static_cast<float>(angle);
                if (double(af) >= CV_PI / 2 || double(af) < -CV_PI / 2) af = -1.57079625f;
                o.angle = af;
                b = {x * sx, y * sy, nw, nh};
            } else {
                double x1 = snap(std::max(0., std::min(double(original.width), x * sx)));
                double y1 = snap(std::max(0., std::min(double(original.height), y * sy)));
                double x2 = snap(std::max(x1, std::min(double(original.width), (x + w) * sx)));
                double y2 = snap(std::max(y1, std::min(double(original.height), (y + h) * sy)));
                b = {x1, y1, x2 - x1, y2 - y1};
                if (!mask) area *= w > 0 && h > 0 ? (x2 - x1) * (y2 - y1) / (w * sx * h * sy) : 0;
                else {
                    constexpr double eps = 1e-4;
                    int mw = int(std::ceil(x2) - std::floor(x1)), mh = int(std::ceil(y2) - std::floor(y1));
                    bool synthesized = x == std::floor(x) && y == std::floor(y) && w == std::floor(w) && h == std::floor(h) &&
                        x >= 0 && y >= 0 && x + w <= o.mask.cols && y + h <= o.mask.rows;
                    if (w <= 0 || h <= 0 || x2 <= x1 || y2 <= y1 || o.mask.type() != CV_8UC1 || x < -eps || y < -eps || x + w > Target.width + eps ||
                        y + h > Target.height + eps || mw <= 0 || mh <= 0 ||
                        int64_t(mw) * mh > 16777216 || int64_t(o.mask.cols) * o.mask.rows > 16777216 || synthesized ||
                        (o.mask.size() == Target && (std::abs(x) > eps || std::abs(y) > eps ||
                         std::abs(w - Target.width) > eps || std::abs(h - Target.height) > eps))) return false;
                    cv::Mat tmp; double maxVal = 0;
                    cv::minMaxLoc(o.mask, nullptr, &maxVal); cv::inRange(o.mask, cv::Scalar(1), cv::Scalar(254), tmp);
                    cv::resize(o.mask, tmp, {mw, mh}, 0, 0, maxVal <= 1 || cv::countNonZero(tmp) == 0 ? cv::INTER_NEAREST : cv::INTER_LINEAR);
                    cv::threshold(tmp, tmp, maxVal <= 1 ? 0 : 127, 255, cv::THRESH_BINARY);
                    area = cv::countNonZero(tmp);
                    if (preserveMask) o.mask = std::move(tmp); else o.mask.release();
                }
            }
            o.area = static_cast<float>(area);
        }
        return true;
    }

    template<class Infer, class Store>
    void RunBucket(const std::vector<cv::Mat>& inputs, const std::vector<int>& ids, int limit, bool preserveMask,
                   Infer infer, Store store, const std::vector<bool>* rawFlags = nullptr,
                   std::function<void()> enableMask = {}) const {
        auto inferChunk = [&](const std::vector<cv::Mat>& chunk, bool retry) {
            auto samples = infer(chunk, retry);
            if (enableMask && NeedsMaskFallback(samples)) {
                samples.clear();
                enableMask();
                enableMask = nullptr;
                samples = infer(chunk, retry);
            }
            if (samples.size() != chunk.size())
                throw std::runtime_error("固定拉伸推理返回的样本数与输入图片数不一致");
            return samples;
        };
        for (size_t start = 0; start < ids.size(); start += limit) {
            size_t count = std::min(size_t(limit), ids.size() - start);
            std::vector<cv::Mat> chunk;
            chunk.reserve(count);
            for (size_t k = 0; k < count; ++k) chunk.push_back(inputs[ids[start + k]]);
            bool mixed = Prepare(chunk);
            auto samples = inferChunk(chunk, false);
            for (size_t k = 0; k < count; ++k) {
                int id = ids[start + k];
                const auto& original = inputs[id];
                const bool unsafe = rawFlags && k < rawFlags->size() && (*rawFlags)[k];
                if (mixed && original.size() != Target && (unsafe || !TryRestoreSample(samples[k], original.size(), preserveMask))) {
                    auto single = inferChunk({original}, true);
                    store(id, single.front());
                } else store(id, samples[k]);
            }
        }
    }
};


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
    mutable int _cachedModelBatchLimit = 0;
    mutable detail::FixedStretchResizeSpec _stretch;
    std::shared_ptr<dlcv_infer::Model> _model;
    ModelPoolLease _modelLease;

    void RefreshBaseProperties() {
        _configuredBatchSize = ReadInt("batch_size", 0);
    }

    int ResolveEffectiveBatchLimit() const;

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
    bool forceInferMask = false;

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

