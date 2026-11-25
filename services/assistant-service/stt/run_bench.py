"""Benchmarks the STT engines on recordings in recordings/<set>/<speaker>/<sentence id>.wav.

    python run_bench.py --engines whisper:small gemini:gemini-3.1-flash-lite --out results/my-run.json
    python run_bench.py --engines browser whisper:small --sets real --out results/real.json

Re-running with the same --out skips (engine, file) pairs that already have results → adding an engine / recordings doesn't redo everything.
"""
from __future__ import annotations

import argparse
import json
import statistics
import sys
import time
from collections import defaultdict
from datetime import datetime
from pathlib import Path

import engines
import metrics

HERE = Path(__file__).resolve().parent


def load_sentences() -> dict[str, dict]:
    data = json.loads((HERE / "sentences.json").read_text(encoding="utf-8"))
    return {s["id"]: s for s in data["sentences"]}


def find_recordings(root: Path, sets: list[str] | None) -> list[Path]:
    files = sorted(root.glob("*/*/*.wav"))
    return [f for f in files if sets is None or f.parent.parent.name in sets]


def evaluate(run: dict, sentence: dict) -> dict:
    hit, missed = metrics.key_terms_hit(sentence["keyTerms"], run["hyp"])
    ref_tokens, hyp_tokens = metrics.tokens(sentence["text"]), metrics.tokens(run["hyp"])
    ref_chars, hyp_chars = metrics.normalize(sentence["text"]), metrics.normalize(run["hyp"])
    return run | {
        "wordErrors": metrics.edit_distance(ref_tokens, hyp_tokens), "words": len(ref_tokens),
        "charErrors": metrics.edit_distance(list(ref_chars), list(hyp_chars)), "chars": len(ref_chars),
        "keyHit": hit, "keyTotal": len(sentence["keyTerms"]), "missed": missed,
    }


def summarize(runs: list[dict]) -> list[dict]:
    groups: dict[tuple, list[dict]] = defaultdict(list)
    for r in runs:
        groups[(r["engine"], r["set"], r["speaker"])].append(r)
    rows = []
    for (engine, set_name, speaker), items in sorted(groups.items()):
        ok = [r for r in items if "error" not in r]
        latencies = [r["ms"] for r in ok if r.get("ms") is not None]
        rtf = [r["ms"] / 1000 / r["audioSec"] for r in ok if r.get("ms") is not None and r["audioSec"]]
        rows.append({
            "engine": engine, "set": set_name, "speaker": speaker, "n": len(ok), "errors": len(items) - len(ok),
            "wer": _ratio(ok, "wordErrors", "words"), "cer": _ratio(ok, "charErrors", "chars"),
            "keyRecall": _ratio(ok, "keyHit", "keyTotal"),
            "fullIntent": round(100 * sum(r["keyHit"] == r["keyTotal"] for r in ok) / len(ok), 1) if ok else None,
            "p50Ms": round(statistics.median(latencies)) if latencies else None,
            "p95Ms": round(_percentile(latencies, 95)) if latencies else None,
            "rtf": round(statistics.median(rtf), 2) if rtf else None,
        })
    return rows


def _ratio(items, num, den):
    total = sum(r[den] for r in items)
    return round(100 * sum(r[num] for r in items) / total, 1) if total else None


def _percentile(values, p):
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, round(p / 100 * (len(ordered) - 1)))]


def print_table(rows: list[dict]) -> None:
    print("\n| Engine | Set / speaker | n | WER % | CER % | Key phrases % | Meaning kept % | p50 ms | RTF | Errors |")
    print("|---|---|---|---|---|---|---|---|---|---|")
    for r in rows:
        print(f"| {r['engine']} | {r['set']}/{r['speaker']} | {r['n']} | {r['wer']} | {r['cer']} | {r['keyRecall']} "
              f"| {r['fullIntent']} | {r['p50Ms']} | {r['rtf']} | {r['errors']} |")


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--engines", nargs="*", default=[])
    parser.add_argument("--rescore", action="store_true",
                        help="re-score every result saved in --out (after changing metrics/keyTerms) without calling engines")
    parser.add_argument("--recordings", default=str(HERE / "recordings"))
    parser.add_argument("--sets", nargs="*", help="run only these sets (e.g. synthetic real)")
    parser.add_argument("--out", required=True)
    args = parser.parse_args()

    sentences = load_sentences()
    files = [f for f in find_recordings(Path(args.recordings), args.sets) if f.stem in sentences]
    if not files:
        print("No recordings – run make_synthetic.py or record_server.py first.")
        return 1
    out = Path(args.out)
    runs: list[dict] = json.loads(out.read_text(encoding="utf-8"))["runs"] if out.exists() else []
    runs = [r for r in runs if "error" not in r]        # earlier failures (network, quota) → run again
    if args.rescore:
        runs = [evaluate(r | {"ref": sentences[r["id"]]["text"]}, sentences[r["id"]]) for r in runs]
    done = {(r["engine"], r["file"]) for r in runs}

    for spec in args.engines:
        engine = engines.create(spec)
        todo = [f for f in files if (engine.name, _rel(f)) not in done]
        print(f"[{engine.name}] {len(todo)} file", flush=True)
        for i, wav in enumerate(todo, 1):
            sentence = sentences[wav.stem]
            run = {"engine": engine.name, "file": _rel(wav), "set": wav.parent.parent.name,
                   "speaker": wav.parent.name, "id": wav.stem, "ref": sentence["text"],
                   "audioSec": round(engines.audio_seconds(wav), 2)}
            started = time.perf_counter()
            engine.last_latency_ms = None
            try:
                run["hyp"] = engine.transcribe(wav)
                run["ms"] = (engine.last_latency_ms if engine.last_latency_ms is not None or not engine.replayable
                             else round((time.perf_counter() - started) * 1000))
                run = evaluate(run, sentence)
            except LookupError:
                continue                 # browser: this recording has no browser transcript
            except Exception as e:       # noqa: BLE001 – record the error, keep measuring other files
                run["error"] = str(e)[:300]
            runs.append(run)
            mark = "x" if "error" in run else f"{run['wordErrors']}/{run['words']}"
            print(f"  {i}/{len(todo)} {run['file']} {mark}  {run.get('hyp', run.get('error'))}", flush=True)
        _save(out, runs)

    rows = summarize(runs)
    _save(out, runs, rows)
    print_table(rows)
    return 0


def _rel(path: Path) -> str:
    return path.resolve().relative_to(HERE).as_posix()


def _save(out: Path, runs: list[dict], rows: list[dict] | None = None) -> None:
    out.parent.mkdir(parents=True, exist_ok=True)
    payload = {"createdAt": datetime.now().isoformat(timespec="seconds"),
               "summary": rows or summarize(runs), "runs": runs}
    out.write_text(json.dumps(payload, ensure_ascii=False, indent=1), encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
