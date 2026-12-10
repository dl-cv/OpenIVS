#pragma once
#include <iostream>
#include <stdexcept>
#include "flow/ModuleRegistry.h"

static int RunTemplateMatchSelfTest() {
    using namespace dlcv_infer::flow;
    try {
        auto check = [](bool ok, const std::string& msg) { if (!ok) throw std::runtime_error(msg); };
        auto factory = ModuleRegistry::Get("features/template_match");
        check(static_cast<bool>(factory), "features/template_match not registered");
        auto item = [](const std::string& t, int x, int y) { return Json{{"text", t}, {"x", x}, {"y", y}, {"width", 10}, {"height", 10}, {"confidence", 0.99}}; };
        auto run = [&](const Json& g, const Json& d, const Json& p) {
            auto mod = factory(1, "", p, nullptr);
            mod->MainTemplateList = Json::array({Json{{"OCRResults", d}}});
            ModuleChannel extra; extra.TemplateList = Json::array({Json{{"OCRResults", g}}});
            mod->ExtraInputsIn.push_back(std::move(extra));
            mod->Process({}, Json::array());
            return Json{{"ok", mod->ScalarOutputsByName.at("ok").get<bool>()}, {"detail", Json::parse(mod->ScalarOutputsByName.at("detail").get<std::string>())}};
        };
        const Json ig = run(Json::array({item("OK", 0, 0), item("NOTE", 20, 0), item("PASS", 40, 0)}),
            Json::array({item("OK", 0, 0), item(" LOGO ", 25, 5), item("PASS", 40, 0)}), Json{{"ignore_categories", Json::array({"note", " logo "})}});
        check(ig.at("ok").get<bool>() && ig["detail"]["matched"] == 2 && ig["detail"]["over"] == 0 && ig["detail"]["ocr_results"][1]["match_status"] == "Correct", "cpp ignore");
        const Json blockO = run(Json::array({item("0", 0, 0)}), Json::array({item("O", 0, 0), item("0", 0, 0)}), Json{{"ignore_categories", "O"}});
        check(blockO.at("ok").get<bool>() && blockO["detail"]["ocr_results"][0]["match_status"] == "Correct", "cpp O vs 0");
        check(run(Json::array({item("Ui", 0, 0)}), Json::array({item("Ul", 0, 0)}), Json::object()).at("ok").get<bool>(), "cpp Ul built-in match");
        check(!run(Json::array({item("Ui", 0, 0)}), Json::array({item("Vi", 0, 0)}), Json::object()).at("ok").get<bool>(), "cpp Vi mismatch");
        for (const auto& fmt : {Json{{"Vi", "Ui"}}, Json("{\"Vi\":\"Ui\"}"), Json::array({Json{{"from", "Vi"}, {"to", "Ui"}}})})
            check(run(Json::array({item("Ui", 0, 0)}), Json::array({item("Vi", 0, 0)}), Json{{"char_mappings", fmt}}).at("ok").get<bool>(), "cpp map");
        check(run(Json::array({item("DK", 0, 0)}), Json::array({item("OK", 0, 0)}), Json{{"char_mappings", Json{{"O", "D"}}}}).at("ok").get<bool>(), "cpp O->D");
        check(!run(Json::array({item("0K", 0, 0)}), Json::array({item("OK", 0, 0)}), Json{{"char_mappings", Json{{"O", "D"}}}}).at("ok").get<bool>(), "cpp O->D vs 0K");
        std::cout << "template match selftest passed" << std::endl;
        return 0;
    } catch (const std::exception& ex) { std::cerr << "template match selftest failed: " << ex.what() << std::endl; return 1; }
}
