"""Quét mặt chấm công: luật domain, use case đăng ký / xác minh (bản giả, không nạp model) và API."""
import base64
import math

import pytest
from fastapi.testclient import TestClient

from app.api.schemas import ApiResponse, FaceEnrollment, FaceVerification
from app.api.server import create_app
from app.application.face_scan import EnrollFace, FaceScan, VerifyFace
from app.core.config import Settings
from app.domain import face as rules
from app.domain.face import Challenge, Face, FaceIssue
from tests.fakes import recognizer

# ── Bản giả: mỗi "ảnh" là một chuỗi byte; bản giả tra theo chuỗi đó để biết trong ảnh có mặt nào, của ai ──────────


def make_face(yaw: float = 0.0, size: float = 200, score: float = 0.95, x: float = 100) -> Face:
    """Mắt cách nhau 80 px; mũi lệch yaw × 80 px so với điểm giữa hai mắt."""
    right_eye, left_eye = (x + 60, 160.0), (x + 140, 160.0)
    nose = (x + 100 + yaw * 80, 200.0)
    return Face((x, 100, x + size, 100 + size), score, (right_eye, left_eye, nose, (x + 70, 250.0), (x + 130, 250.0)))


ALICE = [1.0, 0.2, 0.0, 0.1]
ALICE_OTHER_LIGHT = [0.9, 0.3, 0.1, 0.1]
BOB = [0.0, 0.1, 1.0, 0.3]


class Shots:
    """Bảng tra: ảnh → (các mặt, vector của người trong ảnh, độ nét, độ sáng)."""

    def __init__(self):
        self.table = {}

    def add(self, key: bytes, faces, vector=ALICE, sharpness=100.0, brightness=120.0) -> bytes:
        self.table[key] = (list(faces), vector, sharpness, brightness)
        return key

    # ImageProcessor
    def decode(self, data):
        return data if data in self.table else None

    def crop(self, image, box):
        return image

    def sharpness(self, image):
        return self.table[image][2]

    def brightness(self, image):
        return self.table[image][3]

    # FaceDetector / FaceEmbedder
    def detect(self, image):
        return self.table[image][0]

    def embed(self, image, face):
        return list(self.table[image][1])


@pytest.fixture
def shots():
    s = Shots()
    s.add(b"alice", [make_face()])
    s.add(b"alice-2", [make_face(0.05)], ALICE_OTHER_LIGHT)
    s.add(b"alice-left", [make_face(0.35)])
    s.add(b"alice-right", [make_face(-0.35)])
    s.add(b"alice-side", [make_face(0.6)])
    s.add(b"bob", [make_face()], BOB)
    s.add(b"empty", [])
    s.add(b"two", [make_face(x=0), make_face(x=400)])
    s.add(b"blurry", [make_face()], sharpness=5)
    return s


def enroll(shots, *keys, challenge=None):
    return EnrollFace(shots, shots, shots).execute(list(keys), challenge)


def verify(shots, keys, template, challenge=None):
    return VerifyFace(shots, shots, shots).execute(list(keys), template, challenge)


def alice_template():
    return rules.encode_template(ALICE)


# ── Domain ──────────────────────────────────────────────────────────────────────────────────────────────────────

def test_pick_face_needs_a_confident_face():
    assert rules.pick_face([]) == (None, FaceIssue.NOT_FOUND)
    assert rules.pick_face([make_face(score=0.5)]) == (None, FaceIssue.NOT_FOUND)


def test_pick_face_rejects_two_similar_faces_but_ignores_a_small_one_behind():
    assert rules.pick_face([make_face(x=0), make_face(x=400, size=180)]) == (None, FaceIssue.MULTIPLE)
    main = make_face(size=300)
    assert rules.pick_face([make_face(x=500, size=100), main]) == (main, None)


@pytest.mark.parametrize("yaw", [0.0, 0.3, -0.4])
def test_estimate_yaw_measures_nose_offset(yaw):
    assert math.isclose(rules.estimate_yaw(make_face(yaw)), yaw, abs_tol=1e-9)


