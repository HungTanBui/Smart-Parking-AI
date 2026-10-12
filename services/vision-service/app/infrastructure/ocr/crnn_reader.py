"""Đọc chữ biển số bằng model CRNN train riêng cho biển VN (training/plate_ocr), chạy qua ONNX Runtime – không cần
PyTorch lúc chạy service. Biển 2 dòng trả 2 đoạn chữ (dòng trên, dòng dưới) để luật biển số phân biệt 29A-061.31
(ô tô) với 59X1-1234 (xe máy cũ).

Một ảnh biển được đọc theo nhiều cách trong cùng một lần chạy model, rồi giữ cách đọc ra biển HỢP LỆ và tự tin nhất:
- ảnh gốc + ảnh đảo màu: biển xanh / đỏ (chữ trắng trên nền tối) hiếm trong dữ liệu train;
- để nguyên 1 dòng + ghép 2 dòng, khi tỉ lệ khung không nói chắc được: biển dài chụp nghiêng có khung gần vuông
  (~5 % biển 1 dòng của dataset), ghép 2 dòng sẽ cắt ngang hàng chữ và làm rơi ký tự ("36A-442.83" → "36A-4283").
Chỉ so độ tin cậy thì một cách đọc ngắn vô nghĩa ("22222", "6") thắng cách đọc đủ biển – nên xét hợp lệ trước."""
from __future__ import annotations

import math
from dataclasses import dataclass, replace

import numpy as np
import onnxruntime as ort

from app.domain.plate import LOW_SEGMENT_CONFIDENCE, PlateReading, TextSegment, normalize, parse_plate
from app.infrastructure.ocr.plate_lines import ctc_decode, is_two_line, model_input, to_gray

# Rộng/cao trong khoảng này thì thử cả 2 cách đọc (dataset: biển 2 dòng 0,7–2,3; biển 1 dòng nghiêng từ 1,2).
AMBIGUOUS_ASPECT = (1.2, 2.6)
# Hai cách chia dòng cùng ra biển hợp lệ nhưng khác nhau mà không biết cái nào đúng → hạ độ tin cậy xuống mức phải có
# nhân viên xác nhận (cách đọc tự tin hơn vẫn có thể là cách sai – ví dụ trên).
CONFLICT_CONFIDENCE = LOW_SEGMENT_CONFIDENCE * 0.9


@dataclass(frozen=True)
class _Candidate:
    segments: list[TextSegment]
    reading: PlateReading
    confidence: float      # ≈ xác suất đọc đúng cả biển
    two_line: bool
    inverted: bool

    @property
    def rank(self) -> int:
        """2 = khớp mẫu biển mà không phải sửa ký tự, 1 = khớp sau khi sửa, 0 = không ra biển."""
        return 0 if not self.reading.success else 1 if self.reading.corrected else 2

    @property
    def text(self) -> str:
        return normalize(self.reading.formatted_plate)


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
        low, high = AMBIGUOUS_ASPECT
        layouts = [True, False] if h > 0 and low <= w / h < high else [is_two_line(w, h)]
        views = [(two_line, inverted) for two_line in layouts for inverted in (False, True)]
        batch = np.stack([model_input(255 - gray if inverted else gray, two_line) for two_line, inverted in views])
        candidates = [_candidate(probs, two_line, inverted)                      # probs: (T, lớp)
                      for probs, (two_line, inverted) in zip(self._session.run(None, {self._input: batch})[0], views)]
        best = max(candidates, key=lambda c: (c.rank, c.confidence))
        if best.rank < 2:
            return best.segments
        conflict = False
        for rival in candidates:
            if rival.inverted != best.inverted or rival.rank < 2 or rival.text == best.text:
                continue
            short, long = sorted((best, rival), key=lambda c: len(c.text))
            if _dropped_inside(short.text, long.text):
                # Chia sai dòng làm RƠI ký tự ở chỗ nối 2 dòng (dataset: 7/7 ca bản dài hơn là bản đúng). Thừa ký tự ở
                # đầu / cuối thì khác: đó là ốc, viền biển bị đọc thành chữ.
                best, conflict = long, True
            elif not (best.two_line and len(rival.text) == len(best.text)):
                # Trừ khi: biển 2 dòng đọc kiểu 1 dòng thì model nhìn thấy dòng dưới và bịa dòng trên (thường ra "36C")
                # – cùng số ký tự thì tin cách đọc 2 dòng.
                conflict = True
        if conflict:
            return [replace(s, confidence=min(s.confidence, CONFLICT_CONFIDENCE)) for s in best.segments]
        return best.segments


def _dropped_inside(short: str, long: str) -> bool:
    """short = long bỏ đi đúng một ký tự không nằm ở đầu / cuối."""
    return len(long) == len(short) + 1 and any(long[:i] + long[i + 1:] == short for i in range(1, len(long) - 1))


def _candidate(probs: np.ndarray, two_line: bool, inverted: bool) -> _Candidate:
    chars = ctc_decode(probs)
    if two_line:
        middle = probs.shape[0] / 2   # nửa trái ảnh đầu vào = dòng trên (plate_lines.single_line)
        lines = [[c for c in chars if c[2] < middle], [c for c in chars if c[2] >= middle]]
    else:
        lines = [chars]
    # Độ tin cậy của một dòng = tích xác suất từng ký tự ≈ xác suất đọc đúng CẢ dòng.
    segments = [TextSegment("".join(c for c, _, _ in line), math.prod(p for _, p, _ in line),
                            char_confidences=tuple(p for _, p, _ in line))
                for line in lines if line]
    return _Candidate(segments, parse_plate(segments, square_plate=two_line),
                      math.prod(p for _, p, _ in chars) if chars else 0.0, two_line, inverted)
