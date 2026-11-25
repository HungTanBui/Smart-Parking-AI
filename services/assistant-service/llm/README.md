# Self-hosted LLM for the Smart Parking Assistant

The `services/assistant-service/llm/` folder – Python tooling, **not** part of the .NET solution:
`eval/` (held-out cases + `run_eval.py`, results in `eval/results/`), `finetune/` (data generation, QLoRA notebook, Ollama import), `Modelfile`.
The commands below run from the `llm/` folder.

The assistant calls the LLM through `ILlmClient`; the provider is chosen by configuration, no code changes:

```json
"Llm":      { "Providers": [ "Local" ] },   // self-hosted model only – Gemini removed (06/10/2026)
"LocalLlm": { "BaseUrl": "http://localhost:11434/v1/", "Model": "smartparking-qwen" }
```

- `["Local"]` – conversation data **never** leaves the server (Decree 13/2023). There is no cloud LLM fallback:
  Ollama down → rule-based fallback mode.
- `"Local"` uses the OpenAI API, so it works with Ollama, vLLM, LM Studio, llama.cpp server.
- History is stored provider-neutral → if a provider fails mid-turn, the next one can take over.

## 1. Running the model with Ollama

```powershell
winget install Ollama.Ollama          # or download from https://ollama.com/download
ollama pull qwen2.5:7b                # CPU-only laptop: qwen2.5:3b
ollama create smartparking-qwen -f Modelfile
ollama run smartparking-qwen "xin chào"   # quick test
```

