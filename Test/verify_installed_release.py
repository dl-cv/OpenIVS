"""在干净环境与隔离桌面验证已安装版 OpenIVS C# / C++ 发布产物、CLI、DLL 与窗口退出。"""

from __future__ import annotations

import argparse
import ctypes as C
import importlib.metadata as importlib_metadata
import json
import os
import secrets
import subprocess
import sys
import time
from ctypes import wintypes as W
from datetime import datetime, timezone
from pathlib import Path

DESKTOP_ACCESS = 0x0001 | 0x0002 | 0x0040 | 0x0080
CREATE_SUSPENDED = 0x00000004
CREATE_UNICODE_ENVIRONMENT = 0x00000400
JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000
JOB_OBJECT_EXTENDED_LIMIT = 9
STILL_ACTIVE = 259
WAIT_OBJECT_0 = 0
WM_CLOSE = 0x0010
IGNORED_WINDOW_CLASSES = {"UAC_InputIndicatorOverlayWnd", "UAC Input Indicator"}
CSHARP_REQUIRED = ("C# 测试程序.exe", "AIModelRPC.exe", "DlcvCsharpApi.dll", "ImageViewer.dll", "OpenCvSharp.dll")
CPP_REQUIRED = ("C++ 测试程序.exe", "dlcv_infer_cpp.dll", "hasp_26146.ini")


def load_win32_api():
    ptr, dword, bool_type = C.c_void_p, W.DWORD, W.BOOL

    class STARTUPINFO(C.Structure):
        _fields_ = [
            ("cb", dword), ("lpReserved", W.LPWSTR), ("lpDesktop", W.LPWSTR),
            ("lpTitle", W.LPWSTR), ("dwX", dword), ("dwY", dword),
            ("dwXSize", dword), ("dwYSize", dword), ("dwXCountChars", dword),
            ("dwYCountChars", dword), ("dwFillAttribute", dword),
            ("dwFlags", dword), ("wShowWindow", W.WORD), ("cbReserved2", W.WORD),
            ("lpReserved2", ptr), ("hStdInput", ptr), ("hStdOutput", ptr),
            ("hStdError", ptr),
        ]

    class PROCESS_INFORMATION(C.Structure):
        _fields_ = [("hProcess", ptr), ("hThread", ptr), ("dwProcessId", dword), ("dwThreadId", dword)]

    class IO_COUNTERS(C.Structure):
        _fields_ = [(n, C.c_uint64) for n in ("a", "b", "c", "d", "e", "f")]

    class BASIC_LIMIT(C.Structure):
        _fields_ = [
            ("a", C.c_int64), ("b", C.c_int64), ("LimitFlags", dword),
            ("c", C.c_size_t), ("d", C.c_size_t), ("e", dword),
            ("f", C.c_size_t), ("g", dword), ("h", dword),
        ]

    class EXTENDED_LIMIT(C.Structure):
        _fields_ = [
            ("BasicLimitInformation", BASIC_LIMIT), ("IoInfo", IO_COUNTERS),
            ("i", C.c_size_t), ("j", C.c_size_t), ("k", C.c_size_t), ("l", C.c_size_t),
        ]

    user32 = C.WinDLL("user32", use_last_error=True)
    kernel32 = C.WinDLL("kernel32", use_last_error=True)
    user32.CreateDesktopW.restype = ptr
    user32.CreateDesktopW.argtypes = [W.LPCWSTR, ptr, ptr, dword, dword, ptr]
    user32.CloseDesktop.argtypes = [ptr]
    user32.EnumDesktopWindows.argtypes = [ptr, ptr, W.LPARAM]
    user32.IsWindowVisible.argtypes = [W.HWND]
    user32.GetWindowThreadProcessId.argtypes = [W.HWND, C.POINTER(dword)]
    user32.GetWindowTextW.argtypes = [W.HWND, W.LPWSTR, C.c_int]
    user32.GetClassNameW.argtypes = [W.HWND, W.LPWSTR, C.c_int]
    user32.PostMessageW.argtypes = [W.HWND, W.UINT, W.WPARAM, W.LPARAM]
    kernel32.CreateJobObjectW.restype = ptr
    kernel32.CreateJobObjectW.argtypes = [ptr, W.LPCWSTR]
    kernel32.SetInformationJobObject.argtypes = [ptr, C.c_int, ptr, dword]
    kernel32.AssignProcessToJobObject.argtypes = [ptr, ptr]
    kernel32.ResumeThread.argtypes = [ptr]
    kernel32.WaitForSingleObject.argtypes = [ptr, dword]
    kernel32.GetExitCodeProcess.argtypes = [ptr, C.POINTER(dword)]
    kernel32.TerminateJobObject.argtypes = [ptr, W.UINT]
    kernel32.CloseHandle.argtypes = [ptr]
    kernel32.CreateProcessW.argtypes = [
        W.LPCWSTR, W.LPWSTR, ptr, ptr, bool_type, dword, ptr, W.LPCWSTR, ptr, ptr,
    ]
    return {
        "user32": user32, "kernel32": kernel32, "STARTUPINFO": STARTUPINFO,
        "PROCESS_INFORMATION": PROCESS_INFORMATION, "EXTENDED_LIMIT": EXTENDED_LIMIT,
    }


