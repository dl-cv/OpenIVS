#pragma once

#include <algorithm>
#include <cctype>
#include <cerrno>
#include <cmath>
#include <cstdlib>
#include <cstdint>
#include <cstring>
#include <exception>
#include <limits>
#include <system_error>
#include <thread>
#include <vector>

#include "flow/FlowTypes.h"
#include "opencv2/imgproc.hpp"

namespace dlcv_infer {
namespace flow {

inline void AppendRleRun(std::vector<int>& runs, long long count) {
    constexpr long long kMaxRun = static_cast<long long>((std::numeric_limits<int>::max)());
    while (count > kMaxRun) {
        runs.push_back(static_cast<int>(kMaxRun));
        runs.push_back(0);
        count -= kMaxRun;
    }
    runs.push_back(static_cast<int>(count));
}

inline void EncodeMaskRuns(const cv::Mat& mask, int& width, int& height, std::vector<int>& runs) {
    width = 0;
    height = 0;
    runs.clear();
    if (mask.empty()) return;

    height = std::max(0, mask.rows);
    width = std::max(0, mask.cols);
    if (width <= 0 || height <= 0) return;

    cv::Mat single;
    if (mask.channels() == 1) {
        single = mask;
    } else if (mask.channels() == 3) {
        cv::cvtColor(mask, single, cv::COLOR_BGR2GRAY);
    } else if (mask.channels() == 4) {
        cv::cvtColor(mask, single, cv::COLOR_BGRA2GRAY);
    } else {
        cv::extractChannel(mask, single, 0);
    }

    runs.reserve(64);
    if (single.type() == CV_8UC1) {
        bool hasGtOne = false;
        for (int r = 0; r < height && !hasGtOne; ++r) {
            const uint8_t* row = single.ptr<uint8_t>(r);
            for (int c = 0; c < width; ++c) {
                if (row[c] > 1) {
                    hasGtOne = true;
                    break;
                }
            }
        }
        const uint8_t thresholdExclusive = hasGtOne ? 127 : 0;
        int currentValue = 0; // 首段固定为 0
        long long count = 0;
        for (int r = 0; r < height; ++r) {
            const uint8_t* row = single.ptr<uint8_t>(r);
            for (int c = 0; c < width; ++c) {
                const int bit = row[c] > thresholdExclusive ? 1 : 0;
                if (bit == currentValue) {
                    count += 1;
                } else {
                    AppendRleRun(runs, count);
                    currentValue = bit;
                    count = 1;
                }
            }
        }
        AppendRleRun(runs, count);
        return;
    }

    double minValue = 0.0;
    double maxValue = 0.0;
    cv::minMaxLoc(single, &minValue, &maxValue);
    cv::Mat u8;
    if (minValue >= 0.0 && maxValue <= 1.0) {
        cv::compare(single, cv::Scalar(0.5), u8, cv::CMP_GE);
    } else {
        cv::compare(single, cv::Scalar(127.0), u8, cv::CMP_GT);
    }

    const long long total = static_cast<long long>(width) * static_cast<long long>(height);
    int currentValue = 0; // 首段固定为 0
    long long count = 0;
    long long processed = 0;
    for (int r = 0; r < height && processed < total; ++r) {
        const uint8_t* row = u8.ptr<uint8_t>(r);
        for (int c = 0; c < width && processed < total; ++c, ++processed) {
            const int bit = row[c] != 0 ? 1 : 0;
            if (bit == currentValue) {
                count += 1;
            } else {
                AppendRleRun(runs, count);
                currentValue = bit;
                count = 1;
            }
        }
    }
    AppendRleRun(runs, count);
}

inline std::string FormatMaskIdentity(int width, int height, const std::vector<int>& runs) {
    if (width <= 0 || height <= 0) return std::string();
    std::string out;
    out.reserve(24 + runs.size() * 4);
    out += std::to_string(width);
    out.push_back('x');
    out += std::to_string(height);
    out.push_back(':');
    for (size_t i = 0; i < runs.size(); ++i) {
        if (i > 0) out.push_back(',');
        out += std::to_string(runs[i]);
    }
    return out;
}

inline std::string MatToMaskIdentity(const cv::Mat& mask) {
    int width = 0;
    int height = 0;
    std::vector<int> runs;
    EncodeMaskRuns(mask, width, height, runs);
    return FormatMaskIdentity(width, height, runs);
}

/// <summary>
/// 将单通道掩膜 Mat 按行优先展开为数字 RLE：首段永远为 0，随后每段在 0/1 间切换。
/// 仅存储 width, height, runs（像素值非零视为 1）。对齐 OpenIVS/DlcvCsharpApi/MaskRleUtils.cs。
/// </summary>
inline Json MatToMaskInfo(const cv::Mat& mask) {
    int width = 0;
    int height = 0;
    std::vector<int> runs;
    EncodeMaskRuns(mask, width, height, runs);

    Json obj = Json::object();
    obj["width"] = width;
    obj["height"] = height;
    obj["runs"] = runs;
    return obj;
}

inline bool TryReadIntLike(const Json& token, int& outVal) {
    if (token.is_number_integer()) {
        outVal = token.get<int>();
        return true;
    }
    if (token.is_number_unsigned()) {
        const unsigned long long u = token.get<unsigned long long>();
        outVal = static_cast<int>(std::min<unsigned long long>(u, static_cast<unsigned long long>(std::numeric_limits<int>::max())));
        return true;
    }
    if (token.is_number_float()) {
        outVal = static_cast<int>(token.get<double>());
        return true;
    }
    if (token.is_string()) {
        const std::string s = token.get<std::string>();
        if (s.empty()) return false;
        char* endPtr = nullptr;
        const long long v = std::strtoll(s.c_str(), &endPtr, 10);
        if (endPtr == s.c_str()) return false;
        if (v > static_cast<long long>(std::numeric_limits<int>::max())) {
            outVal = std::numeric_limits<int>::max();
        } else if (v < static_cast<long long>(std::numeric_limits<int>::min())) {
            outVal = std::numeric_limits<int>::min();
        } else {
            outVal = static_cast<int>(v);
        }
        return true;
    }
    return false;
}

inline bool TryReadLongLike(const Json& token, long long& outVal) {
    if (token.is_number_unsigned()) {
        const unsigned long long u = token.get<unsigned long long>();
        outVal = u <= static_cast<unsigned long long>((std::numeric_limits<long long>::max)())
            ? static_cast<long long>(u)
            : (std::numeric_limits<long long>::max)();
        return true;
    }
    if (token.is_number_integer()) {
        outVal = token.get<long long>();
        return true;
    }
    if (token.is_number_float()) {
        const double d = token.get<double>();
        if (!std::isfinite(d)) return false;
        constexpr double kMaxVal = static_cast<double>((std::numeric_limits<long long>::max)());
        constexpr double kMinVal = static_cast<double>((std::numeric_limits<long long>::min)());
        if (d >= kMaxVal) {
            outVal = (std::numeric_limits<long long>::max)();
        } else if (d <= kMinVal) {
            outVal = (std::numeric_limits<long long>::min)();
        } else {
            outVal = static_cast<long long>(d);
        }
        return true;
    }
    if (token.is_string()) {
        const std::string& raw = token.get_ref<const std::string&>();
        size_t begin = 0;
        while (begin < raw.size() && std::isspace(static_cast<unsigned char>(raw[begin])) != 0) {
            ++begin;
        }
        size_t end = raw.size();
        while (end > begin && std::isspace(static_cast<unsigned char>(raw[end - 1])) != 0) {
            --end;
        }
        if (begin >= end) return false;

        const std::string trimmed = raw.substr(begin, end - begin);
        if (trimmed[0] == '-') {
            char* endPtr = nullptr;
            errno = 0;
            const long long v = std::strtoll(trimmed.c_str(), &endPtr, 10);
            if (endPtr == trimmed.c_str() || *endPtr != '\0' || errno == ERANGE) return false;
            outVal = v;
            return true;
        }

        const char* parseStart = trimmed.c_str();
        if (parseStart[0] == '+') ++parseStart;
        if (std::isdigit(static_cast<unsigned char>(*parseStart)) == 0) return false;
        char* endPtr = nullptr;
        errno = 0;
        const unsigned long long u = std::strtoull(parseStart, &endPtr, 10);
        if (endPtr == parseStart || *endPtr != '\0') return false;
        if (errno == ERANGE || u > static_cast<unsigned long long>((std::numeric_limits<long long>::max)())) {
            outVal = (std::numeric_limits<long long>::max)();
            return true;
        }
        outVal = static_cast<long long>(u);
        return true;
    }
    return false;
}

inline bool TryReadMaskInfoHeader(const Json& maskInfo, int& width, int& height, const Json::array_t*& runsArr) {
    width = 0;
    height = 0;
    runsArr = nullptr;
    if (!maskInfo.is_object()) return false;

    const auto itW = maskInfo.find("width");
    const auto itH = maskInfo.find("height");
    const auto itRuns = maskInfo.find("runs");
    if (itW == maskInfo.end() || itH == maskInfo.end() || itRuns == maskInfo.end()) return false;
    if (!itRuns->is_array()) return false;
    if (itW->is_number_integer() && itH->is_number_integer()) {
        width = itW->get<int>();
        height = itH->get<int>();
    } else {
        if (!TryReadIntLike(*itW, width) || !TryReadIntLike(*itH, height)) return false;
    }
    if (width <= 0 || height <= 0) return false;
    runsArr = &itRuns->get_ref<const Json::array_t&>();
    return true;
}

inline std::string MaskInfoToIdentity(const Json& maskInfo) {
    int width = 0;
    int height = 0;
    const Json::array_t* runsArr = nullptr;
    if (!TryReadMaskInfoHeader(maskInfo, width, height, runsArr)) return std::string();

    std::string out;
    out.reserve(24 + runsArr->size() * 4);
    out += std::to_string(width);
    out.push_back('x');
    out += std::to_string(height);
    out.push_back(':');
    for (size_t i = 0; i < runsArr->size(); ++i) {
        if (i > 0) out.push_back(',');
        long long count = 0;
        const Json& tok = (*runsArr)[i];
        if (tok.is_number_unsigned()) {
            const unsigned long long u = tok.get<unsigned long long>();
            count = u <= static_cast<unsigned long long>((std::numeric_limits<long long>::max)())
                ? static_cast<long long>(u)
                : (std::numeric_limits<long long>::max)();
        } else if (tok.is_number_integer()) {
            count = tok.get<long long>();
        } else if (!TryReadLongLike(tok, count)) {
            count = 0;
        }
        out += std::to_string(count);
    }
    return out;
}

/// <summary>
/// 从数字 RLE 信息还原单通道掩膜（CV_8UC1），1 段写入 255，0 段写入 0。
/// 期望字段：width(int), height(int), runs(int[])；首段为 0。
/// </summary>
inline cv::Mat MaskInfoToMat(const Json& maskInfo) {
    int width = 0;
    int height = 0;
    const Json::array_t* runsArr = nullptr;
    if (!TryReadMaskInfoHeader(maskInfo, width, height, runsArr)) return cv::Mat();

    cv::Mat dst(height, width, CV_8UC1, cv::Scalar(0));
    if (!dst.isContinuous()) dst = dst.clone();
    const long long total = static_cast<long long>(width) * static_cast<long long>(height);
    uint8_t* basePtr = reinterpret_cast<uint8_t*>(dst.data);

    long long idx = 0;
    int value = 0; // 首段为 0
    for (size_t i = 0; i < runsArr->size() && idx < total; i++) {
        long long count = 0;
        if (!TryReadLongLike((*runsArr)[i], count)) {
            count = 0;
        }
        if (count <= 0) {
            value ^= 1;
            continue;
        }
        const long long writeCount = std::min<long long>(count, total - idx);
        if (value == 1 && writeCount > 0) {
            std::memset(basePtr + idx, 0xFF, static_cast<size_t>(writeCount));
        }
        idx += writeCount;
        value ^= 1;
    }
    return dst;
}

/// <summary>
/// 从二值 mask 提取最小外接旋转框。
/// 使用外轮廓点代替全量前景点，降低 minAreaRect 输入规模。
/// </summary>
inline bool TryComputeMinAreaRectInplace(cv::Mat& binaryMask, cv::RotatedRect& rotatedRect) {
    rotatedRect = cv::RotatedRect();
    if (binaryMask.empty()) return false;

    std::vector<std::vector<cv::Point>> contours;
    cv::findContours(binaryMask, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
    if (contours.empty()) return false;

    size_t totalPoints = 0;
    int firstNonEmptyIndex = -1;
    int nonEmptyContourCount = 0;
    for (size_t i = 0; i < contours.size(); i++) {
        const auto& contour = contours[i];
        if (contour.empty()) continue;
        if (firstNonEmptyIndex < 0) firstNonEmptyIndex = static_cast<int>(i);
        totalPoints += contour.size();
        nonEmptyContourCount += 1;
    }

    if (totalPoints == 0 || firstNonEmptyIndex < 0) return false;

    if (nonEmptyContourCount == 1) {
        rotatedRect = cv::minAreaRect(contours[static_cast<size_t>(firstNonEmptyIndex)]);
        return true;
    }

    std::vector<cv::Point> allPoints;
    allPoints.reserve(totalPoints);
    for (const auto& contour : contours) {
        if (contour.empty()) continue;
        allPoints.insert(allPoints.end(), contour.begin(), contour.end());
    }
    if (allPoints.empty()) return false;

    rotatedRect = cv::minAreaRect(allPoints);
    return true;
}

inline bool TryComputeMinAreaRect(const cv::Mat& maskMat, cv::RotatedRect& rotatedRect) {
    if (maskMat.empty()) {
        rotatedRect = cv::RotatedRect();
        return false;
    }

    cv::Mat binary;
    if (maskMat.type() == CV_8UC1) {
        binary = maskMat.clone();
    } else if (maskMat.channels() == 1) {
        maskMat.convertTo(binary, CV_8U);
    } else {
        cv::cvtColor(maskMat, binary, cv::COLOR_BGR2GRAY);
    }
    if (binary.empty()) {
        rotatedRect = cv::RotatedRect();
        return false;
    }

    return TryComputeMinAreaRectInplace(binary, rotatedRect);
}

/// <summary>
/// 从 RLE mask 直接提取最小外接旋转框。
/// </summary>
inline bool TryComputeMinAreaRectFromMaskInfo(const Json& maskInfo, cv::RotatedRect& rotatedRect) {
    int width = 0;
    int height = 0;
    const Json::array_t* runsArr = nullptr;
    if (!TryReadMaskInfoHeader(maskInfo, width, height, runsArr)) {
        rotatedRect = cv::RotatedRect();
        return false;
    }

    const long long total = static_cast<long long>(width) * static_cast<long long>(height);
    if (total <= 0) {
        rotatedRect = cv::RotatedRect();
        return false;
    }

    // 快速路径：直接基于 RLE 统计每行前景范围，增量推进 (x, y)，避免逐像素解码与整数除法。
    std::vector<int> rowMin(static_cast<size_t>(height), std::numeric_limits<int>::max());
    std::vector<int> rowMax(static_cast<size_t>(height), -1);
    long long idx = 0;
    int curY = 0;
    int curX = 0;
    int value = 0;

    for (size_t i = 0; i < runsArr->size() && idx < total; i++) {
        long long count = 0;
        if (!TryReadLongLike((*runsArr)[i], count)) {
            count = 0;
        }
        if (count <= 0) {
            value ^= 1;
            continue;
        }

        const long long writeCount = std::min<long long>(count, total - idx);
        long long remain = writeCount;
        while (remain > 0 && curY < height) {
            const int seg = static_cast<int>(std::min<long long>(remain, static_cast<long long>(width - curX)));
            if (value == 1 && seg > 0) {
                const int x0 = curX;
                const int x1 = curX + seg - 1;
                int& minRef = rowMin[static_cast<size_t>(curY)];
                int& maxRef = rowMax[static_cast<size_t>(curY)];
                if (x0 < minRef) minRef = x0;
                if (x1 > maxRef) maxRef = x1;
            }
            curX += seg;
            if (curX >= width) {
                curX = 0;
                ++curY;
            }
            remain -= seg;
        }

        idx += writeCount;
        value ^= 1;
    }

    std::vector<cv::Point2f> points;
    points.reserve(static_cast<size_t>(height) * 4);
    for (int y = 0; y < height; y++) {
        const int xMin = rowMin[static_cast<size_t>(y)];
        const int xMax = rowMax[static_cast<size_t>(y)];
        if (xMax < xMin) continue;

        const bool prevSame = (y > 0 &&
            rowMin[static_cast<size_t>(y - 1)] == xMin &&
            rowMax[static_cast<size_t>(y - 1)] == xMax);
        const bool nextSame = (y + 1 < height &&
            rowMin[static_cast<size_t>(y + 1)] == xMin &&
            rowMax[static_cast<size_t>(y + 1)] == xMax);
        if (prevSame && nextSame) continue;

        const float fy = static_cast<float>(y);
        const float fy1 = static_cast<float>(y + 1);
        const float fx0 = static_cast<float>(xMin);
        const float fx1 = static_cast<float>(xMax + 1);
        points.emplace_back(fx0, fy);
        points.emplace_back(fx1, fy);
        points.emplace_back(fx0, fy1);
        points.emplace_back(fx1, fy1);
    }

    if (points.size() >= 3) {
        rotatedRect = cv::minAreaRect(points);
        return true;
    }

    // 兜底路径：与原实现保持一致。
    cv::Mat binaryMask = MaskInfoToMat(maskInfo);
    if (binaryMask.empty()) {
        rotatedRect = cv::RotatedRect();
        return false;
    }
    return TryComputeMinAreaRectInplace(binaryMask, rotatedRect);
}

/// <summary>
/// 计算 RLE Mask 的非零面积（累加 runs 中奇数索引的长度）
/// </summary>
inline double CalculateMaskArea(const Json& maskInfo) {
    int width = 0;
    int height = 0;
    const Json::array_t* runs = nullptr;
    if (!TryReadMaskInfoHeader(maskInfo, width, height, runs)) return 0.0;

    const long long total = static_cast<long long>(width) * static_cast<long long>(height);
    if (total <= 0) return 0.0;

    long long idx = 0;
    long long area = 0;
    int value = 0; // 首段为 0
    for (size_t i = 0; i < runs->size() && idx < total; ++i) {
        long long count = 0;
        if (!TryReadLongLike((*runs)[i], count)) {
            count = 0;
        }
        if (count <= 0) {
            value ^= 1;
            continue;
        }
        const long long writeCount = std::min<long long>(count, total - idx);
        if (value == 1) {
            area += writeCount;
        }
        idx += writeCount;
        value ^= 1;
    }
    return static_cast<double>(area);
}

namespace detail {

template <typename Fn, typename SpawnFn>
inline void RunIndexedWorkersWithSpawner(
    size_t total,
    size_t parallelThreshold,
    Fn&& fn,
    SpawnFn&& spawnWorker,
    bool forceParallelForTest = false) {
    if (total == 0) return;
    if (total < parallelThreshold) {
        for (size_t idx = 0; idx < total; ++idx) {
            fn(idx);
        }
        return;
    }

    struct ThreadJoinGuard final {
        std::vector<std::thread>& Threads;
        ~ThreadJoinGuard() {
            for (auto& th : Threads) {
                if (th.joinable()) th.join();
            }
        }
    };

    const unsigned int hw = std::thread::hardware_concurrency();
    const size_t effectiveHw = forceParallelForTest ? std::max<size_t>(4, static_cast<size_t>(hw))
                                                    : (hw > 0 ? static_cast<size_t>(hw) : 4);
    const size_t maxWorkers = std::min<size_t>(8, effectiveHw);
    const size_t workerCount = std::min(maxWorkers, std::max<size_t>(1, total / 4));
    if (workerCount <= 1) {
        for (size_t idx = 0; idx < total; ++idx) {
            fn(idx);
        }
        return;
    }

    std::vector<std::thread> workers;
    workers.reserve(workerCount);
    std::vector<std::exception_ptr> workerExceptions(workerCount);
    ThreadJoinGuard joinGuard{ workers };
    const size_t chunkSize = (total + workerCount - 1) / workerCount;
    size_t coveredEnd = 0;
    for (size_t w = 0; w < workerCount; ++w) {
        const size_t beginIdx = w * chunkSize;
        if (beginIdx >= total) break;
        const size_t endIdx = std::min(total, beginIdx + chunkSize);
        try {
            workers.push_back(spawnWorker(w, [&, w, beginIdx, endIdx]() {
                try {
                    for (size_t m = beginIdx; m < endIdx; ++m) {
                        fn(m);
                    }
                } catch (...) {
                    workerExceptions[w] = std::current_exception();
                }
            }));
            coveredEnd = endIdx;
        } catch (const std::system_error&) {
            // 线程派生受限时，由当前线程串行完成剩余分片。
            break;
        }
    }
    for (size_t m = coveredEnd; m < total; ++m) {
        fn(m);
    }
    for (auto& th : workers) {
        if (th.joinable()) th.join();
    }
    for (const auto& ex : workerExceptions) {
        if (ex) std::rethrow_exception(ex);
    }
}

template <typename Fn>
inline void RunIndexedWorkers(size_t total, size_t parallelThreshold, Fn&& fn) {
    RunIndexedWorkersWithSpawner(
        total,
        parallelThreshold,
        std::forward<Fn>(fn),
        [](size_t /*workerIndex*/, auto&& task) {
            return std::thread(std::forward<decltype(task)>(task));
        });
}

} // namespace detail

} // namespace flow
} // namespace dlcv_infer

