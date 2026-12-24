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
#include "flow/utils/CategoryBlockText.h"
#include "flow/utils/ResultPolygon.h"
#if defined(_MSC_VER) && defined(_DEBUG)
#pragma optimize("gt", on)
#endif

namespace dlcv_infer {
namespace flow {

/// post_process/region_category_check
class RegionCategoryCheckModule final : public BaseModule {
public:
    RegionCategoryCheckModule(int nodeId,
                              const std::string& title = std::string(),
                              const Json& properties = Json::object(),
                              ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        RefreshCachedProperties();
    }

    void OnPropertiesUpdated() override {
        RefreshCachedProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        Json results = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json results = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

private:
    struct Rule final {
        double X = 0.0;
        double Y = 0.0;
        double Width = 0.0;
        double Height = 0.0;
        std::string Category;
        int Expect = 0;
    };

    std::vector<Rule> _rules;
    std::string _matchMode = "center_in_region";
    double _iouThreshold = 0.3;
    bool _generateVirtual = true;
    bool _markOutside = true;

    void RefreshCachedProperties() {
        _rules = ParseRules();
        _matchMode = ReadString("match_mode", "center_in_region");
        _iouThreshold = ReadDouble("iou_threshold", 0.3);
        _generateVirtual = ReadBool("generate_virtual_box", true);
        _markOutside = ReadBool("mark_outside_as_excess", true);
    }

    static double ParseNumber(const Json& value, double defaultValue) {
        try {
            if (value.is_number()) return value.get<double>();
            if (value.is_string()) return std::stod(value.get<std::string>());
        } catch (...) {}
        return defaultValue;
    }

    static int ParseExpect(const Json& value) {
        const double number = ParseNumber(value, 0.0);
        if (!std::isfinite(number)) return 0;
        if (number >= static_cast<double>(std::numeric_limits<int>::max())) {
            return std::numeric_limits<int>::max();
        }
        if (number <= static_cast<double>(std::numeric_limits<int>::min())) {
            return std::numeric_limits<int>::min();
        }
        return static_cast<int>(number);
    }

    std::vector<Rule> ParseRules() const {
        Json raw = Json::array();
        try {
            if (Properties.is_object() && Properties.contains("rules")) raw = Properties.at("rules");
            if (raw.is_string()) raw = Json::parse(raw.get<std::string>());
        } catch (...) {
            return {};
        }

        if (raw.is_object()) raw = Json::array({ raw });
        if (!raw.is_array()) return {};

        std::vector<Rule> rules;
        for (const auto& item : raw) {
            if (!item.is_object()) continue;
            Rule rule;
            if (item.contains("x")) rule.X = ParseNumber(item.at("x"), 0.0);
            if (item.contains("y")) rule.Y = ParseNumber(item.at("y"), 0.0);
            if (item.contains("w")) rule.Width = ParseNumber(item.at("w"), 0.0);
            if (item.contains("h")) rule.Height = ParseNumber(item.at("h"), 0.0);
            if (item.contains("category") && !item.at("category").is_null()) {
                rule.Category = item.at("category").is_string()
                    ? item.at("category").get<std::string>()
                    : item.at("category").dump();
            }
            if (item.contains("expect")) rule.Expect = ParseExpect(item.at("expect"));
            rules.push_back(std::move(rule));
        }
        return rules;
    }

    static bool IsInRegion(
        const Json& detection,
        const Rule& rule,
        const std::string& mode,
        double iouThreshold
    ) {
        if (!detection.is_object() || !detection.contains("bbox")) return false;
        const Json& bbox = detection.at("bbox");
        if (!bbox.is_array() || bbox.size() != 4) return false;

        const double x = ParseNumber(bbox.at(0), std::numeric_limits<double>::quiet_NaN());
        const double y = ParseNumber(bbox.at(1), std::numeric_limits<double>::quiet_NaN());
        const double width = ParseNumber(bbox.at(2), std::numeric_limits<double>::quiet_NaN());
        const double height = ParseNumber(bbox.at(3), std::numeric_limits<double>::quiet_NaN());
        if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(width) || !std::isfinite(height)) {
            return false;
        }

        const double x2 = x + width;
        const double y2 = y + height;
        const double regionX2 = rule.X + rule.Width;
        const double regionY2 = rule.Y + rule.Height;

        if (mode == "center_in_region") {
            const double centerX = x + width / 2.0;
            const double centerY = y + height / 2.0;
            return rule.X <= centerX && centerX <= regionX2 &&
                rule.Y <= centerY && centerY <= regionY2;
        }

        if (mode == "iou") {
            const double intersectionWidth = std::max(0.0, std::min(x2, regionX2) - std::max(x, rule.X));
            const double intersectionHeight = std::max(0.0, std::min(y2, regionY2) - std::max(y, rule.Y));
            const double intersectionArea = intersectionWidth * intersectionHeight;
            const double boxArea = std::max(1e-8, width * height);
            return intersectionArea / boxArea >= iouThreshold;
        }

        return !(x2 <= rule.X || x >= regionX2 || y2 <= rule.Y || y >= regionY2);
    }

