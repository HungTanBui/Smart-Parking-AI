"""Thống kê dataset (dán vào báo cáo / mô tả MR) + đối chiếu với yêu cầu test set của SRS 6.2.2.

    python -m dataset.stats                  # in ra + ghi data/dataset/reports/stats.md
"""
from __future__ import annotations

import argparse
import sys
from collections import Counter
from pathlib import Path

from dataset.common import SPLITS, Dataset, plates_by_image, read_yolo
from dataset.plate_label import UNREADABLE, canonical_plate
from dataset.split import MIN_TEST_IMAGES


def _table(title: str, counter: Counter, total: int) -> list[str]:
    lines = [f"| {title} | Số lượng | % |", "|---|---:|---:|"]
    for key, n in counter.most_common():
        lines.append(f"| {key or '(trống)'} | {n} | {100 * n / max(1, total):.1f} |")
    return lines + [""]


def build_report(ds: Dataset) -> str:
    images = ds.load_images()
    plates = plates_by_image(ds.load_plates())
    all_plates = [p for rows in plates.values() for p in rows]
    labelled = [r for r in images if ds.label_path(r).is_file()]
    heights = Counter()
    for row in labelled:
        for _, _, _, _, bh in read_yolo(ds.label_path(row)):
            px = bh * int(row["height"])
            heights["< 20 px" if px < 20 else "20–40 px" if px < 40 else "40–80 px" if px < 80 else "≥ 80 px"] += 1
    vehicles = {canonical_plate(p["plate_text"]) for p in all_plates if p.get("plate_text")} | \
               {canonical_plate(r["plate_hint"]) for r in images if r.get("plate_hint")}
    vehicles -= {None, UNREADABLE}
    verified = sum(p.get("verified") == "1" for p in all_plates)

    md = ["# Thống kê dataset biển số", "",
          f"- Ảnh: **{len(images)}** · đã có nhãn khung: **{len(labelled)}** · ảnh không có biển: "
          f"{sum(1 for r in labelled if not plates.get(r['image_id']))}",
          f"- Biển số (khung): **{len(all_plates)}** · đã duyệt: **{verified}** · không đọc được ({UNREADABLE}): "
          f"{sum(p.get('plate_text') == UNREADABLE for p in all_plates)}",
          f"- Số xe khác nhau (theo biển): **{len(vehicles)}**", ""]
    md += _table("Nguồn", Counter(r["source"] for r in images), len(images))
    md += _table("Tập", Counter(r.get("split", "") for r in images), len(images))
    md += _table("Cách chụp", Counter(r.get("capture", "") for r in images), len(images))
    md += _table("Ánh sáng", Counter(r.get("lighting", "") for r in images), len(images))
    md += _table("Kiểu biển", Counter(p.get("layout", "") for p in all_plates), len(all_plates))
    md += _table("Màu biển", Counter(p.get("color", "") for p in all_plates), len(all_plates))
    md += _table("Chiều cao biển", heights, sum(heights.values()))

    test = [r for r in images if r.get("split") == "test"]
    test_ids = {r["image_id"] for r in test}
    test_layouts = Counter(p.get("layout") for i in test_ids for p in plates.get(i, []))
    test_light = Counter(r.get("lighting") for r in test)
    test_plates = [p for i in test_ids for p in plates.get(i, [])]
    checks = [(f"≥ {MIN_TEST_IMAGES} ảnh", len(test) >= MIN_TEST_IMAGES, str(len(test))),
              ("Có biển 1 dòng", test_layouts["1line"] > 0, str(test_layouts["1line"])),
              ("Có biển 2 dòng", test_layouts["2line"] > 0, str(test_layouts["2line"])),
              ("Có ảnh đêm", test_light["night"] > 0, str(test_light["night"])),
              ("Mọi nhãn test đã duyệt", bool(test_plates) and all(p.get("verified") == "1" for p in test_plates),
               f"{sum(p.get('verified') == '1' for p in test_plates)}/{len(test_plates)}")]
    md += ["## Test set so với SRS 6.2.2", "", "| Yêu cầu | Đạt | Hiện có |", "|---|---|---:|"]
    md += [f"| {name} | {'✅' if ok else '❌'} | {value} |" for name, ok, value in checks]
    split_sizes = " · ".join(f"{s} {sum(r.get('split') == s for r in images)}" for s in SPLITS)
    return "\n".join(md + ["", f"_{split_sizes}_", ""])


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)
    ds = Dataset(args.root)
    report = build_report(ds)
    ds.reports.mkdir(parents=True, exist_ok=True)
    (ds.reports / "stats.md").write_text(report, encoding="utf-8")
    print(report)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
