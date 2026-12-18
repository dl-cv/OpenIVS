#pragma once

#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <string>
#include <vector>
#include <memory>
#include <cstddef>
#include <mutex>
#include <shared_mutex>
#include <functional>
#include <stdexcept>
#include <map>
#include <fstream>
#include <iostream>
#include <algorithm>
#include "json/json.hpp"
#include "opencv2/imgcodecs.hpp"
#include "opencv2/imgproc.hpp"
#ifndef DLCV_NATIVE_C_API_SKIP_INFER_EXPORT
#define DLCV_NATIVE_C_API_SKIP_INFER_EXPORT
#include "dlcv_infer_c_api.h"
#undef DLCV_NATIVE_C_API_SKIP_INFER_EXPORT
#else
#include "dlcv_infer_c_api.h"
#endif
#include "dlcv_sntl_admin.h"

// DLL 导出/导入宏（用于本项目生成的 dlcv_infer_cpp）
#if defined(_WIN32) || defined(__CYGWIN__)
#  ifdef DLCV_INFER_CPP_EXPORTS
#    define DLCV_INFER_CPP_API __declspec(dllexport)
#  else
#    define DLCV_INFER_CPP_API __declspec(dllimport)
#  endif
#else
#  define DLCV_INFER_CPP_API
#endif

#if defined(_WIN32) || defined(__CYGWIN__)
#  define DLCV_INFER_NATIVE_CALL __stdcall
#else
#  define DLCV_INFER_NATIVE_CALL
#endif

struct CApiModelEntry;

namespace dlcv_infer {

    class DllLoader;

    namespace flow {
        class FlowGraphModel;
        class DetModelModule;
        class ModelPool;
    }
    class Utils;

    DLCV_INFER_CPP_API std::wstring convertStringToWstring(const std::string& inputString);
    DLCV_INFER_CPP_API std::string convertWstringToString(const std::wstring& inputWstring);
    DLCV_INFER_CPP_API std::string convertWstringToUtf8(const std::wstring& inputWstring);
    DLCV_INFER_CPP_API std::wstring convertUtf8ToWstring(const std::string& inputUtf8);
    DLCV_INFER_CPP_API std::string convertWstringToGbk(const std::wstring& inputWstring);
    DLCV_INFER_CPP_API std::wstring convertGbkToWstring(const std::string& inputGbk);

    DLCV_INFER_CPP_API std::string convertUtf8ToGbk(const std::string& inputUtf8);
    DLCV_INFER_CPP_API std::string convertGbkToUtf8(const std::string& inputGbk);

    // 使用 nlohmann/json
    using json = nlohmann::json;

    DLCV_INFER_CPP_API json GetAllDogInfo();

#ifndef NVML_TYPES_H
#define NVML_TYPES_H

    // NVIDIA Management Library (NVML) 类型定义

#ifdef __cplusplus
    extern "C" {
#endif

        typedef void* nvmlDevice_t;

#ifdef __cplusplus
    }
#endif

#endif // NVML_TYPES_H 

