"""Mẫu train cho model đọc ký tự: cắt từ ảnh gốc của dataset (không dùng sẵn ocr/ vì cần nới khung ngẫu nhiên giống
khung model tìm biển trả về lúc chạy thật) + làm nhiễu ảnh (nghiêng, mờ, tối, nén JPEG...)."""
from __future__ import annotations

import pickle
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

from app.application.recognize_plate import PLATE_PADDING
from app.domain.plate import normalize
from app.infrastructure.ocr.plate_lines import model_input, to_gray
from dataset.common import Dataset, plates_by_image, read_image, read_yolo, yolo_to_xyxy
from dataset.plate_label import UNREADABLE, canonical_plate

CONTEXT = 0.30   # lưu thêm 30% xung quanh khung chuẩn để lúc train cắt lại với độ nới ngẫu nhiên
MAX_PAD = 0.25


@dataclass
class PlateCrop:
    image: np.ndarray                         # ảnh xám vùng biển + phần xung quanh
    box: tuple[float, float, float, float]    # khung biển chuẩn trong ảnh trên
    text: str                                 # ký tự chuẩn hoá, vd "51F88838"
    split: str
    layout: str
    source: str


def build_cache(ds: Dataset, cache: Path) -> list[PlateCrop]:
    # Có cache mới hơn CSV (hoặc chỉ có cache – vd train trên Kaggle chỉ upload file cache) → dùng luôn.
    if cache.is_file() and all(not f.is_file() or cache.stat().st_mtime > f.stat().st_mtime
                               for f in (ds.plates_csv, ds.images_csv)):
        return pickle.loads(cache.read_bytes())
    plates = plates_by_image(ds.load_plates())
    crops = []
    for row in ds.load_images():
        mine = plates.get(row["image_id"], [])
        label = ds.label_path(row)
        if not mine or not label.is_file() or not row.get("split"):
            continue
        image = None
        for (_, cx, cy, bw, bh), p in zip(read_yolo(label), mine):
            text = canonical_plate(p.get("plate_text"))
            if text in (None, UNREADABLE) or p.get("readable") == "0" or p.get("verified") != "1":
                continue
            if image is None:
                image = read_image(ds.image_path(row))
                if image is None:
                    break
            h, w = image.shape[:2]
            x1, y1, x2, y2 = yolo_to_xyxy(cx, cy, bw, bh, w, h)
            mx, my = (x2 - x1) * CONTEXT, (y2 - y1) * CONTEXT
            ox, oy = max(0, int(x1 - mx)), max(0, int(y1 - my))
            piece = to_gray(image[oy:min(h, int(y2 + my)), ox:min(w, int(x2 + mx))])
            crops.append(PlateCrop(piece.copy(), (x1 - ox, y1 - oy, x2 - ox, y2 - oy), normalize(text),
                                   row["split"], p.get("layout", ""), row["source"]))
    cache.parent.mkdir(parents=True, exist_ok=True)
    cache.write_bytes(pickle.dumps(crops))
    return crops


def cut(crop: PlateCrop, pads: tuple[float, float, float, float]) -> np.ndarray:
    """Cắt khung chuẩn nới (trái, trên, phải, dưới) theo tỉ lệ kích thước biển."""
    x1, y1, x2, y2 = crop.box
    bw, bh = x2 - x1, y2 - y1
    h, w = crop.image.shape[:2]
    a, b = max(0, int(x1 - bw * pads[0])), max(0, int(y1 - bh * pads[1]))
    c, d = min(w, int(round(x2 + bw * pads[2]))), min(h, int(round(y2 + bh * pads[3])))
    return crop.image[b:max(d, b + 2), a:max(c, a + 2)]


def eval_input(crop: PlateCrop) -> np.ndarray:
    """Giống lúc chạy thật: khung chuẩn nới đều PLATE_PADDING mỗi phía."""
    return model_input(cut(crop, (PLATE_PADDING,) * 4))


def train_input(crop: PlateCrop, rng: np.random.Generator) -> np.ndarray:
    pads = tuple(float(np.clip(rng.uniform(0.0, MAX_PAD) + rng.normal(0, 0.03), -0.05, MAX_PAD)) for _ in range(4))
    return model_input(augment(cut(crop, pads), rng))


def augment(gray: np.ndarray, rng: np.random.Generator) -> np.ndarray:
    img = gray
    h, w = img.shape[:2]
    if rng.random() < 0.5:   # nghiêng nhẹ
        m = cv2.getRotationMatrix2D((w / 2, h / 2), rng.uniform(-5, 5), 1.0)
        img = cv2.warpAffine(img, m, (w, h), borderMode=cv2.BORDER_REPLICATE)
    if rng.random() < 0.3:   # phối cảnh (camera chéo)
        d = 0.06
        src = np.float32([[0, 0], [w, 0], [w, h], [0, h]])
        dst = (src + rng.uniform(-d, d, (4, 2)) * [w, h]).astype(np.float32)
        img = cv2.warpPerspective(img, cv2.getPerspectiveTransform(src, dst), (w, h), borderMode=cv2.BORDER_REPLICATE)
    if rng.random() < 0.4:   # độ phân giải thấp (xe ở xa)
        f = rng.uniform(0.25, 0.8)
        small = cv2.resize(img, (max(8, int(w * f)), max(4, int(h * f))), interpolation=cv2.INTER_AREA)
        img = cv2.resize(small, (w, h), interpolation=cv2.INTER_LINEAR)
    if rng.random() < 0.3:
        k = int(rng.choice([3, 5]))
        img = cv2.GaussianBlur(img, (k, k), 0)
    if rng.random() < 0.15:  # nhoè chuyển động ngang
        k = int(rng.integers(3, 8))
        kernel = np.zeros((k, k), np.float32)
        kernel[k // 2] = 1.0 / k
        img = cv2.filter2D(img, -1, kernel)
    img = np.clip(img.astype(np.float32) * rng.uniform(0.5, 1.4) + rng.uniform(-50, 50), 0, 255)
    if rng.random() < 0.3:
        img = img + rng.normal(0, rng.uniform(3, 15), img.shape)
    img = np.clip(img, 0, 255).astype(np.uint8)
    if rng.random() < 0.3:
        ok, buf = cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, int(rng.integers(15, 90))])
        img = cv2.imdecode(buf, cv2.IMREAD_GRAYSCALE) if ok else img
    if rng.random() < 0.5:   # giống bước enhance_for_ocr của service
        img = cv2.createCLAHE(clipLimit=3.0, tileGridSize=(8, 8)).apply(img)
    return img
