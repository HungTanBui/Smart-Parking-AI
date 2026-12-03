"""Cổng ra ngoài của use case. Infrastructure cài đặt (YOLO, EasyOCR, OpenCV); test dùng bản giả.

Ảnh được coi là đối tượng mờ (`Image`) – application không biết đó là mảng numpy hay gì khác.
"""
from __future__ import annotations

from dataclasses import dataclass
from typing import Any, Protocol

from app.domain.face import Face
from app.domain.plate import TextSegment
from app.domain.registration import TextBox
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


class DocumentTextReader(Protocol):
    """Đọc chữ trên ảnh giấy tờ (cà vẹt). Engine có thể đổi (EasyOCR, RapidOCR...) – trích trường chỉ cần `TextBox`."""

    def read(self, image: Image) -> list[TextBox]:
        """Mọi ô chữ trên ảnh, toạ độ theo chính ảnh đưa vào."""

    def read_region(self, image: Image, box: Box, allowlist: str) -> list[TextBox]:
        """Đọc lại một vùng (cắt, phóng to) chỉ với các ký tự trong allowlist; toạ độ theo ảnh đưa vào."""

    def read_region_variants(self, image: Image, box: Box, allowlist: str) -> list[list[TextBox]]:
        """Đọc lại cùng một vùng một dòng trên vài biến thể ảnh (gốc, phóng ×2, tăng tương phản...) – mỗi phần tử là
        kết quả của một biến thể, để bỏ phiếu. Biến thể lỗi / không đọc ra thì là danh sách rỗng."""


class ImageProcessor(Protocol):
    def decode(self, data: bytes) -> Image | None: ...

    def size(self, image: Image) -> tuple[int, int]:
        """(width, height)"""

    def crop(self, image: Image, box: Box) -> Image | None: ...

    def enhance_for_ocr(self, plate_image: Image) -> Image: ...

    def encode_jpeg(self, image: Image) -> bytes | None: ...

    def upscale(self, image: Image, factor: int) -> Image:
        """Phóng to `factor` lần (ảnh giấy tờ nhỏ thì chữ quá bé cho OCR)."""

    def rotate(self, image: Image, quarter_turns: int) -> Image:
        """Xoay thuận chiều kim đồng hồ `quarter_turns` × 90°."""

    def sharpness(self, image: Image) -> float:
        """Độ nét (phương sai Laplacian của ảnh xám thu về 112×112) – thấp = mờ."""

    def brightness(self, image: Image) -> float:
        """Độ sáng trung bình 0..255 của ảnh xám."""
