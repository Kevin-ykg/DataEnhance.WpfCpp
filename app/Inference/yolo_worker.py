"""在独立进程中运行 Ultralytics 的预处理、推理、NMS 和掩码解码。"""

import json
import os
import sys
from contextlib import redirect_stdout
from pathlib import Path

# 协议使用原始标准输出。推理库和诊断信息重定向到标准错误。
WIRE = sys.stdout
PREFIX = "DATAENHANCE "


def reply(**result):
    print(PREFIX + json.dumps(result, ensure_ascii=False, allow_nan=False), file=WIRE, flush=True)


def prepare(model_path, task):
    """每个进程只创建一次预测器。C# 在收到就绪消息后才开始发图像请求。"""
    reply(stage="导入推理依赖")
    import numpy as np
    import torch
    from ultralytics import YOLO

    engine = model_path.suffix.lower() == ".engine"
    if engine:
        import tensorrt as trt

        if not torch.cuda.is_available():
            raise RuntimeError("TensorRT 需要本机 NVIDIA GPU、兼容的 CUDA 和 TensorRT。")
        runtime = f"TensorRT {trt.__version__} · {torch.cuda.get_device_name(0)}"
    else:
        import onnxruntime as ort

        runtime = f"ONNX Runtime {ort.__version__} · CPU"

    yolo = YOLO(str(model_path), task=task)
    predictor = yolo.task_map[task]["predictor"](overrides={
        "model": str(model_path), "task": task, "mode": "predict",
        "device": 0 if engine else "cpu", "rect": False, "retina_masks": True,
        "batch": 1, "imgsz": 640, "conf": 0.25, "verbose": False, "save": False,
    })
    reply(stage="加载 TensorRT 引擎" if engine else "加载 YOLO ONNX")
    predictor.setup_model(str(model_path), verbose=False)
    reply(stage="验证模型任务与张量接口")
    backend = getattr(predictor.model, "backend", predictor.model)
    metadata = getattr(backend, "metadata", {}) or {}
    actual_task = metadata.get("task")
    if actual_task and actual_task != task:
        raise ValueError(f"模型任务为 {actual_task}，当前标注任务为 {task}。")

    # 静态输入使用导出尺寸。动态 TensorRT 无尺寸元数据时使用已分配的 profile 输入。
    if engine:
        shape = tuple(backend.bindings[getattr(backend, "input", "images")].shape)
    else:
        inputs = backend.session.get_inputs()
        if len(inputs) != 1:
            raise ValueError("YOLO ONNX 模型应有一个图像输入。")
        shape = tuple(inputs[0].shape)
    if len(shape) != 4 or isinstance(shape[1], int) and shape[1] != 3:
        raise ValueError(f"预期 NCHW RGB 图像输入，模型张量尺寸为 {shape}。")
    if all(isinstance(dim, (int, np.integer)) and dim > 0 for dim in shape[2:]) and (
        not getattr(backend, "dynamic", False) or "imgsz" not in metadata
    ):
        predictor.args.imgsz = list(shape[2:])
        if not getattr(backend, "dynamic", False):
            predictor.model.imgsz = predictor.args.imgsz
    elif "imgsz" in metadata:
        predictor.args.imgsz = metadata["imgsz"]
    if metadata.get("names") and not getattr(backend, "end2end", False) and not (metadata.get("args") or {}).get("nms"):
        adapt_raw_heads(predictor, task, len(predictor.model.names))
    return predictor, runtime, bool(metadata.get("names"))


def adapt_raw_heads(predictor, task, classes):
    # 从类别数、掩码原型和角度字段识别 [B,N,C] 导出，统一交给现有 YOLO 后处理。
    inference = predictor.inference

    def infer(*args, **kwargs):
        result = inference(*args, **kwargs)
        group = isinstance(result, (list, tuple))
        boxes = result[0] if group else result
        channels = 4 + classes + (1 if task == "obb" else 0)
        if task == "segment" and group and len(result) == 2:
            channels += result[1].shape[1]
        if boxes.ndim != 3 or boxes.shape[-1] != channels or boxes.shape[1] == channels:
            return result
        normalized = boxes.transpose(1, 2).contiguous()
        return [normalized, *result[1:]] if group else normalized

    predictor.inference = infer


