# Smart Parking AI

AI services of the Smart Parking System (SPACEIN), deployed separately from the Backend:

| Service | Stack | Port | What it does |
|---|---|---|---|
| `assistant-service` (Navi) | .NET 10, Clean Architecture | 5006 | Chat + voice assistant: find lots, fees, policies, my vehicles, find my car, reservation/cancellation **drafts** the user confirms |
| `vision-service` | Python 3.12, FastAPI, ONNX Runtime | 5005 | Licence plates, vehicle body type, face match from camera images |
| `ollama` | Ollama | 11434 (host only) | Self-hosted fine-tuned LLM (optional: the team default is the cloud GPU endpoint) |
| `piper` | Piper TTS | internal only | Self-hosted Vietnamese voice (optional) |

```
Frontend ──► Backend API Gateway :8080 ──/api/assistant/**──► assistant-service :5006 ──► LLM (cloud GPU or Ollama)
                     ▲                                               │
                     └──────────── real data (lots, prices, vehicles, reservations, sessions) ◄─┘
Backend (Session, Parking, Vehicle) ──► vision-service :5005
```

## Quick start (Docker)

Requires Docker Desktop (Windows: WSL2). Run from the repo root:

```powershell
copy .env.example .env        # fill LLM_API_KEY and JWT_SIGNING_KEY (= JWT_SECRET of the Backend); never commit .env
docker compose up -d --build --no-deps assistant vision
docker compose ps             # assistant and vision must be "healthy"
```

| Check | Expected |
|---|---|
| http://localhost:5006/health | `{"status":"ok"}` |
| http://localhost:5005/health | `{"status":"ok"}` |
| Chat in the web app (Navi) through the Gateway | A reply with the AI badge; without `LLM_API_KEY` the service still answers in fallback mode |

`--no-deps` skips Ollama (several GB) and Piper when the LLM runs on the cloud endpoint. To run the model locally instead, see
[docs/deploy-assistant.md](docs/deploy-assistant.md) option B.

## Documentation

| Read | When |
|---|---|
| [docs/getting-started.md](docs/getting-started.md) | First time: run Backend + AI + Frontend together and chat with Navi (Vietnamese) |
| [docs/HUONG_DAN_AI.md](docs/HUONG_DAN_AI.md) | Full user and setup guide for Navi, ports and config lookup (Vietnamese) |
| [README-AI.md](README-AI.md) | Developer overview: keys, running without Docker, tests |
| [docs/deploy-assistant.md](docs/deploy-assistant.md) | Deploy options: laptop + tunnel, Docker Compose, 24/7 server, GPU |
| [docs/release-checklist.md](docs/release-checklist.md) | Shipping a release: checks, image tags, rollback |
| [docs/architecture.md](docs/architecture.md) | Service boundaries and Clean Architecture layers |
| [docs/integration/ai-backend-api.md](docs/integration/ai-backend-api.md) | Which Backend APIs the assistant calls |
| [contracts/](contracts/) | OpenAPI of the assistant and vision APIs |
| [deploy/llm-cloud/README.md](deploy/llm-cloud/README.md) | The cloud GPU LLM endpoint |

## API

All assistant responses use the shared envelope `{ success, message, errorCode, data, timestamp }`.

| Endpoint | Purpose |
|---|---|
| `POST /api/assistant/chat` | Text message or voice transcript, optional GPS |
| `POST /api/assistant/conversations/{id}/actions/{actionId}/confirm` | Confirm or reject a reservation/cancellation draft |
| `DELETE /api/assistant/conversations/{id}` | End the conversation |
| `GET /api/assistant/speech/{speechId}` | Stream the spoken reply |
| `GET /health` | Liveness |

## Tests

```powershell
dotnet test SmartParkingSystem.slnx                      # assistant: unit, architecture, integration
cd services/vision-service; .venv\Scripts\python -m pytest   # vision (setup: services/vision-service/README.md)
```

## Security

- No secrets in the repo: keys live in `.env` (Docker) or `dotnet user-secrets` (local run).
- Booking and cancelling through the assistant are drafts only; nothing runs until the user confirms.
- Ollama has no authentication: compose binds it to `127.0.0.1` only.
