#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <string>
#include <utility>
#include <stdexcept>
#include <vector>

#include <opencv2/imgproc.hpp>

namespace dlcv_infer {
namespace flow {
namespace {

struct StatisticsTransform {
    int originalWidth = 0;
    int originalHeight = 0;
    int width = 0;
    int height = 0;
    cv::Matx33d matrix = cv::Matx33d::eye();
};

int StatisticsInteger(const Json& value, const char* name, bool positive) {
    if (!value.is_number_integer()) throw std::invalid_argument(std::string(name) + " 必须为整数");
    const double number = value.get<double>();
    if (number < (positive ? 1 : 0) || number > std::numeric_limits<int>::max()) {
        throw std::invalid_argument(std::string(name) + " 超出有效范围");
    }
    return static_cast<int>(number);
}

StatisticsTransform StatisticsState(const TransformationState& state) {
    StatisticsTransform out;
    out.originalWidth = state.OriginalWidth;
    out.originalHeight = state.OriginalHeight;
    out.width = out.originalWidth;
    out.height = out.originalHeight;
    if (!state.OutputSize.empty()) {
        if (state.OutputSize.size() != 2) throw std::invalid_argument("transform.output_size 必须包含宽高");
        out.width = state.OutputSize[0];
        out.height = state.OutputSize[1];
    }
    if (out.originalWidth <= 0 || out.originalHeight <= 0 || out.width <= 0 || out.height <= 0) {
        throw std::invalid_argument("transform 图像尺寸必须为正数");
    }
    if (!state.AffineMatrix2x3.empty()) {
        if (state.AffineMatrix2x3.size() != 6) throw std::invalid_argument("transform.affine_2x3 必须包含六个数值");
        for (int i = 0; i < 6; ++i) {
            const double value = state.AffineMatrix2x3[static_cast<size_t>(i)];
            if (!std::isfinite(value)) throw std::invalid_argument("transform.affine_2x3 包含非有限数值");
            out.matrix(i / 3, i % 3) = value;
        }
    }
    const double determinant = out.matrix(0, 0) * out.matrix(1, 1) - out.matrix(0, 1) * out.matrix(1, 0);
    if (!std::isfinite(determinant) || std::abs(determinant) < 1e-12) {
        throw std::invalid_argument("transform.affine_2x3 不可逆");
    }
    return out;
}

StatisticsTransform StatisticsSource(const Json& transform) {
    if (!transform.is_object() || !transform.contains("original_width") || !transform.contains("original_height")) {
        throw std::invalid_argument("结果 transform 缺少原图尺寸");
    }
    TransformationState state;
    state.OriginalWidth = StatisticsInteger(transform.at("original_width"), "transform.original_width", true);
    state.OriginalHeight = StatisticsInteger(transform.at("original_height"), "transform.original_height", true);
    if (transform.contains("output_size")) {
        const auto& size = transform.at("output_size");
        if (!size.is_array() || size.size() != 2) throw std::invalid_argument("transform.output_size 必须包含宽高");
        state.OutputSize = {StatisticsInteger(size[0], "transform.output_size", true),
            StatisticsInteger(size[1], "transform.output_size", true)};
    }
    if (transform.contains("affine_2x3")) {
        const auto& affine = transform.at("affine_2x3");
        if (!affine.is_array() || affine.size() != 6) throw std::invalid_argument("transform.affine_2x3 必须包含六个数值");
        for (const auto& value : affine) {
            if (!value.is_number()) throw std::invalid_argument("transform.affine_2x3 必须为数值数组");
            state.AffineMatrix2x3.push_back(value.get<double>());
        }
    }
    return StatisticsState(state);
}

const ModuleImage& StatisticsImage(const std::vector<ModuleImage>& images, const Json& entry) {
    const bool hasOrigin = entry.contains("origin_index") && !entry.at("origin_index").is_null();
    const bool hasIndex = entry.contains("index") && !entry.at("index").is_null();
    const int origin = hasOrigin ? StatisticsInteger(entry.at("origin_index"), "origin_index", false) : -1;
    const int index = hasIndex ? StatisticsInteger(entry.at("index"), "index", false) : -1;
    std::vector<size_t> candidates, matching;
    if (entry.contains("transform") && !entry.at("transform").is_null()) StatisticsSource(entry.at("transform"));
    for (size_t i = 0; i < images.size(); ++i) {
        if (hasOrigin && images[i].OriginalIndex != origin) continue;
        candidates.push_back(i);
        if (entry.contains("transform") && images[i].TransformState.ToJson() == entry.at("transform")) matching.push_back(i);
    }
    if (hasOrigin) {
        for (size_t i : matching) if (i == static_cast<size_t>(index)) return images[i];
        if (matching.size() == 1) return images[matching.front()];
    }
    for (size_t i : candidates) if (i == static_cast<size_t>(index)) return images[i];
    if (candidates.size() == 1 && (hasOrigin || !hasIndex)) return images[candidates.front()];
    throw std::invalid_argument("无法确定结果所属图像，请提供有效 index、origin_index 与 transform");
}

cv::Mat StatisticsMask(const Json& detection) {
    if (detection.contains("mask_array")) {
        const auto& array = detection.at("mask_array");
        if (!array.is_array() || array.empty() || array.size() > static_cast<size_t>(std::numeric_limits<int>::max()) ||
            !array[0].is_array() || array[0].empty() || array[0].size() > static_cast<size_t>(std::numeric_limits<int>::max())) return {};
        const size_t width = array[0].size();
        for (const auto& row : array) {
            if (!row.is_array() || row.size() != width) return {};
            for (const auto& value : row) {
                if (!value.is_number_integer()) return {};
                const double number = value.get<double>();
                if (number < 0 || number > 255) return {};
            }
        }
        cv::Mat mask(static_cast<int>(array.size()), static_cast<int>(width), CV_8UC1);
        for (int y = 0; y < mask.rows; ++y) {
            auto* row = mask.ptr<unsigned char>(y);
            for (int x = 0; x < mask.cols; ++x) row[x] = array[y][x].get<unsigned char>();
        }
        return mask;
    }
    if (!detection.contains("mask_rle")) return {};
    const auto& rle = detection.at("mask_rle");
    if (!rle.is_object() || !rle.contains("width") || !rle.contains("height") || !rle.contains("runs") ||
        !rle.at("width").is_number_integer() || !rle.at("height").is_number_integer() || !rle.at("runs").is_array()) return {};
    const double width = rle.at("width").get<double>();
    const double height = rle.at("height").get<double>();
    const double total = width * height;
    if (width <= 0 || height <= 0 || total > std::numeric_limits<int>::max()) return {};
    double count = 0;
    for (const auto& run : rle.at("runs")) {
        if (!run.is_number_integer()) return {};
        const double length = run.get<double>();
        if (length < 0 || length > total - count) return {};
        count += length;
    }
    return count == total ? MaskInfoToMat(rle) : cv::Mat();
}

double StatisticsTrig(double value) {
    if (std::abs(value) < 1e-12) return 0;
    if (std::abs(value - 1) < 1e-12) return 1;
    if (std::abs(value + 1) < 1e-12) return -1;
    return value;
}

// 旋转框可能包含上限坐标处的像素，采样范围需包含该坐标。
bool StatisticsBounds(const Json& detection, std::array<double, 4>& bounds, std::array<double, 4>& candidates,
    std::array<double, 5>& rotated, bool& hasRotation) {
    if (!detection.contains("bbox")) return false;
    const auto& bbox = detection.at("bbox");
    if (!bbox.is_array() || (bbox.size() != 4 && bbox.size() != 5)) return false;
    std::array<double, 5> values{};
    for (size_t i = 0; i < bbox.size(); ++i) {
        if (!bbox[i].is_number()) return false;
        values[i] = bbox[i].get<double>();
        if (!std::isfinite(values[i])) return false;
    }
    if (values[2] <= 0 || values[3] <= 0) return false;
    hasRotation = bbox.size() == 5;
    double left = values[0], top = values[1], right = left + values[2], bottom = top + values[3];
    if (hasRotation) {
        rotated = values;
        const double c = std::abs(StatisticsTrig(std::cos(values[4]))), s = std::abs(StatisticsTrig(std::sin(values[4])));
        const double rx = values[2] / 2 * c + values[3] / 2 * s;
        const double ry = values[2] / 2 * s + values[3] / 2 * c;
        left = values[0] - rx; right = values[0] + rx;
        top = values[1] - ry; bottom = values[1] + ry;
    }
    // 候选区保留可能属于旋转半开域的最大坐标，mask 缩放范围仍用原始 floor/ceil。
    candidates = {std::floor(left), std::floor(top), hasRotation ? std::floor(right) + 1 : std::ceil(right),
        hasRotation ? std::floor(bottom) + 1 : std::ceil(bottom)};
    left = std::floor(left); top = std::floor(top); right = std::ceil(right); bottom = std::ceil(bottom);
    if (!std::isfinite(left) || !std::isfinite(top) || !std::isfinite(right) || !std::isfinite(bottom) ||
        right <= left || bottom <= top || !std::isfinite(right - left) || !std::isfinite(bottom - top)) return false;
    bounds = {left, top, right, bottom};
    return true;
}

int StatisticsNearestIndex(double offset, double scale, int size) {
    return std::min(size - 1, static_cast<int>(std::floor(offset * scale)));
}

struct StatisticsGroup {
    uint64_t count = 0;
    double mean = 0;
    double median = 0;
};

using StatisticsResult = std::array<StatisticsGroup, 2>;

StatisticsResult MeasureBytes(const cv::Mat& roi, const cv::Mat& labels, bool direct, bool mean, bool median) {
    StatisticsResult stats{};
    uint64_t fgSum = 0, bgSum = 0, fgCount = 0, bgCount = 0;
    uint64_t bins[2][256]{};
    const size_t channels = roi.channels();
    for (int y = 0; y < roi.rows; ++y) {
        const auto* row = labels.ptr<uint8_t>(y);
        const auto* pixels = roi.ptr<uint8_t>(y);
        for (int x = 0; x < roi.cols; ++x) {
            if (!direct && !row[x]) continue;
            const auto* p = pixels + x * channels;
            if (!median) {
                unsigned sum = 0;
                if (channels == 3) {
                    sum = p[0] + p[1] + p[2];
                } else {
                    for (size_t c = 0; c < channels; ++c) sum += p[c];
                }
                if (row[x] > 127) { fgSum += sum; fgCount += channels; }
                else { bgSum += sum; bgCount += channels; }
                continue;
            }
            auto* hist = bins[row[x] > 127 ? 0 : 1];
            if (channels == 3) {
                ++hist[p[0]];
                ++hist[p[1]];
                ++hist[p[2]];
            } else {
                for (size_t c = 0; c < channels; ++c) ++hist[p[c]];
            }
        }
    }
    for (size_t i = 0; i < stats.size(); ++i) {
        auto& group = stats[i];
        const auto& hist = bins[i];
        uint64_t sum = i == 0 ? fgSum : bgSum;
        group.count = i == 0 ? fgCount : bgCount;
        if (median) {
            for (int v = 0; v < 256; ++v) {
                group.count += hist[v];
                sum += v * hist[v];
            }
        }
        if (!group.count) continue;
        if (mean) group.mean = static_cast<double>(sum) / group.count;
        if (median) {
            uint64_t cumulative = 0;
            int v = 0;
            while (cumulative + hist[v] <= (group.count - 1) / 2) cumulative += hist[v++];
            const int lower = v;
            while (cumulative + hist[v] <= group.count / 2) cumulative += hist[v++];
            group.median = (lower + v) * 0.5;
        }
    }
    return stats;
}

StatisticsResult MeasurePixels(const cv::Mat& roi, const cv::Mat& labels, bool direct, bool mean, bool median) {
    if (roi.depth() == CV_8U) return MeasureBytes(roi, labels, direct, mean, median);

    cv::Mat values;
    roi.convertTo(values, CV_64F);
    const size_t channels = values.channels();
    StatisticsResult stats{};
    double scales[2]{};
    std::array<std::vector<double>, 2> samples;
    // 第一遍检查采样值并求缩放因子，第二遍按原顺序累加，避免有限大数溢出。
    for (int pass = 0; pass < 2; ++pass) {
        if (pass == 1 && median) {
            for (size_t i = 0; i < stats.size(); ++i) samples[i].reserve(stats[i].count);
        }
        for (int y = 0; y < values.rows; ++y) {
            const auto* row = labels.ptr<uint8_t>(y);
            const auto* pixels = values.ptr<double>(y);
            for (int x = 0; x < values.cols; ++x) {
                if (!direct && !row[x]) continue;
                const size_t i = row[x] > 127 ? 0 : 1;
                const auto* p = pixels + x * channels;
                if (pass == 0) {
                    stats[i].count += channels;
                    for (size_t c = 0; c < channels; ++c) {
                        if (!std::isfinite(p[c])) throw std::invalid_argument("统计区域图像包含非有限数值");
                        if (mean) scales[i] = std::max(scales[i], std::abs(p[c]));
                    }
                } else {
                    for (size_t c = 0; c < channels; ++c) {
                        if (scales[i] > 0) stats[i].mean += p[c] / scales[i];
                        if (median) samples[i].push_back(p[c]);
                    }
                }
            }
        }
    }
    for (size_t i = 0; i < stats.size(); ++i) {
        auto& group = stats[i];
        if (!group.count) continue;
        if (mean) group.mean = std::max(-1.0, std::min(1.0, group.mean / group.count)) * scales[i];
        if (median) {
            auto& data = samples[i];
            const auto mid = data.begin() + data.size() / 2;
            std::nth_element(data.begin(), mid, data.end());
            group.median = *mid;
            if (data.size() % 2 == 0) {
                const double lower = *std::max_element(data.begin(), mid);
                const double scale = std::max(std::abs(lower), std::abs(*mid));
                group.median = scale == 0 ? 0 : (lower / scale + *mid / scale) / 2 * scale;
            }
        }
    }
    return stats;
}

// 将结果选区映射回原图，避免缩放或旋转改变统计值。
StatisticsResult ComputeStatistics(const ModuleImage& wrap, const Json& entry,
    const Json& detection, const cv::Mat& mask, bool mean, bool median) {
    const StatisticsTransform current = StatisticsState(wrap.TransformState);
    StatisticsTransform source;
    if (entry.contains("transform") && !entry.at("transform").is_null()) {
        source = StatisticsSource(entry.at("transform"));
    } else {
        source = StatisticsState(TransformationState(current.originalWidth, current.originalHeight));
    }
    if (source.originalWidth != current.originalWidth || source.originalHeight != current.originalHeight) {
        throw std::invalid_argument("结果和图像 transform 的原图尺寸不一致");
    }
    if (wrap.OriginalImage.empty() || wrap.OriginalImage.cols != current.originalWidth || wrap.OriginalImage.rows != current.originalHeight) {
        throw std::invalid_argument("原图尺寸与 transform 不一致");
    }
    const cv::Mat& image = wrap.OriginalImage;
    if (image.dims != 2) throw std::invalid_argument("统计需要二维原图");
    std::array<double, 4> bounds{}, candidates{};
    std::array<double, 5> rotated{};
    bool hasRotation = false;
    if (!StatisticsBounds(detection, bounds, candidates, rotated, hasRotation)) return {};
    const double left = std::max(0.0, candidates[0]), top = std::max(0.0, candidates[1]);
    const double right = std::min(static_cast<double>(source.width), candidates[2]);
    const double bottom = std::min(static_cast<double>(source.height), candidates[3]);
    if (right <= left || bottom <= top) return {};
    const cv::Rect clipped(static_cast<int>(left), static_cast<int>(top), static_cast<int>(right - left), static_cast<int>(bottom - top));
    // affine_2x3 已包含裁剪平移，选区仅逆变换回原图，不采样处理后的图像。
    cv::Matx33d mapping = source.matrix.inv() * cv::Matx33d(1, 0, clipped.x, 0, 1, clipped.y, 0, 0, 1);

    double minX = std::numeric_limits<double>::infinity(), minY = minX, maxX = -minX, maxY = -minX;
    for (double y : {-0.5, clipped.height - 0.5}) {
        for (double x : {-0.5, clipped.width - 0.5}) {
            const cv::Vec3d point = mapping * cv::Vec3d(x, y, 1);
            if (!std::isfinite(point[0]) || !std::isfinite(point[1])) throw std::invalid_argument("统计映射包含非有限坐标");
            minX = std::min(minX, point[0]); maxX = std::max(maxX, point[0]);
            minY = std::min(minY, point[1]); maxY = std::max(maxY, point[1]);
        }
    }
    const double x1 = std::max(0.0, std::floor(minX + 0.5)), y1 = std::max(0.0, std::floor(minY + 0.5));
    const double x2 = std::min(static_cast<double>(image.cols), std::ceil(maxX + 0.5));
    const double y2 = std::min(static_cast<double>(image.rows), std::ceil(maxY + 0.5));
    if (x2 <= x1 || y2 <= y1) return {};
    const cv::Rect target(static_cast<int>(x1), static_cast<int>(y1), static_cast<int>(x2 - x1), static_cast<int>(y2 - y1));
    mapping(0, 2) -= target.x; mapping(1, 2) -= target.y;
    const bool direct = !hasRotation && mapping(0, 0) == 1 && mapping(0, 1) == 0
        && mapping(1, 0) == 0 && mapping(1, 1) == 1
        && mapping(0, 2) == std::floor(mapping(0, 2)) && mapping(1, 2) == std::floor(mapping(1, 2));
    cv::Rect region = clipped;
    const bool fullMask = mask.cols == source.width && mask.rows == source.height;
    if (direct) {
        region.x -= static_cast<int>(mapping(0, 2));
        region.y -= static_cast<int>(mapping(1, 2));
        region.width = target.width;
        region.height = target.height;
        if (fullMask || (bounds[2] - bounds[0] == mask.cols && bounds[3] - bounds[1] == mask.rows)) {
            const int mx = fullMask ? region.x : static_cast<int>(region.x - bounds[0]);
            const int my = fullMask ? region.y : static_cast<int>(region.y - bounds[1]);
            return MeasurePixels(image(target), mask(cv::Rect(mx, my, region.width, region.height)), true, mean, median);
        }
    }

    // 按完整框计算最近邻索引，裁剪只移动采样起点。
    const double scaleX = 1.0 / ((bounds[2] - bounds[0]) / mask.cols);
    const double scaleY = 1.0 / ((bounds[3] - bounds[1]) / mask.rows);
    std::vector<int> columns(region.width);
    for (int x = 0; x < region.width; ++x) {
        columns[x] = fullMask ? region.x + x : StatisticsNearestIndex(region.x + x - bounds[0], scaleX, mask.cols);
    }
    // 0 表示域外，1 表示背景，255 表示前景。最近邻变换一次即可保留三种状态。
    cv::Mat labels(region.size(), CV_8UC1);
    const double c = StatisticsTrig(std::cos(rotated[4])), s = StatisticsTrig(std::sin(rotated[4]));
    for (int y = 0; y < region.height; ++y) {
        const int my = fullMask ? region.y + y : StatisticsNearestIndex(region.y + y - bounds[1], scaleY, mask.rows);
        const auto* maskRow = mask.ptr<uint8_t>(my);
        auto* row = labels.ptr<uint8_t>(y);
        const double dy = region.y + y - rotated[1];
        for (int x = 0; x < region.width; ++x) {
            if (hasRotation) {
                const double dx = region.x + x - rotated[0];
                const double u = dx * c + dy * s, v = -dx * s + dy * c;
                if (u < -rotated[2] / 2 || u >= rotated[2] / 2 || v < -rotated[3] / 2 || v >= rotated[3] / 2) {
                    row[x] = 0;
                    continue;
                }
            }
            row[x] = maskRow[columns[x]] > 127 ? 255 : 1;
        }
    }
    if (direct) return MeasurePixels(image(target), labels, true, mean, median);
    cv::Mat warped;
    cv::warpAffine(labels, warped, cv::Mat(mapping.get_minor<2, 3>(0, 0)), target.size(), cv::INTER_NEAREST);
    return MeasurePixels(image(target), warped, false, mean, median);
}

class ForegroundBackgroundStatisticsModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        if (!Properties.is_object()) throw std::invalid_argument("统计 properties 必须为对象");
        bool mean = true, median = false;
        for (const char* name : {"mean", "median"}) {
            if (!Properties.contains(name)) continue;
            if (!Properties.at(name).is_boolean()) throw std::invalid_argument(std::string(name) + " 必须为 bool");
            (std::string(name) == "mean" ? mean : median) = Properties.at(name).get<bool>();
        }
        if (!resultList.is_null() && !resultList.is_array()) throw std::invalid_argument("统计 results 必须为数组");
        Json results = resultList.is_null() ? Json::array() : resultList;
        for (auto& entry : results) {
            if (!entry.is_object()) throw std::invalid_argument("结果 entry 必须为对象");
            if (entry.value("type", std::string()) != "local") continue;
            if (!entry.contains("sample_results")) entry["sample_results"] = Json::array();
            if (!entry.at("sample_results").is_array()) throw std::invalid_argument("local.sample_results 必须为数组");
            const ModuleImage* selected = nullptr;
            for (auto& detection : entry["sample_results"]) {
                if (!detection.is_object()) throw std::invalid_argument("sample_results 中的目标必须为对象");
                if (detection.contains("extra_info") && !detection.at("extra_info").is_null() &&
                    !detection.at("extra_info").is_object()) {
                    throw std::invalid_argument(std::string("extra_info 必须为对象或 null，实际类型为 ") +
                        detection.at("extra_info").type_name());
                }
                for (const char* name : {"with_mean", "foreground_mean", "background_mean", "with_median", "foreground_median", "background_median"}) {
                    detection.erase(name);
                    if (detection.contains("extra_info") && detection.at("extra_info").is_object()) {
                        detection["extra_info"].erase(name);
                    }
                }
                if (!mean && !median) {
                    if (detection.contains("extra_info") &&
                        (detection.at("extra_info").is_null() || detection.at("extra_info").empty())) {
                        detection.erase("extra_info");
                    }
                    continue;
                }
                if (!detection.contains("extra_info") || detection.at("extra_info").is_null()) {
                    detection["extra_info"] = Json::object();
                }
                Json& extraInfo = detection["extra_info"];
                StatisticsResult stats{};
                if (mean || median) {
                    const cv::Mat mask = StatisticsMask(detection);
                    if (!mask.empty()) {
                        if (!selected) selected = &StatisticsImage(imageList, entry);
                        stats = ComputeStatistics(*selected, entry, detection, mask, mean, median);
                    }
                }
                const bool sampled = stats[0].count || stats[1].count;
                if (mean) extraInfo["with_mean"] = sampled;
                if (median) extraInfo["with_median"] = sampled;
                for (size_t i = 0; i < stats.size(); ++i) {
                    const std::string prefix = i == 0 ? "foreground_" : "background_";
                    if (mean) extraInfo[prefix + "mean"] = stats[i].count ? Json(stats[i].mean) : Json(nullptr);
                    if (median) extraInfo[prefix + "median"] = stats[i].count ? Json(stats[i].median) : Json(nullptr);
                }
            }
        }
        return ModuleIO(imageList, std::move(results));
    }
};

DLCV_FLOW_REGISTER_MODULE("post_process/foreground_background_statistics", ForegroundBackgroundStatisticsModule)

} // namespace
} // namespace flow
} // namespace dlcv_infer
