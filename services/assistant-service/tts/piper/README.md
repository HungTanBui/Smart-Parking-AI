# Piper – self-hosted Vietnamese voice

[Piper](https://github.com/OHF-Voice/piper1-gpl) runs on CPU, **free, unlimited, no key or card needed**,
and data stays on the machine. assistant-service uses Piper as the last step of the server-side voice chain
(`Tts:Providers` = Azure → **Piper**): with no Azure key or an exhausted quota there is still a voice.

## Running on a dev machine

```powershell
cd services/assistant-service/tts/piper
.\start_piper.ps1          # first run: creates .venv, installs piper-tts, downloads the voice (~63 MB) – afterwards it just starts
```

The server listens on `http://127.0.0.1:5002` (localhost only – Piper has no authentication). assistant-service calls it via
`Piper:BaseUrl`; Piper not running is not an error either: the server switches straight to the browser's voice.

Quick test: `POST http://127.0.0.1:5002/synthesize` with body `{"text": "xin chào"}` → a WAV file.

## Docker Compose

The `piper` service in `docker-compose.yml` builds from the `Dockerfile` here (the voice is downloaded at build time, exposed only on
the compose internal network).

## Voices & quality (measured 06/10/2026, played back through STT)

| Voice | Key phrases heard correctly | Speed (Ryzen 5 laptop, CPU) |
|---|---|---|
| **vi_VN-vais1000-medium** (default) | digits sent as-is: 5/6 (numbers misread) · numbers spelled out: **6/6** (heard by Gemini STT) / 3/6 (heard by Whisper) | ~0.2 s / sentence |
| vi_VN-25hours_single-low | 0/6 | ~0,3 s |
| vi_VN-vivos-x_low | 1/6 | ~0,3 s |

Piper misreads numbers with "lăm"/"mốt" ("15 phút" → "mười phút"), so `PiperTtsClient` spells numbers out before sending
(`VietnameseNumbers.Spell`: money, times, plates read character by character). The voice is less natural than Azure – it's the safety net.

Note: piper-tts is GPL-3.0 and runs as a **separate process** (called over HTTP), not linked into the .NET code. The
`vais1000` voice is trained on the VAIS-1000 dataset – check the voice's MODEL_CARD on Hugging Face (rhasspy/piper-voices)
before commercial use.
