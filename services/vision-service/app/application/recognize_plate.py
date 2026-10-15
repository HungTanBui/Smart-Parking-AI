"""Use case: một ảnh (camera cổng / ảnh tải lên) → biển số + loại xe + mức tin cậy."""
from __future__ import annotations

import threading
import time
from dataclasses import dataclass, replace

from app.application.ports import (Box, BodyTypeClassifier, Detection, ImageProcessor, PlateDetector, TextReader,
                                   VehicleDetector)
from app.domain.plate import ConfidenceStatus, PlateReading, parse_plate, same_plate
from app.domain.vehicle import BODY_TYPE_MIN_CONFIDENCE, BodyType, VehicleType

# Biển số thuộc về xe khi ít nhất nửa diện tích biển nằm trong khung xe (cho lệch mép vài pixel) → loại chữ trên biển
# quảng cáo, áo người đi đường... Không đòi nằm trọn: biển xe máy nhìn chéo từ phía sau thò ra ngoài khung xe (8 % ảnh
# xe máy của test set).
EDGE_TOLERANCE_PX = 10
PLATE_ON_VEHICLE_MIN_OVERLAP = 0.5
# Không tìm được vùng biển: đoán theo hình học (biển thường ở ~28% dưới thân xe / nửa dưới ảnh cận cảnh).
VEHICLE_LOWER_RATIO = 0.28
CLOSEUP_LOWER_START = 0.45
SQUARE_PLATE_MAX_ASPECT = 2.0   # rộng/cao < 2 → biển vuông 2 dòng
# Khung YOLO ôm sát viền biển → cắt sát làm OCR mất ký tự ở mép (đọc "29A-0613" thay vì 29A-061.31 mà vẫn tự tin).
# Nới mỗi phía 15% chiều rộng/cao: trên eval/ đọc đúng 2 → 8/14, sai-mà-chấp-nhận 4 → 0 (model plate_yolov8n_vn).
PLATE_PADDING = 0.15
# SRS: chỉ tự động mở barrier khi độ tin cậy > 90 %; thấp hơn → nhân viên xác nhận (LOW_CONFIDENCE + plateCandidate).
AUTO_ACCEPT_MIN_CONFIDENCE = 0.90
# Trước khi tự động chấp nhận, đọc lại biển với khung cắt hẹp hơn 3 % và 6 % mỗi phía: cách đọc sai-mà-tự-tin (biển nhỏ,
# nhầm D/U, M/H, 5/6) đổi theo khung cắt, cách đọc đúng thì không. Val + test (749 ảnh): chặn cả 4 ca đọc sai mà tự động
# chấp nhận, đổi lại 4/706 ca đọc đúng phải qua nhân viên xác nhận.
STABILITY_MARGINS = (0.03, 0.06)


@dataclass(frozen=True)
class PlateRecognition:
    accepted: bool                      # đủ tin để tự động xử lý (mở barrier, tính tiền)
    plate: str | None                   # chỉ có khi accepted
    plate_candidate: str | None         # kết quả đọc được nhưng cần nhân viên xác nhận
    confidence: float
    confidence_status: ConfidenceStatus
    vehicle_type: VehicleType
    used_fallback_region: bool          # không phát hiện được biển, phải đoán vùng theo hình học
    plate_image_jpeg: bytes | None
    error_code: str | None              # INVALID_IMAGE | PLATE_NOT_READ | LOW_CONFIDENCE
    elapsed_ms: int
    body_type: BodyType | None = None   # Sedan / SUV / ... – chỉ với ô tô con, None khi không rõ

    @property
    def needs_review(self) -> bool:
        return not self.accepted and self.plate_candidate is not None


