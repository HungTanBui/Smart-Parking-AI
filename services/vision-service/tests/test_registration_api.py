"""API đọc cà vẹt + use case, dùng bộ đọc chữ giả (không nạp model, không có ảnh thật)."""
import base64
from dataclasses import dataclass

import pytest
from fastapi.testclient import TestClient

from app.api import examples as ex
from app.api.schemas import ApiResponse, RegistrationResult
from app.api.server import MESSAGES, create_app
from app.application.read_registration import (BRAND_ALLOWLIST, COLOR_ALLOWLIST, MODEL_CODE_ALLOWLIST,
                                               INVALID_IMAGE, REGISTRATION_UNREADABLE, ReadRegistration,
                                               RegistrationError)
from app.core.config import Settings
from app.domain.registration import CharBox, TextBox, clean_model_code, extract_fields
from tests.fakes import recognizer
from tests.registration_samples import blank_template, honda_motorbike_card, hyundai_card, tb

UNREADABLE_MESSAGE = "Không đọc được giấy đăng ký xe – chụp rõ, đủ sáng, thẳng mặt sau rồi thử lại."
URL = "/api/v1/registrations/read"


def b64(data: bytes) -> str:
    return base64.b64encode(data).decode()


@dataclass
class Pic:
    width: int
    height: int
    turns: int = 0


class DocImages:
    """ImageProcessor giả cho use case đọc cà vẹt: ảnh chỉ có kích thước + số lần xoay."""

    def decode(self, data):
        if not data or data == b"not-an-image":
            return None
        return Pic(400, 250) if data == b"small" else (Pic(600, 380) if data == b"medium" else Pic(1600, 1000))

    def size(self, image):
        return image.width, image.height

    def upscale(self, image, factor):
        return Pic(image.width * factor, image.height * factor, image.turns)

    def rotate(self, image, quarter_turns):
        return Pic(image.width, image.height, (image.turns + quarter_turns) % 4)


class FakeDocReader:
    """read() trả ô chữ theo số lần xoay của ảnh; read_region() trả `region` cố định và ghi lại lời gọi;
    read_region_variants() trả 3 biến thể từ `variants` hoặc `region` (hoặc ô chữ khớp vùng trong thẻ)."""

    def __init__(self, boxes=None, by_turns=None, region=(), variants=None):
        self.by_turns = by_turns if by_turns is not None else {0: list(boxes or [])}
        self.region = list(region)
        self.variants = [list(v) for v in variants] if variants is not None else None
        self.reads: list[tuple[int, int, int]] = []
        self.region_calls: list[tuple] = []
        self.variant_calls: list[tuple] = []

    def read(self, image):
        self.reads.append((image.width, image.height, image.turns))
        return list(self.by_turns.get(image.turns, []))

    def read_region(self, image, box, allowlist):
        self.region_calls.append((box, allowlist))
        return list(self.region)

    def read_region_variants(self, image, box, allowlist):
        self.variant_calls.append((box, allowlist))
        if self.variants is not None:
            return [list(v) for v in self.variants]
        if self.region:
            return [list(self.region), list(self.region), list(self.region)]
        matching = []
        for b in self.by_turns.get(image.turns, []):
            if not (b.box[2] < box[0] or b.box[0] > box[2] or b.box[3] < box[1] or b.box[1] > box[3]):
                val = b.text.rsplit(":", 1)[-1].strip()
                if allowlist == MODEL_CODE_ALLOWLIST:
                    val = clean_model_code(val)
                if val:
                    matching.append(TextBox(val, box, b.confidence))
        if matching:
            return [list(matching), list(matching), list(matching)]
        return [[], [], []]


def use_case(reader) -> ReadRegistration:
    return ReadRegistration(reader, DocImages())


def client(reader, api_key="") -> TestClient:
    settings = Settings(api_key=api_key, max_upload_mb=1.0)
    app = create_app(recognizer([]), settings, registrations=use_case(reader))
    return TestClient(app, raise_server_exceptions=False)


