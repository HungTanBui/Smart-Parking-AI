"""run_bench.py, make_synthetic.py và phần còn lại của record_server.py – engine / giọng đọc / mạng đều là bản giả."""
import io
import json
import shutil
import sys
import types
import urllib.error
import urllib.request
from pathlib import Path

import numpy as np
import pytest

import make_synthetic
import record_server
import run_bench
from test_engines import FakeResponse, write_wav

STT = Path(__file__).resolve().parents[1]


@pytest.fixture
def bench_home(tmp_path, monkeypatch):
    """Thư mục làm việc giả cho run_bench: sentences.json thật + recordings/<set>/<speaker>/<id>.wav."""
    shutil.copy(STT / "sentences.json", tmp_path / "sentences.json")
    for speaker in ("an-quiet", "binh-street"):
        for sid in ("s01", "s02"):
            write_wav(tmp_path / "recordings" / "real" / speaker / f"{sid}.wav", np.zeros(16000))
    write_wav(tmp_path / "recordings" / "synthetic" / "voice" / "s01.wav", np.zeros(8000))
    write_wav(tmp_path / "recordings" / "real" / "an-quiet" / "unknown.wav", np.zeros(10))   # không có trong sentences
    monkeypatch.setattr(run_bench, "HERE", tmp_path)
    return tmp_path


class FakeEngine:
    def __init__(self, name, replayable=True, latency=None):
        self.name, self.replayable, self._latency, self.last_latency_ms = name, replayable, latency, None

    def transcribe(self, wav):
        if wav.parent.name == "binh-street" and wav.stem == "s02":
            raise RuntimeError("network down")
        if wav.parent.parent.name == "synthetic":
            raise LookupError("no transcript")
        self.last_latency_ms = self._latency
        return {"s01": "tìm giúp mình bãi đỗ ô tô còn trống quanh đây", "s02": "sai hết"}[wav.stem]


# ───────────────────────── run_bench ─────────────────────────

def test_find_recordings_filters_by_set(bench_home):
    assert len(run_bench.find_recordings(bench_home / "recordings", None)) == 6
    assert len(run_bench.find_recordings(bench_home / "recordings", ["synthetic"])) == 1


def test_evaluate_and_summarize_score_words_chars_and_key_terms(bench_home):
    sentences = run_bench.load_sentences()
    run = {"engine": "e", "set": "real", "speaker": "an", "id": "s01", "hyp": sentences["s01"]["text"], "ms": 400,
           "audioSec": 2.0}
    perfect = run_bench.evaluate(run, sentences["s01"])
    assert perfect["wordErrors"] == 0 and perfect["keyHit"] == perfect["keyTotal"]
    rows = run_bench.summarize([perfect, run | {"error": "boom"}, perfect | {"ms": None}])
    assert rows == [{"engine": "e", "set": "real", "speaker": "an", "n": 2, "errors": 1, "wer": 0.0, "cer": 0.0,
                     "keyRecall": 100.0, "fullIntent": 100.0, "p50Ms": 400, "p95Ms": 400, "rtf": 0.2}]
    empty = run_bench.summarize([run | {"error": "boom"}])[0]
    assert empty["wer"] is None and empty["fullIntent"] is None and empty["p50Ms"] is None
    assert run_bench._percentile([1, 2, 3, 4, 100], 95) == 100


def test_main_without_recordings_returns_1(tmp_path, monkeypatch, capsys):
    shutil.copy(STT / "sentences.json", tmp_path / "sentences.json")
    monkeypatch.setattr(run_bench, "HERE", tmp_path)
    monkeypatch.setattr(sys, "argv", ["run_bench", "--engines", "browser", "--out", str(tmp_path / "o.json")])
    assert run_bench.main() == 1
    assert "No recordings" in capsys.readouterr().out


