#include "flow/BaseModule.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/FlowModuleHelpers.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <iomanip>
#include <limits>
#include <map>
#include <tuple>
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
        c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
        if (c == 'L' || c == '1') c = 'I';
        if (c == 'O') c = '0';
        if (c == 'S') c = '5';
        if (c == 'Z') c = '2';
        if (c == 'G') c = '6';
        if (c == 'B') c = '8';
        out.push_back(c);
    }
    return out;
}

static std::string ReplaceAsciiIgnoreCase(const std::string& input, const std::string& from, const std::string& to) {
    if (input.empty() || from.empty() || input.size() < from.size()) return input;
    std::string out;
    out.reserve(input.size());
    size_t i = 0;
    while (i + from.size() <= input.size()) {
        bool match = true;
        for (size_t j = 0; j < from.size(); ++j) {
            if (std::tolower(static_cast<unsigned char>(input[i + j])) != std::tolower(static_cast<unsigned char>(from[j]))) { match = false; break; }
        }
        if (match) { out.append(to); i += from.size(); }
        else out.push_back(input[i++]);
    }
    if (i < input.size()) out.append(input.substr(i));
    return out;
}

static std::string ScalarStr(const Json& t) {
    if (t.is_string()) return t.get<std::string>();
    if (t.is_number_integer()) return std::to_string(t.get<long long>());
    if (t.is_number_float()) { std::ostringstream oss; oss << t.get<double>(); return oss.str(); }
    return {};
}

static std::unordered_set<std::string> ParseIgnoreCategories(const Json& props) {
    std::unordered_set<std::string> set;
    if (!props.is_object() || !props.contains("ignore_categories")) return set;
    Json raw = props.at("ignore_categories");
    try {
        if (raw.is_string()) {
            const std::string s = TrimCopy(raw.get<std::string>());
            if (!s.empty() && s.front() == '[') raw = Json::parse(s);
            else {
                std::istringstream iss(s);
                for (std::string tok; std::getline(iss, tok, ','); ) {
                    std::istringstream ls(tok);
                    for (std::string line; std::getline(ls, line); ) {
                        const std::string k = ToLowerAsciiCopy(TrimCopy(line));
                        if (!k.empty()) set.insert(k);
                    }
                }
                return set;
            }
        }
        if (raw.is_array()) {
            for (const auto& item : raw) {
                if (item.is_boolean() || item.is_null()) continue;
                const std::string k = ToLowerAsciiCopy(TrimCopy(ScalarStr(item)));
                if (!k.empty()) set.insert(k);
            }
        }
    } catch (...) {}
    return set;
}

static bool IsIgnoredCategory(const std::string& text, const std::unordered_set<std::string>& ignoreSet) {
    if (ignoreSet.empty()) return false;
    const std::string norm = ToLowerAsciiCopy(TrimCopy(text));
    return !norm.empty() && ignoreSet.find(norm) != ignoreSet.end();
}

static std::vector<std::pair<std::string, std::string>> ParseCharMappings(const Json& props) {
    std::vector<std::pair<std::string, std::string>> rules;
    if (!props.is_object() || !props.contains("char_mappings")) return rules;
    Json raw = props.at("char_mappings");
    auto add = [&](const std::string& f, const std::string& t) {
        const std::string from = TrimCopy(f);
        if (!from.empty()) rules.emplace_back(from, TrimCopy(t));
    };
    try {
        if (raw.is_string()) {
            const std::string s = TrimCopy(raw.get<std::string>());
            if (!s.empty() && (s.front() == '{' || s.front() == '[')) raw = Json::parse(s);
        }
        if (raw.is_object()) {
            for (auto it = raw.begin(); it != raw.end(); ++it) add(it.key(), ScalarStr(it.value()));
        } else if (raw.is_array()) {
            for (const auto& it : raw) if (it.is_object()) add(it.contains("from") ? ScalarStr(it.at("from")) : "", it.contains("to") ? ScalarStr(it.at("to")) : "");
        }
    } catch (...) {}
    return rules;
}