def post(c, data=b"card", **headers):
    return c.post(URL, json={"image": b64(data)}, headers=headers)


# ── API ────────────────────────────────────────────────────────────────────────────────────────────────────

def test_read_returns_exactly_the_contract_shape():
    r = post(client(FakeDocReader(hyundai_card())))
    assert r.status_code == 200
    body = r.json()
    assert set(body) == {"success", "message", "errorCode", "data", "timestamp"}
    assert body["success"] is True and body["errorCode"] is None and body["message"] == ex.REGISTRATION_MESSAGE
    data = body["data"]
    assert set(data) == {"plate", "brand", "modelCode", "color", "fields"}
    assert (data["plate"], data["brand"], data["modelCode"], data["color"]) == ("71F-000.76", "Hyundai", "SOLATI",
                                                                               "Bạc")
    assert set(data["fields"]) == {"plate", "brand", "modelCode", "color"}
    for info in data["fields"].values():
        assert set(info) == {"confidence", "needsReview"}
        assert 0 < info["confidence"] <= 1 and info["needsReview"] is False


def test_data_url_and_motorbike_card():
    c = client(FakeDocReader(honda_motorbike_card()))
    r = c.post(URL, json={"image": "data:image/jpeg;base64," + b64(b"card")})
    data = r.json()["data"]
    assert r.status_code == 200
    assert (data["plate"], data["brand"], data["modelCode"], data["color"]) == ("59H2-204.88", "Honda", "PCX", "Xanh")


def test_unreadable_value_is_null_with_needs_review():
    boxes = [tb("Nhan hieu (Brand): ISUZU", 60, 120, 400), tb("(N\" plate)", 60, 300, 120, 28),
             tb("S0H-", 60, 340, 150, 70, 0.6)]
    data = post(client(FakeDocReader(boxes))).json()["data"]
    assert data["brand"] == "Isuzu" and data["plate"] is None
    assert data["fields"]["plate"] == {"confidence": 0.0, "needsReview": True}


@pytest.mark.parametrize("boxes", [[], blank_template(), [tb("Cong hoa xa hoi chu nghia Viet Nam", 60, 20, 500)]])
def test_nothing_readable_is_400(boxes):
    r = post(client(FakeDocReader(boxes)))
    body = r.json()
    assert r.status_code == 400 and body["success"] is False and body["data"] is None
    assert body["errorCode"] == "REGISTRATION_UNREADABLE" and body["message"] == UNREADABLE_MESSAGE


@pytest.mark.parametrize("payload, code", [
    ({"image": b64(b"not-an-image")}, "INVALID_IMAGE"),
    ({"image": ""}, "INVALID_IMAGE"),
    ({}, "INVALID_REQUEST"),
    ({"image": 5}, "INVALID_REQUEST"),
])
def test_bad_requests_are_400(payload, code):
    r = client(FakeDocReader(hyundai_card())).post(URL, json=payload)
    assert r.status_code == 400 and r.json()["errorCode"] == code and r.json()["data"] is None


def test_requires_the_api_key():
    c = client(FakeDocReader(hyundai_card()), api_key="bi-mat")
    assert post(c).status_code == 401
    assert post(c, **{"X-Api-Key": "sai"}).status_code == 401
    assert post(c, **{"X-Api-Key": "bi-mat"}).status_code == 200


def test_route_is_off_when_the_reader_is_not_available():
    app = TestClient(create_app(recognizer([]), Settings(api_key="")))
    assert app.post(URL, json={"image": "x"}).status_code == 404


def test_values_are_not_logged(caplog):
    c = client(FakeDocReader(hyundai_card()))
    caplog.clear()
    with caplog.at_level("DEBUG"):
        post(c)
    text = " ".join(rec.getMessage() for rec in caplog.records)
    assert "71F" not in text and "Hyundai" not in text and "SOLATI" not in text


