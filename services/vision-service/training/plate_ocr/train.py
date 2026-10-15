"""Train model đọc ký tự biển số (CRNN + CTC) trên dataset/, chọn theo val, chấm trên test, xuất ONNX cho service.

    python -m training.plate_ocr.train                       # CPU ~25 phút; có GPU tự dùng
    python -m training.plate_ocr.train --epochs 5 --out D:/tmp/ocr.onnx    # chạy thử
    python -m training.plate_ocr.train --resume                 # chạy tiếp sau khi bị ngắt (lưu sau mỗi epoch)
    python -m training.plate_ocr.train --synth 0                # chỉ dùng ảnh thật (không trộn biển tổng hợp)
    python -m training.plate_ocr.train --exclude-sources vnlp_moto,vnlp_moto_test   # chỉ biển ô tô

Kết quả: models/plate_ocr_crnn.onnx + in độ chính xác (đọc đúng CẢ biển) theo tập / kiểu biển, và độ chính xác khi
chỉ nhận các biển có độ tin cậy ≥ ngưỡng (dùng chọn ngưỡng tự động chấp nhận).
"""
from __future__ import annotations

import argparse
import math
import sys
import time
from pathlib import Path

import numpy as np
import torch
from torch import nn

from app.core.config import SERVICE_ROOT
from app.infrastructure.ocr.plate_lines import INPUT_HEIGHT, INPUT_WIDTH, ctc_decode, encode
from dataset.common import Dataset
from training.plate_ocr.data import build_cache, eval_input, train_input
from training.plate_ocr.model import Crnn, CrnnForExport
from training.plate_ocr.synth import synth_crop

THRESHOLDS = (0.5, 0.75, 0.9, 0.95)


def batches(n: int, size: int, rng: np.random.Generator | None):
    order = rng.permutation(n) if rng is not None else np.arange(n)
    for i in range(0, n, size):
        yield order[i:i + size]


def predict(model: nn.Module, inputs: np.ndarray, device: str) -> list[tuple[str, float]]:
    model.eval()
    out = []
    with torch.no_grad():
        for idx in batches(len(inputs), 256, None):
            probs = model(torch.from_numpy(inputs[idx]).to(device)).softmax(-1).cpu().numpy()
            for p in probs:
                chars = ctc_decode(p)
                out.append(("".join(c for c, _, _ in chars), math.prod(q for _, q, _ in chars) if chars else 0.0))
    return out


