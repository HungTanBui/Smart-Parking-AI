"""Đo model phát hiện biển số trên các ảnh đã có khung chuẩn: tìm đúng bao nhiêu biển (recall), khung thừa bao nhiêu
(precision), lệch khung (IoU). Dùng làm mốc so sánh model hiện tại (license_plate_detector.pt của python-ai) với model
train lại ở Module 3.

    python -m dataset.eval_detector --sample 300                       # model mặc định của vision-service
    python -m dataset.eval_detector --model runs/detect/train/weights/best.pt --split test

Chỉ đọc dataset, không sửa nhãn. Kết quả: in bảng + ghi reports/detector_<tên model>.md
"""
from __future__ import annotations

import argparse
import random
import sys
from collections import defaultdict
from pathlib import Path

from dataset.common import Dataset, plates_by_image, read_image, read_yolo, yolo_to_xyxy

IOU_MATCH = 0.5


def iou(a, b) -> float:
    ix = max(0, min(a[2], b[2]) - max(a[0], b[0]))
    iy = max(0, min(a[3], b[3]) - max(a[1], b[1]))
    inter = ix * iy
    union = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - inter
    return inter / union if union > 0 else 0.0


def match(truth: list, preds: list, threshold: float = IOU_MATCH) -> tuple[int, int, int, list[float]]:
    """Ghép tham lam theo IoU giảm dần → (đúng, sót, thừa, IoU của các cặp đúng)."""
    pairs = sorted(((iou(t, p), i, j) for i, t in enumerate(truth) for j, p in enumerate(preds)), reverse=True)
    used_t, used_p, ious = set(), set(), []
    for value, i, j in pairs:
        if value < threshold or i in used_t or j in used_p:
            continue
        used_t.add(i)
        used_p.add(j)
        ious.append(value)
    return len(ious), len(truth) - len(ious), len(preds) - len(ious), ious


def evaluate(ds: Dataset, detector, conf: float, sample: int | None, split: str | None, seed: int = 42) -> dict:
    plates = plates_by_image(ds.load_plates())
    rows = [r for r in ds.load_images() if ds.label_path(r).is_file()
            and (not split or r.get("split") == split)
            # Chỉ chấm trên khung do người / dataset gốc gán – khung do chính model gán trước (det=...) mà chưa duyệt
            # thì so với model là tự chấm điểm mình.
            and not any("det=" in p.get("notes", "") and p.get("verified") != "1" for p in plates.get(r["image_id"], []))]
    if sample and len(rows) > sample:
        rows = random.Random(seed).sample(rows, sample)
    groups: dict[str, dict] = defaultdict(lambda: {"tp": 0, "fn": 0, "fp": 0, "ious": [], "images": 0})
    for row in rows:
        image = read_image(ds.image_path(row))
        if image is None:
            continue
        h, w = image.shape[:2]
        truth = [yolo_to_xyxy(*b[1:], w, h) for b in read_yolo(ds.label_path(row))]
        preds = [d.box for d in detector.detect(image) if d.score >= conf]
        tp, fn, fp, ious = match(truth, preds)
        layouts = {p.get("layout") or "?" for p in plates.get(row["image_id"], [])} or {"?"}
        for key in ["Tất cả", f"nguồn: {row['source']}", *(f"kiểu: {l}" for l in layouts)]:
            g = groups[key]
            g["tp"] += tp
            g["fn"] += fn
            g["fp"] += fp
            g["ious"] += ious
            g["images"] += 1
    return dict(groups)


def report(groups: dict, model: Path, conf: float) -> str:
    lines = [f"# Đánh giá model phát hiện biển: `{model.name}` (conf ≥ {conf}, IoU ≥ {IOU_MATCH})", "",
             "| Nhóm | Ảnh | Biển | Tìm đúng (recall) | Khung đúng (precision) | IoU TB |", "|---|---:|---:|---:|---:|---:|"]
    for key in sorted(groups, key=lambda k: (k != "Tất cả", k)):
        g = groups[key]
        total, found = g["tp"] + g["fn"], g["tp"] + g["fp"]
        lines.append(f"| {key} | {g['images']} | {total} | {g['tp'] / max(1, total):.1%} | "
                     f"{g['tp'] / max(1, found):.1%} | {sum(g['ious']) / max(1, len(g['ious'])):.2f} |")
    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    from app.core.config import Settings

    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--model", type=Path, default=Settings().plate_model)
    ap.add_argument("--conf", type=float, default=0.25)
    ap.add_argument("--sample", type=int, help="chấm ngẫu nhiên N ảnh cho nhanh")
    ap.add_argument("--split", choices=["train", "val", "test"])
    ap.add_argument("--device", default="cpu")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    from app.infrastructure.detection.yolo import YoloPlateDetector
    ds = Dataset(args.root)
    groups = evaluate(ds, YoloPlateDetector(str(args.model), args.device), args.conf, args.sample, args.split)
    text = report(groups, args.model, args.conf)
    ds.reports.mkdir(parents=True, exist_ok=True)
    (ds.reports / f"detector_{args.model.stem}.md").write_text(text, encoding="utf-8")
    print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
