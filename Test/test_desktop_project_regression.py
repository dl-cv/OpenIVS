"""验证桌面程序回归脚本不会把错误结果计为通过。"""
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_desktop_project_regression as runner

FIXED_CASES = {
    "classification": ("狗", 0.9951171875),
    "segmentation": ("气球", 0.9892578125),
}


class DesktopRegressionTest(unittest.TestCase):
    def payload(self):
        return {"passed": True, "cases": [
            {"name": name, "passed": True, "count": 1, "categories": [case[0]], "scores": [case[1]], "release_check_passed": True, "render_check_passed": True}
            for name, case in FIXED_CASES.items()
        ]}

    def run_case(self, payload, code=0, screenshot="valid"):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            def execute(command, directory, work, timeout):
                work.mkdir(parents=True)
                (work / "result.json").write_text(json.dumps(payload, ensure_ascii=False), encoding="utf-8")
                for name in FIXED_CASES:
                    image = work / (name + ".png")
                    pixels = Image.new("RGB", (50, 40))
                    if screenshot != "blank":
                        pixels.paste("red", (10, 5, 35, 30))
                    pixels.save(image)
                    if screenshot == "truncated":
                        image.write_bytes(image.read_bytes()[:24])
                return code
            with patch.object(runner, "launch", side_effect=execute):
                return runner.run_wpf("OpenIVSWPF", root / "app.exe", root, root, root, 1)

    def test_valid_fixed_cases_pass(self):
        self.assertTrue(self.run_case(self.payload())["passed"])

    def test_invalid_screenshot_with_valid_size_is_rejected(self):
        for state in ("truncated", "blank"):
            with self.subTest(state=state):
                self.assertFalse(self.run_case(self.payload(), screenshot=state)["passed"])

    def test_flags_do_not_hide_wrong_results(self):
        for field, value in (("count", 1.0), ("count", True), ("categories", ["错误"]), ("scores", ["0.9951171875"]), ("scores", [float("nan")]), ("scores", [0.1])):
            payload = self.payload()
            payload["cases"][0][field] = value
            self.assertFalse(self.run_case(payload)["passed"], field)

    def test_missing_case_and_failed_stage_are_rejected(self):
        payload = self.payload()
        payload["cases"].pop()
        self.assertFalse(self.run_case(payload)["passed"])
        for flag in ("passed", "release_check_passed", "render_check_passed"):
            payload = self.payload()
            payload["cases"][0][flag] = False
            self.assertFalse(self.run_case(payload)["passed"], flag)

    def test_nonzero_exit_is_not_success(self):
        self.assertFalse(self.run_case(self.payload(), code=3)["passed"])


if __name__ == "__main__":
    unittest.main()
