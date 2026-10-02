"""Hợp đồng HTTP. Khuôn response thống nhất với assistant-service: {success, message, errorCode, data, timestamp}."""
from __future__ import annotations

from datetime import datetime, timezone
from typing import Generic, TypeVar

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
    vehicle_type: str = Field(description="Car | Motorbike | Unknown")
    vehicle_type_id: int = Field(description="Mã cũ của frontend: 2 = ô tô, 1 = xe máy")
    used_fallback_region: bool
    cropped_image: str | None = Field(description="Ảnh vùng biển số (data URL JPEG) để hiển thị đối chiếu")
    elapsed_ms: int


class PostProcessRequest(BaseModel):
    raw_ocr: list[str] = []
    confidence_scores: list[float] = []
    bounding_boxes: list[list[float]] | None = None
    image_meta: dict = {}