def test_main_runs_engines_resumes_and_rescores(bench_home, monkeypatch, capsys):
    made = {"fast": FakeEngine("fast"), "browser": FakeEngine("browser", replayable=False, latency=300)}
    monkeypatch.setattr(run_bench.engines, "create", lambda spec: made[spec])
    out = bench_home / "results" / "run.json"
    monkeypatch.setattr(sys, "argv", ["run_bench", "--engines", "fast", "browser", "--out", str(out)])
    assert run_bench.main() == 0
    data = json.loads(out.read_text(encoding="utf-8"))
    errors = [r for r in data["runs"] if "error" in r]
    assert len(errors) == 2 and all("network down" in r["error"] for r in errors)
    browser = [r for r in data["runs"] if r["engine"] == "browser" and "error" not in r]
    assert browser and all(r["ms"] == 300 for r in browser)
    assert "| fast | real/an-quiet |" in capsys.readouterr().out

    # Chạy lại cùng --out: chỉ chạy lại các file từng lỗi; --rescore chấm lại kết quả đã lưu
    calls = []
    made["fast"].transcribe = lambda wav: calls.append(wav) or "sai hết"
    monkeypatch.setattr(sys, "argv", ["run_bench", "--engines", "fast", "--rescore", "--sets", "real", "--out", str(out)])
    assert run_bench.main() == 0
    assert [w.parent.name for w in calls] == ["binh-street"]


# ───────────────────────── make_synthetic ─────────────────────────

def test_wav_helpers_noise_and_resample(tmp_path):
    samples = (np.sin(np.linspace(0, 100, 16000)) * 10000).astype(np.int16)
    make_synthetic.write_wav(tmp_path / "x" / "a.wav", samples)
    back = make_synthetic.read_wav(tmp_path / "x" / "a.wav")
    assert np.array_equal(back, samples)
    noisy = make_synthetic.add_noise(samples, 10, np.random.default_rng(1))
    assert noisy.dtype == np.int16 and not np.array_equal(noisy, samples)
    assert make_synthetic._resample(samples, 16_000) is samples
    assert len(make_synthetic._resample(np.zeros(24000, np.int16), 24_000)) == 16000


def test_decode_to_pcm16k_uses_pyav(tmp_path, monkeypatch):
    class Frame:
        def to_ndarray(self):
            return np.array([[1, 2, 3]], dtype=np.int16)

    class Resampler:
        def __init__(self, format, layout, rate):
            assert (format, layout, rate) == ("s16", "mono", 16_000)

        def resample(self, frame):
            return [Frame()]

    class Container:
        def __enter__(self):
            return self

        def __exit__(self, *exc):
            return False

        def decode(self, audio):
            return ["f1", "f2"]

    monkeypatch.setitem(sys.modules, "av", types.SimpleNamespace(AudioResampler=Resampler, open=lambda path: Container()))
    assert make_synthetic.decode_to_pcm16k(tmp_path / "a.wav").tolist() == [1, 2, 3] * 3


def test_windows_voice_runs_the_powershell_script_and_converts(tmp_path, monkeypatch):
    def run(cmd, check):
        jobs = json.loads(Path(cmd[-1]).read_text(encoding="utf-8"))
        assert cmd[0] == "powershell" and len(jobs) == 2
        for job in jobs:
            Path(job["path"]).write_bytes(b"RIFF")

    monkeypatch.setattr(make_synthetic.subprocess, "run", run)
    monkeypatch.setattr(make_synthetic, "decode_to_pcm16k", lambda path: np.zeros(10, np.int16))
    targets = [tmp_path / "out" / "s01.wav", tmp_path / "out" / "s02.wav"]
    make_synthetic.windows_voice([("câu 1", targets[0]), ("câu 2", targets[1])])
    assert all(t.is_file() for t in targets)


def test_gemini_voice_needs_key_and_reads_tts_settings(tmp_path, monkeypatch, capsys):
    monkeypatch.delenv("GEMINI_API_KEY", raising=False)
    with pytest.raises(SystemExit, match="GEMINI_API_KEY"):
        make_synthetic.gemini_voice([])
    api = tmp_path / "src" / "SmartParking.Assistant.Api"
    api.mkdir(parents=True)
    (api / "appsettings.json").write_text(json.dumps({"Gemini": {"BaseUrl": "https://g.test/"},
                                                      "Tts": {"Voice": "Kore", "Models": ["tts-a"]}}), encoding="utf-8")
    monkeypatch.setattr(make_synthetic, "HERE", tmp_path / "stt")
    monkeypatch.setenv("GEMINI_API_KEY", "k")
    seen = {}

    def tts(base, models, key, body):
        seen.update(base=base, models=models, voice=body["generationConfig"]["speechConfig"]["voiceConfig"])
        return np.zeros(2400, np.int16).tobytes()                    # 0,1 s ở 24 kHz

    monkeypatch.setattr(make_synthetic, "_gemini_tts", tts)
    target = tmp_path / "out" / "s01.wav"
    make_synthetic.gemini_voice([("xin chào", target)])
    assert seen["models"] == ["tts-a"] and seen["voice"]["prebuiltVoiceConfig"]["voiceName"] == "Kore"
    assert len(make_synthetic.read_wav(target)) == 1600 and "s01.wav" in capsys.readouterr().out