def check_package_layout(pkg_dir: Path, required_files: tuple[str, ...], pkg_label: str) -> None:
    if not pkg_dir.is_dir():
        raise FileNotFoundError(f"未找到安装目录：{pkg_dir}")
    missing = [name for name in required_files if not (pkg_dir / name).is_file()]
    if missing:
        raise FileNotFoundError(f"{pkg_label} 缺少运行文件：{missing}")
    leaked = [
        str(p.relative_to(pkg_dir))
        for p in pkg_dir.rglob("*")
        if p.is_file() and p.suffix.lower() in (".py", ".pyw", ".pyc", ".pyo")
    ]
    if leaked:
        raise RuntimeError(f"{pkg_label} 不应包含 Python 源码或字节码：{leaked}")


def launch_and_close_gui(api: dict, installed: Path, exe_name: str, run_dir: Path) -> dict:
    user32, kernel32 = api["user32"], api["kernel32"]
    exe_path = installed / exe_name
    desktop_name = f"DLCV_openivs_{secrets.token_hex(6)}"
    desktop = job = proc_handle = None
    try:
        desktop = user32.CreateDesktopW(desktop_name, None, None, 0, DESKTOP_ACCESS, None)
        job = kernel32.CreateJobObjectW(None, "Local\\" + desktop_name)
        limits = api["EXTENDED_LIMIT"]()
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        kernel32.SetInformationJobObject(job, JOB_OBJECT_EXTENDED_LIMIT, C.byref(limits), C.sizeof(limits))

        env = os.environ.copy()
        for key in ("APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR"):
            folder = run_dir / key.lower()
            folder.mkdir(parents=True, exist_ok=True)
            env[key] = str(folder)
        env_block = C.create_unicode_buffer("".join(f"{k}={v}\0" for k, v in env.items()) + "\0")
        si = api["STARTUPINFO"](cb=C.sizeof(api["STARTUPINFO"]), lpDesktop=desktop_name, dwFlags=1, wShowWindow=5)
        pi = api["PROCESS_INFORMATION"]()
        started = time.perf_counter()
        ok = kernel32.CreateProcessW(
            str(exe_path), subprocess.list2cmdline([str(exe_path)]), None, None, False,
            CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT, env_block, str(installed), C.byref(si), C.byref(pi),
        )
        if not ok:
            raise C.WinError(C.get_last_error())
        proc_handle = pi.hProcess
        kernel32.AssignProcessToJobObject(job, proc_handle)
        kernel32.ResumeThread(pi.hThread)
        kernel32.CloseHandle(pi.hThread)

        windows = []
        enum_cb_type = C.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
        deadline = time.monotonic() + 30.0
        while time.monotonic() < deadline and not windows:
            code = W.DWORD(0)
            if kernel32.GetExitCodeProcess(proc_handle, C.byref(code)) and code.value != STILL_ACTIVE:
                raise RuntimeError(f"{exe_name} 提前退出：{code.value}")

            def on_window(hwnd, lparam):
                win_pid = W.DWORD()
                user32.GetWindowThreadProcessId(hwnd, C.byref(win_pid))
                if win_pid.value == pi.dwProcessId and user32.IsWindowVisible(hwnd):
                    cls_buf = C.create_unicode_buffer(256)
                    title_buf = C.create_unicode_buffer(256)
                    user32.GetClassNameW(hwnd, cls_buf, 256)
                    user32.GetWindowTextW(hwnd, title_buf, 256)
                    if cls_buf.value not in IGNORED_WINDOW_CLASSES:
                        windows.append((hwnd, cls_buf.value, title_buf.value))
                return True

            user32.EnumDesktopWindows(desktop, enum_cb_type(on_window), 0)
            if not windows:
                time.sleep(0.2)
        if not windows:
            raise TimeoutError(f"等待 {exe_name} 主窗口就绪超时")

        startup_seconds = round(time.perf_counter() - started, 2)
        time.sleep(1.0)
        close_started = time.perf_counter()
        for hwnd, _, _ in windows:
            user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
        if kernel32.WaitForSingleObject(proc_handle, 10000) != WAIT_OBJECT_0:
            raise TimeoutError(f"发送关闭消息后 {exe_name} 未在 10 秒内退出")
        close_seconds = round(time.perf_counter() - close_started, 3)

        exit_code = W.DWORD(0)
        kernel32.GetExitCodeProcess(proc_handle, C.byref(exit_code))
        if exit_code.value != 0:
            raise RuntimeError(f"{exe_name} 退出码异常：{exit_code.value}")
        return {
            "exe": exe_name,
            "window_title": windows[0][2],
            "window_class": windows[0][1],
            "startup_seconds": startup_seconds,
            "close_seconds": close_seconds,
            "exit_code": int(exit_code.value),
        }
    finally:
        if job is not None:
            kernel32.TerminateJobObject(job, 0)
            kernel32.CloseHandle(job)
        if proc_handle is not None:
            kernel32.CloseHandle(proc_handle)
        if desktop is not None:
            user32.CloseDesktop(desktop)


