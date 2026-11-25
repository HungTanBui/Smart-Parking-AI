"""Đọc cà vẹt – luật domain thuần (không model, không ảnh): nhãn song ngữ, nhiễu OCR, từ vựng hãng xe / màu, biển số."""
import pytest

from app.domain.registration import (CharBox, FieldReading, TextBox, _slice_box, _union, clean_model_code,
                                     extract_fields, fold, merge_readings, model_code_from_region,
                                     plate_from_region, read_brand, read_color, read_model_code, strip_accents,
                                     vote_brand,
                                     vote_color, vote_model_code)
from tests.registration_samples import blank_template, honda_motorbike_card, hyundai_card, tb, tb_chars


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
    """Vùng cắt lẹm mất ký tự đầu ("CR-V" → "RV") mà tự tin hơn → giữ lần đọc đầu.
    C3 Rule 2: Cắt cụt là lỗi crop chứ không phải bất đồng → không gắn cờ nếu bản dài tự tin."""
    merged = merge_readings(FieldReading("CR-V", 0.8, False), FieldReading("RV", 0.99, False))
    assert merged.value == "CR-V" and not merged.needs_review


def test_colour_with_a_dropped_vowel_is_kept_but_flagged():
    """OCR làm rơi nguyên âm có dấu nặng: "Bạc" → "Bc" – khung phụ âm khớp duy nhất một màu → nhận, cần xem lại."""
    reading = read_color("Bc", 0.95)
    assert reading.value == "Bạc" and reading.needs_review
    assert read_color("Xyz", 0.95).value is None


def test_value_ignores_the_next_line_glued_to_it_on_a_tilted_photo():
    fields = extract_fields([tb("Màu son (Color): Vàng", 150, 400, 200, 22, 0.97),
                             tb("Hoạt dông trong pham vi:", 152, 412, 220, 22, 0.95)])
    assert fields.color.value == "Vàng" and not fields.color.needs_review


# ── C3: Vùng cắt chính xác từ ký tự (Exact value box with CharBox) ─────────────────────────

def test_chars_based_value_box_gives_exact_box_for_narrow_italic_label():
    """Nhãn in nghiêng hẹp: 'Só loai (Model code): CR-V'.
    Dùng chars cho ra đúng toạ độ 'CR-V' thay vì cắt lẹm theo _slice_box giả định độ rộng đều."""
    chars = []
    # 21 ký tự nhãn không khoảng trắng chiếm từ x=60 đến x=200 (hẹp hơn nhiều so với ước tính)
    for idx, ch in enumerate("Soloai(Modelcode):"):
        chars.append(CharBox(ch, (60.0 + idx * 7.0, 160.0, 60.0 + (idx + 1) * 7.0, 190.0), 0.95))
    # 4 ký tự "CR-V" chiếm từ x=220 đến x=420
    val_boxes = [(220.0, 160.0, 270.0, 190.0), (270.0, 160.0, 320.0, 190.0),
                 (320.0, 160.0, 370.0, 190.0), (370.0, 160.0, 420.0, 190.0)]
    for ch, box in zip("CR-V", val_boxes):
        chars.append(CharBox(ch, box, 0.92))

    text = "Số loại (Model code): CR-V"
    box_total = (60.0, 160.0, 480.0, 190.0)
    tb_item = tb_chars(text, 60.0, 160.0, 420.0, 30.0, conf=0.90, chars=chars)

    reading = extract_fields([tb_item]).model_code
    assert reading.value == "CR-V"
    assert reading.box == (220.0, 160.0, 420.0, 190.0)
    assert reading.confidence == 0.92
    assert reading.needs_review is False

    # So sánh với _slice_box: ước lượng cắt muộn hơn nhiều (x1 > 350) làm mất "CR-"
    slice_est = _slice_box(box_total, len(text), text.index("CR-V"))
    assert slice_est[0] > 350 > 220.0


