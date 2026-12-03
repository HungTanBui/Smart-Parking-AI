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

// ───────────────────────── RunPod (WAKE_PROVIDER = "runpod") ─────────────────────────

const podEnv = (overrides = {}) =>
  makeEnv({ WAKE_PROVIDER: "runpod", RUNPOD_API_KEY: " rp-key ", RUNPOD_POD_ID: "pod1", UPSTREAM: "https://pod1-8000.proxy.runpod.net", ...overrides });

/** RunPod giả: trạng thái pod, kết quả action; proxy của pod tắt (404) hoặc bật. */
function podRoutes({ status = "EXITED", action = 200, actionBody = {}, proxy = 404 } = {}) {
  return (url, init) => {
    if (url.startsWith("https://pod1-8000.proxy.runpod.net")) return json(proxy === 200 ? { choices: [] } : { error: "no pod" }, proxy);
    if (url === "https://api.runpod.io/v2/pods/pod1") return json({ id: "pod1", status });
    if (url === "https://api.runpod.io/v2/pods/pod1/action") return json(actionBody, action);
    throw new Error(`route lạ ${url} ${init.method}`);
  };
}

const actions = () => calls.filter((c) => c.url.endsWith("/action")).map((c) => JSON.parse(c.init.body).action);

test("runpod: status shows the pod state instead of Kaggle", async () => {
  routes = podRoutes({ status: "RUNNING", proxy: 200 });
  const body = await (await worker.fetch(req("/status"), podEnv())).json();
  assert.deepEqual(body, { service: "smartparking-llm-gateway", upstream: true, pod: "RUNNING" });
  assert.equal(calls.find((c) => c.url.endsWith("/pods/pod1")).init.headers.Authorization, "Bearer rp-key");
});

test("runpod: a chat to a stopped pod starts it once and answers that the model is starting", async () => {
  routes = podRoutes();
  const env = podEnv();
  const first = await (await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), env)).json();
  assert.match(first.id, /^chatcmpl-wake-/);
  assert.match(first.choices[0].message.content, /đang được khởi động \(khoảng 2 phút\)/);
  await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), env);   // within the cooldown
  assert.deepEqual(actions(), ["start"]);
});

test("runpod: a booting pod is waited for, never started again", async () => {
  routes = podRoutes({ status: "STARTING" });
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json();
  assert.deepEqual(body, { state: "starting", status: "STARTING" });
  assert.deepEqual(actions(), []);
});

test("runpod: a refused start (no GPU, account limit) and an unreadable pod are errors", async () => {
  routes = podRoutes({ action: 409, actionBody: { code: "GPU_CONCURRENCY_EXCEEDED" } });
  assert.deepEqual(await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json(),
    { state: "error", detail: "RunPod start → HTTP 409 GPU_CONCURRENCY_EXCEEDED" });

  routes = (url) => (url.includes("proxy.runpod.net") ? json({}, 404) : json({}, 401));
  const unreadable = await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json();
  assert.deepEqual(unreadable, { state: "error", detail: "ERROR: RunPod GET pod → HTTP 401" });

  routes = (url) => {
    if (url.includes("proxy.runpod.net")) return json({}, 404);
    throw new Error("network down");
  };
  assert.deepEqual(await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json(),
    { state: "error", detail: "ERROR: network down" });
});

test("runpod: a start request that throws is an error", async () => {
  routes = (url) => {
    if (url.includes("proxy.runpod.net")) return json({}, 404);
    if (url.endsWith("/action")) throw new Error("reset");
    return json({ status: "EXITED" });
  };
  assert.deepEqual(await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json(), { state: "error", detail: "reset" });
});

test("runpod: the cron stops the pod only after IDLE_MINUTES without a chat", async () => {
  routes = podRoutes({ status: "RUNNING", proxy: 200 });
  const env = podEnv({ IDLE_MINUTES: "30" });
  await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), env);   // a real chat marks activity
  await worker.scheduled({}, env);
  assert.deepEqual(actions(), []);

  await env.WAKE_STATE.put("lastChat", String(Date.now() - 31 * 60 * 1000));
  await worker.scheduled({}, env);
  assert.deepEqual(actions(), ["stop"]);
});

test("runpod: the cron leaves a stopped pod alone and does nothing on Kaggle", async () => {
  routes = podRoutes({ status: "EXITED" });
  const env = podEnv();
  await env.WAKE_STATE.put("lastChat", "1");
  await worker.scheduled({}, env);
  assert.deepEqual(actions(), []);
  await worker.scheduled({}, makeEnv());
  assert.equal(calls.length, 1);   // only the pod lookup of the first call
});

test("runpod: a failed stop is reported, not thrown", async () => {
  routes = podRoutes({ status: "RUNNING", action: 500 });
  const env = podEnv();
  await env.WAKE_STATE.put("lastChat", "1");
  await worker.scheduled({}, env);
  assert.deepEqual(actions(), ["stop"]);
});

test("runpod: a pod the Worker has never seen a chat for is not stopped by the first cron", async () => {
  routes = podRoutes({ status: "RUNNING", proxy: 200 });
  const env = podEnv();
  await worker.scheduled({}, env);
  assert.deepEqual(actions(), []);
  assert.ok(Number(await env.WAKE_STATE.get("lastChat")) > Date.now() - 1000);
});