def predict(predictor, image_path, task, known_names, confidence):
    """以原图宽、高和像素顶点返回候选，供托管端核对当前图像版本后使用。"""
    import cv2
    import numpy as np

    # imdecode 忽略 EXIF 方向，点坐标与 WPF 画布的原始像素坐标一致。
    image = cv2.imdecode(np.fromfile(image_path, dtype=np.uint8), cv2.IMREAD_COLOR | cv2.IMREAD_IGNORE_ORIENTATION)
    if image is None:
        raise ValueError("无法解码当前图像。")
    predictor.args.conf = confidence
    result = predictor(source=image, stream=False)[0]
    if task == "obb":
        if result.obb is None:
            raise ValueError("模型未返回旋转框，请检查模型导出任务。")
        detections = result.obb
        polygons = detections.xyxyxyxy.cpu().numpy()
    else:
        if result.boxes is None:
            raise ValueError("模型未返回检测框，请检查模型导出任务。")
        detections = result.boxes
        if task == "segment":
            if len(detections) and result.masks is None:
                raise ValueError("模型未返回实例掩码，请选择实例分割模型。")
            polygons = [] if result.masks is None else result.masks.xy
        else:
            polygons = [((x0, y0), (x1, y0), (x1, y1), (x0, y1))
                        for x0, y0, x1, y1 in detections.xyxy.cpu().tolist()]
    height, width = image.shape[:2]
    objects = []
    for class_id, score, polygon in zip(detections.cls.cpu().tolist(), detections.conf.cpu().tolist(), polygons):
        polygon = np.asarray(polygon, dtype=np.float32).reshape(-1, 2)
        if len(polygon) < 3 or not np.isfinite(polygon).all() or not np.isfinite(score) or not np.isfinite(class_id):
            continue
        if task == "segment":
            perimeter = cv2.arcLength(polygon, True)
            polygon = cv2.approxPolyDP(polygon, max(0.5, perimeter * 0.001), True).reshape(-1, 2)
            polygon = polygon.clip([0, 0], [width, height])
        class_id = int(class_id)
        if len(polygon) >= 3 and class_id >= 0 and score >= confidence:
            name = result.names.get(class_id) if known_names else None
            objects.append(dict(id=class_id, name=name, score=score, points=polygon.tolist()))

    return dict(width=width, height=height, objects=objects)


def main():
    model_path = Path(sys.argv[1]).resolve(strict=True)
    task = sys.argv[2]
    if model_path.suffix.lower() not in (".onnx", ".engine") or task not in ("detect", "segment", "obb"):
        raise ValueError("请选择 Det、Seg 或 Obb 的 YOLO ONNX/TensorRT 模型。")
    addon = Path(__file__).resolve().parent / "python-packages"
    if sys.version_info[:2] == (3, 10) and sys.maxsize > 2**32 and addon.is_dir():
        sys.path.append(str(addon))
    os.environ["YOLO_AUTOINSTALL"] = "false"
    os.environ["YOLO_OFFLINE"] = "true"
    with redirect_stdout(sys.stderr):
        predictor, runtime, known_names = prepare(model_path, task)
        reply(ok=True, runtime=runtime)
        # 单图失败只返回该请求的错误，后续图像继续沿用已加载的模型和运行时。
        for request_line in sys.stdin:
            try:
                request = json.loads(request_line)
                confidence = float(request["confidence"])
                if not 0 <= confidence <= 1:
                    raise ValueError("置信度范围为 0–1。")
                reply(ok=True, **predict(predictor, request["image"], task, known_names, confidence))
            except Exception as error:
                reply(ok=False, error=str(error))


if __name__ == "__main__":
    try:
        main()
    except ModuleNotFoundError as error:
        reply(ok=False, error=f"所选 Python 环境缺少 {error.name}。在「模型」中配置训练环境的 python.exe。")
        sys.exit(1)
    except Exception as error:
        reply(ok=False, error=str(error))
        sys.exit(1)
