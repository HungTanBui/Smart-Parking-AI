"""Đọc chữ trên giấy tờ (cà vẹt) bằng RapidOCR (PP-OCR chạy ONNX Runtime, không cần PyTorch – chạy được trong Docker).

Model PP-OCR nằm sẵn trong gói rapidocr, không tải thêm. Model đọc được chữ Latin có dấu ở mức đủ để so nhãn
("Nhān hiu(Brand): ISUZU", "Màu son (Color): Tráng Đen") – phần tiếng Anh trong ngoặc là mỏ neo chính.
"""
from __future__ import annotations

import threading

import cv2
import numpy as np

from app.domain.registration import CharBox, TextBox

REGION_PAD = 0.15       # nới vùng cắt: tỉ lệ chiều cao vùng (ít nhất 4 px) mỗi phía
# Nhiều luồng hơn không nhanh hơn (đo trên máy 22 nhân: 4 luồng ~1,6 s/ảnh, 8 luồng ~1,7 s) mà tranh CPU với
# các model khác trong cùng tiến trình.
THREADS = 4


# RapidOCR nhớ cờ use_det / use_cls / use_rec của lần gọi trước → mọi lần gọi đều truyền đủ.
_FULL = {"use_det": True, "use_cls": False, "use_rec": True}
_REC_ONLY = {"use_det": False, "use_cls": False, "use_rec": True}


class RapidOcrDocumentReader:
    def __init__(self, threads: int = THREADS):
        from rapidocr import RapidOCR       # nạp muộn: chỉ cần khi mở API đọc cà vẹt

        self._engine = RapidOCR(params={
            "Global.use_cls": False,        # ảnh đã được use case thử xoay 0/90/180/270° – bỏ bước xoay từng dòng
            "Global.log_level": "warning",
            "EngineConfig.onnxruntime.intra_op_num_threads": threads,
            "EngineConfig.onnxruntime.inter_op_num_threads": 1,
        })
        # Phiên ONNX dùng chung giữa các request → một lượt đọc tại một thời điểm.
        self._lock = threading.Lock()

    def read(self, image: np.ndarray) -> list[TextBox]:
        with self._lock:
            result = self._engine(image, **_FULL, return_word_box=True, return_single_char_box=True)
        return _boxes(result, 0.0, 0.0, 1.0)

    def read_region(self, image: np.ndarray, box, allowlist: str) -> list[TextBox]:
        """Vùng giá trị là MỘT dòng chữ → chỉ chạy bước nhận dạng. Chạy cả bước tìm chữ trên dải hẹp rất chậm: RapidOCR
        phóng ảnh cho cạnh ngắn ≥ 736 px (dải 25×300 px thành ~736×8800 px, ~3 s)."""
        crop = _crop(image, box)
        return self._recognize_region(*crop, allowlist) if crop is not None else []

    def read_region_variants(self, image: np.ndarray, box, allowlist: str) -> list[list[TextBox]]:
        crop = _crop(image, box)
        if crop is None:
            return [[], [], []]
        pixels, bounds = crop

        def contrast():
            gray = cv2.cvtColor(pixels, cv2.COLOR_BGR2GRAY) if pixels.ndim == 3 else pixels
            enhanced = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8)).apply(gray)
            return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)

        variants = (lambda: pixels,
                    lambda: cv2.resize(pixels, None, fx=2, fy=2, interpolation=cv2.INTER_CUBIC),
                    contrast)
        results = []
        for make_variant in variants:
            try:
                results.append(self._recognize_region(make_variant(), bounds, allowlist))
            except Exception:
                results.append([])
        return results

    def _recognize_region(self, pixels, bounds, allowlist: str) -> list[TextBox]:
        try:
            with self._lock:
                single = self._engine(pixels, **_REC_ONLY, return_word_box=False,
                                      return_single_char_box=False)
            allowed = set(allowlist)
            kept = []
            for text, conf in zip(single.txts or (), single.scores or ()):
                if not text:
                    continue
                text = ("".join(ch for ch in text.upper() if ch in allowed) if allowed else text).strip()
                if text:
                    kept.append(TextBox(text, bounds, float(conf)))
            return kept
        except Exception:
            return []


def _crop(image, box):
    h, w = image.shape[:2]
    pad = max(4.0, (box[3] - box[1]) * REGION_PAD)
    x1, y1 = max(0, int(box[0] - pad)), max(0, int(box[1] - pad))
    x2, y2 = min(w, int(box[2] + pad)), min(h, int(box[3] + pad))
    if x2 <= x1 or y2 <= y1:
        return None
    return image[y1:y2, x1:x2], (float(x1), float(y1), float(x2), float(y2))


def _boxes(result, offset_x: float, offset_y: float, scale: float) -> list[TextBox]:
    if result is None or result.boxes is None or result.txts is None:
        return []
    out = []
    words = getattr(result, "word_results", None)
    # RapidOCR may omit empty word-result lines, making a shortened list unsafe to align.
    aligned = words is not None and len(words) == len(result.txts)
    for i, (polygon, text, conf) in enumerate(zip(result.boxes, result.txts, result.scores)):
        if not text or not text.strip():
            continue
        xs = [float(p[0]) for p in polygon]
        ys = [float(p[1]) for p in polygon]
        chars = ()
        if aligned:
            try:
                entries = [(ch, score, box) for ch, score, box in words[i] if not ch.isspace()]
                if all(len(ch) == 1 for ch, _, _ in entries) and "".join(ch for ch, _, _ in entries) == "".join(text.split()):
                    chars = tuple(CharBox(ch, (offset_x + min(float(p[0]) for p in box) / scale,
                                               offset_y + min(float(p[1]) for p in box) / scale,
                                               offset_x + max(float(p[0]) for p in box) / scale,
                                               offset_y + max(float(p[1]) for p in box) / scale), float(score))
                                  for ch, score, box in entries)
            except (TypeError, ValueError, IndexError):
                chars = ()
        out.append(TextBox(text.strip(), (offset_x + min(xs) / scale, offset_y + min(ys) / scale,
                                          offset_x + max(xs) / scale, offset_y + max(ys) / scale), float(conf), chars))
    return out
