import json
from pathlib import Path
import tempfile
import unittest

from Test.compare_export_results import compare_reports


class CompareExportResultsTest(unittest.TestCase):
    def test_fields_and_full_mask_bytes(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            report = {"parameters": {"threshold": 0.5}, "sample_results": [{"results": [{
                "bbox": [1, 2, 3, 4], "category_id": 1, "score": 0.9,
                "mask": {"file": "a.bin", "pixel_count": 3, "width": 3, "height": 1}}]}]}
            (root / "a.bin").write_bytes(bytes([0, 127, 255]))
            (root / "b.bin").write_bytes(bytes([0, 127, 255]))
            (root / "a.json").write_text(json.dumps(report), encoding="utf-8")
            report["sample_results"][0]["results"][0]["mask"]["file"] = "b.bin"
            (root / "b.json").write_text(json.dumps(report), encoding="utf-8")
            self.assertTrue(compare_reports(root / "a.json", root / "b.json")["equal"])
            (root / "b.bin").write_bytes(bytes([0, 126, 255]))
            result = compare_reports(root / "a.json", root / "b.json")
            self.assertFalse(result["equal"])
            self.assertIn("字节1不同", result["differences"][0])
            (root / "b.bin").write_bytes(bytes([0, 127, 255]))
            report["sample_results"][0]["results"][0]["bbox"][2] = 5
            (root / "b.json").write_text(json.dumps(report), encoding="utf-8")
            self.assertFalse(compare_reports(root / "a.json", root / "b.json")["equal"])

    def test_report_byte_count_must_match(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "a.bin").write_bytes(b"a")
            report = {"parameters": {}, "sample_results": [{"results": [{
                "mask": {"file": "a.bin", "pixel_count": 2}}]}]}
            path = root / "a.json"
            path.write_text(json.dumps(report), encoding="utf-8")
            with self.assertRaises(ValueError):
                compare_reports(path, path)
