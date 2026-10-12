"""Chuẩn hoá ảnh biển số thành MỘT dòng chữ cho model đọc ký tự (CRNN). Dùng chung cho suy luận và train
(training/plate_ocr) – hai bên phải xử lý ảnh giống hệt nhau.

Biển 2 dòng (biển vuông, rộng/cao < 2): cắt nửa trên + nửa dưới rồi ghép ngang → "51F" + "888.38" thành một dòng.
Nửa trái của ảnh đầu vào là dòng trên, nửa phải là dòng dưới → tách lại được 2 dòng theo vị trí ký tự.
"""
from __future__ import annotations

import cv2
import numpy as np

INPUT_HEIGHT, INPUT_WIDTH = 48, 224
TWO_LINE_MAX_ASPECT = 2.0
LINE_OVERLAP = 0.05           # mỗi nửa lấn sang nửa kia 5% chiều cao – dòng chữ không nằm đúng giữa ảnh
ALPHABET = "0123456789ABCDEFGHKLMNPRSTUVXYZ"   # số + chữ seri biển VN (không có I, J, O, Q, W); lớp 0 = blank (CTC)


def is_two_line(width: int, height: int) -> bool:
    return height > 0 and width / height < TWO_LINE_MAX_ASPECT


def to_gray(image: np.ndarray) -> np.ndarray:
    return cv2.cvtColor(image, cv2.COLOR_BGR2GRAY) if image.ndim == 3 else image


def single_line(gray: np.ndarray, two_line: bool | None = None) -> np.ndarray:
    """two_line: ghép 2 dòng hay để nguyên; None = đoán theo tỉ lệ khung."""
    h, w = gray.shape[:2]
    if not (is_two_line(w, h) if two_line is None else two_line):
        return gray
    cut_top, cut_bottom = int(round(h * (0.5 + LINE_OVERLAP))), int(round(h * (0.5 - LINE_OVERLAP)))
    top, bottom = gray[:cut_top], gray[cut_bottom:]
    # Mỗi nửa giãn về cùng kích thước → khi ghép, ranh giới 2 dòng nằm đúng giữa ảnh đầu vào model.
    half = (max(w, 1), max(top.shape[0], 1))
    return np.hstack([cv2.resize(top, half), cv2.resize(bottom, half)])


def model_input(image: np.ndarray, two_line: bool | None = None) -> np.ndarray:
    """Ảnh biển (BGR hoặc xám, mọi kích thước) → float32 (1, H, W), chuẩn hoá theo độ sáng của chính ảnh."""
    line = cv2.resize(single_line(to_gray(image), two_line), (INPUT_WIDTH, INPUT_HEIGHT), interpolation=cv2.INTER_AREA)
    x = line.astype(np.float32)
    x = (x - x.mean()) / (x.std() + 1e-6)
    return x[None]


def encode(text: str) -> list[int]:
    return [ALPHABET.index(c) + 1 for c in text]


def ctc_decode(probs: np.ndarray) -> list[tuple[str, float, int]]:
    """probs (T, C) softmax → [(ký tự, xác suất, vị trí khung thời gian)], giải mã tham lam (gộp lặp, bỏ blank)."""
    best = probs.argmax(axis=1)
    chars: list[tuple[str, float, int]] = []
    prev = 0
    for t, k in enumerate(best):
        if k != 0 and k != prev:
            chars.append((ALPHABET[k - 1], float(probs[t, k]), t))
        elif k != 0 and chars:   # cùng ký tự kéo dài nhiều khung: giữ xác suất cao nhất
            c, p, start = chars[-1]
            chars[-1] = (c, max(p, float(probs[t, k])), start)
        prev = k
    return chars
