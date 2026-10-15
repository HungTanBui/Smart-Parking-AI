# Research: LLM API & Speech-to-Text for the voice assistant

Sprint 2 · task #7 *Research LLM API & Speech-to-Text* (AI2) · updated 06/10/2026

> Goal: choose the **LLM** (understands questions, calls Backend tools, answers) and the **STT** (speech → text) for the parking assistant, based
> on **measurements on the project's own domain**, not just vendor claims.

## 0. Summary & recommendation

> **Update 06/10/2026 – team decision: Gemini is removed from assistant-service entirely** (both LLM and voice).
> The LLM is now only the self-hosted model (smartparking-qwen); voice: Azure → Piper → browser voice. The Gemini measurements below
> stay as a **reference baseline**, no longer a recommendation. Consequence: on a CPU-only laptop each turn takes ~40 s → demos need a GPU/vLLM.

| | Recommendation | Based on |
|---|---|---|
| **LLM – demo & default** | **Gemini 3.5-flash-lite** first, the self-hosted model as fallback | 19/20 eval cases, p50 ~3 s; the self-hosted model on CPU takes ~40 s/turn |
| **LLM – self-hosted** | **smartparking-qwen-v3** (3 fine-tune rounds) | 27/32 cases (v2: 26/32); 1 recurring error left → blocked in code |
| **STT – first phase** | Keep the browser's **Web Speech API** (free, text appears while speaking) **if** the real-speaker recordings show it's accurate enough | not measured yet – needs speakers (section 3.2) |
| **STT – server side** | **Gemini 3.5-flash-lite with audio input**: fastest & closest to accurate, ~$0.12 / 1,000 sentences, same key as the LLM | 88–95 % key phrases, 1.8 s/sentence (machine voices) |
| **STT – self-hosted** | Whisper large-v3-turbo or PhoWhisper **only with a GPU** | accuracy close to Gemini but 8–10 s/sentence on CPU |
| **Don't use** | Whisper small | fast but only ~53 % of sentences keep their meaning |
| **TTS (voice)** | **Azure AI Speech** → Gemini TTS → **self-hosted Piper** → browser voice | Azure needs an account (virtual Visa refused; K19 students have no school email); Piper is free and unlimited, 0.2 s/sentence (section 4.1) |

Two proposed next steps (details in section 5): **record real speakers** to settle the STT, and **block guessed lot ids/plates** in code.

## 1. Criteria

| Criterion | Why it matters for the project |
|---|---|
| Understanding domain Vietnamese | lot names, plates (51K-123.45), times ("7h tối mai"), money ("30 nghìn"), shorthand |
| Latency | a voice assistant: waiting more than ~3 s feels "frozen" |
| Cost | a student project → free / very cheap first, but it must be costed for scale |
| Privacy (Decree 13/2023) | voice, plates, location are personal data → know exactly where data goes |
| Integration effort | small team, 6 sprints → prefer what works now and is easy to swap later (behind interfaces) |

## 2. LLM

### 2.1 Options tried

| Option | How it runs | Measured? |
|---|---|---|
| **Gemini API** (3.5-flash-lite, 3.1-flash-lite, 3.8-flash fallback) | cloud API with a free tier | ✅ |
| **Qwen2.5-7B self-hosted** (untrained) | Ollama on a laptop, CPU only | ✅ |
| **smartparking-qwen** (Qwen2.5-7B + QLoRA on project data, v1 → v2, v3 training) | Ollama, trained on a Kaggle T4 | ✅ |
| OpenAI / Claude API | – | ❌ no long-term free tier for students; the architecture can still swap them in via `ILlmClient` |

### 2.2 Results on the project's evaluation set

Held-out set `services/assistant-service/llm/eval/eval_cases.json` (wording differs from training data; with a made-up-info check):
20 basic cases (lot search, fees, policies, my vehicles, reserve/cancel, directions, prompt injection...) + 12 hard cases
(multi-turn, corrections, 2 requests in 1 sentence, error recovery, STT noise).

| Model | Passed | p50 latency | Comment |
|---|---|---|---|
| Gemini 3.5-flash-lite | 19/20 (the only miss was a Google 503) · 8/8 after the restructure & .NET 10 | **2.6–3.4 s** | best, fastest |
| Qwen2.5-7B untrained | 7/20 | 24 s (CPU) | answers without querying the Backend, makes up lot ids |
| smartparking-qwen v1 | 18/20 · hard 9/12 | 42 s (CPU) | fine-tuning helps a lot (7 → 18) |
| smartparking-qwen v2 | 17/20 · hard 9/12 (**26/32**) | 41 s (CPU) | learned harder skills; misses caused by a data bug (one fixed "now") |
| **smartparking-qwen v3** | **19/20** · hard 8/12 (**27/32**) | 43 s (CPU) | time errors gone; still guesses lot ids/plates when reserving (4 cases) |

