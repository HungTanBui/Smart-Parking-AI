# Release checklist – AI services

For whoever ships a new version of `assistant-service` and `vision-service` (end of sprint, demo, final hand-over).
Run every step from the repo root. Commands are PowerShell.

## 1. Before building

- [ ] The release branch is merged and pulled: `git pull --ff-only`.
- [ ] Tests pass:
  ```powershell
  dotnet test SmartParkingSystem.slnx
  cd services/vision-service; .venv\Scripts\python -m pytest; cd ../..
  ```
- [ ] `.env` exists (copied from `.env.example`) and is **not** tracked: `git status --short .env` prints nothing.
- [ ] `JWT_SIGNING_KEY` equals `JWT_SECRET` of the Backend you deploy against, or signed-in users are treated as guests.

## 2. Build and tag

Images are named `smartparking-ai/<service>:<tag>`. Use one tag per release so the previous one stays available for rollback.

```powershell
$env:AI_IMAGE_TAG = "sprint6"                       # or set AI_IMAGE_TAG=sprint6 in .env
docker compose build assistant vision piper
docker images smartparking-ai/*                     # the new tag must be listed
```

Measured sizes (Sprint 6): assistant-service ~360 MB, vision-service ~920 MB.

## 3. Start and check

```powershell
docker compose up -d --no-deps assistant vision     # cloud LLM; add ollama piper to self-host the model and voice
docker compose ps                                   # assistant and vision: healthy (about 20–40 s after start)
```

| Check | Expected |
|---|---|
| `GET http://localhost:5006/health` | `{"status":"ok"}` |
| `GET http://localhost:5005/health` | `{"status":"ok"}` |
| Chat with Navi in the web app (Backend Gateway on 8080) | A reply with the AI badge, not "Dự phòng" |
| Ask for a booking, then confirm the draft | The reservation appears in the Backend |
| `docker compose logs assistant` | No `fail:` lines at start-up |

A reply marked "Dự phòng" (fallback) means the LLM is unreachable: check `LOCAL_LLM_BASE_URL`, `LLM_API_KEY`, and that the GPU endpoint is up
([deploy/llm-cloud/README.md](../deploy/llm-cloud/README.md)).

## 4. Rollback

The previous images stay on the machine under their old tag:

```powershell
$env:AI_IMAGE_TAG = "sprint5"
docker compose up -d --no-deps --no-build assistant vision
```

`--no-build` keeps compose from rebuilding the old tag from the current source. If the old tag was never built on this machine,
check out the old release commit and build it there.

## 5. Known start-up warnings (safe)

- `Storing keys in a directory '/home/app/.aspnet/DataProtection-Keys' that may not be persisted` – the assistant does not use
  cookies or anti-forgery tokens, so losing these keys on restart has no effect.

## 6. After the release

- [ ] Tag the commit in git (Owner pushes): `git tag ai-sprint6`.
- [ ] Note the image tag, LLM model name (`LOCAL_LLM_MODEL`) and Backend branch tested against in the sprint report.
