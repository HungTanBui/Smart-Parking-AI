"""Cắt ảnh từng biển số (đã duyệt, đọc được) để train / đánh giá phần đọc chữ (OCR) riêng với phần tìm biển.

    python -m dataset.crop                   # → data/dataset/ocr/<split>/<image_id>_<k>.jpg + ocr/labels.csv
"""
from __future__ import annotations

import argparse
import csv
import shutil
import sys
from pathlib import Path

from app.domain.plate import normalize
from dataset.common import Dataset, plates_by_image, read_image, read_yolo, write_image, yolo_to_xyxy
from dataset.plate_label import UNREADABLE, canonical_plate

PAD = 0.06   # nới khung mỗi phía 6% để không cắt mất ký tự sát viền


def crop(ds: Dataset, include_unverified: bool = False) -> dict:
    out = ds.root / "ocr"
    if out.exists():
        shutil.rmtree(out)
    plates = plates_by_image(ds.load_plates())
    rows, skipped = [], 0
    for row in ds.load_images():
        label = ds.label_path(row)
        mine = plates.get(row["image_id"], [])
        if not label.is_file() or not mine:
            continue
        image = read_image(ds.image_path(row))
        if image is None:
            continue
        h, w = image.shape[:2]
        for (_, cx, cy, bw, bh), p in zip(read_yolo(label), mine):
            text = canonical_plate(p.get("plate_text"))
            # readable=0: biển bị che một phần – chữ biết nhờ khung hình khác của cùng xe, ảnh cắt không đủ ký tự.
            unchecked = p.get("verified") != "1" and not include_unverified
            if text in (None, UNREADABLE) or p.get("readable") == "0" or unchecked:
                skipped += 1
                continue
            x1, y1, x2, y2 = yolo_to_xyxy(cx, cy, bw * (1 + 2 * PAD), bh * (1 + 2 * PAD), w, h)
            piece = image[max(0, y1):min(h, y2), max(0, x1):min(w, x2)]
            if piece.size == 0:
                skipped += 1
                continue
            split = row.get("split") or "unsplit"
            rel = f"{split}/{row['image_id']}_{p['box_index']}.jpg"
            write_image(out / rel, piece)
            rows.append({"file": rel, "text": normalize(text), "plate": text, "layout": p.get("layout", ""),
                         "color": p.get("color", ""), "lighting": row.get("lighting", ""), "split": split})
    out.mkdir(parents=True, exist_ok=True)
    with (out / "labels.csv").open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=["file", "text", "plate", "layout", "color", "lighting", "split"])
        writer.writeheader()
        writer.writerows(rows)
    return {"crops": len(rows), "skipped": skipped}


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--include-unverified", action="store_true", help="lấy cả nhãn chưa duyệt (chỉ để thử)")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)
    s = crop(Dataset(args.root), args.include_unverified)
    print(f"{s['crops']} ảnh biển số → {Dataset(args.root).root / 'ocr'} · bỏ {s['skipped']} biển chưa duyệt/không đọc được")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
