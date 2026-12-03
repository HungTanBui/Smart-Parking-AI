// Kiểm thử Worker cổng LLM với fetch giả (không gọi ngrok/Kaggle thật):  npm test
import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import worker from "../src/index.js";

const KEY = "test-llm-key";
let calls;      // mọi request Worker gửi ra ngoài
let routes;     // (url, init) → Response | throw

beforeEach(() => {
  calls = [];
  routes = () => {
    throw new Error("không có route");
  };
  globalThis.fetch = async (url, init = {}) => {
    calls.push({ url: String(url), init });
    return routes(String(url), init);
  };
});

function makeEnv(overrides = {}) {
  const store = new Map();
  return {
    LLM_API_KEY: KEY,
    UPSTREAM: "https://tunnel.test",
    MODEL_NAME: "smartparking-qwen",
    KAGGLE_API_TOKEN: " kaggle-token ",
    KAGGLE_KERNEL: "team/smartparking-llm",
    NGROK_AUTHTOKEN: "ngrok-test",
    WAKE_STATE: { get: async (k) => store.get(k) ?? null, put: async (k, v) => void store.set(k, v) },
    ...overrides,
  };
}

const json = (body, status = 200, headers = {}) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json", ...headers } });

const req = (path, { method = "GET", auth = `Bearer ${KEY}`, body } = {}) =>
  new Request(`https://gateway.test${path}`, {
    method,
    headers: auth ? { Authorization: auth, "Content-Type": "application/json" } : {},
    body,
  });

const notebook = JSON.stringify({
  cells: [
    { cell_type: "markdown", source: "BOOTSTRAP = \"không đổi trong markdown\"" },
    { cell_type: "code", source: ["MODEL = 'qwen'\n", "BOOTSTRAP = \"cũ\"\n"] },
    { cell_type: "code", source: "print('xin chào')" },
  ],
});

/** Kaggle giả: trạng thái phiên, notebook hiện tại và kết quả SaveKernel. */
function kaggleRoutes({ status = "COMPLETE", save = { versionNumber: 7 }, failWith = null } = {}) {
  return (url, init) => {
    if (url.startsWith("https://tunnel.test")) return json({ error: "offline" }, 502, { "ngrok-error-code": "ERR_NGROK_3200" });
    if (failWith) return new Response("lỗi", { status: failWith });
    if (url.endsWith("GetKernelSessionStatus")) return json(status === null ? {} : { status });
    if (url.endsWith("GetKernel")) {
      return json({ metadata: { id: 1, ref: "team/smartparking-llm", title: "LLM" }, blob: { source: notebook } });
    }
    if (url.endsWith("SaveKernel")) return json(save);
    throw new Error(`route lạ ${url} ${init.method}`);
  };
}

const bootstrap = (ts) => `${ts}.${createHmac("sha256", KEY).update(`bootstrap:${ts}`).digest("hex")}`;

// ───────────────────────── trạng thái ─────────────────────────

test("status reports the tunnel and the Kaggle session", async () => {
  routes = (url) => (url.endsWith("/v1/models") ? json({ data: [] }) : json({ status: "RUNNING" }));
  const env = makeEnv({ KAGGLE_API_TOKEN: "team:legacy-key" });

  const body = await (await worker.fetch(req("/status", { auth: null }), env)).json();

  assert.deepEqual(body, { service: "smartparking-llm-gateway", upstream: true, kaggle: "RUNNING" });
  const kaggleCall = calls.find((c) => c.url.includes("kaggle"));
  assert.equal(kaggleCall.init.headers.Authorization, `Basic ${btoa("team:legacy-key")}`);   // khoá cũ "user:key" → Basic
});

