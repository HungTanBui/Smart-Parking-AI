"""The STT engines being compared. Each engine: transcribe(wav_path) -> text. Heavy libraries are imported only when used.

Pick an engine with the string `kind:param[+hint]`:
  browser                         – Web Speech API transcript saved by recorder.html while recording (can't be re-run)
  whisper:small | whisper:medium | whisper:large-v3-turbo   – faster-whisper, CPU int8, self-hosted
  phowhisper:small | phowhisper:medium                      – vinai/PhoWhisper (Whisper fine-tuned for Vietnamese), self-hosted
  gemini:gemini-3.1-flash-lite    – Gemini takes the audio directly (needs GEMINI_API_KEY)
  "+hint": parking-domain context hint (Whisper's initial_prompt / an instruction for Gemini).
"""
from __future__ import annotations

import base64
import json
import os
import time
import urllib.error
import urllib.request
import wave
from pathlib import Path

HERE = Path(__file__).resolve().parent
DOMAIN_HINT = ("Người dùng nói với trợ lý ứng dụng bãi đỗ xe: tìm bãi gửi xe, đặt chỗ, huỷ, tính phí, chỉ đường, "
               "biển số xe như 51K-123.45, giờ như 8 giờ sáng mai, tiền như 30 nghìn.")


class Engine:
    name: str
    replayable = True        # False: the result already exists from recording time (browser)
    last_latency_ms: float | None = None   # set it when the engine measures latency more precisely itself; None = measured outside

    def transcribe(self, wav: Path) -> str:
        raise NotImplementedError


def audio_seconds(wav: Path) -> float:
    with wave.open(str(wav), "rb") as w:
        return w.getnframes() / w.getframerate()


def read_pcm16_mono(wav: Path, rate: int = 16_000):
    """float32 array in [-1, 1], mono, resampled to `rate` Hz."""
    import numpy as np
    with wave.open(str(wav), "rb") as w:
        if w.getsampwidth() != 2:
            raise ValueError(f"{wav}: 16-bit PCM WAV required")
        data = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float32) / 32768
        if w.getnchannels() > 1:
            data = data.reshape(-1, w.getnchannels()).mean(axis=1)
        source_rate = w.getframerate()
    if source_rate != rate:
        positions = np.arange(0, len(data), source_rate / rate)
        data = np.interp(positions, np.arange(len(data)), data).astype(np.float32)
    return data


class BrowserEngine(Engine):
    """Reads browser.json next to the wav file: {"s01": {"transcript": "...", "latencyMs": 420, "userAgent": "..."}}."""
    replayable = False

    def __init__(self) -> None:
        self.name = "browser"
        self._cache: dict[Path, dict] = {}

    def transcribe(self, wav: Path) -> str:
        folder = wav.parent
        if folder not in self._cache:
            file = folder / "browser.json"
            self._cache[folder] = json.loads(file.read_text(encoding="utf-8")) if file.exists() else {}
        entry = self._cache[folder].get(wav.stem)
        if entry is None:
            raise LookupError("no browser transcript for this file")
        self.last_latency_ms = entry.get("latencyMs")
        return entry.get("transcript", "")


class WhisperEngine(Engine):
    def __init__(self, size: str, hint: bool) -> None:
        from faster_whisper import WhisperModel
        self.name = f"whisper:{size}" + ("+hint" if hint else "")
        self._hint = DOMAIN_HINT if hint else None
        self._model = WhisperModel(size, device="cpu", compute_type="int8")

    def transcribe(self, wav: Path) -> str:
        # Pass a 16 kHz sample array instead of a path: faster-whisper 1.2.1 calls av.open() with a parameter av 19 removed.
        audio = read_pcm16_mono(wav, rate=16_000)
        segments, _ = self._model.transcribe(audio, language="vi", beam_size=5, initial_prompt=self._hint,
                                             condition_on_previous_text=False)
        return " ".join(s.text.strip() for s in segments)


class PhoWhisperEngine(Engine):
    def __init__(self, size: str, hint: bool) -> None:
        from transformers import pipeline
        if hint:
            raise ValueError("phowhisper doesn't support +hint yet")
        self.name = f"phowhisper:{size}"
        self._pipe = pipeline("automatic-speech-recognition", model=f"vinai/PhoWhisper-{size}", device="cpu")

    def transcribe(self, wav: Path) -> str:
        result = self._pipe({"raw": read_pcm16_mono(wav), "sampling_rate": 16_000},
                            generate_kwargs={"language": "vi", "task": "transcribe"})
        return result["text"].strip()


class GeminiEngine(Engine):
    """Gemini reads the audio directly. Thinking settings are copied from assistant-service's appsettings.json."""

    def __init__(self, model: str, hint: bool) -> None:
        self._key = os.environ.get("GEMINI_API_KEY", "")
        if not self._key:
            raise RuntimeError("GEMINI_API_KEY environment variable is missing")
        self.name = f"gemini:{model}" + ("+hint" if hint else "")
        self._model = model
        settings = json.loads((HERE.parent / "src/SmartParking.Assistant.Api/appsettings.json").read_text(encoding="utf-8"))
        gemini = settings["Gemini"]
        self._base = gemini["BaseUrl"]
        cfg = next((m for m in gemini["Models"] if m["Name"] == model), {})
        self._thinking = ({"thinkingLevel": cfg["ThinkingLevel"]} if cfg.get("ThinkingLevel")
                          else {"thinkingBudget": cfg.get("ThinkingBudget", 0)})
        self._prompt = ("Chép lại nguyên văn lời nói tiếng Việt trong đoạn âm thanh. Chỉ trả về đúng câu nói, "
                        "không giải thích, không thêm dấu ngoặc." + (" Ngữ cảnh: " + DOMAIN_HINT if hint else ""))

    def transcribe(self, wav: Path) -> str:
        body = {
            "contents": [{"role": "user", "parts": [
                {"text": self._prompt},
                {"inline_data": {"mime_type": "audio/wav", "data": base64.b64encode(wav.read_bytes()).decode()}},
            ]}],
            "generationConfig": {"temperature": 0, "thinkingConfig": self._thinking},
        }
        request = urllib.request.Request(
            f"{self._base}models/{self._model}:generateContent", data=json.dumps(body).encode(),
            headers={"Content-Type": "application/json", "x-goog-api-key": self._key}, method="POST")
        for attempt in range(3):
            started = time.perf_counter()
            try:
                with urllib.request.urlopen(request, timeout=60) as response:
                    data = json.loads(response.read())
                # Latency counts only the successful call – free-tier quota waits are not added.
                self.last_latency_ms = round((time.perf_counter() - started) * 1000)
                break
            except urllib.error.HTTPError as e:
                if e.code in (429, 503) and attempt < 2:      # per-minute quota exhausted / overloaded: wait and retry
                    time.sleep(20 * (attempt + 1))
                    continue
                raise RuntimeError(f"HTTP {e.code}: {e.read()[:200]!r}") from None
        parts = data["candidates"][0]["content"].get("parts", [])
        return " ".join(p.get("text", "") for p in parts if not p.get("thought")).strip()


def create(spec: str) -> Engine:
    hint = spec.endswith("+hint")
    kind, _, arg = spec.removesuffix("+hint").partition(":")
    if kind == "browser":
        return BrowserEngine()
    if kind == "whisper":
        return WhisperEngine(arg or "small", hint)
    if kind == "phowhisper":
        return PhoWhisperEngine(arg or "small", hint)
    if kind == "gemini":
        return GeminiEngine(arg or "gemini-3.1-flash-lite", hint)
    raise ValueError(f"unsupported engine: {spec}")