The self-hosted model's remaining weakness is **one recurring error**: when reserving, it calls `prepare_reservation` straight away with
a guessed lot id/plate instead of looking them up. The worst case is guessing a lot that *exists* → a wrong-lot draft with no
error (the user still has to tap Confirm, but may not notice). A code fix is more reliable than more training – see section 5.

### 2.3 Gemini cost (estimate)

Measured with `countTokens`: system prompt ≈ **1,100–1,200 tokens**, tool descriptions ≈ **1,560** (guest) / **2,260** (signed in).
One Q&A turn usually calls the LLM twice (tool call → answer) with history and tool results → about **8–11 thousand input tokens,
~300 token ra**.

| Model | Input / output price (per 1M tokens, price list 06/10/2026) | ≈ cost / turn | ≈ 1,000 turns |
|---|---|---|---|
| gemini-3.1-flash-lite | $0,25 / $1,50 | ~$0,003 | ~$3 |
| gemini-3.5-flash-lite | $0,30 / $2,50 | ~$0,004 | ~$4 |

The free tier is enough for development and demos (limits shown in AI Studio, they vary by account). Costs can drop further with
context caching for the fixed prompt + tools.

### 2.4 LLM recommendation

- **Demo / sprint review: Gemini first** (`Llm:Providers = ["Gemini", "Local"]`): 12–15× faster, the most accurate.
- **Keep the self-hosted model as the private / fallback option**: data never leaves the server, no dependency on Google's quotas.
  On a laptop CPU 40 s/turn is too slow for voice; it needs a GPU (e.g. a T4 ~ a few seconds) to be the primary.
- Switching needs no code changes: only configuration (`ILlmClient` + `LlmRouter`).
- Next: evaluate v3 (training) and compare again; record `usageMetadata` for real costs instead of estimates.

## 3. Speech-to-Text

### 3.1 Options

| Option | Runs where | Price | Where the voice data goes | Notes |
|---|---|---|---|---|
| **Web Speech API** (used by the voice-test page) | browser | free | Chrome → Google, Edge → Azure | Chrome/Edge/Safari only; off by default in Firefox; Chrome 139+ has an on-device mode (`processLocally`) |
| **Gemini with audio input** | cloud | 3.1-flash-lite $0.50 / 1M audio tokens (25 tokens/s); 3.5-flash-lite $0.30 | Google | same key as the LLM, no extra service |
| **Whisper** (faster-whisper, self-hosted) | server | free (costs CPU/GPU) | stays on the server | small ~460 MB, large-v3-turbo ~1.6 GB |
| **PhoWhisper** (VinAI, Whisper fine-tuned on 844 hours of Vietnamese) | server | free | stays on the server | published WER: small 6.33 % / medium 4.97 % on VIVOS |
| Google Cloud STT (Chirp 3) | cloud | $0.016/minute, billed in 15 s increments | Google | needs a GCP account + billing; not measured |
| FPT.AI STT | cloud | 2,000 minutes / 1.4 million VND; 60 minutes/year trial | FPT (domestic) | strong on regional accents; not measured |

### 3.2 Method

Tooling: [services/assistant-service/stt/](../../services/assistant-service/stt/README.md).
- 30 domain sentences (`sentences.json`): lot search, fees, reserve/cancel, plates, times, money, lot names, long sentences.
- Metrics: **WER/CER** after Vietnamese normalisation ("tám giờ" = "8 giờ", "hoà" = "hòa", "30k" = "30 nghìn"); **key phrases**
  (lot name, time, plate, amount – getting these wrong means the assistant misunderstands); **meaning kept** = every key phrase right; latency; RTF.
- Two recording sets:
  - `synthetic` (done): Windows "An" machine voice + Gemini TTS, plus copies with 10 dB SNR noise – to try the pipeline.
    **Machine voices are easier than human ones** → only for relative comparison.
  - `real` (to record): real people via `record_server.py`; the browser records the Web Speech API text at the same time, so every
    engine is scored on exactly the same utterance.

### 3.3 Results (`synthetic` set, Ryzen 5 5625U laptop, CPU only)

120 recordings = 30 sentences × 2 machine voices × (clean, 10 dB noise); average sentence 3.8 s. Every engine is scored on exactly the same 120 files.
Per-sentence details: `services/assistant-service/stt/results/synthetic.json`.

