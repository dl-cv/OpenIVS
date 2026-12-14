"""使用实际 C++ Qt 程序检查界面验证入口。"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import tempfile
import unittest
from collections import Counter
from pathlib import Path

import run_aoi_regression as aoi

EXE = MODEL = IMAGE = None


class QtUiTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if EXE is None:
            raise unittest.SkipTest("通过 --exe、--model、--image 指定实际验证材料")
        config, errors = aoi.qt._load_config(aoi.qt.CASES_PATH)
        if errors:
            raise ValueError(errors)
        cls.tolerance = config["score_tolerance"]
        cls.case = next((c for c in config["inference_cases"]
                         if c["id"] in aoi.qt.AOI_IMAGES and (c["model"], c["image"]) == (MODEL.name, IMAGE.name)), None)
        if cls.case is None:
            raise ValueError("界面验证需要元件提取模型及三张小图之一")
        qt_dir = os.environ.get("Qt6_DIR")
        if not qt_dir:
            raise RuntimeError("界面验证需要已配置的 Qt6_DIR 环境变量")
        cls.qt_plugins = Path(qt_dir).parents[1] / "plugins"
        if not (cls.qt_plugins / "platforms" / "qoffscreen.dll").is_file():
            raise RuntimeError("Qt 安装目录缺少无界面验证所需的 qoffscreen.dll")

    def run_case(self, extra, expected_exit, *, output=True):
        with tempfile.TemporaryDirectory(prefix="dlcv-qt-ui-") as directory:
            result_path = Path(directory) / "result.json"
            command = [str(EXE), "ui-test", "--model", str(MODEL), "--image", str(IMAGE)]
            if output:
                command += ["--output", str(result_path)]
            command += extra
            env = os.environ.copy()
            env["QT_QPA_PLATFORM"] = "offscreen"
            env["QT_PLUGIN_PATH"] = str(self.qt_plugins)
            env["QT_QPA_PLATFORM_PLUGIN_PATH"] = str(self.qt_plugins / "platforms")
            process = subprocess.run(command, cwd=directory, env=env,
                capture_output=True, timeout=90, check=False)
            self.assertEqual(process.returncode, expected_exit, process.stderr.decode("utf-8", "replace"))
            return json.loads(result_path.read_text(encoding="utf-8")) if result_path.exists() else None

    def test_output_is_required(self):
        self.assertIsNone(self.run_case([], 2, output=False))

    def test_font_range_is_checked(self):
        self.assertIsNone(self.run_case(["--label-font-scale", "0.2"], 2))

    def test_duplicate_view_is_rejected(self):
        self.assertIsNone(self.run_case(["--result-view", "json", "--result-view", "summary"], 2))

    def test_missing_device_has_no_dialog(self):
        result = self.run_case(["--device", "999"], 1)
        self.assertFalse(result["passed"])
        self.assertIn("指定设备不可用", result["error"])

    def test_aoi_summary(self):
        result = self.run_case(["--label-font-scale", "0.5"], 0)
        self.assertTrue(result["passed"])
        expected = self.case["expected"]
        self.assertEqual(result["object_count"], expected["count"])
        self.assertEqual(Counter(result["categories"]), Counter(expected["categories"]))
        self.assertAlmostEqual(result["label_font_scale"], 0.5)
        self.assertIn(f"推理结果: {expected['count']}个", result["result_text"])
        self.assertGreater(result["input_width"], 0)
        self.assertGreater(result["input_height"], 0)

    def test_release_model_view(self):
        result = self.run_case(["--result-view", "release"], 0)
        self.assertFalse(result["model_loaded"])
        self.assertEqual(result["result_text"], "模型已释放")

    def test_aoi_model_info_view(self):
        result = self.run_case(["--result-view", "model"], 0)
        self.assertTrue(result["passed"])
        self.assertIsInstance(result["result_json"], dict)
        self.assertIn("input_shapes", result["result_json"])
        self.assertIn("task_type", result["result_json"])

    def test_aoi_json_view(self):
        result = self.run_case(["--result-view", "json"], 0)
        self.assertTrue(result["passed"])
        self.assertEqual(result["object_count"], self.case["expected"]["count"])
        objects = result["result_json"]
        self.assertEqual(json.loads(result["result_text"]), objects)
        for item in objects:
            self.assertIs(item["with_mask"], False)
            item.pop("mask", None)
        comparison = aoi.compare_case(self.case, objects, self.tolerance)
        self.assertTrue(comparison["equal"], comparison["differences"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--model", type=Path, required=True)
    parser.add_argument("--image", type=Path, required=True)
    arguments, remaining = parser.parse_known_args()
    EXE = arguments.exe.resolve()
    MODEL = arguments.model.resolve()
    IMAGE = arguments.image.resolve()
    unittest.main(argv=[__file__, *remaining])
