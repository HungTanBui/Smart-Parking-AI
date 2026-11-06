"""Đọc cà vẹt – luật domain thuần (không model, không ảnh): nhãn song ngữ, nhiễu OCR, từ vựng hãng xe / màu, biển số."""
import pytest

from app.domain.registration import (FieldReading, TextBox, clean_model_code, extract_fields, fold, merge_readings,
                                     model_code_from_region, plate_from_region, read_brand, read_color, strip_accents)
from tests.registration_samples import blank_template, honda_motorbike_card, hyundai_card, tb


def values(fields):
    return fields.plate.value, fields.brand.value, fields.model_code.value, fields.color.value


# ── fold ───────────────────────────────────────────────────────────────────────────────────────────────────────

def test_fold_strips_vietnamese_diacritics_and_ocr_confusions():
    assert fold("Trắng Đen") == "TRANG DEN"
    assert fold("Biển số đăng ký") == "BIEN SO DANG KY"
    assert fold("H0NDA 1") == "HONDA I"
    assert len(fold("Nhãn hiệu(Brand)")) == len("Nhãn hiệu(Brand)")      # giữ độ dài để đổi chỉ số về chuỗi gốc
    assert strip_accents("Màu sơn") == "Mau son"


# ── Thẻ đầy đủ ──────────────────────────────────────────────────────────────────────────────────────────────

def test_car_card_reads_the_four_fields():
    fields = extract_fields(hyundai_card())
    assert values(fields) == ("71F-000.76", "Hyundai", "SOLATI", "Bạc")
    assert fields.found == 4
    assert not any(f.needs_review for f in (fields.plate, fields.brand, fields.model_code, fields.color))
    assert all(0 < f.confidence <= 1 for f in (fields.plate, fields.brand, fields.model_code, fields.color))
    assert fields.anchors == 6          # brand, model, engine, chassis, color, plate


def test_personal_data_is_never_taken():
    fields = extract_fields(hyundai_card())
    assert "D4GA" not in repr(fields) and "SECRET" not in repr(fields)


def test_motorbike_card_two_columns_and_two_line_plate():
    fields = extract_fields(honda_motorbike_card())
    assert values(fields) == ("59H2-204.88", "Honda", "PCX", "Xanh")
    assert not fields.plate.needs_review


def test_blank_template_has_every_field_none():
    fields = extract_fields(blank_template())
    assert values(fields) == (None, None, None, None)
    assert fields.found == 0 and fields.anchors >= 4
    assert all(f.confidence == 0 and f.needs_review for f in (fields.plate, fields.brand, fields.model_code,
                                                              fields.color))


def test_no_boxes_is_empty():
    fields = extract_fields([])
    assert values(fields) == (None, None, None, None) and fields.anchors == 0


# ── Nhãn + giá trị: một ô hay nhiều ô, lệch dòng ──────────────────────────────────────────────────────────

@pytest.mark.parametrize("boxes", [
    [tb("Nhan hieu (Brand): TOYOTA", 60, 120, 400)],
    [tb("Nhan hieu (Brand):", 60, 120, 250), tb("TOYOTA", 330, 120, 120)],
    [tb("Nhan hieu (Brand):", 60, 120, 250), tb("TOYOTA", 330, 124, 120, 26)],      # lệch dòng nhẹ
    [tb("Nhan hieu", 60, 120, 120), tb("(Brand): TOYOTA", 200, 120, 250)],           # nhãn tách làm đôi
])
def test_value_in_the_same_box_or_in_boxes_to_the_right(boxes):
    assert extract_fields(boxes).brand.value == "Toyota"


def test_value_stops_at_the_next_label_on_the_line():
    boxes = [tb("Nhan hieu (Brand):", 60, 120, 250), tb("So loai (Model code):", 330, 120, 250),
             tb("SOLATI", 600, 120, 120)]
    fields = extract_fields(boxes)
    assert fields.brand.value is None and fields.model_code.value == "SOLATI"


def test_a_value_that_looks_like_a_label_is_not_taken_for_one():
    """SOLATI giống "SO LOAI" 0,83 – không được coi là nhãn số loại."""
    boxes = [tb("So loai (Model code):", 60, 120, 250), tb("SOLATI", 330, 120, 120)]
    assert extract_fields(boxes).model_code.value == "SOLATI"


# ── Nhiễu OCR thật (EasyOCR tiếng Anh) ────────────────────────────────────────────────────────────────────

@pytest.mark.parametrize("noisy, brand", [
    ("Nhan hiet( Brand): ISUZU", "Isuzu"),
    ("Nhdn hitu Brand) YAMAHLA", "Yamaha"),
    ("Nhain hicu(Brand): IIONDA", "Honda"),
])
def test_noisy_brand_labels_and_values(noisy, brand):
    fields = extract_fields([tb(noisy, 60, 120, 400)])
    assert fields.brand.value == brand and not fields.brand.needs_review


