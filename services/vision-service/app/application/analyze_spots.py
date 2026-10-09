"""Use case: một ảnh camera khu đỗ + danh sách ô (đa giác, biển đã đặt) → ô nào có xe, loại xe, biển số, đỗ đúng/sai."""
from __future__ import annotations

import threading
import time
from dataclasses import dataclass

from app.application.ports import BodyTypeClassifier, Detection, ImageProcessor, PlateDetector, TextReader, VehicleDetector
from app.application.recognize_plate import SQUARE_PLATE_MAX_ASPECT, classify_body, padded_plate_box
from app.domain.plate import parse_plate
from app.domain.spot import OCCUPIED_MIN_COVER, Spot, SpotVerdict, coverage, judge, point_in_polygon
from app.domain.vehicle import BodyType, VehicleType

# Điểm đại diện chỗ bánh xe chạm đất: giữa cạnh dưới khung xe, nhích lên 15% chiều cao (camera nhìn chéo từ trên).
FOOT_RAISE = 0.15


@dataclass(frozen=True)
class SpotResult:
    spot_id: str
    occupied: bool
    occupancy_score: float              # tỉ lệ ô bị xe phủ (0..1)
    vehicle_type: VehicleType | None
    vehicle_score: float
    plate: str | None                   # chỉ khi đọc đủ tin
    plate_candidate: str | None
    verdict: SpotVerdict
    body_type: BodyType | None = None


@dataclass(frozen=True)
class SpotAnalysis:
    spots: list[SpotResult]
    vehicles: int
    error_code: str | None              # INVALID_IMAGE
    elapsed_ms: int


class AnalyzeSpots:
    def __init__(self, vehicles: VehicleDetector, plates: PlateDetector | None, reader: TextReader,
                 images: ImageProcessor, lock: threading.Lock | None = None,
                 body_types: BodyTypeClassifier | None = None):
        self._vehicles, self._plates, self._reader, self._images = vehicles, plates, reader, images
        self._body_types = body_types
        self._lock = lock or threading.Lock()   # dùng chung với RecognizePlate (cùng model)

    def execute(self, image_bytes: bytes, spots: list[Spot]) -> SpotAnalysis:
        started = time.perf_counter()
        image = self._images.decode(image_bytes)
        if image is None:
            return SpotAnalysis([], 0, "INVALID_IMAGE", _ms(started))
        with self._lock:
            vehicles = self._vehicles.detect(image)
            # Chỉ cần đọc biển khi có ô đã gán biển số (đặt chỗ / phiên gửi xe) – còn lại chỉ đếm ô có xe.
            need_plates = self._plates is not None and any(s.expected_plate for s in spots)
            plates = self._plates.detect(image) if need_plates else []
            assigned = assign(spots, vehicles)
            results = []
            for spot in spots:
                vehicle, score = assigned.get(spot.spot_id, (None, 0.0))
                plate, candidate = (None, None)
                if vehicle is not None and spot.expected_plate:
                    plate, candidate = self._read_plate(image, vehicle, plates)
                verdict = judge(spot, vehicle is not None, vehicle.vehicle_type if vehicle else None,
                                plate or candidate, plate is not None)
                results.append(SpotResult(spot.spot_id, vehicle is not None, round(score, 3),
                                          vehicle.vehicle_type if vehicle else None,
                                          round(vehicle.score, 3) if vehicle else 0.0, plate, candidate, verdict,
                                          classify_body(self._body_types, self._images, image, vehicle)))
        return SpotAnalysis(results, len(vehicles), None, _ms(started))

    def _read_plate(self, image, vehicle: Detection, plates: list[Detection]) -> tuple[str | None, str | None]:
        inside = [p for p in plates if _center_in(p.box, vehicle.box)]
        if not inside:
            return None, None
        best = max(inside, key=lambda p: p.score)
        width, height = self._images.size(image)
        crop = self._images.crop(image, padded_plate_box(best.box, width, height))
        if crop is None:
            return None, None
        w, h = self._images.size(crop)
        reading = parse_plate(self._reader.read(self._images.enhance_for_ocr(crop)),
                              square_plate=h > 0 and w / h < SQUARE_PLATE_MAX_ASPECT)
        if not reading.success:
            return None, None
        return (reading.formatted_plate if reading.is_trustworthy else None), reading.formatted_plate


def assign(spots: list[Spot], vehicles: list[Detection]) -> dict[str, tuple[Detection, float]]:
    """Mỗi xe vào tối đa 1 ô (ô bị phủ nhiều nhất), mỗi ô tối đa 1 xe. Xe được tính là chiếm ô khi phủ ≥
    OCCUPIED_MIN_COVER diện tích ô, hoặc điểm giữa cạnh dưới khung xe (bánh xe) nằm trong ô."""
    pairs = []
    for spot in spots:
        for k, v in enumerate(vehicles):
            cover = coverage(spot.polygon, v.box)
            foot = ((v.box[0] + v.box[2]) / 2, v.box[3] - (v.box[3] - v.box[1]) * FOOT_RAISE)
            if cover >= OCCUPIED_MIN_COVER or point_in_polygon(foot, spot.polygon):
                pairs.append((cover, spot.spot_id, k))
    taken_spots, taken_vehicles, out = set(), set(), {}
    for cover, spot_id, k in sorted(pairs, reverse=True):
        if spot_id not in taken_spots and k not in taken_vehicles:
            out[spot_id] = (vehicles[k], cover)
            taken_spots.add(spot_id)
            taken_vehicles.add(k)
    return out


def _center_in(inner, outer) -> bool:
    cx, cy = (inner[0] + inner[2]) / 2, (inner[1] + inner[3]) / 2
    return outer[0] <= cx <= outer[2] and outer[1] <= cy <= outer[3]


def _ms(started: float) -> int:
    return int((time.perf_counter() - started) * 1000)