test("status survives an unreachable tunnel and a Kaggle error", async () => {
  routes = (url) => {
    if (url.startsWith("https://tunnel.test")) throw new TypeError("fetch failed");
    return new Response("nope", { status: 500 });
  };

  const body = await (await worker.fetch(req("/", { auth: null }), makeEnv())).json();

  assert.equal(body.upstream, false);
  assert.match(body.kaggle, /^ERROR: Kaggle GetKernelSessionStatus → HTTP 500/);
  assert.equal(calls.find((c) => c.url.includes("kaggle")).init.headers.Authorization, "Bearer kaggle-token");
});

test("status reads a reply without a state as QUEUED (proto3 leaves out the enum default)", async () => {
  routes = (url) => (url.startsWith("https://tunnel.test") ? json({}, 503) : json({}));
  const body = await (await worker.fetch(req("/status"), makeEnv())).json();
  assert.deepEqual([body.upstream, body.kaggle], [false, "QUEUED"]);
});

// ───────────────────────── mã khởi động ─────────────────────────

test("bootstrap hands the keys only for a fresh signed token", async () => {
  const env = makeEnv();
  const now = Math.floor(Date.now() / 1000);

  const ok = await worker.fetch(req(`/bootstrap?token=${bootstrap(now)}`, { auth: null }), env);
  assert.equal(ok.status, 200);
  assert.deepEqual(await ok.json(), { ngrok_authtoken: "ngrok-test", llm_api_key: KEY });

  for (const token of [bootstrap(now - 4000), bootstrap(now + 100), `${now}`, `abc.${"0".repeat(64)}`, `${now}.${"0".repeat(64)}`, ""]) {
    const refused = await worker.fetch(req(`/bootstrap?token=${encodeURIComponent(token)}`, { auth: null }), env);
    assert.equal(refused.status, 403, token);
  }
  assert.equal((await worker.fetch(req("/bootstrap", { auth: null }), env)).status, 403);
});

// ───────────────────────── khoá API ─────────────────────────

test("chat needs the API key but the model list does not", async () => {
  routes = () => json({ data: [{ id: "smartparking-qwen" }] });
  const env = makeEnv();

  assert.equal((await worker.fetch(req("/v1/chat/completions", { method: "POST", auth: null, body: "{}" }), env)).status, 401);
  assert.equal((await worker.fetch(req("/v1/chat/completions", { method: "POST", auth: "Bearer sai", body: "{}" }), env)).status, 401);

  const models = await worker.fetch(req("/v1/models", { auth: null }), env);
  assert.equal(models.status, 200);
  assert.equal(calls[0].init.headers.Authorization, `Bearer ${KEY}`);   // Worker tự gắn khoá khi gọi upstream
  assert.equal(calls[0].init.body, undefined);
});

// ───────────────────────── chuyển tiếp tới model ─────────────────────────

test("chat is proxied to the tunnel with the body, query and status kept", async () => {
  routes = () => new Response('{"choices":[]}', { status: 200, headers: { "Content-Type": "application/json" } });

  const response = await worker.fetch(req("/v1/chat/completions?x=1", { method: "POST", body: '{"model":"m"}' }), makeEnv());

  assert.equal(response.status, 200);
  assert.equal(await response.text(), '{"choices":[]}');
  assert.equal(calls[0].url, "https://tunnel.test/v1/chat/completions?x=1");
  assert.equal(new TextDecoder().decode(calls[0].init.body), '{"model":"m"}');
  assert.equal(calls[0].init.headers["ngrok-skip-browser-warning"], "1");
});

test("an upstream error that is not an outage passes through, with a default content type", async () => {
  routes = () => new Response(new TextEncoder().encode("bad request"), { status: 400 });   // bytes → no content type
  const response = await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), makeEnv());
  assert.equal(response.status, 400);
  assert.equal(response.headers.get("Content-Type"), "application/json");
});