@pytest.mark.parametrize("noisy, model", [
    ("So loai(Model code) FREEGO-B4UZ", "FREEGO-B4UZ"),
    ("i(Model code):QKRTTHEA", "QKRTTHEA"),
    ("Sj loai(Model code): FCX", "FCX"),
])
def test_noisy_model_code_labels_keep_the_value_as_read(noisy, model):
    assert extract_fields([tb(noisy, 60, 160, 400)]).model_code.value == model


def test_noisy_color_in_one_box_snaps_to_diacritics_and_asks_for_review():
    color = extract_fields([tb("(Color): Tring Dca", 60, 200, 300)]).color
    assert color.value == "Trắng Đen" and color.needs_review


def test_noisy_color_label_with_the_value_in_a_separate_box():
    color = extract_fields([tb("Miu son (Color):", 60, 200, 200), tb("Bac", 270, 200, 60)]).color
    assert color.value == "Bạc" and not color.needs_review


def test_blurred_plate_is_none_but_keeps_the_region_to_re_read():
    fields = extract_fields([tb("(N\" plate)", 60, 300, 120, 28), tb("S0H-", 60, 340, 150, 70, 0.6)])
    assert fields.plate.value is None and fields.plate.needs_review and fields.plate.confidence == 0
    assert fields.plate.box is not None


def test_plate_with_letter_o_for_zero_is_fixed_and_flagged():
    fields = extract_fields([tb("Bien so dang ky (N° plate)", 60, 300, 330), tb("71F-00O.76", 60, 340, 260, 60, 0.9)])
    assert fields.plate.value == "71F-000.76" and fields.plate.needs_review
    assert 0 < fields.plate.confidence < 0.9


def test_plate_fallback_in_the_lower_half_needs_review():
    boxes = [tb("Nhan hieu (Brand): TOYOTA", 60, 100, 400), tb("50H-012.34", 60, 700, 260, 70, 0.9)]
    fields = extract_fields(boxes)
    assert fields.plate.value == "50H-012.34" and fields.plate.needs_review


def test_a_date_below_the_plate_label_is_not_invented_into_a_plate():
    boxes = [tb("Bien so dang ky (N° plate)", 60, 300, 330), tb("20/09/2019", 60, 340, 200, 40, 0.6)]
    assert extract_fields(boxes).plate.value is None


# ── Từ vựng ────────────────────────────────────────────────────────────────────────────────────────────────

@pytest.mark.parametrize("raw, brand", [
    ("Mercedes Benz", "Mercedes-Benz"), ("mercedes-benz", "Mercedes-Benz"), ("land rover", "Land Rover"),
    ("VinFast", "VinFast"), ("VINFAS", "VinFast"), ("H0NDA", "Honda"), ("Toyota", "Toyota"), ("KIA", "Kia"),
    ("mg", "MG"), ("HYUNDAL", "Hyundai"), ("TOYOTA VIOS", "Toyota"),
])
def test_brand_snaps_to_the_canonical_name(raw, brand):
    reading = read_brand(raw, 0.9)
    assert reading.value == brand and not reading.needs_review


def test_brand_near_miss_is_snapped_but_flagged():
    reading = read_brand("HINA", 0.9)
    assert reading.value == "Hino" and reading.needs_review


def test_unknown_brand_is_kept_title_cased_for_review():
    reading = read_brand("MAYBACH", 0.9)
    assert reading.value == "Maybach" and reading.needs_review
    assert read_brand("12345", 0.9).value is None
    assert read_brand("KIM", 0.9).needs_review         # tên ngắn phải khớp hẳn


@pytest.mark.parametrize("raw, color", [
    ("Trắng", "Trắng"), ("TRANG", "Trắng"), ("Xanh Đen", "Xanh Đen"), ("xanh den", "Xanh Đen"), ("Bac", "Bạc"),
    ("do", "Đỏ"), ("vang", "Vàng"), ("xam", "Xám"), ("Ngoc Trai", "Ngọc Trai"), ("Trang Den", "Trắng Đen"),
])
def test_color_snaps_each_word_keeping_order(raw, color):
    reading = read_color(raw, 0.9)
    assert reading.value == color and not reading.needs_review


def test_noisy_color_words_are_snapped_but_flagged_and_unknown_is_none():
    noisy = read_color("Tring Dca", 0.9)
    assert noisy.value == "Trắng Đen" and noisy.needs_review
    assert read_color("zzzzz", 0.9).value is None
    assert read_color("DE", 0.9).value is None          # từ 2 chữ phải khớp hẳn


