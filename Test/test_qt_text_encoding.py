import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]

QT_DEMO_FILES = (
    "dlcv_infer_cpp_qt_demo/ImageViewerWidget.cpp",
    "dlcv_infer_cpp_qt_demo/MainWindow.cpp",
    "dlcv_infer_cpp_qt_demo/main.cpp",
    "dlcv_infer_cpp_qt_demo2/MainWindow.cpp",
    "dlcv_infer_cpp_qt_demo2/main.cpp",
    "dlcv_infer_cpp_qt_demo3/MainWindow.cpp",
    "dlcv_infer_cpp_qt_demo4/MainWindow.cpp",
    "dlcv_infer_cpp_qt_demo4/main.cpp",
    "dlcv_infer_c_qt_demo/ImageViewerWidget.cpp",
    "dlcv_infer_c_qt_demo/MainWindow.cpp",
    "dlcv_infer_c_qt_demo/CliRunner.cpp",
)

FORBIDDEN_PATTERNS = (
    "QString::fromLocal8Bit(ex.what())",
    "QString::fromLocal8Bit(e.what())",
    "QString::fromLocal8Bit(error)",
    "QString::fromLocal8Bit(resultMessage(",
    "QString::fromLocal8Bit(obj.categoryName",
    "QString::fromLocal8Bit(object.categoryName",
    "cv::imread(imagePath_.toLocal8Bit()",
)


class QtTextEncodingSourceTest(unittest.TestCase):
    def test_qt_demos_do_not_use_forbidden_local8bit_conversions(self):
        for rel_path in QT_DEMO_FILES:
            source = (ROOT / rel_path).read_text(encoding="utf-8-sig")
            for pattern in FORBIDDEN_PATTERNS:
                with self.subTest(file=rel_path, pattern=pattern):
                    self.assertNotIn(pattern, source)

    def test_qt_demo2_main_uses_utf8_cli_output(self):
        source = (ROOT / "dlcv_infer_cpp_qt_demo2/main.cpp").read_text(encoding="utf-8-sig")
        self.assertNotIn("modelPath.toLocal8Bit()", source)
        self.assertNotIn("<< argv[2]", source)
        self.assertNotIn("<< argv[3]", source)
        self.assertNotIn("<< argv[4]", source)
        self.assertIn("CommandLineToArgvW", source)
        self.assertIn("modelPath.toUtf8().constData()", source)
        self.assertIn("dlcv_qt_encoding::decodeUtf8OrLocal8Bit(ex.what()).toUtf8().constData()", source)

    def test_shared_encoding_header_avoids_dlcv_infer_dependency(self):
        header = (ROOT / "dlcv_infer_cpp_qt_demo/QtTextEncoding.h").read_text(encoding="utf-8-sig")
        self.assertNotIn("dlcv_infer.h", header)
        self.assertNotIn("dlcv_infer::", header)
        self.assertIn("MB_ERR_INVALID_CHARS", header)
        self.assertIn("936u", header)


