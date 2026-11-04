"""Integration: quét mặt với model THẬT (YuNet + SFace qua OpenCV). Tự bỏ qua khi thiếu file model.

Ảnh chân dung không đưa vào repo (dữ liệu sinh trắc học). Test có ảnh người dùng ảnh mẫu trong thư mục data/ (không
commit) nếu máy có, không thì bỏ qua.
"""
import base64

import numpy as np
import pytest
from fastapi.testclient import TestClient

from app.core.config import SERVICE_ROOT, Settings

pytestmark = pytest.mark.integration
SIDE_FACE = SERVICE_ROOT / "data" / "dataset" / "images" / "legacy_snapshots" / "legacy_snapshots_00015.jpg"


@pytest.fixture(scope="module")
def settings():
    s = Settings(api_key="")
    for model in (s.face_detector_model, s.face_recognizer_model):
        if not model.is_file():
            pytest.skip(f"thiếu model {model}")
    return s


@pytest.fixture(scope="module")
def adapters(settings):
    from app.infrastructure.face.opencv_face import SFaceEmbedder, YuNetFaceDetector

    return YuNetFaceDetector(str(settings.face_detector_model)), SFaceEmbedder(str(settings.face_recognizer_model))


def test_blank_image_has_no_face_end_to_end(settings):
    import cv2

    from app.api.server import create_app
    from app.main import build_face_scan
    from tests.fakes import recognizer

    api = TestClient(create_app(recognizer([]), settings, faces=build_face_scan(settings)))
    blank = cv2.imencode(".jpg", np.full((480, 640, 3), 128, np.uint8))[1].tobytes()
    encoded = base64.b64encode(blank).decode()
    r = api.post("/api/v1/faces/enroll", json={"images": [encoded, encoded]})
    assert r.status_code == 400 and r.json()["errorCode"] == "FACE_NOT_FOUND"


@pytest.fixture(scope="module")
def check_api(settings):
    from app.api.server import create_app
    from app.main import build_face_scan
    from tests.fakes import recognizer

    return TestClient(create_app(recognizer([]), settings, faces=build_face_scan(settings)))


def test_check_blank_image_has_no_face_end_to_end(check_api):
    import cv2

    blank = cv2.imencode(".jpg", np.full((360, 480, 3), 128, np.uint8))[1].tobytes()
    r = check_api.post("/api/v1/faces/check", json={"image": base64.b64encode(blank).decode()})
    assert r.status_code == 200
    body = r.json()
    assert body["errorCode"] == "FACE_NOT_FOUND" and body["data"] == {
        "faceFound": False, "issue": "FACE_NOT_FOUND", "yaw": None, "frontal": False, "box": None,
        "imageWidth": 480, "imageHeight": 360}


def test_check_a_turned_face_has_yaw_above_the_frontal_limit_end_to_end(check_api, side_face):
    import cv2

    from app.domain import face as rules

    jpeg = cv2.imencode(".jpg", side_face)[1].tobytes()
    encoded = "data:image/jpeg;base64," + base64.b64encode(jpeg).decode()
    r = check_api.post("/api/v1/faces/check", json={"image": encoded})
    assert r.status_code == 200
    data = r.json()["data"]
    assert data["faceFound"] is True and data["box"] is not None
    assert data["yaw"] > rules.FRONTAL_MAX_YAW and data["frontal"] is False
    assert data["issue"] != "FACE_NOT_FRONTAL"
    height, width = side_face.shape[:2]
    assert (data["imageWidth"], data["imageHeight"]) == (width, height)


@pytest.fixture(scope="module")
def side_face():
    import cv2

    if not SIDE_FACE.is_file():
        pytest.skip("không có ảnh mẫu trong data/ (không commit)")
    return cv2.imread(str(SIDE_FACE))


def test_landmarks_do_not_depend_on_image_size(adapters, side_face):
    """Lượt tìm lại quanh mặt: cùng khuôn mặt, ảnh to gấp đôi → góc quay đầu gần như không đổi."""
    import cv2

    from app.domain import face as rules

    detector, _ = adapters
    small, _ = rules.pick_face(detector.detect(side_face))
    big, _ = rules.pick_face(detector.detect(cv2.resize(side_face, None, fx=2, fy=2)))
    assert abs(rules.estimate_yaw(small) - rules.estimate_yaw(big)) < 0.03


def test_a_turned_face_is_not_used_for_enrollment_but_still_matches_itself(adapters, side_face):
    import cv2

    from app.application.face_scan import EnrollFace
    from app.domain import face as rules
    from app.infrastructure.imaging.opencv_images import OpenCvImages

    detector, embedder = adapters
    face, _ = rules.pick_face(detector.detect(side_face))
    assert rules.estimate_yaw(face) > rules.FRONTAL_MAX_YAW       # người trong ảnh quay sang trái của họ → dương
    jpeg = cv2.imencode(".jpg", side_face)[1].tobytes()
    result = EnrollFace(detector, embedder, OpenCvImages()).execute([jpeg, jpeg])
    assert result.error_code == "FACE_NOT_FRONTAL"
    mirrored, _ = rules.pick_face(detector.detect(cv2.flip(side_face, 1)))
    assert rules.estimate_yaw(mirrored) < 0                        # lật gương → quay hướng ngược lại
    same = rules.cosine(embedder.embed(side_face, face), embedder.embed(cv2.flip(side_face, 1), mirrored))
    assert same > rules.MATCH_THRESHOLD


def test_detector_is_safe_to_call_from_several_threads(adapters):
    """API chạy trong thread pool: hai request cùng lúc không được làm hỏng net OpenCV."""
    import threading

    detector, _ = adapters
    errors = []

    def run(width, height):
        try:
            for _ in range(15):
                detector.detect(np.full((height, width, 3), 128, np.uint8))
        except Exception as e:  # noqa: BLE001 – ghi lại mọi lỗi của OpenCV
            errors.append(e)

    threads = [threading.Thread(target=run, args=size) for size in ((800, 600), (640, 480), (500, 900))]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    assert not errors
