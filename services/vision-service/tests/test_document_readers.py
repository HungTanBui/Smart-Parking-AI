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


def test_region_outside_the_image_reads_nothing():
    engine = FakeEngine([])
    instance = reader(engine)
    image = np.zeros((80, 100, 3), dtype=np.uint8)
    assert instance.read_region_variants(image, (200, 200, 300, 300), 'AB') == [[], [], []]
    assert instance.read_region(image, (200, 200, 300, 300), 'AB') == []
    assert engine.calls == []


def test_a_variant_that_cannot_be_built_is_empty_and_empty_texts_are_skipped(monkeypatch):
    import app.infrastructure.ocr.document_rapidocr as module

    def broken_resize(*args, **kwargs):
        raise cv2.error('resize failed')

    monkeypatch.setattr(module.cv2, 'resize', broken_resize)
    response = SimpleNamespace(txts=['', 'ab', None], scores=[0.9, 0.8, 0.7])
    engine = FakeEngine([response, response])
    variants = reader(engine).read_region_variants(np.zeros((80, 100, 3), dtype=np.uint8), (20, 20, 60, 40), 'AB')
    assert [[item.text for item in variant] for variant in variants] == [['AB'], [], ['AB']]
    assert len(engine.calls) == 2


def test_boxes_without_a_result_or_with_broken_char_boxes():
    assert _boxes(None, 0, 0, 1) == []
    blank = SimpleNamespace(boxes=[quad(0, 0, 10, 10), quad(10, 0, 20, 10)], txts=['  ', 'B'], scores=[0.9, 0.8])
    assert [item.text for item in _boxes(blank, 0, 0, 1)] == ['B']
    assert _boxes(SimpleNamespace(boxes=None, txts=['A'], scores=[0.9]), 0, 0, 1) == []
    broken = SimpleNamespace(boxes=[quad(0, 0, 10, 10)], txts=['A'], scores=[0.9], word_results=[[('A', 0.8)]])
    found = _boxes(broken, 0, 0, 1)
    assert found[0].text == 'A' and found[0].chars == ()


def test_easyocr_single_variant():
    instance = EasyOcrDocumentReader.__new__(EasyOcrDocumentReader)
    expected = [TextBox('A', (0, 0, 1, 1), 0.9)]
    instance.read_region = lambda image, box, allowlist: expected
    assert instance.read_region_variants(None, None, 'A') == [expected]
    assert expected[0].chars == ()


class FakeEasyReader:
    """readtext / recognize của easyocr.Reader: trả lần lượt các kết quả cho sẵn (Exception thì ném)."""

    def __init__(self, readtext=(), recognize=()):
        self.readtext_results = list(readtext)
        self.recognize_results = list(recognize)
        self.calls = []

    def _next(self, results, name, image, kwargs):
        self.calls.append((name, image.shape, kwargs))
        result = results.pop(0)
        if isinstance(result, Exception):
            raise result
        return result

    def readtext(self, image, **kwargs):
        return self._next(self.readtext_results, 'readtext', image, kwargs)

    def recognize(self, image, horizontal, free, **kwargs):
        return self._next(self.recognize_results, 'recognize', image, dict(kwargs, horizontal=horizontal))


def easy_reader(fake):
    instance = EasyOcrDocumentReader.__new__(EasyOcrDocumentReader)
    instance._reader = fake
    instance._lock = threading.Lock()
    return instance


def test_easyocr_loads_the_local_english_model_without_downloading(monkeypatch):
    created = {}

    class Reader:
        def __init__(self, languages, **kwargs):
            created.update(kwargs, languages=languages)

    monkeypatch.setitem(__import__('sys').modules, 'easyocr', SimpleNamespace(Reader=Reader))
    instance = EasyOcrDocumentReader(Path('models/easyocr'), use_gpu=True)
    assert isinstance(instance._reader, Reader)
    assert created == dict(languages=['en'], gpu=True, model_storage_directory=str(Path('models/easyocr')),
                           download_enabled=False, verbose=False)


def test_easyocr_full_read_drops_blank_texts():
    fake = FakeEasyReader(readtext=[[(quad(0, 0, 10, 5), ' HONDA ', 0.9), (quad(0, 6, 10, 9), '  ', 0.8)]])
    assert easy_reader(fake).read(np.zeros((10, 10, 3), dtype=np.uint8)) == [TextBox('HONDA', (0., 0., 10., 5.), 0.9)]


def test_easyocr_region_is_enlarged_and_mapped_back():
    fake = FakeEasyReader(readtext=[[(quad(30, 30, 90, 60), 'CR-V', 0.8), (quad(0, 0, 3, 3), ' ', 0.5)]])
    found = easy_reader(fake).read_region(np.zeros((80, 100, 3), dtype=np.uint8), (20, 20, 60, 40), 'CRV-')
    assert found == [TextBox('CR-V', (26., 26., 46., 36.), 0.8)]
    assert fake.calls == [('readtext', (84, 144, 3), {'allowlist': 'CRV-'})]


def test_easyocr_narrow_region_falls_back_to_reading_the_whole_strip():
    fake = FakeEasyReader(readtext=[[]], recognize=[[(quad(0, 0, 144, 84), 'PCX', 0.7)]])
    gray = np.zeros((80, 100), dtype=np.uint8)
    found = easy_reader(fake).read_region(gray, (20, 20, 60, 40), 'PCX')
    assert [item.text for item in found] == ['PCX']
    assert fake.calls[1] == ('recognize', (84, 144), {'allowlist': 'PCX', 'horizontal': [[0, 144, 0, 84]]})


def test_easyocr_region_outside_the_image_or_failing_reads_nothing():
    fake = FakeEasyReader(readtext=[RuntimeError('model failed')])
    instance = easy_reader(fake)
    image = np.zeros((80, 100, 3), dtype=np.uint8)
    assert instance.read_region(image, (200, 200, 300, 300), 'A') == []
    assert fake.calls == []
    assert instance.read_region(image, (20, 20, 60, 40), 'A') == []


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
