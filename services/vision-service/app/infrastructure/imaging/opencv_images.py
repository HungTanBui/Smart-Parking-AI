"""Thao tác ảnh bằng OpenCV: giải mã, cắt vùng, làm rõ chữ trước OCR, nén JPEG, đo độ nét / độ sáng."""
from __future__ import annotations

import cv2
import numpy as np

MIN_PLATE_WIDTH, MIN_PLATE_HEIGHT = 150, 80
MEASURE_SIZE = (112, 112)   # cùng cỡ mặt đã căn của SFace → ngưỡng độ nét không phụ thuộc độ phân giải


class OpenCvImages:
    def decode(self, data: bytes) -> np.ndarray | None:
        if not data:
            return None
        return cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)

    def size(self, image: np.ndarray) -> tuple[int, int]:
        h, w = image.shape[:2]
        return w, h

    def crop(self, image: np.ndarray, box) -> np.ndarray | None:
        h, w = image.shape[:2]
        x1, y1 = max(0, int(box[0])), max(0, int(box[1]))
        x2, y2 = min(w, int(box[2])), min(h, int(box[3]))
        if x2 <= x1 or y2 <= y1:
            return None
        return image[y1:y2, x1:x2]

    def enhance_for_ocr(self, plate_image: np.ndarray) -> np.ndarray:
        """Phóng to biển nhỏ, xám + CLAHE tăng tương phản, khử nhiễu nhẹ giữ nét chữ mảnh."""
        h, w = plate_image.shape[:2]
        if w < MIN_PLATE_WIDTH or h < MIN_PLATE_HEIGHT:
            plate_image = cv2.resize(plate_image, (w * 2, h * 2), interpolation=cv2.INTER_CUBIC)
        gray = cv2.cvtColor(plate_image, cv2.COLOR_BGR2GRAY)
        enhanced = cv2.createCLAHE(clipLimit=3.0, tileGridSize=(8, 8)).apply(gray)
        return cv2.cvtColor(cv2.GaussianBlur(enhanced, (3, 3), 0), cv2.COLOR_GRAY2BGR)

    def encode_jpeg(self, image: np.ndarray) -> bytes | None:
        ok, buffer = cv2.imencode(".jpg", image)
        return buffer.tobytes() if ok else None

    def upscale(self, image: np.ndarray, factor: int) -> np.ndarray:
        h, w = image.shape[:2]
        return cv2.resize(image, (w * factor, h * factor), interpolation=cv2.INTER_CUBIC)

    def rotate(self, image: np.ndarray, quarter_turns: int) -> np.ndarray:
        code = {1: cv2.ROTATE_90_CLOCKWISE, 2: cv2.ROTATE_180, 3: cv2.ROTATE_90_COUNTERCLOCKWISE}.get(quarter_turns % 4)
        return image if code is None else cv2.rotate(image, code)

    def sharpness(self, image: np.ndarray) -> float:
        gray = cv2.cvtColor(cv2.resize(image, MEASURE_SIZE, interpolation=cv2.INTER_AREA), cv2.COLOR_BGR2GRAY)
        return float(cv2.Laplacian(gray, cv2.CV_64F).var())

    def brightness(self, image: np.ndarray) -> float:
        return float(cv2.cvtColor(image, cv2.COLOR_BGR2GRAY).mean())