def test_swagger_documents_the_endpoint_with_only_the_known_statuses():
    spec = client(FakeDocReader(hyundai_card())).get("/openapi.json").json()
    operation = spec["paths"][URL]["post"]
    assert operation["tags"] == ["Registrations"]
    assert set(operation["responses"]) == {"200", "400", "401", "500"}
    assert set(operation["responses"]["200"]["content"]["application/json"]["examples"]) == {
        "car", "plate_blurred", "needs_review"}


def test_swagger_examples_match_the_schema():
    for example in ex.REGISTRATION_200["content"]["application/json"]["examples"].values():
        ApiResponse[RegistrationResult].model_validate(example["value"])
        data = example["value"]["data"]
        for name in ("plate", "brand", "modelCode", "color"):
            assert (data[name] is None) <= data["fields"][name]["needsReview"]      # null → luôn cần xem lại
    for example in ex.REGISTRATION_400["content"]["application/json"]["examples"].values():
        ApiResponse[dict].model_validate(example["value"])
        assert example["value"]["errorCode"] in set(MESSAGES) | {"INVALID_REQUEST"}
    assert MESSAGES["REGISTRATION_UNREADABLE"] == UNREADABLE_MESSAGE


# ── Use case ───────────────────────────────────────────────────────────────────────────────────────────────

def test_invalid_image_raises_a_typed_error():
    with pytest.raises(RegistrationError) as error:
        use_case(FakeDocReader(hyundai_card())).execute(b"not-an-image")
    assert error.value.code == INVALID_IMAGE


def test_no_value_at_all_raises_unreadable():
    with pytest.raises(RegistrationError) as error:
        use_case(FakeDocReader(blank_template())).execute(b"card")
    assert error.value.code == REGISTRATION_UNREADABLE


def test_small_image_is_enlarged_and_read_once_when_anchors_are_found():
    reader = FakeDocReader(hyundai_card())
    reading = use_case(reader).execute(b"small")
    assert reader.reads == [(800, 500, 0)] and reading.rotation == 0
    assert reading.fields.found == 4


def test_large_image_is_not_enlarged():
    reader = FakeDocReader(hyundai_card())
    use_case(reader).execute(b"card")
    assert reader.reads == [(1600, 1000, 0)]


def test_usual_phone_photo_is_not_enlarged():
    """Ảnh 550–800 px: phóng to làm RapidOCR đọc kém hơn và chậm gấp đôi → giữ nguyên."""
    reader = FakeDocReader(hyundai_card())
    use_case(reader).execute(b"medium")
    assert reader.reads == [(600, 380, 0)]


def test_rotated_card_is_found_by_trying_the_other_orientations():
    reader = FakeDocReader(by_turns={1: hyundai_card()})
    reading = use_case(reader).execute(b"card")
    assert [turns for _, _, turns in reader.reads] == [0, 1, 2, 3]
    assert reading.rotation == 1 and reading.fields.brand.value == "Hyundai"


def test_upside_down_card_keeps_the_best_orientation():
    reader = FakeDocReader(by_turns={2: honda_motorbike_card(), 3: [tb("Mau son (Color): Den", 60, 100)]})
    reading = use_case(reader).execute(b"card")
    assert reading.rotation == 2 and reading.fields.model_code.value == "PCX"


def test_model_code_is_re_read_from_the_value_crop_and_the_better_reading_wins():
    boxes = [tb("i(Model code):QKRTTHEA", 60, 160, 400, 30, 0.5)]
    region = [TextBox("QKR77HE4", (0, 0, 300, 60), 0.9)]
    reader = FakeDocReader(boxes, region=region)
    reading = use_case(reader).execute(b"card")
    assert reading.fields.model_code.value == "QKR77HE4"
    assert reading.fields.model_code.needs_review is True      # hai lần đọc khác nhau → người dùng xem lại
    # C3 Rule 4: Số loại xe gọi read_region_variants thay vì read_region.
    box, allowlist = reader.variant_calls[0]
    assert 60 <= box[0] and box[2] == 460 and box[1] == 160 and box[3] == 190     # chỉ phần giá trị trong ô
    assert set("0123456789") <= set(allowlist) and ":" not in allowlist


