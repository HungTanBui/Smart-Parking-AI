"""Use case đọc giấy đăng ký xe (cà vẹt): ảnh → biển số, nhãn hiệu, số loại, màu sơn.

Chỉ 4 trường đó được trích; họ tên chủ xe, địa chỉ, số máy, số khung không bao giờ được lấy, ghi log hay lưu.
"""
from __future__ import annotations

import time
from dataclasses import dataclass, replace
from typing import Any

from app.application.ports import DocumentTextReader, ImageProcessor
from app.domain.registration import (FieldReading, RegistrationFields, extract_fields, merge_readings,
                                     model_code_from_region, plate_from_region, vote_model_code)

INVALID_IMAGE = "INVALID_IMAGE"
REGISTRATION_UNREADABLE = "REGISTRATION_UNREADABLE"

# Chỉ phóng ×2 ảnh rất nhỏ: với RapidOCR, phóng ảnh 550–800 px làm đọc kém hơn ("Bąc" → "Bc") và chậm gấp đôi.
UPSCALE_BELOW = 480         # cạnh dài nhỏ hơn mức này (px) thì phóng ×2 trước khi đọc
UPSCALE_FACTOR = 2
MIN_ANCHORS = 2             # ít hơn thế ở 0° → thử xoay 90 / 180 / 270°
MODEL_CODE_ALLOWLIST = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-./ "
PLATE_ALLOWLIST = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-."


class RegistrationError(Exception):
    """Lỗi nghiệp vụ có mã (INVALID_IMAGE | REGISTRATION_UNREADABLE) – API đổi thành 400."""

    def __init__(self, code: str):
        super().__init__(code)
        self.code = code


@dataclass(frozen=True)
class RegistrationReading:
    fields: RegistrationFields
    rotation: int = 0           # số góc quay 90° (thuận chiều kim đồng hồ) đã phải xoay ảnh để đọc được
    elapsed_ms: int = 0


class ReadRegistration:
    def __init__(self, reader: DocumentTextReader, images: ImageProcessor):
        self._reader, self._images = reader, images

    def execute(self, data: bytes) -> RegistrationReading:
        started = time.perf_counter()
        image = self._images.decode(data)
        if image is None:
            raise RegistrationError(INVALID_IMAGE)
        width, height = self._images.size(image)
        if max(width, height) < UPSCALE_BELOW:
            image = self._images.upscale(image, UPSCALE_FACTOR)

        best_image, best_fields, best_turns = image, self._extract(image), 0
        if best_fields.anchors < MIN_ANCHORS:
            for turns in (1, 2, 3):
                rotated = self._images.rotate(image, turns)
                fields = self._extract(rotated)
                if (fields.anchors, fields.found) > (best_fields.anchors, best_fields.found):
                    best_image, best_fields, best_turns = rotated, fields, turns
        if best_fields.found == 0:
            raise RegistrationError(REGISTRATION_UNREADABLE)

        fields = replace(best_fields,
                         model_code=self._reread_model_code(best_image, best_fields.model_code),
                         plate=self._reread(best_image, best_fields.plate, PLATE_ALLOWLIST, plate_from_region))
        return RegistrationReading(fields, best_turns, int((time.perf_counter() - started) * 1000))

    def _extract(self, image: Any) -> RegistrationFields:
        return extract_fields(self._reader.read(image))

    def _reread_model_code(self, image: Any, first: FieldReading) -> FieldReading:
        if first.box is None:
            return first
        variants_fn = getattr(self._reader, "read_region_variants", None)
        if callable(variants_fn):
            raw_variants = variants_fn(image, first.box, MODEL_CODE_ALLOWLIST)
            variant_fields = [model_code_from_region(boxes) for boxes in raw_variants]
            return vote_model_code(first, variant_fields)
        return self._reread(image, first, MODEL_CODE_ALLOWLIST, model_code_from_region)

    def _reread(self, image: Any, first: FieldReading, allowlist: str, to_field) -> FieldReading:
        """Đọc lại vùng giá trị (phóng to, chỉ cho phép chữ + số) rồi giữ lần đọc hợp lệ / tự tin hơn."""
        if first.box is None:
            return first
        return merge_readings(first, to_field(self._reader.read_region(image, first.box, allowlist)))