class RecognizePlate:
    def __init__(self, vehicles: VehicleDetector, plates: PlateDetector | None, reader: TextReader,
                 images: ImageProcessor, lock: threading.Lock | None = None,
                 min_auto_confidence: float = AUTO_ACCEPT_MIN_CONFIDENCE, body_types: BodyTypeClassifier | None = None):
        self._vehicles = vehicles
        self._min_auto_confidence = min_auto_confidence
        self._body_types = body_types
        self._plates = plates
        self._reader = reader
        self._images = images
        # YOLO / bộ đọc chữ không đảm bảo an toàn khi nhiều request dùng chung model cùng lúc → các use case dùng
        # chung model phải dùng chung khoá.
        self._lock = lock or threading.Lock()

    def execute(self, image_bytes: bytes) -> PlateRecognition:
        started = time.perf_counter()
        image = self._images.decode(image_bytes)
        if image is None:
            return _failure("INVALID_IMAGE", VehicleType.UNKNOWN, None, False, started)

        with self._lock:
            vehicles = sorted(self._vehicles.detect(image), key=lambda d: d.score, reverse=True)
            region, used_fallback, vehicle, unattached = self._plate_region(image, vehicles)
            crop = self._images.crop(image, region)
            if crop is None:
                return _failure("PLATE_NOT_READ", _type_of(vehicle), None, used_fallback, started)
            reading = self._read(crop, used_fallback)
            status = _downgrade(reading.confidence_status) if used_fallback else reading.confidence_status
            accepted = (reading.success and status is not ConfidenceStatus.LOW and not unattached
                        and reading.average_confidence >= self._min_auto_confidence
                        and self._reads_the_same_in_tighter_crops(image, region, reading.formatted_plate, used_fallback))
            body = classify_body(self._body_types, self._images, image, vehicle)

        jpeg = self._images.encode_jpeg(crop)
        if not reading.success:
            return replace(_failure("PLATE_NOT_READ", _type_of(vehicle), jpeg, used_fallback, started), body_type=body)
        return PlateRecognition(
            accepted=accepted,
            plate=reading.formatted_plate if accepted else None,
            plate_candidate=reading.formatted_plate,
            confidence=round(reading.average_confidence, 3),
            confidence_status=status,
            vehicle_type=_type_of(vehicle),
            used_fallback_region=used_fallback,
            plate_image_jpeg=jpeg,
            error_code=None if accepted else "LOW_CONFIDENCE",
            elapsed_ms=_ms(started),
            body_type=body,
        )

    def _read(self, crop, used_fallback: bool) -> PlateReading:
        width, height = self._images.size(crop)
        square = height > 0 and width / height < SQUARE_PLATE_MAX_ASPECT
        return parse_plate(self._reader.read(self._images.enhance_for_ocr(crop)),
                           square_plate=None if used_fallback else square)

    def _reads_the_same_in_tighter_crops(self, image, region: Box, plate: str, used_fallback: bool) -> bool:
        x1, y1, x2, y2 = region
        for margin in STABILITY_MARGINS:
            dx, dy = (x2 - x1) * margin, (y2 - y1) * margin
            crop = self._images.crop(image, (x1 + dx, y1 + dy, x2 - dx, y2 - dy))
            if crop is None:
                return False
            again = self._read(crop, used_fallback)
            if not (again.success and same_plate(again.formatted_plate, plate)):
                return False
        return True

    def _plate_region(self, image, vehicles: list[Detection]) -> tuple[Box, bool, Detection | None, bool]:
        """→ (vùng biển, có phải vùng đoán không, xe chứa biển, biển không thuộc xe nào). Xét mọi xe (ảnh chụp sát đầu
        xe: xe tự tin nhất có thể là xe khác ở góc ảnh, phía sau). Biển nằm ngoài mọi xe: thường do ảnh chụp sát nên
        không nhận ra chính chiếc xe (~1 % ảnh của dataset), nhưng cũng có thể là biển xe khác / chữ trên biển quảng
        cáo → vẫn đọc để nhân viên có gợi ý, không bao giờ tự động chấp nhận."""
        size = self._images.size(image)
        plates = sorted(self._plates.detect(image), key=lambda d: d.score, reverse=True) if self._plates else []
        for plate in plates:   # biển rõ nhất trước: xe ở xa phía sau cũng có biển, nhưng nhỏ và mờ hơn xe đang ở cổng
            for vehicle in vehicles:
                if _on_vehicle(plate.box, vehicle.box):
                    return padded_plate_box(plate.box, *size), False, vehicle, False
        if plates:   # không thấy xe nào (chụp sát biển) hoặc biển không nằm trong xe nào
            return padded_plate_box(plates[0].box, *size), False, None, bool(vehicles)
        vehicle = vehicles[0] if vehicles else None
        if vehicle is not None:
            x1, y1, x2, y2 = vehicle.box
            return (x1, y2 - (y2 - y1) * VEHICLE_LOWER_RATIO, x2, y2), True, vehicle, False
        width, height = size
        return (0, height * CLOSEUP_LOWER_START, width, height), True, None, False


def classify_body(classifier: BodyTypeClassifier | None, images: ImageProcessor, image,
                  vehicle: Detection | None) -> BodyType | None:
    if classifier is None or vehicle is None or vehicle.vehicle_type is not VehicleType.CAR:
        return None
    crop = images.crop(image, vehicle.box)
    if crop is None:
        return None
    kind, confidence = classifier.classify(crop)
    return kind if confidence >= BODY_TYPE_MIN_CONFIDENCE else None


def padded_plate_box(box: Box, width: int, height: int) -> Box:
    x1, y1, x2, y2 = box
    dx, dy = (x2 - x1) * PLATE_PADDING, (y2 - y1) * PLATE_PADDING
    return max(0, x1 - dx), max(0, y1 - dy), min(width, x2 + dx), min(height, y2 + dy)


def _on_vehicle(plate: Box, vehicle: Box) -> bool:
    t = EDGE_TOLERANCE_PX
    width = min(plate[2], vehicle[2] + t) - max(plate[0], vehicle[0] - t)
    height = min(plate[3], vehicle[3] + t) - max(plate[1], vehicle[1] - t)
    area = (plate[2] - plate[0]) * (plate[3] - plate[1])
    return width > 0 and height > 0 and width * height >= PLATE_ON_VEHICLE_MIN_OVERLAP * area > 0


def _type_of(vehicle: Detection | None) -> VehicleType:
    return vehicle.vehicle_type if vehicle else VehicleType.UNKNOWN


def _downgrade(status: ConfidenceStatus) -> ConfidenceStatus:
    """Vùng biển đoán theo hình học dễ đọc nhầm chữ khác trên xe → hạ một bậc tin cậy."""
    return ConfidenceStatus.MEDIUM if status is ConfidenceStatus.HIGH else ConfidenceStatus.LOW


def _failure(code: str, vehicle_type: VehicleType, jpeg: bytes | None, used_fallback: bool, started: float) -> PlateRecognition:
    return PlateRecognition(accepted=False, plate=None, plate_candidate=None, confidence=0.0,
                            confidence_status=ConfidenceStatus.LOW, vehicle_type=vehicle_type,
                            used_fallback_region=used_fallback, plate_image_jpeg=jpeg, error_code=code,
                            elapsed_ms=_ms(started))


def _ms(started: float) -> int:
    return int((time.perf_counter() - started) * 1000)


__all__ = ["PlateRecognition", "RecognizePlate", "PlateReading", "classify_body", "padded_plate_box"]
