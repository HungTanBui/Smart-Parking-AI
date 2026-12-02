"""Sinh notebook Kaggle chạy model trợ lý của Khôi (Ollama, GPU T4) + proxy có khoá + ngrok domain cố định.

    python deploy/llm-cloud/kaggle/make_notebook.py      → smartparking-llm-server.ipynb + kernel-metadata.json (cùng thư mục)
    kaggle kernels push -p deploy/llm-cloud/kaggle       # cập nhật mã nguồn trên Kaggle (lần chạy này sẽ dừng ở bước
                                                         # secrets – bình thường, Worker bật lần sau mới có mã khởi động)
Xem deploy/llm-cloud/README.md.
"""
import json
from pathlib import Path

HERE = Path(__file__).resolve().parent
MODELFILE = HERE.parents[2] / "models" / "Modelfile"      # models/Modelfile của repo (Khôi)

# Lấy nguyên TEMPLATE / SYSTEM / PARAMETER trong Modelfile của Khôi, chỉ đổi dòng FROM sang file tải về.
modelfile_lines = [l for l in MODELFILE.read_text(encoding="utf-8").splitlines() if not l.startswith("#")]
modelfile = "\n".join(l if not l.startswith("FROM ") else "FROM /tmp/model/smartparking.gguf" for l in modelfile_lines).strip()

cells = []


def md(text):
    cells.append({"cell_type": "markdown", "metadata": {}, "source": text.strip("\n")})


def code(text):
    cells.append({"cell_type": "code", "metadata": {}, "execution_count": None, "outputs": [],
                  "source": text.strip("\n")})


md("""
# Smart Parking – máy chủ model trợ lý (Kaggle GPU + ngrok)

Chạy model fine-tune của Khôi (`smartparking-qwen-v7-step260`, Qwen2.5-7B Q4_K_M) bằng Ollama trên GPU T4, mở ra
ngoài qua ngrok với **domain cố định**, có khoá `Bearer` chặn người lạ. Assistant chỉ cần:

```
LocalLlm__BaseUrl=https://<NGROK_DOMAIN>/v1/
LocalLlm__ApiKey=<LLM_API_KEY>
```

**Cách dùng:** Add-ons → Secrets → bật `NGROK_AUTHTOKEN` và `LLM_API_KEY` cho notebook này → **Save Version → Save & Run All**.
Đợi ~5 phút tới dòng `SẴN SÀNG`, đóng trình duyệt cũng được. Dùng xong thì vào trang notebook → **Stop** để không tốn
quota GPU (30 giờ/tuần).
""")

code(f"""
# ── Cấu hình ──
MODEL_NAME = "smartparking-qwen-v7-step260"          # trùng LOCAL_LLM_MODEL của assistant
DRIVE_FILE_ID = "1u86Y0AfkTxa37VA6RC2yTj6tao4kUjsr"  # Drive của Khôi: smartparking-qwen-v7-step260-q4_k_m.gguf
GGUF_SHA256 = "543d09d556de9bc0a40f3ddeef11e0039aaf17f8b534edb25549f7ff766e1b53"
NGROK_DOMAIN = "pranker-brunch-booting.ngrok-free.dev"
RUN_HOURS = 6        # tự tắt sau N giờ (tối đa ~11.5 vì Kaggle cắt ở 12 giờ) – tiết kiệm quota GPU
IDLE_MINUTES = 60    # không có request chat nào trong N phút → tự tắt (Cloudflare Worker sẽ bật lại khi có tin nhắn)
GATEWAY = "https://smartparking-llm-gateway.smartparking-llm-gateway.workers.dev"
# Worker tự điền mã khởi động có chữ ký (hết hạn sau 1 giờ) mỗi lần bật notebook – Kaggle không cho lần chạy bật
# bằng API đọc Secrets. Chạy tay trên web thì dùng Add-ons → Secrets như thường.
BOOTSTRAP = "__BOOTSTRAP__"
PROXY_PORT = 8000

MODELFILE = {modelfile!r}
""")

