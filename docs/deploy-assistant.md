# Deploying the AI assistant (Demo build)

Goal: an HTTPS link so mentors, the FE team and testers can open the **`/demo`** page on a computer or phone, speak or type a question, and watch
the assistant find lots, reserve and give directions on real parking data. With `Backend:Mode=Hybrid` (default) the data comes from the real Backend Gateway; `Mock` uses the offline catalogue.

```
Browser ──HTTPS──► Cloudflare Tunnel ──► assistant-service :5006/8080 ──► Ollama (fine-tuned model) :11434
                                                     └──► Piper TTS :5002 (optional)
```

## 1. Choosing a deployment

| Option | When | Needs | Cost |
|---|---|---|---|
| **A. Laptop + Cloudflare Tunnel** | A demo in a meeting or with a mentor; fastest | .NET 10, Ollama, `cloudflared` | Free |
| **B. Docker Compose** | The whole team runs it identically, or on a lab PC | Docker Desktop (Windows: WSL2) or Docker on Linux | Free |
| **C. 24/7 server / VM** | A link that stays up | Linux VM ≥ 16 GB RAM (CPU) or an NVIDIA GPU | Depends on the provider |

**Hardware.** The 7B model (q4_k_m, ~4.7 GB) needs about **6 GB of free RAM**.

| Machine | Per question | First question after start-up |
|---|---|---|
| CPU only (Ryzen 5 laptop) | 30–90 seconds | Longer, possibly minutes (the long system prompt must be processed) |
| GPU ≥ 8 GB VRAM | 2–5 seconds | Fast |

**Environment.** `ASPNETCORE_ENVIRONMENT` decides what the service enables:

| | Production | **Demo** | Development |
|---|---|---|---|
| API `/api/assistant/*` | ✓ | ✓ | ✓ |
| Trang test `/demo`, Swagger | ✗ | ✓ | ✓ |
| Pick a sample user via the `X-Dev-User-Id` header | ✗ (JWT only) | ✓ | ✓ |
| Debug info (tools called, timings) | ✗ | ✓ | ✓ |
| Fine-tune data endpoints `/dev/llm/*` | ✗ | ✗ | ✓ |
| LLM timeout | 90 seconds | 300 seconds (CPU) | 90 seconds |
| Model warm-up on start-up | ✗ | ✓ | ✗ |

> Use **Demo** only with `Backend:Mode=Mock`. With the real Backend (`Hybrid`), run **Production**, because Demo lets anyone impersonate another user.

## 2. Option A: laptop + Cloudflare Tunnel (recommended for a demo)

**Step 1. Import the model into Ollama** (skip if `ollama list` already shows `smartparking-qwen-v7-step260`):

```powershell
cd services/assistant-service/llm/finetune
.\import_to_ollama.ps1 -Gguf "D:\download\smartparking-qwen-v7-step260-q4_k_m.gguf" -Name smartparking-qwen-v7-step260
```

**Step 2. Configure Ollama.** Run the 2 commands below, then quit Ollama from the system tray and open it again:

```powershell
setx OLLAMA_KEEP_ALIVE 24h     # by default Ollama unloads the model after 5 idle minutes → the next question waits for a reload
setx OLLAMA_NUM_PARALLEL 2     # 2 cache slots: keeps the prompts of both the typing and the voice channel
```

Why: each question carries about 3,200 tokens of fixed prompt (rules + tool definitions). A laptop CPU processes only ~15 tokens/second, so
**the first time takes about 3–4 minutes**. After that Ollama reuses the cached part and it takes about 30 seconds. The typing and voice channel
prompts differ, so with 1 slot every switch between them is slow again.

**Step 3. Run the service in Demo mode.** This command uses the `demo` launch profile:
- `ASPNETCORE_ENVIRONMENT=Demo`;
- it still reads the keys in your user-secrets (SerpApi, Azure Speech);
- it opens the browser for you.

```powershell
cd services/assistant-service/src/SmartParking.Assistant.Api
dotnet run --launch-profile demo        # → http://localhost:5006/demo
```

**Step 4. Wait for the warm-up.** Demo mode warms the model up on start-up (`Assistant:WarmUpOnStartup`):
it sends the typing channel prompt, then the voice channel prompt. The `/demo` page header shows **"Đang làm nóng model (k/2)"**.
On CPU this takes about 5–8 minutes. Start the demo only when the header switches to **"Model sẵn sàng"**.
Remember to start the service **before** the demo.

