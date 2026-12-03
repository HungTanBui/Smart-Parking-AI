"""Tiền xử lý + giải mã của bộ đọc chữ CRNN – không cần file model (phiên ONNX được thay bằng bản giả)."""
import numpy as np

from app.domain.plate import ConfidenceStatus, parse_plate
from app.infrastructure.ocr.crnn_reader import CrnnReader
from app.infrastructure.ocr.plate_lines import ALPHABET, INPUT_HEIGHT, INPUT_WIDTH, ctc_decode, model_input, single_line


def probs_for(text_by_frame: dict[int, str], frames: int = 56, p: float = 0.98) -> np.ndarray:
    """Ma trận xác suất (T, lớp): khung nào có trong dict thì ký tự đó, còn lại là blank."""
    probs = np.full((frames, len(ALPHABET) + 1), (1 - p) / len(ALPHABET), np.float32)
    for t in range(frames):
        k = ALPHABET.index(text_by_frame[t]) + 1 if t in text_by_frame else 0
        probs[t, k] = p
    return probs


BLANK = probs_for({})   # không đọc ra gì


class FakeSession:
    """Trả kết quả theo thứ tự bộ đọc gửi ảnh: [ghép 2 dòng, để 1 dòng] × [ảnh gốc, ảnh đảo màu]; khung rõ là 1 hay
    2 dòng thì chỉ có một cách chia dòng."""

    def __init__(self, probs, inverted=BLANK, other_layout=BLANK):
        self.probs, self.inverted, self.other_layout = probs, inverted, other_layout

    def run(self, _, feeds):
        batch = next(iter(feeds.values()))
        assert batch.shape[1:] == (1, INPUT_HEIGHT, INPUT_WIDTH)
        if len(batch) == 2:
            return [np.stack([self.probs, self.inverted])]
        assert len(batch) == 4
        return [np.stack([self.probs, self.inverted, self.other_layout, BLANK])]


def reader_with(probs, inverted=BLANK, other_layout=BLANK) -> CrnnReader:
    reader = CrnnReader.__new__(CrnnReader)
    reader._session, reader._input = FakeSession(probs, inverted, other_layout), "image"
    return reader


def spread(text: str, step: int = 5, start: int = 0) -> dict[int, str]:
    return {start + i * step: c for i, c in enumerate(text)}


def test_two_line_plate_is_stitched_into_one_line_of_double_width():
    square = np.zeros((100, 140), np.uint8)
    square[:50] = 200                                 # dòng trên sáng, dòng dưới tối
    line = single_line(square)
    assert line.shape == (55, 280)
    assert line[:, :140].mean() > line[:, 140:].mean()
    assert single_line(np.zeros((40, 200), np.uint8)).shape == (40, 200)   # biển dài giữ nguyên
    assert model_input(square).shape == (1, INPUT_HEIGHT, INPUT_WIDTH)


def test_ctc_merges_repeats_and_drops_blanks():
    probs = probs_for({1: "5", 2: "5", 4: "5", 6: "F"})
    assert "".join(c for c, _, _ in ctc_decode(probs)) == "55F"


def test_one_line_plate_gives_one_segment_with_whole_plate_confidence():
    frames = {i * 5: c for i, c in enumerate("51F88838")}
    segments = reader_with(probs_for(frames)).read(np.zeros((50, 230, 3), np.uint8))
    assert [s.text for s in segments] == ["51F88838"]
    assert 0.8 < segments[0].confidence < 0.9          # 0,98^8
    assert parse_plate(segments, square_plate=False).formatted_plate == "51F-888.38"


def test_two_line_plate_is_split_back_by_position_so_car_and_motorbike_formats_differ():
    car = {3: "2", 8: "9", 13: "A", 30: "0", 35: "6", 40: "1", 45: "3", 50: "1"}
    segments = reader_with(probs_for(car)).read(np.zeros((100, 140, 3), np.uint8))
    assert [s.text for s in segments] == ["29A", "06131"]
    assert parse_plate(segments, square_plate=True).formatted_plate == "29A-061.31"
    bike = {3: "5", 8: "9", 13: "X", 18: "1", 33: "1", 38: "2", 43: "3", 48: "4"}
    segments = reader_with(probs_for(bike)).read(np.zeros((100, 140, 3), np.uint8))
    assert parse_plate(segments, square_plate=True).formatted_plate == "59X1-1234"


def test_white_on_blue_plate_uses_the_inverted_reading_when_it_is_more_confident():
    frames = {i * 5: c for i, c in enumerate("80A12345")}
    segments = reader_with(probs_for(frames, p=0.6), probs_for(frames, p=0.99)).read(np.zeros((50, 230, 3), np.uint8))
    assert segments[0].text == "80A12345" and segments[0].confidence > 0.9


def test_full_plate_beats_a_short_meaningless_reading_that_is_more_confident():
    segments = reader_with(probs_for(spread("51F88838"), p=0.9), probs_for(spread("22"), p=0.99)).read(
        np.zeros((50, 230, 3), np.uint8))
    assert segments[0].text == "51F88838"


def test_tilted_long_plate_in_a_square_crop_is_read_as_one_line():
    # Ghép 2 dòng cắt ngang hàng chữ, làm rơi một ký tự ở chỗ nối mà vẫn ra biển hợp lệ, rất tự tin.
    stitched = {3: "3", 8: "6", 13: "A", 18: "4", 33: "2", 38: "8", 43: "3"}
    segments = reader_with(probs_for(stitched, p=0.999), other_layout=probs_for(spread("36A44283"), p=0.95)).read(
        np.zeros((100, 140, 3), np.uint8))
    reading = parse_plate(segments, square_plate=True)
    assert reading.formatted_plate == "36A-442.83"
    assert reading.confidence_status is ConfidenceStatus.LOW   # hai cách đọc khác nhau → nhân viên xác nhận


def test_two_line_plate_is_trusted_over_a_one_line_reading_that_invents_the_top_line():
    car = {3: "1", 8: "4", 13: "C", 30: "2", 35: "4", 40: "6", 45: "6", 50: "5"}
    segments = reader_with(probs_for(car, p=0.999), other_layout=probs_for(spread("36C24665"), p=0.97)).read(
        np.zeros((100, 140, 3), np.uint8))
    reading = parse_plate(segments, square_plate=True)
    assert reading.formatted_plate == "14C-246.65" and reading.confidence_status is ConfidenceStatus.HIGH
