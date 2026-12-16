"""按改动范围运行离线检查，真实模型和桌面程序使用各自的验收入口。"""

import argparse
import os
import subprocess
import sys
from pathlib import Path
from time import monotonic

ROOT = Path(__file__).resolve().parents[1]
GROUPS = {
    "frontend": (
        "test_csharp_demo_i18n.py",
        "test_csharp_demo_layout_source.py", "test_cuda_memory_info_source.py",
        "test_native_ui_capture_options.py",
        "test_c_qt_statistics_display.py", "qt_demo/test_mask_test_projects.py",
        "test_desktop_project_regression.py", "test_qt_demo_regression_runner.py",
        "test_mixed_tool_layout.py", "test_openivs2_camera_startup.py",
        "test_openivs2_camera_timeout.py", "test_openivs2_model_call_timing.py",
    ),
    "backend": (
        "dlcv_infer_c_dll_test/test_mask_semantics_source.py",
        "dlcv_infer_c_dll_test/test_result_compare.py", "test_compare_export_results.py",
        "test_compare_accelerations.py", "test_aoi_regression.py",
        "test_cpp_dll_demo_cli.py::CliSourceTest", "test_demo_regression_runner.py",
        "test_csharp_shared_index_source.py", "test_statistics_module_source.py",
        "test_dvs_memory_loading_source.py",
    ),
    "package": (
        "test_build_package.py", "test_cpp_package.py", "test_install_target.py",
        "test_release_checks.py", "test_vs_build.py", "test_opencv_diagnostics.py",
    ),
}
EXTERNAL = {
    "test_binary_demo.py", "test_cpp_qt_ui_test.py", "test_ui_view_region.py",
    "dlcv_infer_c_dll_test/test_all_models.py",
}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--scope", choices=[*GROUPS, "full"], required=True)
    parser.add_argument("--list", action="store_true", help="仅列出选中的文件和测试类")
    parser.add_argument("-k", help="在所选范围内按 pytest 表达式筛选")
    args = parser.parse_args(argv)
    groups = GROUPS.values() if args.scope == "full" else [GROUPS[args.scope]]
    paths = [f"Test/{path}" for group in groups for path in group]
    if args.scope == "full":
        files = {file.relative_to(ROOT / "Test").as_posix()
                 for pattern in ("test_*.py", "*_test.py") for file in (ROOT / "Test").rglob(pattern)}
        registered = {path.split("::")[0] for group in groups for path in group}
        unassigned = files - registered - EXTERNAL
        if unassigned:
            parser.error("请为新测试指定范围：" + ", ".join(sorted(unassigned)))
    if args.list:
        print(*paths, sep="\n")
        return 0
    command = [sys.executable, "-B", "-m", "pytest", "-p", "no:cacheprovider", "-q", "-rs", *paths]
    if args.k:
        command.extend(["-k", args.k])
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1", PYTHONUTF8="1", PYTEST_DISABLE_PLUGIN_AUTOLOAD="1")
    timeout = 90 if args.scope in ("frontend", "backend") else 300
    started = monotonic()
    try:
        return subprocess.run(command, cwd=ROOT, env=env, timeout=timeout, check=False).returncode
    except subprocess.TimeoutExpired:
        print(f"{args.scope} 超过 {timeout} 秒，已停止 pytest", file=sys.stderr)
        return 124
    finally:
        print(f"{args.scope} 总耗时 {monotonic() - started:.2f} 秒")


if __name__ == "__main__":
    raise SystemExit(main())
