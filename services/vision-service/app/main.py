"""Composition root: nơi DUY NHẤT nạp model thật và ghép các layer.

    python -m app.main                 # chạy từ services/vision-service
"""
from __future__ import annotations

import logging
import threading
from dataclasses import dataclass, field

from app.application.analyze_spots import AnalyzeSpots
from app.application.face_scan import CheckFace, EnrollFace, FaceScan, VerifyFace
from app.application.read_registration import ReadRegistration
from app.application.recognize_plate import RecognizePlate
from app.core.config import DOC_OCR_MODEL_FILES, Settings

log = logging.getLogger("vision")


def resolve_device(requested: str) -> str:
    if requested != "auto":
        return requested
    try:
        import torch
    except ImportError:          # bản cài chỉ có ONNX Runtime
        return "cpu"
    return "cuda" if torch.cuda.is_available() else "cpu"


def resolve_runtime(settings: Settings) -> str:
    if settings.runtime != "auto":
        return settings.runtime
    wanted = [settings.vehicle_model] + ([settings.plate_model] if settings.plate_model.is_file() else [])
    return "onnx" if all(m.with_suffix(".onnx").is_file() for m in wanted) else "torch"


@dataclass
class Components:
    vehicles: object
    spot_vehicles: object          # cùng model xe, cấu hình cho camera khu đỗ
    plates: object | None
    reader: object
    images: object
    lock: threading.Lock
    body_types: object | None = None   # Sedan / SUV / ... – tuỳ chọn, thiếu file model thì bỏ qua
    spot_lock: threading.Lock = field(default_factory=threading.Lock)


def build_components(settings: Settings) -> Components:
    from app.infrastructure.imaging.opencv_images import OpenCvImages

    runtime = resolve_runtime(settings)
    ocr_engine = resolve_ocr_engine(settings)
    # Chỉ nạp PyTorch khi thật sự dùng (YOLO .pt hoặc EasyOCR): có torch trong cùng tiến trình, ONNX Runtime chậm ~3 lần
    # (hai bộ thread pool OpenMP tranh CPU).
    device = resolve_device(settings.device) if runtime == "torch" or ocr_engine == "easyocr" else "cpu"
    if runtime == "onnx":
        from app.infrastructure.detection.onnx_yolo import OnnxPlateDetector as PlateDetector
        from app.infrastructure.detection.onnx_yolo import OnnxVehicleDetector as VehicleDetector
        vehicle_model = settings.vehicle_model.with_suffix(".onnx")
        plate_model = settings.plate_model.with_suffix(".onnx")
        load = {}
    else:
        from app.infrastructure.detection.yolo import YoloPlateDetector as PlateDetector
        from app.infrastructure.detection.yolo import YoloVehicleDetector as VehicleDetector
        vehicle_model, plate_model = settings.vehicle_model, settings.plate_model
        load = {"device": device}
    log.info("Nạp model (%s, %s): xe=%s, biển số=%s", runtime, device, vehicle_model, plate_model)
    plates = None
    if plate_model.is_file():
        plates = PlateDetector(str(plate_model), **load)
    else:
        log.warning("Không thấy %s → chỉ đoán vùng biển số theo hình học (độ tin cậy bị hạ).", plate_model)
    vehicles = VehicleDetector(str(vehicle_model), **load)
    gate_lock = threading.Lock()
    if runtime == "onnx" and ocr_engine != "easyocr":
        # Instance + lock riêng cho camera khu đỗ (1280px) để không chặn luồng nhận diện biển ở cổng.
        spot_vehicles = VehicleDetector(str(vehicle_model), imgsz=settings.spot_imgsz, conf=settings.spot_conf, **load)
        spot_lock = threading.Lock()
    else:
        spot_vehicles = VehicleDetector(str(vehicle_model), imgsz=settings.spot_imgsz, conf=settings.spot_conf,
                                        shared=vehicles, **load)
        spot_lock = gate_lock
    return Components(vehicles, spot_vehicles, plates, build_reader(settings, device), OpenCvImages(), gate_lock,
                      build_body_types(settings), spot_lock)


def build_body_types(settings: Settings):
    if not settings.body_type_model.is_file():
        log.warning("Không thấy %s → không phân loại kiểu thân xe (bodyType = null).", settings.body_type_model)
        return None
    from app.infrastructure.classification.onnx_body_type import OnnxBodyTypeClassifier
    log.info("Kiểu thân xe: %s", settings.body_type_model)
    return OnnxBodyTypeClassifier(str(settings.body_type_model))


