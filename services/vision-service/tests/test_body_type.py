"""Kiểu thân ô tô (Sedan / SUV / ...): chỉ phân loại ô tô con, không chắc thì trả null – dùng bản giả, không nạp model."""
import base64

import pytest
from fastapi.testclient import TestClient

from app.api.server import create_app
from app.application.ports import Detection
from app.core.config import Settings
from app.domain.spot import Spot
from app.domain.vehicle import BodyType, VehicleType
from tests.fakes import FakeBodyTypes, recognizer
from tests.test_spots import CAR_IN_SPOT, SQUARE, analyzer

MOTORBIKE = Detection((100, 100, 900, 550), 0.9, VehicleType.MOTORBIKE)


def test_car_gets_a_body_type_from_its_own_crop():
    body = FakeBodyTypes(BodyType.SUV, 0.9)
    r = recognizer([("51F-888.38", 0.95)], body_types=body).execute(b"img")
    assert r.body_type is BodyType.SUV
    assert (body.seen[0].width, body.seen[0].height) == (800, 450)        # cắt đúng khung xe, không phải cả ảnh


@pytest.mark.parametrize("vehicles, confidence", [((MOTORBIKE,), 0.9), ((), 0.9), (None, 0.3)])
def test_no_body_type_for_non_cars_closeups_or_unsure_model(vehicles, confidence):
    kwargs = {"vehicles": vehicles} if vehicles is not None else {}
    r = recognizer([("51F-888.38", 0.95)], body_types=FakeBodyTypes(BodyType.SEDAN, confidence), **kwargs).execute(b"img")
    assert r.body_type is None and r.plate_candidate == "51F-888.38"


def test_body_type_is_reported_even_when_the_plate_is_unreadable():
    r = recognizer([], body_types=FakeBodyTypes(BodyType.PICKUP)).execute(b"img")
    assert r.error_code == "PLATE_NOT_READ" and r.body_type is BodyType.PICKUP


def test_without_a_model_everything_still_works():
    assert recognizer([("51F-888.38", 0.95)]).execute(b"img").body_type is None


def test_spots_report_the_body_type_of_the_parked_car():
    a = analyzer(vehicles=(CAR_IN_SPOT,))
    a._body_types = FakeBodyTypes(BodyType.HATCHBACK)
    assert a.execute(b"img", [Spot("B7", SQUARE)]).spots[0].body_type is BodyType.HATCHBACK


def test_api_exposes_body_type():
    app = create_app(recognizer([("51F-888.38", 0.95)], body_types=FakeBodyTypes(BodyType.VAN)), Settings(api_key=""))
    r = TestClient(app).post("/api/v1/plates/recognize", json={"image": base64.b64encode(b"img").decode()})
    assert r.json()["data"]["bodyType"] == "Van"
