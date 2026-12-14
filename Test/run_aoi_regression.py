"""加载一次元件提取模型，用 C 结构化与 JSON 接口核对三张小图。"""

import argparse
import ctypes
import json
import sys
import sysconfig
import tempfile
from contextlib import ExitStack, chdir
from pathlib import Path

import run_qt_demo_regression as qt


def compare_case(case, predictions, tolerance):
    from compare_accelerations import compare_accelerations

    baseline = case["expected"]
    objects = [
        {"category_id": i, "category_name": name, "score": score, "bbox": box}
        for i, name, score, box in zip(baseline["category_ids"], baseline["categories"],
                                       baseline["scores"], baseline["bboxes"], strict=True)
    ]
    return compare_accelerations(objects, predictions, score_tolerance=case.get("score_tolerance", tolerance),
                                 min_box_iou=1.0)


def check_images(api, config, root, device):
    from dlcv_infer_c_dll_test import test_all_models as sdk

    model = root / qt.AOI_MODEL
    library = api.library
    model_index = library.dlcv_infer_cpp_load_model_c(str(model).encode("utf-8"), device)
    if model_index < 0:
        raise RuntimeError("加载模型失败，" + api.last_error())
    results = []
    try:
        for case in config["inference_cases"]:
            if case["id"] not in qt.AOI_IMAGES:
                continue
            params = json.dumps({"threshold": config["threshold"], "with_mask": case["with_mask"], "batch_size": 1}).encode()
            row = {}
            result = {"model": model.name, "image": case["image"], "count": None, "passed": False, "matches": [], "errors": []}
            try:
                sdk.predict_image(api, model_index, model, root / case["image"], params, row)
                result["count"] = row["目标数"]
                comparison = compare_case(case, row["统一预测"][0], config["score_tolerance"])
                result.update(passed=comparison["equal"], matches=comparison["matches"], errors=comparison["differences"])
            except (sdk.TestFailure, OSError, ValueError, TypeError, ctypes.ArgumentError, sdk.cv2.error) as exc:
                result["errors"].append(str(exc))
            results.append(result)
    finally:
        if library.dlcv_infer_cpp_free_model_c(model_index) != 0:
            raise RuntimeError("释放元件提取模型失败")
    return results


def main(argv=None):
    packages = Path(sysconfig.get_path("purelib"))
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model-root", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--device", type=int, default=0)
    parser.add_argument("--dll", type=Path, default=packages / "dlcvpro_infer_cpp" / qt.WRAPPER_DLL_NAME)
    parser.add_argument("--core-dll-dir", type=Path, help="要求实际加载的底层推理库来自此目录")
    args = parser.parse_args(argv)
    error = qt._report_path_error(args.output)
    if error:
        parser.error(error)
    if args.output.resolve().suffix.lower() != ".json":
        parser.error("--output 需要独立的 .json 报告文件")
    config, errors = qt._load_config(qt.CASES_PATH)
    cases, core_paths = [], []
    if not errors:
        try:
            from dlcv_infer_c_dll_test import test_all_models as sdk

            dll = sdk.resolve_dll_path(args.dll, "Release")
            model_root = args.model_root.resolve()
            core_dir = args.core_dll_dir.resolve() if args.core_dll_dir else packages / "dlcvpro_infer"
            with ExitStack() as stack:
                for handle in sdk.add_runtime_directories(dll, "Release", core_dir):
                    stack.enter_context(handle)
                # SDK 在进程退出前可能仍持有日志句柄，日志随报告交给调用方清理。
                args.output.parent.mkdir(parents=True, exist_ok=True)
                work = tempfile.mkdtemp(prefix="openivs_aoi_", dir=args.output.resolve().parent)
                stack.enter_context(chdir(work))
                cases = check_images(sdk.DlcvCApi(dll), config, model_root, args.device)
                core_paths = sdk.get_loaded_core_dll_paths()
                if args.core_dll_dir:
                    sdk.verify_loaded_core_dll(core_dir)
        except (ImportError, AttributeError, OSError, RuntimeError, ctypes.ArgumentError) as exc:
            errors.append(str(exc))
    passed = not errors and len(cases) == len(qt.AOI_IMAGES) and all(c["passed"] for c in cases)
    report = {"passed": passed, "cases": cases, "errors": errors, "device": args.device,
              "dll": str(args.dll.resolve()), "core_dlls": list(map(str, core_paths))}
    try:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    except (OSError, ValueError) as exc:
        print(f"写入 AOI 报告失败，{exc}", file=sys.stderr)
        return 2
    print(args.output)
    return 0 if passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