def report(name: str, items, preds) -> float:
    right = [p[0] == c.text for c, p in zip(items, preds)]
    acc = sum(right) / max(1, len(right))
    parts = [f"{name}: đọc đúng {sum(right)}/{len(right)} ({acc:.1%})"]
    for layout in ("1line", "2line"):
        sel = [r for c, r in zip(items, right) if c.layout == layout]
        if sel:
            parts.append(f"{layout} {sum(sel)}/{len(sel)}")
    for t in THRESHOLDS:
        kept = [r for p, r in zip(preds, right) if p[1] >= t]
        if kept:
            parts.append(f"tin≥{t}: nhận {len(kept)}, sai {len(kept) - sum(kept)}")
    print(" · ".join(parts))
    return acc


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--epochs", type=int, default=80)
    ap.add_argument("--batch", type=int, default=64)
    ap.add_argument("--lr", type=float, default=2e-3)
    ap.add_argument("--repeat", type=int, default=1, help="số lượt làm nhiễu mỗi ảnh train trong 1 epoch")
    ap.add_argument("--synth", type=float, default=1.0,
                    help="số biển tổng hợp mỗi epoch, tính theo tỉ lệ so với số ảnh train thật (0 = tắt)")
    ap.add_argument("--exclude-sources", default="", help="các source không dùng (cả train / val / test), cách nhau dấu phẩy")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--root", type=Path, default=Dataset().root)
    ap.add_argument("--out", type=Path, default=SERVICE_ROOT / "models" / "plate_ocr_crnn.onnx")
    ap.add_argument("--resume", action="store_true", help="chạy tiếp từ checkpoint data/dataset/ocr_checkpoint.pt")
    args = ap.parse_args(argv)

    torch.manual_seed(args.seed)
    rng = np.random.default_rng(args.seed)
    device = "cuda" if torch.cuda.is_available() else "cpu"
    ds = Dataset(args.root)
    excluded = {s for s in args.exclude_sources.split(",") if s.strip()}
    crops = [c for c in build_cache(ds, ds.root / "ocr_cache.pkl") if c.source not in excluded]
    split = {s: [c for c in crops if c.split == s] for s in ("train", "val", "test")}
    print(" · ".join(f"{s} {len(v)}" for s, v in split.items()), f"· thiết bị {device}")
    val_x = np.stack([eval_input(c) for c in split["val"]])
    test_x = np.stack([eval_input(c) for c in split["test"]])

    model = Crnn().to(device)
    # None = chỗ cho một biển tổng hợp, vẽ mới mỗi lần lấy ra (không lặp lại giữa các epoch).
    train_set = split["train"] * args.repeat + [None] * int(len(split["train"]) * args.repeat * args.synth)
    steps = args.epochs * math.ceil(len(train_set) / args.batch)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    schedule = torch.optim.lr_scheduler.OneCycleLR(optimizer, max_lr=args.lr, total_steps=steps, pct_start=0.15)
    ctc = nn.CTCLoss(blank=0, zero_infinity=True)
    best_acc, best_state, first = -1.0, None, 1
    checkpoint = ds.root / "ocr_checkpoint.pt"
    if args.resume and checkpoint.is_file():
        saved = torch.load(checkpoint, weights_only=False)
        model.load_state_dict(saved["model"])
        optimizer.load_state_dict(saved["optimizer"])
        schedule.load_state_dict(saved["schedule"])
        rng.bit_generator.state = saved["rng"]
        best_acc, best_state, first = saved["best_acc"], saved["best_state"], saved["epoch"] + 1
        print(f"chạy tiếp từ epoch {first} (val tốt nhất {best_acc:.1%})")

    for epoch in range(first, args.epochs + 1):
        model.train()
        started, total = time.perf_counter(), 0.0
        for idx in batches(len(train_set), args.batch, rng):
            items = [train_set[i] or synth_crop(rng) for i in idx]
            x = torch.from_numpy(np.stack([train_input(c, rng) for c in items])).to(device)
            targets = [encode(c.text) for c in items]
            log_probs = model(x).log_softmax(-1).permute(1, 0, 2)          # (T, B, lớp)
            loss = ctc(log_probs, torch.tensor([k for t in targets for k in t]),
                       torch.full((len(items),), log_probs.shape[0], dtype=torch.long),
                       torch.tensor([len(t) for t in targets]))
            optimizer.zero_grad()
            loss.backward()
            nn.utils.clip_grad_norm_(model.parameters(), 5.0)
            optimizer.step()
            schedule.step()
            total += loss.item() * len(items)
        preds = predict(model, val_x, device)
        acc = sum(p[0] == c.text for c, p in zip(split["val"], preds)) / len(split["val"])
        mark = ""
        if acc > best_acc:
            best_acc, mark = acc, " ← tốt nhất"
            best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
        print(f"epoch {epoch:>3} · loss {total / len(train_set):.3f} · val {acc:.1%} · "
              f"{time.perf_counter() - started:.0f}s{mark}", flush=True)
        torch.save({"epoch": epoch, "model": model.state_dict(), "optimizer": optimizer.state_dict(),
                    "schedule": schedule.state_dict(), "rng": rng.bit_generator.state, "best_acc": best_acc,
                    "best_state": best_state}, checkpoint)

    model.load_state_dict(best_state)
    report("val ", split["val"], predict(model, val_x, device))
    report("test", split["test"], predict(model, test_x, device))

    model.cpu().eval()
    args.out.parent.mkdir(parents=True, exist_ok=True)
    torch.onnx.export(CrnnForExport(model), torch.zeros(1, 1, INPUT_HEIGHT, INPUT_WIDTH), str(args.out),
                      input_names=["image"], output_names=["probs"], opset_version=17, dynamo=False,
                      dynamic_axes={"image": {0: "batch"}, "probs": {0: "batch"}})
    print(f"→ {args.out} ({args.out.stat().st_size / 1e6:.1f} MB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
