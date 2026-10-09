"""Đọc chữ biển số bằng model CRNN train riêng cho biển VN (training/plate_ocr), chạy qua ONNX Runtime – không cần
PyTorch lúc chạy service. Biển 2 dòng trả 2 đoạn chữ (dòng trên, dòng dưới) để luật biển số phân biệt 29A-061.31
(ô tô) với 59X1-1234 (xe máy cũ).

Biển xanh / đỏ (chữ trắng trên nền tối) hiếm trong dữ liệu train → đọc cả ảnh gốc lẫn ảnh đảo màu (một lần chạy, batch 2)
rồi giữ cách đọc tự tin hơn."""
from __future__ import annotations

import math

import numpy as np
import onnxruntime as ort

from app.domain.plate import TextSegment
from app.infrastructure.ocr.plate_lines import ctc_decode, is_two_line, model_input, to_gray


class CrnnReader:
    def __init__(self, model_path: str, threads: int = 0):
        options = ort.SessionOptions()
        options.add_session_config_entry("session.intra_op.allow_spinning", "0")   # xem onnx_yolo.session_options
        if threads:
            options.intra_op_num_threads = threads
        self._session = ort.InferenceSession(model_path, options, providers=["CPUExecutionProvider"])
        self._input = self._session.get_inputs()[0].name

    def read(self, plate_image: np.ndarray) -> list[TextSegment]:
        h, w = plate_image.shape[:2]
        gray = to_gray(plate_image)
        batch = np.stack([model_input(gray), model_input(255 - gray)])
        decoded = [(p, ctc_decode(p)) for p in self._session.run(None, {self._input: batch})[0]]   # p: (T, lớp)
        probs, chars = max(decoded, key=lambda d: math.prod(q for _, q, _ in d[1]) if d[1] else 0.0)
        if is_two_line(w, h):
            middle = probs.shape[0] / 2   # nửa trái ảnh đầu vào = dòng trên (plate_lines.single_line)
            lines = [[c for c in chars if c[2] < middle], [c for c in chars if c[2] >= middle]]
        else:
            lines = [chars]
        # Độ tin cậy của một dòng = tích xác suất từng ký tự ≈ xác suất đọc đúng CẢ dòng.
        return [TextSegment("".join(c for c, _, _ in line), math.prod(p for _, p, _ in line))
                for line in lines if line]
