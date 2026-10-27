"""engines.py: đọc WAV, chọn engine, và từng engine với thư viện / API giả (không tải model, không gọi mạng)."""
import io
import json
import sys
import types
import urllib.error
import wave

import numpy as np
import pytest

import engines


def write_wav(path, samples, rate=16_000, channels=1, width=2):
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(channels)
        w.setsampwidth(width)
        w.setframerate(rate)
        w.writeframes(np.asarray(samples, dtype=np.int16 if width == 2 else np.uint8).tobytes())
    return path


def test_audio_seconds(tmp_path):
    assert engines.audio_seconds(write_wav(tmp_path / "a.wav", np.zeros(8000))) == 0.5


def test_read_pcm16_mono_normalizes_downmixes_and_resamples(tmp_path):
    mono = engines.read_pcm16_mono(write_wav(tmp_path / "m.wav", [16384, -16384, 0, 0]))
    assert mono.dtype == np.float32 and mono[0] == pytest.approx(0.5) and mono[1] == pytest.approx(-0.5)
    stereo = engines.read_pcm16_mono(write_wav(tmp_path / "s.wav", [32767, -32767, 100, 100], channels=2))
    assert len(stereo) == 2 and stereo[0] == pytest.approx(0.0, abs=1e-3)
    resampled = engines.read_pcm16_mono(write_wav(tmp_path / "r.wav", np.zeros(8000), rate=8000))
    assert len(resampled) == 16000


def test_read_pcm16_mono_rejects_other_sample_widths(tmp_path):
    with pytest.raises(ValueError, match="16-bit"):
        engines.read_pcm16_mono(write_wav(tmp_path / "u8.wav", [128] * 10, width=1))


def test_base_engine_must_be_implemented():
    with pytest.raises(NotImplementedError):
        engines.Engine().transcribe(None)


def test_browser_engine_reads_transcripts_saved_next_to_the_recording(tmp_path):
    folder = tmp_path / "real" / "an-quiet"
    wav = write_wav(folder / "s01.wav", np.zeros(10))
    write_wav(folder / "s02.wav", np.zeros(10))
    (folder / "browser.json").write_text(json.dumps({"s01": {"transcript": "tìm bãi đỗ", "latencyMs": 420}}),
                                         encoding="utf-8")
    engine = engines.create("browser")
    assert engine.transcribe(wav) == "tìm bãi đỗ" and engine.last_latency_ms == 420 and not engine.replayable
    with pytest.raises(LookupError):
        engine.transcribe(folder / "s02.wav")
    with pytest.raises(LookupError):                              # thư mục không có browser.json
        engine.transcribe(write_wav(tmp_path / "other" / "s01.wav", np.zeros(10)))


def test_whisper_engine_passes_samples_language_and_hint(tmp_path, monkeypatch):
    calls = {}

    class WhisperModel:
        def __init__(self, size, device, compute_type):
            calls["init"] = (size, device, compute_type)

        def transcribe(self, audio, **kwargs):
            calls["kwargs"] = kwargs
            calls["samples"] = len(audio)
            return [types.SimpleNamespace(text=" tìm "), types.SimpleNamespace(text="bãi đỗ ")], None

    monkeypatch.setitem(sys.modules, "faster_whisper", types.SimpleNamespace(WhisperModel=WhisperModel))
    engine = engines.create("whisper:medium+hint")
    assert engine.name == "whisper:medium+hint" and calls["init"] == ("medium", "cpu", "int8")
    assert engine.transcribe(write_wav(tmp_path / "a.wav", np.zeros(1600))) == "tìm bãi đỗ"
    assert calls["kwargs"]["language"] == "vi" and calls["kwargs"]["initial_prompt"] == engines.DOMAIN_HINT
    assert engines.create("whisper").name == "whisper:small"


def test_phowhisper_engine(tmp_path, monkeypatch):
    def pipeline(task, model, device):
        assert task == "automatic-speech-recognition" and model == "vinai/PhoWhisper-small"
        return lambda data, generate_kwargs: {"text": "  đặt chỗ  "}

    monkeypatch.setitem(sys.modules, "transformers", types.SimpleNamespace(pipeline=pipeline))
    engine = engines.create("phowhisper")
    assert engine.name == "phowhisper:small"
    assert engine.transcribe(write_wav(tmp_path / "a.wav", np.zeros(10))) == "đặt chỗ"
    with pytest.raises(ValueError, match="hint"):
        engines.create("phowhisper:small+hint")


