#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/utils/MaskRleUtils.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <limits>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

#include <opencv2/imgproc.hpp>

namespace dlcv_infer {
namespace flow {
namespace {

struct CandidateBlob {
    int Area = 0;
    int X1 = 0;
    int Y1 = 0;
    int Width = 0;
    int Height = 0;
    int LabelId = 0;
    double Cx = 0.0;
    double Cy = 0.0;
};

std::string TrimString(const std::string& s) {
    size_t start = 0;
    while (start < s.size() && std::isspace(static_cast<unsigned char>(s[start]))) {
        ++start;
    }
    size_t end = s.size();
    while (end > start && std::isspace(static_cast<unsigned char>(s[end - 1]))) {
        --end;
    }
    return s.substr(start, end - start);
}

std::string ToLowerAscii(std::string s) {
    for (char& ch : s) {
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    }
    return s;
}

const Json* FindProperty(const Json& props, const char* key) {
    if (!props.is_object() || !props.contains(key)) {
        return nullptr;
    }
    return &props.at(key);
}

std::string JsonScalarToString(const Json& v) {
    if (v.is_string()) return v.get<std::string>();
    if (v.is_number_integer()) return std::to_string(v.get<long long>());
    if (v.is_number_unsigned()) return std::to_string(v.get<unsigned long long>());
    if (v.is_number_float()) return std::to_string(v.get<double>());
    if (v.is_boolean()) return v.get<bool>() ? "true" : "false";
    return v.dump();
}

std::string NormalizeEnum(
    const Json& props,
    const char* key,
    const std::vector<std::string>& validValues,
    const std::string& defaultValue) {
    const Json* ptr = FindProperty(props, key);
    if (ptr == nullptr || ptr->is_null()) {
        return defaultValue;
    }
    std::string raw = ToLowerAscii(TrimString(JsonScalarToString(*ptr)));
    if (raw.empty()) {
        return defaultValue;
    }
    for (const auto& valid : validValues) {
        if (raw == valid) {
            return raw;
        }
    }
    throw std::invalid_argument(std::string(key) + " 参数无效: " + ptr->dump());
}

double ParseNonNegativeDouble(const Json& props, const char* key, double defaultValue) {
    const Json* ptr = FindProperty(props, key);
    if (ptr == nullptr || ptr->is_null()) {
        return defaultValue;
    }
    if (ptr->is_boolean()) {
        throw std::invalid_argument(std::string(key) + " 参数不能为布尔值");
    }

    double parsed = 0.0;
    if (ptr->is_number()) {
        parsed = ptr->get<double>();
    } else if (ptr->is_string()) {
        const std::string trimmed = TrimString(ptr->get<std::string>());
        if (trimmed.empty()) {
            return defaultValue;
        }
        try {
            size_t pos = 0;
            parsed = std::stod(trimmed, &pos);
            if (pos != trimmed.size()) {
                throw std::invalid_argument(std::string(key) + " 参数无效: " + ptr->dump());
            }
        } catch (...) {
            throw std::invalid_argument(std::string(key) + " 参数无效: " + ptr->dump());
        }
    } else {
        throw std::invalid_argument(std::string(key) + " 参数无效: " + ptr->dump());
    }

    if (!std::isfinite(parsed) || parsed < 0.0) {
        throw std::invalid_argument(std::string(key) + " 必须为非负数: " + ptr->dump());
    }
    return parsed;
}

int ParseNonNegativeInt(const Json& props, const char* key, int defaultValue) {
    const double parsed = ParseNonNegativeDouble(props, key, static_cast<double>(defaultValue));
    const double rounded = std::round(parsed);
    if (rounded <= 0.0) return 0;
    if (rounded >= static_cast<double>(std::numeric_limits<int>::max())) {
        return std::numeric_limits<int>::max();
    }
    return static_cast<int>(rounded);
}

int NormalizeConnectivity(const Json& props, const char* key, int defaultValue) {
    const Json* ptr = FindProperty(props, key);
    if (ptr == nullptr || ptr->is_null()) {
        return defaultValue;
    }
    if (ptr->is_boolean()) {
        throw std::invalid_argument("connectivity 参数不能为布尔值");
    }
    int conn = 0;
    if (ptr->is_number_integer()) {
        conn = ptr->get<int>();
    } else if (ptr->is_number()) {
        const double d = ptr->get<double>();
        if (!std::isfinite(d) || d != std::trunc(d)) {
            throw std::invalid_argument(std::string("connectivity 必须为 4 或 8，实际为 ") + ptr->dump());
        }
        conn = static_cast<int>(d);
    } else if (ptr->is_string()) {
        const std::string trimmed = TrimString(ptr->get<std::string>());
        if (trimmed.empty()) {
            return defaultValue;
        }
        try {
            size_t pos = 0;
            const double d = std::stod(trimmed, &pos);
            if (pos != trimmed.size() || !std::isfinite(d) || d != std::trunc(d)) {
                throw std::invalid_argument(std::string("connectivity 必须为 4 或 8，实际为 ") + ptr->dump());
            }
            conn = static_cast<int>(d);
        } catch (...) {
            throw std::invalid_argument(std::string("connectivity 必须为 4 或 8，实际为 ") + ptr->dump());
        }
    } else {
        throw std::invalid_argument(std::string("connectivity 必须为 4 或 8，实际为 ") + ptr->dump());
    }

    if (conn != 4 && conn != 8) {
        throw std::invalid_argument(std::string("connectivity 必须为 4 或 8，实际为 ") + ptr->dump());
    }
    return conn;
}

int NormalizeKernelSize(const Json& props) {
    const int raw = ParseNonNegativeInt(props, "morph_kernel_size", 3);
    if (raw <= 1) return 1;
    return (raw % 2 == 1) ? raw : (raw + 1);
}

int NormalizeAdaptiveBlockSize(const Json& props) {
    const int raw = ParseNonNegativeInt(props, "adaptive_block_size", 101);
    const int clamped = std::max(3, std::min(501, raw));
    if (clamped % 2 == 1) return clamped;
    return std::min(501, clamped + 1);
}

std::string ReadCategoryName(const Json& props) {
    const Json* ptr = FindProperty(props, "category_name");
    if (ptr == nullptr || ptr->is_null()) {
        return std::string(u8"斑点");
    }
    const std::string text = TrimString(JsonScalarToString(*ptr));
    return text.empty() ? std::string(u8"斑点") : text;
}

cv::Mat ConvertToGrayscale(const cv::Mat& image) {
    const int channels = image.channels();
    cv::Mat u8;
    if (image.depth() == CV_8U) {
        u8 = image;
    } else if (image.depth() == CV_16U) {
        cv::Mat cont = image.isContinuous() ? image : image.clone();
        u8.create(image.rows, image.cols, CV_8UC(channels));
        const size_t total = static_cast<size_t>(image.rows) * static_cast<size_t>(image.cols) * static_cast<size_t>(channels);
        const auto* srcPtr = cont.ptr<std::uint16_t>();
        auto* dstPtr = u8.ptr<std::uint8_t>();
        for (size_t i = 0; i < total; ++i) {
            dstPtr[i] = static_cast<std::uint8_t>(srcPtr[i] >> 8);
        }
    } else {
        cv::Mat f32;
        image.convertTo(f32, CV_32FC(channels));
        cv::max(f32, 0.0, f32);
        cv::min(f32, 255.0, f32);
        f32.convertTo(u8, CV_8UC(channels));
    }

    if (channels == 1) {
        return u8.clone();
    }
    cv::Mat gray;
    if (channels == 3) {
        // Flow 内部三通道约定为 RGB
        cv::cvtColor(u8, gray, cv::COLOR_RGB2GRAY);
        return gray;
    }
    if (channels == 4) {
        cv::cvtColor(u8, gray, cv::COLOR_RGBA2GRAY);
        return gray;
    }
    throw std::invalid_argument("不支持的图像通道数: " + std::to_string(channels));
}

cv::Mat BinarizeGrayscale(
    const cv::Mat& gray,
    const std::string& polarity,
    const std::string& thresholdMode,
    int thresholdValue,
    int adaptiveBlockSize,
    int adaptiveOffset) {
    const int threshFlag = (polarity == "bright") ? cv::THRESH_BINARY : cv::THRESH_BINARY_INV;

    if (thresholdMode == "auto") {
        if (gray.empty()) return cv::Mat::zeros(gray.size(), CV_8UC1);
        double minVal = 0.0;
        double maxVal = 0.0;
        cv::minMaxLoc(gray, &minVal, &maxVal);
        if (minVal == maxVal) {
            return cv::Mat::zeros(gray.size(), CV_8UC1);
        }
        cv::Mat binary;
        cv::threshold(gray, binary, 0.0, 255.0, threshFlag | cv::THRESH_OTSU);
        return binary;
    }

    if (thresholdMode == "adaptive") {
        if (gray.empty()) return cv::Mat::zeros(gray.size(), CV_8UC1);
        double minVal = 0.0;
        double maxVal = 0.0;
        cv::minMaxLoc(gray, &minVal, &maxVal);
        if (minVal == maxVal) {
            return cv::Mat::zeros(gray.size(), CV_8UC1);
        }

        const int blockSize = std::max(3, std::min(501, (adaptiveBlockSize % 2 == 1) ? adaptiveBlockSize : adaptiveBlockSize + 1));
        const double offset = static_cast<double>(std::max(0, std::min(255, adaptiveOffset)));

        cv::Mat grayF32;
        gray.convertTo(grayF32, CV_32FC1);
        cv::Mat localMean;
        cv::boxFilter(
            grayF32,
            localMean,
            CV_32F,
            cv::Size(blockSize, blockSize),
            cv::Point(-1, -1),
            true,
            cv::BORDER_REPLICATE);

        cv::Mat diff = (polarity == "bright") ? (grayF32 - localMean) : (localMean - grayF32);
        cv::Mat binary;
        cv::compare(diff, cv::Scalar(offset), binary, cv::CMP_GT);
        return binary;
    }

    const int clampedThresh = std::max(0, std::min(255, thresholdValue));
    cv::Mat binary;
    cv::threshold(gray, binary, static_cast<double>(clampedThresh), 255.0, threshFlag);
    return binary;
}

cv::Mat ApplyMorphology(const cv::Mat& binary, const std::string& morphMode, int kernelSize) {
    if (morphMode == "none" || kernelSize <= 1) {
        return binary.clone();
    }
    cv::Mat kernel = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(kernelSize, kernelSize));
    cv::Mat dst;
    const int op = (morphMode == "open") ? cv::MORPH_OPEN : cv::MORPH_CLOSE;
    cv::morphologyEx(binary, dst, op, kernel);
    return dst;
}

cv::Mat FillEnclosedHoles(const cv::Mat& binary, int fgConnectivity) {
    const int h = binary.rows;
    const int w = binary.cols;
    const int bgConnectivity = (fgConnectivity == 8) ? 4 : 8;

    cv::Mat paddedFg = cv::Mat::zeros(h + 2, w + 2, CV_8UC1);
    cv::Mat fgCenter = paddedFg(cv::Rect(1, 1, w, h));
    cv::compare(binary, cv::Scalar(0), fgCenter, cv::CMP_GT);

    cv::Mat paddedBg;
    cv::compare(paddedFg, cv::Scalar(0), paddedBg, cv::CMP_EQ);

    cv::Mat bgLabels;
    cv::connectedComponents(paddedBg, bgLabels, bgConnectivity, CV_32S);
    const int outsideLabel = bgLabels.at<int>(0, 0);

    cv::Mat bgCenterLabels = bgLabels(cv::Rect(1, 1, w, h));
    cv::Mat filled;
    cv::compare(bgCenterLabels, cv::Scalar(outsideLabel), filled, cv::CMP_NE);
    return filled;
}

Json BuildLocalEntry(
    int index,
    int originIndex,
    const ModuleImage& wrap,
    const Json& sampleResults) {
    Json entry = Json::object();
    entry["type"] = "local";
    entry["index"] = index;
    entry["origin_index"] = originIndex;
    entry["sample_results"] = sampleResults;
    entry["transform"] = wrap.TransformState.ToJson();
    if (!wrap.UniqueId.empty()) {
        entry["unique_id"] = wrap.UniqueId;
    }
    if (wrap.SlidingMeta.Valid) {
        entry["sliding_meta"] = wrap.SlidingMeta.ToJson();
    }
    return entry;
}

} // namespace

class BlobAnalysisModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& /*resultList*/) override {
        ExtraOutputs.clear();
        ScalarOutputsByName.clear();

