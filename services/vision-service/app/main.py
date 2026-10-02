"""Composition root: nơi DUY NHẤT nạp model thật và ghép các layer.

    python -m app.main                 # chạy từ services/vision-service
"""
from __future__ import annotations

import logging

from app.application.recognize_plate import RecognizePlate
from app.core.config import Settings

log = logging.getLogger("vision")


def resolve_device(requested: str) -> str:
    import torch
    if requested == "auto":
        return "cuda" if torch.cuda.is_available() else "cpu"
    return requested


def build_recognizer(settings: Settings) -> RecognizePlate:
    from app.infrastructure.detection.yolo import YoloPlateDetector, YoloVehicleDetector
    from app.infrastructure.imaging.opencv_images import OpenCvImages
    from app.infrastructure.ocr.easyocr_reader import EasyOcrReader

    device = resolve_device(settings.device)
    log.info("Nạp model trên %s: xe=%s, biển số=%s", device, settings.vehicle_model, settings.plate_model)
    plates = None
    if settings.plate_model.is_file():
        plates = YoloPlateDetector(str(settings.plate_model), device)
    else:
        log.warning("Không thấy %s → chỉ đoán vùng biển số theo hình học (độ tin cậy bị hạ).", settings.plate_model)
    return RecognizePlate(vehicles=YoloVehicleDetector(str(settings.vehicle_model), device), plates=plates,
                          reader=EasyOcrReader(use_gpu=device == "cuda"), images=OpenCvImages())


def main() -> None:
    import uvicorn
    from app.api.server import create_app

    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    settings = Settings()
    app = create_app(build_recognizer(settings), settings)
    uvicorn.run(app, host=settings.host, port=settings.port)


if __name__ == "__main__":
    main()