| Engine | Runs on | Meaning kept – clean | Meaning kept – noisy | Key phrases (clean / noisy) | WER (clean / noisy) | p50 latency | ≈ 1,000 sentences |
|---|---|---|---|---|---|---|---|
| gemini-3.1-flash-lite | cloud | **92 %** | **85 %** | 96 / 92 % | 2,4 / 4,6 % | 5,1 s | ~$0,12 |
| **gemini-3.5-flash-lite** | cloud | 88 % | 77 % | 95 / 88 % | 3,2 / 7,1 % | **1,8 s** | ~$0,12 |
| whisper large-v3-turbo | CPU | 78 % | 57 % | 90 / 77 % | 5,0 / 10,1 % | 7,9 s | 0 |
| phowhisper small | CPU | 70 % | 58 % | 86 / 77 % | 6,9 / 11,1 % | 8,0 s | 0 |
| whisper small + context hint | CPU | 65 % | 45 % | 81 / 66 % | 9.8 / 18.2 % | 2.3 s | 0 |
| whisper small | CPU | 53 % | 38 % | 75 / 61 % | 13,0 / 23,2 % | 2,0 s | 0 |
| Web Speech API (browser) | browser | – | – | – | – | – | 0 |

*Meaning kept* = every key phrase heard correctly (lot name, time, plate, amount...). The Web Speech API can only be measured on the `real` set.

Observations:
- **Gemini leads in both conditions.** 3.1 is slightly more accurate but ~3× slower than 3.5 → 3.5 suits a voice assistant better.
- **Context hints work**: one sentence describing the parking domain lifts whisper small from 53 % to 65 % meaning kept,
  at no cost → always enable it (for Gemini, pass the lot-name list from the Backend).
- **Errors shared by every engine**: proper nouns & English (Landmark 81, Saigon Centre, VinFast, Quy Nhơn) and **plates**.
  Misheard plates would be dangerous with automatic reservations → keep the current mechanism: the assistant only builds a **draft**, the user
  checks the plate on screen before tapping Confirm; and it's checked against the account's vehicles (`get_my_vehicles`).
- Self-hosted models are reasonably accurate (turbo, PhoWhisper) but take 8–10 s/sentence on a laptop CPU – too slow on top of the LLM. Only
  viable with a GPU (not measured).
- Limits: machine voices are clearer and steadier than people; white noise differs from real parking noise. The table is for **ranking**,
  absolute numbers must wait for the `real` set.

### 3.4 STT recommendation

1. **Now**: keep the Web Speech API as on the voice-test page (free, text appears while speaking, no server code).
   State in the privacy policy that voice is processed by Google (Chrome) / Microsoft (Edge).
2. **Decide with real-speaker data**: 3–5 people read the 30 sentences via `record_server.py` (Northern/Central/Southern accents, a noisy run) →
   compare `browser` with `gemini-3.5-flash-lite` on the same utterances.
3. **Add server-side STT with Gemini 3.5-flash-lite** when: the browser lacks support (Firefox, some mobile WebViews),
   or the `real` set shows the browser is clearly worse. The cost is negligible (~$0.12 / 1,000 sentences).
4. Keep self-hosting (Whisper turbo / PhoWhisper-medium) for a "data never leaves the server" requirement once the team has a GPU.

## 4. Proposed architecture for the voice channel

```mermaid
flowchart LR
    MIC[Web microphone] -->|A. Web Speech API| T[transcript] -->|POST /api/assistant/chat<br/>channel: voice| AS[assistant-service]
    MIC -->|B. WAV/Opus audio| STT["POST /api/assistant/speech-to-text<br/>(proposed)"] --> PORT["ISpeechToText<br/>(Application)"]
    PORT --> G[GeminiSpeechToText] & W[WhisperSpeechToText]
    AS -->|reply + speechId| TTS[GET /speech/id – Gemini TTS]
```

- **The current API stays**: `/chat` takes the transcript (`channel: "voice"`); the voice-channel system prompt already handles common STT errors
  (the `hard-stt-noise` case "tìm bải đổ se còn chổ" – smartparking-qwen v2 still understands it).
- Add server-side STT with the same pattern as TTS and the LLM: an `ISpeechToText` port in Application, adapters in Infrastructure,
  chosen by configuration → the frontend doesn't depend on the browser, switching providers needs no code changes. Sprint 3–4
  (*Voice Intent Extraction*, *Integrate Voice Assistant on Web*).

### 4.1 Voice (Text-to-Speech)