    // 外部 DLL 接口函数类型定义
    typedef const char* (DLCV_INFER_NATIVE_CALL *JsonRequestFuncType)(const char* config_str);
    typedef void (DLCV_INFER_NATIVE_CALL *JsonFreeFuncType)(const char* result_ptr);
    typedef const char* (DLCV_INFER_NATIVE_CALL *LoadModelBinaryFuncType)(const unsigned char* model_data, size_t model_size, const char* config_str);
    typedef void (DLCV_INFER_NATIVE_CALL *FreeAllModelsFuncType)();
    typedef const char* (DLCV_INFER_NATIVE_CALL *GetDeviceInfoFuncType)();
    typedef void (DLCV_INFER_NATIVE_CALL *KeepMaxClockFuncType)();
    typedef const char* (DLCV_INFER_NATIVE_CALL *GetGpuInfoFuncType)();
    typedef void (DLCV_INFER_NATIVE_CALL *ResetMaxClockFuncType)();
    typedef void (DLCV_INFER_NATIVE_CALL *SetGpuMaxClockFuncType)(bool verbose);
    typedef int (DLCV_INFER_NATIVE_CALL *SetTrtWorkspaceLimitFuncType)(int limit);
    typedef void (DLCV_INFER_NATIVE_CALL *ResetGpuMaxClockFuncType)(bool verbose);
    typedef const char* (DLCV_INFER_NATIVE_CALL *GetPowerSchemeGuidFuncType)(int verbose);
    typedef int (DLCV_INFER_NATIVE_CALL *SetPowerSchemeGuidFuncType)(const char* schemeGuid, int verbose);
    typedef const char* (DLCV_INFER_NATIVE_CALL *GetPowerSchemeFuncType)(int verbose);
    typedef int (DLCV_INFER_NATIVE_CALL *SetPowerSchemeFuncType)(const char* schemeName, int verbose);
    typedef int (DLCV_INFER_NATIVE_CALL *SetCurrentProcessAffinityToBigCoresFuncType)(int verbose);
    typedef int (DLCV_INFER_NATIVE_CALL *SetCurrentProcessPriorityHighestFuncType)(
        int preferRealtime,
        int verbose,
        int bindBigCores);
    typedef int (DLCV_INFER_NATIVE_CALL *LoadModelCFuncType)(const char* modelPath, int deviceId);
    typedef int (DLCV_INFER_NATIVE_CALL *FreeModelCFuncType)(int modelIndex);
    namespace detail {
        // 此结构只解释底层 DLL 的二进制布局，不采用公开 C 结果结构。
        struct NativeCObjectResult {
            int category_id;
            char* category_name;
            float score;
            bool with_bbox;
            float area;
            float x, y, w, h;
            bool with_mask;
            DlcvCMask mask;
            bool with_angle;
            float angle;
            bool with_mean;
            double foreground_mean;
            double background_mean;
        };
        struct NativeCSampleResult {
            NativeCObjectResult* results;
            int n;
        };
        struct NativeCResult {
            int code;
            char* message;
            NativeCSampleResult* sample_results;
            int n;
        };
    }
    typedef detail::NativeCResult (DLCV_INFER_NATIVE_CALL *InferCFuncType)(
        int modelIndex,
        const DlcvCImageList* imageList);
    typedef void (DLCV_INFER_NATIVE_CALL *FreeModelResultCFuncType)(detail::NativeCResult* result);
    typedef const char* (DLCV_INFER_NATIVE_CALL *GetAllModelsFuncType)();

#ifdef DLCV_INFER_CPP_EXPORTS
    // DLL 加载器（内部使用）
    class DllLoader {
    private:
        friend class Utils;
        std::string dllName;
        std::string dllPath;
        std::string dllDevPath;
        void* hModule = nullptr;
        sntl_admin::DogProvider dogProvider;

        // 函数指针
        JsonRequestFuncType dlcv_load_model = nullptr;
        LoadModelBinaryFuncType dlcv_load_model_binary = nullptr;
        JsonRequestFuncType dlcv_free_model = nullptr;
        JsonRequestFuncType dlcv_get_model_info = nullptr;
        JsonRequestFuncType dlcv_infer = nullptr;
        JsonFreeFuncType dlcv_free_model_result = nullptr;
        JsonFreeFuncType dlcv_free_result = nullptr;
        FreeAllModelsFuncType dlcv_free_all_models = nullptr;
        GetDeviceInfoFuncType dlcv_get_device_info = nullptr;
        KeepMaxClockFuncType dlcv_keep_max_clock = nullptr;
        JsonRequestFuncType dlcv_get_index_type = nullptr;
        JsonRequestFuncType dlcv_register_dvs_model = nullptr;
        JsonRequestFuncType dlcv_get_dvs_model = nullptr;
        GetAllModelsFuncType dlcv_get_all_models = nullptr;
        JsonRequestFuncType dlcv_bind_index = nullptr;
        GetGpuInfoFuncType dlcv_get_gpu_info = nullptr;
        ResetMaxClockFuncType dlcv_reset_max_clock = nullptr;
        SetGpuMaxClockFuncType dlcv_set_gpu_max_clock = nullptr;
        SetTrtWorkspaceLimitFuncType dlcv_set_trt_workspace_limit = nullptr;
        ResetGpuMaxClockFuncType dlcv_reset_gpu_max_clock = nullptr;
        GetPowerSchemeGuidFuncType dlcv_get_power_scheme_guid = nullptr;
        SetPowerSchemeGuidFuncType dlcv_set_power_scheme_guid = nullptr;
        GetPowerSchemeFuncType dlcv_get_power_scheme = nullptr;
        SetPowerSchemeFuncType dlcv_set_power_scheme = nullptr;
        SetCurrentProcessAffinityToBigCoresFuncType dlcv_set_current_process_affinity_to_big_cores = nullptr;
        SetCurrentProcessPriorityHighestFuncType dlcv_set_current_process_priority_highest = nullptr;
        LoadModelCFuncType dlcv_load_model_c = nullptr;
        FreeModelCFuncType dlcv_free_model_c = nullptr;
        InferCFuncType dlcv_infer_c = nullptr;
        FreeModelResultCFuncType dlcv_free_model_result_c = nullptr;

