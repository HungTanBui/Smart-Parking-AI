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


# ───────────────────────── harness đánh giá (không cần model OCR) ─────────────────────────

def _fake_reader(by_data):
    """by_data: nội dung file → {field: (value, confidence, needs_review)}; bộ đọc giả trả đúng như đã định."""
    from types import SimpleNamespace

    from app.domain.registration import FieldReading, RegistrationFields

    class FakeReader:
        def execute(self, data):
            return SimpleNamespace(fields=RegistrationFields(
                **{name: FieldReading(*answer) for name, answer in by_data[data].items()}))

    return FakeReader()


def test_eval_classifies_each_field_and_renders_summary(tmp_path):
    from training.registration import eval_registration as ev

    data = tmp_path / "set"
    (data / "images").mkdir(parents=True)
    (data / "images" / "000001.jpg").write_bytes(b"right but flagged")
    (data / "images" / "000002.jpg").write_bytes(b"wrong and accepted")
    (data / "labels.csv").write_text(
        "file,brand,model_code,color,plate\n"
        "000001.jpg,TOYOTA,QKR77HE4,Trắng,51F-123.45\n"
        "000002.jpg,TOYOTA,330I,Trắng,51F-123.45\n", encoding="utf-8")

    common = {"brand": ("Toyota", 0.95, False), "color": ("Trắng", 0.9, False), "plate": ("51F-123.45", 0.95, False)}
    reader = _fake_reader({b"right but flagged": {**common, "model_code": ("QKR77HE4", 0.9, True)},
                           b"wrong and accepted": {**common, "model_code": ("3301", 0.95, False)}})
    runs, warnings = ev.evaluate(reader, data, progress=False)
    assert not warnings and len(runs) == 2
    by_file = {run.file: {row.field: row.klass for row in run.rows} for run in runs}
    assert by_file["images/000001.jpg"]["model_code"] == "right_flagged"
    assert by_file["images/000001.jpg"]["plate"] == "right_ok"
    assert by_file["images/000002.jpg"]["model_code"] == "wrong_ok"

    summary = ev.render_summary([(data, runs, warnings)])
    assert "Số loại tự chấp nhận nhưng SAI – 1" in summary and "`3301` (mong `330I`" in summary
    assert "Số loại đọc đúng nhưng bị gắn cờ – 1" in summary and "`QKR77HE4` (mong `QKR77HE4`" in summary


def test_eval_blank_labels_and_image_next_to_csv(tmp_path):
    """Bộ ảnh thật: ảnh nằm cạnh labels.csv; nhãn rỗng → none_ok / value_flagged."""
    from training.registration import eval_registration as ev

    (tmp_path / "blank.jpg").write_bytes(b"x")
    (tmp_path / "card.jpg").write_bytes(b"x")
    (tmp_path / "labels.csv").write_text(
        "file,brand,model_code,color,plate\n"
        "blank.jpg,,,,\n"
        "card.jpg,,,,51F-123.45\n", encoding="utf-8")

    reader = _fake_reader({b"x": {"brand": (None, 0.0, True), "model_code": ("XC90", 0.95, False),
                                  "color": (None, 0.0, True), "plate": (None, 0.0, True)}})
    runs, _ = ev.evaluate(reader, tmp_path, progress=False)
    assert [run.file for run in runs] == ["blank.jpg", "card.jpg"]
    blank = {row.field: row.klass for row in runs[0].rows}
    assert blank == {"plate": "none_ok", "brand": "none_ok", "model_code": "value_returned", "color": "none_ok"}
    assert {row.field: row.klass for row in runs[1].rows}["plate"] == "empty"


def test_eval_same_tolerances_as_integration_test():
    from training.registration.eval_registration import _same
    assert _same("brand", "MERCEDESBENZ", "Mercedes-Benz")          # nhãn hiệu: bỏ "-", không phân biệt hoa thường
    assert _same("plate", "51F123.45", "51F-123.45") is False       # biển số: dấu "-" phải giữ
    assert _same("model_code", "VF E34", "VFE34")                   # số loại: bỏ khoảng trắng
    assert _same("color", "Trang", "Trắng") is False                # màu sơn: so có dấu
    assert _same("model_code", None, "CX-5") is False