def test_plate_re_read_that_agrees_removes_the_doubt():
    boxes = [tb("Bien so dang ky (N° plate)", 60, 300, 330), tb("71F-00O.76", 60, 340, 260, 60, 0.9)]
    region = [TextBox("71F-000.76", (0, 0, 780, 180), 0.92)]
    reader = FakeDocReader(boxes, region=region)
    reading = use_case(reader).execute(b"card")
    assert reading.fields.plate.value == "71F-000.76" and reading.fields.plate.needs_review is False
    assert reading.fields.plate.confidence == 0.92
    assert len(reader.region_calls) == 1


def test_blurred_plate_region_is_re_read_and_can_be_recovered():
    boxes = [tb("Nhan hieu (Brand): ISUZU", 60, 120, 400), tb("(N\" plate)", 60, 300, 120, 28),
             tb("S0H-", 60, 340, 150, 70, 0.6)]
    reader = FakeDocReader(boxes, region=[TextBox("50H-012.34", (0, 0, 450, 210), 0.8)])
    reading = use_case(reader).execute(b"card")
    assert reading.fields.plate.value == "50H-012.34"
    assert reader.region_calls and reader.region_calls[0][0][1] <= 340


def test_failed_re_read_keeps_the_first_reading():
    boxes = [tb("Bien so dang ky (N° plate)", 60, 300, 330), tb("71F-000.76", 60, 340, 260, 60, 0.93)]
    reading = use_case(FakeDocReader(boxes, region=[TextBox("???", (0, 0, 10, 10), 0.2)])).execute(b"card")
    assert reading.fields.plate.value == "71F-000.76" and reading.fields.plate.confidence == 0.93


class ReaderWithoutVariants:
    """Bộ đọc chỉ hỗ trợ read_region, không có read_region_variants."""

    def __init__(self, boxes=None, region=()):
        self.boxes = list(boxes or [])
        self.region = list(region)
        self.region_calls: list[tuple] = []

    def read(self, image):
        return list(self.boxes)

    def read_region(self, image, box, allowlist):
        self.region_calls.append((box, allowlist))
        return list(self.region)


def test_reader_without_read_region_variants_falls_back_to_read_region():
    """Bộ đọc không có read_region_variants thì lùi về dùng read_region + merge_readings."""
    boxes = [tb("i(Model code):QKRTTHEA", 60, 160, 400, 30, 0.5)]
    region = [TextBox("QKR77HE4", (0, 0, 300, 60), 0.9)]
    reader = ReaderWithoutVariants(boxes, region=region)
    reading = use_case(reader).execute(b"card")
    assert reading.fields.model_code.value == "QKR77HE4"
    assert reading.fields.model_code.needs_review is True
    assert len(reader.region_calls) == 1
    assert reader.region_calls[0][0][2] == 460


def test_confident_but_doubtful_model_code_is_flagged_for_review():
    """Mọi lần đọc cùng ra "CR.V" (số loại Honda dùng "-") → bỏ phiếu không phát hiện được, use case vẫn gắn cờ."""
    boxes = [tb("Nhan hieu (Brand): HONDA", 60, 120, 400, 30, 0.95),
             tb("So loai (Model code): CR.V", 60, 160, 400, 30, 0.95)]
    reading = use_case(FakeDocReader(boxes)).execute(b"card")
    assert reading.fields.brand.value == "Honda"
    assert reading.fields.model_code.value == "CR.V"
    assert reading.fields.model_code.needs_review is True


def test_use_case_voting_model_code_unflags_confident_match():
    """Use case bỏ phiếu số loại xe: 2/3 biến thể đồng thuận với first và tự tin → không gắn cờ."""
    boxes = [tb("So loai (Model code): CR-V", 60, 160, 400, 30, 0.85)]
    variants = [
        [TextBox("CR-V", (220, 160, 420, 190), 0.92)],
        [TextBox("CR-V", (220, 160, 420, 190), 0.90)],
        [TextBox("RV", (260, 160, 420, 190), 0.99)],  # bị cắt cụt, bỏ qua
    ]
    reader = FakeDocReader(boxes, variants=variants)
    reading = use_case(reader).execute(b"card")
    assert reading.fields.model_code.value == "CR-V"
    assert reading.fields.model_code.needs_review is False
    assert reading.fields.model_code.confidence == 0.92
    assert len(reader.variant_calls) == 1


