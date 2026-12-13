"""检查 C++ 控制台示例仅通过显式参数读取推理输入。"""
import json
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

import run_qt_demo_regression as qt

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "Test" / "dlcv_infer_cpp_cli" / "main.cpp"


class CliSourceTest(unittest.TestCase):
    def test_default_test_list_is_preserved(self):
        source = SOURCE.read_text(encoding="utf-8")
        self.assertIn('const std::string ModelRoot = R"(Y:\\测试模型)";', source)
        cases = re.search(r"const std::vector<InferCase> DefaultCases = \{(.*?)\n\};", source, re.DOTALL)
        self.assertIsNotNone(cases)
        inputs = re.findall(r'\{ "([^"]+)", "([^"]+)" \}', cases.group(1))
        self.assertIn(("AOI-旋转框检测_PLUS_s.dvt", "AOI-旋转框测试.jpg"), inputs)
        self.assertIn(("AOI-元件提取_PLUS_s.dvst", "AOI-1.jpg"), inputs)
        self.assertEqual({"分类", "实例分割", "语义分割", "目标检测", "OCR", "旋转框检测", "元件提取"},
                         {model.split("_")[0].split("-")[-1] for model, _ in inputs})
        self.assertEqual(len(inputs), len(set(inputs)))
        self.assertIn("return RunDefaultCases(opt.DeviceId);", source)
        self.assertNotIn("GetModuleFileName", source)

    def test_help_precedes_runtime_initialization(self):
        main = SOURCE.read_text(encoding="utf-8").split("int main(", 1)[1]
        self.assertLess(main.index("return 0;"), main.index("ProcessModelCleanup"))
        self.assertLess(main.index("return 0;"), main.index("KeepMaxClock"))


    def test_benchmark_compares_generic_extensions_in_cpp_and_c(self):
        cpp = SOURCE.read_text(encoding="utf-8-sig")
        c = (ROOT / "dlcv_infer_c_demo/main.cpp").read_text(encoding="utf-8-sig")
        self.assertIn("ExtraInfoEquals(candidateObject.extraInfo, baselineObject.extraInfo", cpp)
        self.assertIn("target.extraInfo = nlohmann::json::parse(source.extra_info)", c)
        self.assertIn("ExtraInfoEquals(expected.extraInfo, actual.extraInfo", c)
        self.assertIn('std::cout << "，extra_info=" << object.extra_info;', c)
        for text in (cpp, c):
            for field in ("withMean", "foregroundMean", "backgroundMean", "withMedian", "foregroundMedian", "backgroundMedian",
                          "with_mean", "foreground_mean", "background_mean"):
                self.assertNotIn("object." + field, text)




