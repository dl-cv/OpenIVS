#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/FlowModuleHelpers.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <functional>
#include <iomanip>
#include <limits>
#include <sstream>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "opencv2/imgproc.hpp"
#include "flow/utils/FlowPlatformUtils.h"
#include "flow/utils/MaskRleUtils.h"
#include "flow/utils/ResultPolygon.h"
#include <fstream>
#include <iterator>
#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#endif

#include "opencv2/imgcodecs.hpp"

namespace dlcv_infer {
namespace flow {

static std::string MakeSafeFileName(std::string name) {
    if (name.empty()) return "Unknown";
    const std::string bad = "<>:\"/\\|?*";
    for (char& c : name) {
        if (bad.find(c) != std::string::npos) c = '_';
        if (c == ' ') c = '_';
    }
    if (name.empty()) return "Unknown";
    return name;
}

static std::string NormalizeTextSimple(std::string s) {
    // 简化版归一：去空格 + 易混字符替换 + 大写
    std::string out;
    out.reserve(s.size());
    for (char c : s) {
        if (c == ' ' || c == '\t' || c == '\r' || c == '\n') continue;
        if (c == 'l') c = 'I';
        if (c == '1') c = 'I';
        if (c == 'o' || c == 'O') c = '0';
        out.push_back(static_cast<char>(std::toupper(static_cast<unsigned char>(c))));
    }
    return out;
}

struct CharMappingRule {
    std::string from;
    std::string to;
};

static std::string ReplaceAllAscii(std::string text, const std::string& from, const std::string& to) {
    if (from.empty()) return text;
    size_t pos = 0;
    while ((pos = text.find(from, pos)) != std::string::npos) {
        text.replace(pos, from.size(), to);
        pos += to.size();
    }
    return text;
}

static std::string ReplaceAsciiIgnoreCase(const std::string& input, const std::string& from, const std::string& to) {
    if (input.empty() || from.empty() || input.size() < from.size()) return input;
    std::string out;
    out.reserve(input.size());
    const size_t n = input.size();
    const size_t m = from.size();
    size_t i = 0;
    while (i + m <= n) {
        bool match = true;
        for (size_t j = 0; j < m; ++j) {
            const auto ca = static_cast<unsigned char>(input[i + j]);
            const auto cb = static_cast<unsigned char>(from[j]);
            if (std::tolower(ca) != std::tolower(cb)) {
                match = false;
                break;
            }
        }
        if (match) {
            out.append(to);
            i += m;
        } else {
            out.push_back(input[i]);
            ++i;
        }
    }
    if (i < n) out.append(input.substr(i));
    return out;
}

static std::string JsonScalarToString(const Json& token) {
    if (token.is_string()) return token.get<std::string>();
    if (token.is_number_integer()) return std::to_string(token.get<long long>());
    if (token.is_number_float()) {
        std::ostringstream oss;
        oss << token.get<double>();
        return oss.str();
    }
    return std::string();
}

static std::unordered_set<std::string> ParseIgnoreCategories(const Json& props) {
    std::unordered_set<std::string> set;
    if (!props.is_object() || !props.contains("ignore_categories")) return set;
    const Json& raw = props.at("ignore_categories");
    if (raw.is_null()) return set;

    auto addItem = [&](const std::string& val) {
        const std::string norm = ToLowerAsciiCopy(TrimCopy(val));
        if (!norm.empty()) set.insert(norm);
    };

    auto splitAndAdd = [&](std::string s) {
        s = ReplaceAllAscii(std::move(s), "\xef\xbc\x8c", ",");
        std::string cur;
        for (char c : s) {
            if (c == '\r' || c == '\n' || c == ',') {
                addItem(cur);
                cur.clear();
            } else {
                cur.push_back(c);
            }
        }
        addItem(cur);
    };

    try {
        if (raw.is_array()) {
            for (const auto& item : raw) {
                if (item.is_boolean() || item.is_null()) continue;
                const std::string s = JsonScalarToString(item);
                if (!s.empty()) addItem(s);
            }
            return set;
        }
        if (raw.is_string()) {
            const std::string s = raw.get<std::string>();
            const std::string trimmed = TrimCopy(s);
            if (!trimmed.empty() && trimmed.front() == '[' && trimmed.back() == ']') {
                try {
                    Json parsed = Json::parse(trimmed);
                    if (parsed.is_array()) {
                        for (const auto& item : parsed) {
                            if (item.is_boolean() || item.is_null()) continue;
                            const std::string itemStr = JsonScalarToString(item);
                            if (!itemStr.empty()) addItem(itemStr);
                        }
                        return set;
                    }
                } catch (...) {}
            }
            splitAndAdd(s);
            return set;
        }
    } catch (...) {}
    return set;
}

static bool IsIgnoredCategory(const std::string& text, const std::unordered_set<std::string>& ignoreSet) {
    if (ignoreSet.empty()) return false;
    const std::string norm = ToLowerAsciiCopy(TrimCopy(text));
    return !norm.empty() && ignoreSet.find(norm) != ignoreSet.end();
}

static std::vector<CharMappingRule> ParseCharMappings(const Json& props) {
    std::vector<CharMappingRule> rules;
    if (!props.is_object() || !props.contains("char_mappings")) return rules;
    const Json& raw = props.at("char_mappings");
    if (raw.is_null()) return rules;

    auto addRule = [&](const std::string& rawFrom, const std::string& rawTo) {
        const std::string from = TrimCopy(rawFrom);
        if (from.empty()) return;
        rules.push_back(CharMappingRule{from, TrimCopy(rawTo)});
    };

    auto parseLine = [&](const std::string& line) {
        const std::string trimmed = TrimCopy(line);
        if (trimmed.empty()) return;
        const size_t arrowPos = trimmed.find("->");
        if (arrowPos != std::string::npos) {
            addRule(trimmed.substr(0, arrowPos), trimmed.substr(arrowPos + 2));
            return;
        }
        const size_t fatArrowPos = trimmed.find("=>");
        if (fatArrowPos != std::string::npos) {
            addRule(trimmed.substr(0, fatArrowPos), trimmed.substr(fatArrowPos + 2));
            return;
        }
        size_t sep = std::string::npos;
        for (size_t i = 0; i < trimmed.size(); ++i) {
            if (trimmed[i] == ' ' || trimmed[i] == '\t') {
                sep = i;
                break;
            }
        }
        if (sep != std::string::npos) {
            addRule(trimmed.substr(0, sep), trimmed.substr(sep + 1));
        }
    };

    std::function<void(const Json&)> parseJsonValue = [&](const Json& val) {
        if (val.is_array()) {
            for (const auto& item : val) {
                if (item.is_object()) {
                    std::string fromVal;
                    std::string toVal;
                    if (item.contains("from")) fromVal = JsonScalarToString(item.at("from"));
                    if (item.contains("to")) toVal = JsonScalarToString(item.at("to"));
                    addRule(fromVal, toVal);
                } else if (item.is_array() && item.size() >= 2) {
                    addRule(JsonScalarToString(item.at(0)), JsonScalarToString(item.at(1)));
                } else if (item.is_string()) {
                    parseLine(item.get<std::string>());
                }
            }
        } else if (val.is_object()) {
            for (auto it = val.begin(); it != val.end(); ++it) {
                addRule(it.key(), JsonScalarToString(it.value()));
            }
        } else if (val.is_string()) {
            std::istringstream iss(val.get<std::string>());
            std::string line;
            while (std::getline(iss, line)) {
                parseLine(line);
            }
        }
    };

    try {
        if (raw.is_string()) {
            const std::string s = raw.get<std::string>();
            const std::string trimmed = TrimCopy(s);
            if (trimmed.size() >= 2 &&
                ((trimmed.front() == '[' && trimmed.back() == ']') ||
                 (trimmed.front() == '{' && trimmed.back() == '}'))) {
                try {
                    parseJsonValue(Json::parse(trimmed));
                    return rules;
                } catch (...) {}
            }
        }
        parseJsonValue(raw);
    } catch (...) {}
    return rules;
}

static std::string NormalizeTextWithMappings(const std::string& text, const std::vector<CharMappingRule>& rules) {
    std::string s;
    s.reserve(text.size());
    for (char c : text) {
        if (c == ' ' || c == '\t' || c == '\r' || c == '\n') continue;
        s.push_back(c);
    }
    for (const auto& rule : rules) {
        if (rule.from.empty()) continue;
        s = ReplaceAsciiIgnoreCase(s, rule.from, rule.to);
    }
    return NormalizeTextSimple(std::move(s));
}

// -------------------- Templates (简化版) --------------------
class TemplateFromResultsModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();

