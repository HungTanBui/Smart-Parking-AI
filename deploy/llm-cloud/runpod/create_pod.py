"""Tạo network volume + pod RunPod chạy model trợ lý (Ollama, GPU 16–24 GB rẻ nhất còn chỗ).

    set RUNPOD_API_KEY=...   (key RunPod, quyền All)      set LLM_API_KEY=...   (trùng secret LLM_API_KEY của Worker)
    python deploy/llm-cloud/runpod/create_pod.py                 → in POD_ID + UPSTREAM để deploy Worker
    python deploy/llm-cloud/runpod/create_pod.py --volume vol_x --dc EU-RO-1
                                                                 → tạo lại pod trên volume cũ (khi pod cũ hết GPU)
    python deploy/llm-cloud/runpod/create_pod.py --update <podId> → đẩy start.sh / proxy.py mới lên pod (pod khởi động lại)
Script không in giá trị key nào. Xem README.md cùng thư mục.
"""
import argparse
import base64
import json
import os
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
API = "https://api.runpod.io/v2"
IMAGE = "runpod/pytorch:1.0.2-cu1281-torch280-ubuntu2404"
VOLUME_PATH = "/runpod-volume"
# Cheapest first; all have 16–24 GB VRAM, enough for the 7B Q4 model (~5 GB) with a long context.
GPUS = ["NVIDIA RTX A4000", "NVIDIA RTX 4000 Ada Generation", "NVIDIA RTX A4500", "NVIDIA RTX A5000",
        "NVIDIA L4", "NVIDIA GeForce RTX 3090", "NVIDIA RTX 2000 Ada Generation", "NVIDIA GeForce RTX 4090"]
DATA_CENTERS = ["EU-RO-1", "US-TX-3", "EU-SE-1", "CA-MTL-1", "US-KS-2", "EUR-IS-1", "US-GA-1", "EU-CZ-1"]

# Model constants and Modelfile come from the Kaggle notebook source and the repo, so both hosts serve the same model.
notebook_src = (HERE.parent / "kaggle" / "make_notebook.py").read_text(encoding="utf-8")
const = lambda name: re.search(rf'^{name} = "([^"]+)"', notebook_src, re.M).group(1)
MODEL_NAME, DRIVE_FILE_ID, GGUF_SHA256 = const("MODEL_NAME"), const("DRIVE_FILE_ID"), const("GGUF_SHA256")
modelfile = "\n".join(l for l in (HERE.parents[2] / "models" / "Modelfile").read_text(encoding="utf-8").splitlines()
                      if not l.startswith("#")).strip()
b64 = lambda text: base64.b64encode(text.encode()).decode()


def call(method, path, key, body=None):
    req = urllib.request.Request(API + path, method=method, data=json.dumps(body).encode() if body else None,
                                 headers={"Authorization": "Bearer " + key, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, json.loads(r.read() or b"{}")
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read() or b"{}")


def pod_body(gpu, dc, volume_id, llm_key):
    return {
        "name": "smartparking-llm", "image": IMAGE, "cloud": "SECURE", "dataCenterIds": [dc],
        "gpu": {"id": gpu, "count": 1}, "disk": 20, "ports": ["8000/http"],
        "mounts": {"network": [{"volumeId": volume_id, "path": VOLUME_PATH}]},
        "env": {"VOL": VOLUME_PATH, "MODEL_NAME": MODEL_NAME, "DRIVE_FILE_ID": DRIVE_FILE_ID,
                "GGUF_SHA256": GGUF_SHA256, "LLM_API_KEY": llm_key, "MODELFILE_B64": b64(modelfile),
                "PROXY_PY_B64": b64((HERE / "proxy.py").read_text(encoding="utf-8")),
                "START_SH_B64": b64((HERE / "start.sh").read_text(encoding="utf-8").replace("\r\n", "\n"))},
        "args": json.dumps({"entrypoint": ["/bin/bash", "-c"],
                            "cmd": ['echo "$START_SH_B64" | base64 -d > /start.sh && exec bash /start.sh']}),
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--volume", help="network volume có sẵn (tạo lại pod)")
    ap.add_argument("--dc", help="data center của --volume, hoặc chỉ thử data center này")
    ap.add_argument("--update", metavar="POD_ID", help="chỉ cập nhật env + lệnh khởi động của pod có sẵn")
    args = ap.parse_args()
    key, llm_key = os.environ.get("RUNPOD_API_KEY", "").strip(), os.environ.get("LLM_API_KEY", "").strip()
    if not key or len(llm_key) < 20:
        sys.exit("Thiếu RUNPOD_API_KEY hoặc LLM_API_KEY (>= 20 ký tự) trong biến môi trường")
    if args.update:
        body = pod_body("", "", "", llm_key)
        status, pod = call("PATCH", f"/pods/{args.update}", key, {"env": body["env"], "args": body["args"]})
        if status >= 300:
            sys.exit(f"HTTP {status} {pod.get('detail') or pod.get('title') or ''}")
        print(f"OK  {args.update} đã cập nhật, pod đang khởi động lại")
        return
    if args.volume and not args.dc:
        sys.exit("--volume cần kèm --dc (data center của volume)")

    volume_error = None
    for dc in [args.dc] if args.dc else DATA_CENTERS:
        volume_id = args.volume
        if not volume_id:
            status, vol = call("POST", "/network-volumes", key, {"name": "smartparking-llm", "size": 20, "dataCenter": dc})
            if status >= 300:
                volume_error = f"HTTP {status} {vol.get('code') or vol.get('detail') or ''}"
                if status in (401, 402, 403) or "at least" in volume_error:      # account-wide: no point trying other DCs
                    sys.exit(f"Không tạo được network volume: {volume_error}")
                print(f"{dc}: không tạo được volume ({volume_error})")
                continue
            volume_error = None
            volume_id = vol["id"]
        for gpu in GPUS:
            status, pod = call("POST", "/pods", key, pod_body(gpu, dc, volume_id, llm_key))
            if status < 300:
                print(f"OK  {dc} · {gpu} · volume {volume_id}")
                print(f"RUNPOD_POD_ID={pod['id']}")
                print(f"UPSTREAM=https://{pod['id']}-8000.proxy.runpod.net")
                return
            print(f"{dc} · {gpu}: HTTP {status} {pod.get('code') or pod.get('detail') or pod.get('title') or ''}")
        if not args.volume:
            call("DELETE", f"/network-volumes/{volume_id}", key)      # an unused volume still bills storage
    sys.exit("Không còn GPU 16–24 GB nào ở các data center đã thử – thử lại sau vài phút")


if __name__ == "__main__":
    main()
