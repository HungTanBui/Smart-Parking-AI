"""Đọc chữ trên giấy tờ (cà vẹt) bằng EasyOCR tiếng Anh. Chỉ dùng model có sẵn trong thư mục, không tự tải.

Nhãn song ngữ nhưng phần tiếng Anh trong ngoặc là mỏ neo → model tiếng Anh đủ dùng (bỏ dấu tiếng Việt cũng được).
"""
from __future__ import annotations

import threading
from pathlib import Path

import cv2
import numpy as np

from app.domain.registration import TextBox

REGION_SCALE = 3        # đọc lại vùng giá trị phóng ×3
REGION_PAD = 0.15       # nới vùng cắt: tỉ lệ chiều cao vùng (ít nhất 4 px) mỗi phía


class EasyOcrDocumentReader:
    def __init__(self, model_dir: str | Path, use_gpu: bool = False):
        import easyocr      # nạp muộn: PyTorch nặng, chỉ cần khi thật sự mở API đọc cà vẹt

        self._reader = easyocr.Reader(["en"], gpu=use_gpu, model_storage_directory=str(model_dir),
                                      download_enabled=False, verbose=False)
        # Reader dùng chung giữa các request → một lượt đọc tại một thời điểm.
        self._lock = threading.Lock()

    def read(self, image: np.ndarray) -> list[TextBox]:
        with self._lock:
            detections = self._reader.readtext(image)
        return [TextBox(text.strip(), _box(polygon), float(conf)) for polygon, text, conf in detections
                if text.strip()]

    def read_region(self, image: np.ndarray, box, allowlist: str) -> list[TextBox]:
        h, w = image.shape[:2]
        pad = max(4.0, (box[3] - box[1]) * REGION_PAD)
        x1, y1 = max(0, int(box[0] - pad)), max(0, int(box[1] - pad))
        x2, y2 = min(w, int(box[2] + pad)), min(h, int(box[3] + pad))
        if x2 <= x1 or y2 <= y1:
            return []
        scaled = cv2.resize(image[y1:y2, x1:x2], None, fx=REGION_SCALE, fy=REGION_SCALE,
                            interpolation=cv2.INTER_CUBIC)
        try:
            with self._lock:
                detections = self._reader.readtext(scaled, allowlist=allowlist)
                if not detections:      # vùng quá hẹp để model tìm chữ → đọc nguyên vùng như một dòng
                    gray = cv2.cvtColor(scaled, cv2.COLOR_BGR2GRAY) if scaled.ndim == 3 else scaled
                    height, width = gray.shape[:2]
                    detections = self._reader.recognize(gray, [[0, width, 0, height]], [], allowlist=allowlist)
        except Exception:   # đọc lại chỉ là bước cải thiện: lỗi thì giữ kết quả lần đầu
            return []
        result = []
        for polygon, text, conf in detections:
            if text.strip():
                bx1, by1, bx2, by2 = _box(polygon)
                result.append(TextBox(text.strip(), (x1 + bx1 / REGION_SCALE, y1 + by1 / REGION_SCALE,
                                                     x1 + bx2 / REGION_SCALE, y1 + by2 / REGION_SCALE), float(conf)))
        return result


    def read_region_variants(self, image: np.ndarray, box, allowlist: str) -> list[list[TextBox]]:
        return [self.read_region(image, box, allowlist)]


def _box(polygon) -> tuple[float, float, float, float]:
    xs = [float(p[0]) for p in polygon]
    ys = [float(p[1]) for p in polygon]
    return min(xs), min(ys), max(xs), max(ys)
