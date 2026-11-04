"""Cổng ra ngoài của use case. Infrastructure cài đặt (YOLO, EasyOCR, OpenCV); test dùng bản giả.

Ảnh được coi là đối tượng mờ (`Image`) – application không biết đó là mảng numpy hay gì khác.
"""
from __future__ import annotations

from dataclasses import dataclass
from typing import Any, Protocol

from app.domain.face import Face
from app.domain.plate import TextSegment
from app.domain.vehicle import BodyType, VehicleType

Image = Any
Box = tuple[float, float, float, float]   # x1, y1, x2, y2 (pixel)


@dataclass(frozen=True)
class Detection:
    box: Box
    score: float
    vehicle_type: VehicleType = VehicleType.UNKNOWN


class VehicleDetector(Protocol):
    def detect(self, image: Image) -> list[Detection]:
        """Chỉ trả ô tô / xe máy."""


class PlateDetector(Protocol):
    def detect(self, image: Image) -> list[Detection]: ...


class TextReader(Protocol):
    def read(self, plate_image: Image) -> list[TextSegment]: ...


class BodyTypeClassifier(Protocol):
    def classify(self, vehicle_image: Image) -> tuple[BodyType, float]:
        """Ảnh cắt một chiếc ô tô → (kiểu thân xe có xác suất cao nhất, xác suất)."""


class FaceDetector(Protocol):
    def detect(self, image: Image) -> list[Face]:
        """Mọi khuôn mặt trong ảnh, toạ độ theo ảnh gốc."""


class FaceEmbedder(Protocol):
    def embed(self, image: Image, face: Face) -> list[float]:
        """Căn thẳng khuôn mặt theo 5 điểm mốc rồi trích vector đặc trưng."""


class ImageProcessor(Protocol):
    def decode(self, data: bytes) -> Image | None: ...

    def size(self, image: Image) -> tuple[int, int]:
        """(width, height)"""

    def crop(self, image: Image, box: Box) -> Image | None: ...

    def enhance_for_ocr(self, plate_image: Image) -> Image: ...

    def encode_jpeg(self, image: Image) -> bytes | None: ...

    def sharpness(self, image: Image) -> float:
        """Độ nét (phương sai Laplacian của ảnh xám thu về 112×112) – thấp = mờ."""

    def brightness(self, image: Image) -> float:
        """Độ sáng trung bình 0..255 của ảnh xám."""
