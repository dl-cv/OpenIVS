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
#include <sstream>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "opencv2/imgproc.hpp"
#include "flow/utils/MaskRleUtils.h"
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

    static void AddUnique(std::vector<std::string>& items, const std::string& value) {
        if (!value.empty() && std::find(items.begin(), items.end(), value) == items.end()) {
            items.push_back(value);
        }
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

/// post_process/category_area, features/category_area
class CategoryAreaModule final : public BaseModule {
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
    static std::string FormatNumber(double value) {
        if (value == 0.0) return "0";
        std::ostringstream oss;
        oss.imbue(std::locale::classic());
        oss << std::fixed << std::setprecision(6) << value;
        std::string text = oss.str();
        const size_t dot = text.find('.');
        if (dot != std::string::npos) {
            while (!text.empty() && text.back() == '0') text.pop_back();
            if (!text.empty() && text.back() == '.') text.pop_back();
        }
        if (text.empty() || text == "-0") return "0";
        return text;
    }

    static bool ParseStrictDouble(const std::string& raw, double& outVal) {
        const std::string trimmed = TrimCopy(raw);
        if (trimmed.empty()) return false;
        std::istringstream iss(trimmed);
        iss.imbue(std::locale::classic());
        if (!(iss >> outVal)) return false;
        iss >> std::ws;
        if (!iss.eof()) return false;
        return std::isfinite(outVal);
    }

    bool ParseOptionalThreshold(const char* name, double& outVal) const {
        if (!Properties.is_object() || !Properties.contains(name)) return false;
        const Json& token = Properties.at(name);
        if (token.is_null()) return false;
        if (token.is_boolean()) {
            throw std::invalid_argument(std::string(name) + " 必须为非负有限数值或留空");
        }
        if (token.is_string()) {
            const std::string text = TrimCopy(token.get<std::string>());
            if (text.empty()) return false;
            if (!ParseStrictDouble(text, outVal) || outVal < 0.0) {
                throw std::invalid_argument(std::string(name) + " 必须为非负有限数值或留空");
            }
            return true;
        }
        if (token.is_number()) {
            outVal = token.get<double>();
            if (!std::isfinite(outVal) || outVal < 0.0) {
                throw std::invalid_argument(std::string(name) + " 必须为非负有限数值或留空");
            }
            return true;
        }
        throw std::invalid_argument(std::string(name) + " 必须为非负有限数值或留空");
    }

    std::string ReadCategoryName() const {
        if (!Properties.is_object() || !Properties.contains("category_name")) return std::string();
        const Json& token = Properties.at("category_name");
        if (token.is_null()) return std::string();
        if (token.is_string()) return TrimCopy(token.get<std::string>());
        return TrimCopy(token.dump());
    }

    static bool TryFiniteDoubleStrict(const Json& token, double& outVal) {
        if (token.is_null() || token.is_boolean()) return false;
        if (token.is_number()) {
            outVal = token.get<double>();
            return std::isfinite(outVal);
        }
        if (token.is_string()) {
            return ParseStrictDouble(token.get<std::string>(), outVal);
        }
        return false;
    }

    static bool TryNonNegativeDoubleStrict(const Json& token, double& outVal) {
        return TryFiniteDoubleStrict(token, outVal) && outVal >= 0.0;
    }

    static bool MatchesCategory(const Json& det, const std::string& targetCategory) {
        if (targetCategory.empty()) return true;
        if (!det.contains("category_name") || det.at("category_name").is_null()) return false;
        const Json& cat = det.at("category_name");
        const std::string text = cat.is_string() ? TrimCopy(cat.get<std::string>()) : TrimCopy(cat.dump());
        return text == targetCategory;
    }

    static double ExtractDetArea(const Json& det) {
        bool hasZeroExplicit = false;
        double explicitArea = 0.0;
        if (det.contains("area") && TryNonNegativeDoubleStrict(det.at("area"), explicitArea)) {
            if (explicitArea > 0.0) return explicitArea;
            hasZeroExplicit = true;
        }

        double maskAreaField = 0.0;
        if (det.contains("mask_area") && TryNonNegativeDoubleStrict(det.at("mask_area"), maskAreaField) &&
            maskAreaField > 0.0) {
            return maskAreaField;
        }

        if (det.contains("mask_rle") && det.at("mask_rle").is_object()) {
            const double rleArea = CalculateMaskArea(det.at("mask_rle"));
            if (std::isfinite(rleArea) && rleArea > 0.0) return rleArea;
        }

        if (hasZeroExplicit) return 0.0;

        if (!det.contains("bbox")) return 0.0;
        const Json& bbox = det.at("bbox");
        if (bbox.is_object()) {
            double x1 = 0.0, y1 = 0.0, x2 = 0.0, y2 = 0.0;
            if (bbox.contains("x1") && bbox.contains("y1") && bbox.contains("x2") && bbox.contains("y2") &&
                TryFiniteDoubleStrict(bbox.at("x1"), x1) && TryFiniteDoubleStrict(bbox.at("y1"), y1) &&
                TryFiniteDoubleStrict(bbox.at("x2"), x2) && TryFiniteDoubleStrict(bbox.at("y2"), y2)) {
                return std::max(0.0, x2 - x1) * std::max(0.0, y2 - y1);
            }
            double w = 0.0, h = 0.0;
            if (bbox.contains("w") && bbox.contains("h") &&
                TryFiniteDoubleStrict(bbox.at("w"), w) && TryFiniteDoubleStrict(bbox.at("h"), h)) {
                return std::max(0.0, w) * std::max(0.0, h);
            }
            return 0.0;
        }
        if (bbox.is_array() && (bbox.size() == 4 || bbox.size() == 5)) {
            // OpenIVS 内部 Flow 约定 4 元素 bbox 为 [x, y, w, h]，5 元素为 [cx, cy, w, h, angle]
            double w = 0.0, h = 0.0;
            if (TryFiniteDoubleStrict(bbox.at(2), w) && TryFiniteDoubleStrict(bbox.at(3), h)) {
                return std::max(0.0, w) * std::max(0.0, h);
            }
        }
        return 0.0;
    }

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

    static void AddUnique(std::vector<std::string>& items, const std::string& value) {
        if (!value.empty() && std::find(items.begin(), items.end(), value) == items.end()) {
            items.push_back(value);
        }
    }

    static Json MergeExtraInfo(
        const Json& results,
        const std::vector<size_t>& indices,
        const std::string& areaKey,
        double totalArea) {
        Json merged = Json::object();
        Json categoryAreas = Json::object();
        for (size_t idx : indices) {
            const Json& entry = results.at(idx);
            if (!entry.contains("extra_info") || entry.at("extra_info").is_null()) continue;
            if (!entry.at("extra_info").is_object()) {
                throw std::invalid_argument("extra_info 必须为对象");
            }
            for (auto it = entry.at("extra_info").begin(); it != entry.at("extra_info").end(); ++it) {
                if (it.key() == "category_areas" && it.value().is_object()) {
                    for (auto ait = it.value().begin(); ait != it.value().end(); ++ait) {
                        categoryAreas[ait.key()] = ait.value();
                    }
                } else {
                    merged[it.key()] = it.value();
                }
            }
        }
        categoryAreas[areaKey] = totalArea;
        merged["category_area"] = totalArea;
        merged["category_areas"] = std::move(categoryAreas);
        return merged;
    }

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

    ModuleIO ProcessCore(const std::vector<ModuleImage>& imageList, Json&& results) {
        const std::string categoryName = ReadCategoryName();
        double minArea = 0.0;
        double maxArea = 0.0;
        const bool hasMin = ParseOptionalThreshold("min_area", minArea);
        const bool hasMax = ParseOptionalThreshold("max_area", maxArea);
        if (hasMin && hasMax && minArea > maxArea) {
            throw std::invalid_argument("min_area 必须小于等于 max_area");
        }
        const bool hasThreshold = hasMin || hasMax;
        const std::string areaKey = categoryName.empty() ? "*" : categoryName;
        const std::string displayCat = categoryName.empty() ? "全部类别" : categoryName;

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
            Json emptyEntry = MakeLocalResult(
                static_cast<int>(i), &wrap, Json::array(), nullptr, originIndex, nullptr);
            const size_t newIndex = results.size();
            results.push_back(std::move(emptyEntry));
            groups[originIndex].push_back(newIndex);
            groupOrder.push_back(originIndex);
        }

        bool allOk = true;
        std::vector<std::string> allReasons;

        for (int key : groupOrder) {
            const std::vector<size_t>& indices = groups.at(key);
            double totalArea = 0.0;
            for (size_t idx : indices) {
                const Json& entry = results.at(idx);
                if (!entry.contains("sample_results") || !entry.at("sample_results").is_array()) continue;
                for (const auto& det : entry.at("sample_results")) {
                    if (det.is_object() && MatchesCategory(det, categoryName)) {
                        totalArea += ExtractDetArea(det);
                    }
                }
            }

            const Json mergedExtra = MergeExtraInfo(results, indices, areaKey, totalArea);
            if (!hasThreshold) {
                for (size_t idx : indices) {
                    results.at(idx)["extra_info"] = mergedExtra;
                }
                continue;
            }

            bool existingFailed = false;
            std::vector<std::string> combinedReasons = CollectExistingReasons(results, indices, existingFailed);
            const bool belowMin = hasMin && totalArea < minArea;
            const bool aboveMax = hasMax && totalArea > maxArea;
            const bool moduleOk = !belowMin && !aboveMax;
            const bool groupOk = moduleOk && !existingFailed;

            const std::string fmtArea = FormatNumber(totalArea);
            if (belowMin) {
                AddUnique(combinedReasons, "类别" + displayCat + "总面积为 " + fmtArea + " < 最小阈值 " + FormatNumber(minArea));
            }
            if (aboveMax) {
                AddUnique(combinedReasons, "类别" + displayCat + "总面积为 " + fmtArea + " > 最大阈值 " + FormatNumber(maxArea));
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
                entry["extra_info"] = mergedExtra;
                entry["ok"] = groupOk;
                entry["reason"] = reasonJson;
            }

            if (!groupOk) allOk = false;
            for (const std::string& item : combinedReasons) {
                AddUnique(allReasons, item);
            }
        }

        if (hasThreshold) {
            ScalarOutputsByName["ok"] = allOk;
            std::string reasonText;
            for (size_t i = 0; i < allReasons.size(); ++i) {
                if (i > 0) reasonText += "; ";
                reasonText += allReasons[i];
            }
            ScalarOutputsByName["reason"] = reasonText;
        } else {
            ScalarOutputsByName.erase("ok");
            ScalarOutputsByName.erase("reason");
        }

        return ModuleIO(imageList, std::move(results), Json::array());
    }
};
DLCV_FLOW_REGISTER_MODULE("post_process/category_area", CategoryAreaModule);
DLCV_FLOW_REGISTER_MODULE("features/category_area", CategoryAreaModule);

} // namespace flow
} // namespace dlcv_infer