code("""
# ── Secrets (không bao giờ in ra) ──
import requests
try:
    from kaggle_secrets import UserSecretsClient
    secrets = UserSecretsClient()
    NGROK_AUTHTOKEN = secrets.get_secret("NGROK_AUTHTOKEN").strip()   # dán từ clipboard hay dính khoảng trắng / xuống dòng
    LLM_API_KEY = secrets.get_secret("LLM_API_KEY").strip()
    print("Secrets lấy từ Kaggle Secrets (chạy tay trên web)")
except Exception as e:
    if BOOTSTRAP.startswith("__"):
        raise SystemExit("Không có secrets: chạy tay trên web thì bật Add-ons → Secrets (NGROK_AUTHTOKEN, LLM_API_KEY); "
                         "chạy tự động thì để Cloudflare Worker bật notebook. (" + type(e).__name__ + ")")
    r = requests.get(f"{GATEWAY}/bootstrap", params={"token": BOOTSTRAP}, timeout=30,
                     headers={"User-Agent": "smartparking-notebook/1.0"})   # Cloudflare chặn UA mặc định của Python
    if r.status_code != 200:
        raise SystemExit(f"Worker từ chối mã khởi động (HTTP {r.status_code}) – mã hết hạn? Bật lại qua Worker.")
    NGROK_AUTHTOKEN, LLM_API_KEY = r.json()["ngrok_authtoken"].strip(), r.json()["llm_api_key"].strip()
    print("Secrets lấy từ Cloudflare Worker (mã khởi động một lần)")
assert NGROK_AUTHTOKEN and len(LLM_API_KEY) >= 20, "Secret rỗng hoặc LLM_API_KEY quá ngắn"
import hashlib
print("Secrets OK – LLM_API_KEY dài", len(LLM_API_KEY), "ký tự, dấu vân tay", hashlib.sha256(LLM_API_KEY.encode()).hexdigest()[:8])
""")

code("""
# ── Cài Ollama + thư viện ──
import subprocess, time
t0 = time.time()
subprocess.run("nvidia-smi --query-gpu=name,memory.total --format=csv,noheader", shell=True, check=False)
subprocess.run("apt-get -qq update && apt-get -qq install -y zstd > /dev/null", shell=True, check=True)
subprocess.run("curl -fsSL https://ollama.com/install.sh | sh > /tmp/ollama-install.log 2>&1", shell=True, check=True)
# Ghim pyngrok: bản 9.0.0 (19/10/2026) đổi API endpoint của ngrok → connect(domain=...) báo "field domain not found".
subprocess.run("pip -q install pyngrok==8.1.2 gdown aiohttp", shell=True, check=True)
print(subprocess.run("ollama --version", shell=True, capture_output=True, text=True).stdout.strip(),
      f"– cài xong sau {time.time() - t0:.0f}s")
""")

code("""
# ── Chạy Ollama (chỉ nghe localhost – bên ngoài phải đi qua proxy có khoá) ──
import os, requests
OLLAMA = "http://127.0.0.1:11434"
ollama_env = dict(os.environ, OLLAMA_HOST="127.0.0.1:11434", OLLAMA_KEEP_ALIVE="-1", OLLAMA_NUM_PARALLEL="1")

def start_ollama():
    return subprocess.Popen(["ollama", "serve"], env=ollama_env,
                            stdout=open("/tmp/ollama.log", "a"), stderr=subprocess.STDOUT)

def wait_http(url, seconds=60, **kw):
    for _ in range(seconds):
        try:
            requests.get(url, timeout=2, **kw)
            return True
        except requests.RequestException:
            time.sleep(1)
    return False

ollama_proc = start_ollama()
assert wait_http(OLLAMA), "Ollama không khởi động – xem /tmp/ollama.log"
print("Ollama đang chạy")
""")

code("""
# ── Tải model từ Drive của Khôi, kiểm tra SHA-256, nạp vào Ollama ──
import gdown, hashlib, pathlib
model_dir = pathlib.Path("/tmp/model"); model_dir.mkdir(exist_ok=True)
gguf = model_dir / "smartparking.gguf"      # /tmp, KHÔNG để /kaggle/working (sẽ bị lưu thành output 4 GB)
t0 = time.time()
gdown.download(id=DRIVE_FILE_ID, output=str(gguf), quiet=True)
digest = hashlib.sha256()
with open(gguf, "rb") as f:
    for block in iter(lambda: f.read(1 << 24), b""):
        digest.update(block)
assert digest.hexdigest() == GGUF_SHA256, "SHA-256 không khớp – file tải về bị hỏng hoặc Drive đã đổi file"
print(f"Tải + kiểm tra {gguf.stat().st_size / 1e9:.2f} GB sau {time.time() - t0:.0f}s")

(model_dir / "Modelfile").write_text(MODELFILE)
subprocess.run(["ollama", "create", MODEL_NAME, "-f", str(model_dir / "Modelfile")], env=ollama_env, check=True,
               stdout=subprocess.DEVNULL)
gguf.unlink()                                # Ollama đã chép sang kho riêng
print("Đã nạp model", MODEL_NAME)
""")

