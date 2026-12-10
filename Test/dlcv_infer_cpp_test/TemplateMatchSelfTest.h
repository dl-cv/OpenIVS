#pragma once

#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#include "flow/ModuleRegistry.h"

static int RunTemplateMatchSelfTest() {
    using namespace dlcv_infer::flow;
    try {
        auto check = [](bool ok, const std::string& msg) {
            if (!ok) throw std::runtime_error(msg);
        };

        auto factory = ModuleRegistry::Get("features/template_match");
        check(static_cast<bool>(factory), "features/template_match not registered");

        auto makeItem = [](const std::string& text, int x, int y, int w = 10, int h = 10, double conf = 0.99) {
            return Json{
                {"text", text},
                {"x", x},
                {"y", y},
                {"width", w},
                {"height", h},
                {"confidence", conf}
            };
        };

        auto runCase = [&](const Json& goldenOcr, const Json& detOcr, const Json& props) -> Json {
            auto mod = factory(1, "", props, nullptr);
            // MainTemplateList carries toCheck; ExtraInputsIn[0].TemplateList carries golden
            mod->MainTemplateList = Json::array({
                Json{{"OCRResults", detOcr}}
            });
            ModuleChannel extra;
            extra.TemplateList = Json::array({
                Json{{"OCRResults", goldenOcr}}
            });
            mod->ExtraInputsIn.push_back(std::move(extra));
            mod->Process(std::vector<ModuleImage>{}, Json::array());
            const bool ok = mod->ScalarOutputsByName.count("ok") > 0 && mod->ScalarOutputsByName.at("ok").get<bool>();
            const std::string detailStr = mod->ScalarOutputsByName.count("detail") > 0
                ? mod->ScalarOutputsByName.at("detail").get<std::string>()
                : "{}";
            return Json{
                {"ok", ok},
                {"detail", Json::parse(detailStr)}
            };
        };

        // 1. ignore_categories: 黄金模板含屏蔽项，检测含屏蔽项，保持 ocr_results 顺序与 Ignored 状态
        const Json goldenIgnore = Json::array({
            makeItem("OK", 0, 0),
            makeItem("NOTE", 20, 0),
            makeItem("PASS", 40, 0)
        });
        const Json detIgnore = Json::array({
            makeItem("OK", 0, 0),
            makeItem(" LOGO ", 25, 5, 14, 12, 0.88),
            makeItem("PASS", 40, 0)
        });
        const Json ignoreRes = runCase(goldenIgnore, detIgnore, Json{
            {"check_position", true},
            {"ignore_categories", Json::array({"note", " logo "})}
        });
        const Json& ignoreDetail = ignoreRes.at("detail");
        check(ignoreRes.at("ok").get<bool>(), "cpp ignore_categories should match");
        check(ignoreDetail.at("matched").get<int>() == 2, "cpp matched count should exclude ignored");
        check(ignoreDetail.at("missed").get<int>() == 0, "cpp missed count should exclude ignored");
        check(ignoreDetail.at("over").get<int>() == 0, "cpp over count should exclude ignored");
        check(ignoreDetail.at("total_template").get<int>() == 2, "cpp total_template should exclude ignored");
        check(ignoreDetail.at("total_detection").get<int>() == 2, "cpp total_detection should exclude ignored");
        const Json& ocr = ignoreDetail.at("ocr_results");
        check(ocr.is_array() && ocr.size() == 3, "cpp ocr_results should preserve all valid items");
        check(ocr[0]["match_status"] == "Correct", "cpp item 0 status");
        check(ocr[1]["match_status"] == "Ignored", "cpp item 1 status");
        check(ocr[1]["text"] == " LOGO ", "cpp item 1 preserves original text");
        check(ocr[1]["x"] == 25 && ocr[1]["y"] == 5 && ocr[1]["width"] == 14 && ocr[1]["height"] == 12, "cpp item 1 geometry");
        check(ocr[2]["match_status"] == "Correct", "cpp item 2 status");

        // 2. 屏蔽判断不做 OCR 字符归一：屏蔽 O 不屏蔽 0
        const Json blockO = runCase(
            Json::array({makeItem("0", 0, 0)}),
            Json::array({makeItem("O", 0, 0), makeItem("0", 0, 0)}),
            Json{{"ignore_categories", "O"}}
        );
        check(blockO.at("ok").get<bool>(), "cpp blocking O must not block 0");
        check(blockO["detail"]["ocr_results"][0]["match_status"] == "Ignored", "cpp O should be Ignored");
        check(blockO["detail"]["ocr_results"][1]["match_status"] == "Correct", "cpp 0 should be Correct");

        // 3. char_mappings: UL -> UI 与覆盖基础映射 O -> D，多种格式
        const Json noMap = runCase(
            Json::array({makeItem("Ui", 0, 0)}),
            Json::array({makeItem("UL", 0, 0)}),
            Json::object()
        );
        check(!noMap.at("ok").get<bool>(), "cpp UL should not match Ui without char_mappings");

        const std::vector<Json> mapFormats = {
            Json::array({Json{{"from", "UL"}, {"to", "UI"}}}),
            Json::array({Json::array({"ul", "ui"})}),
            Json{{"UL", "UI"}},
            Json("UL->UI"),
            Json("ul ui")
        };
        for (const auto& fmt : mapFormats) {
            const Json mapped = runCase(
                Json::array({makeItem("Ui", 0, 0)}),
                Json::array({makeItem("UL", 0, 0)}),
                Json{{"char_mappings", fmt}}
            );
            check(mapped.at("ok").get<bool>(), "cpp char_mappings format failed: " + fmt.dump());
        }

        const Json overrideRes = runCase(
            Json::array({makeItem("DK", 0, 0), makeItem("MK2", 40, 0)}),
            Json::array({makeItem("OK", 0, 0), makeItem("MK-II", 40, 0)}),
            Json{{"char_mappings", "O->D\n- -> \nMKII=>MK2"}}
        );
        check(overrideRes.at("ok").get<bool>(), "cpp char_mappings should override O->0 with O->D");

        const Json noZero = runCase(
            Json::array({makeItem("0K", 0, 0)}),
            Json::array({makeItem("OK", 0, 0)}),
            Json{{"char_mappings", Json{{"O", "D"}}}}
        );
        check(!noZero.at("ok").get<bool>(), "cpp O->D should keep OK distinct from 0K");

        std::cout << "template match selftest passed" << std::endl;
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "template match selftest failed: " << ex.what() << std::endl;
        return 1;
    }
}