@pytest.mark.parametrize("face, sharpness, brightness, frontal, issue", [
    (make_face(size=60), 100, 120, False, FaceIssue.TOO_SMALL),
    (make_face(), 100, 20, False, FaceIssue.TOO_DARK),
    (make_face(), 100, 240, False, FaceIssue.TOO_BRIGHT),
    (make_face(), 5, 120, False, FaceIssue.BLURRY),
    (make_face(0.5), 100, 120, True, FaceIssue.NOT_FRONTAL),
    (make_face(0.5), 100, 120, False, None),
    (make_face(), 100, 120, True, None),
])
def test_check_quality(face, sharpness, brightness, frontal, issue):
    assert rules.check_quality(face, sharpness, brightness, frontal) == issue


def test_liveness_needs_the_head_to_turn():
    assert rules.liveness_passed([0.0, 0.3], 0.0, None)
    assert not rules.liveness_passed([0.02, 0.03, 0.01], 0.01, None)     # ảnh phẳng: tỉ lệ gần như không đổi
    assert not rules.liveness_passed([0.0], 0.0, None)


def test_liveness_checks_the_requested_direction():
    assert rules.liveness_passed([0.0, 0.3], 0.0, Challenge.TURN_LEFT)
    assert not rules.liveness_passed([0.0, 0.3], 0.0, Challenge.TURN_RIGHT)
    assert rules.liveness_passed([0.0, -0.3], 0.0, Challenge.TURN_RIGHT)


def test_template_round_trip_and_rejections():
    template = rules.encode_template([0.5, -0.25, 1.0])
    assert template.startswith("sface-2021dec.")
    assert rules.decode_template(template) == [0.5, -0.25, 1.0]
    assert rules.decode_template("arcface." + template.split(".", 1)[1]) is None     # model khác → đăng ký lại
    assert rules.decode_template("sface-2021dec.không-phải-base64") is None
    assert rules.decode_template(rules.encode_template([0.0, 0.0])) is None
    assert rules.decode_template("") is None


def test_mean_vector_is_unit_length():
    v = rules.mean_vector([ALICE, ALICE_OTHER_LIGHT])
    assert math.isclose(sum(x * x for x in v), 1.0, rel_tol=1e-9)


# ── Đăng ký ─────────────────────────────────────────────────────────────────────────────────────────────────────

def test_enroll_builds_a_template_only_from_frontal_frames_after_liveness(shots):
    result = enroll(shots, b"alice", b"alice-2", b"alice-left", b"alice-left",
                    challenge=Challenge.TURN_LEFT)
    assert result.error_code is None and result.image_count == 2
    vector = rules.decode_template(result.template)
    assert rules.cosine(vector, ALICE) > 0.95


def test_enroll_needs_at_least_two_frames(shots):
    result = enroll(shots, b"alice")
    assert (result.template, result.error_code, result.image_index) == (None, "LIVENESS_FAILED", None)


def test_enroll_rejects_a_photo_held_still(shots):
    assert enroll(shots, b"alice", b"alice", b"alice").error_code == "LIVENESS_FAILED"


def test_enroll_rejects_turning_the_wrong_way(shots):
    result = enroll(shots, b"alice", b"alice-right", challenge=Challenge.TURN_LEFT)
    assert result.error_code == "LIVENESS_FAILED"


def test_enroll_needs_one_frontal_frame(shots):
    result = enroll(shots, b"alice-side", b"alice-side")
    assert (result.error_code, result.image_index) == ("FACE_NOT_FRONTAL", 1)