        if (imageList.empty()) {
            ExtraOutputs.emplace_back(std::vector<ModuleImage>(), Json::array(), Json::array());
            ScalarOutputsByName["count"] = 0;
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }

        const std::string polarity = NormalizeEnum(Properties, "polarity", { "bright", "dark" }, "bright");
        const std::string thresholdMode = NormalizeEnum(Properties, "threshold_mode", { "auto", "manual", "adaptive" }, "auto");
        const int thresholdValue = ParseNonNegativeInt(Properties, "threshold", 128);
        const int adaptiveBlockSize = NormalizeAdaptiveBlockSize(Properties);
        const int adaptiveOffset = ParseNonNegativeInt(Properties, "adaptive_offset", 15);
        const double minArea = ParseNonNegativeDouble(Properties, "min_area", 10.0);
        const double maxArea = ParseNonNegativeDouble(Properties, "max_area", 100000000.0);
        const std::string holeMode = NormalizeEnum(Properties, "hole_mode", { "fill", "retain" }, "fill");
        const std::string morphMode = NormalizeEnum(Properties, "morph_mode", { "none", "open", "close" }, "none");
        const int kernelSize = NormalizeKernelSize(Properties);
        const int maxResults = ParseNonNegativeInt(Properties, "max_results", 0);
        const int connectivity = NormalizeConnectivity(Properties, "connectivity", 8);
        const std::string categoryName = ReadCategoryName(Properties);

