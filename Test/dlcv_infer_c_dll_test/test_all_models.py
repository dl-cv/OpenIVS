import argparse
import ctypes
import json
import math
import os
import re
import sys
import tempfile
import time
from collections import Counter
from copy import deepcopy
from pathlib import Path

import cv2
import numpy as np

SUPPORTED_EXTENSIONS = {".dvt", ".dvo", ".dvst", ".dvso"}
EXCLUDED_MODELS = {
    "aoi-旋转框检测_s.dvo": "尚未支持 ONNX Runtime 自定义算子 MMCVRoIAlignRotated",
}
DEVICE_SPECIFIC_ENGINE_PATTERN = re.compile(
    r"_\d{2,3}_\d+_[sv]\.(?:dvt|dvst)$", re.IGNORECASE
)
DEVICE_SPECIFIC_ENGINE_REASON = (
    "非通用 PLUS 的指定显卡架构与型号引擎，跨设备加载可能报错或输出异常，默认不纳入回归"
)
DEFAULT_MODEL_ROOT = Path(r"Y:\测试模型")
DEFAULT_CONFIGURATION = "Debug"
DEFAULT_DEVICE = 0
DEFAULT_THRESHOLD = 0.5
DEFAULT_EXPECTED_FAILURES = Path(__file__).resolve().with_name(
    "expected_failures.json"
)

DEFAULT_IMAGE_RULES = (
    (("猫狗",), "猫狗-狗.jpg"),
    (("气球",), "气球.jpg"),
    (("手机屏幕",), "手机屏幕.jpg"),
    (("引脚定位",), "引脚定位-目标检测.jpg"),
    (("ocr",), "OCR-472.jpg"),
    (("模型1", "模型2", "模型3", "无cad"), "AOI-3.jpg"),
    (("aoi-旋转框检测",), "AOI-旋转框测试.jpg"),
    (("aoi-元件提取",), "AOI-1.jpg"),
    (("无监督",), "无监督-NG1.png"),
    (("旋转框大模型mini",), "旋转框大模型mini-测试.jpg"),
    (("logo检测",), "logo检测2.jpg"),
    (("999_测试_task_type_正样本",), "猫狗-狗.jpg"),
)

FLOAT_TOLERANCES = {
    "score": 1e-5,
    "area": 1e-3,
    "bbox": 1e-3,
    "angle": 1e-3,
    "foreground_mean": 1e-6,
    "background_mean": 1e-6,
    "foreground_median": 1e-6,
    "background_median": 1e-6,
}
FLOAT_RELATIVE_TOLERANCE = 1e-6
STATISTICS_KEYS = {
    "with_mean", "foreground_mean", "background_mean",
    "with_median", "foreground_median", "background_median",
}


class DlcvCImage(ctypes.Structure):
    _fields_ = [
        ("data_ptr", ctypes.c_longlong),
        ("height", ctypes.c_int),
        ("width", ctypes.c_int),
        ("channel", ctypes.c_int),
    ]


class DlcvCImageList(ctypes.Structure):
    _fields_ = [
        ("images", ctypes.POINTER(DlcvCImage)),
        ("n", ctypes.c_int),
    ]


class DlcvCMask(ctypes.Structure):
    _fields_ = [
        ("mask_ptr", ctypes.c_longlong),
        ("height", ctypes.c_int),
        ("width", ctypes.c_int),
    ]


class DlcvCObjectResult(ctypes.Structure):
    _fields_ = [
        ("category_id", ctypes.c_int),
        ("category_name", ctypes.c_void_p),
        ("score", ctypes.c_float),
        ("with_bbox", ctypes.c_bool),
        ("area", ctypes.c_float),
        ("x", ctypes.c_float),
        ("y", ctypes.c_float),
        ("w", ctypes.c_float),
        ("h", ctypes.c_float),
        ("with_mask", ctypes.c_bool),
        ("mask", DlcvCMask),
        ("with_angle", ctypes.c_bool),
        ("angle", ctypes.c_float),
        ("extra_info", ctypes.c_void_p),
    ]


class DlcvCSampleResult(ctypes.Structure):
    _fields_ = [
        ("results", ctypes.POINTER(DlcvCObjectResult)),
        ("n", ctypes.c_int),
    ]


class DlcvCResult(ctypes.Structure):
    _fields_ = [
        ("code", ctypes.c_int),
        ("message", ctypes.c_void_p),
        ("sample_results", ctypes.POINTER(DlcvCSampleResult)),
        ("n", ctypes.c_int),
    ]


class TestFailure(RuntimeError):
    def __init__(self, stage, message):
        super().__init__(message)
        self.stage = stage


def configure_console():
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(encoding="utf-8")
    if os.name == "nt":
        ctypes.windll.kernel32.SetConsoleOutputCP(65001)
        ctypes.windll.kernel32.SetConsoleCP(65001)


def decode_c_text(value):
    if not value:
        return ""
    if isinstance(value, bytes):
        raw = value
    else:
        raw = ctypes.string_at(value)
    for encoding in ("utf-8", "mbcs"):
        try:
            return raw.decode(encoding)
        except (UnicodeDecodeError, LookupError):
            pass
    return raw.decode("utf-8", errors="replace")


def decode_structured_category_name(value, is_windows=None):
    if not value:
        return ""
    raw = value if isinstance(value, bytes) else ctypes.string_at(value)
    if is_windows is None:
        is_windows = os.name == "nt"
    encoding = "mbcs" if is_windows else "utf-8"
    return raw.decode(encoding, errors="replace")


