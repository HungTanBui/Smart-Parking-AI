# Integration & test plan: AI assistant ↔ Frontend

AI group (AI2) · 06/10/2026 · status: **plan – no frontend code changed yet**

## 1. Current state (verified)

**Frontend** (`smart-parking-frontend`, branch `features/Implementation_ParkingBuilding3D`; `develop` has only the first commit):
React 19 · Vite 8 · TypeScript 6 · Zustand · React Router 7 · SignalR · Three.js.

| Item | Status | Impact on AI integration |
|---|---|---|
| Tests | **No** test framework yet (no Vitest/Jest/Playwright) | Agree on test tooling with the FE team first |
| API calls | `services/api/*.service.ts` are all `TODO`, no shared HTTP client | The assistant will be the first service calling a real API → should set the pattern |
| Configuration | No environment variable for the API address | Needs `VITE_ASSISTANT_API_URL` |
| Sign-in | Only `useUserStore` (userId, role); no JWT yet | The assistant runs in guest mode until Auth (Sprint 2, FS3–FS4) is done |
| AI UI | None (the "AI" text in the UI is a static label; `TestScenarioBar` is a fake scenario for the 3D map) | Needs a new assistant widget |

**AI side** – contract in place: `contracts/assistant-api.json` (OpenAPI).

| Endpoint | Used for |
|---|---|
| `POST /api/assistant/chat` | send a question (text or a voice transcript `channel: "voice"`, with GPS when available) |
| `POST /api/assistant/conversations/{id}/actions/{actionId}/confirm` | the user taps Confirm / Cancel on a reservation/cancellation draft |
| `DELETE /api/assistant/conversations/{id}` | end the conversation |
| `GET /api/assistant/speech/{speechId}` | spoken reply – 16-bit PCM, 24 kHz, mono (played with Web Audio) |

Every response has the shape `{ success, message, errorCode, data, timestamp }`.

