from app.application.ports import Detection
from app.domain.plate import ConfidenceStatus, TextSegment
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


def test_plate_outside_every_vehicle_is_read_but_never_auto_accepted():
    # Chụp sát đuôi xe: không nhận ra chính chiếc xe, chỉ thấy xe khác ở xa – hoặc đó là biển của xe khác.
    elsewhere = Detection((0, 0, 50, 20), 0.99)
    r = recognizer([("51F-888.38", 0.99)], plates=(elsewhere,)).execute(b"img")
    assert not r.accepted and r.needs_review and r.plate_candidate == "51F-888.38"
    assert r.vehicle_type is VehicleType.UNKNOWN and not r.used_fallback_region


def test_plate_sticking_out_of_the_vehicle_box_still_belongs_to_it():
    # Xe máy nhìn chéo từ phía sau: biển thò ra ngoài khung xe, hơn nửa biển vẫn nằm trong khung.
    bike = Detection((100, 0, 460, 350), 0.6, VehicleType.MOTORBIKE)
    r = recognizer([("29G1", 0.99), ("570.16", 0.99)], vehicles=(bike,), plates=(Detection((380, 5, 540, 120), 0.9),)).execute(b"img")
    assert r.accepted and r.plate == "29G1-570.16" and r.vehicle_type is VehicleType.MOTORBIKE
    mostly_outside = Detection((430, 5, 590, 120), 0.9)
    r = recognizer([("29G1", 0.99), ("570.16", 0.99)], vehicles=(bike,), plates=(mostly_outside,)).execute(b"img")
    assert not r.accepted and r.needs_review and r.vehicle_type is VehicleType.UNKNOWN


def test_guessed_plate_region_downgrades_confidence():
    r = recognizer([("51F-888.38", 0.95)], plates=()).execute(b"img")
    assert r.used_fallback_region
    assert r.confidence_status is ConfidenceStatus.MEDIUM   # high → medium vì vùng biển chỉ là đoán


def test_fallback_with_mediocre_reading_is_not_auto_accepted():
    r = recognizer([("51F-888.38", 0.7)], plates=()).execute(b"img")
    assert r.used_fallback_region and not r.accepted and r.needs_review


def test_closeup_without_vehicle_uses_best_plate():
    r = recognizer([("30V-5759", 0.95)], vehicles=()).execute(b"img")
    assert r.accepted and r.vehicle_type is VehicleType.UNKNOWN


def test_detected_plate_is_padded_before_ocr_but_stays_inside_image():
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


def test_clearest_plate_wins_when_a_car_behind_also_shows_its_plate():
    behind = Detection((0, 0, 200, 200), 0.9, VehicleType.MOTORBIKE)        # xe phía sau, thấy rõ cả thân
    faint_plate = Detection((50, 150, 90, 165), 0.3)
    at_gate = Detection((250, 100, 950, 580), 0.4, VehicleType.CAR)     # xe ở cổng, chụp sát nên kém tự tin
    clear_plate = Detection((500, 450, 700, 500), 0.9)
    r = recognizer([("30A-016.70", 0.95)], vehicles=(behind, at_gate), plates=(clear_plate, faint_plate)).execute(b"img")
    assert r.accepted and r.vehicle_type is VehicleType.CAR


class _ReaderByCropWidth:
    """Đọc ra chữ khác nhau tuỳ khung cắt: biển chính (rộng 260 sau khi nới, 244 / 228 khi cắt hẹp) và biển còn lại."""

    def __init__(self, main: str, others: dict[int, tuple[str, float]]):
        self.main, self.others = main, others

    def read(self, plate_image):
        return [TextSegment(*self.others.get(plate_image.width, (self.main, 0.95)))]


def _with_second_plate(second: Detection, second_text: str, confidence: float = 0.95):
    from app.application.recognize_plate import RecognizePlate
    from tests.fakes import PLATE_ON_CAR, FakeDetector, FakeImages

    width = round((second.box[2] - second.box[0]) * 1.3)   # khung YOLO được nới 15 % mỗi bên
    reader = _ReaderByCropWidth("51F-888.38", {width: (second_text, confidence)})
    return RecognizePlate(FakeDetector([CAR]), FakeDetector([PLATE_ON_CAR, second]), reader, FakeImages()).execute(b"img")


SAME_SIZE_ELSEWHERE = Detection((150, 200, 330, 250), 0.7)


def test_another_clear_plate_with_a_different_number_needs_staff():
    r = _with_second_plate(SAME_SIZE_ELSEWHERE, "30G-976.07")
    assert not r.accepted and r.error_code == "MULTIPLE_PLATES" and r.plate_candidate == "51F-888.38"


def test_false_plate_boxes_that_do_not_read_as_a_plate_are_ignored():
    r = _with_second_plate(SAME_SIZE_ELSEWHERE, "HELLO")                # lưới tản nhiệt, mã QR...
    assert r.accepted and r.plate == "51F-888.38"
    assert _with_second_plate(SAME_SIZE_ELSEWHERE, "77S-8498", confidence=0.01).accepted   # "biển" đọc bừa


def test_same_number_twice_or_a_small_plate_behind_is_not_a_conflict():
    assert _with_second_plate(SAME_SIZE_ELSEWHERE, "51F-888.38").accepted
    assert _with_second_plate(Detection((150, 200, 230, 230), 0.5), "30G-976.07").accepted   # < 50 % diện tích
