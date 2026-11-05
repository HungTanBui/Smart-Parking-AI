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
    plate: str | None = Field(description="Plate as read (e.g. 51G-999.99); null when no plate could be read")
    confidence: float = Field(description="Average OCR confidence of the plate characters (0..1); 0 when no plate "
                                          "could be read. autoAccepted needs >= VISION_AUTO_ACCEPT_CONFIDENCE (0.90) "
                                          "plus agreeing re-reads, so a high value alone does not mean auto accepted")
    auto_accepted: bool = Field(description="true = confident enough to be processed automatically; "
                                            "false = staff must confirm / type the plate (errorCode: LOW_CONFIDENCE | "
                                            "MULTIPLE_PLATES | PLATE_NOT_READ)")
    vehicle_type: str = Field(description="Car | Motorbike | Truck | Bus | Unknown")
    body_type: str | None = Field(None, description="Car body type: Sedan | SUV | Hatchback | Pickup | Van; "
                                                    "null when not a passenger car or the model is unsure")
    cropped_image: str | None = Field(description="Cropped plate image (JPEG data URL) to show next to the result")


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


FACE_IMAGE_HELP = ("Selfie as base64 or data URL, as the camera captures it (NOT mirrored). Resize the long side to "
                   "≤ 800 px; the face should fill at least 80 px.")


class EnrollFaceRequest(CamelModel):
    images: list[str] = Field(min_length=2, max_length=6, description=(
        "2–6 frames taken in one go: first look straight at the camera (1–3 frames), then turn the head "
        f"(the direction in challenge when given). {FACE_IMAGE_HELP}"))
    challenge: Literal["turnLeft", "turnRight"] | None = Field(default=None, description=(
        "Direction the Backend asked the person to turn (their own left / right). null = any direction"))


class FaceEnrollment(CamelModel):
    template: str = Field(description=(
        "Face template ('sface-2021dec.' + base64). Biometric data: the Backend stores it encrypted, only with the "
        "staff member's consent, and sends it back to verify"))
    image_count: int = Field(description="Number of frontal frames the template was built from")


class VerifyFaceRequest(CamelModel):
    template: str = Field(min_length=1, max_length=4096, description="Template returned by /api/v1/faces/enroll")
    images: list[str] = Field(min_length=1, max_length=5, description=(
        "1 photo = face match only. 2–5 frames taken while the person turns their head = face match + liveness "
        f"check (a printed photo or a photo on a screen does not pass). {FACE_IMAGE_HELP}"))
    challenge: Literal["turnLeft", "turnRight"] | None = Field(default=None, description=(
        "Direction the Backend asked the person to turn (their own left / right). null = any direction"))


class FaceVerification(CamelModel):
    matched: bool = Field(description="true = same person as the template (and liveness passed when it was checked)")
    score: float | None = Field(description="Cosine similarity between the most frontal frame and the template "
                                            "(-1..1); null when no face could be compared")
    threshold: float = Field(description="score ≥ threshold → same person (VISION_FACE_MATCH_THRESHOLD)")
    liveness_checked: bool = Field(description="true when 2 or more frames were sent")
    liveness_passed: bool | None = Field(description="null when not checked")


class CheckFaceRequest(BaseModel):
    image: str = Field(description=(
        "One small frame as base64 or data URL, as the camera captures it (NOT mirrored). Sent several times per "
        "second by the guided capture page; a long side of ~480 px is enough."))


class FaceBox(CamelModel):
    x: float = Field(description="Left edge of the face box in the image (pixels, 1 decimal)")
    y: float = Field(description="Top edge of the face box in the image (pixels, 1 decimal)")
    width: float = Field(description="Width of the face box (pixels, 1 decimal)")
    height: float = Field(description="Height of the face box (pixels, 1 decimal)")


class FaceCheckResult(CamelModel):
    face_found: bool = Field(description="true = one face was picked (it may still have an issue); false = none or "
                                         "several comparable faces (issue FACE_NOT_FOUND | MULTIPLE_FACES)")
    issue: str | None = Field(description="null = usable frame; else FACE_NOT_FOUND | MULTIPLE_FACES | FACE_TOO_SMALL "
                                          "| FACE_TOO_DARK | FACE_TOO_BRIGHT | FACE_BLURRY. Never FACE_NOT_FRONTAL: "
                                          "turning the head is expected, decide with yaw")
    yaw: float | None = Field(description="Head turn (3 decimals): 0 = looking straight, positive = the person turned to "
                                          "their own LEFT (image not mirrored), negative = RIGHT; same measure and "
                                          "frontal limit as enroll / verify; null when no face was picked")
    frontal: bool = Field(description="true = no issue and |yaw| <= the frontal limit (0.15): the server accepts this "
                                      "frame as a straight-looking frame")
    box: FaceBox | None = Field(description="Picked face box on the image, to draw it; null when no face was picked")
    image_width: int = Field(description="Width of the received image (pixels), to scale the box")
    image_height: int = Field(description="Height of the received image (pixels), to scale the box")


class RegistrationRequest(BaseModel):
    image: str = Field(description=(
        "Photo of the vehicle registration certificate (cà vẹt) as base64 or data URL: the side with Nhãn hiệu / Số "
        "loại / Màu sơn / Biển số, flat, well lit, the whole card in frame. A phone photo with a long side of "
        "600–2000 px reads well; images under 480 px are enlarged automatically."))


class RegistrationFieldInfo(CamelModel):
    confidence: float = Field(description="OCR confidence of the value (0..1, 3 decimals); 0 when the value is null")
    needs_review: bool = Field(description="true = staff should check or type the value (always true when it is null)")


class RegistrationFieldsInfo(CamelModel):
    plate: RegistrationFieldInfo
    brand: RegistrationFieldInfo
    model_code: RegistrationFieldInfo
    color: RegistrationFieldInfo


class RegistrationResult(CamelModel):
    plate: str | None = Field(description="Plate as printed on the card (e.g. 71F-000.76); null when blurred / unreadable")
    brand: str | None = Field(description="Brand snapped to the known list (Hyundai, VinFast, Mercedes-Benz...); an "
                                          "unknown brand is returned as read, title-cased, with needsReview = true")
    model_code: str | None = Field(description="Model code (Số loại) as read, upper case, e.g. SOLATI, QKR77HE4")
    color: str | None = Field(description="Colour words in Vietnamese with diacritics, in card order (Trắng Đen)")
    fields: RegistrationFieldsInfo = Field(description="Confidence and review flag of each of the four values")
