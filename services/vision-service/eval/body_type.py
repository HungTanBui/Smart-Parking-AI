"""Đo model kiểu thân ô tô trên xe VN thật: data/dataset/body_types.csv, phần split=test (khung xe trong ảnh test + nhãn gán
bằng mắt; bỏ các ảnh chỉ chụp sát lưới tản nhiệt vì không nhìn ra thân xe). Ảnh có biển số → không đưa vào repo.

    python -m eval.body_type
    python -m eval.body_type --model D:/khac/vehicle_body_type.onnx
"""
from __future__ import annotations

import argparse
import csv
import sys
from collections import Counter
from pathlib import Path

import cv2

from app.core.config import Settings
from app.domain.vehicle import BODY_TYPE_MIN_CONFIDENCE
from app.infrastructure.classification.onnx_body_type import OnnxBodyTypeClassifier
from dataset.common import Dataset


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--model", type=Path, default=Settings().body_type_model)
    args = ap.parse_args(argv)

    ds = Dataset()
    images = {r["image_id"]: r for r in ds.load_images()}
    classifier = OnnxBodyTypeClassifier(str(args.model))
    right, answered, per, confusion = 0, 0, Counter(), Counter()
    # Phần "train" (xe khác, cắt từ tập train của dataset) dùng để train model → chỉ chấm trên phần "test".
    rows = [r for r in csv.DictReader(open(ds.root / "body_types.csv", encoding="utf-8")) if r.get("split", "test") == "test"]
    for r in rows:
        image = cv2.imread(str(ds.image_path(images[r["image_id"]])))
        x1, y1, x2, y2 = (int(r[k]) for k in ("x1", "y1", "x2", "y2"))
        kind, confidence = classifier.classify(image[y1:y2, x1:x2])
        ok = kind.value == r["body_type"]
        right += ok
        per[(r["body_type"], ok)] += 1
        if confidence >= BODY_TYPE_MIN_CONFIDENCE:
            answered += 1
            confusion[(r["body_type"], kind.value, ok)] += 1
    kept = sum(n for (_, _, ok), n in confusion.items())
    kept_right = sum(n for (_, _, ok), n in confusion.items() if ok)
    print(f"{len(rows)} xe: đúng {right}/{len(rows)} ({right / len(rows):.0%}) · trả lời (tin ≥ {BODY_TYPE_MIN_CONFIDENCE}) "
          f"{answered}, trong đó đúng {kept_right}/{kept}")
    for t in sorted({k for k, _ in per}):
        print(f"  {t:10} {per[(t, True)]}/{per[(t, True)] + per[(t, False)]}")
    wrong = [f"{a}→{b}×{n}" for (a, b, ok), n in confusion.items() if not ok]
    print("  nhầm (khi đã trả lời):", ", ".join(wrong) or "không")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
