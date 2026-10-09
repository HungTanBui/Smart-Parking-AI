"""Ô đỗ: hình học, luật đúng / sai chỗ, use case AnalyzeSpots và API – dùng bản giả, không nạp model."""
import base64

from fastapi.testclient import TestClient

from app.api.server import create_app
from app.application.analyze_spots import AnalyzeSpots, assign
from app.application.ports import Detection
from app.core.config import Settings
from app.domain.plate import TextSegment
from app.domain.spot import Spot, SpotStatus, coverage, judge, point_in_polygon, polygon_area
from app.domain.vehicle import VehicleType
from tests.fakes import FakeDetector, FakeImages, FakeReader, recognizer

SQUARE = ((100.0, 100.0), (300.0, 100.0), (300.0, 300.0), (100.0, 300.0))
CAR_IN_SPOT = Detection((110, 120, 290, 310), 0.9, VehicleType.CAR)
PLATE_ON_CAR = Detection((170, 260, 230, 280), 0.8)


def test_polygon_geometry():
    assert polygon_area(SQUARE) == 40000
    assert point_in_polygon((200, 200), SQUARE) and not point_in_polygon((50, 200), SQUARE)
    assert coverage(SQUARE, (0, 0, 400, 400)) == 1.0
    assert abs(coverage(SQUARE, (200, 100, 400, 300)) - 0.5) < 1e-9
    assert coverage(SQUARE, (500, 500, 600, 600)) == 0.0


def test_verdicts():
    booked = Spot("A1", SQUARE, expected_plate="51F-888.38")
    assert judge(booked, False, None, None, False).status is SpotStatus.RESERVED_EMPTY
    assert judge(booked, True, VehicleType.CAR, "51F888.38", True).status is SpotStatus.OK
    wrong = judge(booked, True, VehicleType.CAR, "30A-123.45", True)
    assert wrong.status is SpotStatus.WRONG_VEHICLE and wrong.needs_review
    # Đọc chưa chắc → không kết luận đỗ sai, chỉ yêu cầu kiểm tra.
    assert judge(booked, True, VehicleType.CAR, "30A-123.45", False).status is SpotStatus.UNVERIFIED
    assert judge(Spot("A2", SQUARE), True, VehicleType.TRUCK, None, False).status is SpotStatus.WRONG_TYPE
    reserved = Spot("A3", SQUARE, reserved_only=True)
    assert judge(reserved, True, VehicleType.CAR, None, False).status is SpotStatus.UNEXPECTED
    assert judge(Spot("A4", SQUARE), True, VehicleType.CAR, None, False).status is SpotStatus.OK


def test_each_vehicle_takes_at_most_one_spot():
    left = Spot("L", ((0, 0), (100, 0), (100, 200), (0, 200)))
    right = Spot("R", ((100, 0), (200, 0), (200, 200), (100, 200)))
    car = Detection((10, 20, 120, 200), 0.9, VehicleType.CAR)        # phủ chủ yếu ô trái, lấn sang phải
    out = assign([left, right], [car])
    assert set(out) == {"L"}


def analyzer(segments=(("51F-888.38", 0.95),), vehicles=(CAR_IN_SPOT,), plates=(PLATE_ON_CAR,)):
    return AnalyzeSpots(FakeDetector(vehicles), FakeDetector(plates), FakeReader([TextSegment(*s) for s in segments]),
                        FakeImages())


def test_wrong_vehicle_is_detected_from_the_plate():
    spot = Spot("B7", SQUARE, expected_plate="30A-123.45")
    result = analyzer().execute(b"img", [spot]).spots[0]
    assert result.occupied and result.plate == "51F-888.38"
    assert result.verdict.status is SpotStatus.WRONG_VEHICLE


def test_empty_and_occupied_spots_without_bookings_skip_plate_reading():
    far = Spot("Z9", ((600, 600), (700, 600), (700, 700), (600, 700)))
    reader_never_used = analyzer(segments=())
    results = reader_never_used.execute(b"img", [Spot("B7", SQUARE), far]).spots
    assert [(r.spot_id, r.occupied, r.verdict.status) for r in results] == [
        ("B7", True, SpotStatus.OK), ("Z9", False, SpotStatus.EMPTY)]
    assert results[0].plate is None


def test_invalid_image():
    assert analyzer().execute(b"not-an-image", [Spot("B7", SQUARE)]).error_code == "INVALID_IMAGE"


def client():
    return TestClient(create_app(recognizer([("51F-888.38", 0.95)]), Settings(api_key=""), analyzer()),
                      raise_server_exceptions=False)


def test_spots_api():
    body = {"image": base64.b64encode(b"img").decode(),
            "spots": [{"spotId": "B7", "polygon": [[100, 100], [300, 100], [300, 300], [100, 300]],
                       "expectedPlate": "30A-123.45"}]}
    r = client().post("/api/v1/spots/analyze", json=body)
    assert r.status_code == 200
    spot = r.json()["data"]["spots"][0]
    assert spot["status"] == "WrongVehicle" and spot["needsReview"] is True and spot["plate"] == "51F-888.38"


def test_spots_api_rejects_bad_polygon_and_vehicle_type():
    bad = {"image": "aW1n", "spots": [{"spotId": "B7", "polygon": [[1, 2], [3, 4]]}]}
    assert client().post("/api/v1/spots/analyze", json=bad).status_code == 400
    bad_type = {"image": "aW1n", "spots": [{"spotId": "B7", "polygon": [[0, 0], [1, 0], [1, 1]],
                                            "allowedVehicleTypes": ["Tank"]}]}
    assert client().post("/api/v1/spots/analyze", json=bad_type).json()["errorCode"] == "INVALID_REQUEST"


def test_trucks_and_buses_are_cars_for_the_legacy_frontend():
    assert [t.legacy_id for t in VehicleType] == [2, 1, 2, 2, 1]   # Car, Motorbike, Truck, Bus, Unknown
