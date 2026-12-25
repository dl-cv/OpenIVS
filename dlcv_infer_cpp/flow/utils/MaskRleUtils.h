#pragma once

#include <algorithm>
#include <cctype>
#include <cstdlib>
#include <climits>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <vector>

#include "flow/FlowTypes.h"
#include "opencv2/imgproc.hpp"

namespace dlcv_infer {
namespace flow {

/// <summary>
/// 将单通道掩膜 Mat 按行优先展开为数字 RLE：首段永远为 0，随后每段在 0/1 间切换。
/// 仅存储 width, height, runs（0/1 数据与灰度数据分别处理）。对齐 OpenIVS/DlcvCsharpApi/MaskRleUtils.cs。
/// </summary>
inline Json MatToMaskInfo(const cv::Mat& mask) {
    int width = 0;
    int height = 0;
    std::vector<int> runs;

    if (!mask.empty()) {
        height = std::max(0, mask.rows);
        width = std::max(0, mask.cols);
        if (width > 0 && height > 0 && width <= INT_MAX / height) {
            cv::Mat src = mask;
            cv::Mat single;
            if (src.channels() == 1) {
                single = src;
            } else if (src.channels() == 3) {
                cv::cvtColor(src, single, cv::COLOR_BGR2GRAY);
            } else if (src.channels() == 4) {
                cv::cvtColor(src, single, cv::COLOR_BGRA2GRAY);
            } else {
                cv::extractChannel(src, single, 0);
            }

            cv::Mat u8;
            uint8_t threshold = 0;
            if (single.type() == CV_8UC1) {
                u8 = single;
                // 先判断整幅图是否为 0/1，子矩阵不能读取行尾填充。
                for (int y = 0; y < height; ++y) {
                    const auto* row = single.ptr<uint8_t>(y);
                    if (std::find_if(row, row + width, [](uint8_t v) { return v > 1; }) != row + width) {
                        threshold = 127;
                        break;
                    }
                }
            } else {
                double lo, hi;
                cv::minMaxLoc(single, &lo, &hi);
                if (lo >= 0.0 && hi <= 1.0) cv::compare(single, cv::Scalar(0.5), u8, cv::CMP_GE);
                else cv::compare(single, cv::Scalar(127.0), u8, cv::CMP_GT);
            }

            runs.reserve(64);
            bool foreground = false;
            int count = 0;
            const bool flat = u8.isContinuous();
            const size_t length = flat ? u8.total() : static_cast<size_t>(width);
            for (int y = 0; y < (flat ? 1 : height); ++y) {
                const auto* row = u8.ptr<uint8_t>(y);
                for (size_t x = 0; x < length; ++x) {
                    const bool bit = row[x] > threshold;
                    if (bit != foreground) {
                        runs.push_back(count);
                        foreground = bit;
                        count = 0;
                    }
                    ++count;
                }
            }
            runs.push_back(count);
        } else {
            width = 0;
            height = 0;
        }
    }

    Json obj = Json::object();
    obj["width"] = width;
    obj["height"] = height;
    obj["runs"] = runs;
    return obj;
}

inline bool TryReadIntLike(const Json& token, int& outVal) {
    if (token.is_number_unsigned()) {
        const unsigned long long u = token.get<unsigned long long>();
        outVal = static_cast<int>(std::min<unsigned long long>(u, static_cast<unsigned long long>(std::numeric_limits<int>::max())));
        return true;
    }
    if (token.is_number_integer()) {
        const auto v = token.get<int64_t>();
        outVal = v > INT_MAX ? INT_MAX : (v < INT_MIN ? INT_MIN : static_cast<int>(v));
        return true;
    }
    if (token.is_number_float()) {
        const double v = token.get<double>();
        if (!std::isfinite(v)) return false;
        outVal = static_cast<int>((std::max)(double(INT_MIN), (std::min)(double(INT_MAX), v)));
        return true;
    }
    if (token.is_string()) {
        const std::string s = token.get<std::string>();
        if (s.empty()) return false;
        char* endPtr = nullptr;
        const long long v = std::strtoll(s.c_str(), &endPtr, 10);
        if (endPtr == s.c_str()) return false;
        while (*endPtr && std::isspace(static_cast<unsigned char>(*endPtr))) ++endPtr;
        if (*endPtr != '\0') return false;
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
        outVal = static_cast<long long>((std::min)(u, static_cast<unsigned long long>((std::numeric_limits<long long>::max)())));
        return true;
    }
    if (token.is_number_integer()) {
        outVal = token.get<long long>();
        return true;
    }
    if (token.is_number_float()) {
        const double v = token.get<double>();
        if (!std::isfinite(v)) return false;
        constexpr double maxLl = 9223372036854774784.0;
        constexpr double minLl = -9223372036854775808.0;
        if (v >= maxLl) outVal = (std::numeric_limits<long long>::max)();
        else if (v <= minLl) outVal = (std::numeric_limits<long long>::min)();
        else outVal = static_cast<long long>(v);
        return true;
    }
    if (token.is_string()) {
        const std::string s = token.get<std::string>();
        if (s.empty()) return false;
        char* endPtr = nullptr;
        const long long v = std::strtoll(s.c_str(), &endPtr, 10);
        if (endPtr == s.c_str()) return false;
        while (*endPtr && std::isspace(static_cast<unsigned char>(*endPtr))) ++endPtr;
        if (*endPtr != '\0') return false;
        outVal = v;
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
    long long w = 0;
    long long h = 0;
    if (!TryReadLongLike(*itW, w) || !TryReadLongLike(*itH, h)) return false;
    if (w <= 0 || h <= 0 || w > INT_MAX || h > INT_MAX || w > INT_MAX / h) return false;
    width = static_cast<int>(w);
    height = static_cast<int>(h);
    runsArr = &itRuns->get_ref<const Json::array_t&>();
    return true;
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
    const int total = width * height;
    uint8_t* basePtr = reinterpret_cast<uint8_t*>(dst.data);

    int idx = 0;
    int value = 0; // 首段为 0
    for (size_t i = 0; i < runsArr->size() && idx < total; i++) {
        int count = 0;
        if (!TryReadIntLike((*runsArr)[i], count)) count = 0;
        if (count <= 0) {
            value ^= 1;
            continue;
        }
        const int writeCount = std::min(count, total - idx);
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

    const int total = width * height;
    if (total <= 0) {
        rotatedRect = cv::RotatedRect();
        return false;
    }

    // 快速路径：直接基于 RLE 统计每行前景范围，避免完整解码与 findContours。
    std::vector<int> rowMin(static_cast<size_t>(height), std::numeric_limits<int>::max());
    std::vector<int> rowMax(static_cast<size_t>(height), -1);
    int idx = 0;
    int value = 0;

    for (size_t i = 0; i < runsArr->size() && idx < total; i++) {
        int count = 0;
        if (!TryReadIntLike((*runsArr)[i], count)) count = 0;
        if (count <= 0) {
            value ^= 1;
            continue;
        }

        const int writeCount = std::min(count, total - idx);
        if (value == 1 && writeCount > 0) {
            int remain = writeCount;
            int pos = idx;
            while (remain > 0) {
                const int y = pos / width;
                const int x = pos - y * width;
                const int seg = std::min(remain, width - x);
                const int x0 = x;
                const int x1 = x + seg - 1;
                if (y >= 0 && y < height && x1 >= x0) {
                    int& minRef = rowMin[static_cast<size_t>(y)];
                    int& maxRef = rowMax[static_cast<size_t>(y)];
                    if (x0 < minRef) minRef = x0;
                    if (x1 > maxRef) maxRef = x1;
                }
                pos += seg;
                remain -= seg;
            }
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

    // 任一前景行至少产生四个角点；无前景时无需再解码整幅图。
    rotatedRect = cv::RotatedRect();
    return false;
}

/// <summary>
/// 计算 RLE Mask 的非零面积（累加 runs 中奇数索引的长度）
/// </summary>
inline double CalculateMaskArea(const Json& maskInfo) {
    int width = 0;
    int height = 0;
    const Json::array_t* runs = nullptr;
    if (!TryReadMaskInfoHeader(maskInfo, width, height, runs)) return 0.0;

    const int total = width * height;
    int idx = 0;
    int value = 0;
    long long area = 0;
    for (size_t i = 0; i < runs->size() && idx < total; ++i) {
        int count = 0;
        if (!TryReadIntLike((*runs)[i], count)) count = 0;
        if (count > 0) {
            const int writeCount = (std::min)(count, total - idx);
            if (value == 1) area += writeCount;
            idx += writeCount;
        }
        value ^= 1;
    }
    return static_cast<double>(area);
}

inline cv::Mat MaskArrayToMat(const Json& maskArray) {
    if (!maskArray.is_array() || maskArray.empty()) return {};
    const size_t height = maskArray.size();
    size_t width = 0;
    for (size_t y = 0; y < height; ++y) {
        if (!maskArray.at(y).is_array()) return {};
        if (y == 0) {
            width = maskArray.at(y).size();
        } else if (maskArray.at(y).size() != width) {
            return {};
        }
    }
    if (width == 0 || height > static_cast<size_t>(INT_MAX) || width > static_cast<size_t>(INT_MAX) ||
        width > static_cast<size_t>(INT_MAX) / height) {
        return {};
    }

    cv::Mat mask(static_cast<int>(height), static_cast<int>(width), CV_8UC1);
    bool hasLow = false, hasHigh = false;
    for (size_t y = 0; y < height; ++y) {
        const Json& row = maskArray.at(y);
        for (size_t x = 0; x < width; ++x) {
            int value = 0;
            try {
                value = row.at(x).get<int>();
            } catch (...) {
                return {};
            }
            if (value < 0) value = 0;
            else if (value > 255) value = 255;
            hasLow |= value == 1;
            hasHigh |= value > 1;
            mask.at<unsigned char>(static_cast<int>(y), static_cast<int>(x)) = static_cast<unsigned char>(value);
        }
    }
    // 变换前统一二值化，避免裁掉高灰度像素后改变前景阈值。
    if (hasLow && hasHigh) cv::threshold(mask, mask, 127, 255, cv::THRESH_BINARY);
    return mask;
}

inline Json MaskArrayToMaskInfo(const Json& maskArray) {
    const auto mask = MaskArrayToMat(maskArray);
    return mask.empty() ? Json() : MatToMaskInfo(mask);
}

} // namespace flow
} // namespace dlcv_infer