def repository_root():
    return Path(__file__).resolve().parents[2]


def resolve_dll_path(explicit_path, configuration):
    if explicit_path:
        path = Path(explicit_path).resolve()
        if not path.is_file():
            raise FileNotFoundError(f"dlcv_infer_cpp.dll 不存在: {path}")
        return path

    root = repository_root()
    candidates = (
        root / "dlcv_infer_cpp" / configuration / "dlcv_infer_cpp.dll",
        root / configuration / "dlcv_infer_cpp.dll",
    )
    for path in candidates:
        if path.is_file():
            return path.resolve()
    searched = "\n".join(str(path) for path in candidates)
    raise FileNotFoundError(f"未找到 dlcv_infer_cpp.dll，已检查:\n{searched}")


def add_runtime_directories(dll_path, configuration, core_dll_dir=None):
    root = repository_root()
    candidates = (
        *((Path(core_dll_dir).resolve(),) if core_dll_dir else ()),
        dll_path.parent,
        root / "dlcv_infer_cpp" / configuration,
        root / configuration,
        Path(r"C:\dlcv\bin"),
        Path(r"C:\dlcv\Lib\site-packages\dlcvpro_infer"),
        Path(r"C:\OpenCV\build\x64\vc16\bin"),
    )
    handles = []
    if os.name != "nt":
        return handles
    for directory in candidates:
        if directory.is_dir():
            handles.append(os.add_dll_directory(str(directory.resolve())))
    return handles


class DlcvCApi:
    def __init__(self, dll_path):
        self.library = ctypes.CDLL(str(dll_path))
        self._configure()

    def _configure(self):
        library = self.library
        library.dlcv_infer_cpp_load_model_c.argtypes = [ctypes.c_char_p, ctypes.c_int]
        library.dlcv_infer_cpp_load_model_c.restype = ctypes.c_int
        library.dlcv_infer_cpp_get_last_error_c.argtypes = []
        library.dlcv_infer_cpp_get_last_error_c.restype = ctypes.c_char_p
        library.dlcv_infer_cpp_free_model_c.argtypes = [ctypes.c_int]
        library.dlcv_infer_cpp_free_model_c.restype = ctypes.c_int
        library.dlcv_infer_cpp_get_model_info_c.argtypes = [ctypes.c_int]
        library.dlcv_infer_cpp_get_model_info_c.restype = ctypes.c_void_p
        library.dlcv_infer_cpp_infer_c.argtypes = [
            ctypes.c_int,
            ctypes.POINTER(DlcvCImageList),
        ]
        library.dlcv_infer_cpp_infer_c.restype = DlcvCResult
        library.dlcv_infer_cpp_infer_with_params_c.argtypes = [
            ctypes.c_int,
            ctypes.POINTER(DlcvCImageList),
            ctypes.c_char_p,
        ]
        library.dlcv_infer_cpp_infer_with_params_c.restype = DlcvCResult
        library.dlcv_infer_cpp_infer_json_c.argtypes = [
            ctypes.c_int,
            ctypes.POINTER(DlcvCImage),
            ctypes.c_char_p,
        ]
        library.dlcv_infer_cpp_infer_json_c.restype = ctypes.c_void_p
        library.dlcv_infer_cpp_free_model_result_c.argtypes = [
            ctypes.POINTER(DlcvCResult)
        ]
        library.dlcv_infer_cpp_free_model_result_c.restype = None
        library.dlcv_infer_c.argtypes = [
            ctypes.c_int,
            ctypes.POINTER(DlcvCImageList),
        ]
        library.dlcv_infer_c.restype = DlcvCResult
        library.dlcv_free_model_result_c.argtypes = [ctypes.POINTER(DlcvCResult)]
        library.dlcv_free_model_result_c.restype = None
        library.dlcv_infer_cpp_free_string_c.argtypes = [ctypes.c_void_p]
        library.dlcv_infer_cpp_free_string_c.restype = None
        library.dlcv_infer_cpp_free_all_models_c.argtypes = []
        library.dlcv_infer_cpp_free_all_models_c.restype = None

    def last_error(self):
        return decode_c_text(self.library.dlcv_infer_cpp_get_last_error_c())


def check_released_result(result, expected_code):
    return (
        result.code == expected_code
        and not result.message
        and not result.sample_results
        and result.n == 0
    )


