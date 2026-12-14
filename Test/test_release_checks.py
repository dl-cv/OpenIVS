"""OpenIVS 发版验收脚本单元测试。"""

from __future__ import annotations

import json
import subprocess

import pytest
import run_release_checks as release
import verify_installed_release as vir


@pytest.mark.parametrize("name, required", [
    ("dlcvpro_infer_csharp", vir.CSHARP_REQUIRED),
    ("dlcvpro_infer_cpp", vir.CPP_REQUIRED),
])
def test_check_package_layout_validates_files_and_leaks(tmp_path, name, required):
    expected = {
        "dlcvpro_infer_csharp": ("C# 测试程序.exe", "AIModelRPC.exe", "DlcvCsharpApi.dll", "ImageViewer.dll", "OpenCvSharp.dll"),
        "dlcvpro_infer_cpp": ("C++ 测试程序.exe", "dlcv_infer_cpp.dll", "hasp_26146.ini"),
    }[name]
    assert set(required) == set(expected)
    folder = tmp_path / name
    folder.mkdir()
    for filename in expected:
        (folder / filename).write_bytes(b"ok")
    for filename in expected:
        (folder / filename).unlink()
        with pytest.raises(FileNotFoundError, match="缺少运行文件"):
            vir.check_package_layout(folder, required, name)
        (folder / filename).write_bytes(b"ok")
    vir.check_package_layout(folder, required, name)

    nested = folder / "nested"
    nested.mkdir()
    for suffix in (".py", ".pyw", ".pyc", ".PYO"):
        leak = nested / ("leak" + suffix)
        leak.touch()
        with pytest.raises(RuntimeError, match="Python 源码或字节码"):
            vir.check_package_layout(folder, required, name)
        leak.unlink()


def test_release_checks_report_timeout_without_launching_apps(tmp_path, monkeypatch):
    def time_out(cmd, **kwargs):
        raise subprocess.TimeoutExpired(cmd, kwargs["timeout"])

    monkeypatch.setattr(release.subprocess, "run", time_out)
    monkeypatch.setattr(release, "verify_installed_release", lambda *a, **kw: pytest.fail("应在超时后停止"))
    assert release.main(["--output", str(tmp_path)]) == 1
    report = json.loads(next(tmp_path.glob("*/results.json")).read_text(encoding="utf-8"))
    assert report["stages"][0]["exit_code"] == 124
    assert report["stages"][1]["passed"] is False


def test_release_checks_reject_source_output():
    with pytest.raises(SystemExit) as exc:
        release.main(["--output", str(release.ROOT / "bad-out")])
    assert exc.value.code == 2
