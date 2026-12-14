"""比较export-result的结果字段和Mask原始字节。"""

import argparse
import copy
import json
from pathlib import Path


def read_report(path):
    report = json.loads(path.read_text(encoding="utf-8-sig"))
    samples = copy.deepcopy(report["sample_results"])
    masks = {}
    for sample_index, sample in enumerate(samples):
        for object_index, item in enumerate(sample["results"]):
            mask = item["mask"]
            if mask is None:
                continue
            name = mask.pop("file")
            file = (path.parent / name).resolve(strict=True)
            if Path(name).name != name or file.parent != path.parent.resolve():
                raise ValueError("Mask文件须在报告所在目录内")
            if file.stat().st_size != mask["pixel_count"]:
                raise ValueError("Mask字节数与报告不一致：" + name)
            masks[(sample_index, object_index)] = file
    return {"parameters": report["parameters"], "sample_results": samples}, masks


def field_differences(left, right, path="result", tolerance=None):
    # 导出文件默认精确比较。Qt 示例允许浮点误差，布尔值和整数仍需严格区分。
    if (tolerance is not None and type(left) in (int, float) and type(right) in (int, float)
            and (type(left) is float or type(right) is float) and abs(left - right) <= tolerance):
        return []
    if type(left) is not type(right):
        return [path + ": 类型不同"]
    if isinstance(left, dict):
        differences = []
        for key in sorted(left.keys() | right.keys()):
            if key not in left or key not in right:
                differences.append(path + "." + key + ": 字段缺失")
            else:
                differences.extend(field_differences(left[key], right[key], path + "." + key, tolerance))
        return differences
    if isinstance(left, list):
        differences = [] if len(left) == len(right) else [path + ": 数量不同"]
        for index, (a, b) in enumerate(zip(left, right)):
            differences.extend(field_differences(a, b, f"{path}[{index}]", tolerance))
        return differences
    return [] if left == right else [path + ": 数值不同"]


def compare_reports(left_path, right_path):
    left, left_masks = read_report(left_path)
    right, right_masks = read_report(right_path)
    differences = field_differences(left, right)
    compared = 0
    for key in sorted(left_masks.keys() | right_masks.keys()):
        if key not in left_masks or key not in right_masks:
            differences.append(f"mask{key}: 文件缺失")
            continue
        with left_masks[key].open("rb") as a, right_masks[key].open("rb") as b:
            offset = 0
            while True:
                first, second = a.read(1024 * 1024), b.read(1024 * 1024)
                if first != second:
                    index = next((i for i, pair in enumerate(zip(first, second)) if pair[0] != pair[1]), min(len(first), len(second)))
                    differences.append(f"mask{key}: 字节{offset + index}不同")
                    break
                if not first:
                    break
                offset += len(first)
        compared += 1
    return {"equal": not differences, "sample_count": len(left["sample_results"]),
            "object_count": sum(len(sample["results"]) for sample in left["sample_results"]),
            "compared_masks": compared, "differences": differences}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("left", type=Path)
    parser.add_argument("right", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.output.exists():
        raise FileExistsError("比较报告已存在")
    result = compare_reports(args.left, args.right)
    with args.output.open("x", encoding="utf-8") as stream:
        json.dump(result, stream, ensure_ascii=False, indent=2)
    print(json.dumps(result, ensure_ascii=False))
    return 0 if result["equal"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