def test_gemini_tts_retries_then_falls_back_to_the_next_model(monkeypatch):
    import base64
    sleeps, urls = [], []
    monkeypatch.setattr(make_synthetic.time, "sleep", sleeps.append)

    def urlopen(request, timeout):
        urls.append(request.full_url)
        if "busy" in request.full_url:
            raise urllib.error.HTTPError("u", 503, "busy", {}, io.BytesIO(b""))
        if "bad" in request.full_url:
            raise urllib.error.HTTPError("u", 400, "bad", {}, io.BytesIO(b""))
        part = {"inlineData": {"data": base64.b64encode(b"\x01\x00").decode()}}
        return FakeResponse(json.dumps({"candidates": [{"content": {"parts": [part, {"text": "x"}]}}]}).encode())

    monkeypatch.setattr(make_synthetic.urllib.request, "urlopen", urlopen)
    assert make_synthetic._gemini_tts("https://g/", ["busy", "good"], "k", {}) == b"\x01\x00"
    assert sleeps == [30, 60] and urls.count("https://g/models/busy:generateContent") == 3
    with pytest.raises(RuntimeError, match="bad: HTTP 400"):
        make_synthetic._gemini_tts("https://g/", ["bad"], "k", {})


def test_make_synthetic_main_creates_clean_and_noisy_copies(tmp_path, monkeypatch, capsys):
    (tmp_path / "sentences.json").write_text(json.dumps({"sentences": [{"id": "s01", "text": "a"}, {"id": "s02", "text": "b"}]}),
                                             encoding="utf-8")
    monkeypatch.setattr(make_synthetic, "HERE", tmp_path)
    made = []

    def voice(jobs):
        for _, target in jobs:
            made.append(target.name)
            make_synthetic.write_wav(target, np.full(1600, 1000, np.int16))

    monkeypatch.setattr(make_synthetic, "VOICES", {"fake": voice})
    monkeypatch.setattr(sys, "argv", ["make_synthetic", "--voices", "fake", "--snr", "5"])
    assert make_synthetic.main() == 0
    assert made == ["s01.wav", "s02.wav"]
    assert (tmp_path / "recordings" / "synthetic" / "fake-noise5db" / "s02.wav").is_file()
    made.clear()
    assert make_synthetic.main() == 0 and made == []                # đã có đủ file → không tạo lại
    assert "fake: 2/2 sentences" in capsys.readouterr().out


# ───────────────────────── record_server (phần còn lại) ─────────────────────────

def _get(url):
    try:
        with urllib.request.urlopen(url) as r:
            return r.status, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.read()


def test_record_server_serves_pages_and_rejects_unknown_paths(tmp_path, monkeypatch):
    import threading
    from http.server import ThreadingHTTPServer
    monkeypatch.setattr(record_server, "ROOT", tmp_path)
    httpd = ThreadingHTTPServer(("127.0.0.1", 0), record_server.Handler)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()
    base = f"http://127.0.0.1:{httpd.server_address[1]}"
    try:
        assert _get(base + "/")[0] == 200
        assert json.loads(_get(base + "/sentences.json")[1])["sentences"]
        assert _get(base + "/nope")[0] == 404
        assert _get(base + "/api/status?folder=Bad%20Name")[0] == 400
        assert json.loads(_get(base + "/api/status?folder=an-quiet")[1]) == {"recorded": []}
        post = urllib.request.Request(base + "/api/other", data=b"{}", method="POST")
        assert _get(post)[0] == 404
        huge = urllib.request.Request(base + "/api/recordings", data=b"", method="POST")
        assert _get(huge)[0] == 413
    finally:
        httpd.shutdown()


def test_record_server_main_stops_on_ctrl_c(monkeypatch, capsys):
    class Server:
        def __init__(self, address, handler):
            self.address = address

        def serve_forever(self):
            raise KeyboardInterrupt

    monkeypatch.setattr(record_server, "ThreadingHTTPServer", Server)
    monkeypatch.setattr(sys, "argv", ["record_server", "5099"])
    assert record_server.main() == 0
    assert "http://localhost:5099" in capsys.readouterr().out
