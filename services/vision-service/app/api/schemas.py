"""Hợp đồng HTTP. Khuôn response thống nhất với assistant-service: {success, message, errorCode, data, timestamp}."""
from __future__ import annotations

from datetime import datetime, timezone
from typing import Generic, Literal, TypeVar

from pydantic import BaseModel, ConfigDict, Field
from pydantic.alias_generators import to_camel

T = TypeVar("T")


class CamelModel(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True)


class ApiResponse(CamelModel, Generic[T]):
    success: bool
    message: str
    error_code: str | None = None
    data: T | None = None
    timestamp: datetime = Field(default_factory=lambda: datetime.now(timezone.utc))


class RecognizeRequest(BaseModel):
    image: str = Field(description="Ảnh JPEG/PNG dạng base64 (chấp nhận cả data URL 'data:image/jpeg;base64,...').")


class PlateResult(CamelModel):
    plate: str | None = Field(description="Biển số đã xác nhận – chỉ có khi đủ tin cậy để tự động xử lý.")
    plate_candidate: str | None = Field(description="Kết quả đọc được; khi needsReview=true cần nhân viên xác nhận.")
    needs_review: bool
    confidence: float
    confidence_status: str = Field(description="high | medium | low")
    vehicle_type: str = Field(description="Car | Motorbike | Truck | Bus | Unknown")
    vehicle_type_id: int = Field(description="Mã cũ của frontend: 2 = ô tô, 1 = xe máy")
    body_type: str | None = Field(None, description="Kiểu thân ô tô: Sedan | SUV | Hatchback | Wagon | Coupe | Pickup | "
                                                    "Van; null khi không phải ô tô con hoặc model không chắc")
    used_fallback_region: bool
    cropped_image: str | None = Field(description="Ảnh vùng biển số (data URL JPEG) để hiển thị đối chiếu")
    elapsed_ms: int


class RecognizeBurstRequest(BaseModel):
    images: list[str] = Field(min_length=1, max_length=10,
                              description="3–5 khung hình liên tiếp của cùng một lượt xe (base64 / data URL)")


class BurstResult(PlateResult):
    frames: int = Field(description="Số khung hợp lệ đã đọc")
    agreeing_frames: int = Field(description="Số khung đọc ra cùng plateCandidate")
    conflict: bool = Field(description="Có khung tự tin đọc ra biển khác → bắt buộc nhân viên xem")


class PostProcessRequest(BaseModel):
    raw_ocr: list[str] = []
    confidence_scores: list[float] = []
    bounding_boxes: list[list[float]] | None = None
    image_meta: dict = {}


class SpotIn(CamelModel):
    spot_id: str = Field(min_length=1, max_length=64)
    polygon: list[tuple[float, float]] = Field(min_length=3, max_length=32,
                                               description="Các góc của ô trên ảnh camera (pixel), theo thứ tự quanh ô")
    expected_plate: str | None = Field(default=None, description="Biển của lượt đặt / phiên gửi xe đang gán vào ô")
    allowed_vehicle_types: list[Literal["Car", "Motorbike", "Truck", "Bus"]] = Field(default_factory=lambda: ["Car"])
    reserved_only: bool = Field(default=False, description="Ô chỉ dành cho xe đã đặt trước")


class AnalyzeSpotsRequest(CamelModel):
    image: str = Field(description="Ảnh camera khu đỗ, base64 hoặc data URL")
    spots: list[SpotIn] = Field(min_length=1, max_length=200)


class SpotOut(CamelModel):
    spot_id: str
    occupied: bool
    occupancy_score: float = Field(description="Tỉ lệ diện tích ô bị xe phủ (0..1)")
    vehicle_type: str | None = Field(description="Car | Motorbike | Truck | Bus – loại xe trong ô")
    vehicle_score: float
    body_type: str | None = Field(None, description="Kiểu thân ô tô (Sedan | SUV | ...), null khi không rõ")
    plate: str | None = Field(description="Biển đọc được đủ tin cậy")
    plate_candidate: str | None
    status: str = Field(description="Empty | ReservedEmpty | Ok | Unexpected | WrongVehicle | WrongType | Unverified")
    needs_review: bool = Field(description="Cần nhân viên kiểm tra – AI chỉ cảnh báo, không tự xử lý")
    message: str


class SpotsResult(CamelModel):
    spots: list[SpotOut]
    vehicles: int = Field(description="Số xe phát hiện trong ảnh")
    elapsed_ms: int
