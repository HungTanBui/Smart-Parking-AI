"""Đo bỏ phiếu nhiều khung hình (POST /plates/recognize-burst) so với đọc từng ảnh lẻ.

Dataset không có video cổng; dùng các nhóm ảnh chụp CÙNG một xe (cột `group` của images.csv, ≥ --frames ảnh) làm một
lượt xe qua cổng: chia mỗi nhóm thành các cụm --frames ảnh liên tiếp, mỗi cụm là một lần gọi burst. Các ảnh trong nhóm
chụp ở những lúc / góc khác nhau nên khó hơn các khung hình liên tiếp của một camera.

    python -m eval.burst                       # val + test, cụm 3 ảnh
    python -m eval.burst --split test --frames 5
"""
from __future__ import annotations

import argparse
import sys
from collections import Counter, defaultdict

from app.application.recognize_burst import RecognizeBurst
from app.core.config import Settings
from app.domain.plate import same_plate
from app.main import build_recognizer
from dataset.common import SPLITS, Dataset
from eval.run_eval import dataset_rows


def outcome(accepted: bool, plate: str | None, candidate: str | None, expected: str) -> str:
    if accepted:
        return "correct_accepted" if same_plate(plate, expected) else "wrong_accepted"
    if candidate:
        return "review_correct" if same_plate(candidate, expected) else "review_wrong"
    return "not_read"


def report(title: str, counts: Counter) -> None:
    n = sum(counts.values())
    print(f"  {title:<22} {n:>4} · tự động chấp nhận đúng {counts['correct_accepted']} · SAI mà vẫn chấp nhận "
          f"{counts['wrong_accepted']} · review (gợi ý đúng) {counts['review_correct']} · review (gợi ý sai) "
          f"{counts['review_wrong']} · không đọc được {counts['not_read']}")


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--split", choices=SPLITS, action="append", help="mặc định: val và test")
    ap.add_argument("--frames", type=int, default=3)
    args = ap.parse_args(argv)

    ds = Dataset()
    group_of = {img["file"]: img.get("group") or img["image_id"] for img in ds.load_images()}
    groups: dict[str, list[dict]] = defaultdict(list)
    for split in args.split or ["val", "test"]:
        for row in dataset_rows(ds, split):
            groups[group_of[row["file"]]].append(row)

    single = build_recognizer(Settings())
    burst = RecognizeBurst(single)
    per_frame, per_burst, vehicles = Counter(), Counter(), 0
    for rows in groups.values():
        if len(rows) < args.frames or len({r["expected_plate"] for r in rows}) != 1:
            continue
        vehicles += 1
        rows.sort(key=lambda r: r["file"])
        expected = rows[0]["expected_plate"]
        for start in range(0, len(rows) - args.frames + 1, args.frames):
            frames = [(ds.root / r["file"]).read_bytes() for r in rows[start:start + args.frames]]
            for frame in frames:
                r = single.execute(frame)
                per_frame[outcome(r.accepted, r.plate, r.plate_candidate, expected)] += 1
            v = burst.execute(frames).vote
            per_burst[outcome(v.accepted, v.plate, v.plate_candidate, expected)] += 1

    print(f"\n  {vehicles} xe có ≥ {args.frames} ảnh")
    report("từng ảnh lẻ", per_frame)
    report(f"bỏ phiếu {args.frames} ảnh", per_burst)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
