"""Đo chất lượng nhận diện biển số trên bộ ảnh có nhãn đúng (eval/labels.csv – nhãn gán bằng mắt, KHÔNG lấy từ tên
file snapshot vì đó là kết quả chính hệ thống tự đọc).

    python -m eval.run_eval                     # chạy từ services/vision-service
    python -m eval.run_eval --out eval/results/baseline.json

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
from app.domain.plate import same_plate
from app.main import build_recognizer

HERE = Path(__file__).resolve().parent


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    ap.add_argument("--labels", default=str(HERE / "labels.csv"))
    ap.add_argument("--out", default=str(HERE / "results" / "latest.json"))
    args = ap.parse_args()

    recognizer = build_recognizer(Settings())
    rows = list(csv.DictReader(open(args.labels, encoding="utf-8")))
    results, counts = [], {"correct_accepted": 0, "wrong_accepted": 0, "review_correct": 0, "review_wrong": 0, "not_read": 0}

    for row in rows:
        r = recognizer.execute((HERE / "images" / row["file"]).read_bytes())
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
                        "fallback": r.used_fallback_region, "ms": r.elapsed_ms})

    n = len(rows)
    read_right = counts["correct_accepted"] + counts["review_correct"]
    summary = {**counts, "total": n,
               "read_correctly": read_right,
               "auto_accept_precision": round(counts["correct_accepted"] / max(1, counts["correct_accepted"] + counts["wrong_accepted"]), 3),
               "p50_ms": int(statistics.median(x["ms"] for x in results))}
    print(f"\n  Đọc đúng {read_right}/{n} · tự động chấp nhận đúng {counts['correct_accepted']} · "
          f"SAI mà vẫn chấp nhận {counts['wrong_accepted']} · cần review {counts['review_correct'] + counts['review_wrong']} · "
          f"không đọc được {counts['not_read']} · p50 {summary['p50_ms']} ms")
    Path(args.out).parent.mkdir(parents=True, exist_ok=True)
    Path(args.out).write_text(json.dumps({"summary": summary, "results": results}, ensure_ascii=False, indent=1), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