def test_chars_value_confidence_is_minimum_of_value_chars():
    """Độ tin cậy của giá trị là min char confidence – một ký tự xấu phải hạ độ tin cậy của cả giá trị."""
    chars = [CharBox(ch, (60.0 + i * 10, 160.0, 70.0 + i * 10, 190.0), 0.95)
             for i, ch in enumerate("Soloai(Modelcode):")]
    chars.append(CharBox("C", (200.0, 160.0, 220.0, 190.0), 0.95))
    chars.append(CharBox("R", (220.0, 160.0, 240.0, 190.0), 0.55))  # bad char kéo tụt
    chars.append(CharBox("-", (240.0, 160.0, 250.0, 190.0), 0.95))
    chars.append(CharBox("V", (250.0, 160.0, 270.0, 190.0), 0.95))

    tb_item = tb_chars("Số loại (Model code): CR-V", 60.0, 160.0, 340.0, 30.0, conf=0.90, chars=chars)
    reading = extract_fields([tb_item]).model_code
    assert reading.value == "CR-V"
    assert reading.confidence == 0.55
    assert reading.needs_review is True  # 0.55 < MODEL_REVIEW_CONFIDENCE (0.70)


def test_fallback_to_slice_box_when_chars_empty():
    """Khi chars rỗng: lùi về ước lượng _slice_box và độ tin cậy của box."""
    text = "Số loại (Model code): CR-V"
    tb_item = tb(text, 60.0, 160.0, 420.0, 30.0, conf=0.88)
    reading = extract_fields([tb_item]).model_code
    assert reading.value == "CR-V"
    assert reading.confidence == 0.88
    start_offset = text.index("CR-V")
    assert reading.box == _slice_box((60.0, 160.0, 480.0, 190.0), len(text), start_offset)


def test_chars_missing_for_value_does_not_result_in_none_box():
    """chars chỉ có phần nhãn mà không có phần giá trị: không bị lỗi box is None."""
    label_chars = [CharBox(ch, (60.0 + i * 10, 160.0, 70.0 + i * 10, 190.0), 0.9)
                   for i, ch in enumerate("Soloai(Modelcode):")]
    tb_item = tb_chars("Số loại (Model code): CR-V", 60.0, 160.0, 420.0, 30.0, conf=0.85, chars=label_chars)
    reading = extract_fields([tb_item]).model_code
    assert reading.value == "CR-V"
    assert reading.box is not None


# ── C3: Ghép kết quả khi bị cắt cụt (Truncation is not disagreement) ────────────────────────

def test_merge_truncation_territory_and_civic_not_flagged():
    """Cắt cụt đầu ('TERRITORY' vs 'ERRITORY') hoặc cuối ('CIVIC' vs 'CIVI') đều không bị gắn cờ."""
    m1 = merge_readings(FieldReading("TERRITORY", 0.85, False), FieldReading("ERRITORY", 0.98, False))
    assert m1.value == "TERRITORY" and not m1.needs_review
    assert m1.confidence == 0.85

    m2 = merge_readings(FieldReading("CIVIC", 0.88, False), FieldReading("CIVI", 0.95, False))
    assert m2.value == "CIVIC" and not m2.needs_review


def test_merge_truncation_preserves_own_low_confidence_flag():
    """Bản dài vốn có độ tin cậy thấp → vẫn phải gắn cờ vì lý do của chính nó."""
    merged = merge_readings(FieldReading("CR-V", 0.60, True), FieldReading("RV", 0.99, False))
    assert merged.value == "CR-V" and merged.needs_review
    assert merged.confidence == 0.60


def test_merge_real_disagreement_still_flagged():
    """Bất đồng thực sự (không phải cắt cụt đầu/cuối) → giữ bản tự tin hơn, luôn gắn cờ."""
    merged = merge_readings(FieldReading("QKRTTHEA", 0.5, True), FieldReading("QKR77HE4", 0.9, False))
    assert merged.value == "QKR77HE4" and merged.needs_review


# ── C3: Bỏ phiếu số loại xe (Voting for model code) ─────────────────────────────────────────

def test_vote_all_agree_not_flagged():
    first = FieldReading("CR-V", 0.85, False)
    variants = [FieldReading("CR-V", 0.92, False), FieldReading("CR-V", 0.88, False),
                FieldReading("CR-V", 0.95, False)]
    result = vote_model_code(first, variants)
    assert result.value == "CR-V" and not result.needs_review
    assert result.confidence == 0.95


