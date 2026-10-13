"""Nhập bộ VNLP (github.com/fict-labs/VNLP – ~37.300 ảnh chụp tại trung tâm đăng kiểm, có sẵn chữ + khung biển).

    python -m dataset.import_vnlp --zip D:/smart-parking/downloads/VNLP_detection.zip --one-row 1200 --two-row 800

- Đọc thẳng từ file zip, không cần giải nén 3,7 GB.
- Tên file mã hoá nhãn: <a>_<b>_<c>_<BIỂN SỐ>_<x1>_<y1>_<x2>_<y2>.jpg. README gốc ghi 2 số cuối là rộng-cao nhưng
  thực tế là góc dưới-phải (đã đối chiếu ảnh).
- Ô tô: one_row, two_rows. Xe máy (--motorbike): two_rows_label_xe_may – ảnh camera IP ở cổng bãi xe, biển 2 dòng
  "29-G1 / 570.16" (nhãn 29G1-570.16) hoặc 4 số "90-H5 / 0741" (nhãn 90H5-0741). Mỗi biển số tối đa --per-plate ảnh,
  lấy mẫu ngẫu nhiên.
- Chữ do tác giả VNLP gán → verified=1 (ghi chú "label=vnlp"); biển không đúng mẫu VN thì bỏ.
- Không lấy lại biển số đã nhập trước đó (kể cả từ source khác) → có thể nhập thêm một đợt riêng làm test set:

    python -m dataset.import_vnlp --zip ... --one-row 150 --two-row 100 --source vnlp_test
    python -m dataset.split --test-sources eval_khoi,vnlp_test

    python -m dataset.import_vnlp --zip ... --one-row 0 --two-row 0 --motorbike 300 --source vnlp_moto_test --seed 7
    python -m dataset.import_vnlp --zip ... --one-row 0 --two-row 0 --motorbike 5000 --per-plate 2 --source vnlp_moto
    python -m dataset.split --test-sources eval_khoi,vnlp_test,vnlp_moto_test --keep-existing
"""
from __future__ import annotations

import argparse
import hashlib
import random
import re
import sys
import zipfile
from pathlib import Path

import cv2
import numpy as np

from dataset.common import NIGHT_BRIGHTNESS, Dataset, brightness, write_yolo, xyxy_to_yolo
from dataset.plate_label import canonical_plate

SUBSETS = {"one_row": "1line", "two_rows": "2line", "two_rows_label_xe_may": "2line"}
MOTORBIKE_SUBSET = "two_rows_label_xe_may"
_NAME = re.compile(r"^\d+_\d+_\d+_([0-9A-Za-z]+)_(\d+)_(\d+)_(\d+)_(\d+)\.jpe?g$", re.IGNORECASE)
SOURCE = "vnlp"
LICENSE = "VNLP (fict-labs) – tải công khai, không ghi license; dùng cho học tập, ghi nguồn"


def parse_name(name: str, motorbike: bool = False) -> tuple[str, tuple[int, int, int, int]] | None:
    m = _NAME.match(name)
    if not m:
        return None
    text = canonical_plate(m.group(1), motorbike)
    x1, y1, x2, y2 = map(int, m.groups()[1:])
    if text is None or x2 <= x1 or y2 <= y1:
        return None
    return text, (x1, y1, x2, y2)


def import_vnlp(zip_path: Path, ds: Dataset, counts: dict[str, int], per_plate: int = 1, seed: int = 42,
                source: str = SOURCE) -> dict:
    archive = zipfile.ZipFile(zip_path)
    rng = random.Random(seed)
    rows, plates = ds.load_images(), ds.load_plates()
    known_sha = {r["sha1"] for r in rows}
    taken_plates = {p["plate_text"] for p in plates if p.get("plate_text")}
    next_no = 1 + max((int(r["image_id"].rsplit("_", 1)[1]) for r in rows if r["source"] == source), default=0)
    stats = {"added": 0, "bad_name": 0, "same_plate": 0}

    for subset, layout in SUBSETS.items():
        members = [n for n in archive.namelist() if n.startswith(f"detection/{subset}/") and n.lower().endswith(".jpg")]
        rng.shuffle(members)
        per_plate_count: dict[str, int] = {}
        added = 0
        for name in members:
            if added >= counts.get(subset, 0):
                break
            parsed = parse_name(name.rsplit("/", 1)[1], motorbike=subset == MOTORBIKE_SUBSET)
            if parsed is None:
                stats["bad_name"] += 1
                continue
            text, box = parsed
            if per_plate_count.get(text, 0) >= per_plate or text in taken_plates:
                stats["same_plate"] += 1
                continue
            data = archive.read(name)
            sha = hashlib.sha1(data).hexdigest()
            image = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
            if sha in known_sha or image is None:
                continue
            h, w = image.shape[:2]
            image_id = f"{source}_{next_no:05d}"
            rel = f"images/{source}/{image_id}.jpg"
            (ds.root / rel).parent.mkdir(parents=True, exist_ok=True)
            (ds.root / rel).write_bytes(data)
            write_yolo(ds.root / "labels" / source / f"{image_id}.txt", [(0, *xyxy_to_yolo(box, w, h))])
            light = brightness(image)
            rows.append({"image_id": image_id, "file": rel, "source": source, "license": LICENSE, "capture": "camera",
                         "width": w, "height": h, "sha1": sha, "brightness": f"{light:.1f}",
                         "lighting": "night" if light < NIGHT_BRIGHTNESS else "day", "plate_hint": text,
                         "notes": f"orig={name.rsplit('/', 1)[1]}"})
            plates.append({"image_id": image_id, "box_index": 0, "plate_text": text, "layout": layout, "color": "",
                           "readable": "1", "verified": "1",
                           "notes": "label=vnlp" + (" motorbike" if subset == MOTORBIKE_SUBSET else "")})
            per_plate_count[text] = per_plate_count.get(text, 0) + 1
            known_sha.add(sha)
            next_no += 1
            added += 1
        stats[subset] = added
        stats["added"] += added

    ds.save_images(rows)
    ds.save_plates(plates)
    return stats


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--zip", required=True, type=Path)
    ap.add_argument("--one-row", type=int, default=1200, help="số ảnh biển 1 dòng cần lấy")
    ap.add_argument("--two-row", type=int, default=800, help="số ảnh biển 2 dòng cần lấy")
    ap.add_argument("--motorbike", type=int, default=0, help="số ảnh biển xe máy cần lấy")
    ap.add_argument("--per-plate", type=int, default=1, help="tối đa bao nhiêu ảnh cho cùng một biển số")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--source", default=SOURCE, help="tên source ghi vào images.csv (vd vnlp_test làm test set)")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    s = import_vnlp(args.zip, Dataset(args.root), {"one_row": args.one_row, "two_rows": args.two_row, MOTORBIKE_SUBSET: args.motorbike},
                    args.per_plate, args.seed, args.source)
    print(f"Thêm {s['added']} ảnh (1 dòng {s['one_row']}, 2 dòng {s['two_rows']}, xe máy {s[MOTORBIKE_SUBSET]}) · bỏ {s['same_plate']} ảnh trùng "
          f"biển · {s['bad_name']} tên file không đúng mẫu / biển không hợp lệ")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
