import pytest

from metrics import cer, key_terms_hit, normalize, wer


@pytest.mark.parametrize("spoken, written", [
    ("tám giờ", "8 giờ"),
    ("8h", "8 giờ"),
    ("ba mươi nghìn", "30.000"),
    ("30k", "30 nghìn"),
    ("hai trăm nghìn", "200 nghìn"),
    ("mười lăm nghìn", "15000"),
    ("năm mươi mốt", "51"),
    ("năm mốt", "51"),
    ("tám mốt", "81"),
    ("hai lăm", "25"),
    ("một trăm linh năm", "105"),
    ("một triệu hai trăm nghìn", "1.200.000"),
    ("hai mươi ba mươi", "20 30"),
    ("mười lăm nghìn một giờ", "15 nghìn 1 giờ"),
    ("hai nghìn năm trăm", "2500"),
])
def test_number_words_equal_digits(spoken, written):
    assert normalize(spoken) == normalize(written)


@pytest.mark.parametrize("spoken", [
    "năm mốt ka một hai ba bốn năm",            # digit by digit
    "năm mươi mốt ka một trăm hai mươi ba bốn lăm",  # in groups
])
def test_plate_read_aloud_matches_written_plate(spoken):
    assert normalize(spoken).replace("ka", "k") == normalize("51K-123.45")


@pytest.mark.parametrize("plate, expected", [
    ("51K-123.45", "5 1 k 1 2 3 4 5"),
    ("29H-123.45", "2 9 h 1 2 3 4 5"),
    ("29H12345", "2 9 h 1 2 3 4 5"),
    ("51K 12345", "5 1 k 1 2 3 4 5"),          # STT often separates the series and the digits with a space
    ("29H 123.45", "2 9 h 1 2 3 4 5"),
])
def test_plate_series_h_k_not_mistaken_for_hour_or_thousand(plate, expected):
    assert normalize(plate) == expected


@pytest.mark.parametrize("written, spoken", [
    ("8h30", "tám giờ ba mươi"),
    ("8:30", "tám giờ ba mươi"),
    ("lúc 7:00 tối", "lúc bảy giờ tối"),
    ("giá 30k", "giá ba mươi nghìn"),
])
def test_time_and_money_shorthand(written, spoken):
    assert normalize(written) == normalize(spoken)


def test_old_and_new_tone_placement_are_equal():
    assert normalize("Tân Hoà, huỷ") == normalize("tân hòa hủy")
    assert normalize("hoàng") == "hoàng"            # has a final consonant: unchanged


def test_punctuation_and_case_ignored():
    assert normalize("OK, vậy được rồi!!") == "ok vậy được rồi"


def test_word_that_only_looks_like_a_number_is_kept():
    assert normalize("số lẻ") == "số lẻ"


def test_wer_and_cer():
    assert wer("đặt chỗ ở An Khang", "đặt chỗ ở An Khang") == 0
    assert wer("đặt chỗ ở An Khang", "đặt chổ ở An Khang") == pytest.approx(1 / 5)
    assert wer("a b", "") == 1
    assert cer("an khang", "an khan") == pytest.approx(1 / 8)


def test_key_terms():
    terms = [["an khang"], ["7 giờ tối", "19 giờ"], ["51k12345", "51ca12345"]]
    hit, missed = key_terms_hit(terms, "đặt An Khang lúc mười chín giờ cho xe năm mốt ca một hai ba bốn năm")
    assert (hit, missed) == (3, [])
    hit, missed = key_terms_hit(terms, "đặt an khan lúc 7 giờ tối")
    assert (hit, missed) == (1, ["an khang", "51k12345"])
