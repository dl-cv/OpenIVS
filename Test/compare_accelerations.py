"""比较同源模型两次加速后的单图结果。调用方先核对源模型、输入像素和推理参数。"""

import math

import numpy as np


def finite_number(value):
    return type(value) in (int, float) and math.isfinite(value)


def to_image_mask(mask_bytes, mask_width, mask_height, bbox, image_shape):
    """按原始宽高放回区域掩码。框的左上角向下取整，超出原图的像素裁去。"""
    height, width = image_shape[:2]
    if any(type(v) is not int or v <= 0 for v in (width, height, mask_width, mask_height)):
        raise ValueError("图片和掩码的宽高须为正整数")
    if isinstance(mask_bytes, np.ndarray) and (
        mask_bytes.dtype != np.uint8 or mask_bytes.shape != (mask_height, mask_width)
    ):
        raise ValueError("原始掩码须为与宽高相符的二维 uint8 数组")
    raw = np.frombuffer(mask_bytes, dtype=np.uint8).reshape(mask_height, mask_width)
    if raw.shape == (height, width):
        return raw != 0
    if not isinstance(bbox, (list, tuple)) or len(bbox) != 4 or not all(map(finite_number, bbox)) or min(bbox[2:]) <= 0:
        raise ValueError("局部掩码需要有效检测框")
    x, y = math.floor(bbox[0]), math.floor(bbox[1])
    left, top, right, bottom = max(0, x), max(0, y), min(width, x + mask_width), min(height, y + mask_height)
    if left >= right or top >= bottom:
        raise ValueError("掩码与原图没有交集")
    image = np.zeros((height, width), dtype=bool)
    image[top:bottom, left:right] = raw[top - y:bottom - y, left - x:right - x]
    return image


def validate_object(item):
    if not isinstance(item, dict) or type(item.get("category_id")) is not int or not isinstance(item.get("category_name"), str):
        raise ValueError("需要整数类别编号和字符串类别名")
    if not finite_number(item.get("score")) or not 0 <= item["score"] <= 1:
        raise ValueError("置信度须为 0 到 1 之间的有限数值")
    box = item.get("bbox")
    if box is not None and (not isinstance(box, (list, tuple)) or len(box) != 4
                            or not all(map(finite_number, box)) or min(box[2:]) <= 0):
        raise ValueError("检测框须为 [x, y, width, height] 且宽高为正")
    rotated = item.get("with_angle", False)
    if not isinstance(rotated, bool) or (rotated and (box is None or not finite_number(item.get("angle")))):
        raise ValueError("旋转框需要中心坐标、宽高和有限弧度角")
    mask = item.get("mask")
    if mask is not None and (not isinstance(mask, np.ndarray) or mask.dtype != np.bool_
                             or mask.ndim != 2 or not mask.any()):
        raise ValueError("掩码须为原图坐标下有前景的二维布尔数组")
    for key, value in (("with_mask", mask), ("with_bbox", box)):
        if key in item and item[key] is not (value is not None):
            raise ValueError(f"{key} 与结果内容不一致")


def box_overlap(first, second):
    if first is None or second is None:
        return None if first is second else 0.0
    x, y, w, h = first
    a, b, width, height = second
    intersection = (max(0, min(x + w, a + width) - max(x, a))
                    * max(0, min(y + h, b + height) - max(y, b)))
    return intersection / (w * h + width * height - intersection)


