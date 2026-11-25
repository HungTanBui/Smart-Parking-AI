import base64
import builtins
from dataclasses import replace
from types import SimpleNamespace

import numpy as np
import pytest
from fastapi.testclient import TestClient

from app.api.server import ApiError, _decode, create_app
from app.application.face_scan import CheckFace
from app.application.recognize_plate import classify_body
from app.core.config import Settings
from app.domain.face import FaceIssue, TEMPLATE_VERSION, decode_template, estimate_yaw
from app.domain.plate import _looks_like_motorbike
from app.infrastructure.imaging.opencv_images import OpenCvImages
from app.infrastructure.ocr.plate_lines import ALPHABET, encode
from tests.fakes import CAR, FakeBodyTypes, FakeImages, recognizer
from tests.test_faces import Shots, make_face
from tests.test_spots import SQUARE, analyzer
from app.domain.spot import Spot, SpotStatus


def test_spot_api_reports_invalid_decoded_image():
    client = TestClient(create_app(recognizer([]), Settings(api_key=""), analyzer()))
    response = client.post('/api/v1/spots/analyze', json={'image': base64.b64encode(b'not-an-image').decode(), 'spots': [{'spotId': 'B7', 'polygon': [[100, 100], [300, 100], [300, 300], [100, 300]]}]})
    assert response.status_code == 400
    assert response.json()['errorCode'] == 'INVALID_IMAGE'


def test_decode_rejects_bad_base64_and_oversized_image():
    settings = Settings(max_upload_mb=0.000001)
    with pytest.raises(ApiError) as invalid:
        _decode('a', settings)
    assert invalid.value.code == 'INVALID_IMAGE'
    with pytest.raises(ApiError) as oversized:
        _decode(base64.b64encode(b'large').decode(), settings)
    assert oversized.value.code == 'IMAGE_TOO_LARGE'


def test_booked_spot_without_usable_plate_is_unverified(monkeypatch):
    spot = Spot('B7', SQUARE, expected_plate='51F-888.38')
    no_plate = analyzer(plates=()).execute(b'img', [spot]).spots[0]
    assert no_plate.plate is None and no_plate.verdict.status is SpotStatus.UNVERIFIED
    no_crop = analyzer()
    monkeypatch.setattr(no_crop._images, 'crop', lambda image, box: None)
    assert no_crop.execute(b'img', [spot]).spots[0].plate_candidate is None
    unreadable = analyzer(segments=(('HELLO', 0.9),)).execute(b'img', [spot]).spots[0]
    assert unreadable.plate is None and unreadable.plate_candidate is None


def test_face_check_handles_an_uncroppable_detected_face(monkeypatch):
    shots = Shots()
    shots.add(b'face', [make_face()])
    monkeypatch.setattr(shots, 'crop', lambda image, box: None)
    result = CheckFace(shots, shots).execute(b'face')
    assert not result.face_found and result.issue == FaceIssue.NOT_FOUND.value


def test_plate_recognition_handles_missing_and_unstable_crops(monkeypatch):
    r = recognizer([('51F-888.38', 0.95)])
    monkeypatch.setattr(r._images, 'crop', lambda image, box: None)
    assert r.execute(b'img').error_code == 'PLATE_NOT_READ'
    r = recognizer([('51F-888.38', 0.95)])
    crop = r._images.crop
    calls = []
    def missing_tighter(image, box):
        calls.append(box)
        return crop(image, box) if len(calls) == 1 else None
    monkeypatch.setattr(r._images, 'crop', missing_tighter)
    assert r.execute(b'img').error_code == 'LOW_CONFIDENCE'
    r = recognizer([('51F-888.38', 0.95)])
    original = r._reader.read
    calls = []
    def different_tighter(image):
        calls.append(image)
        return original(image) if len(calls) == 1 else []
    monkeypatch.setattr(r._reader, 'read', different_tighter)
    assert r.execute(b'img').error_code == 'LOW_CONFIDENCE'


def test_closeup_without_detections_uses_guessed_region():
    result = recognizer([('51F-888.38', 0.95)], vehicles=(), plates=()).execute(b'img')
    assert result.used_fallback_region and result.plate_candidate == '51F-888.38'


def test_body_classifier_skips_uncroppable_car(monkeypatch):
    images = FakeImages()
    monkeypatch.setattr(images, 'crop', lambda image, box: None)
    classifier = FakeBodyTypes()
    assert classify_body(classifier, images, images.decode(b'img'), CAR) is None
    assert classifier.seen == []


def test_face_yaw_and_template_handle_degenerate_data():
    face = make_face()
    points = list(face.landmarks)
    points[1] = points[0]
    assert estimate_yaw(replace(face, landmarks=tuple(points))) == 0.0
    assert decode_template(TEMPLATE_VERSION + '.' + base64.b64encode(b'abc').decode()) is None


def test_ambiguous_multiline_plate_uses_crop_aspect():
    assert _looks_like_motorbike(['5', '9X11234'], True)
    assert not _looks_like_motorbike(['5', '9X11234'], False)


def test_opencv_images_rejects_empty_inputs_and_measures_transforms():
    images = OpenCvImages()
    image = np.full((10, 20, 3), 100, np.uint8)
    assert images.decode(b'') is None
    assert images.crop(image, (5, 5, 5, 9)) is None
    assert images.upscale(image, 2).shape == (20, 40, 3)
    assert images.rotate(image, 1).shape == (20, 10, 3)
    assert images.rotate(image, 4) is image
    assert images.sharpness(image) == 0.0
    assert images.brightness(image) == 100.0


