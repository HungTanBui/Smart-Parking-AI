"""
Measures assistant quality per LLM provider (currently only the self-hosted "Local" model).

Requires: the service running in Development with MockData:Seed=42 (so the data matches the expectations), e.g.:
    $env:MockData__Seed=42; dotnet run --project SmartParking.AssistantService --launch-profile http

Run:
    python run_eval.py --base http://localhost:5006 --providers Local
    python run_eval.py --providers Local --only nearby-basic find-car        # run a few cases
    python run_eval.py --providers Local --include-paid                      # include cases that use SerpApi quota

Python 3.10+ standard library only.
"""
import argparse
import json
import statistics
import sys
import time
import unicodedata
import urllib.error
import urllib.request
from pathlib import Path

HERE = Path(__file__).parent


def fold(s: str) -> str:
    s = str(s).replace("đ", "d").replace("Đ", "D")
    s = "".join(c for c in unicodedata.normalize("NFD", s) if unicodedata.category(c) != "Mn")
    return s.lower()


def alnum(s: str) -> str:
    return "".join(c for c in fold(s) if c.isalnum())


def call_chat(base, provider, turn, conversation_id, locations, timeout):
    body = {"message": turn["message"], "conversationId": conversation_id, "channel": turn.get("channel", "text")}
    if turn.get("location"):
        body["location"] = locations[turn["location"]]
    req = urllib.request.Request(f"{base}/api/assistant/chat", data=json.dumps(body, ensure_ascii=False).encode("utf-8"),
                                 headers={"Content-Type": "application/json", "X-Dev-Llm-Provider": provider})
    if turn.get("user"):
        req.add_header("X-Dev-User-Id", turn["user"])
    started = time.time()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            payload = json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        payload = json.loads(e.read().decode("utf-8") or "{}")
    return payload, int((time.time() - started) * 1000)


def arg_matches(expected, actual):
    if isinstance(expected, bool):
        return actual is expected or str(actual).lower() == str(expected).lower()
    if isinstance(expected, (int, float)):
        try:
            return abs(float(actual) - float(expected)) < 1e-6
        except (TypeError, ValueError):
            return False
    # strings: compare ignoring diacritics/case/separators (plate "51K-123.45" == "51k12345")
    return alnum(expected) in alnum(actual or "")


def check(case, data):
    exp = case["expect"]
    problems = []
    debug = data.get("debug") or {}
    calls = debug.get("toolCalls", [])
    names = [c["name"] for c in calls]

    if data.get("degraded"):
        problems.append(f"fallback mode ({debug.get('degradedReason')})")
    for t in exp.get("tools", []):
        if t not in names:
            problems.append(f"missing tool {t} (called: {names or 'none'})")
    for t in exp.get("notTools", []):
        if t in names:
            problems.append(f"called a forbidden tool: {t}")
    if exp.get("noTools") and names:
        problems.append(f"should not call tools but called {names}")
    for tool, args in exp.get("args", {}).items():
        last = next((c for c in reversed(calls) if c["name"] == tool), None)
        if last is None:
            continue   # already reported as "missing tool"
        actual_args = last.get("arguments") or {}
        for key, value in args.items():
            if not arg_matches(value, actual_args.get(key)):
                problems.append(f"{tool}.{key}: expected {value!r}, got {actual_args.get(key)!r}")
    if "pending" in exp and bool(data.get("pendingActions")) != exp["pending"]:
        problems.append(f"draft: expected {exp['pending']}, got {bool(data.get('pendingActions'))}")
    for text in exp.get("replyContains", []):
        if fold(text) not in fold(data.get("reply", "")):
            problems.append(f"reply is missing '{text}'")
    # Catch "made-up" info: the reply mentions something the Backend did NOT provide (e.g. a distance without GPS).
    for text in exp.get("replyNotContains", []):
        if fold(text) in fold(data.get("reply", "")):
            problems.append(f"reply made up information: contains '{text}'")
    return problems


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://localhost:5006")
    parser.add_argument("--providers", nargs="+", default=["Local"])
    parser.add_argument("--cases", default=str(HERE / "eval_cases.json"))
    parser.add_argument("--only", nargs="*")
    parser.add_argument("--include-paid", action="store_true", help="include cases that call SerpApi (uses quota)")
    parser.add_argument("--delay", type=float, default=1.0, help="seconds to wait between requests (avoids rate limits)")
    parser.add_argument("--timeout", type=int, default=180)
    parser.add_argument("--out", default=str(HERE / "results" / "eval_results.json"))
    args = parser.parse_args()

    spec = json.loads(Path(args.cases).read_text(encoding="utf-8"))
    cases = [c for c in spec["cases"]
             if (not args.only or c["id"] in args.only) and (args.include_paid or not c.get("paid"))]
    report = {}

    for provider in args.providers:
        print(f"\n===== {provider} =====")
        rows = []
        for case in cases:
            conversation_id, data, ms_total, ms_last = None, {}, 0, 0
            for turn in case["turns"]:
                payload, ms_last = call_chat(args.base, provider, turn, conversation_id, spec["locations"], args.timeout)
                data = payload.get("data") or {}
                if not payload.get("success"):
                    data = {"degraded": True, "debug": {"degradedReason": payload.get("errorCode")}, "reply": payload.get("message", "")}
                conversation_id = data.get("conversationId")
                ms_total += ms_last
                time.sleep(args.delay)
            if "debug" not in data:
                sys.exit("The response has no debug info – run the service in the Development environment.")
            problems = check(case, data)
            rows.append({"id": case["id"], "ok": not problems, "problems": problems, "ms": ms_last,
                         "models": (data.get("debug") or {}).get("modelsUsed"), "reply": data.get("reply", "")[:300]})
            mark = "✓" if not problems else "✗"
            print(f"  {mark} {case['id']:<24} {ms_last:>6} ms   {'; '.join(problems)}")

        passed = sum(r["ok"] for r in rows)
        latencies = sorted(r["ms"] for r in rows)
        summary = {
            "passed": passed, "total": len(rows), "accuracy": round(100 * passed / max(len(rows), 1), 1),
            "latency_p50_ms": int(statistics.median(latencies)) if latencies else None,
            "latency_p95_ms": latencies[min(len(latencies) - 1, int(len(latencies) * 0.95))] if latencies else None,
        }
        report[provider] = {"summary": summary, "cases": rows}
        print(f"  → {passed}/{len(rows)} passed ({summary['accuracy']}%) · p50 {summary['latency_p50_ms']} ms · p95 {summary['latency_p95_ms']} ms")

    Path(args.out).write_text(json.dumps(report, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"\nDetails: {args.out}")


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    main()
