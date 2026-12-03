#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "dpm/DpmEnhancer.h"
#include "BarcodeEnhancer.h"
#include <opencv2/imgproc.hpp>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#define ZXING_CALL __cdecl
#else
#include <dlfcn.h>
#define ZXING_CALL
#endif
#include <algorithm>
#include <array>
#include <cmath>
#include <chrono>
#include <set>
#include <limits>
#include <memory>
#include <stdexcept>

namespace dlcv_infer {
namespace flow {
namespace {

// C ABI declaration copyright: 2023 siiky, 2023 Axel Waggershauser.
// Private x64 C ABI subset of ZXing-C++ v3.1.1 ZXingC.h (Apache-2.0).
// No STL objects cross the DLL boundary. See third_party/zxing-cpp/README.md.
struct BarcodePoint { int x, y; };
struct BarcodePosition { BarcodePoint topLeft, topRight, bottomRight, bottomLeft; };
static_assert(sizeof(BarcodePosition) == 32, "ZXing C ABI position layout");

class BarcodeApi final {
#ifdef _WIN32
    struct LibraryDeleter { void operator()(HINSTANCE__* p) const { if (p) FreeLibrary(p); } };
    std::unique_ptr<HINSTANCE__, LibraryDeleter> library;

    template<class T> T Symbol(const char* name) {
        auto symbol = GetProcAddress(library.get(), name);
        if (!symbol) throw std::runtime_error(std::string("ZXing.dll missing export: ") + name);
        return reinterpret_cast<T>(symbol);
    }
    static HMODULE Load() {
        HMODULE owner = nullptr;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&Load), &owner))
            throw std::runtime_error("Cannot locate barcode module");
        std::wstring path(32768, L'\0');
        const auto length = GetModuleFileNameW(owner, &path[0], static_cast<DWORD>(path.size()));
        if (!length || length >= path.size()) throw std::runtime_error("Cannot locate barcode module path");
        path.resize(length);
        path.resize(path.find_last_of(L"\\/") + 1);
        path += L"ZXing.dll";
        HMODULE handle = LoadLibraryExW(path.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!handle) handle = LoadLibraryExW(L"C:\\dlcv\\bin\\ZXing.dll", nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!handle) throw std::runtime_error("Cannot load ZXing.dll from module directory or C:\\dlcv\\bin, Win32=" + std::to_string(GetLastError()));
        return handle;
    }
#else
    struct LibraryDeleter { void operator()(void* handle) const { if (handle) dlclose(handle); } };
    std::unique_ptr<void, LibraryDeleter> library;

    static void* Load() {
        void* handle = dlopen("libZXing.so.4", RTLD_NOW | RTLD_LOCAL);
        if (!handle) throw std::runtime_error(dlerror());
        return handle;
    }
    template<class T> T Symbol(const char* name) {
        auto symbol = dlsym(library.get(), name);
        if (!symbol) throw std::runtime_error(std::string("libZXing.so.4 missing export: ") + name);
        return reinterpret_cast<T>(symbol);
    }
#endif
public:
#define ZXING_FN(name, result, ...) using name##Fn = result (ZXING_CALL*)(__VA_ARGS__); name##Fn name = Symbol<name##Fn>("ZXing_" #name)
    ZXING_FN(free, void, void*);
    ZXING_FN(LastErrorMsg, char*);
    ZXING_FN(ImageView_new, void*, const uint8_t*, int, int, int, int, int);
    ZXING_FN(ImageView_delete, void, void*);
    ZXING_FN(ReaderOptions_new, void*);
    ZXING_FN(ReaderOptions_delete, void, void*);
    ZXING_FN(ReaderOptions_setTryRotate, void, void*, bool);
    ZXING_FN(ReaderOptions_setTryInvert, void, void*, bool);
    ZXING_FN(ReaderOptions_setTryDownscale, void, void*, bool);
    ZXING_FN(ReaderOptions_setTextMode, void, void*, int);
    ZXING_FN(ReaderOptions_setFormats, void, void*, const int*, int);
    ZXING_FN(BarcodeFormatsFromString, int*, const char*, int*);
    ZXING_FN(BarcodeFormatsList, int*, int, int*);
    ZXING_FN(BarcodeFormatToString, char*, int);
    ZXING_FN(ReadBarcodes, void*, const void*, const void*);
    ZXING_FN(Barcodes_size, int, const void*);
    ZXING_FN(Barcodes_at, const void*, const void*, int);
    ZXING_FN(Barcodes_delete, void, void*);
    ZXING_FN(Barcode_text, char*, const void*);
    ZXING_FN(Barcode_format, int, const void*);
    ZXING_FN(Barcode_position, BarcodePosition, const void*);
#undef ZXING_FN
    BarcodeApi() : library(Load()) {}
    using Owned = std::unique_ptr<void, void (ZXING_CALL*)(void*)>;
    std::string Text(char* value) {
        Owned owned(value, free);
        return value ? std::string(value) : std::string();
    }
    void Check(const void* value) {
        if (!value) throw std::runtime_error("ZXing: " + Text(LastErrorMsg()));
    }
};

