"""通过离线截图技能的Desktop和Job运行最小显示测试。"""

import argparse
import ctypes
import importlib.util
import json
import os
from pathlib import Path
import uuid


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--capture-module", type=Path, required=True)
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    exe = args.exe.resolve(strict=True)
    output = args.output.resolve(strict=True)
    result_path = output / "result.json"
    process_path = output / "process.json"
    if result_path.exists() or process_path.exists():
        raise FileExistsError("输出目录已有测试结果，请使用空目录")
    spec = importlib.util.spec_from_file_location("offline_capture", args.capture_module.resolve(strict=True))
    capture = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(capture)
    name = "DLCV_gray16_" + uuid.uuid4().hex
    desktop = capture.USER32.CreateDesktopW(name, None, None, 0, capture.DESKTOP_ACCESS, None)
    if not desktop:
        raise ctypes.WinError(ctypes.get_last_error())
    job = process = None
    record = {"desktop": name, "exe": str(exe), "parent_pid": os.getpid()}
    try:
        record["input_desktop"] = capture.ensure_desktop(desktop, name)
        job = capture.create_job("Local\\" + name)
        env = dict(os.environ, TEMP=str(output), TMP=str(output), TMPDIR=str(output))
        process, pid = capture.start_in_job(exe, [str(output), "--gray16-only"], output, env, name, job)
        record["pid"] = pid
        process_path.write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
        if not capture.in_job(pid, job):
            raise RuntimeError("测试进程未进入隔离Job")
        if capture.KERNEL32.WaitForSingleObject(process, 30000) != capture.WAIT_OBJECT_0:
            raise TimeoutError("最小显示测试超过30秒")
        code = capture.DWORD()
        if not capture.KERNEL32.GetExitCodeProcess(process, ctypes.byref(code)):
            raise ctypes.WinError(ctypes.get_last_error())
        record["exit_code"] = code.value
        capture.ensure_desktop(desktop, name)
        result = json.loads(result_path.read_text(encoding="utf-8"))
        expected = {"gray16_display": True, "color8_display": True}
        if code.value or result.get("status") != "passed" or result.get("checks") != expected:
            raise RuntimeError("最小显示测试失败，详见result.json")
        print(json.dumps(result, ensure_ascii=False))
        return 0
    except Exception as error:
        record["error"] = str(error)
        raise
    finally:
        if job:
            capture.KERNEL32.TerminateJobObject(job, 0)
            capture.KERNEL32.CloseHandle(job)
        if process:
            record["process_exited"] = capture.KERNEL32.WaitForSingleObject(process, 2000) == capture.WAIT_OBJECT_0
            capture.KERNEL32.CloseHandle(process)
        record["desktop_closed"] = bool(capture.USER32.CloseDesktop(desktop))
        process_path.write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
