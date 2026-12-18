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
        const Json wide{{"position_tolerance_x", 1000}, {"position_tolerance_y", 1000}};
        const Json row = Json::array({item("A", 0, 0), item("A", 800, 0), item("A", 1600, 0)});
        for (int i = 0; i < 3; ++i) {
            const Json shuffled = Json::array({row[(i+1)%3], row[(i+2)%3], row[i]});
            check(run(row, shuffled, wide)["detail"]["matched"] == 3, "permuted wide tolerance");
        }
        const Json exact{{"position_tolerance_x", 0}, {"position_tolerance_y", 0}};
        const Json radius{{"position_tolerance_x", 4}, {"position_tolerance_y", 0}};
        auto boxes = [&](int a, int b) { return Json::array({item("A", a, 0), item("A", b, 0)}); };
        // The closest edge (4,5) blocks the only candidate for 9.
        const auto cardinality = run(boxes(4,9), boxes(5,0), radius);
        for (const auto& o : cardinality["detail"]["ocr_results"])
            check(o["match_status"] == "Correct", "maximum cardinality before distance");
        check(run(Json::array({item("A", 4, 0)}), boxes(0,5), radius)["detail"]["ocr_results"][1]["match_status"] == "Correct", "minimum distance");
        const auto deviations = run(boxes(9,18), boxes(10,1), exact);
        check(deviations["ok"] == true && deviations["detail"]["matched"] == 2, "overlap cardinality");
        for (const auto& o : deviations["detail"]["ocr_results"])
            check(o["match_status"] == "PositionDeviation", "overlap status");
        const auto one = Json::array({item("A", 9, 0)});
        check(run(one, boxes(1,10), exact)["detail"]["ocr_results"][1]["match_status"] == "PositionDeviation", "maximum IoU");
        check(run(one, Json::array({item("A", 19, 0)}), exact)["ok"] == false, "touching is not overlap");
        check(run(one, boxes(9,9), exact)["detail"]["over"] == 1, "duplicate boxes");
        check(run(one, boxes(80,40), Json{{"check_position", false}})["detail"]["ocr_results"][1]["match_status"] == "Correct", "counts only");
        check(run(one, Json::array({item(" a ", 900, 0)}), Json{{"count_priority", true}})["ok"] == true, "category priority");
        check(run(Json::array({item("O", 0, 0)}), Json::array({item("0", 0, 0)}), Json{{"count_priority", true}})["ok"] == false, "exact fallback");
        auto odd = item("A", 9, 0);
        odd["width"] = 11;
        check(run(one, Json::array({odd}), exact)["detail"]["ocr_results"][0]["match_status"] == "PositionDeviation", "half pixel");
        check(run(Json::array(), Json::array(), exact)["ok"] == true, "empty");
        check(run(Json::array({item("Hz", 0, 0)}), Json::array({item("HZ", 0, 0)}), exact)["ok"] == true, "case insensitive");
        auto builder = ModuleRegistry::Get("features/template_from_results")(2, "", Json::object(), nullptr);
        auto sample = [](double score) {
            return Json{{"category_name","A"}, {"bbox", Json::array({1,2,10,10})}, {"score", score}};
        };
        Json first{{"type","local"}, {"sample_results", Json::array({sample(.2), sample(.8)})}};
        Json second{{"type","local"}, {"sample_results", Json::array({sample(.9)})}};
        for (auto entries : {Json::array({first,second}), Json::array({second,first})}) {
            auto items = builder->Process({}, entries).TemplateList.at(0).at("OCRResults");
            check(items.size() == 2 && run(one, items, wide)["detail"]["total_detection"] == 1, "branch duplicates");
        }
        bool rejected = false;
        try { run(one, one, Json{{"position_tolerance_x", -1}}); }
        catch (const std::invalid_argument&) { rejected = true; }
        check(rejected, "negative tolerance");
        std::cout << "template match selftest passed" << std::endl;
        return 0;
    } catch (const std::exception& ex) { std::cerr << "template match selftest failed: " << ex.what() << std::endl; return 1; }
}
