"""运行 OpenIVS 发版前结构检查与安装版 C#/C++ 包验收入口。"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import subprocess
import sys
import sysconfig
from time import monotonic

from verify_installed_release import verify_installed_release

ROOT = Path(__file__).resolve().parents[1]
WORK_DIR = Path.home() / "Desktop/工作目录"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    site_root = Path(sysconfig.get_path("purelib"))
    parser.add_argument("--csharp-dir", type=Path, default=site_root / "dlcvpro_infer_csharp")
    parser.add_argument("--cpp-dir", type=Path, default=site_root / "dlcvpro_infer_cpp")
    parser.add_argument("--output", type=Path, default=WORK_DIR)
    parser.add_argument("--expected-version")
    args = parser.parse_args(argv)

    work_dir = args.output.resolve()
    if work_dir.is_relative_to(ROOT.resolve()):
        parser.error("运行材料目录须放在源码目录外")
    output = work_dir / ("openivs-release-" + datetime.now(timezone.utc).astimezone().strftime("%Y%m%d-%H%M%S-%f"))
    output.mkdir(parents=True)

    env = dict(os.environ, TEMP=str(work_dir), TMP=str(work_dir), TMPDIR=str(work_dir), PYTHONUTF8="1", PYTHONDONTWRITEBYTECODE="1")
    started = monotonic()
    unit_proc = subprocess.run(
        [sys.executable, "-m", "pytest", "-p", "no:cacheprovider", "-q", "Test/test_release_checks.py"],
        cwd=ROOT, env=env, capture_output=True, text=True, encoding="utf-8", check=False,
    )
    unit_row = {"stage": "unit_python", "passed": unit_proc.returncode == 0, "exit_code": unit_proc.returncode, "seconds": round(monotonic() - started, 2)}
    if not unit_row["passed"]:
        unit_row["error"] = (unit_proc.stderr or unit_proc.stdout).strip()[-400:]

    rel_started = monotonic()
    rel_row = {"stage": "installed_packages", "passed": False}
    try:
        rel_row["report"] = verify_installed_release(args.csharp_dir, args.cpp_dir, output / "packages", expected_version=args.expected_version)
        rel_row["passed"] = True
    except Exception as exc:
        rel_row["error"] = f"{type(exc).__name__}: {exc}"
    rel_row["seconds"] = round(monotonic() - rel_started, 2)

    rows = [unit_row, rel_row]
    code = int(not all(row["passed"] for row in rows))
    (output / "results.json").write_text(
        json.dumps({"expected_version": args.expected_version, "stages": rows, "exit_code": code}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    print(json.dumps({"output": str(output), "exit_code": code, "stages": rows}, ensure_ascii=False), flush=True)
    return code


if __name__ == "__main__":
    raise SystemExit(main())
