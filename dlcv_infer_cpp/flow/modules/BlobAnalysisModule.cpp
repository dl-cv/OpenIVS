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
#include <vector>

#include <opencv2/imgproc.hpp>

namespace dlcv_infer {
namespace flow {
namespace {

struct BlobItem { int area, x, y, w, h, id; double cx, cy; };

std::string Trim(const std::string& s) {
    size_t a = 0, b = s.size();
    while (a < b && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
    while (b > a && std::isspace(static_cast<unsigned char>(s[b - 1]))) --b;
    return s.substr(a, b - a);
}

std::string ScalarStr(const Json& v) {
    if (v.is_string()) return v.get<std::string>();
    if (v.is_number_integer()) return std::to_string(v.get<long long>());
    if (v.is_number_unsigned()) return std::to_string(v.get<unsigned long long>());
    if (v.is_number_float()) return std::to_string(v.get<double>());
    return v.dump();
}

std::string EnumProp(const Json& props, const char* key, const std::vector<std::string>& valid, const std::string& def) {
    if (!props.is_object() || !props.contains(key) || props.at(key).is_null()) return def;
    std::string raw = Trim(ScalarStr(props.at(key)));
    for (char& c : raw) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (raw.empty()) return def;
    for (const auto& v : valid) if (raw == v) return raw;
    throw std::invalid_argument(std::string(key) + " 参数无效: " + props.at(key).dump());
}

double NonNegDouble(const Json& props, const char* key, double def) {
    if (!props.is_object() || !props.contains(key) || props.at(key).is_null()) return def;
    const auto& v = props.at(key);
    if (v.is_boolean()) throw std::invalid_argument(std::string(key) + " 不能为布尔值");
    double d = 0.0;
    if (v.is_number()) d = v.get<double>();
    else if (v.is_string()) {
        std::string t = Trim(v.get<std::string>());
        if (t.empty()) return def;
        size_t pos = 0;
        d = std::stod(t, &pos);
        if (pos != t.size()) throw std::invalid_argument(std::string(key) + " 参数无效");
    } else throw std::invalid_argument(std::string(key) + " 参数无效");
    if (!std::isfinite(d) || d < 0.0) throw std::invalid_argument(std::string(key) + " 必须为非负数");
    return d;
}

int NonNegInt(const Json& props, const char* key, int def) {
    double r = std::round(NonNegDouble(props, key, static_cast<double>(def)));
    return r <= 0.0 ? 0 : (r >= std::numeric_limits<int>::max() ? std::numeric_limits<int>::max() : static_cast<int>(r));
}

int ConnectivityProp(const Json& props) {
    if (!props.is_object() || !props.contains("connectivity") || props.at("connectivity").is_null()) return 8;
    const auto& v = props.at("connectivity");
    if (v.is_boolean()) throw std::invalid_argument("connectivity 不能为布尔值");
    double d = NonNegDouble(props, "connectivity", 8.0);
    if (d != 4.0 && d != 8.0) throw std::invalid_argument("connectivity 必须为 4 或 8");
    return static_cast<int>(d);
}

cv::Mat ToGray(const cv::Mat& img) {
    int ch = img.channels();
    cv::Mat u8 = img;
    if (img.depth() == CV_16U) {
        cv::Mat cont = img.isContinuous() ? img : img.clone();
        u8.create(img.rows, img.cols, CV_8UC(ch));
        size_t total = static_cast<size_t>(img.rows) * img.cols * ch;
        const auto* src = cont.ptr<std::uint16_t>();
        auto* dst = u8.ptr<std::uint8_t>();
        for (size_t i = 0; i < total; ++i) dst[i] = static_cast<std::uint8_t>(src[i] >> 8);
    } else if (img.depth() != CV_8U) {
        cv::Mat f;
        img.convertTo(f, CV_32FC(ch));
        cv::max(f, 0.0, f);
        cv::min(f, 255.0, f);
        f.convertTo(u8, CV_8UC(ch));
    }
    if (ch == 1) return u8.clone();
    cv::Mat gray;
    if (ch == 3 || ch == 4) { cv::cvtColor(u8, gray, ch == 3 ? cv::COLOR_RGB2GRAY : cv::COLOR_RGBA2GRAY); return gray; }
    throw std::invalid_argument("不支持的图像通道数: " + std::to_string(ch));
}

cv::Mat Binarize(const cv::Mat& gray, const std::string& polarity, const std::string& mode, int thresh, int blockSize, int offset) {
    int flag = (polarity == "bright") ? cv::THRESH_BINARY : cv::THRESH_BINARY_INV;
    cv::Mat dst;
    if (mode == "manual") { cv::threshold(gray, dst, std::max(0, std::min(255, thresh)), 255.0, flag); return dst; }
    double minV = 0.0, maxV = 0.0;
    if (!gray.empty()) cv::minMaxLoc(gray, &minV, &maxV);
    if (gray.empty() || minV == maxV) return cv::Mat::zeros(gray.size(), CV_8UC1);
    if (mode == "auto") { cv::threshold(gray, dst, 0.0, 255.0, flag | cv::THRESH_OTSU); return dst; }
    cv::Mat f32, mean;
    gray.convertTo(f32, CV_32FC1);
    cv::boxFilter(f32, mean, CV_32F, cv::Size(blockSize, blockSize), cv::Point(-1, -1), true, cv::BORDER_REPLICATE);
    cv::Mat diff = (polarity == "bright") ? (f32 - mean) : (mean - f32);
    cv::compare(diff, cv::Scalar(static_cast<double>(std::max(0, std::min(255, offset)))), dst, cv::CMP_GT);
    return dst;
}

cv::Mat FillHoles(const cv::Mat& bin, int fgConn) {
    int h = bin.rows, w = bin.cols;
    cv::Mat padFg = cv::Mat::zeros(h + 2, w + 2, CV_8UC1), padBg, labels, dst;
    cv::compare(bin, cv::Scalar(0), padFg(cv::Rect(1, 1, w, h)), cv::CMP_GT);
    cv::compare(padFg, cv::Scalar(0), padBg, cv::CMP_EQ);
    cv::connectedComponents(padBg, labels, fgConn == 8 ? 4 : 8, CV_32S);
    cv::compare(labels(cv::Rect(1, 1, w, h)), cv::Scalar(labels.at<int>(0, 0)), dst, cv::CMP_NE);
    return dst;
}

Json MakeEntry(int idx, int origIdx, const ModuleImage& wrap, const Json& samples) {
    Json e = { {"type", "local"}, {"index", idx}, {"origin_index", origIdx}, {"sample_results", samples}, {"transform", wrap.TransformState.ToJson()} };
    if (!wrap.UniqueId.empty()) e["unique_id"] = wrap.UniqueId;
    if (wrap.SlidingMeta.Valid) e["sliding_meta"] = wrap.SlidingMeta.ToJson();
    return e;
}

} // namespace

class BlobAnalysisModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& images, const Json& /*resultList*/) override {
        ExtraOutputs.clear();
        ScalarOutputsByName.clear();
        if (images.empty()) {
            ExtraOutputs.emplace_back(std::vector<ModuleImage>(), Json::array(), Json::array());
            ScalarOutputsByName["count"] = 0;
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }

        const std::string polarity = EnumProp(Properties, "polarity", { "bright", "dark" }, "bright");
        const std::string mode = EnumProp(Properties, "threshold_mode", { "auto", "manual", "adaptive" }, "auto");
        const int thresh = NonNegInt(Properties, "threshold", 128);
        int blockSize = std::max(3, std::min(501, NonNegInt(Properties, "adaptive_block_size", 101)));
        if (blockSize % 2 == 0) blockSize = std::min(501, blockSize + 1);
        const int offset = NonNegInt(Properties, "adaptive_offset", 15);
        const double minArea = NonNegDouble(Properties, "min_area", 10.0), maxArea = NonNegDouble(Properties, "max_area", 100000000.0);
        const std::string holeMode = EnumProp(Properties, "hole_mode", { "fill", "retain" }, "fill");
        const std::string morphMode = EnumProp(Properties, "morph_mode", { "none", "open", "close" }, "none");
        int kernel = NonNegInt(Properties, "morph_kernel_size", 3);
        kernel = kernel <= 1 ? 1 : (kernel % 2 == 1 ? kernel : kernel + 1);
        const int maxResults = NonNegInt(Properties, "max_results", 0);
        const int conn = ConnectivityProp(Properties);
        std::string cat = (Properties.is_object() && Properties.contains("category_name") && !Properties.at("category_name").is_null())
            ? Trim(ScalarStr(Properties.at("category_name"))) : std::string();
        if (cat.empty()) cat = std::string(u8"斑点");