def run_invalid_input_checks(api):
    library = api.library
    pixel = (ctypes.c_ubyte * 6)()
    valid_image = DlcvCImage(ctypes.addressof(pixel), 1, 1, 3)
    invalid_cases = [
        (None, "Invalid image list."),
        (ctypes.pointer(DlcvCImageList(None, -1)), "Invalid image list."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(valid_image), 0)), "Invalid image list."),
        (ctypes.pointer(DlcvCImageList(None, 1)), "Invalid image list."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(DlcvCImage(0, 1, 1, 3)), 1)), "Invalid image data."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(DlcvCImage(ctypes.addressof(pixel), 0, 1, 3)), 1)), "Invalid image size."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(DlcvCImage(ctypes.addressof(pixel), 1, 0, 3)), 1)), "Invalid image size."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(DlcvCImage(ctypes.addressof(pixel), 1, 1, 0)), 1)), "Invalid image type."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(DlcvCImage(ctypes.addressof(pixel), 1, 1, 2**31 - 1)), 1)), "Invalid image type."),
        (ctypes.pointer(DlcvCImageList(ctypes.pointer(DlcvCImage(ctypes.addressof(pixel), 2**31 - 1, 2**31 - 1, 512)), 1)), "Invalid image size."),
    ]

    library.dlcv_free_model_result_c(None)
    library.dlcv_infer_cpp_free_model_result_c(None)
    for image_list, expected_message in invalid_cases:
        result = library.dlcv_infer_c(-1, image_list)
        actual_message = decode_c_text(result.message)
        if result.code != 1 or actual_message != expected_message or result.sample_results or result.n != 0:
            library.dlcv_free_model_result_c(ctypes.byref(result))
            raise TestFailure(
                "C ABI 异常输入",
                f"返回不一致: code={result.code}, message={actual_message!r}, n={result.n}",
            )
        library.dlcv_free_model_result_c(ctypes.byref(result))
        if not check_released_result(result, 1):
            raise TestFailure("C ABI 结果释放", "兼容释放函数未保留返回码或未清空结果")
        library.dlcv_free_model_result_c(ctypes.byref(result))
        if not check_released_result(result, 1):
            raise TestFailure("C ABI 结果释放", "兼容结果重复释放后的状态异常")

    invalid_images = (DlcvCImage * 2)(
        valid_image,
        DlcvCImage(ctypes.addressof(pixel), 1, 0, 3),
    )
    image_list = DlcvCImageList(invalid_images, 2)
    result = library.dlcv_infer_c(-1, ctypes.byref(image_list))
    actual_message = decode_c_text(result.message)
    if result.code != 1 or actual_message != "Invalid image size." or result.sample_results or result.n != 0:
        library.dlcv_free_model_result_c(ctypes.byref(result))
        raise TestFailure("C ABI 图像数组", f"数组内坏图未被拒绝: code={result.code}, message={actual_message!r}")
    library.dlcv_free_model_result_c(ctypes.byref(result))

    invalid_type = DlcvCImage(ctypes.addressof(pixel), 1, 1, 2**31 - 1)
    image_list = DlcvCImageList(ctypes.pointer(invalid_type), 1)
    result = library.dlcv_infer_cpp_infer_c(-1, ctypes.byref(image_list))
    actual_message = decode_c_text(result.message)
    if result.code != -1 or actual_message != "invalid image type" or result.sample_results or result.n != 0:
        library.dlcv_infer_cpp_free_model_result_c(ctypes.byref(result))
        raise TestFailure("C ABI 扩展入口", f"非法通道未被拒绝: code={result.code}, message={actual_message!r}")
    library.dlcv_infer_cpp_free_model_result_c(ctypes.byref(result))
    if not check_released_result(result, 0):
        raise TestFailure("C ABI 扩展释放", "扩展释放函数未清空结果")

    image_list = DlcvCImageList(ctypes.pointer(valid_image), 1)
    result = library.dlcv_infer_c(2**31 - 1, ctypes.byref(image_list))
    actual_message = decode_c_text(result.message)
    if result.code != 2 or actual_message != "Model not found." or result.sample_results or result.n != 0:
        library.dlcv_free_model_result_c(ctypes.byref(result))
        raise TestFailure("C ABI 模型索引", f"有效图像的缺失模型返回不一致: code={result.code}, message={actual_message!r}")
    library.dlcv_free_model_result_c(ctypes.byref(result))
    if not check_released_result(result, 2):
        raise TestFailure("C ABI 模型索引释放", "缺失模型结果释放后的状态异常")


def get_loaded_core_dll_paths():
    if os.name != "nt":
        return []
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GetModuleHandleW.argtypes = [ctypes.c_wchar_p]
    kernel32.GetModuleHandleW.restype = ctypes.c_void_p
    kernel32.GetModuleFileNameW.argtypes = [
        ctypes.c_void_p,
        ctypes.c_wchar_p,
        ctypes.c_uint,
    ]
    kernel32.GetModuleFileNameW.restype = ctypes.c_uint
    paths = []
    for name in ("dlcv_infer.dll", "dlcv_infer_v.dll"):
        module = kernel32.GetModuleHandleW(name)
        if not module:
            continue
        buffer = ctypes.create_unicode_buffer(32768)
        length = kernel32.GetModuleFileNameW(module, buffer, len(buffer))
        if length:
            paths.append(Path(buffer.value).resolve())
    return paths


def verify_loaded_core_dll(expected_directory):
    expected = Path(expected_directory).resolve()
    loaded = get_loaded_core_dll_paths()
    if not loaded:
        raise TestFailure("核心 DLL 路径", "当前进程未加载 dlcv_infer.dll 或 dlcv_infer_v.dll")
    unexpected = [path for path in loaded if path.parent != expected]
    if unexpected:
        raise TestFailure(
            "核心 DLL 路径",
            f"实际加载目录不符: 期望={expected}, 实际={', '.join(str(path) for path in loaded)}",
        )
    return loaded