def test_vote_two_of_three_agree_with_first_not_flagged():
    first = FieldReading("CR-V", 0.85, False)
    variants = [FieldReading("CR-V", 0.90, False), FieldReading("CR-V", 0.88, False),
                FieldReading("CITY", 0.95, False)]
    result = vote_model_code(first, variants)
    assert result.value == "CR-V" and not result.needs_review
    assert result.confidence == 0.90


def test_vote_lookalike_split_picks_majority_and_flags():
    """Tách nhóm nhìn giống nhau ('QKR7THE4' vs 'QKR77HE4') → lấy đa số, gắn cờ xem lại."""
    first = FieldReading("QKR7THE4", 0.80, False)
    variants = [FieldReading("QKR77HE4", 0.92, False), FieldReading("QKR77HE4", 0.90, False),
                FieldReading("QKR7THE4", 0.75, False)]
    result = vote_model_code(first, variants)
    assert result.value == "QKR77HE4"
    assert result.needs_review is True
    assert result.confidence == 0.92


def test_vote_full_disagreement_flags():
    """Mọi bản đọc đều khác nhau hoàn toàn → chọn đa số (hoà ưu tiên first), gắn cờ."""
    first = FieldReading("VIOS", 0.85, False)
    variants = [FieldReading("CAMRY", 0.80, False), FieldReading("ALTIS", 0.80, False)]
    result = vote_model_code(first, variants)
    assert result.value == "VIOS"
    assert result.needs_review is True


def test_vote_low_char_confidence_flags_even_when_all_agree():
    """Độ tin cậy của first thấp (< 0.70) → dù mọi biến thể đồng thuận vẫn phải gắn cờ."""
    first = FieldReading("CR-V", 0.65, True)
    variants = [FieldReading("CR-V", 0.95, False), FieldReading("CR-V", 0.92, False),
                FieldReading("CR-V", 0.90, False)]
    result = vote_model_code(first, variants)
    assert result.value == "CR-V"
    assert result.needs_review is True
    assert result.confidence == 0.95


def test_vote_ignores_none_and_truncated_variants():
    """Bỏ qua biến thể None và biến thể bị cắt cụt ('RV' so với 'CR-V')."""
    first = FieldReading("CR-V", 0.85, False)
    variants = [FieldReading("CR-V", 0.90, False), FieldReading("CR-V", 0.88, False),
                FieldReading("RV", 0.99, False), FieldReading(None, 0.0, True)]
    result = vote_model_code(first, variants)
    assert result.value == "CR-V"
    assert not result.needs_review
    assert result.confidence == 0.90


@pytest.mark.parametrize("read, vote, raw, variants, expected", [
    (read_brand, vote_brand, "IOYOTA", ["TOYOTA", "TOYOTA", "T0YOTA"], "Toyota"),
    (read_brand, vote_brand, "TH\\(O", ["THACO", "THACO", "TOYOTA"], "Thaco"),
    (read_color, vote_color, "Tráng Đen", ["Trắng Đen", "Trang Den", "Đỏ"], "Trắng Đen"),
    (read_color, vote_color, "Bc", ["Bạc", "Bac"], "Bạc"),
])
def test_vocabulary_agreement_overcomes_weak_character_confidence(read, vote, raw, variants, expected):
    box = (10, 20, 120, 40)
    first = read(raw, 0.2, box)
    assert first.needs_review
    result = vote(first, [read(text, 0.3) for text in variants])
    assert result.value == expected and not result.needs_review
    assert result.box == box
    assert result.confidence <= 0.3  # Agreement clears review without inventing OCR confidence.


