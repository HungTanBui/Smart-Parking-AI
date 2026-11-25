"""Đọc cà vẹt thật bằng RapidOCR trên bộ ảnh mẫu NGOÀI repo (dữ liệu cá nhân, không commit).

Đặt VISION_REGISTRATION_SAMPLES = thư mục có ảnh + labels.csv (file,brand,model_code,color,plate,note); thiếu thì bỏ qua.
Một trường được coi là đạt khi: đọc đúng giá trị mong đợi, HOẶC (giá trị sai / không đọc được) mà được gắn needsReview –
tức không bao giờ có trường sai mà tự động chấp nhận. Mẫu trống: mọi trường phải None.
"""
from __future__ import annotations

import csv
import os
from pathlib import Path

import pytest

from app.domain.registration import strip_accents

pytestmark = pytest.mark.integration

SAMPLES = Path(os.environ.get("VISION_REGISTRATION_SAMPLES", "")) if os.environ.get("VISION_REGISTRATION_SAMPLES") else None
if SAMPLES is None or not (SAMPLES / "labels.csv").is_file():
    pytest.skip("Chưa đặt VISION_REGISTRATION_SAMPLES (bộ ảnh cà vẹt mẫu)", allow_module_level=True)
pytest.importorskip("rapidocr")

with open(SAMPLES / "labels.csv", encoding="utf-8") as f:
    ROWS = list(csv.DictReader(f))


@pytest.fixture(scope="module")
def reader():
    from app.application.read_registration import ReadRegistration
    from app.infrastructure.imaging.opencv_images import OpenCvImages
    from app.infrastructure.ocr.document_rapidocr import RapidOcrDocumentReader
    return ReadRegistration(RapidOcrDocumentReader(), OpenCvImages())


def _same(field: str, got: str | None, expected: str) -> bool:
    if got is None:
        return False
    if field == "brand":
        return got.upper().replace("-", "") == expected.upper().replace("-", "")
    if field == "color":       # so có dấu
        return got == expected
    return got.replace(" ", "") == expected.replace(" ", "")


@pytest.mark.parametrize("row", ROWS, ids=[r["file"] for r in ROWS])
def test_sample_never_auto_accepts_a_wrong_field(reader, row):
    from app.application.read_registration import RegistrationError

    data = (SAMPLES / row["file"]).read_bytes()
    expected = {"brand": row["brand"], "model_code": row["model_code"], "color": row["color"], "plate": row["plate"]}
    try:
        fields = reader.execute(data).fields
    except RegistrationError as error:
        assert not any(expected.values()), f"{row['file']}: {error.code} nhưng ảnh có dữ liệu"
        return
    for name, want in expected.items():
        got = getattr(fields, name)
        if not want:
            # Không mong đợi giá trị (mẫu trống / biển bị che): đọc ra gì cũng phải bị gắn cần xem lại.
            assert got.value is None or got.needs_review, f"{row['file']} {name}: {got.value!r} tự chấp nhận"
        else:
            ok = _same(name, got.value, want) or got.needs_review
            assert ok, f"{row['file']} {name}: đọc {got.value!r} (mong {want!r}) mà không gắn cần xem lại"


def test_readable_samples_get_most_fields_right(reader):
    """Ảnh rõ: đếm số trường đọc đúng (không tính trường không mong đợi giá trị) – phải ≥ 85 %."""
    right = total = 0
    for row in ROWS:
        expected = {"brand": row["brand"], "model_code": row["model_code"], "color": row["color"], "plate": row["plate"]}
        if not any(expected.values()):
            continue
        fields = reader.execute((SAMPLES / row["file"]).read_bytes()).fields
        for name, want in expected.items():
            if want:
                total += 1
                right += _same(name, getattr(fields, name).value, want)
    assert total and right / total >= 0.85, f"đúng {right}/{total}"


def test_strip_accents_keeps_length():
    assert strip_accents("Trắng Đen") == "Trang Den"