**Step 5. Create a public HTTPS link.** The browser's microphone and GPS require HTTPS; `localhost` is the only exception.

```powershell
winget install --id Cloudflare.cloudflared      # install once
cloudflared tunnel --url http://localhost:5006
```

The terminal prints something like `https://<random-name>.trycloudflare.com`. Send **`https://<random-name>.trycloudflare.com/demo`** to the viewers.
- The link changes on every run. A fixed link needs a Cloudflare account and a domain (*named tunnel*).
- Press `Ctrl+C` to kill the link right after the demo.
- On a phone: open the link in Chrome, allow the microphone, then tap the green microphone button.

## 3. Option B: Docker Compose

Run from the repo root. Compose has `assistant`, `ollama`, `piper` (voice), `vision`, and `tunnel` (optional).

```powershell
copy .env.example .env
```

Edit `.env`:

```ini
ASSISTANT_ENVIRONMENT=Demo
LOCAL_LLM_MODEL=smartparking-qwen-v7-step260
SERPAPI_API_KEY=            # leave empty for a public link so strangers don't use up your quota
AZURE_SPEECH_KEY=           # empty → self-hosted Piper / browser voice
```

**Getting the model into the container:** copy the GGUF file into `models/` as **`smartparking.gguf`**. That folder is mounted into Ollama at `/models`, and `.gguf` files are never committed.

```powershell
copy "D:\download\smartparking-qwen-v7-step260-q4_k_m.gguf" models\smartparking.gguf
docker compose up -d --build
docker compose exec ollama ollama create smartparking-qwen-v7-step260 -f /models/Modelfile
docker compose exec ollama ollama list               # must show smartparking-qwen-v7-step260
```

Open http://localhost:5006/demo. The header status must show **"Model sẵn sàng"**. Warm the model up as in step 4 of option A.

**Public HTTPS link:**

```powershell
docker compose --profile tunnel up -d
docker compose logs tunnel | findstr trycloudflare    # Linux/macOS: | grep trycloudflare
```

**Health:** `docker compose ps` must show `assistant` and `vision` as `healthy` (both have a `/health` healthcheck).

**Image tags:** images are named `smartparking-ai/<service>:${AI_IMAGE_TAG}` (`local` when empty). Build a release with
`$env:AI_IMAGE_TAG="sprint6"; docker compose build`; see [release-checklist.md](release-checklist.md) for rollback.

**Common commands:**

| Task | Command |
|---|---|
| Xem log | `docker compose logs -f assistant` |
| Update the code | `git pull`, then `docker compose up -d --build assistant` |
| Stop everything (models stay in the volume) | `docker compose --profile tunnel down` |
| Run Ollama on an NVIDIA GPU | `docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d` |

**Windows + Docker Desktop:** WSL2 gets only ~50% of RAM by default. If Ollama runs out of memory, create `%UserProfile%\.wslconfig`
with the content below, then run `wsl --shutdown` and reopen Docker Desktop:

```ini
[wsl2]
memory=10GB
```

## 4. Option C: 24/7 Linux server / VM

Needs an Ubuntu 22.04/24.04 VM with ≥ 16 GB RAM, or an NVIDIA GPU. Never expose port 11434 (Ollama) to the Internet.

1. Install Docker:
   ```bash
   curl -fsSL https://get.docker.com | sudo sh
   sudo usermod -aG docker $USER      # log out and back in
   ```
2. Clone the repo. It's private, so use a read-only *Deploy token* (GitLab → Settings → Repository → Deploy tokens):
   ```bash
   git clone https://<user>:<token>@<gitlab>/<group>/SmartParkingSystem.git
   cd SmartParkingSystem
   ```
3. Copy the model from your machine to the server:
   ```bash
   scp smartparking-qwen-v7-step260-q4_k_m.gguf <user>@<ip-server>:~/SmartParkingSystem/models/smartparking.gguf
   ```
4. Create `.env` as in option B, then continue: `docker compose up -d --build`, `ollama create`, `--profile tunnel`.
5. For a fixed link on your own domain:
   - use a Cloudflare *named tunnel*;
   - or open port 443 with Caddy as an HTTPS reverse proxy to `localhost:5006`.