@pytest.mark.parametrize("keys, code, index", [
    ((b"alice", b"empty"), "FACE_NOT_FOUND", 2),
    ((b"two", b"alice-left"), "MULTIPLE_FACES", 1),
    ((b"blurry", b"alice-left"), "FACE_BLURRY", 1),
    ((b"alice", b"bob"), "FACE_INCONSISTENT", 2),
    ((b"alice", b"broken"), "INVALID_IMAGE", 2),
])
def test_enroll_reports_which_photo_cannot_be_used(shots, keys, code, index):
    result = enroll(shots, *keys)
    assert (result.template, result.error_code, result.image_index) == (None, code, index)


# ── Xác minh ────────────────────────────────────────────────────────────────────────────────────────────────────

def test_single_photo_of_the_same_person_matches_without_liveness(shots):
    result = verify(shots, [b"alice-2"], alice_template())
    assert result.matched and result.error_code is None and result.score > rules.MATCH_THRESHOLD
    assert (result.liveness_checked, result.liveness_passed) == (False, None)


def test_another_person_does_not_match(shots):
    result = verify(shots, [b"bob"], alice_template())
    assert not result.matched and result.error_code == "FACE_MISMATCH" and result.score < rules.MATCH_THRESHOLD


def test_turning_the_head_passes_liveness(shots):
    result = verify(shots, [b"alice", b"alice-left"], alice_template(), Challenge.TURN_LEFT)
    assert result.matched and (result.liveness_checked, result.liveness_passed) == (True, True)


def test_a_photo_held_still_fails_liveness(shots):
    result = verify(shots, [b"alice", b"alice", b"alice"], alice_template())
    assert not result.matched and result.error_code == "LIVENESS_FAILED" and result.liveness_passed is False


def test_turning_the_wrong_way_fails_liveness(shots):
    result = verify(shots, [b"alice", b"alice-right"], alice_template(), Challenge.TURN_LEFT)
    assert result.error_code == "LIVENESS_FAILED"


def test_frames_of_different_people_are_rejected(shots):
    result = verify(shots, [b"alice", b"bob"], alice_template())
    assert result.error_code == "FACE_INCONSISTENT" and result.image_index == 2


def test_a_frame_without_face_is_reported(shots):
    result = verify(shots, [b"alice", b"empty"], alice_template())
    assert (result.matched, result.error_code, result.image_index, result.score) == (False, "FACE_NOT_FOUND", 2, None)


def test_matching_needs_one_frontal_frame(shots):
    assert verify(shots, [b"alice-side"], alice_template()).error_code == "FACE_NOT_FRONTAL"


@pytest.mark.parametrize("template", ["rác", rules.encode_template([1.0, 0.0])])   # hỏng / khác số chiều
def test_bad_template_is_rejected(shots, template):
    assert verify(shots, [b"alice"], template).error_code == "TEMPLATE_INVALID"


# ── API ─────────────────────────────────────────────────────────────────────────────────────────────────────────

def b64(key: bytes) -> str:
    return base64.b64encode(key).decode()


def client(shots, **settings):
    s = Settings(**{"api_key": "", "max_upload_mb": 1.0, **settings})
    faces = FaceScan(EnrollFace(shots, shots, shots), VerifyFace(shots, shots, shots))
    return TestClient(create_app(recognizer([]), s, faces=faces), raise_server_exceptions=False)


def test_enroll_api_returns_the_template(shots):
    r = client(shots).post("/api/v1/faces/enroll", json={
        "images": [b64(b"alice"), "data:image/jpeg;base64," + b64(b"alice-2"), b64(b"alice-left")],
        "challenge": "turnLeft"})
    assert r.status_code == 200
    body = r.json()
    assert body["success"] is True and body["errorCode"] is None
    assert set(body["data"]) == {"template", "imageCount"} and body["data"]["imageCount"] == 2
    assert body["data"]["template"].startswith("sface-2021dec.")


def test_enroll_api_says_which_photo_failed(shots):
    r = client(shots).post("/api/v1/faces/enroll", json={"images": [b64(b"alice"), b64(b"empty")]})
    assert r.status_code == 400
    body = r.json()
    assert body["errorCode"] == "FACE_NOT_FOUND" and body["message"].startswith("Ảnh 2: ") and body["data"] is None