The `Modelfile` raises the context window to 8192 tokens (Ollama's default is too small for ~12 tools + history).

## 2. Evaluate before deciding to fine-tune

```powershell
$env:MockData__Seed=42; dotnet run --project ..\src\SmartParking.Assistant.Api --launch-profile http
python eval/run_eval.py --base http://localhost:5006 --providers Local
```

`eval/eval_cases.json` has 33 scenarios (lot search, fees, policies, my vehicles, reserve/cancel, directions, hand-over to staff,
out of scope, prompt injection). The `X-Dev-Llm-Provider` header (Development only) forces a provider per request.

Baselines: see the end of section 3 (held-out cases).

## 3. Fine-tuning the model to "understand" the project (`finetune/` folder)

Goal: the self-hosted model learns to **use Smart Parking's tools correctly** – understand what the user needs, read the Backend data
correctly (including errors), handle multi-step chains (look up `lot_id` → fee/reservation) and follow-ups ("that lot").

| Step | Where | Command / file |
|---|---|---|
| 1. Generate data | dev machine (service in Development, `MockData:Seed=42`) | `python finetune/generate_dataset.py --base http://localhost:5006 --samples 2800 --seed 41` |
| 2. Train QLoRA | Kaggle (free T4 GPU, round 4: 2 sessions × ~7.5 hours) | upload `finetune/data/train.jsonl`, `valid.jsonl` + open `finetune/train_qlora.ipynb` (2-session instructions at the top of the notebook) |
| 3. Import into Ollama | the machine running the service | `finetune/import_to_ollama.ps1 -Gguf <downloaded .gguf> -Name smartparking-qwen-v4-step260` (then `-step520`) |
| 4. Compare & choose | dev machine | `LocalLlm:Model` = each build → `python eval/run_eval.py --providers Local --out eval/results/<name>.json`; keep the higher score |

**Data (`generate_dataset.py`)**
- System prompt, tool schemas, question format and **tool results are all real**, from the service via `/dev/llm/*`
  (Development only) → training data matches production byte for byte.
- ~20 scenario types: lot search (covered/EV/price/spot filters), by area, lot details, 2-step fee, policies,
  my vehicles/sessions/reservations, reservations (draft + 5 Backend error types), asking back on missing info, cancellation, directions,
  navigation, follow-ups, hand-over to staff, and ~11% questions that **must not call tools** (out of scope, prompt injection, greetings...).
- Phrasing variants: no diacritics, lowercase, plates spelled out in words (voice channel), relative times ("7h tối mai").
- Final replies are built from templates with the exact tool figures. Gemini output is **not** used (Google's terms forbid it).

**Honest evaluation:** `eval/eval_cases.json` is held out – its wording deliberately differs from the training data. Never copy eval questions
into the data generator, or post-fine-tune scores will be inflated.

Held-out results (01/10/2026, seed 42, with the `replyNotContains` made-up-info check):

| Model | Passed | p50 | Notes |
|---|---|---|---|
| Qwen2.5-7B untrained | 7/20 | 24 s (CPU) | answers without querying the Backend, makes up `lot_id`, confuses directions/navigation |
| **smartparking-qwen-ft** (QLoRA 100 steps) | **18/20** | 42 s (CPU) | still makes up distances on area lookups; mentions a non-existent sign-in button |
| Gemini 3.5-flash-lite *(reference baseline – removed from the assistant 06/10/2026)* | 19/20 | 2.6 s | 1 miss due to a Google 503 overload |

Baseline for round 2 – 12 hard cases (`hard-*`, multi-turn/comparison/error-recovery skills) with **smartparking-qwen-ft (v1)**: **9/12**.
Misses: understanding a car by brand (made-up plate `30A-123.45`), 2 requests in 1 sentence (forgot the fee), 2 cars without asking which
(called `prepare_reservation` with a guessed plate, then asked back vaguely). These are the 3 skills the round-2 data adds.

**Round 2 – smartparking-qwen-v2** (QLoRA 260 steps, 2,208 samples, 02/10/2026): **26/32** (basic 17/20, hard 9/12), p50 41 s (CPU).
- Learned: cars by brand, 2 requests in 1 sentence, error recovery, area lookups without GPS, STT noise.
- New misses caused by a **data bug**, not the model: all 2,400 samples had the same context "23:59 Thursday 01/10/2026"
  → the model memorised "sáng mai" = 02/10 instead of reading the "Bây giờ" line (4 reservations reported "time already passed").
  Plus 2 cases made up `lot_id` (10004, 12345) instead of calling `get_parking_lots` first.
- Fix: the generator picks **a random time per sample** (`random_now`), `/dev/llm/execute-tool` runs the mock Backend
  at that exact time (`VietnamTime.TravelTo`); `LOT_NOT_FOUND`/`START_IN_PAST` errors carry a self-correction hint so the model retries at once.

**Round 3 – smartparking-qwen-v3** (`random_now` data, 06/10/2026): **27/32** (basic 19/20, hard 8/12), p50 43 s (CPU)
→ the default `LocalLlm:Model`. Results: `eval/results/eval_results_v3.json`.
- Fixed: no more "time already passed" (reads the "Bây giờ" line correctly), no more made-up `lot_id` for fees / navigation (`fee-estimate`, `navigate-command`).
- Still missing – one root cause: when **reserving**, the model calls `prepare_reservation` straight away with a **guessed** `lot_id`/plate instead of
  looking them up first (`reserve-full-info` took lot #2, which *exists* → a wrong-lot draft with no error; `hard-slot-filling`, `hard-brand-to-plate`,
  `hard-which-car`), and doesn't redraft when the user changes the duration (`hard-correction`).
- Preferred fix **in code** rather than more training: accept only `lot_id`/plates that appeared in the conversation's tool results
  (otherwise return an error with the hint "call get_parking_lots / get_my_vehicles first"). Applies to every LLM plugged into the assistant.

**Round 4 (prepared 06/10/2026)** – "longer" training under control, not just more hours:
- Code: `ToolGrounding` blocks guessed `lot_id`/plates before tools with consequences (reservations, fees, navigation).
- Evaluation set: 33 → **63 cases** (`r4-*`) so a 1-case difference is no longer ±3%.
- Data: 2,400 → **2,800 samples**, with 4 scenarios exactly where v3 slipped: `which_car` (2 cars, no car named → ask back),
  `only_car` (1 car → take the plate via `get_my_vehicles`), `change_lot` (lot switched → look up the new lot, then redraft),
  `cancel_by_description` (cancel by lot name → look up reservations → the right `reservation_id`). Checked that samples don't overlap eval cases.
- Train ~1.6 passes over the data in 2 sessions, export GGUF at steps 260 and 520 → **the evaluation picks the better one** (stopping at the right time
  by real scores, since validation loss on Kaggle runs out of VRAM).

**Round 4 – result:** `smartparking-qwen-v4-step260` **43/62**, below v3 + `ToolGrounding` (**47/62**) → keep v3
(`eval/results/eval_results_v4_step260.json`, `eval_results_v3_guard.json`).

## 4. Random eval & round 5 (09/10/2026)

The fixed 63-case set invites "fixing for the test". Added a **random test generator** over the current mock data (461 lots, 10 provinces):
13 intent groups, varying area/lot/duration/plate/phrasing/text–voice channel by seed, with multi-turn conversations.

```powershell
python eval/gen_random_cases.py --n 100 --seed <seed> --out eval/results/random_cases.json   # needs the service running
python -u eval/run_eval.py --cases eval/results/random_cases.json --timeout 330 --out eval/results/random_eval_<name>.json
```

**v3, seed 20261009: 90/100** (p50 68 s, p95 180 s, CPU) – `eval/results/random_eval_v3.json`. The 10 misses fall into 3 groups:

| Group | Cases | Root cause |
|---|---|---|
| Guessing `lot_id` from digits in a lot name ("Landmark 81" → 81, "24/24" → 2424), then stopping when `ToolGrounding` blocks it – and **reading the internal hint verbatim** to the user | 8 | The training data teaches "tool error → read the message back and stop" (`render_error`); the blocking rule came after v3 was trained, so the model doesn't know to look it up again |
| Lot name search requires the whole phrase ("bãi ô tô 24/24" ≠ "Bãi giữ xe ô tô 24/24") | 1 | `get_parking_lots` substring matching |
| Wrong test (the lot was full but the test expected a draft) | 1 | test generator |

**Fixed in code (applies to every model):**
- `ToolCallRepair` – repairs calls before they run: an unseen `lot_id` → the lot the user **names in the message** (`LotNameMatcher`,
  matching by distinctive words, bare numbers don't count); several lots share the name → `AMBIGUOUS_LOT` lists candidates, **asks back, never picks**;
  names an area but searches around GPS → switch to `get_parking_lots(area_keyword)`. The repair note is in `debug.toolCalls[].repair`.
- Tool errors split `message` (user-readable – model v3 reads it verbatim) and `next_step` (a hint for the model).
- `ReplyGuard` – a reply containing internal identifiers (snake_case, tool names) → replaced with a follow-up question, kept out of history.
- `get_parking_lots(area_keyword)` matches by words when the whole phrase doesn't match; standalone numbers ("Quận 1" ≠ "Quận 10").
- Test generator: reservations only pick lots with free spots; added the `ambiguous-name` group (must ask back).

**Round 5 plan – the parts needing data/retraining** (each with how it's measured):

| # | Task | Why code isn't enough | Measured by |
|---|---|---|---|
| D1 | `render_error`: errors **with `next_step`** (`LOT_NOT_LOOKED_UP`, `PLATE_NOT_VERIFIED`) → training samples *call the tool per next_step and carry on*, not read the error back. The generator must build error payloads identical to the server's (including `next_step`). | `ToolCallRepair` only helps when the user names the lot; indirect references ("the lot from before", "the place near school") still need the model to look it up | the random eval's `reserve`, `fee` groups |
| D2 | More samples of lots **with digits in the name** (Landmark 81, Tân Hòa 2, Hoàng Quân 2, 24/24, 20k/Chiếc) whose first turn is `get_parking_lots(area_keyword=name)` | v3 still turns digits in names into `lot_id` | count of "lot_id … →" `repair` notes in the log (target ≈ 0) |
| D3 | `AMBIGUOUS_LOT` scenario: ask back → the user chooses ("the one on Trần Hưng Đạo") → use the right `lot_id` from `candidates` | exists only in code, the model has never seen it | the `ambiguous-name` group + 1 new multi-turn case |
| D4 | Once B1 exists (Backend filtering/sorting – `docs/integration/ai-backend-api.md`): `sort_by`/`open_now` parameters for both lot-search tools | the model won't use parameters it has never seen | the `cheapest-*` groups |
| D5 | Once B3/B4 exist: the `get_my_account` tool (monthly passes, debt) | a new tool | add matching test groups |

Order: D1 + D2 + D3 in one data-generation run (~3,000 samples, 2 Kaggle sessions like round 4); D4/D5 wait for the Backend.
Acceptance for a new model: ≥ v3 on **both** the 63-case set and a random eval with a **new seed** (never a seed used to fix code),
**with** `ToolCallRepair` on – compare model to model, not new model + new code against old model + old code.

## 5. Round 6 – more features (11/10/2026)

Goal: the assistant also handles **monthly passes / debt / receipts** (new tool `get_my_account`) and **lot filtering & sorting**
(`sort_by`, `open_now`, EV charging / covered / price filters, also for area search). New tools and parameters sit behind
`Assistant:ExtendedTools` (off by default) – off keeps the prompt exactly as v3 was trained on, locked by a test.

| Step | Command / where |
|---|---|
| Generate data | service in Development + `Assistant__ExtendedTools=true`, `Assistant__WarmUpOnStartup=false` (no Ollama needed): `python finetune/generate_dataset.py --base http://localhost:5007 --samples 3200 --seed 61` |
| Data | 3,200 samples (2,944 train / 256 valid), 13 tools; longest sample 6,426 tokens → notebook `MAX_LEN = 6656`. Kaggle: private dataset `smartparking-finetune-v6` |
| New scenarios | `account` (monthly pass/debt/receipts), `locked_reserve` (ACCOUNT_LOCKED_UNPAID → view debt), `sorted_nearby`, `filtered_area`, `lot_extras` (floors with space, the lot's monthly passes), `ask_button` ("Bãi #N (name)…" → `lot_id`), `ambiguous_name` (shared name → ask back → choose by address, D3); lots with digits in their names appear more often (D2); `cheapest` lets the server sort |
| Train | `finetune/train_qlora.ipynb`, trained **fresh from the base model** (not continuing v5): 400 steps ≈ 1.1 passes, 2 sessions (260 + 140). v4 (260) and v5 (520 steps) were no better than v3, so no longer training |
| Acceptance | `ExtendedTools` on; ≥ v3 + server fixes on the 63-case set **and** a random eval with a new seed (adding account, sorting/filter groups). Otherwise → keep v3, `ExtendedTools` off |

**Results (12/10/2026, evaluated on a Kaggle T4):** v6 step 260 + the `get_my_vehicles` → `find_my_car` repair: seed 20261010 **98/100** (v3: 97), new seed 20261012 with the extended groups **98/100**. Adding the `start_navigation` → `get_directions` repair (asking only how far): 1000 cases, seed 20261013, **992/1000**, every new group 100%; 5 of the 8 misses were Ollama cutting off repeated tokens → a single retry was added afterwards (not re-evaluated yet). → **v6 is the default model**, `ExtendedTools` on; session 2 was not run. Kaggle has no SerpApi key, so Demo uses estimated directions (`MockData:EstimateDirections`).

D1 is not done (samples "error with `next_step` → look it up again"): that payload is produced by `ToolGrounding` on the server, not through
`/dev/llm/execute-tool`; `ToolCallRepair` already fixes most of these cases on the server.