Notes:
- **ARM VMs** (e.g. Ampere): the .NET, Ollama and cloudflared images all support arm64. Only `piper` hasn't been tried on arm64; if its build fails,
  drop the `piper` service from the `up` command. The voice then falls back to the browser's voice.
- **A CPU-only server** is as slow as a laptop. Replies within 5 seconds (SRS) need a GPU.

## 5. Post-deployment checks

| Check | Expected |
|---|---|
| `GET /health` | `{"status":"ok"}` |
| `GET /demo/api/status` | `"environment":"Demo"`, `"llm":{…"state":"ready"}` |
| `/demo` page | The map has green/red dots, the footer says "461 bãi · 444 địa điểm thật…" |
| Scenario "1. Bãi gần nhất" | The reply has the **AI** badge (not "Dự phòng"); the mentioned lot turns orange on the map |
| Scenario "6. Đặt chỗ" (user001) | A **Bản nháp đặt chỗ** card appears; tapping Confirm → "Kết quả từ Backend" |
| Microphone on a phone (via the HTTPS link) | Text appears while speaking and is sent automatically at the end |

## 6. Troubleshooting

| Symptom | Cause / fix |
|---|---|
| Header says "Ollama tắt → chế độ dự phòng" | Ollama isn't running, or `LocalLlm:BaseUrl` is wrong. The assistant still answers by rules from Backend data |
| Header says "Ollama chưa có model …" | The model name in Ollama differs from `LOCAL_LLM_MODEL` / `LocalLlm:Model` → rerun `ollama create` with the right name |
| Chat spins for ages (minutes) | The model hasn't finished warming up (see the header), or the CPU is busy with games/heavy apps. The waiting bubble counts seconds and has a **Cancel** button |
| Badge "Dự phòng: model phản hồi quá chậm" | `LocalLlm:TimeoutSeconds` exceeded (Demo: 300 seconds). Wait for the warm-up, close heavy apps, or raise `LocalLlm__TimeoutSeconds` |
| The microphone button says it "only works over HTTPS" | Opened via `http://<IP>` → use the `https://…trycloudflare.com` link or `localhost` |
| Empty map | The tile server is blocked (`tile.openstreetmap.org` is often blocked in VN). The page uses OSM France and falls back to Esri on errors; check the network / firewall |
| Error "Bạn gửi quá nhiều yêu cầu" | Demo rate limit: 20 questions/minute for guests, 30/minute per sample user (`appsettings.Demo.json`) |
| The tunnel link returns 502 | The service isn't running or the port is wrong; `cloudflared` must point to `http://localhost:5006` (option A) or `http://assistant:8080` (compose) |

## 7. Security with a public link

- Anyone with the link can use the model on your machine and pick a sample user. Share the link only with those who need it, then close the tunnel after the demo.
- Don't type real personal information into the chat; conversations live only in RAM and vanish when the service stops.
- Keys (SerpApi, Azure) go in `.env` or user-secrets, never committed. For a public link, leave `SERPAPI_API_KEY` empty:
  the assistant still returns Google Maps links, only real travel times are lost.
- Ollama has no authentication, so compose exposes port 11434 on `127.0.0.1` only. Don't change it to `0.0.0.0`.

## 8. Real parking data

- `Backend/Mock/Data/real-parking-places.json` holds **444 real places**: 34 areas in 10 provinces/cities, taken from Google Maps via SerpApi on 07/10/2026.
- Real: name, address, coordinates, phone, rating, opening hours.
- Simulated (fixed by `MockData:Seed`): capacity, free spots, price, amenities.
- Plus 12 fixed lots used by evals and 5 lots at the FPT University campuses, **461 lots** in total. The script drops Google places duplicating fixed lots.

Refreshing or extending the data (each area × keyword costs 1 SerpApi request; the free plan has 250/month):

```powershell
cd services/assistant-service/src/SmartParking.Assistant.Api
$env:SERPAPI_KEY = (dotnet user-secrets list | Select-String '^SerpApi:ApiKey = (.+)$').Matches[0].Groups[1].Value
python ../../tools/mockdata/fetch_real_places.py            # more areas: edit AREAS in the script
python ../../tools/mockdata/fetch_real_places.py --offline  # rebuild from the cache only, no requests
```