        Json outResults = Json::array();
        std::vector<ModuleImage> binaryImages;
        binaryImages.reserve(imageList.size());
        int totalCount = 0;

        for (size_t idx = 0; idx < imageList.size(); ++idx) {
            const ModuleImage& wrap = imageList[idx];
            const int origIdx = wrap.OriginalIndex;
            const cv::Mat& img = wrap.ImageObject;

            if (img.empty() || img.rows <= 0 || img.cols <= 0) {
                cv::Mat emptyBin = cv::Mat::zeros(1, 1, CV_8UC3);
                binaryImages.emplace_back(emptyBin, emptyBin, TransformationState(1, 1), origIdx);
                outResults.push_back(BuildLocalEntry(static_cast<int>(idx), origIdx, wrap, Json::array()));
                continue;
            }

            const cv::Mat gray = ConvertToGrayscale(img);
            const cv::Mat binarized = BinarizeGrayscale(
                gray,
                polarity,
                thresholdMode,
                thresholdValue,
                adaptiveBlockSize,
                adaptiveOffset);
            const cv::Mat morphed = ApplyMorphology(binarized, morphMode, kernelSize);
            cv::Mat binary;
            if (holeMode == "fill") {
                binary = FillEnclosedHoles(morphed, connectivity);
            } else {
                cv::compare(morphed, cv::Scalar(0), binary, cv::CMP_GT);
            }

            cv::Mat binRgb;
            cv::cvtColor(binary, binRgb, cv::COLOR_GRAY2RGB);
            binaryImages.emplace_back(binRgb, binRgb, TransformationState(binary.cols, binary.rows), origIdx);

            cv::Mat labels;
            cv::Mat stats;
            cv::Mat centroids;
            const int numLabels = cv::connectedComponentsWithStats(
                binary,
                labels,
                stats,
                centroids,
                connectivity,
                CV_32S);

            std::vector<CandidateBlob> candidates;
            if (numLabels > 1) {
                candidates.reserve(static_cast<size_t>(numLabels - 1));
            }
            for (int labelId = 1; labelId < numLabels; ++labelId) {
                const int area = stats.at<int>(labelId, cv::CC_STAT_AREA);
                if (area <= 0 || static_cast<double>(area) < minArea || static_cast<double>(area) > maxArea) {
                    continue;
                }
                const int x1 = stats.at<int>(labelId, cv::CC_STAT_LEFT);
                const int y1 = stats.at<int>(labelId, cv::CC_STAT_TOP);
                const int w = stats.at<int>(labelId, cv::CC_STAT_WIDTH);
                const int h = stats.at<int>(labelId, cv::CC_STAT_HEIGHT);
                if (w <= 0 || h <= 0) {
                    continue;
                }
                CandidateBlob blob;
                blob.Area = area;
                blob.X1 = x1;
                blob.Y1 = y1;
                blob.Width = w;
                blob.Height = h;
                blob.LabelId = labelId;
                blob.Cx = centroids.at<double>(labelId, 0);
                blob.Cy = centroids.at<double>(labelId, 1);
                candidates.push_back(blob);
            }

            // 按面积从大到小排序，同等面积按位置从上到下、从左到右保持确定性
            std::sort(candidates.begin(), candidates.end(), [](const CandidateBlob& a, const CandidateBlob& b) {
                if (a.Area != b.Area) return a.Area > b.Area;
                if (a.Y1 != b.Y1) return a.Y1 < b.Y1;
                return a.X1 < b.X1;
            });

            if (maxResults > 0 && candidates.size() > static_cast<size_t>(maxResults)) {
                candidates.resize(static_cast<size_t>(maxResults));
            }

            Json sampleResults = Json::array();
            for (const auto& blob : candidates) {
                const cv::Mat labelRoi = labels(cv::Rect(blob.X1, blob.Y1, blob.Width, blob.Height));
                cv::Mat localMask;
                cv::compare(labelRoi, cv::Scalar(blob.LabelId), localMask, cv::CMP_EQ);

                Json det = Json::object();
                det["category_id"] = 0;
                det["category_name"] = categoryName;
                det["score"] = 1.0;
                det["with_score"] = false;
                det["bbox"] = Json::array({ blob.X1, blob.Y1, blob.Width, blob.Height });
                det["area"] = blob.Area;
                det["centroid"] = Json::array({ blob.Cx, blob.Cy });
                det["mask_rle"] = MatToMaskInfo(localMask);
                sampleResults.push_back(std::move(det));
            }

            totalCount += static_cast<int>(sampleResults.size());
            outResults.push_back(BuildLocalEntry(static_cast<int>(idx), origIdx, wrap, sampleResults));
        }

        ExtraOutputs.emplace_back(std::move(binaryImages), Json::array(), Json::array());
        ScalarOutputsByName["count"] = totalCount;
        return ModuleIO(imageList, std::move(outResults), Json::array());
    }
};

DLCV_FLOW_REGISTER_MODULE("pre_process/blob_analysis", BlobAnalysisModule)

} // namespace flow
} // namespace dlcv_infer