@unittest.skipUnless(os.environ.get("DLCV_CPP_DLL_DEMO_EXE"), "未指定实际 EXE")
class CliExecutableTest(unittest.TestCase):
    def run_cli(self, args, expected):
        exe = Path(os.environ["DLCV_CPP_DLL_DEMO_EXE"]).resolve(strict=True)
        with tempfile.TemporaryDirectory(prefix="cpp_cli_test_") as directory:
            result = subprocess.run(
                [str(exe), *args], cwd=directory,
                capture_output=True, timeout=30, check=False,
            )
            self.assertEqual(result.returncode, expected)
            output = (result.stdout + result.stderr).decode("gb18030", errors="strict")
            self.assertIn("用法", output)
            self.assertNotIn(str(exe.parent), output)
            self.assertEqual(list(Path(directory).iterdir()), [])
            return output

    @unittest.skipUnless(os.environ.get("DLCV_CPP_DLL_DEMO_MODEL_ROOT"), "未指定推理测试数据目录")
    def test_no_arguments_runs_default_cases(self):
        source = SOURCE.read_text(encoding="utf-8")
        data = Path(re.search(r'ModelRoot = R"\((.*?)\)";', source).group(1))
        cases = re.search(r"DefaultCases = \{(.*?)\n\};", source, re.DOTALL).group(1)
        inputs = re.findall(r'\{ "([^"]+)", "([^"]+)" \}', cases)
        expected = sum((data / model).is_file() and (data / image).is_file() for model, image in inputs)
        self.assertGreater(expected, 0, "默认测试目录没有可用输入")
        exe = Path(os.environ["DLCV_CPP_DLL_DEMO_EXE"]).resolve(strict=True)
        with tempfile.TemporaryDirectory(prefix="cpp_default_test_") as directory:
            result = subprocess.run([str(exe)], cwd=directory, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=180, check=False)
            self.assertEqual(result.returncode, 0)
            summary = [line.decode("gb18030", errors="strict") for line in result.stdout.splitlines()
                       if line.startswith("| 汇总 |".encode("gb18030"))]
            self.assertEqual(len(summary), 1)
            self.assertIn(f"总数={expected}", summary[0])
            self.assertIn(f"成功={expected}", summary[0])
            self.assertIn("失败=0", summary[0])

    def test_help_aliases(self):
        for alias in ("-h", "--help", "help"):
            with self.subTest(alias=alias):
                self.run_cli([alias], 0)

    @unittest.skipUnless(os.environ.get("DLCV_CPP_DLL_DEMO_MODEL_ROOT"), "未指定推理测试数据目录")
    def test_explicit_inference(self):
        exe = Path(os.environ["DLCV_CPP_DLL_DEMO_EXE"]).resolve(strict=True)
        data = Path(os.environ["DLCV_CPP_DLL_DEMO_MODEL_ROOT"])
        config = json.loads((ROOT / "Test" / "qt_demo_regression_cases.json").read_text(encoding="utf-8"))
        cases = [case for case in config["inference_cases"]
                 if case["id"] in ("classification_dvt", "segmentation_dvt", "flow_dvst")]
        self.assertEqual(len(cases), 3)
        fixtures = qt._fixtures({"inference_cases": cases}, data)
        with tempfile.TemporaryDirectory(prefix="cpp_cli_infer_") as directory:
            for original in cases:
                case = qt.case_for_inputs(original, fixtures)
                model, image = data / case["model"], data / case["image"]
                self.assertTrue(model.is_file() and image.is_file(), "缺少测试输入")
                for mode in ("case", "pair"):
                    with self.subTest(case=case["id"], mode=mode):
                        args = (["--case", str(model), str(image)] if mode == "case" else
                                ["--model", str(model), "--image", str(image)])
                        result = subprocess.run([str(exe), *args], cwd=directory,
                                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                                timeout=120, check=False)
                        self.assertEqual(result.returncode, 0)
                        # 示例按 .936 编译，API 类别转为 GBK；仅解析示例结果摘要，其他运行库日志不参与判断。
                        lines = [line.decode("gb18030", errors="strict")
                                 for line in result.stdout.splitlines()
                                 if line.startswith("结果数量:".encode("gb18030"))
                                 or re.match(rb"  #\d+ ", line)]
                        counts = [line for line in lines if line.startswith("结果数量:")]
                        self.assertEqual(counts, [f"结果数量: {case['expected']['count']}"])
                        rows = [re.search(r"类别=(.*?) 分数=([0-9.]+)", line).groups()
                                for line in lines if line.startswith("  #")]
                        self.assertEqual(len(rows), case["expected"]["count"])
                        self.assertEqual([row[0] for row in rows], case["expected"]["categories"])
                        for row, score in zip(rows, case["expected"]["scores"], strict=True):
                            self.assertAlmostEqual(float(row[1]), score, delta=0.00005)

    def test_missing_inputs(self):
        cases = [
            ["--device", "invalid"], ["--pressure"], ["--case"],
            ["--case", "model.dvst"], ["--model", "model.dvst"],
            ["--image", "image.png"],
            ["--case", "model.dvst", "image.png", "--model", "other.dvst"],
        ]
        for args in cases:
            with self.subTest(args=args):
                self.run_cli(args, 1)


if __name__ == "__main__":
    unittest.main()