code('''
# ── Proxy: chỉ cho qua request có "Authorization: Bearer <LLM_API_KEY>" ──
PROXY_CODE = r"""
import hmac, os
import aiohttp
from aiohttp import web

EXPECTED = "Bearer " + os.environ["LLM_API_KEY"]
UPSTREAM = "http://127.0.0.1:11434"

# Danh sách model chỉ là tên model, không tốn GPU: cho xem không cần khoá vì health check của assistant
# (GET {BaseUrl}models) không gửi Authorization.
PUBLIC_PATHS = {("GET", "/v1/models")}

async def handle(request):
    public = (request.method, request.path) in PUBLIC_PATHS
    if not public and not hmac.compare_digest(request.headers.get("Authorization", ""), EXPECTED):
        return web.json_response({"error": "unauthorized"}, status=401)
    if not public:
        open("/tmp/last_activity", "w").close()      # notebook đọc mtime để tự tắt khi không ai dùng
    headers = {k: v for k, v in request.headers.items() if k.lower() in ("content-type", "accept")}
    async with request.app["session"].request(request.method, UPSTREAM + request.rel_url.path_qs,
                                              data=await request.read(), headers=headers) as upstream:
        response = web.StreamResponse(status=upstream.status,
                                      headers={"Content-Type": upstream.headers.get("Content-Type", "application/json")})
        await response.prepare(request)
        async for chunk in upstream.content.iter_any():
            await response.write(chunk)
        await response.write_eof()
        return response

async def open_session(app):
    app["session"] = aiohttp.ClientSession(timeout=aiohttp.ClientTimeout(total=600))

async def close_session(app):
    await app["session"].close()

app = web.Application(client_max_size=32 * 1024 * 1024)
app.on_startup.append(open_session)
app.on_cleanup.append(close_session)
app.router.add_route("*", "/{tail:.*}", handle)
web.run_app(app, host="127.0.0.1", port=int(os.environ["PROXY_PORT"]), print=None)
"""
pathlib.Path("/tmp/proxy.py").write_text(PROXY_CODE)
proxy_env = dict(os.environ, LLM_API_KEY=LLM_API_KEY, PROXY_PORT=str(PROXY_PORT))

def start_proxy():
    return subprocess.Popen(["python", "/tmp/proxy.py"], env=proxy_env,
                            stdout=open("/tmp/proxy.log", "a"), stderr=subprocess.STDOUT)

proxy_proc = start_proxy()
assert wait_http(f"http://127.0.0.1:{PROXY_PORT}/"), "Proxy không khởi động – xem /tmp/proxy.log"
print("Proxy đang chạy")
''')

code("""
# ── ngrok với domain cố định ──
from pyngrok import conf, ngrok
conf.get_default().auth_token = NGROK_AUTHTOKEN
conf.get_default().monitor_thread = False
# 127.0.0.1 chứ không phải "localhost": agent ngrok mới có thể phân giải localhost sang IPv6 [::1], proxy chỉ nghe IPv4.
UPSTREAM_ADDR = f"127.0.0.1:{PROXY_PORT}"
tunnel = ngrok.connect(UPSTREAM_ADDR, "http", domain=NGROK_DOMAIN)
PUBLIC = f"https://{NGROK_DOMAIN}"
print("Tunnel:", PUBLIC)
""")

