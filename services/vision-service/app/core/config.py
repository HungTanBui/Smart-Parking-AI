"""Cấu hình đọc từ biến môi trường (12-factor). Không để secret trong code."""
from __future__ import annotations

import os
from dataclasses import dataclass, field
from pathlib import Path

SERVICE_ROOT = Path(__file__).resolve().parents[2]
# File model EasyOCR tiếng Anh phải có trong doc_ocr_model_dir (phát hiện chữ + nhận dạng).
DOC_OCR_MODEL_FILES = ("craft_mdl.pth", "english_g2.pth")


def _env(name: str, default: str = "") -> str:
    return os.environ.get(name, default).strip()


@dataclass(frozen=True)
class Settings:
    api_key: str = field(default_factory=lambda: _env("VISION_API_KEY"))
    device: str = field(default_factory=lambda: _env("VISION_DEVICE", "auto"))            # auto | cpu | cuda
    vehicle_model: Path = field(default_factory=lambda: Path(_env("VISION_VEHICLE_MODEL", str(SERVICE_ROOT / "models" / "yolov8n.pt"))))
    # plate_yolov8n_vn.pt: YOLOv8n train lại trên dataset biển VN (dataset/README.md); bản cũ license_plate_detector.pt vẫn giữ.
    plate_model: Path = field(default_factory=lambda: Path(_env("VISION_PLATE_MODEL", str(SERVICE_ROOT / "models" / "plate_yolov8n_vn.pt"))))
    # YOLO: onnx = ONNX Runtime (nhanh trên CPU, không cần PyTorch – dùng file .onnx cùng tên với model .pt);
    # torch = Ultralytics; auto = onnx nếu có đủ file .onnx.
    runtime: str = field(default_factory=lambda: _env("VISION_RUNTIME", "auto"))
    # Bộ đọc chữ: crnn = model train riêng cho biển VN (ONNX, training/plate_ocr); easyocr = bản cũ;
    # auto = crnn nếu có file model, không thì easyocr.
    ocr_engine: str = field(default_factory=lambda: _env("VISION_OCR_ENGINE", "auto"))
    ocr_model: Path = field(default_factory=lambda: Path(
        _env("VISION_OCR_MODEL", str(SERVICE_ROOT / "models" / "plate_ocr_crnn.onnx"))))
    # Camera khu đỗ (phát hiện ô có xe): xe nhỏ, nhìn từ trên cao – xem eval/spots_pklot.py.
    spot_imgsz: int = field(default_factory=lambda: int(_env("VISION_SPOT_IMGSZ", "1280")))
    spot_conf: float = field(default_factory=lambda: float(_env("VISION_SPOT_CONF", "0.10")))
    # Ngưỡng tự động chấp nhận biển số (SRS 6.2: > 90 %) – thấp hơn thì trả LOW_CONFIDENCE để nhân viên xác nhận.
    auto_accept_confidence: float = field(default_factory=lambda: float(_env("VISION_AUTO_ACCEPT_CONFIDENCE", "0.90")))
    # Kiểu thân ô tô (Sedan / SUV / ...): MobileNetV3 ONNX train trên Stanford Cars (training/body_type); thiếu file → bỏ qua.
    body_type_model: Path = field(default_factory=lambda: Path(
        _env("VISION_BODY_TYPE_MODEL", str(SERVICE_ROOT / "models" / "vehicle_body_type.onnx"))))
    # Quét mặt chấm công (OpenCV Zoo): YuNet tìm mặt, SFace so khớp; thiếu file → không mở API /faces.
    face_detector_model: Path = field(default_factory=lambda: Path(
        _env("VISION_FACE_DETECTOR_MODEL", str(SERVICE_ROOT / "models" / "face_detection_yunet_2023mar.onnx"))))
    face_recognizer_model: Path = field(default_factory=lambda: Path(
        _env("VISION_FACE_RECOGNIZER_MODEL", str(SERVICE_ROOT / "models" / "face_recognition_sface_2021dec.onnx"))))
    # Cosine ≥ ngưỡng → cùng người. 0,363 là ngưỡng OpenCV công bố cho SFace; tăng lên thì chặt hơn (ít nhận nhầm, hay
    # bắt chụp lại hơn).
    face_match_threshold: float = field(default_factory=lambda: float(_env("VISION_FACE_MATCH_THRESHOLD", "0.363")))
    # Kiểm tra người thật: đầu phải quay ít nhất chừng này (tỉ lệ lệch mũi / khoảng cách hai mắt) giữa các khung hình.
    face_min_yaw_spread: float = field(default_factory=lambda: float(_env("VISION_FACE_MIN_YAW_SPREAD", "0.15")))
    # Đọc giấy đăng ký xe (cà vẹt): auto | rapidocr | easyocr | none. auto = rapidocr nếu đã cài (ONNX, model có sẵn
    # trong gói), không thì easyocr khi có file model trong doc_ocr_model_dir. Không tự tải model.
    doc_ocr_engine: str = field(default_factory=lambda: _env("VISION_DOC_OCR_ENGINE", "auto"))
    doc_ocr_model_dir: Path = field(default_factory=lambda: Path(
        _env("VISION_DOC_OCR_MODEL_DIR", str(SERVICE_ROOT / "models" / "easyocr"))))
    max_upload_mb: float = field(default_factory=lambda: float(_env("VISION_MAX_UPLOAD_MB", "8")))
    cors_origins: tuple[str, ...] = field(default_factory=lambda: tuple(
        o.strip() for o in _env("VISION_CORS_ORIGINS", "http://localhost:5173").split(",") if o.strip()))
    host: str = field(default_factory=lambda: _env("VISION_HOST", "0.0.0.0"))
    port: int = field(default_factory=lambda: int(_env("VISION_PORT", "5005")))

    @property
    def max_upload_bytes(self) -> int:
        return int(self.max_upload_mb * 1024 * 1024)