def test_unknown_engine_is_rejected():
    with pytest.raises(ValueError, match="unsupported"):
        engines.create("vosk:big")


# ───────────────────────── Gemini ─────────────────────────

@pytest.fixture
def gemini_settings(tmp_path, monkeypatch):
    """Cấu hình Gemini mẫu đặt đúng chỗ engines.py đọc: <service>/src/SmartParking.Assistant.Api/appsettings.json."""
    stt = tmp_path / "stt"
    api = tmp_path / "src" / "SmartParking.Assistant.Api"
    api.mkdir(parents=True)
    (api / "appsettings.json").write_text(json.dumps({"Gemini": {
        "BaseUrl": "https://gemini.test/v1beta/",
        "Models": [{"Name": "flash-lite", "ThinkingBudget": 0}, {"Name": "pro", "ThinkingLevel": "low"}]}}),
        encoding="utf-8")
    monkeypatch.setattr(engines, "HERE", stt)
    monkeypatch.setenv("GEMINI_API_KEY", "test-key")
    return tmp_path


class FakeResponse(io.BytesIO):
    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


def _gemini_reply(*parts):
    return FakeResponse(json.dumps({"candidates": [{"content": {"parts": list(parts)}}]}).encode())


def test_gemini_engine_needs_an_api_key(monkeypatch):
    monkeypatch.delenv("GEMINI_API_KEY", raising=False)
    with pytest.raises(RuntimeError, match="GEMINI_API_KEY"):
        engines.create("gemini")


def test_gemini_engine_builds_the_request_and_skips_thoughts(gemini_settings, tmp_path, monkeypatch):
    seen = {}

    def urlopen(request, timeout):
        seen["url"], seen["headers"] = request.full_url, dict(request.header_items())
        seen["body"] = json.loads(request.data)
        return _gemini_reply({"text": "đang nghĩ", "thought": True}, {"text": "huỷ chỗ đã đặt"})

    monkeypatch.setattr(engines.urllib.request, "urlopen", urlopen)
    engine = engines.create("gemini:pro+hint")
    assert engine.name == "gemini:pro+hint"
    assert engine.transcribe(write_wav(tmp_path / "a.wav", np.zeros(10))) == "huỷ chỗ đã đặt"
    assert seen["url"] == "https://gemini.test/v1beta/models/pro:generateContent"
    assert seen["headers"]["X-goog-api-key"] == "test-key"
    assert seen["body"]["generationConfig"]["thinkingConfig"] == {"thinkingLevel": "low"}
    assert "Ngữ cảnh" in seen["body"]["contents"][0]["parts"][0]["text"]
    assert engine.last_latency_ms is not None
    assert engines.create("gemini:flash-lite")._thinking == {"thinkingBudget": 0}


def test_gemini_engine_retries_quota_errors_then_gives_up_on_others(gemini_settings, tmp_path, monkeypatch):
    sleeps = []
    monkeypatch.setattr(engines.time, "sleep", sleeps.append)
    answers = [urllib.error.HTTPError("u", 429, "quota", {}, io.BytesIO(b"slow down")),
               _gemini_reply({"text": "ok"})]

    def urlopen(request, timeout):
        item = answers.pop(0)
        if isinstance(item, Exception):
            raise item
        return item

    monkeypatch.setattr(engines.urllib.request, "urlopen", urlopen)
    wav = write_wav(tmp_path / "a.wav", np.zeros(10))
    engine = engines.create("gemini:flash-lite")
    assert engine.transcribe(wav) == "ok" and sleeps == [20]

    def broken(request, timeout):
        raise urllib.error.HTTPError("u", 400, "bad", {}, io.BytesIO(b"bad request"))

    monkeypatch.setattr(engines.urllib.request, "urlopen", broken)
    with pytest.raises(RuntimeError, match="HTTP 400"):
        engine.transcribe(wav)
