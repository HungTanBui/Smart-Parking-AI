"""Phát hiện xe và vùng biển số bằng YOLOv8 xuất ONNX, chạy qua ONNX Runtime – không cần PyTorch / Ultralytics lúc
chạy service (nhanh hơn trên CPU, image Docker nhỏ hơn nhiều). Xuất model: `python -m training.export_onnx`.
Tiền / hậu xử lý giống Ultralytics: letterbox về imgsz, RGB 0..1, lọc ngưỡng, NMS theo từng lớp."""
from __future__ import annotations

import os

import cv2
import numpy as np
import onnxruntime as ort

from app.application.ports import Detection
from app.domain.vehicle import VehicleType

# Lớp COCO của yolov8n: 2 = car, 3 = motorcycle, 5 = bus, 7 = truck.
COCO_VEHICLES = {2: VehicleType.CAR, 3: VehicleType.MOTORBIKE, 5: VehicleType.BUS, 7: VehicleType.TRUCK}
CONFIDENCE = 0.25
NMS_IOU = 0.45
PAD_VALUE = 114
STRIDE = 32


def session_options(threads: int = 0) -> ort.SessionOptions:
    """Service chạy 3 model ONNX nối tiếp nhau (xe → biển → chữ). Mặc định luồng của ONNX Runtime quay vòng chờ việc
    sau mỗi lần chạy và giành CPU với model kế tiếp → chậm ~3 lần (đo: tìm xe + tìm biển 262 ms → 74 ms khi tắt).
    Giới hạn số luồng (mặc định tối đa 4 hoặc theo VISION_ONNX_THREADS) để tránh tranh chấp CPU trên host nhiều nhân."""
    options = ort.SessionOptions()
    options.add_session_config_entry("session.intra_op.allow_spinning", "0")
    if threads <= 0:
        env_threads = int(os.environ.get("VISION_ONNX_THREADS", "0") or 0)
        threads = env_threads if env_threads > 0 else min(4, os.cpu_count() or 2)
    options.intra_op_num_threads = threads
    return options


class OnnxYolo:
    def __init__(self, path: str, imgsz: int = 640, threads: int = 0):
        self._session = ort.InferenceSession(path, session_options(threads), providers=["CPUExecutionProvider"])
        model_input = self._session.get_inputs()[0]
        self._input = model_input.name
        fixed = model_input.shape[2]
        # Model xuất cỡ cố định thì phải dùng đúng cỡ vuông đó; model xuất "dynamic" thì như Ultralytics: chỉ đệm cạnh
        # ngắn tới bội số 32 (ảnh 16:9 → 640x384) – nhanh hơn và cho kết quả giống bản PyTorch.
        self.rect = not isinstance(fixed, int)
        self.imgsz = imgsz if self.rect else fixed

    def predict(self, image: np.ndarray, conf: float = CONFIDENCE, imgsz: int | None = None
                ) -> list[tuple[tuple[float, ...], float, int]]:
        """→ [(x1, y1, x2, y2), điểm, lớp] theo pixel ảnh gốc, đã lọc trùng (NMS)."""
        blob, scale, left, top = letterbox(image, imgsz or self.imgsz, self.rect)
        out = self._session.run(None, {self._input: blob})[0][0].T          # (8400, 4 + số lớp)
        scores = out[:, 4:]
        classes = scores.argmax(axis=1)
        best = scores[np.arange(len(scores)), classes]
        keep = best >= conf
        if not keep.any():
            return []
        boxes, best, classes = out[keep, :4], best[keep], classes[keep]
        xyxy = np.column_stack([boxes[:, 0] - boxes[:, 2] / 2, boxes[:, 1] - boxes[:, 3] / 2,
                                boxes[:, 0] + boxes[:, 2] / 2, boxes[:, 1] + boxes[:, 3] / 2])
        xyxy = (xyxy - [left, top, left, top]) / scale
        h, w = image.shape[:2]
        xyxy = np.clip(xyxy, 0, [w, h, w, h])
        found = []
        for cls in np.unique(classes):    # lọc trùng trong từng lớp như Ultralytics
            idx = np.where(classes == cls)[0]
            rects = [[float(x1), float(y1), float(x2 - x1), float(y2 - y1)] for x1, y1, x2, y2 in xyxy[idx]]
            for k in np.array(cv2.dnn.NMSBoxes(rects, best[idx].tolist(), conf, NMS_IOU)).flatten():
                i = idx[int(k)]
                found.append((tuple(float(v) for v in xyxy[i]), float(best[i]), int(cls)))
        return sorted(found, key=lambda d: d[1], reverse=True)


def letterbox(image: np.ndarray, size: int, rect: bool = False) -> tuple[np.ndarray, float, int, int]:
    h, w = image.shape[:2]
    scale = min(size / h, size / w)
    nh, nw = round(h * scale), round(w * scale)
    out_h, out_w = (-(-nh // STRIDE) * STRIDE, -(-nw // STRIDE) * STRIDE) if rect else (size, size)
    top, left = (out_h - nh) // 2, (out_w - nw) // 2
    canvas = np.full((out_h, out_w, 3), PAD_VALUE, np.uint8)
    canvas[top:top + nh, left:left + nw] = cv2.resize(image, (nw, nh), interpolation=cv2.INTER_LINEAR)
    blob = canvas[:, :, ::-1].transpose(2, 0, 1)[None].astype(np.float32) / 255.0   # BGR → RGB, CHW
    return np.ascontiguousarray(blob), scale, left, top


class OnnxVehicleDetector:
    """imgsz / conf / shared như YoloVehicleDetector (camera cổng 640 / 0.25, camera khu đỗ 1280 / 0.10)."""

    def __init__(self, path: str, imgsz: int = 640, conf: float = CONFIDENCE,
                 shared: "OnnxVehicleDetector | None" = None):
        self._model = shared._model if shared else OnnxYolo(path, imgsz)
        self._imgsz, self._conf = imgsz, conf

    def detect(self, image) -> list[Detection]:
        return [Detection(box, score, COCO_VEHICLES[cls])
                for box, score, cls in self._model.predict(image, self._conf, self._imgsz) if cls in COCO_VEHICLES]


class OnnxPlateDetector:
    def __init__(self, path: str):
        self._model = OnnxYolo(path)

    def detect(self, image) -> list[Detection]:
        return [Detection(box, score) for box, score, _ in self._model.predict(image)]
