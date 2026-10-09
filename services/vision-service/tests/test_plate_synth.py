"""Biển tổng hợp dùng khi train model đọc ký tự: nhãn đúng định dạng biển VN, ảnh đi được qua bước chuẩn hoá đầu vào."""
import re

import numpy as np
import pytest

pytest.importorskip("PIL")
pytest.importorskip("matplotlib")

from app.domain.plate import VALID_PROVINCES  # noqa: E402
from app.infrastructure.ocr.plate_lines import ALPHABET, INPUT_HEIGHT, INPUT_WIDTH, is_two_line  # noqa: E402
from training.plate_ocr.data import train_input  # noqa: E402
from training.plate_ocr.synth import random_plate, synth_crop  # noqa: E402


def test_labels_are_vn_plates_with_spread_out_provinces():
    rng = np.random.default_rng(0)
    labels = [random_plate(rng)[1] for _ in range(500)]
    assert all(set(t) <= set(ALPHABET) for t in labels)
    assert all(t[:2] in VALID_PROVINCES and re.fullmatch(r"\d\d[A-Z][A-Z0-9]?\d{4,5}", t) for t in labels)
    assert len({t[:2] for t in labels}) > 60                     # không lệch về vài tỉnh như dataset thật


def test_synthetic_crop_layout_matches_plate_shape():
    rng = np.random.default_rng(1)
    for _ in range(30):
        crop = synth_crop(rng)
        x1, y1, x2, y2 = crop.box
        assert is_two_line(x2 - x1, y2 - y1) == (crop.layout == "2line")
        assert train_input(crop, rng).shape == (1, INPUT_HEIGHT, INPUT_WIDTH)