test("runpod: a full host machine makes the Worker clone the pod onto a free GPU and route to the new one", async () => {
  const created = [];
  routes = (url, init) => {
    if (url.includes("proxy.runpod.net")) return json({}, 404);
    if (url === "https://api.runpod.io/v2/pods/pod1/action") {
      return json({ detail: "There are not enough free GPUs on the host machine to start this pod." }, 400);
    }
    if (url === "https://api.runpod.io/v2/pods/pod1" && init.method === "DELETE") return json({});
    if (url === "https://api.runpod.io/v2/pods/pod1") {
      return json({ id: "pod1", status: "EXITED", name: "llm", image: "img", cloud: "SECURE", disk: 20, ports: ["8000/http"],
        env: { A: "1" }, args: "x", dataCenterId: "EU-RO-1", gpu: { id: "NVIDIA RTX 4000 Ada Generation" },
        mounts: { network: [{ volumeId: "vol1", path: "/runpod-volume", size: 20 }] } });
    }
    if (url === "https://api.runpod.io/v2/pods") {
      const body = JSON.parse(init.body);
      created.push(body.gpu.id);
      return created.length === 1 ? json({ detail: "no instances" }, 400) : json({ id: "pod2" }, 201);
    }
    throw new Error(`route lạ ${url} ${init.method}`);
  };
  const env = podEnv();
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), env)).json();
  assert.equal(body.state, "started");
  assert.deepEqual(created, ["NVIDIA RTX 4000 Ada Generation", "NVIDIA RTX A4000"]);
  assert.equal(await env.WAKE_STATE.get("podId"), "pod1:pod2");
  const clone = JSON.parse(calls.find((c) => c.url.endsWith("/v2/pods")).init.body);
  assert.deepEqual(clone.mounts, { network: [{ volumeId: "vol1", path: "/runpod-volume" }] });
  assert.deepEqual(clone.dataCenterIds, ["EU-RO-1"]);
  assert.ok(calls.some((c) => c.url.endsWith("/pods/pod1") && c.init.method === "DELETE"));

  routes = (url) => (url.startsWith("https://pod2-8000.proxy.runpod.net") ? json({ data: [] }) : json({ status: "RUNNING" }));
  assert.equal((await (await worker.fetch(req("/status"), env)).json()).upstream, true);
});

test("runpod: no free GPU anywhere to clone onto is an error", async () => {
  routes = (url, init) => {
    if (url.includes("proxy.runpod.net")) return json({}, 404);
    if (url.endsWith("/action")) return json({ detail: "not enough free GPUs on the host" }, 400);
    if (url.endsWith("/v2/pods")) return json({}, 400);
    return json({ status: "EXITED" });
  };
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json();
  assert.equal(body.state, "error");
  assert.match(body.detail, /no free GPU to recreate the pod/);
});

/** RunPod giả cho việc clone: pod1 hết GPU (hoặc ở trạng thái `status`), POST /pods luôn thành công với pod2. */
function cloneRoutes(status = "EXITED") {
  return (url, init) => {
    if (url.includes("proxy.runpod.net")) return json({}, 404);
    if (url.endsWith("/pods/pod1/action")) return json({ detail: "There are not enough free GPUs on the host machine" }, 400);
    if (url.endsWith("/v2/pods")) return json({ id: "pod2" }, 201);
    if (init.method === "DELETE") return json({});
    return json({ id: "pod1", status, gpu: { id: "G" }, mounts: { network: [] } });
  };
}
const clones = () => calls.filter((c) => c.url.endsWith("/v2/pods")).length;

test("runpod: two chats at once on a full machine clone the pod only once", async () => {
  routes = cloneRoutes();
  const env = podEnv();
  const chat = () => worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), env);
  await Promise.all([chat(), chat()]);
  assert.equal(clones(), 1);
});

test("runpod: a terminated pod is cloned instead of started", async () => {
  routes = cloneRoutes("TERMINATED");
  const env = podEnv();
  assert.equal((await (await worker.fetch(req("/wake", { method: "POST" }), env)).json()).state, "started");
  assert.deepEqual(actions(), []);
  assert.equal(await env.WAKE_STATE.get("podId"), "pod1:pod2");
});

test("runpod: a clone recorded for an older deploy is ignored after redeploying with a new pod id", async () => {
  routes = podRoutes({ status: "RUNNING", proxy: 200 });
  const env = podEnv();
  await env.WAKE_STATE.put("podId", "old-pod:old-clone");
  await worker.fetch(req("/status"), env);
  assert.ok(calls.some((c) => c.url === "https://api.runpod.io/v2/pods/pod1"));
});

test("runpod: an unreadable pod cannot be cloned", async () => {
  routes = (url) => {
    if (url.includes("proxy.runpod.net")) return json({}, 404);
    if (url.endsWith("/action")) return json({ detail: "not enough free GPUs" }, 400);
    if (calls.filter((c) => c.url.endsWith("/pods/pod1")).length > 1) return json({}, 500);
    return json({ status: "EXITED" });
  };
  const body = await (await worker.fetch(req("/wake", { method: "POST" }), podEnv())).json();
  assert.match(body.detail, /cannot read the pod to clone \(HTTP 500\)/);
});

test("kaggle: a 404 from the model is passed through, not mistaken for a sleeping notebook", async () => {
  routes = (url) => (url.startsWith("https://tunnel.test") ? json({ error: "model not found" }, 404) : json({}));
  const r = await worker.fetch(req("/v1/chat/completions", { method: "POST", body: "{}" }), makeEnv());
  assert.equal(r.status, 404);
});
