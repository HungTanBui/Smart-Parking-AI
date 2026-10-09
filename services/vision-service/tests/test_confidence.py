"""Ngưỡng tự động chấp nhận (SRS > 90 %) và bỏ phiếu nhiều khung hình."""
import base64

from fastapi.testclient import TestClient

from app.api.server import create_app
from app.application.recognize_burst import RecognizeBurst
from app.core.config import Settings
from app.domain.vote import FrameReading, vote
from tests.fakes import recognizer

IMG = base64.b64encode(b"img").decode()


def test_below_ninety_percent_needs_staff_even_without_corrections():
    r = recognizer([("51F-888.38", 0.85)]).execute(b"img")
    assert not r.accepted and r.needs_review and r.plate_candidate == "51F-888.38"
    assert recognizer([("51F-888.38", 0.93)]).execute(b"img").accepted


def test_vote_needs_two_agreeing_frames_and_no_confident_conflict():
    ok = FrameReading("51F-888.38", 0.95, True)
    assert vote([ok, FrameReading("51F888.38", 0.7, False), FrameReading(None, 0, False)]).accepted
    assert vote([ok]).accepted                                   # 1 khung duy nhất: như nhận diện 1 ảnh
    lonely = vote([ok, FrameReading(None, 0, False), FrameReading(None, 0, False)])
    assert not lonely.accepted and lonely.plate_candidate == "51F-888.38"
    clash = vote([ok, ok, FrameReading("51F-888.88", 0.96, True)])
    assert not clash.accepted and clash.conflict
    assert vote([]).plate_candidate is None


class Frames:
    """Bản giả RecognizePlate: trả lần lượt các kết quả cho từng khung."""

    def __init__(self, *segment_lists):
        self.items = [recognizer(list(s)).execute(b"img") for s in segment_lists]

    def execute(self, _):
        return self.items.pop(0)


def test_burst_accepts_when_frames_agree():
    burst = RecognizeBurst(Frames([("51F-888.38", 0.95)], [("51F-888.38", 0.8)], [("HELLO", 0.9)]))
    result = burst.execute([b"a", b"b", b"c"])
    assert result.vote.accepted and result.vote.agreeing == 2 and result.error_code is None


def test_burst_api_envelope_and_validation():
    app = create_app(recognizer([("51F-888.38", 0.95)]), Settings(api_key=""))
    client = TestClient(app, raise_server_exceptions=False)
    ok = client.post("/api/v1/plates/recognize-burst", json={"images": [IMG, IMG, IMG]})
    assert ok.status_code == 200 and ok.json()["data"]["agreeingFrames"] == 3
    assert client.post("/api/v1/plates/recognize-burst", json={"images": []}).status_code == 400