@pytest.mark.parametrize("read, vote, raw, variants, expected", [
    (read_brand, vote_brand, "Toyota", ["Toyota", "Honda", "Honda"], "Toyota"),
    (read_brand, vote_brand, "Toyota", ["Honda", "Honda", "Honda"], "Honda"),
    (read_brand, vote_brand, "MAYBACH", ["MAYBACH"] * 3, "Maybach"),
    (read_brand, vote_brand, "IOYOTA", ["IOYOTA"] * 3, "Toyota"),
    (read_brand, vote_brand, "IOYOTA", ["TOYOTA", "", ""], "Toyota"),
    (read_color, vote_color, "Bc", ["Bc"] * 3, "Bạc"),
    (read_color, vote_color, "Trắng Đen", ["Trắng"] * 3, "Trắng"),
    (read_color, vote_color, "Trắng", ["Trắng Đen"] * 3, "Trắng Đen"),
    (read_color, vote_color, "Trắng Đen", ["Đen Trắng"] * 3, "Đen Trắng"),
    (read_color, vote_color, "Bc", ["Bc", "Bc", "Đỏ"], "Bạc"),
    (read_color, vote_color, "Bạc zzzzz", ["Bạc zzzzz"] * 3, "Bạc"),
])
def test_vocabulary_insufficient_evidence_uses_majority_and_flags(read, vote, raw, variants, expected):
    result = vote(read(raw, 0.7), [read(text, 0.9) for text in variants])
    assert result.value == expected and result.needs_review


@pytest.mark.parametrize("read, vote, raw, variants", [
    (read_brand, vote_brand, "TOYOTA", ["IOYOTA", "IOYOTA"]),
    (read_color, vote_color, "Bạc", ["Bc", "Bc"]),
])
def test_first_reading_can_supply_the_best_snap_score(read, vote, raw, variants):
    result = vote(read(raw, 0.1), [read(text, 0.1) for text in variants])
    assert not result.needs_review


@pytest.mark.parametrize("read, vote, raw", [(read_brand, vote_brand, "TOYOTA"),
                                           (read_color, vote_color, "Bạc")])
def test_vocabulary_missing_first_reading_never_clears_review(read, vote, raw):
    result = vote(FieldReading(), [read(raw, 0.9)] * 3)
    assert result.value == read(raw, 0.9).value and result.needs_review
    assert vote(FieldReading(), [FieldReading()] * 3) == FieldReading()


def test_doubtful_model_codes_are_flagged_not_rewritten():
    """Dạng hay đọc nhầm mà mọi lần đọc cùng nhầm: "." giữa hai chữ cái, BMW "ddd1" (chữ I in serif)."""
    from app.domain.registration import model_code_is_doubtful
    assert model_code_is_doubtful("CR.V", "Honda")
    assert not model_code_is_doubtful("VIOS 1.5G", "Toyota")
    assert model_code_is_doubtful("5201", "BMW") and model_code_is_doubtful("3301", "BMW")
    assert not model_code_is_doubtful("5201", "Isuzu") and not model_code_is_doubtful("520I", "BMW")
    assert not model_code_is_doubtful(None, "BMW")


def test_longer_variant_with_extra_end_chars_is_not_agreement():
    """Lần đầu thiếu ký tự cuối ("SG8JTK"), các biến thể đọc đủ ("SG8JTKA") → không được coi là đồng ý → gắn cờ."""
    from app.domain.registration import vote_model_code
    first = FieldReading("SG8JTK", 0.97, False)
    result = vote_model_code(first, [FieldReading("SG8JTKA", 0.95, False), FieldReading("SG8JTKA", 0.96, False),
                                     FieldReading("SG8JTK", 0.9, False)])
    assert result.needs_review
    # chữ thừa ở đầu (dính đuôi nhãn) vẫn là đồng ý
    ok = vote_model_code(FieldReading("SOLATI", 0.95, False), [FieldReading("CODE SOLATI", 0.9, False),
                                                                FieldReading("SOLATI", 0.9, False)])
    assert ok.value == "SOLATI" and not ok.needs_review


def test_mostly_vertical_detects_rotated_text():
    from app.domain.registration import mostly_vertical
    vertical = [TextBox("Nhan hieu (Brand): HINO", (497, 118, 537, 375), 0.9), TextBox("Mau son", (450, 100, 480, 200), 0.9)]
    horizontal = [TextBox("Nhan hieu (Brand): HINO", (60, 120, 420, 150), 0.9)]
    assert mostly_vertical(vertical) and not mostly_vertical(horizontal) and not mostly_vertical([])