test("offline model: a chat wakes the notebook and answers in OpenAI format", async () => {
  routes = kaggleRoutes();
  const env = makeEnv();

  const body = await (await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), env)).json();

  assert.match(body.id, /^chatcmpl-wake-\d+$/);
  assert.equal(body.model, "smartparking-qwen");
  assert.match(body.choices[0].message.content, /đang được khởi động \(khoảng 5–10 phút\)/);

  const saved = JSON.parse(calls.find((c) => c.url.endsWith("SaveKernel")).init.body);
  assert.equal(saved.enableGpu, true);
  assert.equal(saved.machineShape, "NvidiaTeslaT4");
  const cells = JSON.parse(saved.text).cells;
  assert.match(cells[1].source, /^BOOTSTRAP = "\d+\.[0-9a-f]{64}"$/m);    // mã mới thay mã cũ
  assert.equal(cells[0].source, 'BOOTSTRAP = "không đổi trong markdown"');
  assert.ok(Number(await env.WAKE_STATE.get("lastWake")) > 0);

  // tin nhắn tiếp theo trong 3 phút không bật thêm phiên
  calls = [];
  const again = await (await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), env)).json();
  assert.match(again.choices[0].message.content, /đang khởi động, bạn vui lòng thử lại/);
  assert.equal(calls.filter((c) => c.url.endsWith("SaveKernel")).length, 0);
});

test("offline model: health checks never wake the notebook", async () => {
  routes = kaggleRoutes();
  const response = await worker.fetch(req("/v1/models"), makeEnv());
  assert.equal(response.status, 503);
  assert.equal(calls.some((c) => c.url.includes("kaggle")), false);
});

test("offline model: an unreachable tunnel is treated as offline too", async () => {
  routes = (url) => {
    if (url.startsWith("https://tunnel.test")) throw new TypeError("fetch failed");
    return kaggleRoutes({ status: "RUNNING" })(url, {});
  };
  const body = await (await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), makeEnv())).json();
  assert.match(body.choices[0].message.content, /đang khởi động/);
});

// ───────────────────────── /wake ─────────────────────────

test("wake reports ready when the model is already up", async () => {
  routes = () => json({ data: [] });
  assert.deepEqual(await (await worker.fetch(req("/wake", { method: "POST" }), makeEnv())).json(), { state: "ready" });
});

test("wake waits for a queued session instead of starting another", async () => {
  routes = kaggleRoutes({ status: "KernelWorkerStatus.QUEUED" });
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), makeEnv())).json();
  assert.deepEqual(body, { state: "starting", status: "KernelWorkerStatus.QUEUED" });
});

test("wake waits for a session Kaggle reports without a state (queued) instead of requeueing it", async () => {
  routes = kaggleRoutes({ status: null });
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), makeEnv())).json();
  assert.deepEqual(body, { state: "starting", status: "QUEUED" });
});

test("wake starts a stopped notebook and returns its version", async () => {
  routes = kaggleRoutes({ status: "KernelWorkerStatus.COMPLETE" });
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), makeEnv())).json();
  assert.deepEqual(body, { state: "started", version: 7 });
});

test("wake reports Kaggle refusals and failures", async () => {
  routes = kaggleRoutes({ save: { error: "quota exceeded" } });
  assert.deepEqual(await (await worker.fetch(req("/wake", { method: "POST" }), makeEnv())).json(), { state: "error", detail: "quota exceeded" });

  routes = kaggleRoutes({ failWith: 401 });
  const failed = await (await worker.fetch(req("/wake", { method: "POST" }), makeEnv())).json();
  assert.equal(failed.state, "error");
  assert.match(failed.detail, /HTTP 401/);

  // lỗi khi bật → tin nhắn chat báo không khả dụng
  const chat = await (await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), makeEnv())).json();
  assert.match(chat.choices[0].message.content, /tạm thời không khả dụng/);
});

test("other methods on /wake are proxied like any path", async () => {
  routes = () => json({ ok: true });
  const response = await worker.fetch(req("/wake"), makeEnv());
  assert.equal(response.status, 200);
  assert.equal(calls[0].url, "https://tunnel.test/wake");
});