@pytest.mark.parametrize("raw, model", [
    ("qkr77he4", "QKR77HE4"), ("  SOLATI: ", "SOLATI"), ("PCX", "PCX"), ("Air Blade", "AIR BLADE"),
    ("FREEGO-B4U2", "FREEGO-B4U2"), ("(HD72)", "HD72"),
])
def test_model_code_is_upper_case_alphanumeric(raw, model):
    assert clean_model_code(raw) == model


@pytest.mark.parametrize("raw", ["", "A", "...", "Q" * 31])
def test_model_code_rejects_empty_or_overlong(raw):
    assert clean_model_code(raw) is None


# ── Ghép hai lần đọc ───────────────────────────────────────────────────────────────────────────────────────

def test_merge_agreeing_readings_drops_the_doubt():
    merged = merge_readings(FieldReading("QKR77HE4", 0.6, True), FieldReading("QKR77HE4", 0.9, False))
    assert merged == FieldReading("QKR77HE4", 0.9, False, None)


def test_merge_keeps_the_more_confident_reading():
    merged = merge_readings(FieldReading("QKRTTHEA", 0.5, True), FieldReading("QKR77HE4", 0.9, False))
    assert merged.value == "QKR77HE4" and merged.needs_review     # hai lần đọc khác nhau → luôn xem lại
    doubtful = merge_readings(FieldReading("QKRTTHEA", 0.5, True), FieldReading("QKR77HE4", 0.6, True))
    assert doubtful.value == "QKR77HE4" and doubtful.needs_review


def test_merge_with_an_empty_reading_keeps_the_other():
    first = FieldReading("PCX", 0.8, False)
    assert merge_readings(first, FieldReading()) is first
    assert merge_readings(FieldReading(), first) is first


def test_region_readings_become_fields():
    plate = plate_from_region([TextBox("71F-000.76", (0, 0, 300, 60), 0.9)])
    assert plate.value == "71F-000.76" and not plate.needs_review
    model = model_code_from_region([TextBox("E", (0, 0, 20, 60), 0.9), TextBox("QKR77HE4", (30, 0, 300, 60), 0.88)])
    assert model.value == "QKR77HE4"
    assert plate_from_region([]).value is None and model_code_from_region([]).value is None


# ── Lỗi gặp trên ảnh thật (RapidOCR) ──

def test_colour_value_that_looks_like_a_label_is_not_an_anchor():
    """"TRANGDEN" ~ "BRAND" (0,8) – nằm sau "): " của nhãn màu, không có ngoặc của riêng nó → vẫn là giá trị."""
    fields = extract_fields([tb("Màu son (Color): Tráng Đen", 156, 128, 140, 18, 0.94)])
    assert fields.color.value == "Trắng Đen" and fields.brand.value is None


def test_value_stops_at_a_neighbouring_label_box():
    """"Số chỗ ngồi (Sit):16" không có trong danh sách nhãn nhưng có dạng "(...):" → không bị đọc thành màu."""
    fields = extract_fields([tb("Màu son (Color): Trng", 55, 255, 200, 22, 0.98),
                             tb("C SSo ch ngoi (Sit):3", 341, 256, 160, 22, 0.94)])
    assert fields.color.value == "Trắng"


def test_plate_assembled_with_another_series_needs_review():
    """Biển xe máy thiếu 1 số "59H2-204.8" ghép được thành biển ô tô "59H-220.48" – seri trước "-" khác → xem lại."""
    fields = extract_fields([tb("Bin s đǎng ký", 94, 200, 120, 20), tb("(Number Plate)", 115, 220, 120, 20),
                             tb("59H2-204.8", 96, 243, 150, 30, 1.0)])
    assert fields.plate.needs_review


def test_merge_keeps_the_first_reading_when_the_crop_lost_characters():
    """Vùng cắt lẹm mất ký tự đầu ("CR-V" → "RV") mà tự tin hơn → vẫn giữ lần đọc đầu, gắn cần xem lại."""
    merged = merge_readings(FieldReading("CR-V", 0.8, False), FieldReading("RV", 0.99, False))
    assert merged.value == "CR-V" and merged.needs_review


def test_colour_with_a_dropped_vowel_is_kept_but_flagged():
    """OCR làm rơi nguyên âm có dấu nặng: "Bạc" → "Bc" – khung phụ âm khớp duy nhất một màu → nhận, cần xem lại."""
    reading = read_color("Bc", 0.95)
    assert reading.value == "Bạc" and reading.needs_review
    assert read_color("Xyz", 0.95).value is None


def test_value_ignores_the_next_line_glued_to_it_on_a_tilted_photo():
    fields = extract_fields([tb("Màu son (Color): Vàng", 150, 400, 200, 22, 0.97),
                             tb("Hoạt dông trong pham vi:", 152, 412, 220, 22, 0.95)])
    assert fields.color.value == "Vàng" and not fields.color.needs_review
