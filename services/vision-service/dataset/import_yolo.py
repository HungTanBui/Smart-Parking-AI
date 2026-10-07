"""Nhập một dataset đã gán nhãn định dạng YOLO (export "YOLOv8" từ Roboflow Universe, Kaggle...) vào dataset chung.

    python -m dataset.import_yolo --src D:/downloads/vn-plates.v3i.yolov8 --source rf_vn_plates --license "CC BY 4.0"

- Gộp mọi lớp có tên chứa plate / bien / bsx / lp thành 1 lớp license_plate (đổi bằng --plate-classes "0,2").
  Lớp khác (car, person...) bị bỏ. Dataset gán nhãn TỪNG KÝ TỰ (mỗi chữ một lớp) không dùng được ở bước này.
- Chữ trên biển thường không có → plates.csv để trống plate_text, verified=0; điền sau bằng Label Studio.
- Ảnh trùng (cùng sha1) với ảnh đã có thì bỏ qua.
- --include REGEX: chỉ nhập ảnh có tên file khớp (vd chỉ lấy ô tô, bỏ xe máy / ảnh augment sẵn của bộ gốc):
    python -m dataset.import_yolo --src D:/downloads/LP_detection --source lp_detection_car --license "..." \
        --include "^CarLongPlate\\d"
"""
from __future__ import annotations

import argparse
import ast
import re
import shutil
import sys
from pathlib import Path

from dataset.common import IMAGE_EXTS, NIGHT_BRIGHTNESS, Dataset, brightness, read_image, read_yolo, sha1_of, write_yolo

_PLATE_NAME = re.compile(r"plate|bien|bsx|\blp\b|license", re.IGNORECASE)


def read_class_names(src: Path) -> list[str]:
    """Đọc 'names' trong data.yaml mà không cần PyYAML (3 kiểu Roboflow/Ultralytics hay dùng)."""
    yaml = next((p for p in (src / "data.yaml", src / "dataset.yaml") if p.is_file()), None)
    if yaml is None:
        return []
    lines = yaml.read_text(encoding="utf-8").splitlines()
    for i, line in enumerate(lines):
        if not line.startswith("names:"):
            continue
        rest = line.split(":", 1)[1].strip()
        if rest.startswith("["):                                   # names: ['plate', 'car']
            return [str(x) for x in ast.literal_eval(rest)]
        names: dict[int, str] = {}
        for j, sub in enumerate(lines[i + 1:]):
            if not sub.startswith((" ", "\t", "-")):
                break
            sub = sub.strip()
            if sub.startswith("-"):                                # - plate
                names[j] = sub[1:].strip().strip("'\"")
            elif ":" in sub:                                       # 0: plate
                k, v = sub.split(":", 1)
                names[int(k)] = v.strip().strip("'\"")
        return [names[k] for k in sorted(names)]
    return []


def import_yolo(src: Path, source: str, license_: str, ds: Dataset, plate_classes: set[int] | None = None,
                include: str | None = None) -> dict:
    names = read_class_names(src)
    if plate_classes is None:
        plate_classes = {i for i, n in enumerate(names) if _PLATE_NAME.search(n)} or ({0} if len(names) <= 1 else set())
    if not plate_classes:
        raise ValueError(f"Không đoán được lớp biển số trong {names} – chỉ rõ bằng --plate-classes")

    rows, plates = ds.load_images(), ds.load_plates()
    known_sha = {r["sha1"] for r in rows}
    next_no = 1 + max((int(r["image_id"].rsplit("_", 1)[1]) for r in rows if r["source"] == source), default=0)
    stats = {"added": 0, "duplicate": 0, "no_label": 0, "boxes": 0, "dropped_boxes": 0}
    keep = re.compile(include) if include else None

    for img in sorted(p for p in src.rglob("*") if p.suffix.lower() in IMAGE_EXTS and "images" in p.parts
                      and (keep is None or keep.search(p.name))):
        label = Path(*["labels" if part == "images" else part for part in img.parts]).with_suffix(".txt")
        if not label.is_file():
            stats["no_label"] += 1
            continue
        sha = sha1_of(img)
        if sha in known_sha:
            stats["duplicate"] += 1
            continue
        image = read_image(img)
        if image is None:
            continue
        boxes = read_yolo(label)
        kept = [(0, *b[1:]) for b in boxes if b[0] in plate_classes]
        stats["dropped_boxes"] += len(boxes) - len(kept)

        image_id = f"{source}_{next_no:05d}"
        rel = f"images/{source}/{image_id}{img.suffix.lower().replace('.jpeg', '.jpg')}"
        (ds.root / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(img, ds.root / rel)
        write_yolo(ds.root / "labels" / source / f"{image_id}.txt", kept)
        light = brightness(image)
        rows.append({"image_id": image_id, "file": rel, "source": source, "license": license_, "capture": "web",
                     "width": image.shape[1], "height": image.shape[0], "sha1": sha, "brightness": f"{light:.1f}",
                     "lighting": "night" if light < NIGHT_BRIGHTNESS else "day", "notes": f"orig={img.name}"})
        plates += [{"image_id": image_id, "box_index": k, "plate_text": "", "layout": "", "color": "",
                    "readable": "", "verified": "0", "notes": "imported box"} for k in range(len(kept))]
        known_sha.add(sha)
        next_no += 1
        stats["added"] += 1
        stats["boxes"] += len(kept)

    ds.save_images(rows)
    ds.save_plates(plates)
    stats["classes"] = {i: names[i] if i < len(names) else str(i) for i in sorted(plate_classes)}
    return stats


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", required=True, type=Path)
    ap.add_argument("--source", required=True)
    ap.add_argument("--license", required=True, help="ghi đúng giấy phép của dataset gốc, vd 'CC BY 4.0'")
    ap.add_argument("--plate-classes", default="", help="id lớp biển số trong dataset gốc, vd '0,2'")
    ap.add_argument("--include", help="regex tên file ảnh cần nhập, vd '^CarLongPlate\\d'")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    classes = {int(x) for x in args.plate_classes.split(",") if x.strip()} or None
    s = import_yolo(args.src, args.source, args.license, Dataset(args.root), classes, args.include)
    print(f"Lớp biển số: {s['classes']} · thêm {s['added']} ảnh, {s['boxes']} khung · bỏ {s['dropped_boxes']} khung lớp "
          f"khác · {s['duplicate']} ảnh trùng · {s['no_label']} ảnh không có file nhãn")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
