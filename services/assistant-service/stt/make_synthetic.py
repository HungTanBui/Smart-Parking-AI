"""Creates a SYNTHETIC recording set (machine voices) to try the measuring pipeline before real speakers are available.

    python make_synthetic.py                         # both voices → recordings/synthetic/<voice>/ and <voice>-noise10db/
    python make_synthetic.py --voices windows-an     # Windows voice only (no key needed)

Voices:
  windows-an    – Windows' built-in Vietnamese voice "Microsoft An" (old style, a bit robotic) – via windows_tts.ps1
  gemini-kore   – Gemini TTS, the same model/voice assistant-service uses (needs GEMINI_API_KEY)
Machine voices are clear, even and never hesitate → scores come out BETTER than reality; final conclusions must rely on the `real` set
(real people reading via recorder.html). The "-noise10db" copies add white noise at 10 dB SNR to see which engine copes worst with noise.
"""
from __future__ import annotations

import argparse
import base64
import json
import os
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import wave
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
RATE = 16_000


def windows_voice(jobs: list[tuple[str, Path]]) -> None:
    with tempfile.TemporaryDirectory() as tmp:
        raw = [{"text": text, "path": str(Path(tmp) / f"{i}.wav")} for i, (text, _) in enumerate(jobs)]
        job_file = Path(tmp) / "jobs.json"
        job_file.write_text(json.dumps(raw, ensure_ascii=False), encoding="utf-8")
        subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        str(HERE / "windows_tts.ps1"), "-Jobs", str(job_file)], check=True)
        for item, (_, target) in zip(raw, jobs):
            write_wav(target, decode_to_pcm16k(Path(item["path"])))


def gemini_voice(jobs: list[tuple[str, Path]]) -> None:
    key = os.environ.get("GEMINI_API_KEY", "")
    if not key:
        raise SystemExit("gemini-kore needs the GEMINI_API_KEY environment variable")
    settings = json.loads((HERE.parent / "src/SmartParking.Assistant.Api/appsettings.json").read_text(encoding="utf-8"))
    base, tts = settings["Gemini"]["BaseUrl"], settings["Tts"]
    for text, target in jobs:
        body = {"contents": [{"parts": [{"text": text}]}],
                "generationConfig": {"responseModalities": ["AUDIO"], "speechConfig": {
                    "voiceConfig": {"prebuiltVoiceConfig": {"voiceName": tts["Voice"]}}}}}
        pcm = _gemini_tts(base, tts["Models"], key, body)
        frame = np.frombuffer(pcm, dtype=np.int16)          # PCM 16-bit 24 kHz
        write_wav(target, _resample(frame, 24_000))
        print(f"  {target.name}", flush=True)


def _gemini_tts(base: str, models: list[str], key: str, body: dict) -> bytes:
    last = None
    for model in models:
        for attempt in range(3):
            request = urllib.request.Request(f"{base}models/{model}:generateContent", data=json.dumps(body).encode(),
                                             headers={"Content-Type": "application/json", "x-goog-api-key": key})
            try:
                with urllib.request.urlopen(request, timeout=60) as response:
                    data = json.loads(response.read())
                parts = data["candidates"][0]["content"]["parts"]
                return b"".join(base64.b64decode(p["inlineData"]["data"]) for p in parts if "inlineData" in p)
            except urllib.error.HTTPError as e:
                last = f"{model}: HTTP {e.code}"
                if e.code in (429, 503) and attempt < 2:
                    time.sleep(30 * (attempt + 1))
                    continue
                break
    raise RuntimeError(f"Gemini TTS failed ({last})")


def _resample(samples: np.ndarray, rate: int) -> np.ndarray:
    if rate == RATE:
        return samples
    positions = np.arange(0, len(samples), rate / RATE)
    return np.interp(positions, np.arange(len(samples)), samples.astype(np.float64)).astype(np.int16)


def decode_to_pcm16k(path: Path) -> np.ndarray:
    import av
    resampler = av.AudioResampler(format="s16", layout="mono", rate=RATE)
    chunks = []
    with av.open(str(path)) as container:
        for frame in container.decode(audio=0):
            chunks.extend(out.to_ndarray().reshape(-1) for out in resampler.resample(frame))
        chunks.extend(out.to_ndarray().reshape(-1) for out in resampler.resample(None))
    return np.concatenate(chunks).astype(np.int16)


def add_noise(samples: np.ndarray, snr_db: float, rng: np.random.Generator) -> np.ndarray:
    signal = samples.astype(np.float64)
    noise_power = np.mean(signal ** 2) / 10 ** (snr_db / 10)
    noisy = signal + rng.normal(0, np.sqrt(noise_power), len(signal))
    return np.clip(noisy, -32768, 32767).astype(np.int16)


def read_wav(path: Path) -> np.ndarray:
    with wave.open(str(path), "rb") as w:
        return np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16)


def write_wav(path: Path, samples: np.ndarray) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(samples.astype(np.int16).tobytes())


VOICES = {"windows-an": windows_voice, "gemini-kore": gemini_voice}


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--voices", nargs="+", default=list(VOICES), choices=list(VOICES))
    parser.add_argument("--snr", type=float, default=10)
    args = parser.parse_args()
    sentences = json.loads((HERE / "sentences.json").read_text(encoding="utf-8"))["sentences"]
    rng = np.random.default_rng(42)
    root = HERE / "recordings" / "synthetic"
    for voice in args.voices:
        jobs = [(s["text"], root / voice / f"{s['id']}.wav") for s in sentences]
        todo = [job for job in jobs if not job[1].exists()]
        if todo:
            VOICES[voice](todo)
        for _, clean in jobs:
            noisy = root / f"{voice}-noise{args.snr:g}db" / clean.name
            if clean.exists() and not noisy.exists():
                write_wav(noisy, add_noise(read_wav(clean), args.snr, rng))
        print(f"{voice}: {sum(j[1].exists() for j in jobs)}/{len(jobs)} sentences", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
