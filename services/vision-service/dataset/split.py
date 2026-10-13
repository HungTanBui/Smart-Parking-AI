"""Chia train / val / test THEO XE: mọi ảnh của cùng một biển số (và cả cụm ảnh gần trùng) nằm chung một tập,
để model không được "học thuộc" chiếc xe sẽ gặp lại lúc test.

    python -m dataset.split --test-sources self_captured,eval_khoi       # nguồn ảnh camera thật → test
    python -m dataset.split --val 0.15 --test 0.15 --seed 42             # không chỉ định → cắt ngẫu nhiên theo xe
    python -m dataset.split --test-sources ... --keep-existing           # nhập thêm ảnh: chỉ chia ảnh mới, tập cũ giữ nguyên

Ghi: images.csv (cột group, split), splits/{train,val,test}.txt, splits/data.yaml (dùng thẳng cho `yolo train`).
SRS 6.2.2: test set ≥ 200 ảnh, đủ biển 1 dòng / 2 dòng, ngày / đêm, KHÔNG dùng để train.
"""
from __future__ import annotations

import argparse
import random
import sys
from collections import Counter
from pathlib import Path

from dataset.common import CLASS_NAMES, SPLITS, Dataset, plates_by_image
from dataset.plate_label import UNREADABLE, canonical_plate

MIN_TEST_IMAGES = 200


def assign_groups(images: list[dict], plates: dict[str, list[dict]]) -> dict[str, str]:
    """Ảnh → khoá nhóm. Nhóm theo biển số (đã duyệt, hoặc plate_hint), nối thêm theo cụm dup_of."""
    parent = {r["image_id"]: r["image_id"] for r in images}

    def find(x: str) -> str:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    first_with_plate: dict[str, str] = {}
    for row in images:
        iid = row["image_id"]
        texts = {canonical_plate(p["plate_text"]) for p in plates.get(iid, []) if p.get("plate_text")}
        if row.get("plate_hint"):
            texts.add(canonical_plate(row["plate_hint"]))
        for text in texts - {None, UNREADABLE}:
            if text in first_with_plate:
                parent[find(iid)] = find(first_with_plate[text])
            else:
                first_with_plate[text] = iid
        if row.get("dup_of") in parent:
            parent[find(iid)] = find(row["dup_of"])
    return {iid: find(iid) for iid in parent}


def split(ds: Dataset, val: float = 0.15, test: float = 0.15, seed: int = 42,
          test_sources: set[str] | None = None, keep_existing: bool = False) -> dict[str, list[str]]:
    """keep_existing: ảnh đã có tập thì KHÔNG đổi tập, ảnh mới của xe đã chia vào cùng tập với xe đó, chỉ chia các xe
    chưa có tập – để val / test đã dùng chấm điểm các model trước không bị xáo lại khi nhập thêm một đợt ảnh."""
    images = ds.load_images()
    groups = assign_groups(images, plates_by_image(ds.load_plates()))
    members: dict[str, list[dict]] = {}
    kept: dict[str, str] = {}
    for row in images:
        row["group"] = groups[row["image_id"]]
        members.setdefault(row["group"], []).append(row)
    if keep_existing:
        for g, rows in members.items():
            used = Counter(r["split"] for r in rows if r.get("split") in SPLITS)
            if used:   # nhóm nằm ở nhiều tập (sửa nhãn làm 2 xe thành 1): ảnh mới theo test > val > train
                kept[g] = next(s for s in reversed(SPLITS) if used[s])

    forced_test = {g for g, rows in members.items() if test_sources and any(r["source"] in test_sources for r in rows)}
    chosen = {s: set() for s in SPLITS}
    for g, s in kept.items():
        chosen[s].add(g)
    forced_test -= set(kept)
    chosen["test"] |= forced_test
    test_share = 0.0 if test_sources else test
    open_splits = ("train", "val") if test_sources else SPLITS
    # Chia riêng từng nguồn ảnh (theo nguồn chiếm đa số trong nhóm) → val có đủ cả ảnh camera cổng lẫn ảnh cận cảnh,
    # không để nguồn có nhóm to (1 xe hàng chục frame) dồn hết vào train.
    by_source: dict[str, list[str]] = {}
    for g in sorted(set(members) - forced_test - set(kept)):
        by_source.setdefault(Counter(r["source"] for r in members[g]).most_common(1)[0][0], []).append(g)
    rng = random.Random(seed)
    for source in sorted(by_source):
        total = sum(len(members[g]) for g in by_source[source])
        target = {"train": total * (1 - val - test_share), "val": total * val, "test": total * test_share}
        counts = dict.fromkeys(SPLITS, 0)
        # Nhóm lớn xếp trước vào tập đang thiếu nhiều nhất → tỉ lệ sát mục tiêu.
        for g in sorted(by_source[source], key=lambda g: (-len(members[g]), rng.random())):
            s = max(open_splits, key=lambda s: target[s] - counts[s])
            chosen[s].add(g)
            counts[s] += len(members[g])

    out = {s: [] for s in SPLITS}
    for s in SPLITS:
        for g in chosen[s]:
            for row in members[g]:
                if not (keep_existing and row.get("split") in SPLITS):
                    row["split"] = s
                out[row["split"]].append(row["file"])
    ds.save_images(images)

    folder = ds.root / "splits"
    folder.mkdir(parents=True, exist_ok=True)
    # Đường dẫn tuyệt đối: Ultralytics chỉ hiểu đường dẫn tương đối dạng "./" trong file danh sách. Thư mục này không
    # lên git nên đường dẫn theo máy là chấp nhận được – máy khác chạy lại split.py.
    for s in SPLITS:
        (folder / f"{s}.txt").write_text("".join(f"{(ds.root / f).resolve().as_posix()}\n" for f in sorted(out[s])),
                                         encoding="utf-8")
    names = "".join(f"  {i}: {n}\n" for i, n in enumerate(CLASS_NAMES))
    (folder / "data.yaml").write_text(
        f"# Sinh bởi dataset/split.py\npath: {folder.resolve().as_posix()}\n"
        f"train: train.txt\nval: val.txt\ntest: test.txt\nnames:\n{names}", encoding="utf-8")
    return out


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--val", type=float, default=0.15)
    ap.add_argument("--test", type=float, default=0.15, help="bỏ qua khi có --test-sources")
    ap.add_argument("--test-sources", default="", help="các source đưa trọn vào test, phân tách bằng dấu phẩy")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--keep-existing", action="store_true", help="giữ tập của các xe đã chia, chỉ chia ảnh mới nhập")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    sources = {s for s in args.test_sources.split(",") if s.strip()} or None
    out = split(Dataset(args.root), args.val, args.test, args.seed, sources, args.keep_existing)
    print(" · ".join(f"{s}: {len(out[s])} ảnh" for s in SPLITS) + f" → {Dataset(args.root).root / 'splits'}")
    if len(out["test"]) < MIN_TEST_IMAGES:
        print(f"  ! test set mới có {len(out['test'])} ảnh – SRS 6.2.2 cần ≥ {MIN_TEST_IMAGES}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