def box_metrics(a, b):
    rotated = a.get("with_angle", False), b.get("with_angle", False)
    if not any(rotated):
        return box_overlap(a.get("bbox"), b.get("bbox")), None
    if not all(rotated):
        return 0.0, None
    import cv2

    first, second = a["bbox"], b["bbox"]
    angle = abs(math.remainder(a["angle"] - b["angle"], math.pi))
    # 交换宽高并旋转 90 度时，矩形可以描述同一个目标。
    if (first[2] - first[3]) * (second[2] - second[3]) <= 0:
        angle = min(angle, abs(math.pi / 2 - angle))
    rectangles = [(tuple(box[:2]), tuple(box[2:]), math.degrees(obj["angle"]))
                  for box, obj in ((first, a), (second, b))]
    kind, points = cv2.rotatedRectangleIntersection(*rectangles)
    areas = [box[2] * box[3] for box in (first, second)]
    if kind == cv2.INTERSECT_FULL:
        area = min(areas)
    elif points is None:
        area = 0.0
    else:
        area = min(cv2.contourArea(cv2.convexHull(points)), *areas)
    return area / (sum(areas) - area), angle


def mask_overlap(first, second):
    if first is None or second is None:
        return None if first is second else 0.0
    if first.shape != second.shape:
        return 0.0
    intersection = np.count_nonzero(first & second)
    return intersection / (np.count_nonzero(first) + np.count_nonzero(second) - intersection)


def compare_accelerations(expected, actual, *, score_tolerance=0.01, min_box_iou=0.95, min_mask_iou=0.95,
                          max_angle_delta=0.01):
    """同类别一一匹配，先最大化达标对数，再按框、掩码和分数选择相近目标。"""
    if (not finite_number(score_tolerance) or not 0 <= score_tolerance <= 1
            or not all(finite_number(x) and 0 < x <= 1 for x in (min_box_iou, min_mask_iou))):
        raise ValueError("分数容差须在 [0, 1]，IoU 阈值须在 (0, 1]")
    if not finite_number(max_angle_delta) or not 0 <= max_angle_delta <= math.pi / 2:
        raise ValueError("角度容差须在 [0, π/2] 弧度内")
    groups = {}
    for side, items in enumerate((expected, actual)):
        for index, item in enumerate(items):
            validate_object(item)
            key = item["category_id"], item["category_name"]
            groups.setdefault(key, ([], []))[side].append(index)
    differences, matches = [], []
    if not groups:
        differences.append("两次推理均无目标，未验证到有效样本")
    for (category, name), (left, right) in groups.items():
        if len(left) != len(right):
            differences.append(f"类别 {category} {name} 的目标数不同，预期 {len(left)}，实际 {len(right)}")
            continue
        size = len(left)
        weights = np.empty((size, size))
        pairs = {}
        for row, i in enumerate(left):
            for column, j in enumerate(right):
                a, b = expected[i], actual[j]
                delta = abs(a["score"] - b["score"])
                box, angle = box_metrics(a, b)
                mask = mask_overlap(a.get("mask"), b.get("mask"))
                ok = ((delta <= score_tolerance or math.isclose(delta, score_tolerance, rel_tol=1e-12))
                      and (box is None or box >= min_box_iou)
                      and (angle is None or angle <= max_angle_delta)
                      and (mask is None or mask >= min_mask_iou))
                quality = ((box if box is not None else 1) + (mask if mask is not None else 1) + 1 - delta) / 3
                weights[row, column] = (size + 1 if ok else 0) + quality
                pairs[row, column] = {"expected_index": i, "actual_index": j, "score_delta": delta,
                                          "box_iou": box, "mask_iou": mask, "angle_delta": angle, "passed": ok}
        if size == 1:
            assignments = [(0, 0)]
        else:
            from scipy.optimize import linear_sum_assignment
            assignments = zip(*linear_sum_assignment(weights, maximize=True))
        for row, column in assignments:
            match = pairs[row, column]
            matches.append(match)
            if not match["passed"]:
                differences.append(f"{name} 目标 {left[row]} 与 {right[column]} 超出容差，"
                                   f"分数差 {match['score_delta']:.6g}，框 IoU {match['box_iou']}，"
                                   f"掩码 IoU {match['mask_iou']}，角差 {match['angle_delta']} 弧度")
    return {"equal": not differences, "differences": differences, "matches": matches}
