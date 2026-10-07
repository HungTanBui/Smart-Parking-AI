"""Gán nhãn trước bằng model hiện có để người chỉ phải SỬA thay vì vẽ từ đầu (nhanh hơn nhiều lần).

    python -m dataset.prelabel                 # mọi ảnh chưa có file nhãn
    python -m dataset.prelabel --source self_captured --ocr --conf 0.3

- Khung: models/license_plate_detector.pt (cùng model vision-service đang dùng, qua YoloPlateDetector).
- Chữ: ảnh có plate_hint và đúng 1 khung → dùng plate_hint; nếu không và có --ocr → EasyOCR + luật biển số làm gợi ý.
- Mọi kết quả ghi verified=0 – phải duyệt lại trong Label Studio (python -m dataset.labelstudio tasks).
Cần cài requirements.txt (ultralytics, easyocr, torch).
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

from app.domain.plate import parse_plate
from dataset.common import Dataset, read_image, write_yolo, xyxy_to_yolo

SQUARE_RATIO = 0.5   # cao/rộng > 0.5 → biển vuông (thường là 2 dòng)


def prelabel(ds: Dataset, plate_model: Path, device: str, conf: float, use_ocr: bool,
             source: str | None = None, overwrite: bool = False) -> dict:
    from app.infrastructure.detection.yolo import YoloPlateDetector   # nạp ultralytics chỉ khi thật sự chạy

    detector = YoloPlateDetector(str(plate_model), device)
    reader = None
    if use_ocr:
        from app.infrastructure.ocr.easyocr_reader import EasyOcrReader
        reader = EasyOcrReader(use_gpu=device == "cuda")

    plates = ds.load_plates()
    stats = {"images": 0, "boxes": 0, "no_plate": 0, "text_from_hint": 0, "text_from_ocr": 0}
    for row in ds.load_images():
        label = ds.label_path(row)
        if (source and row["source"] != source) or (label.is_file() and not overwrite):
            continue
        image = read_image(ds.image_path(row))
        if image is None:
            continue
        h, w = image.shape[:2]
        dets = sorted((d for d in detector.detect(image) if d.score >= conf), key=lambda d: d.box[0])
        write_yolo(label, [(0, *xyxy_to_yolo(d.box, w, h)) for d in dets])
        plates = [p for p in plates if p["image_id"] != row["image_id"]]
        for k, det in enumerate(dets):
            x1, y1, x2, y2 = (int(v) for v in det.box)
            square = (y2 - y1) / max(1, x2 - x1) > SQUARE_RATIO
            text, note = "", f"det={det.score:.2f}"
            if row.get("plate_hint") and len(dets) == 1:
                text, note = row["plate_hint"], note + " text=hint"
                stats["text_from_hint"] += 1
            elif reader is not None:
                reading = parse_plate(reader.read(image[max(0, y1):y2, max(0, x1):x2]), square_plate=square)
                if reading.success:
                    text, note = reading.formatted_plate, note + f" text=ocr:{reading.confidence_status.value}"
                    stats["text_from_ocr"] += 1
            plates.append({"image_id": row["image_id"], "box_index": k, "plate_text": text,
                           "layout": "2line" if square else "1line", "color": "", "readable": "",
                           "verified": "0", "notes": note})
        stats["images"] += 1
        stats["boxes"] += len(dets)
        stats["no_plate"] += not dets
    ds.save_plates(plates)
    return stats


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    from app.core.config import Settings

    settings = Settings()
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--source")
    ap.add_argument("--conf", type=float, default=0.25, help="ngưỡng điểm khung (thấp → ít sót, nhiều khung thừa)")
    ap.add_argument("--ocr", action="store_true", help="đọc thử chữ bằng EasyOCR làm gợi ý")
    ap.add_argument("--overwrite", action="store_true", help="ghi đè cả ảnh đã có nhãn")
    ap.add_argument("--model", type=Path, default=settings.plate_model)
    ap.add_argument("--device", default="cpu")
    ap.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    s = prelabel(Dataset(args.root), args.model, args.device, args.conf, args.ocr, args.source, args.overwrite)
    print(f"{s['images']} ảnh · {s['boxes']} khung · {s['no_plate']} ảnh không thấy biển · chữ từ gợi ý "
          f"{s['text_from_hint']}, từ OCR {s['text_from_ocr']} → duyệt lại: python -m dataset.labelstudio tasks")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
