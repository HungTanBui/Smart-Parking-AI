# llm-cloud – the assistant model on a free cloud GPU

Runs the fine-tuned assistant model (`smartparking-qwen-v7-step260`, Qwen2.5-7B Q4_K_M, see `models/Modelfile`) on a
**Kaggle GPU** and exposes it to the whole team through a **Cloudflare Worker** with a fixed URL. Team members only set
two variables – no Ollama, no 4.4 GB download (user guide: `docs/HUONG_DAN_AI.md` section 12).

```
assistant-service ──► Cloudflare Worker ──► ngrok (fixed dev domain) ──► Kaggle notebook: aiohttp proxy ──► Ollama (T4 GPU)
                      checks LLM_API_KEY                                   checks LLM_API_KEY
                      starts the notebook via the Kaggle API when it is off
```

| Folder | What |
|---|---|
| `kaggle/make_notebook.py` | Generates `smartparking-llm-server.ipynb` + `kernel-metadata.json` (Kaggle `khiominhk19fptuhcm/smartparking-llm-server`) |
| `worker/` | Cloudflare Worker `smartparking-llm-gateway` (`src/index.js`, `wrangler.toml`, `setup.bat`) |

## Behaviour

- **Model on** → the Worker forwards OpenAI-compatible requests (`/v1/chat/completions`, `/v1/models`) to ngrok.
  Short answer ≈ 2 s, assistant turns with tool calls 5–15 s.
- **Model off** → a chat request makes the Worker start the notebook (Kaggle `SaveKernel`) and return, immediately, an
  OpenAI-shaped reply *"Trợ lý AI đang được khởi động (khoảng 5–10 phút)…"*, so the assistant shows it as a normal message.
  Cold start ≈ 4.5 min. `GET /v1/models` never starts the notebook (health checks would burn GPU time).
- **Idle 30 min** (no chat request) or **6 h** (`RUN_HOURS`) → the notebook shuts itself down.
- `POST /wake` (with the key) starts it ahead of a demo; `GET /status` → `{"upstream": true|false, "kaggle": "RUNNING"|…}`.
- A KV namespace (`WAKE_STATE`) remembers the last start for 3 minutes, so a burst of messages starts one session only
  (Kaggle allows 2 batch GPU sessions per account).

## Secrets (never in git)

| Secret | Where |
|---|---|
| `LLM_API_KEY` | Worker secret, Kaggle Secret, and each assistant's `LLM_API_KEY` / `LocalLlm__ApiKey` |
| `NGROK_AUTHTOKEN` | Worker secret and Kaggle Secret |
| `KAGGLE_API_TOKEN` | Worker secret only (lets it start the notebook) |

**Why the Worker hands out secrets:** Kaggle does **not** expose Kaggle Secrets to runs started through the API
(`get_secret` → HTTP 400). Each time the Worker starts the notebook it writes a bootstrap token into the config cell
(`BOOTSTRAP = "<unix time>.<HMAC-SHA256(LLM_API_KEY, 'bootstrap:<time>')>"`); the notebook exchanges it at
`GET /bootstrap?token=…` for `NGROK_AUTHTOKEN` + `LLM_API_KEY`. The token expires after 1 hour, so the copies left in the
private notebook's version history are useless. Runs started by hand on kaggle.com read Kaggle Secrets as usual.

## Set up / update

1. **ngrok**: free account → *Domains* shows the account's fixed dev domain → put it in `NGROK_DOMAIN`
   (`kaggle/make_notebook.py`) and `UPSTREAM` (`worker/wrangler.toml`).
2. **Kaggle** (phone-verified account): notebook editor → *Add-ons → Secrets* → add `LLM_API_KEY`, `NGROK_AUTHTOKEN`.
   Then `python deploy/llm-cloud/kaggle/make_notebook.py` and `kaggle kernels push -p deploy/llm-cloud/kaggle`.
   That API-started run stops at the secrets step – expected; it only uploads the source the Worker will run.
3. **Cloudflare** (free, Node 18+): `deploy\llm-cloud\worker\setup.bat` – login, deploy, then the three secrets.
   First time only: `npx wrangler kv namespace create WAKE_STATE` and put the id in `wrangler.toml`.
4. Code change → `npx wrangler deploy` (worker) or regenerate + push the notebook (step 2).

## Known quirks

- Cloudflare blocks the default `Python-urllib` User-Agent (`403 error code: 1010`); set another one in scripts.
  The .NET assistant, curl and browsers are fine.
- Kaggle `lastRunTime` does not change per run and the session status is empty for stopped runs (the Python SDK then
  prints `QUEUED`, the enum default) – hence the KV cooldown instead of trusting the status.
- The assistant's LLM health check (`GET {BaseUrl}models`) sends no key, so the proxy and the Worker serve
  `GET /v1/models` without one (it only lists model names).
- Free tiers: Kaggle 30 GPU h/week, ngrok 20k requests + 1 GB/month, Cloudflare 100k requests/day – fine for testing
  and demos, not for production. Prompts pass through Cloudflare, ngrok and Kaggle.
