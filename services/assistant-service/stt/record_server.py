"""Recording page for real people reading the sample sentences – standard library only, listens on localhost only.

    python record_server.py          # open http://localhost:5007 in Chrome or Edge

Each sentence is saved as recordings/real/<speaker>-<condition>/<id>.wav (16 kHz mono) + the browser's Web Speech API transcript
written alongside into browser.json (the "browser" engine in run_bench.py). Voices are personal data: the recordings/ folder
is in .gitignore – only measured results (text) are committed, never audio.
"""
from __future__ import annotations

import base64
import json
import re
import sys
import threading
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

HERE = Path(__file__).resolve().parent
ROOT = HERE / "recordings" / "real"
FOLDER_RE = re.compile(r"^[a-z0-9][a-z0-9-]{0,39}$")
MAX_BODY = 10 * 1024 * 1024
SENTENCE_IDS = {s["id"] for s in json.loads((HERE / "sentences.json").read_text(encoding="utf-8"))["sentences"]}
_lock = threading.Lock()


class Handler(BaseHTTPRequestHandler):
    def do_GET(self) -> None:  # noqa: N802
        url = urlparse(self.path)
        if url.path in ("/", "/recorder.html"):
            self._send(HTTPStatus.OK, (HERE / "recorder.html").read_bytes(), "text/html; charset=utf-8")
        elif url.path == "/sentences.json":
            self._send(HTTPStatus.OK, (HERE / "sentences.json").read_bytes(), "application/json; charset=utf-8")
        elif url.path == "/api/status":
            folder = parse_qs(url.query).get("folder", [""])[0]
            if not FOLDER_RE.match(folder):
                return self._json(HTTPStatus.BAD_REQUEST, {"error": "invalid folder name"})
            done = sorted(p.stem for p in (ROOT / folder).glob("*.wav")) if (ROOT / folder).exists() else []
            self._json(HTTPStatus.OK, {"recorded": done})
        else:
            self._json(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_POST(self) -> None:  # noqa: N802
        if urlparse(self.path).path != "/api/recordings":
            return self._json(HTTPStatus.NOT_FOUND, {"error": "not found"})
        length = int(self.headers.get("Content-Length") or 0)
        if not 0 < length <= MAX_BODY:
            return self._json(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, {"error": "recording too large"})
        try:
            body = json.loads(self.rfile.read(length))
            folder, sentence_id = body["folder"], body["id"]
            wav = base64.b64decode(body["wavBase64"], validate=True)
        except (ValueError, KeyError, TypeError):
            return self._json(HTTPStatus.BAD_REQUEST, {"error": "invalid body"})
        if not FOLDER_RE.match(folder) or sentence_id not in SENTENCE_IDS or wav[:4] != b"RIFF" or wav[8:12] != b"WAVE":
            return self._json(HTTPStatus.BAD_REQUEST, {"error": "invalid folder, sentence id or WAV file"})

        target = ROOT / folder
        with _lock:
            target.mkdir(parents=True, exist_ok=True)
            (target / f"{sentence_id}.wav").write_bytes(wav)
            index_file = target / "browser.json"
            index = json.loads(index_file.read_text(encoding="utf-8")) if index_file.exists() else {}
            transcript = body.get("browserTranscript")
            if isinstance(transcript, str):
                index[sentence_id] = {"transcript": transcript[:1000], "latencyMs": body.get("browserLatencyMs"),
                                      "userAgent": str(body.get("userAgent", ""))[:300]}
            else:
                index.pop(sentence_id, None)       # re-recording this sentence in a browser without Web Speech
            index_file.write_text(json.dumps(index, ensure_ascii=False, indent=1), encoding="utf-8")
        self._json(HTTPStatus.OK, {"saved": f"{folder}/{sentence_id}.wav"})

    def _json(self, status: HTTPStatus, payload: dict) -> None:
        self._send(status, json.dumps(payload, ensure_ascii=False).encode(), "application/json; charset=utf-8")

    def _send(self, status: HTTPStatus, data: bytes, content_type: str) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, fmt: str, *args) -> None:
        sys.stderr.write(f"{self.command} {self.path.split('?')[0]} {args[1] if len(args) > 1 else ''}\n")


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 5007
    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    print(f"Open http://localhost:{port} in Chrome/Edge (Ctrl+C to stop). Recordings are saved in {ROOT}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