        // 加载 DLL
        void LoadDll();
        void ResolveSymbols();
        static DllLoader& GetOrCreateForProvider(sntl_admin::DogProvider provider);
        static DllLoader& GetOrCreateForExistingModule(
            sntl_admin::DogProvider provider,
            void* module,
            const std::string& loadedPath);
        static DllLoader& GetOrSelectDefaultForModelProvider(
            sntl_admin::DogProvider provider,
            bool hasExplicitProvider);

        DllLoader(sntl_admin::DogProvider provider);
        DllLoader(
            sntl_admin::DogProvider provider,
            void* existingModule,
            const std::string& loadedPath);

    public:
        sntl_admin::DogProvider GetDogProvider() const { return dogProvider; }
        std::string GetLoadedNativeDllName() const { return dllName; }
        void* NativeModuleIdentity() const noexcept { return hModule; }

        static DllLoader& Instance();
        static DllLoader& GetExistingOrDefaultSentinel();
        static DllLoader& ResolveForIndex(int index, int& indexType);
        static DllLoader& EnsureForModel(const std::string& modelPath);
        static DllLoader& EnsureForModel(const std::wstring& modelPath);
        static DllLoader& ForModelBuffer(const unsigned char* modelData, size_t modelSize);
        LoadModelBinaryFuncType GetLoadModelBinaryFunc() const { return dlcv_load_model_binary; }

        /// <summary>
        /// 自动检测当前插入的加密狗，按 Sentinel 优先、Virbox 第二返回 Provider。
        /// 若均未检测到，返回 Unknown，不加载任何推理 DLL。
        /// </summary>
        static sntl_admin::DogProvider AutoDetectProvider();