Verified for real: CORS for `http://localhost:5173` (Vite's default port) **passes**; other origins are blocked.
**Bug found:** the `X-Tts-Model`, `X-Audio-Sample-Rate` headers aren't exposed via CORS → frontend JS can't read them
(AI-side fix: `WithExposedHeaders(...)` – task A1 below).

## 2. Goals per sprint (following `SPS - Sprint x Planning.docx`)

| Sprint | Related work | Who |
|---|---|---|
| 2 (current) | This plan + agree the API contract + test tooling with the FE team | AI2 + FE representative |
| 3 | `assistant.service.ts`, types generated from OpenAPI, FE unit tests against a fake API | AI2 (MR proposed to the FE repo) |
| 4 | *Integrate Voice Assistant on Web*: chat widget + microphone + voice playback, E2E tests | AI2, FE review |
| 5 | Plate recognition at the gate (vision-service) for *Staff Portal / Auto check-in* | FS4–FS6 + AI1 |

## 3. Test strategy (cheap → expensive)

### Layer 1 – Contract (every build, no server needed)
- Generate TypeScript types from `contracts/assistant-api.json` (`openapi-typescript`) → the frontend uses the right field names;
  if the contract changes and the FE hasn't updated → `tsc` fails right away.
- The AI side keeps `contracts/assistant-api.json` in sync with the code (re-exported from Swagger on every API change; existing integration tests).

### Layer 2 – Frontend unit tests (Vitest + React Testing Library + MSW fake API)
No assistant-service needed. Cases:

| # | Case | Expected |
|---|---|---|
| U1 | Send a question → `success: true` | show the reply, keep `conversationId` for the next turn |
| U2 | `pendingActions` present (reservation draft) | show Confirm / Cancel; tapping → calls `.../confirm` with the right `actionId` |
| U3 | `success: false` + `errorCode` (e.g. `MESSAGE_TOO_LONG`, `UNAUTHORIZED`) | show the `message`, the UI doesn't break |
| U4 | Assistant in fallback mode (`degraded`) | show a "fallback mode" label |
| U5 | `speechId` present | call `/speech/{id}`, play the PCM; on 503 → read with the browser's voice |
| U6 | Network error / server down / timeout | a resend button, no endless spinner |
| U7 | Navigation actions (Google Maps links) | open the right link |

### Layer 3 – Real integration on a dev machine (Playwright, assistant-service + Vite)
Run assistant-service in Development with `MockData:Seed=42` (fixed data) and the self-hosted model via Ollama; FE `npm run dev`.

| # | E2E scenario | Check |
|---|---|---|
| E1 | Guest asks "bãi nào gần đây còn chỗ" (simulated GPS in Thủ Đức) | the reply names a real lot from the sample data |
| E2 | Signed-in user reserves → draft → Confirm | the reservation status changes; cancel → nothing reserved |
| E3 | Voice channel: type a transcript (fake microphone) | `channel: voice`, a `speechId`, the audio plays |
| E4 | Stop assistant-service midway | the FE shows a friendly error (U6 in a real environment) |
| E5 | CORS & headers | calls from `localhost:5173` succeed, `X-Tts-Model` readable (after A1) |

A real microphone can't be automated in Playwright → E3 uses a transcript; test the microphone manually with a checklist
(Chrome + Edge, allow/deny microphone permission, HTTPS outside localhost).

### Layer 4 – AI quality (exists, AI side)
`llm/eval/run_eval.py` (63 held-out cases), `stt/run_bench.py` (Vietnamese STT). Not FE tests, but run before
every model/prompt change so the FE never gets worse replies.

## 4. Users & sign-in while waiting for Auth

- Before JWT: the FE calls as a guest (personal tools are hidden – by design).
- Testing signed-in users in Development: header `X-Dev-User-Id: user001|user002|user003` (the assistant only accepts this header
  in Development **and** with `Auth:AllowDevUserHeader = true`) – **never** put it in FE production code; use it only
  trong MSW/Playwright.
- Once Auth is done: the FE sends `Authorization: Bearer <JWT>`; the assistant checks the token signature: the HS256 key shared with Identity (`Jwt:SigningKey`, what the Backend does today) or an RS256 public key (`Jwt:PublicKeyPem`).

## 5. To do

**AI side (our repo):**
- A1. Expose header `X-Tts-Model`, `X-Audio-Sample-Rate` trong CORS + test.
- A2. Add request/response examples to `contracts/assistant-api.json` (MSW reuses them as fake data).
- A3. A guide for the FE to run assistant-service: command, port 5006, Seed 42, sample users (added to README-AI.md).

**To agree with the FE team (before touching the FE repo):**
- F1. Agree on test tooling: Vitest + React Testing Library + MSW (unit), Playwright (E2E) – the repo has no tests yet.
- F2. The `VITE_ASSISTANT_API_URL` variable name, where the shared HTTP client lives (the assistant is the first real service).
- F3. Where the assistant widget goes (floating button bottom right, on customer pages; lazy-loaded so the 3D map page stays light).
- F4. Process: `feature/...` branches from the FE repo's `develop`, MRs reviewed by the FE team.

**Suggested order:** A1–A3 → a short meeting with the FE to settle F1–F4 → MR 1 (test tooling + OpenAPI types + U1–U7) →
MR 2 (widget + voice) → E1–E5 on a dev machine → E2E into CI once the FE team has a pipeline.

## 6. Risks

| Risk | Mitigation |
|---|---|
| The FE `develop` is still empty, code lives on feature branches | Keep AI MRs small, rebase onto `develop` as the FE team merges |
| No Auth/JWT yet | test with the dev header in Development; production stays guest-only until Auth is done |
| The microphone needs HTTPS outside localhost | demo on localhost; the cloud deployment (Sprint 6) enables HTTPS |
| The self-hosted LLM is slow on CPU (~40 s/turn), no cloud fallback | demo on a GPU machine / vLLM; the FE shows a "thinking" state + cancel; Ollama down → rule-based fallback |
| The 3D map page is heavy | lazy-load the assistant widget, never block 3D rendering |
