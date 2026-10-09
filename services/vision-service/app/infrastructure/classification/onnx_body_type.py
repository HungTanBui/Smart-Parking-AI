"""Phân loại kiểu thân ô tô (Sedan / SUV / ...) bằng MobileNetV3 xuất ONNX (training/body_type). Nhãn, cỡ ảnh và cách
chuẩn hoá đọc từ file .json đi kèm model."""
from __future__ import annotations

import json
from pathlib import Path

import cv2
import numpy as np
import onnxruntime as ort

from app.domain.vehicle import BodyType


class OnnxBodyTypeClassifier:
    def __init__(self, model_path: str, threads: int = 0):
        meta = json.loads(Path(model_path).with_suffix(".json").read_text(encoding="utf-8"))
        self._labels = [BodyType(label) for label in meta["labels"]]
        self._size = tuple(meta["input"])
        self._mean = np.array(meta["mean"], np.float32)
        self._std = np.array(meta["std"], np.float32)
        options = ort.SessionOptions()
        options.add_session_config_entry("session.intra_op.allow_spinning", "0")
        if threads:
            options.intra_op_num_threads = threads
        self._session = ort.InferenceSession(model_path, options, providers=["CPUExecutionProvider"])
        self._input = self._session.get_inputs()[0].name

    def classify(self, vehicle_image: np.ndarray) -> tuple[BodyType, float]:
        rgb = cv2.cvtColor(cv2.resize(vehicle_image, self._size, interpolation=cv2.INTER_AREA), cv2.COLOR_BGR2RGB)
        x = ((rgb.astype(np.float32) / 255.0 - self._mean) / self._std).transpose(2, 0, 1)[None]
        probs = self._session.run(None, {self._input: x})[0][0]
        k = int(probs.argmax())
        return self._labels[k], float(probs[k])
