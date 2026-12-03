# Smart Parking System – AI group

GROUP 1 · HCM26_CPL_NET_07. Microservices; each service is organised with Clean Architecture – details in
[docs/architecture.md](docs/architecture.md).

| Service | Technology | Purpose | Status |
|---|---|---|---|
| [assistant-service](services/assistant-service) | .NET 10 | AI chat + voice assistant: find/suggest lots, fees, policies, my vehicles, reservation/cancellation drafts, directions | Runs against the real Backend through the Gateway (`Backend:Mode=Hybrid`); `Mock` mode for offline demos |
| [vision-service](services/vision-service) | Python · FastAPI · YOLOv8 + own plate reader, on ONNX Runtime | VN licence plates, vehicle type, occupied / wrong-spot detection from camera images | Runs; models trained on a VN plate dataset |

```
SmartParkingSystem/
├── SmartParkingSystem.slnx       # every .NET project
├── docker-compose.yml, .env.example  # assistant + Ollama (self-hosted LLM) + vision; environment variable template
├── contracts/                    # assistant & vision OpenAPI, gRPC .proto proposals for the Backend
├── services/
│   ├── assistant-service/        # src/ (Domain, Application, Infrastructure, Api), tests/, llm/ + stt/ (Python)
│   └── vision-service/           # app/ (domain, application, infrastructure, api), tests/, eval/
└── docs/                         # architecture.md, research/ (LLM & STT comparison), samples/ (sample TTS audio)
```

> **Landmark directory:** "bãi gần <place>" understands ~5,000 well-known places generated from OpenStreetMap – see [services/assistant-service/tools/landmarks](services/assistant-service/tools/landmarks/README.md). Map data © OpenStreetMap contributors (ODbL).

> **Team guide (Vietnamese):** install the v6 model, run the assistant with the Backend/Frontend and use Navi – [docs/HUONG_DAN_AI.md](docs/HUONG_DAN_AI.md).

## First run (after cloning)

The repo **contains no API keys**. It runs right after cloning; a missing key just turns the matching feature off, no errors:

| Missing | What happens | How to enable |
|---|---|---|
| Ollama + self-hosted model | The assistant answers in **fallback mode** (rule-based, using Backend data) – no complex understanding | Install Ollama + import the model (`llm/finetune/import_to_ollama.ps1`, ask the AI owner for the ~4.7 GB `.gguf`) |
| Azure Speech key **and** Piper | No server-side voice → the `/demo` test page uses the browser's voice (Edge: HoaiMy Natural) | Run self-hosted Piper – free, no key: `services/assistant-service/tts/piper/start_piper.ps1`; or an Azure key (`Tts:Providers` = Azure → Piper) |
| SerpApi key | The real-time directions tool is hidden (Google Maps links are still returned) | SerpApi key |

**Everyone uses their own keys** (sharing means a shared quota and leaks). Azure Speech: create a **Speech** resource on the **F0** tier (free 500,000 characters/month, region
`southeastasia`) at https://portal.azure.com – students use *Azure for Students* (no card) · SerpApi: https://serpapi.com.

### Option 1 – run directly (dev machine, recommended)

Requires: .NET SDK 10 (same version as the Backend).

```powershell
cd services/assistant-service/src/SmartParking.Assistant.Api
dotnet user-secrets set "AzureSpeech:Key" "<your key>"   # optional – neural voice (vi-VN-HoaiMyNeural)
dotnet user-secrets set "SerpApi:ApiKey" "<your key>"    # optional
dotnet run --launch-profile http                            # http://localhost:5006/demo (trang test)
```

`user-secrets` stores keys **on your machine**, outside the project folder
(`%APPDATA%\Microsoft\UserSecrets\smartparking-assistant-service\secrets.json`) → never in git.
The assistant **uses no cloud LLM** (Gemini removed 06/10/2026): every conversation is handled by the self-hosted model, data never leaves the server.
On a CPU-only laptop each turn takes ~40 s; a GPU machine (or a vLLM server) is much faster.

vision-service needs no key: see [services/vision-service/README.md](services/vision-service/README.md)
(`pip install -r requirements-dev.txt` – includes PyTorch, so it takes a while).

### Option 2 – Docker Compose (assistant + Ollama + vision)

```powershell
copy .env.example .env      # then fill your keys into .env (already in .gitignore)
docker compose up -d --build
```

Import the fine-tuned model into the container, enable the `/demo` page (`ASSISTANT_ENVIRONMENT=Demo`) and create an HTTPS link: see [docs/deploy-assistant.md](docs/deploy-assistant.md).

## Running assistant-service – notes

- Swagger: http://localhost:5006/swagger · Assistant test page: http://localhost:5006/demo – same design system as the React web app
  (light/dark theme, fonts, colours): chat + microphone, a map of 461 lots, sample-user picker, ready-made test scenarios.
- **Deploying for others to try** (HTTPS link, phones can use the microphone): [docs/deploy-assistant.md](docs/deploy-assistant.md).
- LLM: `Llm:Providers` = `["Local"]` – self-hosted model via Ollama (OpenAI API; switching to vLLM only changes `LocalLlm:BaseUrl`);
  without Ollama, fallback mode still answers from Backend data. Self-hosted model & fine-tuning:
  [services/assistant-service/llm/README.md](services/assistant-service/llm/README.md).
- Backend data: `Backend:Mode=Hybrid` (default) reads only real data from the Backend Gateway (lots, prices, vehicles, reservations,
  sessions); a feature the Backend has no API for answers "not available yet". `Backend:Mode=Mock` uses the offline catalogue: 461 lots,
  444 of them real Google Maps places. Rebuild it with `services/assistant-service/tools/mockdata/fetch_real_places.py`;
  `MockData:Seed` fixes the simulated parts (prices, free spots).
  Once the Backend services run → add `GrpcParkingBackendClient`, see `contracts/protos/backend/` (proposals on the Backend's real protos).

## API cho Frontend

`contracts/assistant-api.json` (OpenAPI). Every response has the same shape:

```json
{ "success": true, "message": "Xử lý thành công.", "errorCode": null, "data": { "conversationId": "…", "reply": "…" }, "timestamp": "…" }
```

| Endpoint | Description |
|---|---|
| `POST /api/assistant/chat` | Text message or voice transcript (`channel: "voice"`), with GPS when available |
| `POST /api/assistant/conversations/{id}/actions/{actionId}/confirm` | The user confirms / rejects a reservation or cancellation draft |
| `DELETE /api/assistant/conversations/{id}` | End the conversation |
| `GET /api/assistant/speech/{speechId}` | Stream the spoken reply (16-bit PCM, 24 kHz) |

## Running vision-service

See [services/vision-service/README.md](services/vision-service/README.md) – `python -m app.main`, API at http://localhost:5005/docs.

## Testing

```powershell
dotnet test SmartParkingSystem.slnx                       # unit + architecture + integration
cd services/assistant-service/llm; python eval/run_eval.py --providers Local   # assistant quality (service + Ollama must be running)
cd services/vision-service; .venv\Scripts\python -m pytest; .venv\Scripts\python -m eval.run_eval
cd services/assistant-service/stt; .venv\Scripts\python -m pytest       # STT benchmark (see stt/README.md)
```