#undef ZXING_CALL

std::set<int> ExpandedFormats(BarcodeApi& api, const std::string& names) {
    int count = 0;
    BarcodeApi::Owned parsed(api.BarcodeFormatsFromString(names.c_str(), &count), api.free);
    api.Check(parsed.get());
    std::set<int> expanded;
    for (int i = 0; i < count; ++i) {
        int size = 0;
        BarcodeApi::Owned list(api.BarcodeFormatsList(static_cast<const int*>(parsed.get())[i], &size), api.free);
        api.Check(list.get());
        const auto* values = static_cast<const int*>(list.get());
        expanded.insert(values, values + size);
    }
    return expanded;
}

bool BarcodeOption(const Json& properties, const char* key, bool defaultValue = true) {
    if (!properties.contains(key)) return defaultValue;
    if (!properties.at(key).is_boolean()) throw std::invalid_argument(std::string(key) + " must be a boolean");
    return properties.at(key).get<bool>();
}

bool SameBarcodeRegion(const Json& first, const Json& second) {
    if (first["extra_info"]["barcode_format"] != second["extra_info"]["barcode_format"]) return false;
    const auto& firstLine = first["extra_info"]["polyline"];
    const auto& secondLine = second["extra_info"]["polyline"];
    if (firstLine == secondLine) return true;
    const double area = std::min(first["area"].get<double>(), second["area"].get<double>());
    if (area <= 0) return false;
    std::vector<cv::Point2f> firstPoints, secondPoints, intersection;
    for (size_t k = 0; k < 4; ++k) {
        firstPoints.emplace_back(firstLine[k][0].get<float>(), firstLine[k][1].get<float>());
        secondPoints.emplace_back(secondLine[k][0].get<float>(), secondLine[k][1].get<float>());
    }
    return cv::intersectConvexConvex(firstPoints, secondPoints, intersection) >= area * 0.8;
}