    static std::string ReadCategoryName(const Json& detection) {
        try {
            if (!detection.is_object() || !detection.contains("category_name")) return std::string();
            const Json& value = detection.at("category_name");
            if (value.is_string()) return value.get<std::string>();
            if (!value.is_null()) return value.dump();
        } catch (...) {}
        return std::string();
    }

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        const std::vector<Rule>& rules = _rules;
        const std::string& matchMode = _matchMode;
        const double iouThreshold = _iouThreshold;
        const bool generateVirtual = _generateVirtual;
        const bool markOutside = _markOutside;
        bool allOk = true;
        std::vector<std::string> allReasons;

        for (auto& entry : results) {
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;

            Json detections = entry.contains("sample_results") && entry.at("sample_results").is_array()
                ? entry.at("sample_results")
                : Json::array();
            const size_t sourceCount = detections.size();
            std::vector<std::string> violations;

            for (const auto& rule : rules) {
                std::vector<size_t> inRegion;
                std::vector<size_t> outside;

                for (size_t detectionIndex = 0; detectionIndex < sourceCount; detectionIndex++) {
                    const Json& detection = detections.at(detectionIndex);
                    if (!detection.is_object() || ReadCategoryName(detection) != rule.Category) continue;
                    if (IsInRegion(detection, rule, matchMode, iouThreshold)) {
                        inRegion.push_back(detectionIndex);
                    } else {
                        outside.push_back(detectionIndex);
                    }
                }

                if (static_cast<int>(inRegion.size()) < rule.Expect) {
                    const int shortCount = rule.Expect - static_cast<int>(inRegion.size());
                    for (int i = 0; i < shortCount; i++) {
                        const std::string reason = rule.Category + " 缺失";
                        if (generateVirtual) {
                            Json virtualDetection = Json::object();
                            virtualDetection["category_name"] = rule.Category;
                            virtualDetection["score"] = 0;
                            virtualDetection["bbox"] = Json::array({ rule.X, rule.Y, rule.Width, rule.Height });
                            virtualDetection["reason"] = reason;
                            virtualDetection["is_virtual"] = true;
                            detections.push_back(std::move(virtualDetection));
                        }
                        violations.push_back(reason);
                    }
                }

                if (static_cast<int>(inRegion.size()) > rule.Expect) {
                    const std::string reason = rule.Category + " 区域内超量";
                    const size_t firstExcess = rule.Expect > 0 ? static_cast<size_t>(rule.Expect) : 0;
                    for (size_t i = firstExcess; i < inRegion.size(); i++) {
                        Json& detection = detections.at(inRegion[i]);
                        detection["reason"] = reason;
                        detection["is_virtual"] = false;
                    }
                    violations.push_back(reason);
                }

                if (markOutside && !outside.empty()) {
                    const std::string reason = rule.Category + " 区域外检出";
                    for (size_t detectionIndex : outside) {
                        Json& detection = detections.at(detectionIndex);
                        detection["reason"] = reason;
                        detection["is_virtual"] = false;
                    }
                    violations.push_back(reason);
                }
            }

            const bool moduleOk = violations.empty();
            bool entryOk = moduleOk;
            if (entry.contains("ok") && entry.at("ok").is_boolean()) {
                const bool existingOk = entry.at("ok").get<bool>();
                entryOk = moduleOk ? existingOk : false;
            }

            Json entryReasons = Json::array();
            if (entry.contains("reason") && entry.at("reason").is_array()) {
                entryReasons = entry.at("reason");
            }
            for (const auto& reason : violations) entryReasons.push_back(reason);

            entry["ok"] = entryOk;
            entry["reason"] = entryReasons.empty() ? Json(nullptr) : std::move(entryReasons);
            entry["sample_results"] = std::move(detections);

            if (!entryOk) {
                allOk = false;
                const Json& reasons = entry.at("reason");
                if (reasons.is_array()) {
                    for (const auto& reason : reasons) {
                        if (reason.is_null()) continue;
                        allReasons.push_back(reason.is_string() ? reason.get<std::string>() : reason.dump());
                    }
                }
            }
        }

