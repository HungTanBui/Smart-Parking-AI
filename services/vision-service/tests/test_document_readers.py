from pathlib import Path
from types import SimpleNamespace
import threading

import cv2
import numpy as np
import pytest

from app.domain.registration import CharBox, TextBox
from app.infrastructure.ocr.document_easyocr import EasyOcrDocumentReader
from app.infrastructure.ocr.document_rapidocr import RapidOcrDocumentReader, _boxes


def quad(x1, y1, x2, y2):
    return [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]


class FakeEngine:
    def __init__(self, responses):
        self.responses = iter(responses)
        self.calls = []

    def __call__(self, image, **kwargs):
        self.calls.append((image.copy(), kwargs))
        response = next(self.responses)
        if isinstance(response, Exception):
            raise response
        return response


def reader(engine):
    instance = RapidOcrDocumentReader.__new__(RapidOcrDocumentReader)
    instance._engine = engine
    instance._lock = threading.Lock()
    return instance


def test_full_read_char_boxes_and_offsets():
    result = SimpleNamespace(boxes=[quad(0, 0, 20, 10)], txts=[' A B '], scores=[0.9],
                             word_results=[[('A', 0.8, quad(2, 2, 6, 8)),
                                            (' ', 0.7, quad(6, 2, 8, 8)),
                                            ('B', 0.6, quad(8, 2, 12, 8))]])
    engine = FakeEngine([result])
    found = reader(engine).read(np.zeros((20, 20, 3), dtype=np.uint8))
    assert found[0].chars == (CharBox('A', (2., 2., 6., 8.), 0.8),
                              CharBox('B', (8., 2., 12., 8.), 0.6))
    assert _boxes(result, 10, 20, 2)[0].chars[0].box == (11., 21., 13., 24.)
    assert engine.calls[0][1] == dict(use_det=True, use_cls=False, use_rec=True,
                                      return_word_box=True, return_single_char_box=True)


def test_missing_or_mismatched_char_boxes_fall_back():
    result = SimpleNamespace(boxes=[quad(0, 0, 10, 10)], txts=['AB'], scores=[0.9],
                             word_results=[[('A', 0.8, quad(0, 0, 5, 10))]])
    assert _boxes(result, 0, 0, 1)[0].chars == ()
    result.word_results = []
    assert _boxes(result, 0, 0, 1)[0].chars == ()


def test_variants_recognition_only_filtering_and_failure():
    response = SimpleNamespace(txts=['cr-v!'], scores=[0.8])
    engine = FakeEngine([response, RuntimeError('failed'), response, response])
    instance = reader(engine)
    image = np.zeros((80, 100, 3), dtype=np.uint8)
    variants = instance.read_region_variants(image, (20, 20, 60, 40), 'CR-V')
    assert [[item.text for item in variant] for variant in variants] == [['CR-V'], [], ['CR-V']]
    assert variants[0][0].box == (16., 16., 64., 44.)
    assert [call[0].shape for call in engine.calls] == [(28, 48, 3), (56, 96, 3), (28, 48, 3)]
    assert all(call[1] == dict(use_det=False, use_cls=False, use_rec=True,
                               return_word_box=False, return_single_char_box=False)
               for call in engine.calls)
    assert instance.read_region(image, (20, 20, 60, 40), 'RV')[0].text == 'RV'


def test_easyocr_single_variant():
    instance = EasyOcrDocumentReader.__new__(EasyOcrDocumentReader)
    expected = [TextBox('A', (0, 0, 1, 1), 0.9)]
    instance.read_region = lambda image, box, allowlist: expected
    assert instance.read_region_variants(None, None, 'A') == [expected]
    assert expected[0].chars == ()


@pytest.mark.integration
def test_rapidocr_real_model_code_character_positions():
    pytest.importorskip('rapidocr')
    path = Path(r'D:\smart-parking\data\cavet-synth\images\000002.jpg')
    if not path.is_file():
        pytest.skip('synthetic image is unavailable')
    image = cv2.imread(str(path))
    boxes = RapidOcrDocumentReader().read(image)
    line = next(box for box in boxes if 'Model code' in box.text)
    assert line.chars
    text = ''.join(char.text for char in line.chars)
    colon = text.index(':')
    value = text.index('CR-V', colon)
    assert line.chars[value].box[0] > line.chars[colon].box[0]
