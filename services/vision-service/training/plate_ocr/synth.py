"""Biển số tổng hợp (vẽ chữ lên nền biển) để trộn vào lúc train model đọc ký tự.

Dataset thật lệch nặng về vài tỉnh (≈60% biển bắt đầu bằng "36", ≈25% "51") → model học thuộc tiền tố, đọc biển tỉnh
khác thành "36A..." mà vẫn tự tin. Biển tổng hợp có mã tỉnh / seri / số ngẫu nhiên đều nhau buộc model nhìn từng ký tự.

Font: DejaVu (giấy phép tự do, có sẵn trong matplotlib – cả trên Kaggle), giãn hẹp lại cho giống font biển VN.
"""
from __future__ import annotations

from functools import lru_cache
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

from app.domain.plate import VALID_PROVINCES
from training.plate_ocr.data import PlateCrop

LETTERS = "ABCDEFGHKLMNPRSTUVXYZ"
FONT_FILES = ("DejaVuSans-Bold.ttf", "DejaVuSans.ttf", "DejaVuSansMono-Bold.ttf")
FONT_SIZE = 96
PROVINCES = sorted(VALID_PROVINCES)


@lru_cache(maxsize=None)
def fonts() -> tuple[ImageFont.FreeTypeFont, ...]:
    import matplotlib

    folder = Path(matplotlib.get_data_path()) / "fonts" / "ttf"
    return tuple(ImageFont.truetype(str(folder / f), FONT_SIZE) for f in FONT_FILES if (folder / f).is_file())


def random_plate(rng: np.random.Generator) -> tuple[list[str], str]:
    """→ (các dòng chữ như in trên biển, nhãn chuẩn hoá chỉ gồm ký tự). Kiểu biển ô tô 1 dòng / 2 dòng, xe máy 2 dòng."""
    province = str(rng.choice(PROVINCES))
    digits = "".join(str(d) for d in rng.integers(0, 10, 5))
    number = f"{digits[:3]}.{digits[3:]}" if rng.random() < 0.8 else digits[:4]
    kind = rng.random()
    if kind < 0.45:                                          # ô tô 1 dòng: 51F-888.38
        series = rng.choice(list(LETTERS)) + (rng.choice(list(LETTERS)) if rng.random() < 0.05 else "")
        lines = [f"{province}{series}-{number}"]
    elif kind < 0.7:                                         # ô tô 2 dòng: 29A / 061.31
        series = rng.choice(list(LETTERS))
        lines = [f"{province}{series}", number]
    else:                                                    # xe máy 2 dòng: 59-X1 / 123.45
        series = rng.choice(list(LETTERS)) + str(rng.integers(1, 10))
        lines = [f"{province}-{series}", number]
    label = "".join(c for c in "".join(lines) if c.isalnum())
    return lines, label


def render(lines: list[str], rng: np.random.Generator) -> np.ndarray:
    """Vẽ biển (ảnh xám) với viền, khoảng lề và độ đậm ngẫu nhiên."""
    font = fonts()[int(rng.integers(len(fonts())))]
    squeeze = rng.uniform(0.55, 0.8)                         # font biển VN cao và hẹp
    rows = []
    for text in lines:
        left, top, right, bottom = font.getbbox(text)
        canvas = Image.new("L", (right - left + 8, bottom - top + 8), 0)
        ImageDraw.Draw(canvas).text((4 - left, 4 - top), text, fill=255, font=font,
                                    stroke_width=int(rng.integers(0, 3)), stroke_fill=255)
        glyphs = np.asarray(canvas)
        rows.append(cv2.resize(glyphs, (max(8, int(glyphs.shape[1] * squeeze)), glyphs.shape[0])))
    width = max(r.shape[1] for r in rows)
    gap = int(FONT_SIZE * rng.uniform(0.05, 0.2))
    margin_x, margin_y = int(FONT_SIZE * rng.uniform(0.15, 0.4)), int(FONT_SIZE * rng.uniform(0.1, 0.3))
    height = sum(r.shape[0] for r in rows) + gap * (len(rows) - 1)
    ink = np.zeros((height + 2 * margin_y, width + 2 * margin_x), np.uint8)
    y = margin_y
    for r in rows:
        x = margin_x + (width - r.shape[1]) // 2
        ink[y:y + r.shape[0], x:x + r.shape[1]] = r
        y += r.shape[0] + gap
    border = max(2, int(FONT_SIZE * rng.uniform(0.03, 0.07)))
    cv2.rectangle(ink, (border, border), (ink.shape[1] - border - 1, ink.shape[0] - border - 1), 255, border)
    background, text = rng.uniform(150, 250), rng.uniform(0, 70)     # nền trắng / vàng / xanh sáng, chữ tối
    return (background + (text - background) * ink.astype(np.float32) / 255).astype(np.uint8)


def synth_crop(rng: np.random.Generator) -> PlateCrop:
    """Biển tổng hợp đặt giữa vùng nền ngẫu nhiên (giống PlateCrop thật: khung biển + phần xung quanh)."""
    lines, label = random_plate(rng)
    plate = render(lines, rng)
    scale = rng.uniform(0.25, 0.7)
    plate = cv2.resize(plate, (max(16, int(plate.shape[1] * scale)), max(8, int(plate.shape[0] * scale))),
                       interpolation=cv2.INTER_AREA)
    h, w = plate.shape
    mx, my = int(w * 0.3), int(h * 0.3)
    image = rng.normal(rng.uniform(40, 200), rng.uniform(5, 40), (h + 2 * my, w + 2 * mx))
    image = cv2.GaussianBlur(np.clip(image, 0, 255).astype(np.uint8), (5, 5), 0)
    image[my:my + h, mx:mx + w] = plate
    return PlateCrop(image, (mx, my, mx + w, my + h), label, "train", "1line" if len(lines) == 1 else "2line",
                     "synth")