        ScalarOutputsByName["ok"] = allOk;
        std::string reasonText;
        for (size_t i = 0; i < allReasons.size(); i++) {
            if (i > 0) reasonText += "; ";
            reasonText += allReasons[i];
        }
        ScalarOutputsByName["reason"] = reasonText;

        return ModuleIO(imageList, results, Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/region_category_check", RegionCategoryCheckModule);

/// post_process/category_count_check
class CategoryCountCheckModule final : public BaseModule {
public:
    CategoryCountCheckModule(int nodeId,
                             const std::string& title = std::string(),
                             const Json& properties = Json::object(),
                             ExecutionContext* context = nullptr)
        : BaseModule(nodeId, title, properties, context) {
        RefreshCachedProperties();
    }

    void OnPropertiesUpdated() override {
        RefreshCachedProperties();
    }

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        Json results = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json results = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

private:
    struct Rule final {
        std::string Category;
        std::string Operator;
        int Expect = 0;
    };

    std::vector<Rule> _rules;

    void RefreshCachedProperties() {
        _rules = ParseRules();
    }

    static int ParseExpect(const Json& value) {
        try {
            double number = 0.0;
            if (value.is_number()) number = value.get<double>();
            else if (value.is_string()) number = std::stod(value.get<std::string>());
            else return 1;
            if (!std::isfinite(number)) return 1;
            if (number <= 0.0) return 0;
            if (number >= static_cast<double>(std::numeric_limits<int>::max())) {
                return std::numeric_limits<int>::max();
            }
            return static_cast<int>(number);
        } catch (...) {
            return 1;
        }
    }

    std::vector<Rule> ParseRules() const {
        Json raw = Json::array();
        try {
            if (Properties.is_object() && Properties.contains("rules")) raw = Properties.at("rules");
            if (raw.is_string()) raw = Json::parse(raw.get<std::string>());
        } catch (...) {
            return {};
        }
        if (!raw.is_array()) return {};

        std::vector<Rule> rules;
        for (const auto& item : raw) {
            if (!item.is_object()) continue;
            Rule rule;
            try {
                if (item.contains("category")) {
                    const Json& value = item.at("category");
                    rule.Category = value.is_string() ? value.get<std::string>() : value.dump();
                }
            } catch (...) {}
            try {
                if (item.contains("operator")) {
                    const Json& value = item.at("operator");
                    rule.Operator = value.is_string() ? value.get<std::string>() : value.dump();
                }
            } catch (...) {}
            if (rule.Operator != "gt" && rule.Operator != "lt" && rule.Operator != "equal") {
                rule.Operator = "equal";
            }
            rule.Expect = item.contains("expect") ? ParseExpect(item.at("expect")) : 0;
            rules.push_back(std::move(rule));
        }
        return rules;
    }

    static int CountMatching(const Json& detections, const std::string& category) {
        if (!detections.is_array()) return 0;
        int count = 0;
        for (const auto& detection : detections) {
            if (!detection.is_object()) continue;
            if (category.empty() || detection.value("category_name", std::string()) == category) {
                if (count < std::numeric_limits<int>::max()) count++;
            }
        }
        return count;
    }

    static bool Evaluate(int count, const Rule& rule) {
        if (rule.Operator == "gt") return count > rule.Expect;
        if (rule.Operator == "lt") return count < rule.Expect;
        return count == rule.Expect;
    }

    static std::string FormatReason(const Rule& rule, int actual) {
        const std::string category = rule.Category.empty() ? "全部类别" : rule.Category;
        const char* op = rule.Operator == "gt" ? ">" : (rule.Operator == "lt" ? "<" : "=");
        return "类别" + category + "期望" + op + std::to_string(rule.Expect) + ",实际" + std::to_string(actual);
    }

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        const std::vector<Rule>& rules = _rules;
        bool allOk = true;
        std::vector<std::string> allReasons;
        std::unordered_map<int, std::vector<size_t>> groups;

        for (size_t i = 0; i < results.size(); ++i) {
            const Json& entry = results.at(i);
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
            int key = -1;
            try {
                const int originIndex = entry.value("origin_index", -1);
                const int index = entry.value("index", -1);
                key = originIndex >= 0 ? originIndex : (index >= 0 ? index : -1);
            } catch (...) {}
            groups[key].push_back(i);
        }

        for (const auto& group : groups) {
            Json detections = Json::array();
            for (size_t index : group.second) {
                const Json& entry = results.at(index);
                if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
                for (const auto& detection : entry.at("sample_results")) detections.push_back(detection);
            }

            bool moduleOk = true;
            std::vector<std::string> groupReasons;
            for (const Rule& rule : rules) {
                const int count = CountMatching(detections, rule.Category);
                if (!Evaluate(count, rule)) {
                    moduleOk = false;
                    groupReasons.push_back(FormatReason(rule, count));
                }
            }

            for (size_t index : group.second) {
                Json& entry = results.at(index);
                Json reasons = Json::array();
                if (entry.contains("reason")) {
                    const Json& existingReason = entry.at("reason");
                    if (existingReason.is_array()) reasons = existingReason;
                    else if (!existingReason.is_null()) {
                        reasons.push_back(existingReason.is_string() ? existingReason : Json(existingReason.dump()));
                    }
                }

                const bool hasExistingOk = entry.contains("ok") && !entry.at("ok").is_null();
                bool entryOk = moduleOk;
                if (hasExistingOk && moduleOk) {
                    entryOk = entry.at("ok").is_boolean() ? entry.at("ok").get<bool>() : true;
                }
                if (!moduleOk) {
                    entryOk = false;
                    for (const std::string& reason : groupReasons) {
                        if (std::find(reasons.begin(), reasons.end(), Json(reason)) == reasons.end()) reasons.push_back(reason);
                    }
                }

                entry["ok"] = entryOk;
                entry["reason"] = reasons.empty() ? Json() : reasons;
                if (!entryOk) {
                    allOk = false;
                    for (const auto& reason : reasons) {
                        if (!reason.is_string()) continue;
                        const std::string text = reason.get<std::string>();
                        if (std::find(allReasons.begin(), allReasons.end(), text) == allReasons.end()) allReasons.push_back(text);
                    }
                }
            }
        }

        ScalarOutputsByName["ok"] = allOk;
        std::string reasonText;
        for (size_t i = 0; i < allReasons.size(); ++i) {
            if (i > 0) reasonText += "; ";
            reasonText += allReasons[i];
        }
        ScalarOutputsByName["reason"] = reasonText;
        return ModuleIO(imageList, std::move(results), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/category_count_check", CategoryCountCheckModule);

static void AddUnique(std::vector<std::string>& items, const std::string& value) {
    if (!value.empty() && std::find(items.begin(), items.end(), value) == items.end()) {
        items.push_back(value);
    }
}

/// post_process/defect_check
class DefectCheckModule final : public BaseModule {
public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& imageList, const Json& resultList) override {
        Json results = resultList.is_array() ? resultList : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& imageList, Json&& resultList) override {
        Json results = resultList.is_array() ? std::move(resultList) : Json::array();
        return ProcessCore(imageList, std::move(results));
    }

private:
    static int ReadNonNegativeInt(const Json& entry, const char* field) {
        if (!entry.is_object() || !entry.contains(field)) return -1;
        const Json& token = entry.at(field);
        if (token.is_null() || token.is_boolean()) return -1;
        try {
            const int value = token.get<int>();
            return value >= 0 ? value : -1;
        } catch (...) {
            return -1;
        }
    }

    static int ResolveGroupKey(const Json& entry) {
        const int originIndex = ReadNonNegativeInt(entry, "origin_index");
        if (originIndex >= 0) return originIndex;
        const int index = ReadNonNegativeInt(entry, "index");
        return index >= 0 ? index : -1;
    }

    static int CountDetections(const Json& results, const std::vector<size_t>& indices) {
        int total = 0;
        for (size_t idx : indices) {
            const Json& entry = results.at(idx);
            if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
            for (const auto& det : entry.at("sample_results")) {
                if (det.is_object() && total < std::numeric_limits<int>::max()) {
                    total++;
                }
            }
        }
        return total;
    }

public:
    static std::vector<std::string> CollectExistingReasons(
        const Json& results,
        const std::vector<size_t>& indices,
        bool& existingFailed) {
        existingFailed = false;
        std::vector<std::string> reasons;
        for (size_t idx : indices) {
            const Json& entry = results.at(idx);
            if (entry.contains("ok") && entry.at("ok").is_boolean() && !entry.at("ok").get<bool>()) {
                existingFailed = true;
            }
            if (!entry.contains("reason") || entry.at("reason").is_null()) continue;
            const Json& rawReason = entry.at("reason");
            if (rawReason.is_array()) {
                for (const auto& item : rawReason) {
                    if (item.is_null()) continue;
                    AddUnique(reasons, item.is_string() ? item.get<std::string>() : item.dump());
                }
            } else {
                AddUnique(reasons, rawReason.is_string() ? rawReason.get<std::string>() : rawReason.dump());
            }
        }
        return reasons;
    }

private:
    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        std::unordered_map<int, std::vector<size_t>> groups;
        std::vector<int> groupOrder;

        for (size_t i = 0; i < results.size(); ++i) {
            const Json& entry = results.at(i);
            if (!entry.is_object() || entry.value("type", std::string()) != "local") continue;
            const int key = ResolveGroupKey(entry);
            auto it = groups.find(key);
            if (it == groups.end()) {
                groupOrder.push_back(key);
                groups[key].push_back(i);
            } else {
                it->second.push_back(i);
            }
        }

        for (size_t i = 0; i < imageList.size(); ++i) {
            const ModuleImage& wrap = imageList[i];
            const int originIndex = wrap.OriginalIndex >= 0 ? wrap.OriginalIndex : static_cast<int>(i);
            if (groups.find(originIndex) != groups.end() || groups.find(static_cast<int>(i)) != groups.end()) {
                continue;
            }
            const Json extra = Json::object({{"ok", Json()}, {"reason", Json()}});
            Json emptyEntry = MakeLocalResult(
                static_cast<int>(i), &wrap, Json::array(), nullptr, originIndex, &extra);
            const size_t newIndex = results.size();
            results.push_back(std::move(emptyEntry));
            groups[originIndex].push_back(newIndex);
            groupOrder.push_back(originIndex);
        }

        bool allOk = true;
        std::vector<std::string> allReasons;

        for (int key : groupOrder) {
            const std::vector<size_t>& indices = groups.at(key);
            const int detCount = CountDetections(results, indices);
            bool existingFailed = false;
            std::vector<std::string> combinedReasons = CollectExistingReasons(results, indices, existingFailed);

            const bool moduleOk = (detCount == 0);
            const bool groupOk = moduleOk && !existingFailed;
            if (!moduleOk) {
                AddUnique(combinedReasons, "检测到 " + std::to_string(detCount) + " 个缺陷");
            }

            Json reasonJson = Json();
            if (!combinedReasons.empty()) {
                reasonJson = Json::array();
                for (const std::string& item : combinedReasons) {
                    reasonJson.push_back(item);
                }
            }

            for (size_t idx : indices) {
                Json& entry = results.at(idx);
                entry["ok"] = groupOk;
                entry["reason"] = reasonJson;
            }

            if (!groupOk) {
                allOk = false;
            }
            for (const std::string& item : combinedReasons) {
                AddUnique(allReasons, item);
            }
        }

        ScalarOutputsByName["ok"] = allOk;
        std::string reasonText;
        for (size_t i = 0; i < allReasons.size(); ++i) {
            if (i > 0) reasonText += "; ";
            reasonText += allReasons[i];
        }
        ScalarOutputsByName["reason"] = reasonText;
        return ModuleIO(imageList, std::move(results), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/defect_check", DefectCheckModule);

/// post_process/category_area
class CategoryAreaModule final : public BaseModule {
    static std::string FormatNumber(double value) {
        if (value == 0) return "0";
        std::string text = category_block::PythonFloat(value);
        if (text.size() > 2 && text.compare(text.size() - 2, 2, ".0") == 0) text.resize(text.size() - 2);
        return text;
    }

    static std::string Category(const Json& obj) {
        const auto it = obj.find("category_name");
        if (it == obj.end() || it->is_null()) return {};
        if (it->is_string()) return category_block::Normalize(it->get_ref<const std::string&>(), false);
        return it->is_number_float() ? FormatNumber(it->get<double>()) : category_block::PythonString(*it);
    }

    static double Number(const Json& token, double fallback = 0) {
        if (IsFiniteJsonNumberStrict(token)) return token.get<double>();
        if (!token.is_string()) return fallback;
        // std::stod 允许只读数字前缀，这里要求整个字符串都是数值。
        std::istringstream input(TrimCopy(token.get_ref<const std::string&>()));
        input.imbue(std::locale::classic());
        double value;
        return (input >> value) && input.eof() && std::isfinite(value) ? value : fallback;
    }

    bool Threshold(const char* name, double& value) const {
        const auto it = Properties.find(name);
        if (it == Properties.end() || it->is_null()) return false;
        if (it->is_string()) {
            const auto text = category_block::Normalize(it->get_ref<const std::string&>(), false);
            if (text.empty()) return false;
            value = Number(text, -1);
        } else value = Number(*it, -1);
        if (value < 0) throw std::invalid_argument(std::string(name) + " 必须为非负有限数值或留空");
        return true;
    }

    static double BoxArea(const Json& det) {
        const auto box = det.find("bbox");
        if (box == det.end()) return 0;
        double w, h;
        if (box->is_array() && (box->size() == 4 || box->size() == 5)) {
            w = Number((*box)[2]);
            h = Number((*box)[3]);
        } else if (box->is_object()) {
            if (box->contains("x1") && box->contains("y1") && box->contains("x2") && box->contains("y2")) {
                const double missing = std::numeric_limits<double>::quiet_NaN();
                w = Number(box->at("x2"), missing) - Number(box->at("x1"), missing);
                h = Number(box->at("y2"), missing) - Number(box->at("y1"), missing);
            } else {
                w = Number(box->value("w", Json()));
                h = Number(box->value("h", Json()));
            }
        } else return 0;
        return w > 0 && h > 0 && std::isfinite(w * h) ? w * h : 0;
    }

    static double DetectionArea(const Json& det) {
        const double area = Number(det.value("area", Json()), -1);
        if (area > 0) return area;
        const double mask = Number(det.value("mask_area", Json()));
        if (mask > 0) return mask;
        const auto fallback = [&]() { return area == 0 ? 0.0 : BoxArea(det); };
        const auto rows = det.find("mask_array");
        if (rows != det.end() && !rows->is_null()) {
            if (!rows->is_array() || rows->empty() || !rows->front().is_array() || rows->front().empty()) return fallback();
            const size_t width = rows->front().size();
            size_t pixels = 0;
            for (const auto& row : *rows) {
                if (!row.is_array() || row.size() != width) return fallback();
                for (const auto& pixel : row) {
                    if (!pixel.is_number_integer() || pixel < 0 || pixel > 255) return fallback();
                    if (pixel > 127) ++pixels;
                }
            }
            const double box = BoxArea(det);
            return box > 0 ? pixels * (box / (rows->size() * width)) : static_cast<double>(pixels);
        }

        // 只累加合法游程，不分配位图；全背景的合法掩膜面积为 0。
        const auto rle = det.find("mask_rle");
        if (rle == det.end() || !rle->is_object()) return fallback();
        const auto w = rle->find("width"), h = rle->find("height"), runs = rle->find("runs");
        if (w == rle->end() || h == rle->end() || runs == rle->end() || !runs->is_array() ||
            !w->is_number_integer() || !h->is_number_integer() || *w <= 0 || *w > 32766 || *h <= 0 || *h > 32766)
            return fallback();
        int remaining = w->get<int>() * h->get<int>(), pixels = 0;
        if (remaining > 16 * 1024 * 1024) return fallback();
        for (size_t i = 0; i < runs->size(); ++i) {
            const auto& run = (*runs)[i];
            if (!run.is_number_integer() || run < 0 || run > remaining || (i && run == 0)) return fallback();
            remaining -= run.get<int>();
            if (i % 2) pixels += run.get<int>();
        }
        return remaining == 0 ? pixels : fallback();
    }

    static int BindOriginalPosition(const ChannelMatcher& matcher, Json& entry) {
        const auto id = ParseEntryImageId(entry);
        if (id > 0 || entry.contains("unique_id")) {
            ChannelMatchOptions strict;
            strict.StrictId = true;
            int pos = id > 0 ? matcher.MatchPos(entry, strict) : matcher.MatchPos({{"unique_id", entry.at("unique_id")}});
            if (pos >= 0) return pos;
        }
        int pos = matcher.MatchPos(entry);
        if (pos < 0) return pos;
        // 仅在原图编号命中时优先匹配窗口，变换相同的窗口再按旧位置区分。
        const int origin = ParseEntryOriginIndex(entry);
        if (origin >= 0 && matcher.Wrappers()[pos].OriginalIndex == origin && entry.contains("transform")) {
            ChannelMatchOptions opts;
            opts.PreferTransform = true;
            const auto windows = matcher.MatchPositions(entry, opts);
            if (!windows.empty() && std::find(windows.begin(), windows.end(), pos) == windows.end()) pos = windows.front();
        }
        entry["index"] = pos;
        return pos;
    }

    std::vector<std::vector<size_t>> GroupByOrigin(const std::vector<ModuleImage>& images, Json& results) const {
        const auto matcher = MatchChannel(images);
        // Mat 的浅拷贝保持底图身份。无像素时使用包装器，不把所有空指针并成一图。
        using Source = std::tuple<std::uint64_t, int, int, int, size_t>;
        auto source = [&](int pos) {
            const auto& image = images[pos];
            const auto& mat = image.OriginalImage.empty() ? image.ImageObject : image.OriginalImage;
            if (mat.empty()) return Source{image.InstanceId, 0, 0, 0, 0};
            return Source{reinterpret_cast<std::uintptr_t>(mat.data), mat.rows, mat.cols, mat.type(), mat.step[0]};
        };
        std::map<Source, size_t> sources;
        std::map<std::pair<bool, std::int64_t>, size_t> unbound;
        std::vector<std::vector<size_t>> groups;
        for (size_t i = 0; i < results.size(); ++i) {
            auto& entry = results[i];
            if (!entry.contains("type") || entry.at("type") != "local") continue;
            const int pos = BindOriginalPosition(matcher, entry);
            size_t group;
            if (pos >= 0) {
                group = sources.emplace(source(pos), groups.size()).first->second;
            } else {
                const int origin = ParseEntryOriginIndex(entry);
                const auto id = ParseEntryImageId(entry);
                const bool byId = origin < 0 && id > 0;
                const auto key = byId ? id : origin >= 0 ? origin : std::max(-1, ParseEntryIndex(entry));
                group = unbound.emplace(std::make_pair(byId, key), groups.size()).first->second;
            }
            if (group == groups.size()) groups.emplace_back();
            groups[group].push_back(i);
        }
        for (int i = 0; i < static_cast<int>(images.size()); ++i) {
            if (!sources.emplace(source(i), groups.size()).second) continue;
            const int origin = images[i].OriginalIndex;
            groups.push_back({results.size()});
            results.push_back(MakeLocalResult(i, &images[i], Json::array(), nullptr, origin >= 0 ? origin : i));
        }
        return groups;
    }

public:
    using BaseModule::BaseModule;

    ModuleIO Process(const std::vector<ModuleImage>& images, const Json& results) override {
        return ProcessOwned(images, Json(results));
    }

    ModuleIO ProcessOwned(const std::vector<ModuleImage>& images, Json&& results) override {
        ScalarOutputsByName.clear();
        const auto category = Category(Properties);
        double minArea = 0, maxArea = 0;
        const bool hasMin = Threshold("min_area", minArea), hasMax = Threshold("max_area", maxArea);
        if (hasMin && hasMax && minArea > maxArea) throw std::invalid_argument("min_area 必须小于等于 max_area");
        const bool check = hasMin || hasMax;
        const std::string label = category.empty() ? "全部类别" : "类别" + category;
        bool allOk = true;
        std::vector<std::string> allReasons;
        if (!results.is_array()) results = Json::array();

        for (const auto& group : GroupByOrigin(images, results)) {
            double total = 0;
            Json areas = Json::object();
            for (size_t i : group) {
                auto& extra = results[i]["extra_info"];
                if (extra.is_null()) extra = Json::object();
                if (!extra.is_object()) throw std::invalid_argument("extra_info 必须为对象");
                const auto previous = extra.find("category_areas");
                if (previous != extra.end() && previous->is_object()) areas.update(*previous);
                const auto samples = results[i].find("sample_results");
                if (samples == results[i].end() || !samples->is_array()) continue;
                auto& detections = samples->get_ref<Json::array_t&>();
                detections.erase(std::remove_if(detections.begin(), detections.end(),
                    [](const Json& det) { return !det.is_object(); }), detections.end());
                auto nonFinite = [](const Json& value) { return value.is_number_float() && !std::isfinite(value.get<double>()); };
                for (auto& det : detections) {
                    const auto area = det.find("area");
                    if (area != det.end() && nonFinite(*area)) det.erase(area);
                    const auto box = det.find("bbox");
                    if (box != det.end() && (box->is_array() || box->is_object()) &&
                        std::any_of(box->begin(), box->end(), nonFinite)) det.erase(box);
                    if (category.empty() || Category(det) == category) total += DetectionArea(det);
                }
            }

            if (!std::isfinite(total)) throw std::invalid_argument("类别总面积超出有限数值范围");
            areas[category.empty() ? "*" : category] = total;
            for (size_t i : group) {
                auto& extra = results[i]["extra_info"];
                extra["category_area"] = total;
                extra["category_areas"] = areas;
            }
            if (!check) continue;

            bool failed;
            auto reasons = DefectCheckModule::CollectExistingReasons(results, group, failed);
            const bool below = hasMin && total < minArea;
            if (below || (hasMax && total > maxArea)) {
                failed = true;
                const auto limit = below ? " < 最小阈值 " + FormatNumber(minArea) : " > 最大阈值 " + FormatNumber(maxArea);
                AddUnique(reasons, label + "总面积为 " + FormatNumber(total) + limit);
            }
            const Json reason = reasons.empty() ? Json() : Json(reasons);
            for (size_t i : group) {
                results[i]["ok"] = !failed;
                results[i]["reason"] = reason;
            }
            allOk &= !failed;
            for (const auto& item : reasons) AddUnique(allReasons, item);
        }

        if (check) {
            ScalarOutputsByName["ok"] = allOk;
            std::string text;
            for (const auto& item : allReasons) {
                if (!text.empty()) text += "; ";
                text += item;
            }
            ScalarOutputsByName["reason"] = text;
        }
        return ModuleIO(images, std::move(results), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/category_area", CategoryAreaModule);

} // namespace flow
} // namespace dlcv_infer
