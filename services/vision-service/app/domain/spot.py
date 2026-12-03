"""Luật ô đỗ: xe có đang chiếm ô không, có đúng xe / đúng loại xe đã đặt không – lõi nghiệp vụ, chỉ thư viện chuẩn.

AI chỉ CẢNH BÁO cho nhân viên (SRS: AI không tự thu tiền, không tự cấp quyền). Không chắc chắn → yêu cầu kiểm tra,
không kết luận "đỗ sai chỗ".
"""
from __future__ import annotations

from dataclasses import dataclass, field
from enum import Enum

from app.domain.plate import normalize
from app.domain.vehicle import VehicleType

Point = tuple[float, float]
Box = tuple[float, float, float, float]

# Phần diện tích ô bị khung xe phủ (hoặc tâm đáy xe nằm trong ô) để coi là ô có xe – chỉnh trên PKLot (eval/spots).
OCCUPIED_MIN_COVER = 0.35


class SpotStatus(str, Enum):
    EMPTY = "Empty"                     # ô trống, không ai đặt
    RESERVED_EMPTY = "ReservedEmpty"    # ô đã có người đặt nhưng chưa có xe
    OK = "Ok"                           # có xe, đúng biển đã đặt (hoặc ô tự do, đúng loại xe)
    UNEXPECTED = "Unexpected"           # có xe nhưng ô không ai đặt (ô chỉ dành cho người đặt trước)
    WRONG_VEHICLE = "WrongVehicle"      # đọc chắc chắn biển số KHÁC biển đã đặt → đỗ sai chỗ
    WRONG_TYPE = "WrongType"            # loại xe không được phép ở ô này (xe tải ở ô ô tô con...)
    UNVERIFIED = "Unverified"           # có xe nhưng chưa đọc chắc được biển → nhân viên kiểm tra


@dataclass(frozen=True)
class Spot:
    spot_id: str
    polygon: tuple[Point, ...]
    expected_plate: str | None = None                  # biển của lượt đặt / phiên gửi xe đang gán vào ô này
    allowed_types: frozenset[VehicleType] = field(default_factory=lambda: frozenset({VehicleType.CAR}))
    reserved_only: bool = False                        # ô chỉ dành cho xe đã đặt trước


@dataclass(frozen=True)
class SpotVerdict:
    status: SpotStatus
    needs_review: bool
    reason: str


def judge(spot: Spot, occupied: bool, vehicle_type: VehicleType | None, plate: str | None,
          plate_trusted: bool) -> SpotVerdict:
    """plate: biển đọc được trên xe trong ô (None nếu không đọc được); plate_trusted: đủ tin để kết luận."""
    if not occupied:
        if spot.expected_plate:
            return SpotVerdict(SpotStatus.RESERVED_EMPTY, False, "Ô đã được đặt, xe chưa vào.")
        return SpotVerdict(SpotStatus.EMPTY, False, "Ô trống.")
    if vehicle_type not in (None, VehicleType.UNKNOWN) and vehicle_type not in spot.allowed_types:
        return SpotVerdict(SpotStatus.WRONG_TYPE, True, f"Loại xe {vehicle_type.value} không được phép ở ô này.")
    if spot.expected_plate:
        if plate and plate_trusted:
            if normalize(plate) == normalize(spot.expected_plate):
                return SpotVerdict(SpotStatus.OK, False, "Đúng xe đã đặt.")
            return SpotVerdict(SpotStatus.WRONG_VEHICLE, True,
                               f"Xe {plate} đỗ vào ô đã đặt cho {spot.expected_plate}.")
        return SpotVerdict(SpotStatus.UNVERIFIED, True, "Có xe nhưng chưa đọc chắc biển số – cần kiểm tra.")
    if spot.reserved_only:
        return SpotVerdict(SpotStatus.UNEXPECTED, True, "Có xe đỗ ở ô dành cho người đặt trước nhưng chưa ai đặt.")
    return SpotVerdict(SpotStatus.OK, False, "Có xe.")


# ── Hình học (thuần Python) ──────────────────────────────────────────────────────────────────────────────────────

def polygon_area(poly: tuple[Point, ...] | list[Point]) -> float:
    return abs(sum(x1 * y2 - x2 * y1 for (x1, y1), (x2, y2) in zip(poly, list(poly[1:]) + [poly[0]]))) / 2


def point_in_polygon(point: Point, poly: tuple[Point, ...]) -> bool:
    x, y = point
    inside = False
    for (x1, y1), (x2, y2) in zip(poly, list(poly[1:]) + [poly[0]]):
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            inside = not inside
    return inside


def clip_to_box(poly: tuple[Point, ...], box: Box) -> list[Point]:
    """Phần đa giác nằm trong hình chữ nhật (Sutherland–Hodgman)."""
    x1, y1, x2, y2 = box
    edges = [(lambda p: p[0] >= x1, lambda a, b: _cross_x(a, b, x1)),
             (lambda p: p[0] <= x2, lambda a, b: _cross_x(a, b, x2)),
             (lambda p: p[1] >= y1, lambda a, b: _cross_y(a, b, y1)),
             (lambda p: p[1] <= y2, lambda a, b: _cross_y(a, b, y2))]
    out = list(poly)
    for inside, cross in edges:
        src, out = out, []
        for i, cur in enumerate(src):
            prev = src[i - 1]
            if inside(cur):
                if not inside(prev):
                    out.append(cross(prev, cur))
                out.append(cur)
            elif inside(prev):
                out.append(cross(prev, cur))
        if not out:
            return []
    return out


def _cross_x(a: Point, b: Point, x: float) -> Point:
    t = (x - a[0]) / (b[0] - a[0])
    return x, a[1] + t * (b[1] - a[1])


def _cross_y(a: Point, b: Point, y: float) -> Point:
    t = (y - a[1]) / (b[1] - a[1])
    return a[0] + t * (b[0] - a[0]), y


def coverage(poly: tuple[Point, ...], box: Box) -> float:
    """Tỉ lệ diện tích ô bị khung xe phủ (0..1)."""
    area = polygon_area(poly)
    clipped = clip_to_box(poly, box)
    return polygon_area(clipped) / area if area > 0 and len(clipped) >= 3 else 0.0
