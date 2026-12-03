from app.domain.plate import ConfidenceStatus, TextSegment, parse_plate, same_plate


def seg(text, conf=0.95, box=None):
    return TextSegment(text, conf, box)


def test_one_line_car_plate_is_formatted():
    r = parse_plate([seg("51F-888.38")])
    assert r.success and r.formatted_plate == "51F-888.38"
    assert r.confidence_status is ConfidenceStatus.HIGH


def test_old_four_digit_plate():
    assert parse_plate([seg("30V5759")]).formatted_plate == "30V-5759"


def test_two_line_car_plate_is_not_formatted_as_motorbike():
    # Biển xanh / vàng 2 dòng của ô tô: dòng trên 3 ký tự.
    r = parse_plate([seg("29A", box=(0, 0, 60, 20)), seg("061.31", box=(0, 25, 90, 45))], square_plate=True)
    assert r.formatted_plate == "29A-061.31"


def test_two_line_segments_are_read_top_to_bottom():
    r = parse_plate([seg("485.88", box=(0, 30, 90, 50)), seg("30E", box=(10, 0, 60, 22))])
    assert r.formatted_plate == "30E-485.88"


def test_motorbike_plate_with_four_char_head():
    r = parse_plate([seg("59X1", box=(0, 0, 60, 20)), seg("123.45", box=(0, 25, 90, 45))], square_plate=True)
    assert r.formatted_plate == "59X1-123.45"


def test_eight_characters_on_one_line_are_a_car_plate_even_in_a_square_crop():
    # Biển dài chụp nghiêng: khung gần vuông nhưng chữ vẫn nằm trên một dòng – xe máy thì luôn 2 dòng.
    assert parse_plate([seg("36C08275")], square_plate=True).formatted_plate == "36C-082.75"


def test_unsure_extra_character_at_the_edge_is_dropped_and_needs_review():
    # Tem dán cạnh biển bị đọc thành "5": model không chắc về ký tự đó, chắc về phần còn lại.
    r = parse_plate([TextSegment("527F22227", 0.5, char_confidences=(0.5,) + (1.0,) * 8)])
    assert r.formatted_plate == "27F-222.27" and r.corrected
    assert r.confidence_status is ConfidenceStatus.LOW


def test_confident_extra_character_is_not_dropped():
    assert not parse_plate([TextSegment("527F22227", 0.95, char_confidences=(0.95,) + (1.0,) * 8)]).success


def test_unknown_province_is_rejected():
    assert not parse_plate([seg("00A12345")]).success


def test_central_agency_province_80_is_accepted():
    assert parse_plate([seg("80B12345")]).formatted_plate == "80B-123.45"


def test_letters_never_used_on_vn_plates_are_corrected_or_rejected():
    # "I" không có trên biển VN → không được trả "29I-0613" như bản cũ.
    r = parse_plate([seg("29I0613", conf=0.82)])
    assert not r.success or "I" not in r.formatted_plate


def test_low_ocr_confidence_is_not_trustworthy():
    r = parse_plate([seg("31F88838", conf=0.47)])
    assert r.success and r.confidence_status is ConfidenceStatus.LOW and not r.is_trustworthy


def test_corrected_characters_lower_confidence():
    # OCR đọc chữ "O" ở vị trí phải là số với độ tin cậy vừa phải → sửa thành 0 nhưng chỉ còn medium.
    r = parse_plate([seg("51F8O838", conf=0.7)])
    assert r.formatted_plate == "51F-808.38" and r.corrected
    assert r.confidence_status is not ConfidenceStatus.HIGH


def test_noise_segments_are_ignored():
    r = parse_plate([seg("HYUNDAI", 0.9), seg("30F", 0.9), seg("55775", 0.9)])
    assert r.formatted_plate == "30F-557.75"


def test_many_segments_do_not_explode():
    noise = [seg(f"AB{i}", 0.6) for i in range(30)]
    parse_plate(noise + [seg("51G99999", 0.9)])   # chỉ cần chạy xong nhanh, không treo


def test_empty_input_fails_cleanly():
    r = parse_plate([])
    assert not r.success and r.error_code == "INVALID_PATTERN"


def test_same_plate_ignores_formatting():
    assert same_plate("51F-888.38", "51f88838")
    assert not same_plate(None, "51F88838")
