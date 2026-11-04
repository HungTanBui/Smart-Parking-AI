"""Quét mặt bằng model ONNX của OpenCV Zoo, chạy qua cv2 (không cần thêm thư viện):
YuNet (2023mar, MIT) tìm mặt + 5 điểm mốc; SFace (2021dec, Apache 2.0) căn thẳng mặt về 112×112 và trích vector 128 chiều.
"""
from __future__ import annotations

import threading
from itertools import chain

import cv2
import numpy as np

from app.domain.face import Face

# Ảnh selfie điện thoại có thể tới 4000 px: tìm mặt trên ảnh thu nhỏ (nhanh), căn mặt trên ảnh gốc (giữ chi tiết).
DETECT_MAX_SIDE = 640
DETECT_SCORE_THRESHOLD = 0.6     # lọc thô; luật chọn mặt dùng MIN_DETECTION_SCORE trong domain
DETECT_NMS_THRESHOLD = 0.3
DETECT_TOP_K = 50
# Lượt 2: cắt vùng quanh từng mặt (gấp REFINE_MARGIN lần khung mặt) trên ảnh gốc, đưa về REFINE_SIDE px rồi tìm lại →
# 5 điểm mốc luôn đo ở cùng một cỡ mặt. Chỉ một lượt thì mặt 160 px trên ảnh 1280 px bị thu còn 80 px: tỉ lệ lệch mũi
# của cùng một khuôn mặt dao động 0,26–0,52 tuỳ cỡ ảnh, làm hỏng kiểm tra nhìn thẳng / quay đầu.
REFINE_MARGIN = 2.0
REFINE_SIDE = 320


class YuNetFaceDetector:
    def __init__(self, model_path: str):
        self._net = cv2.FaceDetectorYN.create(model_path, "", (320, 320), DETECT_SCORE_THRESHOLD,
                                              DETECT_NMS_THRESHOLD, DETECT_TOP_K)
        # setInputSize + detect trên cùng một net: hai luồng gọi xen nhau → OpenCV 5 báo "buf.shape() == m.shape()".
        self._lock = threading.Lock()

    def detect(self, image: np.ndarray) -> list[Face]:
        h, w = image.shape[:2]
        scale = min(1.0, DETECT_MAX_SIDE / max(h, w))
        with self._lock:
            return [self._refine(image, face) or face for face in self._run(image, scale, 0.0, 0.0)]

    def _run(self, image: np.ndarray, scale: float, offset_x: float, offset_y: float) -> list[Face]:
        """Tìm mặt trên ảnh đã đổi cỡ theo scale; trả toạ độ theo ảnh gốc (cộng offset của vùng cắt)."""
        h, w = image.shape[:2]
        resized = image if scale == 1.0 else cv2.resize(image, (max(1, round(w * scale)), max(1, round(h * scale))),
                                                        interpolation=cv2.INTER_AREA if scale < 1 else cv2.INTER_LINEAR)
        self._net.setInputSize((resized.shape[1], resized.shape[0]))
        _, rows = self._net.detect(resized)
        faces = []
        for row in rows if rows is not None else []:
            values = [float(v) / scale for v in row[:14]]
            x, y, fw, fh = values[0] + offset_x, values[1] + offset_y, values[2], values[3]
            landmarks = tuple((values[i] + offset_x, values[i + 1] + offset_y) for i in range(4, 14, 2))
            faces.append(Face((x, y, x + fw, y + fh), float(row[14]), landmarks))
        return faces

    def _refine(self, image: np.ndarray, face: Face) -> Face | None:
        h, w = image.shape[:2]
        cx, cy = (face.box[0] + face.box[2]) / 2, (face.box[1] + face.box[3]) / 2
        half = max(face.width, face.height) * REFINE_MARGIN / 2
        x1, y1 = max(0, int(cx - half)), max(0, int(cy - half))
        x2, y2 = min(w, int(cx + half)), min(h, int(cy + half))
        if x2 - x1 < 8 or y2 - y1 < 8:
            return None
        crop = image[y1:y2, x1:x2]
        found = self._run(crop, REFINE_SIDE / max(crop.shape[:2]), x1, y1)
        # Mặt gần tâm vùng cắt nhất = chính mặt đang tinh chỉnh (vùng cắt có thể dính một phần mặt bên cạnh).
        return min(found, key=lambda f: abs((f.box[0] + f.box[2]) / 2 - cx) + abs((f.box[1] + f.box[3]) / 2 - cy),
                   default=None)


class SFaceEmbedder:
    def __init__(self, model_path: str):
        self._net = cv2.FaceRecognizerSF.create(model_path, "")
        self._lock = threading.Lock()

    def embed(self, image: np.ndarray, face: Face) -> list[float]:
        x1, y1, x2, y2 = face.box
        row = np.array([[x1, y1, x2 - x1, y2 - y1, *chain.from_iterable(face.landmarks), face.score]], np.float32)
        with self._lock:
            aligned = self._net.alignCrop(image, row)
            return self._net.feature(aligned).flatten().astype(float).tolist()