def test_merge_with_two_equally_sure_different_readings_keeps_the_re_read_and_asks_for_review():
    first = FieldReading("ABC", 0.8, False, (0, 0, 10, 10))
    second = FieldReading("XYZ", 0.8, False, None)
    merged = merge_readings(first, second)
    assert merged.value == "XYZ" and merged.needs_review and merged.box == (0, 0, 10, 10)


def test_value_in_a_box_to_the_right_uses_its_character_boxes():
    chars = (CharBox("T", (330, 122, 350, 148), 0.97), CharBox("O", (350, 121, 370, 149), 0.71),
             CharBox("Y", (370, 122, 390, 148), 0.95))
    boxes = [tb("Nhan hieu (Brand):", 60, 120, 250), tb_chars("TOY", 330, 120, 160, 30, 0.9, chars)]
    fields = extract_fields(boxes)
    assert fields.brand.box == (330, 121, 390, 149)


@pytest.mark.parametrize("text", ["So loai (Mdel cde): FCX", "So loai (): FCX"])
def test_noisy_or_empty_english_part_of_the_label_is_not_taken_as_the_value(text):
    assert extract_fields([tb(text, 60, 160, 400)]).model_code.value == "FCX"


def test_two_labels_in_one_box_each_keep_their_own_value():
    fields = extract_fields([tb("Nhan hieu (Brand): HONDA So loai (Model code): PCX", 60, 120, 700)])
    assert (fields.brand.value, fields.model_code.value) == ("Honda", "PCX")


@pytest.mark.parametrize("right", [
    [tb("PCX", 320, 160, 60), tb("Abc (Xyzw):", 400, 160, 180), tb("XYZ", 590, 160, 60)],   # nhãn lạ chặn lại
    [tb("Hoat", 250, 165, 60), tb("PCX", 320, 160, 60)],                                   # ô lấn sang trái: bỏ qua
    [tb("PCX", 320, 160, 60), tb("XYZ", 1200, 160, 60)],                                    # quá xa: dừng
])
def test_value_to_the_right_of_the_label_stops_at_a_label_skips_overlaps_and_far_boxes(right):
    assert extract_fields([tb("So loai (Model code):", 60, 160, 250)] + right).model_code.value == "PCX"


def test_value_takes_at_most_four_boxes():
    boxes = [tb("So loai (Model code):", 60, 160, 250)] + [tb(f"A{i}", 320 + i * 50, 160, 40) for i in range(6)]
    assert extract_fields(boxes).model_code.value == "A0 A1 A2 A3"


def test_small_helpers_on_empty_input():
    assert _union([]) is None
    assert _slice_box((0, 0, 10, 10), 0, 3) == (0, 0, 10, 10)
    empty = read_model_code("", 0.9, (1, 2, 3, 4))
    assert empty.value is None and empty.needs_review and empty.confidence == 0 and empty.box == (1, 2, 3, 4)


def test_plate_read_from_a_single_box_uses_that_box():
    reading = plate_from_region([TextBox("51F-123.45", (10, 10, 110, 40), 0.95)])
    assert reading.value == "51F-123.45" and reading.box == (10, 10, 110, 40)


def test_plate_box_ignores_a_stray_box_that_is_not_needed():
    reading = plate_from_region([TextBox("51F-123.45", (10, 10, 110, 40), 0.95), TextBox("x9", (120, 10, 140, 40), 0.9)])
    assert reading.value == "51F-123.45" and reading.box == (10, 10, 110, 40)


def test_plate_reread_ignores_the_label_tail_glued_to_the_plate():
    # Cà vẹt mẫu: bản cắt vùng biển số dính đuôi nhãn "(Plate No.)" → "No) 51G-246.80".
    reading = plate_from_region([TextBox("No) 51G-246.80", (720, 782, 1277, 934), 0.92)])
    assert reading.value == "51G-246.80"
    assert plate_from_region([TextBox("NO51G-246.80", (720, 782, 1277, 934), 0.92)]).value == "51G-246.80"
    assert plate_from_region([TextBox("2024 15", (0, 0, 100, 40), 0.9)]).value is None
    assert plate_from_region([TextBox("No) Plate", (0, 0, 100, 40), 0.9)]).value is None