| Service | Vietnamese voices | Free | After free | Audio delivery | Fit for a voice assistant? |
|---|---|---|---|---|---|
| **Azure AI Speech** | HoaiMy (female), NamMinh (male) – neural | **500,000 characters/month** (F0) | $16 / 1M characters | immediate, PCM 24 kHz stream | ✅ **chosen as primary** |
| Google Cloud TTS | Standard / WaveNet / Chirp 3 HD | 1M characters/month per type | $4–30 / 1M | immediate | ✅ good, but needs a GCP account with a card |
| Gemini TTS (existing) | 30 multilingual voices | yes, but a very low per-minute request limit | per audio token | stream | ⚠️ fallback – hit 429 repeatedly while creating the 30 sample sentences |
| FPT.AI TTS | 7 Northern/Central/Southern voices | 100,000 characters/month | 500,000 VND / 1.5M characters | **async link, 5 s – 2 minute wait** | ❌ unfit for live conversation (fine for fixed pre-read sentences) |
| **Piper (self-hosted)** | vi_VN-vais1000-medium | **free, unlimited** | – | WAV, ~0.2 s/sentence on CPU | ✅ server-side safety net – numbers must be spelled out (automatic) |
| Browser voice | depends on the device (Edge has HoaiMy Natural) | free | – | immediate, on device | ✅ last fallback, costs nothing |

An average reply is ~150–250 characters → the Azure free tier ≈ **2,000–3,000 read-outs/month**, plus the audio cache (repeated sentences
aren't billed again). Actual sign-up: Azure/Google Cloud refuse virtual Visa cards; Azure for Students needs a school email (K19 has none) and the GitHub
Student Pack rejected the documents several times → added self-hosted **Piper** as a step that needs no account. Piper misreads numbers
with "lăm" ("15 phút" → "mười phút"), so the server spells numbers out before sending; Gemini STT then heard all 6/6
key phrases correctly (Whisper 3/6 – the voice is less natural than Azure/Gemini).

Implemented: `ITextToSpeechProvider` (Azure, Gemini, Piper) + `TtsRouter` choosing by `Tts:Providers = ["Azure", "Gemini", "Piper"]`;
no key at all → the frontend reads aloud with the browser's voice. Adding Google Cloud later = one more adapter, no use-case changes.

## 5. Next steps

| # | Task | Who / when |
|---|---|---|
| 1 | Record real speakers (3–5 people × 30 sentences) → run `run_bench.py --sets real` → update section 3.3 and settle the STT | AI2 + everyone in the team, end of Sprint 2 |
| 2 | **Block guessed arguments**: `prepare_reservation` / `estimate_parking_fee` / `start_navigation` accept only `lot_id`s and plates that appeared in the conversation's tool results; otherwise an error with the hint "look it up first". Targets the shared cause of v3's remaining misses; applies to every LLM | AI2, Sprint 3 |
| 3 | Log Gemini's `usageMetadata` → real costs instead of estimates | AI2, Sprint 3 |
| 4 | `ISpeechToText` port + `/api/assistant/speech-to-text` endpoint (Gemini adapter) if step 1 shows it's needed | AI2, Sprint 3–4 (*Voice Intent Extraction*, *Integrate Voice Assistant on Web*) |
| 5 | Feed the Backend's lot-name list into the STT hint (fewer proper-noun errors) | once the Backend has a lot-list API |

## Sources

- Azure TTS – pricing & free tier: https://azure.microsoft.com/en-us/pricing/details/speech/ · Google Cloud TTS: https://texttolab.com/blog/google-cloud-tts-pricing ·
  FPT.AI TTS API (async): https://docs.fpt.ai/docs/vi/speech/api/text-to-speech/ · pricing: https://docs.fpt.ai/docs/vi/speech/documentation/tts-pricing/

- Gemini API pricing: https://ai.google.dev/gemini-api/docs/pricing · limits: https://ai.google.dev/gemini-api/docs/rate-limits
- PhoWhisper (VinAI, ICLR 2024 Tiny Paper): https://arxiv.org/abs/2406.02555
- Web Speech API – limits & privacy: https://www.assemblyai.com/blog/speech-recognition-javascript-web-speech-api ·
  https://medium.com/@roman_fedyskyi/on-device-speech-uis-in-chrome-139-4b9f0397b9c9
- Google Cloud STT (Chirp 3): https://convertaudiototext.com/blog/google-cloud-speech-to-text-pricing-2026
- FPT.AI STT – pricing: https://docs.fpt.ai/docs/vi/speech/documentation/stt-pricing/
- LLM results: `services/assistant-service/llm/README.md`, `llm/eval/results/`
