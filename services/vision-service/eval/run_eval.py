"""Đo chất lượng nhận diện biển số trên bộ ảnh có nhãn đúng (eval/labels.csv – nhãn gán bằng mắt, KHÔNG lấy từ tên
file snapshot vì đó là kết quả chính hệ thống tự đọc).

    python -m eval.run_eval                     # chạy từ services/vision-service
    python -m eval.run_eval --out eval/results/baseline.json
    python -m eval.run_eval --split test        # chấm trên test set của dataset (data/dataset, xem dataset/README.md)

Chỉ số quan trọng với bãi xe: SAI MÀ VẪN TỰ ĐỘNG CHẤP NHẬN (tính tiền nhầm xe / cho nhầm xe ra) phải bằng 0;
đọc chưa chắc thì chuyển nhân viên xác nhận (review) – chậm hơn nhưng an toàn.
"""
from __future__ import annotations

import argparse
import csv
import json
import statistics
import sys
from pathlib import Path

from app.core.config import Settings
from app.domain.plate import normalize, same_plate
from app.main import build_recognizer
from dataset.common import SPLITS, Dataset, plates_by_image
from dataset.plate_label import UNREADABLE, canonical_plate

HERE = Path(__file__).resolve().parent


def vehicle_kind(plate: str) -> str:
    """Biển xe máy có số sau chữ seri (59X1-123.45, 90H5-0741); ô tô thì không (51F-888.38)."""
    return "xe máy" if normalize(plate)[3:4].isdigit() and "-" in plate[4:5] else "ô tô"


def dataset_rows(ds: Dataset, split: str) -> list[dict]:
    """Ảnh thuộc `split` có đúng 1 biển, đã duyệt và đọc được trọn vẹn → nhãn cho cả pipeline (tìm biển + đọc chữ)."""
    plates = plates_by_image(ds.load_plates())
    rows = []
    for img in ds.load_images():
        mine = plates.get(img["image_id"], [])
        if img.get("split") != split or len(mine) != 1:
            continue
        p = mine[0]
        text = canonical_plate(p.get("plate_text"))
        if p.get("verified") == "1" and p.get("readable") != "0" and text not in (None, UNREADABLE):
            rows.append({"file": img["file"], "expected_plate": text, "layout": p.get("layout", "")})
    return rows


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    ap.add_argument("--labels", default=str(HERE / "labels.csv"))
    ap.add_argument("--split", choices=SPLITS, help="chấm trên một tập của dataset thay cho eval/labels.csv")
    ap.add_argument("--out", default=None, help="mặc định eval/results/latest.json; với --split: data/dataset/reports/")
    args = ap.parse_args()

    recognizer = build_recognizer(Settings())
    if args.split:   # kết quả từng ảnh có biển số thật → ghi vào data/ (không commit), README chỉ ghi số tổng hợp
        ds = Dataset()
        rows, images, out = dataset_rows(ds, args.split), ds.root, ds.reports / f"e2e_{args.split}.json"
    else:
        rows = list(csv.DictReader(open(args.labels, encoding="utf-8")))
        images, out = HERE / "images", HERE / "results" / "latest.json"
    out = Path(args.out) if args.out else out
    results, counts = [], {"correct_accepted": 0, "wrong_accepted": 0, "review_correct": 0, "review_wrong": 0, "not_read": 0}

    for row in rows:
        r = recognizer.execute((images / row["file"]).read_bytes())
        if r.accepted:
            outcome = "correct_accepted" if same_plate(r.plate, row["expected_plate"]) else "wrong_accepted"
        elif r.plate_candidate:
            outcome = "review_correct" if same_plate(r.plate_candidate, row["expected_plate"]) else "review_wrong"
        else:
            outcome = "not_read"
        counts[outcome] += 1
        mark = {"correct_accepted": "✓", "wrong_accepted": "✗ SAI-CHẤP-NHẬN", "review_correct": "? review (đúng)",
                "review_wrong": "? review (sai)", "not_read": "– không đọc được"}[outcome]
        print(f"  {row['file']:<42} {row['expected_plate']:<11} → {(r.plate or r.plate_candidate or '-'):<12} "
              f"{r.confidence_status.value:<6} {r.elapsed_ms:>5} ms  {mark}")
        results.append({"file": row["file"], "expected": row["expected_plate"], "plate": r.plate,
                        "candidate": r.plate_candidate, "status": r.confidence_status.value, "outcome": outcome,
                        "fallback": r.used_fallback_region, "ms": r.elapsed_ms, "layout": row.get("layout", ""),
                        "vehicle": vehicle_kind(row["expected_plate"])})

    n = len(rows)
    read_right = counts["correct_accepted"] + counts["review_correct"]
    summary = {**counts, "total": n,
               "read_correctly": read_right,
               "auto_accept_precision": round(counts["correct_accepted"] / max(1, counts["correct_accepted"] + counts["wrong_accepted"]), 3),
               "p50_ms": int(statistics.median(x["ms"] for x in results))}
    for layout in sorted({x["layout"] for x in results} - {""}):
        mine = [x for x in results if x["layout"] == layout]
        right = sum(x["outcome"] in ("correct_accepted", "review_correct") for x in mine)
        summary[f"read_correctly_{layout}"] = f"{right}/{len(mine)}"
    by_vehicle = {}
    for kind in sorted({x["vehicle"] for x in results}):
        mine = [x["outcome"] for x in results if x["vehicle"] == kind]
        by_vehicle[kind] = {"total": len(mine), **{k: mine.count(k) for k in counts}}
    summary["by_vehicle"] = by_vehicle
    print(f"\n  Đọc đúng {read_right}/{n} · tự động chấp nhận đúng {counts['correct_accepted']} · "
          f"SAI mà vẫn chấp nhận {counts['wrong_accepted']} · cần review {counts['review_correct'] + counts['review_wrong']} · "
          f"không đọc được {counts['not_read']} · p50 {summary['p50_ms']} ms")
    for key in (k for k in summary if k.startswith("read_correctly_")):
        print(f"  {key.removeprefix('read_correctly_')}: đọc đúng {summary[key]}")
    if len(by_vehicle) > 1:
        for kind, c in by_vehicle.items():
            print(f"  {kind}: đọc đúng {c['correct_accepted'] + c['review_correct']}/{c['total']} · tự động chấp nhận đúng "
                  f"{c['correct_accepted']} · SAI mà vẫn chấp nhận {c['wrong_accepted']} · không đọc được {c['not_read']}")
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps({"summary": summary, "results": results}, ensure_ascii=False, indent=1), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
