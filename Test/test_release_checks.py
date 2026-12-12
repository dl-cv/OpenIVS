"""OpenIVS 发版验收脚本单元测试。"""

from __future__ import annotations

import pytest

import run_release_checks as release
import verify_installed_release as vir


def test_check_package_layout_validates_files_and_leaks(tmp_path):
    cs_dir = tmp_path / "dlcvpro_infer_csharp"
    cs_dir.mkdir()
    with pytest.raises(FileNotFoundError, match="缺少运行文件"):
        vir.check_package_layout(cs_dir, vir.CSHARP_REQUIRED, "dlcvpro_infer_csharp")

    for name in vir.CSHARP_REQUIRED:
        (cs_dir / name).write_bytes(b"ok")
    vir.check_package_layout(cs_dir, vir.CSHARP_REQUIRED, "dlcvpro_infer_csharp")

    (cs_dir / "leak.py").write_text("x = 1", encoding="utf-8")
    with pytest.raises(RuntimeError, match="Python 源码或字节码"):
        vir.check_package_layout(cs_dir, vir.CSHARP_REQUIRED, "dlcvpro_infer_csharp")


def test_release_checks_reject_source_output():
    with pytest.raises(SystemExit) as exc:
        release.main(["--output", str(release.ROOT / "bad-out")])
    assert exc.value.code == 2