def verify_installed_release(
    csharp_dir: Path,
    cpp_dir: Path,
    output_dir: Path,
    expected_version: str | None = None,
) -> dict:
    if sys.platform != "win32":
        raise RuntimeError("OpenIVS 安装包验证仅支持 Windows")
    csharp_dir = csharp_dir.resolve()
    cpp_dir = cpp_dir.resolve()
    check_package_layout(csharp_dir, CSHARP_REQUIRED, "dlcvpro_infer_csharp")
    check_package_layout(cpp_dir, CPP_REQUIRED, "dlcvpro_infer_cpp")

    csharp_ver = importlib_metadata.distribution("dlcvpro_infer_csharp").version
    cpp_ver = importlib_metadata.distribution("dlcvpro_infer_cpp").version
    if expected_version and (csharp_ver != expected_version or cpp_ver != expected_version):
        raise RuntimeError(f"已安装版本为 C#={csharp_ver}, C++={cpp_ver}，预期为 {expected_version}")

    output = output_dir.resolve()
    if output.exists():
        raise FileExistsError(f"输出目录已存在：{output}")
    output.mkdir(parents=True)

    # 校验 CLI 命令行入口
    cs_ver_proc = subprocess.run([str(csharp_dir / "C# 测试程序.exe"), "--version"], capture_output=True, text=True, timeout=15, check=False)
    if cs_ver_proc.returncode != 0 or csharp_ver not in cs_ver_proc.stdout:
        raise RuntimeError(f"C# --version 异常 rc={cs_ver_proc.returncode}: {cs_ver_proc.stdout} {cs_ver_proc.stderr}")
    cs_help_proc = subprocess.run([str(csharp_dir / "C# 测试程序.exe"), "--help"], capture_output=True, text=True, timeout=15, check=False)
    if cs_help_proc.returncode != 0 or "Usage:" not in cs_help_proc.stdout:
        raise RuntimeError(f"C# --help 异常 rc={cs_help_proc.returncode}")
    cpp_help_proc = subprocess.run([str(cpp_dir / "C++ 测试程序.exe"), "--help"], capture_output=True, timeout=15, check=False)
    if cpp_help_proc.returncode != 0 or b"Usage:" not in cpp_help_proc.stdout:
        raise RuntimeError(f"C++ --help 异常 rc={cpp_help_proc.returncode}")

    # 在隔离进程加载已安装 C++ 推理封装 DLL
    dll_code = (
        "import ctypes, os, sys; from pathlib import Path; "
        "d = Path(sys.argv[1]); py = Path(sys.prefix); "
        "[os.add_dll_directory(str(x)) for x in (d, py/'bin', d.parent/'dlcvpro_infer') if x.is_dir()]; "
        "ctypes.WinDLL(str(d / 'dlcv_infer_cpp.dll'))"
    )
    dll_proc = subprocess.run([sys.executable, "-c", dll_code, str(cpp_dir)], capture_output=True, text=True, timeout=30, check=False)
    if dll_proc.returncode != 0:
        raise RuntimeError(f"加载 dlcv_infer_cpp.dll 失败：{dll_proc.stderr}")

    api = load_win32_api()
    gui_results = [
        launch_and_close_gui(api, csharp_dir, "C# 测试程序.exe", output / "csharp_gui"),
        launch_and_close_gui(api, cpp_dir, "C++ 测试程序.exe", output / "cpp_gui"),
    ]
    report = {
        "passed": True,
        "product": "OpenIVS",
        "csharp_version": csharp_ver,
        "cpp_version": cpp_ver,
        "gui_results": gui_results,
        "timestamp": datetime.now(timezone.utc).astimezone().isoformat(),
    }
    (output / "result.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    return report


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    site_root = Path(sys.prefix) / "Lib/site-packages"
    parser.add_argument("--csharp-dir", type=Path, default=site_root / "dlcvpro_infer_csharp")
    parser.add_argument("--cpp-dir", type=Path, default=site_root / "dlcvpro_infer_cpp")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--expected-version")
    args = parser.parse_args(argv)
    report = verify_installed_release(args.csharp_dir, args.cpp_dir, args.output, expected_version=args.expected_version)
    print(json.dumps(report, ensure_ascii=False), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
