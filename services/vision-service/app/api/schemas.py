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
    image: str = Field(description="JPEG/PNG image as base64 (a data URL 'data:image/jpeg;base64,...' is also accepted).")


class PlateResult(CamelModel):
    plate: str | None = Field(description="Confirmed plate – set only when confident enough to be processed automatically.")
    plate_candidate: str | None = Field(description="Plate as read; when needsReview=true a staff member must confirm it.")
    needs_review: bool
    confidence: float
    confidence_status: str = Field(description="high | medium | low")
    vehicle_type: str = Field(description="Car | Motorbike | Truck | Bus | Unknown")
    vehicle_type_id: int = Field(description="Legacy frontend code: 2 = car, 1 = motorbike")
    body_type: str | None = Field(None, description="Car body type: Sedan | SUV | Hatchback | Pickup | Van; "
                                                    "null when not a passenger car or the model is unsure")
    used_fallback_region: bool
    cropped_image: str | None = Field(description="Cropped plate image (JPEG data URL) to show next to the result")
    elapsed_ms: int


class RecognizeBurstRequest(BaseModel):
    images: list[str] = Field(min_length=1, max_length=10,
                              description="3–5 consecutive frames of the same vehicle pass (base64 / data URL)")


class BurstResult(PlateResult):
    frames: int = Field(description="Number of valid frames read")
    agreeing_frames: int = Field(description="Number of frames that read the same plateCandidate")
    conflict: bool = Field(description="A frame confidently read a different plate → staff must review")


class PostProcessRequest(BaseModel):
    raw_ocr: list[str] = []
    confidence_scores: list[float] = []
    bounding_boxes: list[list[float]] | None = None
    image_meta: dict = {}


class SpotIn(CamelModel):
    spot_id: str = Field(min_length=1, max_length=64)
    polygon: list[tuple[float, float]] = Field(min_length=3, max_length=32,
                                               description="Corners of the spot in the camera image (pixels), in order around the spot")
    expected_plate: str | None = Field(default=None, description="Plate of the reservation / parking session assigned to the spot")
    allowed_vehicle_types: list[Literal["Car", "Motorbike", "Truck", "Bus"]] = Field(default_factory=lambda: ["Car"])
    reserved_only: bool = Field(default=False, description="Spot reserved for pre-booked vehicles only")


class AnalyzeSpotsRequest(CamelModel):
    image: str = Field(description="Parking-area camera image, base64 or data URL")
    spots: list[SpotIn] = Field(min_length=1, max_length=200)


class SpotOut(CamelModel):
    spot_id: str
    occupied: bool
    occupancy_score: float = Field(description="Share of the spot area covered by a vehicle (0..1)")
    vehicle_type: str | None = Field(description="Car | Motorbike | Truck | Bus – vehicle in the spot")
    vehicle_score: float
    body_type: str | None = Field(None, description="Car body type (Sedan | SUV | ...), null when unknown")
    plate: str | None = Field(description="Plate read with enough confidence")
    plate_candidate: str | None
    status: str = Field(description="Empty | ReservedEmpty | Ok | Unexpected | WrongVehicle | WrongType | Unverified")
    needs_review: bool = Field(description="Staff should check – the AI only warns, it never acts on its own")
    message: str


class SpotsResult(CamelModel):
    spots: list[SpotOut]
    vehicles: int = Field(description="Number of vehicles detected in the image")
    elapsed_ms: int