Json ReadBarcodesOnce(BarcodeApi& api, const void* view, void* options, bool downscale) {
    Json detections = Json::array();
    api.ReaderOptions_setTryDownscale(options, downscale);
    BarcodeApi::Owned codes(api.ReadBarcodes(view, options), api.Barcodes_delete);
    api.Check(codes.get());
    for (int j = 0; j < api.Barcodes_size(codes.get()); ++j) {
        const auto* code = api.Barcodes_at(codes.get(), j);
        api.Check(code);
        const auto pos = api.Barcode_position(code);
        const std::array<BarcodePoint, 4> points = {pos.topLeft, pos.topRight, pos.bottomRight, pos.bottomLeft};
        int x = points[0].x, y = points[0].y, xmax = x, ymax = y;
        double area = 0;
        Json line = Json::array();
        for (size_t k = 0; k < 4; ++k) {
            const auto& p = points[k]; const auto& next = points[(k + 1) % 4];
            x = std::min(x, p.x); y = std::min(y, p.y);
            xmax = std::max(xmax, p.x); ymax = std::max(ymax, p.y);
            area += static_cast<double>(p.x) * next.y - static_cast<double>(p.y) * next.x;
            line.push_back(Json::array({p.x, p.y}));
        }
        line.push_back(line[0]);
        detections.push_back(Json{{"category_id", 0}, {"category_name", api.Text(api.Barcode_text(code))}, {"score", 1.0},
            {"bbox", Json::array({x, y, xmax - x, ymax - y})}, {"area", std::abs(area) / 2},
            {"with_bbox", true}, {"with_angle", false}, {"angle", -100}, {"with_mask", false},
            {"extra_info", {{"barcode_format", api.Text(api.BarcodeFormatToString(api.Barcode_format(code)))}, {"polyline", line}}}});
    }
    return detections;
}

Json ReadAtBothScales(BarcodeApi& api, const void* view, void* options) {
    Json detections = ReadBarcodesOnce(api, view, options, false);
    const size_t originalCount = detections.size();
    Json downscaled = ReadBarcodesOnce(api, view, options, true);
    for (auto& candidate : downscaled) {
        // 同区域的缩放误码优先保留原分辨率结果，其他区域的有效码仍须补齐。
        bool overlapsOriginal = false;
        for (size_t k = 0; k < originalCount; ++k) {
            if (SameBarcodeRegion(detections[k], candidate)) { overlapsOriginal = true; break; }
        }
        if (!overlapsOriginal) detections.push_back(std::move(candidate));
    }
    return detections;
}

Json ReadLinear(BarcodeApi& api, void* options, const cv::Mat& gray, bool rotate, const std::set<std::string>& linearNames) {
    const auto start = std::chrono::steady_clock::now();
    std::vector<int> angles = !rotate ? std::vector<int>{0} : gray.rows > gray.cols ? std::vector<int>{90, 270, 0, 180} : std::vector<int>{0, 180, 90, 270};
    const char* modes[] = {
        "central-p35", "central-p50", "upper-p35", "smooth-white2", "upper-white3",
        "full-p35-w2", "full-p50-w3", "lower-p50-w3", "upper-p50-w3"
    };
    for (int angle : angles) {
        cv::Mat source;
        if (angle) cv::rotate(gray, source, angle == 90 ? cv::ROTATE_90_CLOCKWISE : angle == 180 ? cv::ROTATE_180 : cv::ROTATE_90_COUNTERCLOCKWISE);
        else source = gray;
        for (int attempt = 0; attempt < 9; ++attempt) {
            auto projected = barcode::Enhance(source, attempt);
            BarcodeApi::Owned view(api.ImageView_new(projected.data, projected.cols, projected.rows, 0x01000000,
                static_cast<int>(projected.step), 0), api.ImageView_delete);
            api.Check(view.get());
            auto candidates = ReadAtBothScales(api, view.get(), options);
            if (candidates.empty() && attempt >= 5) {
                for (double scale : {0.35, 0.30}) {
                    int nw = std::max(60, static_cast<int>(std::llround(projected.cols * scale)));
                    int nh = std::max(40, static_cast<int>(std::llround(projected.rows * scale)));
                    cv::Mat smallImg;
                    cv::resize(projected, smallImg, cv::Size(nw, nh), 0, 0, cv::INTER_AREA);
                    BarcodeApi::Owned smallView(api.ImageView_new(smallImg.data, smallImg.cols, smallImg.rows, 0x01000000,
                        static_cast<int>(smallImg.step), 0), api.ImageView_delete);
                    api.Check(smallView.get());
                    candidates = ReadBarcodesOnce(api, smallView.get(), options, false);
                    if (!candidates.empty()) break;
                }
            }
            Json found = Json::array();
            std::set<std::pair<std::string, std::string>> seen;
            for (auto& candidate : candidates) {
                auto format = candidate["extra_info"]["barcode_format"].get<std::string>();
                if (!linearNames.count(format) || !seen.emplace(format, candidate["category_name"].get<std::string>()).second) continue;
                // 合成条带不是原图位置，返回输入裁图范围。
                candidate["bbox"] = {0, 0, gray.cols, gray.rows};
                candidate["area"] = static_cast<double>(gray.cols) * gray.rows;
                candidate["extra_info"]["polyline"] = {{0, 0}, {gray.cols-1, 0}, {gray.cols-1, gray.rows-1}, {0, gray.rows-1}, {0, 0}};
                candidate["extra_info"]["barcode_enhance_mode"] = std::string(modes[attempt]) + (angle ? "-r" + std::to_string(angle) : "");
                candidate["extra_info"]["barcode_enhance_ms"] = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now()-start).count();
                found.push_back(std::move(candidate));
            }
            if (!found.empty()) return found;
        }
    }
    return Json::array();
}

class BarcodeReaderModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& images, const Json&) override {
        std::string formats;
        if (Properties.contains("formats")) {
            if (!Properties.at("formats").is_string()) throw std::invalid_argument("formats must be a comma-separated string");
            formats = Properties.at("formats").get<std::string>();
        }
        const bool rotate = BarcodeOption(Properties, "try_rotate"), invert = BarcodeOption(Properties, "try_invert");
        const bool enhance = BarcodeOption(Properties, "enhance", false);
        Json results = Json::array();
        if (images.empty()) return ModuleIO(images, results);
        static BarcodeApi api;
        const auto linear = ExpandedFormats(api, "AllLinear");
        const auto allowed = ExpandedFormats(api, formats.find_first_not_of(" \t\r\n") == std::string::npos ? "All" : formats);
        const bool allowsDpm = allowed.count(*ExpandedFormats(api, "DataMatrix").begin()) != 0;
        bool allowsLinear = false;
        std::set<std::string> linearNames;
        for (int format : linear) {
            linearNames.insert(api.Text(api.BarcodeFormatToString(format)));
            if (allowed.count(format)) allowsLinear = true;
        }
        BarcodeApi::Owned options(api.ReaderOptions_new(), api.ReaderOptions_delete);
        api.Check(options.get());
        api.ReaderOptions_setTryRotate(options.get(), rotate);
        api.ReaderOptions_setTryInvert(options.get(), invert);
        api.ReaderOptions_setTextMode(options.get(), 2); // HRI
        if (formats.find_first_not_of(" \t\r\n") != std::string::npos) {
            int count = 0;
            BarcodeApi::Owned parsed(api.BarcodeFormatsFromString(formats.c_str(), &count), api.free);
            api.Check(parsed.get());
            api.ReaderOptions_setFormats(options.get(), static_cast<const int*>(parsed.get()), count);
        }
        for (size_t i = 0; i < images.size(); ++i) {
            const auto& image = images[i].GetImage();
            if (image.empty()) throw std::invalid_argument("Barcode reader requires a non-empty image");
            const int channels = image.channels();
            if (image.depth() != CV_8U || (channels != 1 && channels != 3 && channels != 4))
                throw std::invalid_argument("Barcode reader requires uint8 gray, RGB or RGBA images");
            if (image.step > static_cast<size_t>(std::numeric_limits<int>::max())) throw std::invalid_argument("Barcode image stride is too large");
            const int format = channels == 1 ? 0x01000000 : channels == 3 ? 0x03000102 : 0x04000102;
            BarcodeApi::Owned view(api.ImageView_new(image.data, image.cols, image.rows, format, static_cast<int>(image.step), 0), api.ImageView_delete);
            api.Check(view.get());
            Json detections = ReadAtBothScales(api, view.get(), options.get());
            cv::Mat gray, enhanced;
            if (detections.empty()) {
                if (channels == 1) {
                    gray = image;
                    cv::equalizeHist(image, enhanced);
                } else {
                    cv::cvtColor(image, gray, channels == 3 ? cv::COLOR_RGB2GRAY : cv::COLOR_RGBA2GRAY);
                    cv::equalizeHist(gray, enhanced);
                }
                BarcodeApi::Owned retryView(api.ImageView_new(enhanced.data, enhanced.cols, enhanced.rows, 0x01000000,
                    static_cast<int>(enhanced.step), 0), api.ImageView_delete);
                api.Check(retryView.get());
                detections = ReadAtBothScales(api, retryView.get(), options.get());
            }
            auto runDpm = [&]() {
                const auto dpmResult = dpm::Enhance(gray, [&](const cv::Mat& source) {
                    BarcodeApi::Owned dpmOptions(api.ReaderOptions_new(), api.ReaderOptions_delete);
                    api.Check(dpmOptions.get());
                    api.ReaderOptions_setTryRotate(dpmOptions.get(), false);
                    api.ReaderOptions_setTryInvert(dpmOptions.get(), false);
                    api.ReaderOptions_setTryDownscale(dpmOptions.get(), false);
                    api.ReaderOptions_setTextMode(dpmOptions.get(), 2);
                    int count = 0;
                    BarcodeApi::Owned parsed(api.BarcodeFormatsFromString("DataMatrix", &count), api.free);
                    api.Check(parsed.get());
                    api.ReaderOptions_setFormats(dpmOptions.get(), static_cast<const int*>(parsed.get()), count);
                    BarcodeApi::Owned dpmView(api.ImageView_new(source.data, source.cols, source.rows, 0x01000000,
                        static_cast<int>(source.step), 0), api.ImageView_delete);
                    api.Check(dpmView.get());
                    BarcodeApi::Owned codes(api.ReadBarcodes(dpmView.get(), dpmOptions.get()), api.Barcodes_delete);
                    api.Check(codes.get());
                    if (!api.Barcodes_size(codes.get())) return std::string();
                    const auto* code = api.Barcodes_at(codes.get(), 0);
                    api.Check(code);
                    return api.Text(api.Barcode_text(code));
                });
                if (!dpmResult.text.empty()) {
                    const double width = gray.cols, height = gray.rows;
                    Json line = {{0.0, 0.0}, {width - 1, 0.0}, {width - 1, height - 1}, {0.0, height - 1}, {0.0, 0.0}};
                    detections.push_back(Json{{"category_id", 0}, {"category_name", dpmResult.text}, {"score", 1.0},
                        {"bbox", {0.0, 0.0, width, height}}, {"area", width * height},
                        {"with_bbox", true}, {"with_angle", false}, {"angle", -100}, {"with_mask", false},
                        {"extra_info", {{"barcode_format", "Data Matrix"}, {"polyline", line},
                            {"dpm_decode_mode", dpmResult.mode}, {"dpm_enhance_ms", dpmResult.enhanceMs},
                            {"dpm_total_ms", dpmResult.totalMs}}}});
                }
            };
            const bool preferDpmFirst = detections.empty() && enhance && allowsDpm && allowsLinear &&
                std::min(gray.cols, gray.rows) >= 64 &&
                gray.cols * 4 >= gray.rows * 3 && gray.cols * 3 <= gray.rows * 4;
            if (preferDpmFirst) runDpm();
            if (detections.empty() && enhance && allowsLinear)
                detections = ReadLinear(api, options.get(), gray, rotate, linearNames);
            if (detections.empty() && enhance && allowsDpm && !preferDpmFirst) runDpm();
            auto entry = images[i].ToMeta();
            entry["type"] = "local"; entry["index"] = i; entry["sample_results"] = std::move(detections);
            results.push_back(std::move(entry));
        }
        return ModuleIO(images, std::move(results));
    }
};
DLCV_FLOW_REGISTER_MODULE("features/barcode_reader", BarcodeReaderModule)
} // namespace
} // namespace flow
} // namespace dlcv_infer
