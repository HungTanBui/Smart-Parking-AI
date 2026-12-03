"""Đo phần phát hiện ô có xe (occupancy) trên PKLot (UFPR, CC BY 4.0) – SRS: độ chính xác phát hiện ô > 85%.

    python -m eval.spots_pklot --root D:/smart-parking/downloads/pklot/PKLot/PKLot --images 150

PKLot: 12.416 ảnh camera trên cao của 3 bãi (PUCPR, UFPR04, UFPR05) × nắng / mây / mưa, mỗi ảnh có file XML ghi đa
giác + trạng thái (trống / có xe) của từng ô. Lấy mẫu đều theo bãi × thời tiết, chọn NGÀY khác nhau cho phần chỉnh
ngưỡng (--tune) và phần báo cáo để không chấm trên chính ảnh dùng để chỉnh.
"""
from __future__ import annotations

import argparse
import json
import random
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict
from pathlib import Path

from app.core.config import SERVICE_ROOT, Settings
from app.domain.spot import Spot
from app.domain.vehicle import VehicleType

ALL_TYPES = frozenset(VehicleType)


def read_spots(xml_path: Path) -> list[tuple[Spot, bool]]:
    spots = []
    for space in ET.parse(xml_path).getroot().iter("space"):
        points = tuple((float(p.get("x")), float(p.get("y"))) for p in space.iter("point"))
        if len(points) >= 3 and space.get("occupied") is not None:
            spots.append((Spot(space.get("id"), points, allowed_types=ALL_TYPES), space.get("occupied") == "1"))
    return spots


def sample(root: Path, per_group: int, part: str, seed: int) -> list[Path]:
    """part = 'tune' (ngày lẻ theo thứ tự) hoặc 'report' (ngày chẵn) → hai phần không chung ngày chụp."""
    rng = random.Random(seed)
    chosen = []
    for lot in sorted(p for p in root.iterdir() if p.is_dir()):
        for weather in sorted(p for p in lot.iterdir() if p.is_dir()):
            days = sorted(p for p in weather.iterdir() if p.is_dir())
            days = days[0::2] if part == "report" else days[1::2]
            images = [x for d in days for x in sorted(d.glob("*.jpg")) if x.with_suffix(".xml").is_file()]
            chosen += rng.sample(images, min(per_group, len(images)))
    return chosen


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--root", type=Path, required=True)
    ap.add_argument("--images", type=int, default=20, help="số ảnh mỗi nhóm bãi × thời tiết (9 nhóm)")
    ap.add_argument("--part", choices=("tune", "report"), default="report")
    ap.add_argument("--seed", type=int, default=7)
    ap.add_argument("--out", type=Path, default=SERVICE_ROOT / "eval" / "results" / "spots_pklot.json")
    args = ap.parse_args(argv)

    from app.main import build_spot_analyzer
    analyzer = build_spot_analyzer(Settings())
    counts = defaultdict(lambda: {"tp": 0, "tn": 0, "fp": 0, "fn": 0})
    ms = []
    images = sample(args.root, args.images, args.part, args.seed)
    for k, path in enumerate(images, 1):
        truth = read_spots(path.with_suffix(".xml"))
        result = analyzer.execute(path.read_bytes(), [s for s, _ in truth])
        ms.append(result.elapsed_ms)
        group = path.parts[-4]                         # tên bãi
        for (spot, occupied), r in zip(truth, result.spots):
            key = ("tp" if r.occupied else "fn") if occupied else ("fp" if r.occupied else "tn")
            counts[group][key] += 1
            counts["Tất cả"][key] += 1
        if k % 20 == 0:
            print(f"  {k}/{len(images)} ảnh", flush=True)

    summary = {}
    print(f"\n| Bãi | Ô | Đúng (accuracy) | Phát hiện ô có xe (recall) | Báo có xe đúng (precision) |")
    print("|---|---:|---:|---:|---:|")
    for group in sorted(counts, key=lambda g: (g == "Tất cả", g)):
        c = counts[group]
        n = sum(c.values())
        acc = (c["tp"] + c["tn"]) / n
        recall = c["tp"] / max(1, c["tp"] + c["fn"])
        precision = c["tp"] / max(1, c["tp"] + c["fp"])
        summary[group] = {**c, "accuracy": round(acc, 4), "recall": round(recall, 4), "precision": round(precision, 4)}
        print(f"| {group} | {n} | {acc:.1%} | {recall:.1%} | {precision:.1%} |")
    ms.sort()
    summary["images"], summary["p50_ms"] = len(images), ms[len(ms) // 2]
    print(f"\n{len(images)} ảnh · p50 {summary['p50_ms']} ms / ảnh")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(summary, ensure_ascii=False, indent=1), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
