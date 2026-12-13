import json
import tempfile
import unittest
from pathlib import Path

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

    def test_mask_difference_after_first_block_reports_sample_and_offset(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            prefix = bytes(1024 * 1024)
            for name, last in (("left", b"\x01"), ("right", b"\x02")):
                (root / (name + ".bin")).write_bytes(prefix + last)
                obj = {"mask": {"file": name + ".bin", "pixel_count": len(prefix) + 1}}
                report = {"parameters": {}, "sample_results": [{"results": []}, {"results": [obj]}]}
                (root / (name + ".json")).write_text(json.dumps(report), encoding="utf-8")
            result = compare_reports(root / "left.json", root / "right.json")
            self.assertFalse(result["equal"])
            self.assertEqual(["mask(1, 0): 字节1048576不同"], result["differences"])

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
