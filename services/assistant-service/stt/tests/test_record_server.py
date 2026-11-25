import base64
import io
import json
import threading
import urllib.error
import urllib.request
import wave
from http.server import ThreadingHTTPServer

import pytest

import record_server


@pytest.fixture()
def server(tmp_path, monkeypatch):
    monkeypatch.setattr(record_server, "ROOT", tmp_path)
    httpd = ThreadingHTTPServer(("127.0.0.1", 0), record_server.Handler)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()
    yield f"http://127.0.0.1:{httpd.server_address[1]}", tmp_path
    httpd.shutdown()


def _wav() -> bytes:
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(16000)
        w.writeframes(b"\0\0" * 1600)
    return buf.getvalue()


def _post(base, payload):
    request = urllib.request.Request(f"{base}/api/recordings", data=json.dumps(payload).encode(),
                                     headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read())


def test_saves_wav_and_browser_transcript(server):
    base, root = server
    status, _ = _post(base, {"folder": "khoi-quiet", "id": "s01", "wavBase64": base64.b64encode(_wav()).decode(),
                             "browserTranscript": "tìm bãi đỗ", "browserLatencyMs": 300, "userAgent": "test"})
    assert status == 200
    assert (root / "khoi-quiet" / "s01.wav").read_bytes()[:4] == b"RIFF"
    index = json.loads((root / "khoi-quiet" / "browser.json").read_text(encoding="utf-8"))
    assert index["s01"]["transcript"] == "tìm bãi đỗ"
    with urllib.request.urlopen(f"{base}/api/status?folder=khoi-quiet") as response:
        assert json.loads(response.read())["recorded"] == ["s01"]


@pytest.mark.parametrize("change", [
    {"folder": "../../etc"},                 # escapes the recordings folder
    {"folder": "Khoi Quiet"},
    {"id": "s99"},                           # not in sentences.json
    {"wavBase64": base64.b64encode(b"not a wav file").decode()},
])
def test_rejects_invalid_input(server, change):
    base, root = server
    payload = {"folder": "khoi-quiet", "id": "s01", "wavBase64": base64.b64encode(_wav()).decode()} | change
    status, _ = _post(base, payload)
    assert status == 400
    assert not any(root.rglob("*.wav"))
