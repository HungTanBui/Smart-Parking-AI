"""Tìm ảnh gần giống nhau (các frame liên tiếp của cùng một xe, ảnh tải trùng từ 2 nguồn...).

    python -m dataset.dedupe                 # chỉ báo cáo → reports/duplicates.csv
    python -m dataset.dedupe --apply         # ghi dup_of vào images.csv (split.py gom cả cụm vào cùng một tập)

Ảnh gần trùng mà nằm ở cả train lẫn test sẽ làm điểm test cao giả → luôn chạy trước split.py.
Dùng dHash 64 bit: 2 ảnh lệch ≤ --threshold bit coi là gần trùng.
"""
from __future__ import annotations

import argparse
import csv
import sys
from pathlib import Path

import cv2

from dataset.common import Dataset, read_image


def dhash(image) -> int:
    small = cv2.resize(cv2.cvtColor(image, cv2.COLOR_BGR2GRAY), (9, 8), interpolation=cv2.INTER_AREA)
    bits = (small[:, 1:] > small[:, :-1]).flatten()
    return int("".join("1" if b else "0" for b in bits), 2)


def clusters(hashes: dict[str, int], threshold: int) -> list[list[str]]:
    ids = sorted(hashes)
    parent = {i: i for i in ids}

    def find(x: str) -> str:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for a_idx, a in enumerate(ids):
        for b in ids[a_idx + 1:]:
            if bin(hashes[a] ^ hashes[b]).count("1") <= threshold:
                parent[find(b)] = find(a)
    groups: dict[str, list[str]] = {}
    for i in ids:
        groups.setdefault(find(i), []).append(i)
    return [g for g in groups.values() if len(g) > 1]


def dedupe(ds: Dataset, threshold: int = 6, apply: bool = False) -> list[list[str]]:
    rows = ds.load_images()
    hashes = {}
    for row in rows:
        image = read_image(ds.image_path(row))
        if image is not None:
            hashes[row["image_id"]] = dhash(image)
    found = clusters(hashes, threshold)

    ds.reports.mkdir(parents=True, exist_ok=True)
    with (ds.reports / "duplicates.csv").open("w", encoding="utf-8", newline="") as f:
        w = csv.writer(f)
        w.writerow(["cluster", "image_id", "representative"])
        for n, group in enumerate(found, 1):
            w.writerows([n, i, group[0]] for i in group)
    if apply:
        rep = {i: g[0] for g in found for i in g[1:]}
        for row in rows:
            row["dup_of"] = rep.get(row["image_id"], "")
        ds.save_images(rows)
    return found


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--threshold", type=int, default=6)
    ap.add_argument("--apply", action="store_true")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    found = dedupe(Dataset(args.root), args.threshold, args.apply)
    print(f"{len(found)} cụm ảnh gần trùng, {sum(len(g) for g in found)} ảnh"
          + (" · đã ghi dup_of" if args.apply else " · thêm --apply để ghi dup_of"))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