        JsonRequestFuncType GetLoadModelFunc() const {
            return dlcv_load_model;
        }
        JsonRequestFuncType GetFreeModelFunc() const {
            return dlcv_free_model;
        }
        JsonRequestFuncType GetModelInfoFunc() const {
            return dlcv_get_model_info;
        }
        JsonRequestFuncType GetInferFunc() const {
            return dlcv_infer;
        }
        JsonFreeFuncType GetFreeModelResultFunc() const {
            return dlcv_free_model_result;
        }
        JsonFreeFuncType GetFreeResultFunc() const {
            return dlcv_free_result;
        }
        FreeAllModelsFuncType GetFreeAllModelsFunc() const {
            return dlcv_free_all_models;
        }
        GetDeviceInfoFuncType GetDeviceInfoFunc() const {
            return dlcv_get_device_info;
        }
        KeepMaxClockFuncType GetKeepMaxClockFunc() const {
            return dlcv_keep_max_clock;
        }
        bool SupportsSharedIndex() const {
            return dlcv_get_index_type && dlcv_bind_index && dlcv_free_model && dlcv_free_result;
        }
        bool SupportsDvsRegistry() const {
            return SupportsSharedIndex() && dlcv_register_dvs_model && dlcv_get_dvs_model;
        }
        int QueryIndexType(int index) const;
        int BindIndex(int index) const;
        int ReleaseIndex(int index) const;
        int RegisterDvsModel(const char* text) const;
        json GetDvsModel(int index) const;
        json GetAllModelsSnapshot() const;
        JsonRequestFuncType GetIndexTypeFunc() const { return dlcv_get_index_type; }
        JsonRequestFuncType GetRegisterDvsModelFunc() const { return dlcv_register_dvs_model; }
        JsonRequestFuncType GetDvsModelFunc() const { return dlcv_get_dvs_model; }
        GetAllModelsFuncType GetAllModelsFunc() const { return dlcv_get_all_models; }
        JsonRequestFuncType GetBindIndexFunc() const { return dlcv_bind_index; }
        GetGpuInfoFuncType GetGpuInfoFunc() const { return dlcv_get_gpu_info; }
        ResetMaxClockFuncType GetResetMaxClockFunc() const { return dlcv_reset_max_clock; }
        SetGpuMaxClockFuncType GetSetGpuMaxClockFunc() const { return dlcv_set_gpu_max_clock; }
        SetTrtWorkspaceLimitFuncType GetSetTrtWorkspaceLimitFunc() const { return dlcv_set_trt_workspace_limit; }
        ResetGpuMaxClockFuncType GetResetGpuMaxClockFunc() const { return dlcv_reset_gpu_max_clock; }
        GetPowerSchemeGuidFuncType GetPowerSchemeGuidFunc() const { return dlcv_get_power_scheme_guid; }
        SetPowerSchemeGuidFuncType GetSetPowerSchemeGuidFunc() const { return dlcv_set_power_scheme_guid; }
        GetPowerSchemeFuncType GetPowerSchemeFunc() const { return dlcv_get_power_scheme; }
        SetPowerSchemeFuncType GetSetPowerSchemeFunc() const { return dlcv_set_power_scheme; }
        SetCurrentProcessAffinityToBigCoresFuncType GetSetCurrentProcessAffinityToBigCoresFunc() const {
            return dlcv_set_current_process_affinity_to_big_cores;
        }
        SetCurrentProcessPriorityHighestFuncType GetSetCurrentProcessPriorityHighestFunc() const {
            return dlcv_set_current_process_priority_highest;
        }
        LoadModelCFuncType GetLoadModelCFunc() const { return dlcv_load_model_c; }
        FreeModelCFuncType GetFreeModelCFunc() const { return dlcv_free_model_c; }
        InferCFuncType GetInferCFunc() const { return dlcv_infer_c; }
        FreeModelResultCFuncType GetFreeModelResultCFunc() const { return dlcv_free_model_result_c; }
    };
#endif

    // 用于存储推理结果的结构体
    // 注意：这些结构体会出现在导出函数(Model::Infer 等)的签名中，但结构体本身不导出，
    // 以避免 C4251（导出类/结构体含 STL/cv::Mat 成员）警告。
    struct ObjectResult {
        int categoryId;
        std::string categoryName;
        float score;
        float area;
        std::vector<double> bbox;
        bool withMask;
        cv::Mat mask;
        bool withBbox;
        bool withAngle;
        float angle;
        json extraInfo;

        ObjectResult(int id, const std::string& name, float s, float a,
            const std::vector<double>& b, bool wm, const cv::Mat& m,
            bool wb = true, bool wa = false, float ang = -100.0f,
            json extra = nullptr)
            : categoryId(id), categoryName(name), score(s), area(a),
            bbox(b), withMask(wm), mask(m),
            withBbox(wb), withAngle(wa), angle(ang), extraInfo(std::move(extra)) {
            if (!extraInfo.is_null() && !extraInfo.is_object()) {
                throw std::invalid_argument(std::string("extra_info 必须为对象或 null，实际类型为 ") + extraInfo.type_name());
            }
            if (extraInfo.is_object() && extraInfo.empty()) extraInfo = nullptr;
        }
    };

    struct SampleResult {
        std::vector<ObjectResult> results;
        json extraInfo;

        explicit SampleResult(std::vector<ObjectResult> r, json extra = nullptr)
            : results(std::move(r)), extraInfo(std::move(extra)) {}
    };

    struct Result {
        std::vector<SampleResult> sampleResults;

        explicit Result(std::vector<SampleResult> sr) : sampleResults(std::move(sr)) {}
    };

    struct FlowNodeTiming {
        int nodeId = -1;
        std::string nodeType;
        std::string nodeTitle;
        double elapsedMs = 0.0;
    };

