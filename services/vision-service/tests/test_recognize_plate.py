from app.application.ports import Detection
from app.domain.plate import ConfidenceStatus
from app.domain.vehicle import VehicleType
from tests.fakes import CAR, recognizer


def test_clear_plate_is_accepted():
    r = recognizer([("51F-888.38", 0.95)]).execute(b"img")
    assert r.accepted and r.plate == "51F-888.38"
    assert r.vehicle_type is VehicleType.CAR and not r.used_fallback_region
    assert r.plate_image_jpeg == b"jpeg"


def test_low_confidence_reading_needs_review_instead_of_success():
    r = recognizer([("31F-888.38", 0.47)]).execute(b"img")
    assert not r.accepted and r.plate is None
    assert r.needs_review and r.plate_candidate == "31F-888.38" and r.error_code == "LOW_CONFIDENCE"


def test_unreadable_plate():
    r = recognizer([("HELLO", 0.9)]).execute(b"img")
    assert not r.accepted and r.error_code == "PLATE_NOT_READ" and not r.needs_review


def test_invalid_image():
    assert recognizer([]).execute(b"not-an-image").error_code == "INVALID_IMAGE"


def test_plate_outside_vehicle_is_ignored_and_fallback_downgrades_confidence():
    far_away = Detection((0, 0, 50, 20), 0.99)   # chữ trên biển quảng cáo, không thuộc chiếc xe
    r = recognizer([("51F-888.38", 0.95)], plates=(far_away,)).execute(b"img")
    assert r.used_fallback_region
    assert r.confidence_status is ConfidenceStatus.MEDIUM   # high → medium vì vùng biển chỉ là đoán


def test_fallback_with_mediocre_reading_is_not_auto_accepted():
    r = recognizer([("51F-888.38", 0.7)], plates=()).execute(b"img")
    assert r.used_fallback_region and not r.accepted and r.needs_review


def test_closeup_without_vehicle_uses_best_plate():
    r = recognizer([("30V-5759", 0.95)], vehicles=()).execute(b"img")
    assert r.accepted and r.vehicle_type is VehicleType.UNKNOWN


def test_detected_plate_ispadded_plate_box_before_ocr_but_stays_inside_image():
    from app.application.recognize_plate import PLATE_PADDING, padded_plate_box

    x1, y1, x2, y2 = padded_plate_box((100, 200, 300, 250), 1000, 600)
    assert (x1, x2) == (100 - 200 * PLATE_PADDING, 300 + 200 * PLATE_PADDING)
    assert (y1, y2) == (200 - 50 * PLATE_PADDING, 250 + 50 * PLATE_PADDING)
    assert padded_plate_box((0, 0, 1000, 600), 1000, 600) == (0, 0, 1000, 600)


def test_vehicle_type_comes_from_most_confident_vehicle():
    bike = Detection((100, 100, 900, 550), 0.95, VehicleType.MOTORBIKE)
    r = recognizer([("59X1", 0.95), ("123.45", 0.95)], vehicles=(CAR, bike)).execute(b"img")
    assert r.vehicle_type is VehicleType.MOTORBIKE


def test_plate_of_a_less_confident_vehicle_is_still_used():
    corner_car = Detection((0, 0, 60, 60), 0.9, VehicleType.CAR)        # xe khác ở góc ảnh, tự tin hơn
    close_car = Detection((100, 100, 400, 400), 0.4, VehicleType.CAR)   # chiếc xe chụp sát đầu
    plate = Detection((200, 300, 300, 330), 0.8)
    r = recognizer([("51G-999.99", 0.95)], vehicles=(corner_car, close_car), plates=(plate,)).execute(b"img")
    assert r.accepted and not r.used_fallback_region and r.plate == "51G-999.99"
