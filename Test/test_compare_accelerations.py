"""多次加速允许小幅偏差，目标的类别、位置和掩码仍需匹配。"""

import math

import numpy as np
import pytest
from compare_accelerations import compare_accelerations, to_image_mask


def target(x=0, score=0.8, **changes):
    return dict({"category_id": 2, "category_name": "目标", "bbox": [x, 0, 100, 80], "score": score}, **changes)


def test_permuted_same_class_uses_distinct_matches_with_small_drift():
    result = compare_accelerations([target(), target(300)], [target(299), target(1, 0.81)])
    assert result["equal"]
    first, second = result["matches"]
    assert (first["actual_index"], second["actual_index"]) == (1, 0)
    assert first["score_delta"] == pytest.approx(0.01)
    assert first["box_iou"] == pytest.approx(99 / 101)
    assert first["mask_iou"] is None


def test_assignment_prefers_all_valid_pairs_over_closest_first_match():
    # 左侧第一项可配两个目标，第二项只能配右侧第一项。
    result = compare_accelerations([target(2), target(4)], [target(2), target(0)])
    assert result["equal"]
    assert [item["actual_index"] for item in result["matches"]] == [1, 0]


@pytest.mark.parametrize("actual", [
    [], [target(), target()], [target(category_id=3)], [target(category_name="其他")],
    [target(score=0.811)], [target(4)], [target(bbox=None)], [target(mask=np.eye(2, dtype=bool))],
])
def test_missing_extra_moved_or_reclassified_objects_fail(actual):
    result = compare_accelerations([target()], actual)
    assert not result["equal"] and result["differences"]


def test_classifier_needs_nonempty_results_and_finite_scores():
    assert not compare_accelerations([], [])["equal"]
    obj = target(bbox=None)
    assert compare_accelerations([obj], [target(bbox=None, score=0.801)])["equal"]
    for bad in (target(score=float("nan")), target(with_mask=True), target(bbox=[0, 0, 0, 1]),
                target(mask=np.zeros((1, 1), bool)), target(mask=np.ones((1, 1), np.uint8))):
        with pytest.raises(ValueError):
            compare_accelerations([obj], [bad])


def test_region_mask_uses_native_size_floor_and_image_bounds():
    pixels = np.array([[0, 255, 0], [255, 0, 255]], dtype=np.uint8)
    full = to_image_mask(pixels, 3, 2, [1, 1, 2, 1], pixels.shape)
    np.testing.assert_array_equal(full, pixels != 0)
    actual = to_image_mask(pixels, 3, 2, [-0.1, 1.9, 7, 9], (3, 3, 3))
    np.testing.assert_array_equal(actual, [[0, 0, 0], [1, 0, 0], [0, 1, 0]])
    assert actual.dtype == np.bool_
    with pytest.raises(ValueError):
        to_image_mask(pixels.tobytes()[:-1], 3, 2, [0, 0, 3, 2], (3, 3))
    with pytest.raises(ValueError):
        to_image_mask(pixels, 3, 2, [4, 0, 3, 2], (3, 3))


def test_masks_are_compared_in_image_coordinates_even_if_pixel_counts_match():
    pixels = bytes([255] * 100)
    left = to_image_mask(pixels, 10, 10, [0, 0, 10, 10], (10, 20))
    right = to_image_mask(pixels, 10, 10, [1, 0, 10, 10], (10, 20))
    result = compare_accelerations([target(mask=left)], [target(mask=right)])
    assert not result["equal"]
    assert result["matches"][0]["mask_iou"] == pytest.approx(90 / 110)
    left[0, 0] = False
    assert compare_accelerations([target(mask=left)], [target(mask=np.roll(left, 1, axis=0))])["equal"]


def test_rotated_boxes_use_radians_and_equivalent_axes():
    box = target(with_angle=True, angle=0.3)
    for other in (target(with_angle=True, angle=0.3 + math.pi),
                  target(with_angle=True, angle=0.3 - math.pi / 2, bbox=[0, 0, 80, 100])):
        result = compare_accelerations([box], [other])
        assert result["equal"]
        assert result["matches"][0]["angle_delta"] == pytest.approx(0)
        assert result["matches"][0]["box_iou"] == pytest.approx(1, abs=1e-5)
    rotated = target(with_angle=True, angle=0.32)
    assert not compare_accelerations([box], [rotated])["equal"]
    assert compare_accelerations([box], [rotated], max_angle_delta=0.03)["equal"]
    assert not compare_accelerations([box], [target()])["equal"]
    assert compare_accelerations([target()], [target(with_angle=False, angle=-100)])["equal"]
    with pytest.raises(ValueError):
        compare_accelerations([box], [target(with_angle=True, angle=float("inf"))])