        Json outResults = Json::array();
        std::vector<ModuleImage> binaryImages;
        binaryImages.reserve(images.size());
        int totalCount = 0;

        for (size_t idx = 0; idx < images.size(); ++idx) {
            const ModuleImage& wrap = images[idx];
            if (wrap.ImageObject.empty() || wrap.ImageObject.rows <= 0 || wrap.ImageObject.cols <= 0) {
                cv::Mat empty = cv::Mat::zeros(1, 1, CV_8UC3);
                binaryImages.emplace_back(empty, empty, TransformationState(1, 1), wrap.OriginalIndex);
                outResults.push_back(MakeEntry(static_cast<int>(idx), wrap.OriginalIndex, wrap, Json::array()));
                continue;
            }

            cv::Mat binary = Binarize(ToGray(wrap.ImageObject), polarity, mode, thresh, blockSize, offset);
            if (morphMode != "none" && kernel > 1) {
                cv::morphologyEx(binary, binary, morphMode == "open" ? cv::MORPH_OPEN : cv::MORPH_CLOSE,
                    cv::getStructuringElement(cv::MORPH_RECT, cv::Size(kernel, kernel)));
            }
            if (holeMode == "fill") binary = FillHoles(binary, conn);
            else cv::compare(binary, cv::Scalar(0), binary, cv::CMP_GT);

            cv::Mat binRgb, labels, stats, centroids;
            cv::cvtColor(binary, binRgb, cv::COLOR_GRAY2RGB);
            binaryImages.emplace_back(binRgb, binRgb, TransformationState(binary.cols, binary.rows), wrap.OriginalIndex);

            int n = cv::connectedComponentsWithStats(binary, labels, stats, centroids, conn, CV_32S);
            std::vector<BlobItem> cands;
            for (int id = 1; id < n; ++id) {
                int area = stats.at<int>(id, cv::CC_STAT_AREA);
                int w = stats.at<int>(id, cv::CC_STAT_WIDTH), h = stats.at<int>(id, cv::CC_STAT_HEIGHT);
                if (area <= 0 || w <= 0 || h <= 0 || area < minArea || area > maxArea) continue;
                cands.push_back({ area, stats.at<int>(id, cv::CC_STAT_LEFT), stats.at<int>(id, cv::CC_STAT_TOP), w, h, id, centroids.at<double>(id, 0), centroids.at<double>(id, 1) });
            }
            std::sort(cands.begin(), cands.end(), [](const BlobItem& a, const BlobItem& b) {
                return a.area != b.area ? a.area > b.area : (a.y != b.y ? a.y < b.y : a.x < b.x);
            });
            if (maxResults > 0 && cands.size() > static_cast<size_t>(maxResults)) cands.resize(static_cast<size_t>(maxResults));

            Json samples = Json::array();
            for (const auto& b : cands) {
                cv::Mat mask;
                cv::compare(labels(cv::Rect(b.x, b.y, b.w, b.h)), cv::Scalar(b.id), mask, cv::CMP_EQ);
                samples.push_back({
                    {"category_id", 0}, {"category_name", cat}, {"score", 1.0}, {"with_score", false},
                    {"bbox", Json::array({ b.x, b.y, b.w, b.h })}, {"area", b.area},
                    {"centroid", Json::array({ b.cx, b.cy })}, {"mask_rle", MatToMaskInfo(mask)},
                    {"extra_info", {{"with_score", false}}}
                });
            }
            totalCount += static_cast<int>(samples.size());
            outResults.push_back(MakeEntry(static_cast<int>(idx), wrap.OriginalIndex, wrap, samples));
        }

        ExtraOutputs.emplace_back(std::move(binaryImages), Json::array(), Json::array());
        ScalarOutputsByName["count"] = totalCount;
        return ModuleIO(images, std::move(outResults), Json::array());
    }
};

DLCV_FLOW_REGISTER_MODULE("pre_process/blob_analysis", BlobAnalysisModule)

} // namespace flow
} // namespace dlcv_infer