    // 模型封装
#pragma warning(push)
#pragma warning(disable: 4251)
    class DLCV_INFER_CPP_API Model {
    protected:
        // 内部推理
        std::pair<json, const char*> InferInternal(const std::vector<cv::Mat>& images, const json& params_json);

        // 解析推理结果
        Result ParseToStructResult(const json& resultObject);

        // 解析推理结果并保留底层返回的 mask 尺寸与内容。
        Result ParseToStructResultPreservingOriginalMask(const json& resultObject);

        Result ParseToStructResultInternal(const json& resultObject, bool preserveOriginalMask);

        struct RawSampleCheck {
            bool (*predicate)(const json&);
            std::vector<bool>& flags;
        };
        Result ParseToStructResultInternal(const json& resultObject, bool preserveOriginalMask,
                                           const RawSampleCheck* check);

    public:
        int modelIndex = -1;
        /// <summary>
        /// 是否拥有 modelIndex 对应底层模型的释放权。
        /// - true（默认）：析构/FreeModel 时会释放底层模型
        /// - false：不直接调用底层模型释放接口；共享索引对象释放时减少自身增加的使用计数
        /// </summary>
        bool OwnModelIndex = true;

        Model();

        Model(const std::string& modelPath, int device_id = 0);

        // Windows 下推荐直接传 UTF-16 路径（std::wstring），内部会按本地代码页(GBK/936)转换后再加载，
        // 以避免调用侧手动做字符串编码转换导致路径乱码。
        Model(const std::wstring& modelPath, int device_id = 0);

        Model(const Model&) = delete;
        Model& operator=(const Model&) = delete;

        Model(Model&& other) noexcept;
        Model& operator=(Model&& other) noexcept;

        virtual ~Model();

        void FreeModel();

        json GetModelInfo();

        // 获取流程模型的完整信息。
        json GetDvsModelInfo();

        Result Infer(const cv::Mat& image, const json& params_json = nullptr);

        Result InferBatch(const std::vector<cv::Mat>& image_list, const json& params_json = nullptr);

        // 供结构化 C 接口使用；普通模型保留底层返回的原始 mask，流程模型行为不变。
        Result InferBatchPreservingOriginalMask(
            const std::vector<cv::Mat>& image_list,
            const json& params_json = nullptr);

        json InferOneOutJson(const cv::Mat& image, const json& params_json = nullptr);

        static void GetLastInferTiming(double& dlcvInferMs, double& totalInferMs);
        static std::vector<FlowNodeTiming> GetLastFlowNodeTimings();
        // 读取当前线程最近一次推理的流程判定状态；必须与 Infer/InferBatch/
        // InferOneOutJson 在同一线程调用。未产生判定状态时返回 false。
        static bool GetLastInspectionStatus(
            bool& ok,
            std::vector<std::string>& reasons,
            size_t sampleIndex = 0);

    private:
        friend struct ::CApiModelEntry;
        friend class flow::FlowGraphModel;
        friend class flow::DetModelModule;
#ifdef DLCV_INFER_CPP_EXPORTS
        friend class flow::ModelPool;
        Model(std::shared_ptr<const std::vector<unsigned char>> modelData,
              const std::string& modelName, int device_id);
#endif
        bool _isFlowGraphMode = false;
        int _deviceId = 0;
        flow::FlowGraphModel* _flowModel = nullptr;
        int _expectedChCache = -2;
        bool _hasCachedModelInfo = false;
        json _cachedModelInfo;
        bool _indexBound = false;
        bool _indexReady = false;
        bool _ownsNativeModelIndex = false;
        bool _ownsRegisteredDvsIndex = false;
        bool _hasDvsDescription = false;
        json _dvsDescription;
        std::mutex _indexStateMu;
        // 全内存流程加载时该字符串保持为空。
        std::string _tempDir;

        void EnsureBoundIndexReady();
        void SetPreferredDllLoader(DllLoader* loader) noexcept;
        void LoadFlowArchiveAndRegister(const std::wstring& modelPath, int deviceId);
        void RestoreFlowFromSharedInfo(const json& flowInfo);
        bool ReleaseBoundIndexNoexcept();
        mutable std::shared_mutex _stateMutex;
        std::mutex _modelInfoMutex;

