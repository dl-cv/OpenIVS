"""检查小图清单、同一模型复用和失败报告。"""

import json
from pathlib import Path
from unittest.mock import Mock

import pytest
import run_aoi_regression as aoi
from dlcv_infer_c_dll_test import test_all_models as sdk


def load_cases():
    config, errors = aoi.qt._load_config(aoi.qt.CASES_PATH)
    assert not errors
    return config, {c["image"]: c for c in config["inference_cases"] if c["id"] in aoi.qt.AOI_IMAGES}


def sample(case):
    expected = case["expected"]
    return [{"category_id": i, "category_name": name, "bbox": box, "score": score}
            for i, name, box, score in zip(expected["category_ids"], expected["categories"],
                                          expected["bboxes"], expected["scores"], strict=True)]


def test_all_three_small_images_use_one_model_even_when_middle_image_fails(monkeypatch, tmp_path):
    config, inputs = load_cases()
    api = Mock()
    api.library.dlcv_infer_cpp_load_model_c.return_value = 9
    api.library.dlcv_infer_cpp_free_model_c.return_value = 0

    def predict(instance, index, model, image, params, row):
        assert instance is api and index == 9
        assert json.loads(params) == {"threshold": 0.5, "with_mask": True, "batch_size": 1}
        if image.name == "AOI-2.jpg":
            raise sdk.TestFailure("图片读取", "图片损坏")
        objects = sample(inputs[image.name])
        row.update(统一预测=[objects[::-1]], 目标数=len(objects))

    monkeypatch.setattr(sdk, "predict_image", predict)
    results = aoi.check_images(api, config, tmp_path, 0)
    assert [(r["image"], r["count"], r["passed"]) for r in results] == [
        ("AOI-1.jpg", 14, True), ("AOI-2.jpg", None, False), ("AOI-3.jpg", 10, True)]
    assert results[1]["errors"] == ["图片损坏"]
    api.library.dlcv_infer_cpp_load_model_c.assert_called_once_with(str(tmp_path / aoi.qt.AOI_MODEL).encode(), 0)
    api.library.dlcv_infer_cpp_free_model_c.assert_called_once_with(9)


def test_replacing_a_resistor_with_a_diode_fails_at_unchanged_count():
    config, inputs = load_cases()
    case = inputs["AOI-3.jpg"]
    objects = sample(case)
    next(obj for obj in objects if obj["category_name"] == "0402电阻0")["category_name"] = "二极管90"
    assert not aoi.compare_case(case, objects, config["score_tolerance"])["equal"]


def test_individual_score_limit_applies_to_aoi_targets():
    config, inputs = load_cases()
    case = inputs["AOI-1.jpg"]
    objects = sample(case)
    objects[0]["score"] -= 5e-7
    assert aoi.compare_case(case, objects, config["score_tolerance"])["equal"]
    case["score_tolerance"] = 1e-8
    assert not aoi.compare_case(case, objects, config["score_tolerance"])["equal"]


@pytest.mark.parametrize("field", ["model", "image", "category_ids", "bboxes"])
def test_aoi_mapping_and_baseline_lengths_are_required(field):
    config, inputs = load_cases()
    case = inputs["AOI-2.jpg"]
    if field in ("model", "image"):
        case[field] = "other"
    else:
        case["expected"][field].pop()
    assert aoi.qt._validate_config(config)


def test_invalid_library_reports_failure_without_changing_cwd(tmp_path):
    output = tmp_path / "report.json"
    original = Path.cwd()
    code = aoi.main(["--model-root", str(tmp_path), "--dll", str(tmp_path / "missing.dll"), "--output", str(output)])
    assert code == 1 and Path.cwd() == original
    report = json.loads(output.read_text(encoding="utf-8"))
    assert report["passed"] is False and report["cases"] == []
    assert "missing.dll" in report["errors"][0]


def test_report_cannot_replace_sample_images_or_models(tmp_path):
    for name in ("AOI-1.jpg", aoi.qt.AOI_MODEL, "sdk.dll"):
        source = tmp_path / name
        source.write_bytes(b"original")
        with pytest.raises(SystemExit) as error:
            aoi.main(["--model-root", str(tmp_path), "--output", str(source)])
        assert error.value.code == 2 and source.read_bytes() == b"original"
