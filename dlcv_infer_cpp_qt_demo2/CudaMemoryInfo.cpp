#include "CudaMemoryInfo.h"

#ifdef _WIN32
#include <windows.h>
#include <pdh.h>
#include <pdhmsg.h>
#pragma comment(lib, "pdh.lib")
#else
#include <dlfcn.h>
#include <unistd.h>
#endif

#include <cmath>
#include <cwchar>
#include <string>
#include <vector>

namespace {

constexpr double kBytesPerMegabyte = 1024.0 * 1024.0;

using NvmlInitFn = int (*)();
using NvmlShutdownFn = int (*)();
using NvmlDeviceGetHandleByIndexFn = int (*)(unsigned int, void**);
using NvmlDeviceGetMemoryInfoFn = int (*)(void*, void*);

struct NvmlMemory {
    unsigned long long total;
    unsigned long long free;
    unsigned long long used;
};

#ifdef _WIN32
// WDDM 下 NVML 的进程显存字段不可用，用性能计数器读取本进程在显卡上的独占显存。
bool tryGetProcessUsedBytes(unsigned long long& usedBytes) {
    usedBytes = 0;
    PDH_HQUERY query = nullptr;
    if (PdhOpenQueryW(nullptr, 0, &query) != ERROR_SUCCESS) {
        return false;
    }

    const std::wstring pattern = L"\\GPU Process Memory(pid_"
        + std::to_wstring(GetCurrentProcessId()) + L"_*)\\Dedicated Usage";

    DWORD pathListLength = 0;
    PDH_STATUS status = PdhExpandWildCardPathW(nullptr, pattern.c_str(), nullptr, &pathListLength, 0);
    if (status == ERROR_SUCCESS) {
        // 当前进程没有显卡显存计数器实例，本程序占用为零。
        PdhCloseQuery(query);
        return true;
    }
    if (status != PDH_MORE_DATA || pathListLength == 0) {
        PdhCloseQuery(query);
        return false;
    }

    // pathListLength 是字符数，结尾另留两个空字符用于结束标志。
    std::vector<wchar_t> pathList(static_cast<size_t>(pathListLength) + 2, L'\0');
    status = PdhExpandWildCardPathW(nullptr, pattern.c_str(), pathList.data(), &pathListLength, 0);
    if (status != ERROR_SUCCESS) {
        PdhCloseQuery(query);
        return false;
    }

    std::vector<PDH_HCOUNTER> counters;
    for (const wchar_t* path = pathList.data(); *path != L'\0'; path += std::wcslen(path) + 1) {
        PDH_HCOUNTER counter = nullptr;
        if (PdhAddEnglishCounterW(query, path, 0, &counter) == ERROR_SUCCESS) {
            counters.push_back(counter);
        }
    }
    if (counters.empty()) {
        PdhCloseQuery(query);
        return true;
    }

    bool succeeded = false;
    if (PdhCollectQueryData(query) == ERROR_SUCCESS) {
        for (PDH_HCOUNTER counter : counters) {
            PDH_FMT_COUNTERVALUE value = {};
            if (PdhGetFormattedCounterValue(counter, PDH_FMT_LARGE, nullptr, &value) == ERROR_SUCCESS
                && value.CStatus == PDH_CSTATUS_VALID_DATA
                && value.largeValue > 0) {
                usedBytes += static_cast<unsigned long long>(value.largeValue);
                succeeded = true;
            }
        }
    }

    PdhCloseQuery(query);
    return succeeded;
}

bool tryGetDeviceTotalBytes(int deviceIndex, unsigned long long& totalBytes) {
    totalBytes = 0;
    HMODULE module = LoadLibraryW(L"nvml.dll");
    if (module == nullptr) {
        return false;
    }

    const auto init = reinterpret_cast<NvmlInitFn>(GetProcAddress(module, "nvmlInit_v2"));
    const auto shutdown = reinterpret_cast<NvmlShutdownFn>(GetProcAddress(module, "nvmlShutdown"));
    const auto getHandle = reinterpret_cast<NvmlDeviceGetHandleByIndexFn>(
        GetProcAddress(module, "nvmlDeviceGetHandleByIndex_v2"));
    const auto getMemory = reinterpret_cast<NvmlDeviceGetMemoryInfoFn>(
        GetProcAddress(module, "nvmlDeviceGetMemoryInfo"));

    bool succeeded = false;
    if (init != nullptr && shutdown != nullptr && getHandle != nullptr && getMemory != nullptr && init() == 0) {
        void* device = nullptr;
        if (getHandle(static_cast<unsigned int>(deviceIndex), &device) == 0 && device != nullptr) {
            NvmlMemory memory = {};
            if (getMemory(device, &memory) == 0 && memory.total > 0) {
                totalBytes = memory.total;
                succeeded = true;
            }
        }
        shutdown();
    }

    FreeLibrary(module);
    return succeeded;
}
#else
constexpr int kNvmlSuccess = 0;
constexpr int kNvmlErrorInsufficientSize = 7;

struct NvmlProcessInfoV1 {
    unsigned int pid;
    unsigned long long usedGpuMemory;
};

struct NvmlProcessInfoV2 {
    unsigned int pid;
    unsigned long long usedGpuMemory;
    unsigned int gpuInstanceId;
    unsigned int computeInstanceId;
};

using NvmlGetComputeProcessesFn = int (*)(void*, unsigned int*, void*);

struct LinuxNvmlMemorySnapshot {
    bool hasDeviceMemory = false;
    bool hasProcessMemory = false;
    unsigned long long processUsedBytes = 0;
    unsigned long long deviceUsedBytes = 0;
    unsigned long long deviceTotalBytes = 0;
};

template <typename ProcessInfo>
bool tryQueryProcessUsedBytes(
    void* device,
    NvmlGetComputeProcessesFn fn,
    unsigned int currentPid,
    unsigned long long& usedBytes) {
    if (fn == nullptr) return false;
    unsigned int count = 0;
    int status = fn(device, &count, nullptr);
    if (status == kNvmlSuccess) {
        usedBytes = 0;
        return true;
    }
    if (status != kNvmlErrorInsufficientSize || count == 0) {
        return false;
    }
    std::vector<ProcessInfo> infos(count + 8);
    count = static_cast<unsigned int>(infos.size());
    status = fn(device, &count, infos.data());
    if (status != kNvmlSuccess) {
        return false;
    }
    unsigned long long sum = 0;
    for (unsigned int i = 0; i < count; ++i) {
        if (infos[i].pid == currentPid && infos[i].usedGpuMemory != ~0ULL) {
            sum += infos[i].usedGpuMemory;
        }
    }
    usedBytes = sum;
    return true;
}

LinuxNvmlMemorySnapshot queryLinuxNvmlMemory(int deviceIndex) {
    LinuxNvmlMemorySnapshot snapshot;
    if (deviceIndex < 0) return snapshot;

    void* module = dlopen("libnvidia-ml.so.1", RTLD_LAZY | RTLD_LOCAL);
    if (module == nullptr) {
        module = dlopen("libnvidia-ml.so", RTLD_LAZY | RTLD_LOCAL);
    }
    if (module == nullptr) {
        return snapshot;
    }

    auto loadSymbol = [module](const char* primary, const char* fallback = nullptr) -> void* {
        void* sym = dlsym(module, primary);
        if (sym == nullptr && fallback != nullptr) {
            sym = dlsym(module, fallback);
        }
        return sym;
    };

    const auto init = reinterpret_cast<NvmlInitFn>(loadSymbol("nvmlInit_v2", "nvmlInit"));
    const auto shutdown = reinterpret_cast<NvmlShutdownFn>(loadSymbol("nvmlShutdown"));
    const auto getHandle = reinterpret_cast<NvmlDeviceGetHandleByIndexFn>(
        loadSymbol("nvmlDeviceGetHandleByIndex_v2", "nvmlDeviceGetHandleByIndex"));
    const auto getMemory = reinterpret_cast<NvmlDeviceGetMemoryInfoFn>(loadSymbol("nvmlDeviceGetMemoryInfo"));

    if (init != nullptr && shutdown != nullptr && getHandle != nullptr && getMemory != nullptr && init() == kNvmlSuccess) {
        void* device = nullptr;
        if (getHandle(static_cast<unsigned int>(deviceIndex), &device) == kNvmlSuccess && device != nullptr) {
            NvmlMemory memory = {};
            if (getMemory(device, &memory) == kNvmlSuccess && memory.total > 0) {
                snapshot.hasDeviceMemory = true;
                snapshot.deviceUsedBytes = memory.used;
                snapshot.deviceTotalBytes = memory.total;
            }

            const unsigned int pid = static_cast<unsigned int>(getpid());
            const auto getProcV2 = reinterpret_cast<NvmlGetComputeProcessesFn>(
                loadSymbol("nvmlDeviceGetComputeRunningProcesses_v3", "nvmlDeviceGetComputeRunningProcesses_v2"));
            const auto getProcV1 = reinterpret_cast<NvmlGetComputeProcessesFn>(
                loadSymbol("nvmlDeviceGetComputeRunningProcesses"));
            if (tryQueryProcessUsedBytes<NvmlProcessInfoV2>(device, getProcV2, pid, snapshot.processUsedBytes) ||
                tryQueryProcessUsedBytes<NvmlProcessInfoV1>(device, getProcV1, pid, snapshot.processUsedBytes)) {
                snapshot.hasProcessMemory = true;
            }
        }
        shutdown();
    }

    dlclose(module);
    return snapshot;
}
#endif

}  // namespace

