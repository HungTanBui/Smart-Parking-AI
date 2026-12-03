"""Đọc chữ trên ảnh biển số bằng EasyOCR: thử nhiều biến thể ảnh, giữ biến thể có độ tin cậy trung bình cao nhất."""
from __future__ import annotations

import cv2
import easyocr
import numpy as np

from app.domain.plate import TextSegment

SHARPEN = np.array([[0, -1, 0], [-1, 5, -1], [0, -1, 0]])
MIN_HEIGHT_PX = 64


def ocr_variants(plate_image: np.ndarray) -> list[np.ndarray]:
    """Ảnh xám tăng tương phản, nhị phân Otsu (+ đảo màu cho biển nền tối), ngưỡng thích nghi, làm nét."""
    gray = cv2.cvtColor(plate_image, cv2.COLOR_BGR2GRAY) if plate_image.ndim == 3 else plate_image.copy()
    h, w = gray.shape[:2]
    if h < MIN_HEIGHT_PX:
        gray = cv2.resize(gray, (int(w * MIN_HEIGHT_PX / h), MIN_HEIGHT_PX), interpolation=cv2.INTER_CUBIC)
    clahe = cv2.createCLAHE(clipLimit=3.0, tileGridSize=(8, 8)).apply(cv2.GaussianBlur(gray, (3, 3), 0))
    _, otsu = cv2.threshold(clahe, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    adaptive = cv2.adaptiveThreshold(clahe, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY, 15, 8)
    return [clahe, otsu, cv2.bitwise_not(otsu), adaptive, cv2.filter2D(clahe, -1, SHARPEN)]


class EasyOcrReader:
    def __init__(self, use_gpu: bool):
        self._reader = easyocr.Reader(["en"], gpu=use_gpu)

    def read(self, plate_image: np.ndarray) -> list[TextSegment]:
        best: list[TextSegment] = []
        best_score = 0.0
        for variant in ocr_variants(plate_image):
            try:
                detections = self._reader.readtext(variant)
            except Exception:   # một biến thể lỗi không làm hỏng cả lượt đọc
                continue
            if not detections:
                continue
            segments = [TextSegment(text, float(conf), _box(polygon)) for polygon, text, conf in detections]
            score = sum(s.confidence for s in segments) / len(segments)
            if score > best_score:
                best, best_score = segments, score
        return best


def _box(polygon) -> tuple[float, float, float, float]:
    xs = [float(p[0]) for p in polygon]
    ys = [float(p[1]) for p in polygon]
    return min(xs), min(ys), max(xs), max(ys)
