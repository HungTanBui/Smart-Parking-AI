"""Đóng gói dataset thành 1 file zip tự chứa để train ở nơi khác (Kaggle, Colab, máy có GPU).

    python -m dataset.export --out D:/smart-parking/export/vn-plates.zip
    python -m dataset.export --out ... --exclude-sources self_captured     # không đưa ảnh tự chụp lên mạng

Cấu trúc trong zip (Ultralytics đọc thẳng, đường dẫn tương đối):
    vn-plates/
    ├── data.yaml                     # path: . – notebook ghi lại path tuyệt đối khi chạy
    ├── images/{train,val,test}/      labels/{train,val,test}/
    ├── ocr/{train,val,test}/ + ocr/labels.csv     (nếu đã chạy dataset.crop)
    └── README.txt                    # nguồn + giấy phép từng nguồn, số lượng
Phải chạy dataset.split trước. Ảnh test vẫn được đóng gói (để chấm điểm) nhưng KHÔNG dùng để train.
"""
from __future__ import annotations

import argparse
import sys
import zipfile
from collections import Counter
from pathlib import Path

from dataset.common import CLASS_NAMES, SPLITS, Dataset

ROOT_NAME = "vn-plates"


def export(ds: Dataset, out: Path, exclude_sources: set[str] | None = None, with_ocr: bool = True) -> dict:
    rows = [r for r in ds.load_images()
            if r.get("split") in SPLITS and ds.label_path(r).is_file()
            and not (exclude_sources and r["source"] in exclude_sources)]
    if not rows:
        raise ValueError("Chưa có ảnh nào được chia tập – chạy python -m dataset.split trước")
    out.parent.mkdir(parents=True, exist_ok=True)
    counts = Counter(r["split"] for r in rows)
    licenses = {}
    for r in rows:
        licenses.setdefault(r["source"], (r.get("license", ""), Counter()))[1][r["split"]] += 1

    with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_STORED) as z:   # ảnh jpg đã nén sẵn → không nén lại
        for r in rows:
            name = Path(r["file"]).name
            z.write(ds.image_path(r), f"{ROOT_NAME}/images/{r['split']}/{name}")
            z.write(ds.label_path(r), f"{ROOT_NAME}/labels/{r['split']}/{Path(name).with_suffix('.txt')}")
        names = "".join(f"  {i}: {n}\n" for i, n in enumerate(CLASS_NAMES))
        z.writestr(f"{ROOT_NAME}/data.yaml",
                   f"path: .\ntrain: images/train\nval: images/val\ntest: images/test\nnames:\n{names}")
        ocr_dir, ocr_count = ds.root / "ocr", 0
        kept_ids = {r["image_id"] for r in rows}
        if with_ocr and (ocr_dir / "labels.csv").is_file():
            lines = (ocr_dir / "labels.csv").read_text(encoding="utf-8").splitlines()
            kept = [lines[0]] + [l for l in lines[1:] if l.split(",", 1)[0].split("/", 1)[1].rsplit("_", 1)[0] in kept_ids]
            for line in kept[1:]:
                rel = line.split(",", 1)[0]
                z.write(ocr_dir / rel, f"{ROOT_NAME}/ocr/{rel}")
            z.writestr(f"{ROOT_NAME}/ocr/labels.csv", "\n".join(kept) + "\n")
            ocr_count = len(kept) - 1
        readme = ["Dataset biển số xe Việt Nam – Smart Parking (Group 1, HCM26_CPL_NET_07). Chỉ dùng cho học tập.", "",
                  "Lớp: 0 = license_plate (khung YOLO chuẩn hoá). ocr/labels.csv: chữ biển số của từng ảnh cắt.", "",
                  "Nguồn | giấy phép | train / val / test:"]
        readme += [f"- {src} | {lic} | {c['train']} / {c['val']} / {c['test']}" for src, (lic, c) in sorted(licenses.items())]
        z.writestr(f"{ROOT_NAME}/README.txt", "\n".join(readme) + "\n")
    return {"images": len(rows), **counts, "ocr": ocr_count, "mb": round(out.stat().st_size / 1e6, 1)}


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--exclude-sources", default="", help="các source KHÔNG đóng gói, phân tách bằng dấu phẩy")
    ap.add_argument("--no-ocr", action="store_true")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    excluded = {s for s in args.exclude_sources.split(",") if s.strip()} or None
    s = export(Dataset(args.root), args.out, excluded, not args.no_ocr)
    print(f"{s['images']} ảnh (train {s.get('train', 0)} · val {s.get('val', 0)} · test {s.get('test', 0)}) · "
          f"{s['ocr']} ảnh OCR → {args.out} ({s['mb']} MB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