code("""
# ── Tự kiểm tra qua URL công khai: thiếu khoá phải bị chặn, có khoá phải trả lời ──
UA = {"User-Agent": "smartparking-notebook/1.0"}
auth = {"Authorization": "Bearer " + LLM_API_KEY, **UA}
print("Proxy trên máy, thiếu khoá:", requests.post(f"http://127.0.0.1:{PROXY_PORT}/v1/chat/completions", json={}, timeout=10).status_code)
no_key = requests.post(f"{PUBLIC}/v1/chat/completions", json={"model": MODEL_NAME, "messages": []}, headers=UA, timeout=30)
assert no_key.status_code == 401, (f"Qua ngrok, request thiếu khoá phải bị 401 nhưng nhận {no_key.status_code} "
                                   f"(ngrok-error-code={no_key.headers.get('ngrok-error-code')}): {no_key.text[:300]!r}")
models = requests.get(f"{PUBLIC}/v1/models", headers=auth, timeout=30).json()
assert any(m["id"].startswith(MODEL_NAME) for m in models.get("data", [])), models

def ask(question, max_tokens=200):
    t = time.time()
    r = requests.post(f"{PUBLIC}/v1/chat/completions", headers=auth, timeout=300, json={
        "model": MODEL_NAME, "stream": False, "max_tokens": max_tokens, "temperature": 0.2,
        "messages": [{"role": "user", "content": question}]})
    r.raise_for_status()
    body = r.json()
    return time.time() - t, body["choices"][0]["message"]["content"], body.get("usage", {})

warm, _, _ = ask("Xin chào", max_tokens=8)                       # lần đầu nạp model lên GPU
took, answer, usage = ask("Bãi đỗ xe mở cửa lúc mấy giờ? Trả lời ngắn gọn.")
print(f"Lần đầu (nạp model lên GPU): {warm:.1f}s")
print(f"Câu thử: {took:.1f}s, {usage.get('completion_tokens', '?')} token → {answer[:200]!r}")
print(subprocess.run(["ollama", "ps"], env=ollama_env, capture_output=True, text=True).stdout)
print("=" * 60)
print("SẴN SÀNG –", PUBLIC + "/v1/", f"(tự tắt sau {RUN_HOURS} giờ)")
print("=" * 60)
""")

code("""
# ── Giữ máy chạy; tự dựng lại Ollama / proxy / tunnel nếu bị tắt; tự tắt khi hết giờ hoặc không ai dùng ──
deadline = time.time() + RUN_HOURS * 3600
pathlib.Path("/tmp/last_activity").touch()           # tính giờ rảnh từ lúc sẵn sàng
while time.time() < deadline:
    idle = (time.time() - os.path.getmtime("/tmp/last_activity")) / 60
    if idle >= IDLE_MINUTES:
        print(time.strftime("%H:%M"), f"không có request {idle:.0f} phút – tự tắt để tiết kiệm GPU")
        break
    time.sleep(60)
    if ollama_proc.poll() is not None:
        print("Ollama dừng – khởi động lại"); ollama_proc = start_ollama(); wait_http(OLLAMA)
    if proxy_proc.poll() is not None:
        print("Proxy dừng – khởi động lại"); proxy_proc = start_proxy()
    if not ngrok.get_tunnels():
        print("Tunnel mất – mở lại"); tunnel = ngrok.connect(UPSTREAM_ADDR, "http", domain=NGROK_DOMAIN)
    left = (deadline - time.time()) / 3600
    print(time.strftime("%H:%M"), f"đang chạy, rảnh {idle:.0f} phút, còn tối đa {left:.1f} giờ")
ngrok.kill()
print("Đã tắt.")
""")

notebook = {"cells": cells, "metadata": {"kernelspec": {"display_name": "Python 3", "language": "python", "name": "python3"},
                                         "language_info": {"name": "python"}},
            "nbformat": 4, "nbformat_minor": 5}
(HERE / "smartparking-llm-server.ipynb").write_text(json.dumps(notebook, ensure_ascii=False, indent=1), encoding="utf-8")
(HERE / "kernel-metadata.json").write_text(json.dumps({
    "id": "khiominhk19fptuhcm/smartparking-llm-server", "title": "smartparking-llm-server",
    "code_file": "smartparking-llm-server.ipynb", "language": "python", "kernel_type": "notebook",
    "is_private": True, "enable_gpu": True, "enable_tpu": False, "enable_internet": True,
    "dataset_sources": [], "kernel_sources": [], "competition_sources": [], "machine_shape": "NvidiaTeslaT4",
}, indent=1), encoding="utf-8")
print("ok", len(cells), "cells")
