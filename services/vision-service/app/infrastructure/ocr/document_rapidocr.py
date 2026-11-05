"""Đọc chữ trên giấy tờ (cà vẹt) bằng RapidOCR (PP-OCR chạy ONNX Runtime, không cần PyTorch – chạy được trong Docker).

Model PP-OCR nằm sẵn trong gói rapidocr, không tải thêm. Model đọc được chữ Latin có dấu ở mức đủ để so nhãn
("Nhān hiu(Brand): ISUZU", "Màu son (Color): Tráng Đen") – phần tiếng Anh trong ngoặc là mỏ neo chính.
"""
from __future__ import annotations

import threading

import numpy as np

from app.domain.registration import TextBox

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
            result = self._engine(image, **_FULL)
        return _boxes(result, 0.0, 0.0, 1.0)

    def read_region(self, image: np.ndarray, box, allowlist: str) -> list[TextBox]:
        """Vùng giá trị là MỘT dòng chữ → chỉ chạy bước nhận dạng. Chạy cả bước tìm chữ trên dải hẹp rất chậm: RapidOCR
        phóng ảnh cho cạnh ngắn ≥ 736 px (dải 25×300 px thành ~736×8800 px, ~3 s)."""
        h, w = image.shape[:2]
        pad = max(4.0, (box[3] - box[1]) * REGION_PAD)
        x1, y1 = max(0, int(box[0] - pad)), max(0, int(box[1] - pad))
        x2, y2 = min(w, int(box[2] + pad)), min(h, int(box[3] + pad))
        if x2 <= x1 or y2 <= y1:
            return []
        try:
            with self._lock:
                single = self._engine(image[y1:y2, x1:x2], **_REC_ONLY)
        except Exception:   # đọc lại chỉ là bước cải thiện: lỗi thì giữ kết quả lần đầu
            return []
        found = [TextBox(text, (float(x1), float(y1), float(x2), float(y2)), float(conf))
                 for text, conf in zip(single.txts or (), single.scores or ()) if text and text.strip()]
        allowed = set(allowlist)
        kept = []
        for item in found:
            text = "".join(ch for ch in item.text.upper() if ch in allowed).strip()
            if text:
                kept.append(TextBox(text, item.box, item.confidence))
        return kept


def _boxes(result, offset_x: float, offset_y: float, scale: float) -> list[TextBox]:
    if result is None or result.boxes is None or result.txts is None:
        return []
    out = []
    for polygon, text, conf in zip(result.boxes, result.txts, result.scores):
        if not text or not text.strip():
            continue
        xs = [float(p[0]) for p in polygon]
        ys = [float(p[1]) for p in polygon]
        out.append(TextBox(text.strip(), (offset_x + min(xs) / scale, offset_y + min(ys) / scale,
                                          offset_x + max(xs) / scale, offset_y + max(ys) / scale), float(conf)))
    return out
