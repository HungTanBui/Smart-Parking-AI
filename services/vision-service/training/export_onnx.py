"""Xuất model YOLO (.pt) sang ONNX để service chạy bằng ONNX Runtime (VISION_RUNTIME=auto/onnx).

    python -m training.export_onnx                         # models/yolov8n.pt + models/plate_yolov8n_vn.pt
    python -m training.export_onnx models/abc.pt

"dynamic": cùng một file chạy được nhiều cỡ ảnh (camera cổng 640, camera khu đỗ 1280) và đệm ảnh ít hơn (nhanh hơn).
"""
from __future__ import annotations

import sys
from pathlib import Path

from app.core.config import Settings


def main(argv: list[str] | None = None) -> int:
    from ultralytics import YOLO

    settings = Settings()
    weights = [Path(a) for a in (argv if argv is not None else sys.argv[1:])] or [settings.vehicle_model,
                                                                                  settings.plate_model]
    for w in weights:
        out = YOLO(str(w)).export(format="onnx", imgsz=640, dynamic=True, simplify=False, opset=17)
        print(f"{w} → {out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
