"""Composition root: nơi DUY NHẤT nạp model thật và ghép các layer.

    python -m app.main                 # chạy từ services/vision-service
"""
from __future__ import annotations

import logging
import threading
from dataclasses import dataclass

from app.application.analyze_spots import AnalyzeSpots
from app.application.recognize_plate import RecognizePlate
from app.core.config import Settings

log = logging.getLogger("vision")


def resolve_device(requested: str) -> str:
    import torch
    if requested == "auto":
        return "cuda" if torch.cuda.is_available() else "cpu"
    return requested


@dataclass
class Components:
    vehicles: object
    spot_vehicles: object          # cùng model xe, cấu hình cho camera khu đỗ
    plates: object | None
    reader: object
    images: object
    lock: threading.Lock
    body_types: object | None = None   # Sedan / SUV / ... – tuỳ chọn, thiếu file model thì bỏ qua


def build_components(settings: Settings) -> Components:
    from app.infrastructure.detection.yolo import YoloPlateDetector, YoloVehicleDetector
    from app.infrastructure.imaging.opencv_images import OpenCvImages

    device = resolve_device(settings.device)
    log.info("Nạp model trên %s: xe=%s, biển số=%s", device, settings.vehicle_model, settings.plate_model)
    plates = None
    if settings.plate_model.is_file():
        plates = YoloPlateDetector(str(settings.plate_model), device)
    else:
        log.warning("Không thấy %s → chỉ đoán vùng biển số theo hình học (độ tin cậy bị hạ).", settings.plate_model)
    vehicles = YoloVehicleDetector(str(settings.vehicle_model), device)
    spot_vehicles = YoloVehicleDetector(str(settings.vehicle_model), device, settings.spot_imgsz, settings.spot_conf,
                                        shared=vehicles)
    return Components(vehicles, spot_vehicles, plates, build_reader(settings, device), OpenCvImages(), threading.Lock(),
                      build_body_types(settings))


def build_body_types(settings: Settings):
    if not settings.body_type_model.is_file():
        log.warning("Không thấy %s → không phân loại kiểu thân xe (bodyType = null).", settings.body_type_model)
        return None
    from app.infrastructure.classification.onnx_body_type import OnnxBodyTypeClassifier
    log.info("Kiểu thân xe: %s", settings.body_type_model)
    return OnnxBodyTypeClassifier(str(settings.body_type_model))


def build_recognizer(settings: Settings, parts: Components | None = None) -> RecognizePlate:
    p = parts or build_components(settings)
    return RecognizePlate(p.vehicles, p.plates, p.reader, p.images, p.lock, p.body_types)


def build_spot_analyzer(settings: Settings, parts: Components | None = None) -> AnalyzeSpots:
    p = parts or build_components(settings)
    return AnalyzeSpots(p.spot_vehicles, p.plates, p.reader, p.images, p.lock, p.body_types)


def build_reader(settings: Settings, device: str):
    engine = settings.ocr_engine
    if engine == "auto":
        engine = "crnn" if settings.ocr_model.is_file() else "easyocr"
    if engine == "crnn":
        from app.infrastructure.ocr.crnn_reader import CrnnReader
        log.info("Bộ đọc chữ: CRNN %s", settings.ocr_model)
        return CrnnReader(str(settings.ocr_model))
    from app.infrastructure.ocr.easyocr_reader import EasyOcrReader
    log.info("Bộ đọc chữ: EasyOCR")
    return EasyOcrReader(use_gpu=device == "cuda")


def main() -> None:
    import uvicorn
    from app.api.server import create_app

    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    settings = Settings()
    parts = build_components(settings)     # một bộ model dùng chung cho cả 2 use case
    app = create_app(build_recognizer(settings, parts), settings, build_spot_analyzer(settings, parts))
    uvicorn.run(app, host=settings.host, port=settings.port)


if __name__ == "__main__":
    main()