class QtDemo2CliEncodingTest(unittest.TestCase):
    @staticmethod
    def _demo2_exe() -> str:
        exe = os.environ.get("DLCV_QT_DEMO2_EXE", "").strip()
        if not exe:
            raise unittest.SkipTest("未设置 DLCV_QT_DEMO2_EXE，跳过实机 CLI 编码校验")
        if not Path(exe).is_file():
            raise AssertionError(f"DLCV_QT_DEMO2_EXE 不存在: {exe}")
        return exe

    def test_missing_chinese_model_path_outputs_valid_utf8(self):
        exe = self._demo2_exe()
        missing_name = "不存在的中文模型_测试.dvt"
        proc = subprocess.run(
            [exe, "--load-three-models", missing_name, "b.dvt", "c.dvt"],
            capture_output=True,
            timeout=30,
        )
        self.assertEqual(proc.returncode, 1)
        stderr_text = proc.stderr.decode("utf-8", errors="strict")
        self.assertNotIn("\ufffd", stderr_text)
        self.assertIn("元件提取模型文件不存在:", stderr_text)
        self.assertIn(missing_name, stderr_text)

    def test_invalid_chinese_model_file_outputs_valid_utf8(self):
        exe = self._demo2_exe()
        with tempfile.TemporaryDirectory(prefix="qt_demo2_utf8_") as tmp:
            invalid_name = "损坏中文模型_测试.dvt"
            invalid_path = Path(tmp) / invalid_name
            invalid_path.write_bytes(b"invalid model payload")
            proc = subprocess.run(
                [exe, "--load-three-models", str(invalid_path), str(invalid_path), str(invalid_path)],
                capture_output=True,
                timeout=30,
            )
        self.assertEqual(proc.returncode, 2)
        stdout_text = proc.stdout.decode("utf-8", errors="strict")
        stderr_text = proc.stderr.decode("utf-8", errors="strict")
        self.assertNotIn("\ufffd", stdout_text)
        self.assertNotIn("\ufffd", stderr_text)
        self.assertIn("开始加载元件提取模型:", stdout_text)
        self.assertIn(invalid_name, stdout_text)
        self.assertIn("加载失败:", stderr_text)
        self.assertIn("模型文件可能已损坏或不完整", stderr_text)
        self.assertIn(invalid_name, stderr_text)


class QtDemo4CliEncodingTest(unittest.TestCase):
    @staticmethod
    def _demo4_exe() -> str:
        exe = os.environ.get("DLCV_QT_DEMO4_EXE", "").strip()
        if not exe:
            raise unittest.SkipTest("未设置 DLCV_QT_DEMO4_EXE，跳过实机 CLI 编码校验")
        if not Path(exe).is_file():
            raise AssertionError(f"DLCV_QT_DEMO4_EXE 不存在: {exe}")
        return exe

    def test_help_outputs_valid_utf8(self):
        exe = self._demo4_exe()
        proc = subprocess.run([exe, "--help"], capture_output=True, timeout=30)
        self.assertEqual(proc.returncode, 0)
        stdout_text = proc.stdout.decode("utf-8", errors="strict")
        self.assertNotIn("\ufffd", stdout_text)
        self.assertIn("C++测试程序4.exe --load-two-models", stdout_text)
        self.assertIn("<元件检测模型>", stdout_text)
        self.assertIn("<元件识别模型>", stdout_text)

    def test_missing_chinese_model_path_outputs_valid_utf8(self):
        exe = self._demo4_exe()
        missing_name = "不存在的中文模型_测试.dvt"
        proc = subprocess.run(
            [exe, "--load-two-models", missing_name, "b.dvt"],
            capture_output=True,
            timeout=30,
        )
        self.assertEqual(proc.returncode, 1)
        stderr_text = proc.stderr.decode("utf-8", errors="strict")
        self.assertNotIn("\ufffd", stderr_text)
        self.assertIn("元件检测模型文件不存在:", stderr_text)
        self.assertIn(missing_name, stderr_text)

    def test_invalid_chinese_model_file_outputs_valid_utf8(self):
        exe = self._demo4_exe()
        with tempfile.TemporaryDirectory(prefix="qt_demo4_utf8_") as tmp:
            invalid_name = "损坏中文模型_测试.dvt"
            invalid_path = Path(tmp) / invalid_name
            invalid_path.write_bytes(b"invalid model payload")
            proc = subprocess.run(
                [exe, "--load-two-models", str(invalid_path), str(invalid_path)],
                capture_output=True,
                timeout=30,
            )
        self.assertEqual(proc.returncode, 2)
        stdout_text = proc.stdout.decode("utf-8", errors="strict")
        stderr_text = proc.stderr.decode("utf-8", errors="strict")
        self.assertNotIn("\ufffd", stdout_text)
        self.assertNotIn("\ufffd", stderr_text)
        self.assertIn("开始加载元件检测模型:", stdout_text)
        self.assertIn(invalid_name, stdout_text)
        self.assertIn("加载失败:", stderr_text)
        self.assertIn("模型文件可能已损坏或不完整", stderr_text)
        self.assertIn(invalid_name, stderr_text)


if __name__ == "__main__":
    unittest.main()