@pytest.mark.parametrize("payload, code", [
    ({"images": [b64(b"alice")]}, "INVALID_REQUEST"),
    ({"images": [b64(b"alice"), b64(b"alice"), b64(b"alice")]}, "LIVENESS_FAILED"),
    ({"images": [b64(b"alice"), b64(b"alice-left")], "challenge": "nod"}, "INVALID_REQUEST"),
])
def test_enroll_api_rejects_invalid_or_non_live_sequences(shots, payload, code):
    r = client(shots).post("/api/v1/faces/enroll", json=payload)
    assert r.status_code == 400 and r.json()["errorCode"] == code


def test_verify_api_match(shots):
    r = client(shots).post("/api/v1/faces/verify", json={
        "template": alice_template(), "images": [b64(b"alice"), b64(b"alice-left")], "challenge": "turnLeft"})
    assert r.status_code == 200
    body = r.json()
    assert body["success"] is True and body["errorCode"] is None and body["message"] == "Khuôn mặt khớp."
    assert set(body["data"]) == {"matched", "score", "threshold", "livenessChecked", "livenessPassed"}
    assert body["data"]["matched"] is True and body["data"]["livenessPassed"] is True


def test_verify_api_mismatch_is_200_with_error_code(shots):
    r = client(shots).post("/api/v1/faces/verify", json={"template": alice_template(), "images": [b64(b"bob")]})
    assert r.status_code == 200
    body = r.json()
    assert body["errorCode"] == "FACE_MISMATCH" and body["data"]["matched"] is False


@pytest.mark.parametrize("payload, code", [
    ({"template": "rác", "images": [b64(b"alice")]}, "TEMPLATE_INVALID"),
    ({"template": "sface-2021dec.AAAAPw==", "images": [b64(b"broken")]}, "INVALID_IMAGE"),
    ({"template": "x", "images": [b64(b"alice")] * 6}, "INVALID_REQUEST"),
    ({"template": "x", "images": [b64(b"alice")], "challenge": "nod"}, "INVALID_REQUEST"),
    ({"images": [b64(b"alice")]}, "INVALID_REQUEST"),
])
def test_verify_api_bad_requests_are_400(shots, payload, code):
    r = client(shots).post("/api/v1/faces/verify", json=payload)
    assert r.status_code == 400 and r.json()["errorCode"] == code


def test_face_api_requires_the_api_key(shots):
    c = client(shots, api_key="bi-mat")
    payload = {"images": [b64(b"alice"), b64(b"alice-left")], "challenge": "turnLeft"}
    assert c.post("/api/v1/faces/enroll", json=payload).status_code == 401
    ok = c.post("/api/v1/faces/enroll", json=payload, headers={"X-Api-Key": "bi-mat"})
    assert ok.status_code == 200


def test_face_routes_are_off_without_models():
    app = TestClient(create_app(recognizer([]), Settings(api_key="")))
    assert app.post("/api/v1/faces/enroll", json={"images": ["x"]}).status_code == 404


def test_face_swagger_examples_match_the_response_schemas():
    from app.api import examples as ex

    def values(block):
        return [e["value"] for e in block["content"]["application/json"]["examples"].values()]

    for model, block in ((ApiResponse[FaceEnrollment], ex.ENROLL_200), (ApiResponse[FaceVerification], ex.VERIFY_200),
                         (ApiResponse[dict], ex.ENROLL_400), (ApiResponse[dict], ex.VERIFY_400)):
        for value in values(block):
            model.model_validate(value)
    for value in values(ex.VERIFY_200):
        assert value["data"]["matched"] == (value["errorCode"] is None)
    codes = {v["errorCode"] for v in values(ex.VERIFY_200) + values(ex.ENROLL_400) + values(ex.VERIFY_400)} - {None}
    from app.api.server import MESSAGES
    assert codes <= set(MESSAGES) | {"INVALID_REQUEST"}
