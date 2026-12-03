#!/usr/bin/env bash
# Boot script of the RunPod LLM pod (create_pod.py passes it in as START_SH_B64).
# Ollama on the GPU behind a key-checking proxy on :8000. Only the model lives on the network volume:
# copying Ollama there was slow (the image's /usr/local/lib also holds PyTorch), and a fresh install takes ~30 s.
set -euo pipefail
VOL=${VOL:-/runpod-volume}
export OLLAMA_MODELS="$VOL/ollama-models" OLLAMA_HOST=127.0.0.1:11434 OLLAMA_KEEP_ALIVE=-1 OLLAMA_NUM_PARALLEL=1
log() { echo "[start] $(date +%T) $*"; }
mkdir -p "$OLLAMA_MODELS"
rm -rf "$VOL/ollama"      # leftover of the old copy-to-volume layout

log "installing ollama"
apt-get update -qq > /dev/null && apt-get install -y -qq zstd > /dev/null
curl -fsSL https://ollama.com/install.sh | sh > /tmp/ollama-install.log 2>&1
python3 -m pip install -q aiohttp gdown 2> /dev/null

ollama serve > /tmp/ollama.log 2>&1 &
for _ in $(seq 60); do curl -sf http://127.0.0.1:11434 > /dev/null && break; sleep 1; done

log "ollama up"
if ! ollama list | grep -q "^$MODEL_NAME"; then
  gguf="$VOL/smartparking.gguf"
  log "downloading model"
  python3 -m gdown --quiet "$DRIVE_FILE_ID" -O "$gguf"
  echo "$GGUF_SHA256  $gguf" | sha256sum -c - || { rm -f "$gguf"; echo "GGUF SHA-256 mismatch" >&2; exit 1; }
  echo "$MODELFILE_B64" | base64 -d | sed "s|^FROM .*|FROM $gguf|" > /tmp/Modelfile
  ollama create "$MODEL_NAME" -f /tmp/Modelfile > /dev/null
  rm -f "$gguf"      # Ollama copied it into OLLAMA_MODELS
fi

log "model ready, warming up"
# Load the weights into VRAM before the proxy opens, so the first chat after a wake is not a cold load.
curl -sf http://127.0.0.1:11434/api/generate -d "{\"model\":\"$MODEL_NAME\",\"prompt\":\"hi\",\"stream\":false,\"options\":{\"num_predict\":1}}" > /dev/null   || log "warm-up failed, the first chat will load the model"

echo "$PROXY_PY_B64" | base64 -d > /tmp/proxy.py
log "proxy on :8000"
exec python3 /tmp/proxy.py
