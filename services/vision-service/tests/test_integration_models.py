"""Integration: API + model THẬT (YOLO tìm xe / tìm biển + bộ đọc chữ) trên ảnh trong eval/images.

Chạy cùng `pytest` (~10 s nạp model). Tự bỏ qua khi máy chưa cài thư viện ML hoặc thiếu file model.
"""
import base64
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from app.core.config import SERVICE_ROOT, Settings

pytestmark = pytest.mark.integration
IMAGES = SERVICE_ROOT / "eval" / "images"


@pytest.fixture(scope="module")
def api():
    pytest.importorskip("ultralytics")
    pytest.importorskip("onnxruntime")
    settings = Settings(api_key="")
    for model in (settings.vehicle_model, settings.plate_model, settings.ocr_model):
        if not Path(model).is_file():
            pytest.skip(f"thiếu model {model}")
    from app.api.server import create_app
    from app.main import build_recognizer

    return TestClient(create_app(build_recognizer(settings), settings))


def post(api, name: str):
    image = base64.b64encode((IMAGES / name).read_bytes()).decode()
    return api.post("/api/v1/plates/recognize", json={"image": image})


@pytest.mark.parametrize("name, plate", [("lamborghini_51F88838.jpeg", "51F-888.38"),
                                         ("bmw_51G99999.jpg", "51G-999.99"),     # xe tự tin nhất là xe khác ở góc ảnh
                                         ("camry_30V5759.png", "30V-5759")])
def test_clear_plates_are_read_end_to_end(api, name, plate):
    r = post(api, name)
    data = r.json()["data"]
    assert r.status_code in (200, 422)
    assert (data["plate"] or data["plateCandidate"]) == plate
    assert data["vehicleType"] == "Car" and data["croppedImage"].startswith("data:image/jpeg;base64,")


def test_two_line_plate_is_read_end_to_end(api):
    data = post(api, "corolla_blue_2line_29A06131.jpg").json()["data"]
    assert (data["plate"] or data["plateCandidate"]) == "29A-061.31"


def test_wrong_reading_is_never_auto_accepted_on_eval_images(api):
    import csv

    for row in csv.DictReader(open(SERVICE_ROOT / "eval" / "labels.csv", encoding="utf-8")):
        r = post(api, row["file"])
        if r.status_code == 200:
            assert r.json()["data"]["plate"] == row["expected_plate"], row["file"]


def test_car_body_type_is_reported_end_to_end(api):
    pytest.importorskip("onnxruntime")
    if not Settings().body_type_model.is_file():
        pytest.skip("thiếu model kiểu thân xe")
    assert post(api, "camry_30V5759.png").json()["data"]["bodyType"] == "Sedan"