        std::string productName = ReadString("product_name", "");
        std::string productId = ReadString("product_id", "");
        std::string templateName = ReadString("template_name", productName);

        // context barcode_text 覆盖 product_id
        try {
            if (Context) {
                const std::string barcode = Context->Get<std::string>("barcode_text", "");
                if (!barcode.empty()) productId = barcode;
            }
        } catch (...) {}

        int cameraPos = 0;
        try {
            if (Context) {
                const std::string face = Context->Get<std::string>("face", "");
                if (!face.empty()) {
                    const char c = static_cast<char>(std::toupper(static_cast<unsigned char>(face[0])));
                    if (c == 'A') cameraPos = 0;
                    else if (c == 'B') cameraPos = 1;
                    else if (c == 'C') cameraPos = 2;
                    else if (c == 'D') cameraPos = 3;
                }
            }
        } catch (...) {}

        Json tpl = Json::object();
        tpl["template_name"] = templateName;
        tpl["product_name"] = productName;
        tpl["product_id"] = productId;
        tpl["camera_position"] = cameraPos;

        // OCRResults from local entries
        Json ocrArr = Json::array();
        std::unordered_set<std::string> seen;
        for (const auto& token : results) {
            if (!token.is_object()) continue;
            const Json& entry = token;
            if (entry.value("type", "") != "local") continue;
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
            std::vector<double> inv = {1,0,0, 0,1,0};
            try {
                if (entry.contains("transform") && entry.at("transform").is_object()) {
                    inv = Inverse2x3FromTransform(entry.at("transform"));
                }
            } catch (...) {}

            for (const auto& s : entry.at("sample_results")) {
                if (!s.is_object()) continue;
                const Json& so = s;
                std::string text = so.value("category_name", "");
                if (text.empty()) text = so.value("text", "");
                if (text.empty()) continue;
                const double conf = so.value("score", 0.0);
                if (!so.contains("bbox") || !so.at("bbox").is_array() || so.at("bbox").size() < 4) continue;
                const Json& bb = so.at("bbox");
                bool withAngle = so.value("with_angle", false);
                double ang = so.value("angle", -100.0);
                if ((!withAngle || ang <= -99.0) && bb.size() >= 5) { try { ang = bb.at(4).get<double>(); withAngle = true; } catch (...) {} }

                std::vector<cv::Point2f> corners;
                if (withAngle && ang > -99.0) {
                    const double cx = bb.at(0).get<double>();
                    const double cy = bb.at(1).get<double>();
                    const double w = std::abs(bb.at(2).get<double>());
                    const double h = std::abs(bb.at(3).get<double>());
                    const double hw = w / 2.0, hh = h / 2.0;
                    const double c = std::cos(ang), sn = std::sin(ang);
                    const double dx[4] = { -hw, hw, hw, -hw };
                    const double dy[4] = { -hh, -hh, hh, hh };
                    for (int i = 0; i < 4; i++) {
                        const double x = cx + c * dx[i] - sn * dy[i];
                        const double y = cy + sn * dx[i] + c * dy[i];
                        corners.push_back(Apply2x3(inv, cv::Point2f((float)x,(float)y)));
                    }
                } else {
                    const double x = bb.at(0).get<double>();
                    const double y = bb.at(1).get<double>();
                    const double w = bb.at(2).get<double>();
                    const double h = bb.at(3).get<double>();
                    corners = { Apply2x3(inv, cv::Point2f((float)x,(float)y)),
                                Apply2x3(inv, cv::Point2f((float)(x+w),(float)y)),
                                Apply2x3(inv, cv::Point2f((float)(x+w),(float)(y+h))),
                                Apply2x3(inv, cv::Point2f((float)x,(float)(y+h))) };
                }
                float minx=corners[0].x,miny=corners[0].y,maxx=corners[0].x,maxy=corners[0].y;
                for (const auto& p : corners) { minx=std::min(minx,p.x); miny=std::min(miny,p.y); maxx=std::max(maxx,p.x); maxy=std::max(maxy,p.y); }
                const int ix = (int)std::floor(minx);
                const int iy = (int)std::floor(miny);
                const int iw = std::max(1, (int)std::ceil(maxx - minx));
                const int ih = std::max(1, (int)std::ceil(maxy - miny));
                const std::string key = NormalizeTextSimple(text) + "|" + std::to_string(ix) + "," + std::to_string(iy) + "," + std::to_string(iw) + "," + std::to_string(ih);
                if (!seen.insert(key).second) continue;
                Json item = Json::object();
                item["text"] = text;
                item["confidence"] = conf;
                item["x"] = ix;
                item["y"] = iy;
                item["width"] = iw;
                item["height"] = ih;
                ocrArr.push_back(item);
            }
        }
        tpl["OCRResults"] = ocrArr;