        Result InferBatchInternal(
            const std::vector<cv::Mat>& image_list,
            const json& params_json,
            bool preserveOriginalMask);

        Result InferBatchInternal(const std::vector<cv::Mat>& image_list, const json& params_json,
                                  bool preserveOriginalMask, const RawSampleCheck* check);

        void freeModelLocked();
        json getModelInfoLocked();
        int resolveEffectiveInputCh();
        std::vector<cv::Mat> prepareInferInputBatch(const std::vector<cv::Mat>& images);
    protected:
        DllLoader* _dllLoader = nullptr;
        sntl_admin::DogProvider _loadedDogProvider = sntl_admin::DogProvider::Unknown;
        std::string _loadedNativeDllName;

    public:
        sntl_admin::DogProvider LoadedDogProvider() const { return _loadedDogProvider; }
        std::string LoadedNativeDllName() const { return _loadedNativeDllName; }
#ifdef DLCV_INFER_CPP_EXPORTS
        DllLoader* LoadedDllLoader() const { return _dllLoader; }
#endif
    };
#pragma warning(pop)

    /// <summary>
    /// 从已加载的共享索引创建模型对象，并在创建时绑定该索引。
    /// </summary>
    inline Model CreateModelFromIndex(int index) {
        if (index < 0) {
            throw std::invalid_argument("model index 必须是非负整数");
        }
        Model model;
        model.modelIndex = index;
        model.OwnModelIndex = false;
        (void)model.GetModelInfo();
        return model;
    }

    /// <summary>
    /// 工具类：静态方法集合。
    /// 注意：FreeAllModels 会释放当前进程已加载推理模块中的全部模型和 DVS，属于全局操作。
    /// </summary>
    class DLCV_INFER_CPP_API Utils {
    public:
        static std::string JsonToString(const json& j);

        /// <summary>
        /// 释放当前进程已加载的全部推理模块中的模型与 DVS（全局释放）。
        /// </summary>
        static void FreeAllModels();

        /// <summary>
        /// 获取当前进程已加载推理模块的模型与 DVS 快照，不主动加载模块。
        /// </summary>
        static json GetAllModels();

        static json GetDeviceInfo();

        // OCR 推理
        static Result OcrInfer(Model& detectModel, Model& recognizeModel, const cv::Mat& image);

        // 获取 GPU 信息
        static json GetGpuInfo();
        static void KeepMaxClock();

        // NVML API 封装
        static int nvmlInit();
        static int nvmlShutdown();
        static int nvmlDeviceGetCount(unsigned int* deviceCount);
        static int nvmlDeviceGetName(nvmlDevice_t device, char* name, unsigned int length);
        static int nvmlDeviceGetHandleByIndex(unsigned int index, nvmlDevice_t* device);
    };

    class DLCV_INFER_CPP_API NativeApi {
    public:
        static const char* LoadModel(const char* configStr);
        static const char* FreeModel(const char* configStr);
        static const char* GetModelInfo(const char* configStr);
        static const char* Infer(const char* configStr);
        static void FreeModelResult(const char* configStr);
        static void FreeResult(const char* resultPtr);
        static void FreeAllModels();

        static const char* GetDeviceInfo();
        static const char* GetGpuInfo();

        static void KeepMaxClock();
        static void ResetMaxClock();
        static void SetGpuMaxClock(bool verbose);
        // 旧版推理 DLL 不支持此设置时返回 -1，仍可加载模型和推理。
        static int SetTrtWorkspaceLimit(int limit);
        static void ResetGpuMaxClock(bool verbose);

        static const char* GetPowerSchemeGuid(int verbose);
        static int SetPowerSchemeGuid(const char* schemeGuid, int verbose);
        static const char* GetPowerScheme(int verbose);
        static int SetPowerScheme(const char* schemeName, int verbose);
        static int SetCurrentProcessAffinityToBigCores(int verbose);
        static int SetCurrentProcessPriorityHighest(
            int preferRealtime,
            int verbose,
            int bindBigCores);

        static int LoadModelC(const char* modelPath, int deviceId);
        static int FreeModelC(int modelIndex);
        static DlcvCResult InferC(int modelIndex, const DlcvCImageList& imageList);
        static void FreeModelResultC(DlcvCResult& result);
    };
}