@pytest.mark.parametrize("field, label, raw, variants, expected, review", [
    ("brand", "Brand", "IOYOTA", ["TOYOTA", "TOYOTA", "T0YOTA"], "Toyota", False),
    ("brand", "Brand", "TH\\(O", ["THACO", "THACO", "THACO"], "Thaco", False),
    ("brand", "Brand", "Toyota", ["Toyota", "Honda", "Honda"], "Toyota", True),
    ("brand", "Brand", "MAYBACH", ["MAYBACH"] * 3, "Maybach", True),
    ("color", "Color", "Tráng Đen", ["Trắng Đen", "Trang Den", "Tráng Đen"], "Trắng Đen", False),
    ("color", "Color", "Bc", ["Bạc", "Bac"], "Bạc", False),
])
def test_api_votes_on_snapped_brand_and_color(field, label, raw, variants, expected, review):
    # Exact character boxes ensure only the value is passed to the region reader.
    prefix = f"({label}): "
    chars = [CharBox(ch, (10 + i * 5, 100, 15 + i * 5, 120), 0.95)
             for i, ch in enumerate(prefix.replace(" ", ""))]
    value_chars = [CharBox(ch, (100 + i * 10, 100, 110 + i * 10, 120), 0.2)
                   for i, ch in enumerate(raw.replace(" ", ""))]
    boxes = [TextBox(prefix + raw, (10, 100, 300, 120), 0.95, tuple(chars + value_chars))]
    reader = FakeDocReader(boxes, variants=[[tb(text, 100, 100, conf=0.3)] for text in variants])
    response = post(client(reader))
    assert response.status_code == 200
    data = response.json()["data"]
    assert data[field] == expected and data["fields"][field]["needsReview"] is review
    assert reader.variant_calls == [((100, 100, value_chars[-1].box[2], 120),
                                     BRAND_ALLOWLIST if field == "brand" else COLOR_ALLOWLIST)]
    assert reader.region_calls == []
    assert set(BRAND_ALLOWLIST) == set("ABCDEFGHIJKLMNOPQRSTUVWXYZ -")
    assert COLOR_ALLOWLIST == ""


def test_reader_without_variants_keeps_original_brand_and_color_behavior():
    boxes = [tb("(Brand): IOYOTA", 60, 120, conf=0.2), tb("(Color): Bc", 60, 180, conf=0.2)]
    reader = ReaderWithoutVariants(boxes, region=[tb("TOYOTA", 0, 0)])
    expected = extract_fields(boxes)
    actual = use_case(reader).execute(b"card").fields
    assert actual.brand == expected.brand and actual.color == expected.color
    assert actual.brand.needs_review and actual.color.needs_review
    assert reader.region_calls == []


@pytest.mark.parametrize("allowlist, expected", [("", "Trắng Đen - Bạc"), (BRAND_ALLOWLIST, "TRNG EN - BC")])
def test_rapidocr_empty_allowlist_preserves_vietnamese_in_every_variant(allowlist, expected):
    import threading
    from types import SimpleNamespace

    import numpy as np

    from app.infrastructure.ocr.document_rapidocr import RapidOcrDocumentReader

    reader = RapidOcrDocumentReader.__new__(RapidOcrDocumentReader)
    calls = []

    def engine(image, **kwargs):
        calls.append(kwargs)
        return SimpleNamespace(txts=[" Trắng Đen - Bạc "], scores=[0.9])

    reader._engine = engine
    reader._lock = threading.Lock()
    variants = reader.read_region_variants(np.zeros((60, 180, 3), dtype=np.uint8), (10, 10, 160, 40), allowlist)
    assert [[box.text for box in boxes] for boxes in variants] == [[expected]] * 3
    assert len(calls) == 3 and all(call["use_det"] is False for call in calls)