def build_recognizer(settings: Settings, parts: Components | None = None) -> RecognizePlate:
    p = parts or build_components(settings)
    return RecognizePlate(p.vehicles, p.plates, p.reader, p.images, p.lock, settings.auto_accept_confidence,
                          p.body_types)


def build_spot_analyzer(settings: Settings, parts: Components | None = None) -> AnalyzeSpots:
    p = parts or build_components(settings)
    return AnalyzeSpots(p.spot_vehicles, p.plates, p.reader, p.images, p.spot_lock, p.body_types)


def build_face_scan(settings: Settings) -> FaceScan | None:
    missing = [m for m in (settings.face_detector_model, settings.face_recognizer_model) if not m.is_file()]
    if missing:
        log.warning("Không thấy %s → không mở API quét mặt (/api/v1/faces).", ", ".join(map(str, missing)))
        return None
    from app.infrastructure.face.opencv_face import SFaceEmbedder, YuNetFaceDetector
    from app.infrastructure.imaging.opencv_images import OpenCvImages

    log.info("Quét mặt: %s + %s", settings.face_detector_model.name, settings.face_recognizer_model.name)
    detector = YuNetFaceDetector(str(settings.face_detector_model))
    embedder = SFaceEmbedder(str(settings.face_recognizer_model))
    images, lock = OpenCvImages(), threading.Lock()     # khoá riêng: quét mặt không phải chờ đọc biển số
    return FaceScan(EnrollFace(detector, embedder, images, lock, settings.face_match_threshold,
                               settings.face_min_yaw_spread),
                    VerifyFace(detector, embedder, images, lock, settings.face_match_threshold,
                               settings.face_min_yaw_spread),
                    CheckFace(detector, images, lock))


def build_registration_reader(settings: Settings) -> ReadRegistration | None:
    """Đọc cà vẹt: rapidocr (ONNX, model có sẵn trong gói) | easyocr (cần PyTorch + file model trong thư mục) | none.
    auto = rapidocr nếu đã cài, không thì easyocr. Không bao giờ tự tải model; thiếu thì không mở API."""
    engine = settings.doc_ocr_engine.lower()
    if engine == "none":
        log.info("VISION_DOC_OCR_ENGINE=none → không mở API đọc cà vẹt (/api/v1/registrations).")
        return None
    if engine not in ("auto", "rapidocr", "easyocr"):
        log.warning("VISION_DOC_OCR_ENGINE=%s không hợp lệ (auto | rapidocr | easyocr | none) → không mở API đọc cà vẹt.",
                    engine)
        return None
    from app.infrastructure.imaging.opencv_images import OpenCvImages

    if engine in ("auto", "rapidocr"):
        try:
            from app.infrastructure.ocr.document_rapidocr import RapidOcrDocumentReader
            reader = RapidOcrDocumentReader()
        except ImportError:
            if engine == "rapidocr":
                log.warning("Chưa cài rapidocr (requirements.txt) → không mở API đọc cà vẹt.")
                return None
        else:
            log.info("Đọc cà vẹt: RapidOCR (PP-OCR, ONNX Runtime)")
            return ReadRegistration(reader, OpenCvImages())

    missing = [f for f in DOC_OCR_MODEL_FILES if not (settings.doc_ocr_model_dir / f).is_file()]
    if missing:
        log.warning("Thiếu %s trong %s → không mở API đọc cà vẹt (/api/v1/registrations).", ", ".join(missing),
                    settings.doc_ocr_model_dir)
        return None
    try:
        from app.infrastructure.ocr.document_easyocr import EasyOcrDocumentReader
    except ImportError:
        log.warning("Chưa cài EasyOCR (requirements-ml.txt) → không mở API đọc cà vẹt.")
        return None
    log.info("Đọc cà vẹt: EasyOCR, model trong %s", settings.doc_ocr_model_dir)
    reader = EasyOcrDocumentReader(settings.doc_ocr_model_dir, use_gpu=resolve_device(settings.device) == "cuda")
    return ReadRegistration(reader, OpenCvImages())


def resolve_ocr_engine(settings: Settings) -> str:
    if settings.ocr_engine != "auto":
        return settings.ocr_engine
    return "crnn" if settings.ocr_model.is_file() else "easyocr"


def build_reader(settings: Settings, device: str):
    if resolve_ocr_engine(settings) == "crnn":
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
    app = create_app(build_recognizer(settings, parts), settings, build_spot_analyzer(settings, parts),
                     build_face_scan(settings), build_registration_reader(settings))
    uvicorn.run(app, host=settings.host, port=settings.port)


if __name__ == "__main__":
    main()
