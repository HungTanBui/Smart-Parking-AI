"""Kiểm tra toàn bộ dataset trước khi train / nộp. Lỗi (ERROR) phải sửa; cảnh báo (WARN) nên xem.

    python -m dataset.validate            # in tóm tắt + ghi data/dataset/reports/validation.txt; có lỗi → exit 1
"""
from __future__ import annotations

import argparse
import sys
from collections import Counter
from pathlib import Path

from dataset.common import (CAPTURES, COLORS, LAYOUTS, LIGHTINGS, SPLITS, Dataset, plates_by_image, read_image,
                            yolo_to_xyxy)
from dataset.plate_label import UNREADABLE, canonical_plate

MIN_PLATE_HEIGHT_PX = 12   # biển thấp hơn mức này gần như không đọc được chữ → cảnh báo


def validate(ds: Dataset, check_pixels: bool = True) -> tuple[list[str], list[str]]:
    errors, warns = [], []
    images = ds.load_images()
    plates = plates_by_image(ds.load_plates())
    ids = Counter(r["image_id"] for r in images)
    errors += [f"{i}: image_id bị trùng {n} lần" for i, n in ids.items() if n > 1]
    shas = Counter(r["sha1"] for r in images)
    warns += [f"sha1 {s[:10]}… xuất hiện {n} lần (ảnh y hệt nhau)" for s, n in shas.items() if s and n > 1]
    for orphan in sorted(set(plates) - set(ids)):
        errors.append(f"{orphan}: có trong plates.csv nhưng không có trong images.csv")

    for row in images:
        iid = row["image_id"]
        path = ds.image_path(row)
        if not path.is_file():
            errors.append(f"{iid}: thiếu file ảnh {row['file']}")
            continue
        w, h = int(row["width"]), int(row["height"])
        if check_pixels:
            image = read_image(path)
            if image is None:
                errors.append(f"{iid}: file ảnh hỏng")
                continue
            if image.shape[:2] != (h, w):
                errors.append(f"{iid}: kích thước trong images.csv ({w}x{h}) khác ảnh thật "
                              f"({image.shape[1]}x{image.shape[0]})")
        for field, allowed in (("capture", CAPTURES), ("lighting", LIGHTINGS)):
            if row.get(field) and row[field] not in allowed:
                errors.append(f"{iid}: {field}='{row[field]}' không thuộc {sorted(allowed)}")
        if row.get("split") and row["split"] not in SPLITS:
            errors.append(f"{iid}: split='{row['split']}' không hợp lệ")
        if row.get("plate_hint") and canonical_plate(row["plate_hint"]) is None:
            warns.append(f"{iid}: plate_hint '{row['plate_hint']}' không đúng mẫu biển VN")

        label = ds.label_path(row)
        if not label.is_file():
            warns.append(f"{iid}: chưa có nhãn (chạy prelabel / gán trong Label Studio)")
            continue
        lines = [l for l in label.read_text(encoding="utf-8").splitlines() if l.strip()]
        mine = plates.get(iid, [])
        if len(mine) != len(lines):
            errors.append(f"{iid}: file nhãn có {len(lines)} khung nhưng plates.csv có {len(mine)} dòng")
        for k, line in enumerate(lines):
            parts = line.split()
            try:
                cls, cx, cy, bw, bh = int(parts[0]), *map(float, parts[1:])
            except (ValueError, IndexError):
                errors.append(f"{iid}: dòng nhãn {k + 1} sai định dạng '{line}'")
                continue
            if cls != 0:
                errors.append(f"{iid}: dòng {k + 1} lớp {cls} (chỉ có lớp 0 = license_plate)")
            if not (0 < bw <= 1 and 0 < bh <= 1 and 0 <= cx <= 1 and 0 <= cy <= 1):
                errors.append(f"{iid}: dòng {k + 1} toạ độ ngoài 0..1")
                continue
            x1, y1, x2, y2 = yolo_to_xyxy(cx, cy, bw, bh, w, h)
            if x1 < -2 or y1 < -2 or x2 > w + 2 or y2 > h + 2:
                errors.append(f"{iid}: dòng {k + 1} khung tràn ra ngoài ảnh")
            if y2 - y1 < MIN_PLATE_HEIGHT_PX:
                warns.append(f"{iid}: khung {k + 1} chỉ cao {y2 - y1}px – có thể quá nhỏ để đọc chữ")
        for p in mine:
            tag = f"{iid}#{p['box_index']}"
            if not p.get("plate_text"):
                warns.append(f"{tag}: chưa có chữ biển số")
            elif canonical_plate(p["plate_text"]) is None:
                errors.append(f"{tag}: '{p['plate_text']}' không đúng mẫu biển VN (không đọc được thì ghi {UNREADABLE})")
            elif canonical_plate(p["plate_text"]) != p["plate_text"]:
                warns.append(f"{tag}: nên ghi đúng định dạng '{canonical_plate(p['plate_text'])}'")
            if p.get("layout") and p["layout"] not in LAYOUTS:
                errors.append(f"{tag}: layout='{p['layout']}' không thuộc {sorted(LAYOUTS)}")
            if p.get("color") and p["color"] not in COLORS:
                errors.append(f"{tag}: color='{p['color']}' không thuộc {sorted(COLORS)}")
            if p.get("verified") != "1":
                warns.append(f"{tag}: chưa được người duyệt (verified=0)")
    return errors, warns


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--root", type=Path, default=Dataset().root)
    ap.add_argument("--fast", action="store_true", help="không mở từng ảnh")
    args = ap.parse_args(argv)

    ds = Dataset(args.root)
    errors, warns = validate(ds, check_pixels=not args.fast)
    report = [f"ERROR {e}" for e in errors] + [f"WARN  {w}" for w in warns]
    ds.reports.mkdir(parents=True, exist_ok=True)
    (ds.reports / "validation.txt").write_text("\n".join(report) + "\n", encoding="utf-8")
    kinds = Counter(w.split(": ", 1)[1].split(" (")[0].split(" '")[0] for w in warns if ": " in w)
    print(f"{len(errors)} lỗi · {len(warns)} cảnh báo → {ds.reports / 'validation.txt'}")
    for e in errors[:20]:
        print(f"  ERROR {e}")
    for kind, n in kinds.most_common(8):
        print(f"  WARN  ×{n:<4} {kind}")
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