static std::string NormalizeTextWithMappings(const std::string& text, const std::vector<std::pair<std::string, std::string>>& rules) {
    std::string s;
    s.reserve(text.size());
    for (char c : text) if (c != ' ' && c != '\t' && c != '\r' && c != '\n') s.push_back(c);
    for (const auto& r : rules) s = ReplaceAsciiIgnoreCase(s, r.first, r.second);
    s = NormalizeTextSimple(std::move(s));
    static const std::pair<std::string, std::string> punctuation[] = {
        {u8"°C", u8"℃"}, {u8"°", ""}, {u8"。", "."}, {u8"！", "!"}, {u8"，", ","},
        {"(", u8"（"}, {")", u8"）"}, {":", u8"："}, {"[", u8"【"}, {"]", u8"】"},
        {u8"“", "\""}, {u8"”", "\""}, {"'", "\""}, {u8"—", "-"}, {"--", "-"}
    };
    for (const auto& rule : punctuation)
        if (s.find(rule.first) != std::string::npos) s = ReplaceAsciiIgnoreCase(s, rule.first, rule.second);
    return s;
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
        std::unordered_map<std::string, std::vector<size_t>> seen;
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

            std::vector<std::pair<std::string, Json>> local;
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
                const std::string key = text + "|" + std::to_string(ix) + "," + std::to_string(iy) + "," + std::to_string(iw) + "," + std::to_string(ih);
                Json item = Json::object();
                item["text"] = text;
                item["confidence"] = conf;
                item["x"] = ix;
                item["y"] = iy;
                item["width"] = iw;
                item["height"] = ih;
                local.emplace_back(key, std::move(item));
            }
            // Keep multiplicity within one result, merge copies across branches by confidence rank.
            std::unordered_map<std::string, size_t> occurrences;
            std::vector<size_t> order;
            for (size_t i = 0; i < local.size(); ++i) order.push_back(i);
            std::stable_sort(order.begin(), order.end(), [&](size_t a, size_t b) {
                return local[a].second.at("confidence") > local[b].second.at("confidence");
            });
            std::vector<size_t> indices(local.size());
            for (size_t i : order) {
                const auto& key = local[i].first;
                auto& copies = seen[key];
                size_t rank = occurrences[key]++;
                if (rank < copies.size()) {
                    auto& current = ocrArr[copies[rank]]["confidence"];
                    if (local[i].second["confidence"] > current) current = local[i].second["confidence"];
                } else {
                    indices[i] = rank + 1;
                    copies.push_back(0);
                }
            }
            for (size_t i = 0; i < local.size(); ++i) {
                if (!indices[i]) continue;
                seen[local[i].first][indices[i] - 1] = ocrArr.size();
                ocrArr.push_back(std::move(local[i].second));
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

namespace {
struct MatchBox {
    size_t index;
    double x, y, w, h, confidence;
    std::string text, tie;

    bool operator<(const MatchBox& b) const {
        return std::tie(x, y, w, h, text, confidence, tie) < std::tie(b.x, b.y, b.w, b.h, b.text, b.confidence, b.tie);
    }

    double cost(const MatchBox& b, bool overlap, double radius) const {
        if (!overlap) {
            const double dx = (x + w * .5) - (b.x + b.w * .5);
            const double dy = (y + h * .5) - (b.y + b.h * .5);
            const double distance = std::sqrt(dx * dx + dy * dy);
            return distance <= radius ? distance : -1;
        }
        const double iw = std::min(x + w, b.x + b.w) - std::max(x, b.x);
        const double ih = std::min(y + h, b.y + b.h) - std::max(y, b.y);
        if (iw <= 0 || ih <= 0) return -1;
        return 1 - iw * ih / (w * h + b.w * b.h - iw * ih);
    }
};

// Rectangular Hungarian assignment. A dummy column costs (1,0), a real
// edge (0,error). Lexicographic costs keep cardinality independent of scale.
using AssignmentCost = std::pair<int, double>;
AssignmentCost subtractCost(AssignmentCost a, AssignmentCost b) {
    return {a.first - b.first, a.second - b.second};
}

void assignBoxes(std::vector<MatchBox>& templates, std::vector<MatchBox>& detections,
                 double radius, bool overlap, std::vector<std::string>& status) {
    if (templates.empty() || detections.empty()) return;
    auto& rows = templates.size() <= detections.size() ? templates : detections;
    auto& cols = templates.size() <= detections.size() ? detections : templates;
    const size_t n = rows.size(), m = cols.size() + n;
    std::vector<AssignmentCost> u(n + 1), v(m + 1);
    std::vector<size_t> owner(m + 1), prev(m + 1);
    const AssignmentCost infinity{std::numeric_limits<int>::max(), 0};
    for (size_t i = 1; i <= n; ++i) {
        owner[0] = i;
        size_t j = 0;
        std::vector<AssignmentCost> slack(m + 1, infinity);
        std::vector<bool> used(m + 1);
        do {
            used[j] = true;
            const size_t r = owner[j];
            size_t next = 0;
            AssignmentCost delta = infinity;
            for (size_t k = 1; k <= m; ++k) {
                if (used[k]) continue;
                const bool dummy = k > cols.size();
                const double error = dummy ? 0 : rows[r-1].cost(cols[k-1], overlap, radius);
                if (error >= 0) {
                    const auto reduced = subtractCost(subtractCost({dummy ? 1 : 0, error}, u[r]), v[k]);
                    if (reduced < slack[k]) { slack[k] = reduced; prev[k] = j; }
                }
                if (slack[k] < delta) { delta = slack[k]; next = k; }
            }
            for (size_t k = 0; k <= m; ++k) {
                if (used[k]) {
                    u[owner[k]].first += delta.first;
                    u[owner[k]].second += delta.second;
                    v[k] = subtractCost(v[k], delta);
                } else if (slack[k] != infinity) slack[k] = subtractCost(slack[k], delta);
            }
            j = next;
        } while (owner[j]);
        do {
            owner[j] = owner[prev[j]];
            j = prev[j];
        } while (j);
    }
    std::vector<bool> rowUsed(n), colUsed(cols.size());
    for (size_t k = 1; k <= cols.size(); ++k) {
        if (!owner[k]) continue;
        rowUsed[owner[k]-1] = colUsed[k-1] = true;
        const auto& d = &rows == &detections ? rows[owner[k]-1] : cols[k-1];
        status[d.index] = overlap ? "PositionDeviation" : "Correct";
    }
    auto remaining = [](std::vector<MatchBox>& boxes, const std::vector<bool>& used) {
        size_t count = 0;
        for (size_t i = 0; i < boxes.size(); ++i)
            if (!used[i]) boxes[count++] = boxes[i];
        boxes.resize(count);
    };
    remaining(rows, rowUsed);
    remaining(cols, colUsed);
}
} // namespace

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
        if (!std::isfinite(posTolX) || !std::isfinite(posTolY) || posTolX < 0 || posTolY < 0)
            throw std::invalid_argument("Position tolerances must be finite and non-negative");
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

        const bool countPriority = ReadBool("count_priority", false);
        struct Group { std::vector<MatchBox> templates, detections; };
        std::map<std::string, Group> groups;
        auto add = [&](const Json& it, size_t index, bool detection) {
            const std::string text = it.value("text", "");
            const auto key = countPriority ? ToLowerAsciiCopy(TrimCopy(text)) : NormalizeTextWithMappings(text, charMappings);
            auto& group = groups[key];
            auto& boxes = detection ? group.detections : group.templates;
            boxes.push_back({index, it.value("x", 0.0), it.value("y", 0.0), it.value("width", 0.0),
                             it.value("height", 0.0), it.value("confidence", 0.0), text, it.dump()});
        };
        for (size_t i = 0; i < tplItems.size(); ++i) add(tplItems[i], i, false);
        for (size_t i : activeDetIndices) add(validDetItems[i], i, true);

        const bool countsOnly = !checkPos || (countPriority && std::all_of(groups.begin(), groups.end(),
            [](const auto& entry) { return entry.second.templates.size() == entry.second.detections.size(); }));
        int matched = 0;
        std::vector<std::string> status(validDetItems.size(), "OverDetection");
        for (auto& entry : groups) {
            auto& t = entry.second.templates;
            auto& d = entry.second.detections;
            std::sort(t.begin(), t.end());
            std::sort(d.begin(), d.end());
            if (countsOnly) {
                const size_t count = std::min(t.size(), d.size());
                for (size_t i = 0; i < count; ++i) status[d[i].index] = "Correct";
                matched += static_cast<int>(count);
            } else {
                const size_t before = t.size();
                assignBoxes(t, d, errTh, false, status);
                assignBoxes(t, d, errTh, true, status);
                matched += static_cast<int>(before - t.size());
            }
        }

        Json ocrResults = Json::array();
        for (size_t i = 0; i < validDetItems.size(); ++i) {
            Json o = validDetItems[i];
            o["match_status"] = isIgnoredDet[i] ? "Correct" : status[i];
            ocrResults.push_back(std::move(o));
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