def test_plate_text_encoding_uses_ctc_alphabet_indices():
    assert encode('51F') == [ALPHABET.index(c) + 1 for c in '51F']
    with pytest.raises(ValueError):
        encode('?')


def test_onnx_sessions_honor_requested_thread_counts(tmp_path, monkeypatch):
    import json
    import app.infrastructure.classification.onnx_body_type as body
    import app.infrastructure.ocr.crnn_reader as crnn
    from app.infrastructure.detection.onnx_yolo import session_options

    sessions = []
    def session(path, options, providers):
        sessions.append((path, options.intra_op_num_threads, providers))
        return SimpleNamespace(get_inputs=lambda: [SimpleNamespace(name='image')])
    monkeypatch.setattr(body.ort, 'InferenceSession', session)
    model = tmp_path / 'body.onnx'
    model.with_suffix('.json').write_text(json.dumps({'labels': ['SUV'], 'input': [32, 32],
                                                       'mean': [0, 0, 0], 'std': [1, 1, 1]}))
    body.OnnxBodyTypeClassifier(str(model), threads=2)
    crnn.CrnnReader('ocr.onnx', threads=3)
    assert [s[1] for s in sessions] == [2, 3]
    assert all(s[2] == ['CPUExecutionProvider'] for s in sessions)
    assert session_options(4).intra_op_num_threads == 4


def test_onnx_yolo_returns_no_boxes_below_threshold():
    from app.infrastructure.detection.onnx_yolo import OnnxYolo
    model = OnnxYolo.__new__(OnnxYolo)
    model._input, model.imgsz, model.rect = 'image', 32, False
    model._session = SimpleNamespace(run=lambda *args: [np.zeros((1, 5, 1), np.float32)])
    assert model.predict(np.zeros((32, 32, 3), np.uint8)) == []


def test_crnn_returns_unreadable_segments_and_flags_conflicting_layouts():
    from tests.test_crnn_reader import probs_for, reader_with, spread
    from app.infrastructure.ocr.crnn_reader import CONFLICT_CONFIDENCE
    image = np.zeros((100, 140, 3), np.uint8)
    assert reader_with(probs_for({})).read(image) == []
    two_line = {3: '1', 8: '4', 13: 'C', 30: '2', 35: '4', 40: '6', 45: '6', 50: '5'}
    segments = reader_with(probs_for(two_line, p=0.95),
                           other_layout=probs_for(spread('36C24665'), p=0.999)).read(image)
    assert segments[0].text == '36C24665'
    assert segments[0].confidence <= CONFLICT_CONFIDENCE


def test_yunet_maps_coordinates_and_refines_the_nearest_face():
    from app.infrastructure.face.opencv_face import YuNetFaceDetector
    detector = YuNetFaceDetector.__new__(YuNetFaceDetector)
    row = np.array([10, 20, 40, 50, 15, 25, 35, 25, 25, 35, 18, 50, 32, 50, 0.9], np.float32)
    class Net:
        def setInputSize(self, size):
            self.size = size
        def detect(self, image):
            return None, np.array([row])
    detector._net = Net()
    image = np.zeros((200, 200, 3), np.uint8)
    face = detector._run(image, 0.5, 2, 4)[0]
    assert face.box == (22, 44, 102, 144)
    assert face.landmarks[0] == (32, 54)
    assert detector._net.size == (100, 100)
    assert detector._refine(image, make_face(size=2)) is None
    refined = detector._refine(image, make_face(x=0))
    assert refined is not None and refined.score == pytest.approx(0.9)


def test_sface_aligns_landmarks_and_returns_embedding():
    import threading
    from app.infrastructure.face.opencv_face import SFaceEmbedder
    embedder = SFaceEmbedder.__new__(SFaceEmbedder)
    seen = {}
    class Net:
        def alignCrop(self, image, row):
            seen['row'] = row
            return 'aligned'
        def feature(self, aligned):
            assert aligned == 'aligned'
            return np.array([[0.5, 0.25]], np.float32)
    embedder._net, embedder._lock = Net(), threading.Lock()
    assert embedder.embed(np.zeros((4, 4, 3), np.uint8), make_face()) == [0.5, 0.25]
    assert seen['row'].shape == (1, 15)
    assert tuple(seen['row'][0, :4]) == (100, 100, 200, 200)


@pytest.mark.parametrize('engine,missing', [('rapidocr', 'app.infrastructure.ocr.document_rapidocr'),
                                            ('easyocr', 'app.infrastructure.ocr.document_easyocr')])
def test_registration_reader_disables_missing_ocr_dependency(tmp_path, monkeypatch, engine, missing):
    import app.main as main
    for name in main.DOC_OCR_MODEL_FILES:
        (tmp_path / name).write_bytes(b'fake')
    real_import = builtins.__import__
    def import_without_dependency(name, *args, **kwargs):
        if name == missing:
            raise ImportError('unavailable')
        return real_import(name, *args, **kwargs)
    monkeypatch.setattr(builtins, '__import__', import_without_dependency)
    settings = Settings(doc_ocr_engine=engine, doc_ocr_model_dir=tmp_path)
    assert main.build_registration_reader(settings) is None