namespace cuda_memory {

QString formatSize(unsigned long long bytes) {
    const double megabytes = std::round(static_cast<double>(bytes) / kBytesPerMegabyte * 100.0) / 100.0;
    if (megabytes < 1024.0) {
        return QString::number(megabytes, 'f', 2) + QStringLiteral(" MB");
    }
    return QString::number(megabytes / 1024.0, 'f', 2) + QStringLiteral(" GB");
}

QString describe(int deviceIndex) {
#ifdef _WIN32
    unsigned long long usedBytes = 0;
    if (!tryGetProcessUsedBytes(usedBytes)) {
        return QStringLiteral("CUDA 显存: 不可用");
    }

    unsigned long long totalBytes = 0;
    if (tryGetDeviceTotalBytes(deviceIndex, totalBytes)) {
        return QStringLiteral("CUDA 显存: 本程序 %1 / 共 %2")
            .arg(formatSize(usedBytes), formatSize(totalBytes));
    }
    return QStringLiteral("CUDA 显存: 本程序 %1").arg(formatSize(usedBytes));
#else
    const LinuxNvmlMemorySnapshot snapshot = queryLinuxNvmlMemory(deviceIndex);
    if (snapshot.hasProcessMemory && snapshot.hasDeviceMemory) {
        return QStringLiteral("CUDA 显存: 本程序 %1 / 共 %2")
            .arg(formatSize(snapshot.processUsedBytes), formatSize(snapshot.deviceTotalBytes));
    }
    if (snapshot.hasProcessMemory) {
        return QStringLiteral("CUDA 显存: 本程序 %1").arg(formatSize(snapshot.processUsedBytes));
    }
    if (snapshot.hasDeviceMemory) {
        return QStringLiteral("CUDA 显存: 设备已用 %1 / 共 %2")
            .arg(formatSize(snapshot.deviceUsedBytes), formatSize(snapshot.deviceTotalBytes));
    }
    return QStringLiteral("CUDA 显存: 不可用");
#endif
}

}  // namespace cuda_memory
