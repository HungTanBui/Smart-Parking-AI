"""Đường dẫn, 2 file CSV (images.csv, plates.csv) và nhãn YOLO dùng chung cho các công cụ dataset.

Dữ liệu nằm trong data/dataset/ (đã .gitignore – ảnh biển số là dữ liệu cá nhân theo NĐ 13/2023):

    data/dataset/
    ├── images/<source>/<image_id>.jpg
    ├── labels/<source>/<image_id>.txt     # YOLO: "0 cx cy w h" (chuẩn hoá 0..1), 1 dòng / biển
    ├── images.csv                         # 1 dòng / ảnh
    ├── plates.csv                         # 1 dòng / biển, box_index = số thứ tự dòng trong file nhãn
    ├── splits/                            # train.txt, val.txt, test.txt, data.yaml (split.py)
    ├── ocr/                               # ảnh cắt biển + labels.csv (crop.py)
    └── reports/                           # validation.txt, duplicates.csv, stats.md
"""
from __future__ import annotations

import csv
import hashlib
from pathlib import Path

import cv2
import numpy as np

SERVICE_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_ROOT = SERVICE_ROOT / "data" / "dataset"

IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".bmp", ".webp"}
CLASS_NAMES = ["license_plate"]

IMAGE_FIELDS = ["image_id", "file", "source", "license", "capture", "width", "height", "sha1", "brightness",
                "lighting", "plate_hint", "group", "dup_of", "split", "notes"]
PLATE_FIELDS = ["image_id", "box_index", "plate_text", "layout", "color", "readable", "verified", "notes"]

CAPTURES = {"camera", "phone", "screen", "web", "unknown"}   # screen = chụp lại màn hình
LIGHTINGS = {"day", "night", "unknown"}
LAYOUTS = {"1line", "2line"}
COLORS = {"white", "yellow", "blue", "red", "other"}
SPLITS = ("train", "val", "test")

NIGHT_BRIGHTNESS = 60   # độ sáng trung bình (0..255) dưới ngưỡng này → đoán là ảnh đêm, người gán nhãn xác nhận lại


class Dataset:
    def __init__(self, root: Path | str = DEFAULT_ROOT):
        self.root = Path(root)

    @property
    def images_csv(self) -> Path:
        return self.root / "images.csv"

    @property
    def plates_csv(self) -> Path:
        return self.root / "plates.csv"

    @property
    def reports(self) -> Path:
        return self.root / "reports"

    def load_images(self) -> list[dict]:
        return _read_csv(self.images_csv)

    def save_images(self, rows: list[dict]) -> None:
        _write_csv(self.images_csv, IMAGE_FIELDS, sorted(rows, key=lambda r: r["image_id"]))

    def load_plates(self) -> list[dict]:
        return _read_csv(self.plates_csv)

    def save_plates(self, rows: list[dict]) -> None:
        _write_csv(self.plates_csv, PLATE_FIELDS, sorted(rows, key=lambda r: (r["image_id"], int(r["box_index"]))))

    def image_path(self, row: dict) -> Path:
        return self.root / row["file"]

    def label_path(self, row: dict) -> Path:
        return self.root / label_file_for(row["file"])


def label_file_for(image_file: str) -> str:
    """images/<source>/<id>.jpg → labels/<source>/<id>.txt (đúng quy ước Ultralytics tìm nhãn)."""
    parts = Path(image_file).with_suffix(".txt").parts
    return Path("labels", *parts[1:]).as_posix()


def plates_by_image(rows: list[dict]) -> dict[str, list[dict]]:
    grouped: dict[str, list[dict]] = {}
    for row in rows:
        grouped.setdefault(row["image_id"], []).append(row)
    for items in grouped.values():
        items.sort(key=lambda r: int(r["box_index"]))
    return grouped


def read_yolo(path: Path) -> list[tuple[int, float, float, float, float]]:
    boxes = []
    for line in path.read_text(encoding="utf-8").splitlines():
        if line.strip():
            cls, *coords = line.split()
            boxes.append((int(cls), *map(float, coords)))
    return boxes


def write_yolo(path: Path, boxes: list[tuple[int, float, float, float, float]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("".join(f"{c} {cx:.6f} {cy:.6f} {w:.6f} {h:.6f}\n" for c, cx, cy, w, h in boxes), encoding="utf-8")


def xyxy_to_yolo(box, width: int, height: int) -> tuple[float, float, float, float]:
    x1, y1, x2, y2 = (max(0.0, min(v, lim)) for v, lim in zip(box, (width, height, width, height)))
    return ((x1 + x2) / 2 / width, (y1 + y2) / 2 / height, (x2 - x1) / width, (y2 - y1) / height)


def yolo_to_xyxy(cx: float, cy: float, w: float, h: float, width: int, height: int) -> tuple[int, int, int, int]:
    return (round((cx - w / 2) * width), round((cy - h / 2) * height),
            round((cx + w / 2) * width), round((cy + h / 2) * height))


def read_image(path: Path):
    """cv2.imread không đọc được đường dẫn có dấu tiếng Việt trên Windows → đọc bytes rồi decode."""
    data = np.fromfile(str(path), dtype=np.uint8)
    return cv2.imdecode(data, cv2.IMREAD_COLOR) if data.size else None


def write_image(path: Path, image) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    ok, buf = cv2.imencode(path.suffix or ".jpg", image)
    if not ok:
        raise ValueError(f"Không mã hoá được ảnh {path}")
    buf.tofile(str(path))


def brightness(image) -> float:
    return float(cv2.cvtColor(image, cv2.COLOR_BGR2GRAY).mean())


def sha1_of(path: Path) -> str:
    return hashlib.sha1(path.read_bytes()).hexdigest()


def _read_csv(path: Path) -> list[dict]:
    if not path.is_file():
        return []
    with path.open(encoding="utf-8", newline="") as f:
        return list(csv.DictReader(f))


def _write_csv(path: Path, fields: list[str], rows: list[dict]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fields, extrasaction="ignore")
        writer.writeheader()
        for row in rows:
            writer.writerow({k: row.get(k, "") for k in fields})
