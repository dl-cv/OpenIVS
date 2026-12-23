"""Shared cases: hand specified direction/rounding expectations, checked against Python."""
import copy
from decimal import Decimal, ROUND_HALF_UP
import json
import math
from pathlib import Path
import sys


def main():
    sys.path.insert(0, sys.argv[1])
    import numpy as np
    from test_backend.multi_tasks.NewModules.image_angle import ImageAngle
    from test_backend.multi_tasks.NewModules.base_module import ModuleImage, TransformationState
    cases = []
    directions = [(0, ['0', '0.0', '0.00']), (90, ['90', '90.0', '90.00']),
                  (180, ['180', '180.0', '180.00']), (270, ['270', '270.0', '270.00']),
                  (-45, ['315', '315.0', '315.00']), (30.5, ['31', '30.5', '30.50']),
                  (30.25, ['30', '30.3', '30.25']), (30.125, ['30', '30.1', '30.13']),
                  (359.995, ['0', '0.0', '0.00']), (359.94, ['0', '359.9', '359.94']),
                  (0.005, ['0', '0.0', '0.01'])]
    for angle, labels in directions:
        r = math.radians(angle)
        matrix = [2 * math.cos(r), 2 * math.sin(r), 123, -2 * math.sin(r), 2 * math.cos(r), -72]
        for places, label in enumerate(labels):
            entry = {'type': 'local', 'index': 1, 'origin_index': 7, 'unique_id': 'target-B',
                     'category_name': 'old', 'sample_results': [
                         {'category_name': 'old', 'bbox': [1, 2, 3, 4], 'score': 0.9, 'extra_info': {'keep': True}}, {}, None]}
            expected = copy.deepcopy(entry)
            expected['category_name'] = label
            for detection in expected['sample_results']:
                if isinstance(detection, dict):
                    detection['category_name'] = label
            cases.append({'name': f'angle-{angle}-places-{places}', 'properties': {'decimal_places': places},
                          'matrices': [[1, 0, 0, 0, 1, 0], matrix], 'input': [entry], 'expected': [expected]})
    base = {'type': 'local', 'index': 0, 'sample_results': [{'category_name': 'old'}]}
    cases.append({'name': 'default-identity', 'properties': {}, 'matrices': [None], 'input': [base],
                  'expected': [dict(base, sample_results=[{'category_name': '0'}])]})
    reordered = [dict(base, index=1, unique_id='B'), dict(base, index=0, unique_id='A'),
                 dict(base, index=1, unique_id='B-repeat')]
    cases.append({'name': 'reordered-results', 'properties': {'decimal_places': 2},
                  'matrices': [[0, 1, 0, -1, 0, 0], [0, -1, 0, 1, 0, 0]],
                  'input': reordered, 'expected': [dict(entry, sample_results=[{'category_name': label}])
                                                 for entry, label in zip(reordered, ['270.00', '90.00', '270.00'])]})
    passthrough = [None, {'type': 'global', 'sample_results': [{}]}, {'type': 'local', 'sample_results': []}]
    cases.append({'name': 'empty-and-global', 'properties': {}, 'matrices': [], 'input': passthrough, 'expected': passthrough})
    for value in [-1, 3, 1.0, '1', True, None]:
        cases.append({'name': f'invalid-places-{value}', 'properties': {'decimal_places': value},
                      'matrices': [], 'input': [], 'error': True})
    for value in [-1, 1, 0.0, '0', True, None]:
        cases.append({'name': f'invalid-index-{value}', 'properties': {}, 'matrices': [None],
                      'input': [dict(base, index=value)], 'error': True})
    for name, matrix in [('mirror', [-1, 0, 0, 0, 1, 0]), ('shear', [1, 1, 0, 0, 1, 0]),
                         ('unequal-scale', [2, 0, 0, 0, 1, 0]), ('singular', [0, 0, 0, 0, 0, 0])]:
        cases.append({'name': name, 'properties': {}, 'matrices': [matrix], 'input': [base], 'error': True})
    snap_cases = [
        (1, 3, 0, '0'), (359, 3, 0, '0'), (44, 3, 0, '45'), (46, 3, 0, '45'),
        (89, 3, 0, '90'), (91, 3, 0, '90'), (134, 3, 0, '135'), (136, 3, 0, '135'),
        (179, 3, 0, '180'), (181, 3, 0, '180'), (224, 3, 0, '225'), (226, 3, 0, '225'),
        (269, 3, 0, '270'), (271, 3, 0, '270'), (314, 3, 0, '315'), (316, 3, 0, '315'),
        (3, 3, 0, '0'), (357, 3, 0, '0'), (42, 3, 0, '45'), (48, 3, 0, '45'),
        (3.01, 3, 2, '3.01'), (356.99, 3, 2, '356.99'),
        (3.2, 3, 0, '0'), (3.5, 3, 0, '4'), (2.5, 3, 0, '0'),
        (3.49, 3, 0, '0'), (183.3665, 3, 0, '180'), (183.3665, 3, 2, '183.37'),
        (356.6, 3, 0, '0'), (356.49, 3, 0, '356'),
        (89.2, 3, 2, '90.00'), (359.2, 3, 1, '0.0'),
        (22.5, 22.5, 0, '45'), (337.5, 22.5, 0, '0'),
        (1, 0, 0, '1'), (359, 0, 0, '359'),
    ]
    for angle, threshold, places, label in snap_cases:
        r = math.radians(angle)
        matrix = [math.cos(r), math.sin(r), 0, -math.sin(r), math.cos(r), 0]
        exp_entry = dict(base, sample_results=[{'category_name': label}])
        if threshold > 0:
            raw_a = Decimal(str(round(angle % 360, 12))) % Decimal(360)
            disp_a = raw_a.quantize(Decimal(1).scaleb(-places), rounding=ROUND_HALF_UP) % Decimal(360)
            thr_dec = Decimal(str(round(float(threshold), 12)))
            sector = int((disp_a + Decimal('22.5')) // Decimal(45))
            target = Decimal(sector * 45)
            if abs(disp_a - target) <= thr_dec:
                snapped = target % Decimal(360)
                delta_dec = ((snapped - raw_a + Decimal(540)) % Decimal(360)) - Decimal(180)
                if float(delta_dec) != 0.0:
                    exp_entry['angle_snap_delta_rad'] = math.radians(float(delta_dec))
        cases.append({
            'name': f'snap-{angle}-thr-{threshold}-places-{places}',
            'properties': {'decimal_places': places, 'snap_threshold': threshold},
            'matrices': [matrix],
            'input': [base],
            'expected': [exp_entry],
        })
    for value in [-0.1, 22.6, True, None, '3']:
        cases.append({'name': f'invalid-snap-{value}', 'properties': {'snap_threshold': value},
                      'matrices': [], 'input': [], 'error': True})
    def json_close(a, b, tol=1e-9):
        if isinstance(a, (int, float)) and not isinstance(a, bool) and isinstance(b, (int, float)) and not isinstance(b, bool):
            return abs(float(a) - float(b)) <= tol
        if type(a) is not type(b):
            return False
        if isinstance(a, dict):
            return a.keys() == b.keys() and all(json_close(a[k], b[k], tol) for k in a)
        if isinstance(a, list):
            return len(a) == len(b) and all(json_close(x, y, tol) for x, y in zip(a, b))
        return a == b

    bbox_snap_cases = [
        (1, 0, '0'), (359, 0, '0'), (44, 45, '45'), (89, 90, '90'), (179, 180, '180'),
    ]
    for angle, target_deg, label in bbox_snap_cases:
        r = math.radians(angle)
        delta_deg = ((target_deg - angle + 180) % 360) - 180
        delta_rad = math.radians(delta_deg)
        c, s = math.cos(abs(delta_rad)), math.sin(abs(delta_rad))
        w, h = 200.0, 80.0
        nw, nh = w * c + h * s, w * s + h * c
        nang = math.atan2(math.sin(r + delta_rad), math.cos(r + delta_rad))
        matrix = [math.cos(r), math.sin(r), 0, -math.sin(r), math.cos(r), 0]
        hw, hh = 50.0, 60.0
        hnw, hnh = hw * c + hh * s, hw * s + hh * c
        hang = math.atan2(math.sin(delta_rad), math.cos(delta_rad))
        inp = [{
            'type': 'local', 'index': 0,
            'sample_results': [
                {'category_name': 'old', 'bbox': [320.0, 160.0, w, h, r]},
                {'category_name': 'old', 'bbox': [100.0, 80.0, w, h], 'with_angle': True, 'angle': r},
                {'category_name': 'old', 'bbox': [0.0, 0.0, hw, hh]},
            ],
        }]
        exp = [{
            'type': 'local', 'index': 0,
            'angle_snap_delta_rad': delta_rad,
            'sample_results': [
                {'category_name': label, 'bbox': [320.0, 160.0, nw, nh, nang]},
                {'category_name': label, 'bbox': [100.0, 80.0, nw, nh], 'with_angle': True, 'angle': nang},
                {'category_name': label, 'bbox': [hw / 2.0, hh / 2.0, hnw, hnh, hang]},
            ],
        }]
        cases.append({
            'name': f'snap-bbox-{angle}-to-{target_deg}',
            'properties': {'decimal_places': 0, 'snap_threshold': 3},
            'matrices': [matrix], 'input': inp, 'expected': exp,
        })
    for angle, thr in [(1, 0), (0, 3)]:
        r = math.radians(angle)
        matrix = [math.cos(r), math.sin(r), 0, -math.sin(r), math.cos(r), 0]
        inp = [{'type': 'local', 'index': 0, 'sample_results': [
            {'category_name': 'old', 'bbox': [100.0, 50.0, 200.0, 80.0, 0.1]},
            {'category_name': 'old', 'bbox': [10.0, 20.0, 50.0, 60.0]},
        ]}]
        exp = [{'type': 'local', 'index': 0, 'sample_results': [
            {'category_name': str(angle), 'bbox': [100.0, 50.0, 200.0, 80.0, 0.1]},
            {'category_name': str(angle), 'bbox': [10.0, 20.0, 50.0, 60.0]},
        ]}]
        cases.append({
            'name': f'snap-bbox-unchanged-{angle}-thr-{thr}',
            'properties': {'decimal_places': 0, 'snap_threshold': thr},
            'matrices': [matrix], 'input': inp, 'expected': exp,
        })
    for case in cases:
        images = []
        for matrix in case['matrices']:
            image = np.zeros((4, 5, 3), np.uint8)
            state = TransformationState(original_width=5, original_height=4)
            if matrix is not None:
                state.affine_matrix = np.array(matrix, dtype=float).reshape(2, 3)
            images.append(ModuleImage(image, image, transformation_state=state))
        original = copy.deepcopy(case['input'])
        try:
            _, result = ImageAngle(1, properties=case['properties']).process(images, case['input'])
        except ValueError:
            assert case.get('error'), case['name']
        else:
            assert not case.get('error') and json_close(result, case['expected']), (case['name'], result, case['expected'])
        assert original == case['input']
    path = Path(__file__).with_name('image_angle_cases.json')
    path.write_text('[\n' + ',\n'.join(json.dumps(case, ensure_ascii=True, separators=(',', ':'))
                                      for case in cases) + '\n]\n', encoding='utf-8')
    print(f'{len(cases)} cases agree with Python')


if __name__ == '__main__':
    main()
