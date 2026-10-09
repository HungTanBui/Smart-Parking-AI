"""Tiền xử lý + giải mã của bộ đọc chữ CRNN – không cần file model (phiên ONNX được thay bằng bản giả)."""
import numpy as np

from app.domain.plate import parse_plate
from app.infrastructure.ocr.crnn_reader import CrnnReader
from app.infrastructure.ocr.plate_lines import ALPHABET, INPUT_HEIGHT, INPUT_WIDTH, ctc_decode, model_input, single_line


def probs_for(text_by_frame: dict[int, str], frames: int = 56, p: float = 0.98) -> np.ndarray:
    """Ma trận xác suất (T, lớp): khung nào có trong dict thì ký tự đó, còn lại là blank."""
    probs = np.full((frames, len(ALPHABET) + 1), (1 - p) / len(ALPHABET), np.float32)
    for t in range(frames):
        k = ALPHABET.index(text_by_frame[t]) + 1 if t in text_by_frame else 0
        probs[t, k] = p
    return probs


class FakeSession:
    def __init__(self, probs, inverted_probs=None):
        self.probs = probs
        self.inverted = inverted_probs if inverted_probs is not None else probs_for({})   # ảnh đảo màu: không đọc ra gì

    def run(self, _, feeds):
        assert next(iter(feeds.values())).shape == (2, 1, INPUT_HEIGHT, INPUT_WIDTH)   # ảnh gốc + ảnh đảo màu
        return [np.stack([self.probs, self.inverted])]


def reader_with(probs, inverted_probs=None) -> CrnnReader:
    reader = CrnnReader.__new__(CrnnReader)
    reader._session, reader._input = FakeSession(probs, inverted_probs), "image"
    return reader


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
