"""Cà vẹt giả: sinh ảnh + labels.csv và mọi biển số trong nhãn phải qua được parse_plate."""
import csv
from pathlib import Path

import pytest
from PIL import Image

from app.domain.plate import TextSegment, parse_plate

pytest.importorskip("cv2")

from training.registration.synth import LABEL_FIELDS, LAYOUTS, generate  # noqa: E402


@pytest.fixture(scope="module")
def generated(tmp_path_factory):
    out = tmp_path_factory.mktemp("registration-synth")
    rows = generate(out, count=5, seed=7)
    return out, rows


def test_writes_images_and_csv(generated):
    out, rows = generated
    with (out / "labels.csv").open(encoding="utf-8", newline="") as fh:
        reader = csv.DictReader(fh)
        assert reader.fieldnames == list(LABEL_FIELDS)
        csv_rows = list(reader)

    assert len(rows) == len(csv_rows) == 5
    files = sorted(p.name for p in (out / "images").glob("*.jpg"))
    assert files == [f"{i:06d}.jpg" for i in range(1, 6)]
    assert [r["file"] for r in csv_rows] == files

    for row in csv_rows:
        image = Image.open(out / "images" / row["file"])
        assert image.format == "JPEG" and image.size[0] > 500
        assert row["brand"] and row["model_code"] and row["color"]
        assert row["layout"] in LAYOUTS


def test_every_plate_passes_parse_plate(generated):
    _, rows = generated
    for row in rows:
        reading = parse_plate([TextSegment(row["plate"], 0.95)])
        assert reading.success, (row["plate"], reading.error_code)
        assert reading.formatted_plate == row["plate"]
        assert reading.confidence_status.value == "high"


def test_same_seed_is_reproducible(tmp_path):
    first = generate(tmp_path / "a", count=2, seed=11)
    second = generate(tmp_path / "b", count=2, seed=11)
    assert first == second