def load_image_map(path, model_root):
    if path is None:
        return {}
    source_path = Path(path)
    data = json.loads(source_path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise TypeError("图片映射文件必须是 JSON 对象")
    result = {}
    for model_name, image_value in data.items():
        image_path = Path(image_value)
        if not image_path.is_absolute():
            image_path = model_root / image_path
        result[str(model_name).lower()] = image_path
    return result


def load_expected_failures(path):
    if not path:
        return {}
    source_path = Path(path)
    data = json.loads(source_path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise TypeError("预期失败配置必须是 JSON 对象")

    result = {}
    for model_name, value in data.items():
        if not isinstance(value, dict):
            raise TypeError(f"预期失败配置无效: {model_name}")
        stage = value.get("阶段")
        error_contains = value.get("错误包含")
        if not isinstance(stage, str) or not stage:
            raise ValueError(f"预期失败阶段无效: {model_name}")
        if not isinstance(error_contains, str) or not error_contains:
            raise ValueError(f"预期失败错误文本无效: {model_name}")
        result[str(model_name).lower()] = {
            "阶段": stage,
            "错误包含": error_contains,
        }
    return result


def choose_image(model_path, model_root, image_map, default_image):
    exact = image_map.get(model_path.name.lower())
    if exact is not None:
        return exact

    model_name = model_path.stem.lower()
    for keywords, image_name in DEFAULT_IMAGE_RULES:
        if any(keyword in model_name for keyword in keywords):
            return model_root / image_name

    if default_image is not None:
        path = Path(default_image)
        return path if path.is_absolute() else model_root / path
    raise TestFailure("图片映射", f"没有找到测试图片: {model_path.name}")


def decode_image(path):
    if not path.is_file():
        raise TestFailure("图片读取", f"测试图片不存在: {path}")
    encoded = np.fromfile(str(path), dtype=np.uint8)
    image = cv2.imdecode(encoded, cv2.IMREAD_UNCHANGED)
    if image is None:
        raise TestFailure("图片读取", f"图片解码失败: {path}")
    if image.dtype != np.uint8:
        image = cv2.convertScaleAbs(image)

    if image.ndim == 2:
        output = image
    elif image.shape[2] == 3:
        output = cv2.cvtColor(image, cv2.COLOR_BGR2RGB)
    elif image.shape[2] == 4:
        output = cv2.cvtColor(image, cv2.COLOR_BGRA2RGB)
    else:
        raise TestFailure("图片读取", f"不支持的图片通道: {image.shape}")
    return np.ascontiguousarray(output)


def make_c_image(image):
    channel = 1 if image.ndim == 2 else int(image.shape[2])
    return DlcvCImage(
        int(image.ctypes.data),
        int(image.shape[0]),
        int(image.shape[1]),
        channel,
    )


def normalize_number(value, field_name):
    try:
        number = float(value)
    except (TypeError, ValueError) as exc:
        raise TestFailure("结果解析", f"{field_name} 不是数值: {value!r}") from exc
    if not math.isfinite(number):
        raise TestFailure("结果解析", f"{field_name} 不是有限数值: {number!r}")
    return number


def normalize_bbox(value, with_bbox):
    if not with_bbox:
        return [0.0, 0.0, 0.0, 0.0]
    if not isinstance(value, (list, tuple)) or len(value) < 4:
        raise TestFailure("结果解析", f"with_bbox=true 时 bbox 无效: {value!r}")
    return [normalize_number(value[index], f"bbox[{index}]") for index in range(4)]


def normalize_prediction_object(value):
    if not isinstance(value, dict):
        raise TestFailure("结果解析", f"预测对象不是 JSON 对象: {value!r}")

    with_bbox = bool(value.get("with_bbox", False))
    with_angle = bool(value.get("with_angle", False))
    result = {
        "category_id": int(value.get("category_id", 0)),
        "category_name": str(value.get("category_name", "")),
        "score": normalize_number(value.get("score", 0.0), "score"),
        "with_bbox": with_bbox,
        "area": normalize_number(value.get("area", 0.0), "area"),
        "bbox": normalize_bbox(value.get("bbox", ()), with_bbox),
        "with_mask": bool(value.get("with_mask", False)),
        "with_angle": with_angle,
        "angle": (
            normalize_number(value.get("angle", -100.0), "angle")
            if with_angle
            else -100.0
        ),
    }
    if STATISTICS_KEYS.intersection(value):
        raise TestFailure("结果解析", "目标一级不允许统计键，统计必须位于 extra_info")
    extra = value.get("extra_info", {})
    if not isinstance(extra, dict):
        raise TestFailure("结果解析", "extra_info 必须是 JSON 对象")
    result["extra_info"] = deepcopy(extra)
    for kind in ("mean", "median"):
        keys = (f"with_{kind}", f"foreground_{kind}", f"background_{kind}")
        present = set(keys).intersection(extra)
        if not present:
            continue
        if present != set(keys):
            raise TestFailure("结果解析", f"extra_info 的 {kind} 组必须包含完整三个键")
        if not isinstance(extra[keys[0]], bool):
            raise TestFailure("结果解析", f"extra_info.{keys[0]} 必须是布尔值")
        for key in keys[1:]:
            number = extra[key]
            if number is not None:
                if isinstance(number, bool) or not isinstance(number, (int, float)):
                    raise TestFailure("结果解析", f"extra_info.{key} 必须是数值或 null")
                result["extra_info"][key] = normalize_number(number, f"extra_info.{key}")
        has_samples = any(extra[key] is not None for key in keys[1:])
        if extra[keys[0]] != has_samples:
            raise TestFailure("结果解析", f"extra_info.{keys[0]} 与两侧采样值不一致")
    return result


def prediction_sort_key(value):
    return (
        value["category_id"],
        value["category_name"],
        value["with_bbox"],
        tuple(round(number, 6) for number in value["bbox"]),
        round(value["score"], 6),
        value["with_angle"],
        round(value["angle"], 6),
    )


def normalize_sample(objects):
    if not isinstance(objects, list):
        raise TestFailure("结果解析", "预测结果必须是数组")
    normalized = [normalize_prediction_object(value) for value in objects]
    return sorted(normalized, key=prediction_sort_key)


def parse_extra_info(pointer):
    if not pointer:
        return {}
    try:
        extra = json.loads(ctypes.string_at(pointer).decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise TestFailure("结果解析", "C extra_info 不是有效 UTF-8 JSON") from exc
    if not isinstance(extra, dict):
        raise TestFailure("结果解析", "C extra_info 必须是 JSON 对象")
    return extra


def copy_structured_result(result):
    samples = []
    if result.n < 0:
        raise TestFailure("结果解析", f"结构化结果样本数无效: {result.n}")
    if result.n > 0 and not bool(result.sample_results):
        raise TestFailure("结果解析", "结构化结果样本指针为空")

    for sample_index in range(result.n):
        sample = result.sample_results[sample_index]
        if sample.n < 0:
            raise TestFailure(
                "结果解析", f"结构化结果第 {sample_index} 个样本目标数无效: {sample.n}"
            )
        if sample.n > 0 and not bool(sample.results):
            raise TestFailure(
                "结果解析", f"结构化结果第 {sample_index} 个样本目标指针为空"
            )

        objects = []
        for object_index in range(sample.n):
            value = sample.results[object_index]
            objects.append(
                {
                    "category_id": int(value.category_id),
                    "category_name": decode_structured_category_name(value.category_name),
                    "score": float(value.score),
                    "with_bbox": bool(value.with_bbox),
                    "area": float(value.area),
                    "bbox": [float(value.x), float(value.y), float(value.w), float(value.h)],
                    "with_mask": bool(value.with_mask),
                    "with_angle": bool(value.with_angle),
                    "angle": float(value.angle),
                    "extra_info": parse_extra_info(value.extra_info),
                }
            )
        samples.append(normalize_sample(objects))
    return samples


def normalize_json_result(value):
    if isinstance(value, dict):
        if "result_list" in value:
            value = value["result_list"]
        elif "sample_results" in value:
            samples = value["sample_results"]
            if not isinstance(samples, list):
                raise TestFailure("结果解析", "JSON sample_results 必须是数组")
            if any(not isinstance(sample, dict) or "results" not in sample for sample in samples):
                raise TestFailure("结果解析", "JSON sample_results 中的样本缺少 results")
            return [normalize_sample(sample["results"]) for sample in samples]
        else:
            raise TestFailure("结果解析", "JSON 结果缺少 result_list 或 sample_results")

    if not isinstance(value, list):
        raise TestFailure("结果解析", "JSON 推理结果必须是数组或结果对象")

    if value and all(isinstance(item, dict) and "result_list" in item for item in value):
        return [normalize_sample(item["result_list"]) for item in value]
    return [normalize_sample(value)]


def check_statistics(model_path, predictions):
    present = any(not STATISTICS_KEYS.isdisjoint(target["extra_info"])
                  for sample in predictions for target in sample)
    if present and model_path.suffix.lower() in (".dvt", ".dvo"):
        raise TestFailure("JSON推理", "普通模型返回了统计字段")
    return present


def compare_extra_info(left, right, path, differences):
    if isinstance(left, dict) and isinstance(right, dict):
        if left.keys() != right.keys():
            differences.append(f"{path} 键不一致: 结构化={sorted(left)} JSON={sorted(right)}")
        for key in left.keys() & right.keys():
            compare_extra_info(left[key], right[key], f"{path}.{key}", differences)
        return
    if isinstance(left, list) and isinstance(right, list):
        if len(left) != len(right):
            differences.append(f"{path} 长度不一致")
        for index, (left_value, right_value) in enumerate(zip(left, right)):
            compare_extra_info(left_value, right_value, f"{path}[{index}]", differences)
        return
    key = path.rsplit(".", 1)[-1]
    if (key in FLOAT_TOLERANCES and isinstance(left, (int, float))
            and isinstance(right, (int, float)) and not isinstance(left, bool)
            and not isinstance(right, bool)):
        equal = math.isclose(left, right, rel_tol=FLOAT_RELATIVE_TOLERANCE,
                             abs_tol=FLOAT_TOLERANCES[key])
    elif (isinstance(left, (int, float)) and isinstance(right, (int, float))
          and not isinstance(left, bool) and not isinstance(right, bool)):
        equal = left == right
    else:
        equal = type(left) is type(right) and left == right
    if not equal:
        differences.append(f"{path} 不一致: 结构化={left!r} JSON={right!r}")


def compare_predictions(structured_samples, json_samples):
    differences = []
    if len(structured_samples) != len(json_samples):
        return [
            f"样本数不一致: 结构化={len(structured_samples)} JSON={len(json_samples)}"
        ]

    exact_fields = (
        "category_id",
        "category_name",
        "with_bbox",
        "with_mask",
        "with_angle",
    )
    number_fields = (
        "score",
        "area",
        "angle",
    )
    for sample_index, (structured, json_values) in enumerate(
        zip(structured_samples, json_samples)
    ):
        if len(structured) != len(json_values):
            differences.append(
                f"样本 {sample_index} 目标数不一致: "
                f"结构化={len(structured)} JSON={len(json_values)}"
            )
            continue

        for object_index, (left, right) in enumerate(zip(structured, json_values)):
            prefix = f"样本 {sample_index} 目标 {object_index}"
            for field_name in exact_fields:
                if left[field_name] != right[field_name]:
                    differences.append(
                        f"{prefix} {field_name} 不一致: "
                        f"结构化={left[field_name]!r} JSON={right[field_name]!r}"
                    )
            for field_name in number_fields:
                if not math.isclose(
                    left[field_name],
                    right[field_name],
                    rel_tol=FLOAT_RELATIVE_TOLERANCE,
                    abs_tol=FLOAT_TOLERANCES[field_name],
                ):
                    differences.append(
                        f"{prefix} {field_name} 不一致: "
                        f"结构化={left[field_name]!r} JSON={right[field_name]!r} "
                        f"容差={FLOAT_TOLERANCES[field_name]}"
                    )
            compare_extra_info(left["extra_info"], right["extra_info"],
                               f"{prefix} extra_info", differences)
            for coordinate_index, (left_value, right_value) in enumerate(
                zip(left["bbox"], right["bbox"])
            ):
                if not math.isclose(
                    left_value,
                    right_value,
                    rel_tol=FLOAT_RELATIVE_TOLERANCE,
                    abs_tol=FLOAT_TOLERANCES["bbox"],
                ):
                    differences.append(
                        f"{prefix} bbox[{coordinate_index}] 不一致: "
                        f"结构化={left_value!r} JSON={right_value!r} "
                        f"容差={FLOAT_TOLERANCES['bbox']}"
                    )
    return differences


def evaluate_expected_outcome(row, model_name, expected_failures):
    expected = expected_failures.get(model_name.lower())
    row["预期失败"] = expected is not None
    row["预期失败条件"] = expected or {}
    if expected is None:
        row["符合预期"] = row["通过"]
        row["测试状态"] = "通过" if row["通过"] else "意外失败"
        return

    if row["通过"]:
        row["符合预期"] = False
        row["测试状态"] = "预期失败未发生"
        return

    row["符合预期"] = (
        row["错误阶段"] == expected["阶段"]
        and expected["错误包含"] in row["错误"]
    )
    row["测试状态"] = "预期失败" if row["符合预期"] else "意外失败"


def predict_image(api, model_index, model_path, image_path, params, row):
    image = decode_image(image_path)
    c_image = make_c_image(image)
    image_list = DlcvCImageList(ctypes.pointer(c_image), 1)

    started = time.perf_counter()
    result = api.library.dlcv_infer_cpp_infer_with_params_c(
        model_index, ctypes.byref(image_list), params
    )
    row["结构化推理耗时秒"] = round(time.perf_counter() - started, 3)
    try:
        if result.code != 0:
            raise TestFailure("结构化推理", decode_c_text(result.message))
        if result.n != image_list.n:
            raise TestFailure("结构化推理", f"输入 {image_list.n} 张图，返回 {result.n} 个样本")
        structured_predictions = copy_structured_result(result)
        row["结构化推理"] = True
        row["样本数"] = result.n
        row["目标数"] = (
            result.sample_results[0].n
            if result.n > 0 and bool(result.sample_results)
            else 0
        )
        row["结构化C预测"] = structured_predictions
    finally:
        api.library.dlcv_infer_cpp_free_model_result_c(ctypes.byref(result))

    started = time.perf_counter()
    json_ptr = api.library.dlcv_infer_cpp_infer_json_c(
        model_index, ctypes.byref(c_image), params
    )
    row["JSON推理耗时秒"] = round(time.perf_counter() - started, 3)
    if not json_ptr:
        raise TestFailure("JSON推理", api.last_error())
    try:
        json_predictions = normalize_json_result(
            json.loads(decode_c_text(json_ptr))
        )
        has_statistics = check_statistics(model_path, json_predictions)
        row["JSON推理"] = True
    finally:
        api.library.dlcv_infer_cpp_free_string_c(json_ptr)

    row["JSON C预测"] = json_predictions
    row["一致性差异"] = compare_predictions(
        structured_predictions, json_predictions
    )
    row["结果一致"] = not row["一致性差异"]
    if not row["结果一致"]:
        raise TestFailure("结果一致性", "; ".join(row["一致性差异"][:10]))
    row["结构化C支持完整统计"] = True
    row["完整统计一致"] = True if has_statistics else None
    row["统一预测"] = json_predictions


def run_model(api, model_path, image_path, device_id, params):
    row = {
        "模型": str(model_path),
        "扩展名": model_path.suffix.lower(),
        "图片": str(image_path),
        "加载": False,
        "模型信息": False,
        "结构化推理": False,
        "JSON推理": False,
        "结果一致": False,
        "释放": False,
        "样本数": None,
        "目标数": None,
        "错误阶段": "",
        "错误": "",
        "结构化C预测": [],
        "JSON C预测": [],
        "统一预测": [],
        "一致性差异": [],
    }
    model_index = -1

    try:
        started = time.perf_counter()
        model_index = api.library.dlcv_infer_cpp_load_model_c(
            str(model_path).encode("utf-8"), device_id
        )
        row["加载耗时秒"] = round(time.perf_counter() - started, 3)
        if model_index < 0:
            raise TestFailure("加载", api.last_error())
        row["加载"] = True

        info_ptr = api.library.dlcv_infer_cpp_get_model_info_c(model_index)
        if not info_ptr:
            raise TestFailure("模型信息", api.last_error())
        try:
            info = json.loads(decode_c_text(info_ptr))
            if not isinstance(info, dict) or not info:
                raise TestFailure("模型信息", "模型信息应为非空 JSON 对象")
            if "code" in info and (type(info["code"]) is not int or info["code"] != 0):
                raise TestFailure("模型信息", f"模型信息返回错误码: {info['code']!r}")
            # 流程模型的兼容信息可携带子模型索引。
            if (model_path.suffix.lower() in (".dvt", ".dvo")
                    and (type(info.get("model_index")) is not int or info["model_index"] != model_index)):
                raise TestFailure("模型信息", "返回的 model_index 与加载结果不一致")
            row["模型信息"] = True
        finally:
            api.library.dlcv_infer_cpp_free_string_c(info_ptr)

        predict_image(api, model_index, model_path, image_path, params, row)
    except TestFailure as exc:
        row["错误阶段"] = exc.stage
        row["错误"] = str(exc)
    except (OSError, ValueError, TypeError, OverflowError, ctypes.ArgumentError, cv2.error) as exc:
        row["错误阶段"] = "执行"
        row["错误"] = str(exc)
    finally:
        if model_index >= 0:
            first_free = api.library.dlcv_infer_cpp_free_model_c(model_index)
            repeated_free = api.library.dlcv_infer_cpp_free_model_c(model_index)
            row["释放"] = first_free == 0 and repeated_free == 0
            if not row["释放"] and not row["错误阶段"]:
                row["错误阶段"] = "模型释放"
                row["错误"] = "模型释放返回失败"

    row["通过"] = all(
        row[name]
        for name in (
            "加载",
            "模型信息",
            "结构化推理",
            "JSON推理",
            "结果一致",
            "释放",
        )
    )
    return row


def build_parser():
    parser = argparse.ArgumentParser(
        description="使用 dlcv_infer_cpp.dll 的 C 接口验证目录中的支持格式模型"
    )
    parser.add_argument("--inputs-only", action="store_true",
                        help="仅检查 C 接口异常输入和结果释放，跳过模型目录与推理")
    parser.add_argument(
        "--model-root",
        default=str(DEFAULT_MODEL_ROOT),
        help="模型和测试图片目录，默认 Y:\\测试模型",
    )
    parser.add_argument(
        "--dll",
        help="dlcv_infer_cpp.dll 路径；未指定时按构建目录查找",
    )
    parser.add_argument(
        "--core-dll-dir",
        help="正式加密核心 DLL 所在目录；加入运行目录并核对实际加载路径",
    )
    parser.add_argument(
        "--configuration",
        choices=("Debug", "Release"),
        default=DEFAULT_CONFIGURATION,
        help="构建配置，默认 Debug",
    )
    parser.add_argument(
        "--device", type=int, default=DEFAULT_DEVICE, help="设备编号，默认 0"
    )
    parser.add_argument(
        "--threshold",
        type=float,
        default=DEFAULT_THRESHOLD,
        help="推理阈值，默认 0.5",
    )
    parser.add_argument(
        "--with-mask", action="store_true", help="返回 mask，默认关闭"
    )
    parser.add_argument(
        "--image-map",
        help="模型文件名到图片路径的 JSON 映射文件",
    )
    parser.add_argument(
        "--expected-failures",
        default=str(DEFAULT_EXPECTED_FAILURES),
        help="预期失败 JSON 配置；传入空字符串可禁用",
    )
    parser.add_argument(
        "--default-image",
        help="没有内置或 JSON 映射时使用的图片",
    )
    parser.add_argument(
        "--include-device-specific",
        action="store_true",
        help="同时纳入非通用 PLUS 的指定显卡架构与型号引擎（默认排除）",
    )
    parser.add_argument(
        "--output",
        help="结果 JSON 路径，默认写入系统临时目录的新子目录",
    )
    return parser


def discover_models(model_root, include_device_specific=False):
    models = []
    excluded = []
    for path in sorted(model_root.iterdir(), key=lambda path: path.name.lower()):
        if not path.is_file() or path.suffix.lower() not in SUPPORTED_EXTENSIONS:
            continue
        reason = EXCLUDED_MODELS.get(path.name.lower())
        if "1210-pcba-aoi" in path.stem.lower() or "整版大图" in path.stem:
            reason = "整板流程需要专用大图，排除在小图回归之外"
        elif (
            not include_device_specific
            and "_plus_" not in path.name.lower()
            and DEVICE_SPECIFIC_ENGINE_PATTERN.search(path.name)
        ):
            reason = DEVICE_SPECIFIC_ENGINE_REASON
        if reason:
            excluded.append({"模型": str(path), "原因": reason})
        else:
            models.append(path)
    return models, excluded


def main():
    configure_console()
    args = build_parser().parse_args()
    model_root = Path(args.model_root)
    if not args.inputs_only and not model_root.is_dir():
        print(f"模型目录不存在: {model_root}", file=sys.stderr)
        return 2

    try:
        dll_path = resolve_dll_path(args.dll, args.configuration)
        runtime_handles = add_runtime_directories(
            dll_path,
            args.configuration,
            args.core_dll_dir,
        )
        api = DlcvCApi(dll_path)
        run_invalid_input_checks(api)
        if args.inputs_only:
            print(f"C 接口异常输入和结果释放通过：{dll_path}")
            return 0
        image_map = load_image_map(args.image_map, model_root)
        expected_failures = load_expected_failures(args.expected_failures)
    except (OSError, ValueError, TypeError, RuntimeError, AttributeError, ctypes.ArgumentError) as exc:
        print(f"初始化失败: {exc}", file=sys.stderr)
        return 2

    models, excluded_models = discover_models(
        model_root,
        include_device_specific=args.include_device_specific,
    )
    for excluded in excluded_models:
        print(f"不纳入测试: {excluded['模型']}；{excluded['原因']}")
    if not models:
        print("没有找到适用测试模型", file=sys.stderr)
        return 2

    params = json.dumps(
        {
            "threshold": args.threshold,
            "with_mask": args.with_mask,
            "batch_size": 1,
        },
        ensure_ascii=False,
    ).encode("utf-8")

    print(f"DLL: {dll_path}")
    print(f"模型目录: {model_root}")
    print(f"模型数量: {len(models)}")
    print("支持格式: .dvt、.dvo、.dvst、.dvso")

    started = time.perf_counter()
    rows = []
    free_all_error = ""
    core_dll_paths = []
    core_dll_error = ""
    try:
        for index, model_path in enumerate(models, 1):
            try:
                image_path = choose_image(
                    model_path,
                    model_root,
                    image_map,
                    args.default_image,
                )
            except TestFailure as exc:
                row = {
                    "模型": str(model_path),
                    "扩展名": model_path.suffix.lower(),
                    "图片": "",
                    "加载": False,
                    "模型信息": False,
                    "结构化推理": False,
                    "JSON推理": False,
                    "结果一致": False,
                    "释放": False,
                    "样本数": None,
                    "目标数": None,
                    "错误阶段": exc.stage,
                    "错误": str(exc),
                    "结构化C预测": [],
                    "JSON C预测": [],
                    "统一预测": [],
                    "一致性差异": [],
                    "通过": False,
                }
            else:
                row = run_model(
                    api,
                    model_path,
                    image_path,
                    args.device,
                    params,
                )
            evaluate_expected_outcome(row, model_path.name, expected_failures)
            rows.append(row)

            if row["测试状态"] == "通过":
                print(
                    f"[{index}/{len(models)}] 通过 {model_path.name} "
                    f"目标={row['目标数']} "
                    "一致=是 "
                    f"加载={row['加载耗时秒']:.3f}s "
                    f"结构化={row['结构化推理耗时秒']:.3f}s "
                    f"JSON={row['JSON推理耗时秒']:.3f}s"
                )
            elif row["测试状态"] == "预期失败":
                print(
                    f"[{index}/{len(models)}] 预期失败 {model_path.name} "
                    f"阶段={row['错误阶段']} 错误={row['错误']}"
                )
            else:
                print(
                    f"[{index}/{len(models)}] 失败 {model_path.name} "
                    f"阶段={row['错误阶段']} 错误={row['错误']}"
                )
        if args.core_dll_dir:
            try:
                core_dll_paths = verify_loaded_core_dll(args.core_dll_dir)
                print("核心 DLL: " + ", ".join(str(path) for path in core_dll_paths))
            except TestFailure as exc:
                core_dll_error = str(exc)
                print(f"核心 DLL 路径检查失败: {core_dll_error}", file=sys.stderr)
    finally:
        try:
            api.library.dlcv_infer_cpp_free_all_models_c()
        except OSError as exc:
            free_all_error = str(exc)
            print(f"释放全部模型失败: {free_all_error}", file=sys.stderr)

    duration = round(time.perf_counter() - started, 3)
    passed = sum(1 for row in rows if row["通过"])
    expected_failed = sum(1 for row in rows if row["测试状态"] == "预期失败")
    unexpected_failed = sum(1 for row in rows if row["测试状态"] == "意外失败")
    unexpected_passed = sum(
        1 for row in rows if row["测试状态"] == "预期失败未发生"
    )
    matched = sum(1 for row in rows if row["符合预期"])
    extension_counts = Counter(row["扩展名"] for row in rows)
    summary = {
        "DLL": str(dll_path),
        "模型目录": str(model_root),
        "文件数": len(rows),
        "不纳入测试": excluded_models,
        "扩展名统计": dict(sorted(extension_counts.items())),
        "全部步骤通过": passed,
        "结果一致": sum(1 for row in rows if row["结果一致"]),
        "预期失败": expected_failed,
        "意外失败": unexpected_failed,
        "预期失败未发生": unexpected_passed,
        "符合预期": matched,
        "释放全部模型": not free_all_error,
        "释放全部模型错误": free_all_error,
        "核心 DLL": [str(path) for path in core_dll_paths],
        "核心 DLL 路径检查": (
            "通过" if args.core_dll_dir and not core_dll_error
            else "失败" if args.core_dll_dir
            else "未检查"
        ),
        "核心 DLL 路径错误": core_dll_error,
        "总耗时秒": duration,
        "数值比较": {
            "相对容差": FLOAT_RELATIVE_TOLERANCE,
            "绝对容差": FLOAT_TOLERANCES,
        },
        "mask比较": "默认关闭 mask；只比较 with_mask 状态，不比较 mask 内容",
    }
    report = {"汇总": summary, "结果": rows}

    if args.output is None:
        args.output = Path(tempfile.mkdtemp(prefix="openivs-c-api-")) / "dlcv_infer_c_api_test_result.json"
    if args.output:
        output_path = Path(args.output).resolve()
        output_path.parent.mkdir(parents=True, exist_ok=True)
        output_path.write_text(
            json.dumps(report, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        print(f"结果文件: {output_path}")

    print(
        f"汇总: 总数={len(rows)} 通过={passed} 预期失败={expected_failed} "
        f"意外失败={unexpected_failed} 预期失败未发生={unexpected_passed} "
        f"耗时={duration:.3f}s"
    )
    del runtime_handles
    return 0 if matched == len(rows) and not free_all_error and not core_dll_error else 1


if __name__ == "__main__":
    raise SystemExit(main())
