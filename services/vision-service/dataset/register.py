"""Đưa một thư mục ảnh (tự chụp, snapshot cũ...) vào dataset: copy + đặt tên <source>_00001.jpg, ghi images.csv.

    python -m dataset.register --src D:/anh-bai-xe --source self_captured --capture phone --license "own"
    python -m dataset.register --src data/legacy/snapshots --source legacy_snapshots --capture screen \
        --license "internal" --plate-from-filename --known-plates 27F-222.27,30F-557.75,30E-485.88

--hints file.csv (cột file,plate): biển số thật của từng ảnh, ghi lúc đi chụp → nhập nhanh, đỡ gõ lại trong Label Studio.
--plate-from-filename: tên file snapshot cũ có dạng 27F_22227_in_<thời gian>.jpg nhưng đó là kết quả hệ thống TỰ ĐỌC
(có thể sai) → chỉ dùng làm gợi ý; có --known-plates thì ghép về biển thật gần nhất, không ghép được thì bỏ trống.
Gợi ý (plate_hint) dùng để gom ảnh cùng một xe vào cùng một tập khi chia train/val/test.
"""
from __future__ import annotations

import argparse
import csv
import re
import shutil
import sys
from pathlib import Path

from dataset.common import (CAPTURES, IMAGE_EXTS, NIGHT_BRIGHTNESS, Dataset, brightness, read_image, sha1_of)
from dataset.plate_label import canonical_plate, snap_to_known

_SOURCE_RE = re.compile(r"^[a-z0-9_]+$")


def guess_from_filename(name: str) -> str:
    """'27F_22227_in_20260529_195947.jpg' → '27F22227' (2 cụm đầu)."""
    return "".join(Path(name).stem.split("_")[:2]).upper()


def read_hints(path: Path) -> dict[str, str]:
    """CSV cột file,plate (hoặc file,expected_plate như eval/labels.csv) → {tên file: biển chuẩn}."""
    with path.open(encoding="utf-8", newline="") as f:
        return {r["file"]: canonical_plate(r.get("plate") or r.get("expected_plate")) or ""
                for r in csv.DictReader(f)}


def register(src: Path, source: str, capture: str, license_: str, ds: Dataset,
             plate_from_filename: bool = False, known_plates: list[str] | None = None,
             hints: dict[str, str] | None = None) -> dict:
    if not _SOURCE_RE.match(source):
        raise ValueError("source chỉ gồm chữ thường, số, gạch dưới (vd self_captured)")
    if capture not in CAPTURES:
        raise ValueError(f"capture phải thuộc {sorted(CAPTURES)}")

    rows = ds.load_images()
    known_sha = {r["sha1"]: r["image_id"] for r in rows}
    used = {r["image_id"] for r in rows}
    next_no = 1 + max((int(r["image_id"].rsplit("_", 1)[1]) for r in rows if r["source"] == source), default=0)
    stats = {"added": 0, "duplicate": 0, "unreadable": 0, "hinted": 0}

    for path in sorted(p for p in src.rglob("*") if p.suffix.lower() in IMAGE_EXTS):
        sha = sha1_of(path)
        if sha in known_sha:
            stats["duplicate"] += 1
            continue
        image = read_image(path)
        if image is None:
            stats["unreadable"] += 1
            continue
        while f"{source}_{next_no:05d}" in used:
            next_no += 1
        image_id = f"{source}_{next_no:05d}"
        rel = f"images/{source}/{image_id}{path.suffix.lower().replace('.jpeg', '.jpg')}"
        (ds.root / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, ds.root / rel)

        hint = (hints or {}).get(path.name, "")
        if hint:
            stats["hinted"] += 1
        elif plate_from_filename:
            guess = guess_from_filename(path.name)
            hint = (snap_to_known(guess, known_plates) if known_plates else canonical_plate(guess)) or ""
            stats["hinted"] += bool(hint)
        light = brightness(image)
        rows.append({"image_id": image_id, "file": rel, "source": source, "license": license_, "capture": capture,
                     "width": image.shape[1], "height": image.shape[0], "sha1": sha, "brightness": f"{light:.1f}",
                     "lighting": "night" if light < NIGHT_BRIGHTNESS else "day", "plate_hint": hint,
                     "group": "", "dup_of": "", "split": "", "notes": f"orig={path.name}"})
        known_sha[sha] = image_id
        used.add(image_id)
        next_no += 1
        stats["added"] += 1

    ds.save_images(rows)
    return stats


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", required=True, type=Path)
    ap.add_argument("--source", required=True)
    ap.add_argument("--capture", default="unknown", choices=sorted(CAPTURES))
    ap.add_argument("--license", default="unknown", help="giấy phép / quyền dùng ảnh, vd 'CC BY 4.0', 'own'")
    ap.add_argument("--hints", type=Path, help="CSV cột file,plate – biển số thật của từng ảnh")
    ap.add_argument("--plate-from-filename", action="store_true")
    ap.add_argument("--known-plates", default="", help="danh sách biển thật, phân tách bằng dấu phẩy")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    known = [k for k in args.known_plates.split(",") if k.strip()]
    stats = register(args.src, args.source, args.capture, args.license, Dataset(args.root),
                     args.plate_from_filename, known, read_hints(args.hints) if args.hints else None)
    print(f"Thêm {stats['added']} ảnh · bỏ {stats['duplicate']} ảnh trùng · {stats['unreadable']} ảnh hỏng"
          + (f" · {stats['hinted']} ảnh có biển số gợi ý" if args.plate_from_filename or args.hints else ""))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