        if (!tpl.contains("template_id") || tpl.at("template_id").is_null()) {
            std::string baseName = templateName.empty() ? (productName.empty() ? "Template" : productName) : templateName;
            tpl["template_id"] = MakeSafeFileName(baseName);
        }

        Json templates = Json::array({ tpl });
        return ModuleIO(images, results, templates);
    }
};
DLCV_FLOW_REGISTER_MODULE("features/template_from_results", TemplateFromResultsModule);

class TemplateSaveModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        (void)resultList;
        if (!MainTemplateList.is_array() || MainTemplateList.empty() || !MainTemplateList.at(0).is_object()) {
            return ModuleIO(imageList, Json::array(), Json::array());
        }
        Json tpl = MainTemplateList.at(0);

        std::string dir;
        try { if (Context) dir = Context->Get<std::string>("templates_dir", ""); } catch (...) {}
        if (dir.empty()) dir = "模版";
        EnsureDirExists(dir);

        std::string fileName = ReadString("file_name", "");
        if (fileName.empty()) {
            try { fileName = tpl.value("template_id", "Template"); } catch (...) { fileName = "Template"; }
        }
        fileName = MakeSafeFileName(fileName);

        const std::string jsonPath = JoinPath(dir, fileName + ".json");
        const std::string pngPath = JoinPath(dir, fileName + ".png");

        // save image
        if (!imageList.empty() && !imageList[0].ImageObject.empty()) {
            try {
                cv::imwrite(pngPath, imageList[0].ImageObject);
                tpl["image_path"] = fileName + ".png";
            } catch (...) {}
        }

        try {
            std::ofstream ofs(jsonPath, std::ios::binary);
            ofs << tpl.dump(2);
        } catch (...) {}

        return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("features/template_save", TemplateSaveModule);

class TemplateLoadModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        const std::vector<ModuleImage>& images = imageList;
        const Json results = resultList.is_array() ? resultList : Json::array();
        const std::string path = ReadString("path", "");
        if (path.empty()) return ModuleIO(images, results, Json::array());
        try {
            std::ifstream ifs(path, std::ios::binary);
            if (!ifs) return ModuleIO(images, results, Json::array());
            std::string s((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
            Json tpl = Json::parse(s);
            Json templates = Json::array({ tpl });
            return ModuleIO(images, results, templates);
        } catch (...) {}
        return ModuleIO(images, results, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("features/template_load", TemplateLoadModule);

class TemplateMatchModule final : public BaseModule {
public:
    using BaseModule::BaseModule;
    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        (void)imageList; (void)resultList;

        if (!MainTemplateList.is_array() || MainTemplateList.empty() || !MainTemplateList.at(0).is_object()) {
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }
        Json toCheck = MainTemplateList.at(0);
        Json golden;
        if (!ExtraInputsIn.empty() && ExtraInputsIn[0].TemplateList.is_array() && !ExtraInputsIn[0].TemplateList.empty()) {
            golden = ExtraInputsIn[0].TemplateList.at(0);
        }
        if (!golden.is_object()) {
            return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
        }

        const double posTolX = ReadDouble("position_tolerance_x", 20.0);
        const double posTolY = ReadDouble("position_tolerance_y", 20.0);
        const double minConf = ReadDouble("min_confidence_threshold", 0.5);
        const bool checkPos = ReadBool("check_position", true);
        const double errTh = std::sqrt(posTolX * posTolX + posTolY * posTolY);
        const auto ignoreSet = ParseIgnoreCategories(Properties);
        const auto charMappings = ParseCharMappings(Properties);

        auto getItems = [&](const Json& tpl) -> std::vector<Json> {
            std::vector<Json> v;
            try {
                if (tpl.contains("OCRResults") && tpl.at("OCRResults").is_array()) {
                    for (const auto& it : tpl.at("OCRResults")) if (it.is_object()) v.push_back(it);
                }
            } catch (...) {}
            return v;
        };

        auto tplItemsAll = getItems(golden);
        std::vector<Json> tplItems;
        tplItems.reserve(tplItemsAll.size());
        for (const auto& it : tplItemsAll) {
            const std::string text = it.value("text", "");
            if (TrimCopy(text).empty() || IsIgnoredCategory(text, ignoreSet)) continue;
            tplItems.push_back(it);
        }

        auto detItemsAll = getItems(toCheck);
        std::vector<Json> validDetItems;
        std::vector<bool> isIgnoredDet;
        std::vector<size_t> activeDetIndices;
        for (const auto& it : detItemsAll) {
            const std::string text = it.value("text", "");
            if (TrimCopy(text).empty()) continue;
            const double conf = it.value("confidence", 0.0);
            const int w = it.value("width", 0);
            const int h = it.value("height", 0);
            if (conf >= minConf && w > 0 && h > 0) {
                const size_t idx = validDetItems.size();
                const bool ignored = IsIgnoredCategory(text, ignoreSet);
                validDetItems.push_back(it);
                isIgnoredDet.push_back(ignored);
                if (!ignored) activeDetIndices.push_back(idx);
            }
        }

        int matched = 0;
        std::vector<bool> matchedDet(validDetItems.size(), false);
        for (const auto& t : tplItems) {
            const std::string tText = NormalizeTextWithMappings(t.value("text", ""), charMappings);
            const double tcx = t.value("x", 0) + t.value("width", 0) / 2.0;
            const double tcy = t.value("y", 0) + t.value("height", 0) / 2.0;
            for (const size_t detIdx : activeDetIndices) {
                if (matchedDet[detIdx]) continue;
                const Json& d = validDetItems[detIdx];
                const std::string dText = NormalizeTextWithMappings(d.value("text", ""), charMappings);
                if (tText != dText) continue;
                if (checkPos) {
                    const double dcx = d.value("x", 0) + d.value("width", 0) / 2.0;
                    const double dcy = d.value("y", 0) + d.value("height", 0) / 2.0;
                    const double dx = tcx - dcx;
                    const double dy = tcy - dcy;
                    const double dist = std::sqrt(dx * dx + dy * dy);
                    if (dist > errTh) continue;
                }
                matchedDet[detIdx] = true;
                matched++;
                break;
            }
        }

        Json ocrResults = Json::array();
        for (size_t i = 0; i < validDetItems.size(); ++i) {
            const Json& d = validDetItems[i];
            const std::string status = isIgnoredDet[i]
                ? "Ignored"
                : (matchedDet[i] ? "Correct" : "OverDetection");
            ocrResults.push_back(Json::object({
                {"text", d.value("text", "")},
                {"x", d.value("x", 0)},
                {"y", d.value("y", 0)},
                {"width", d.value("width", 0)},
                {"height", d.value("height", 0)},
                {"confidence", d.value("confidence", 0.0)},
                {"match_status", status}
            }));
        }

        const int totalTpl = static_cast<int>(tplItems.size());
        const int activeDetCount = static_cast<int>(activeDetIndices.size());
        const int missed = totalTpl - matched;
        const int over = activeDetCount - matched;
        const bool ok = (missed == 0 && over == 0);
        const double score = (totalTpl > 0) ? (static_cast<double>(matched) / static_cast<double>(totalTpl)) : 1.0;

        Json detail = Json::object({
            {"is_match", ok},
            {"score", score},
            {"matched", matched},
            {"missed", missed},
            {"over", over},
            {"total_template", totalTpl},
            {"total_detection", activeDetCount},
            {"ocr_results", std::move(ocrResults)}
        });

        this->ScalarOutputsByName["ok"] = ok;
        this->ScalarOutputsByName["detail"] = detail.dump();
        return ModuleIO(std::vector<ModuleImage>(), Json::array(), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("features/template_match", TemplateMatchModule);
DLCV_FLOW_REGISTER_MODULE("features/printed_template_match", TemplateMatchModule);

} // namespace flow
} // namespace dlcv_infer
