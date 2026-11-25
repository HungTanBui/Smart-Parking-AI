"""Đo thời gian nhận diện 1 ảnh (tìm xe + tìm biển + đọc chữ) trên CPU – mục tiêu Sprint 5: < 500 ms.

    python -m eval.benchmark                                  # cấu hình hiện tại (mặc định: ONNX + CRNN nếu có file)
    $env:VISION_RUNTIME="torch"; $env:VISION_OCR_ENGINE="easyocr"; python -m eval.benchmark    # bản cũ để so sánh

Mỗi ảnh trong eval/images chạy --repeat lần (bỏ lần đầu – nạp / khởi động), in p50 / p95 / max.
"""
from __future__ import annotations

import argparse
import statistics
import sys
import time

from app.core.config import SERVICE_ROOT, Settings
from app.main import build_recognizer, resolve_runtime

IMAGES = SERVICE_ROOT / "eval" / "images"


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--repeat", type=int, default=5)
    args = ap.parse_args(argv)

    settings = Settings()
    recognizer = build_recognizer(settings)
    images = [p.read_bytes() for p in sorted(IMAGES.iterdir()) if p.suffix.lower() in {".jpg", ".jpeg", ".png"}]
    recognizer.execute(images[0])
    times = []
    for data in images:
        for _ in range(args.repeat):
            started = time.perf_counter()
            recognizer.execute(data)
            times.append((time.perf_counter() - started) * 1000)
    times.sort()
    p95 = times[min(len(times) - 1, int(len(times) * 0.95))]
    print(f"YOLO {resolve_runtime(settings)} · OCR {settings.ocr_engine} · {len(images)} ảnh × {args.repeat}: "
          f"p50 {statistics.median(times):.0f} ms · p95 {p95:.0f} ms · max {times[-1]:.0f} ms")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
