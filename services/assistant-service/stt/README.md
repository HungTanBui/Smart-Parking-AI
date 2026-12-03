# Benchmarking Vietnamese Speech-to-Text (STT) for the parking assistant

A Python tooling folder (not part of the .NET solution) answering: **which STT should the assistant's voice channel use?**
Results and recommendation: [docs/research/ai2-llm-stt.md](../../../docs/research/ai2-llm-stt.md).

```
stt/
├── sentences.json        # 30 domain sentences (lot search, fees, reserve/cancel, plates, times, money...) + key phrases
├── metrics.py            # Vietnamese normalisation (number words ↔ digits, tone-mark styles, 8h/30k), WER, CER, key phrases
├── engines.py            # browser · whisper (faster-whisper) · phowhisper · gemini
├── run_bench.py          # runs engines × recordings → results/*.json + summary table
├── record_server.py      # recording page for real people (http://localhost:5007), saves WAV + the browser transcript
├── recorder.html
├── make_synthetic.py     # machine-voice set to try the pipeline (Windows "An" + Gemini TTS, with noisy copies)
├── windows_tts.ps1
├── tests/                # pytest: normalisation & scoring, recording server
├── recordings/           # audio – NOT committed (voices are personal data)
└── results/              # measured results (text only) – committed
```

## Setup

```powershell
cd services/assistant-service/stt
python -m venv .venv; .venv\Scripts\pip install -r requirements.txt
.venv\Scripts\python -m pytest
```

PhoWhisper also needs PyTorch + transformers (heavy, ~1 GB): `.venv\Scripts\pip install -r requirements-phowhisper.txt`.

## 1. Record real people (most important)

```powershell
.venv\Scripts\python record_server.py        # open http://localhost:5007 in Chrome or Edge
```

Enter a name (no diacritics), pick a condition (quiet / noisy / far), read the 30 sentences in turn. ~5 seconds each → about 5 minutes per person.
The page saves `recordings/real/<name>-<condition>/<id>.wav` and what Chrome/Edge heard (`browser.json`) – so the `browser`
engine (Web Speech API, what voice-test uses) is measured on **exactly the same utterance** as the other engines.

Minimum target: 3–5 people, with Northern/Central/Southern accents, at least 1 noisy run.

## 2. Run the benchmark

```powershell
$env:GEMINI_API_KEY = "<your key>"   # only needed for the gemini engine (or: dotnet user-secrets list in the Api project)
.venv\Scripts\python run_bench.py --sets real --out results/real.json `
    --engines browser gemini:gemini-3.5-flash-lite gemini:gemini-3.1-flash-lite whisper:large-v3-turbo whisper:small+hint
```

Add `+hint` after the engine name to send parking-domain context (e.g. `whisper:small+hint`). Re-running with the same `--out` only measures
what's missing; `--rescore` re-scores saved results (after changing `metrics.py` or `keyTerms`) without calling engines again.
Machine-voice recordings: `python make_synthetic.py`, then `--sets synthetic`.

## Metrics

| Metric | Meaning |
|---|---|
| WER / CER | Word / character error rate after normalisation (lower is better). "tám giờ" = "8 giờ", "hoà" = "hòa", "30k" = "30 nghìn" |
| Key phrases | % of required phrases heard correctly (lot name, time, plate, amount...) – the assistant copes with other wrong words, not with these |
| Meaning kept | % of sentences with **every** key phrase right – closest to "the assistant handles it correctly" |
| p50 ms, RTF | Median latency; RTF = processing time / audio length (< 1 is faster than real time) |

`browser`: latency is from tapping Stop to the final text (text streams in while speaking, so users perceive it as faster).
