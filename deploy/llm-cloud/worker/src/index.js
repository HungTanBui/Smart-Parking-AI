// Cổng vào model trợ lý Smart Parking: URL cố định cho cả nhóm.
//   assistant → Worker (kiểm tra LLM_API_KEY) → ngrok → notebook Kaggle GPU (Ollama)
//   or, with WAKE_PROVIDER = "runpod": → RunPod proxy → hourly rented pod (Ollama)
// Model đang tắt → Worker bật notebook qua Kaggle API và trả ngay một câu "đang khởi động" đúng chuẩn OpenAI,
// nên assistant hiện nó như một tin nhắn bình thường (không phải sửa code assistant). Notebook tự tắt khi rảnh.

const KAGGLE_API = "https://api.kaggle.com/v1/kernels.KernelsApiService/";
const IN_PROGRESS = ["QUEUED", "RUNNING", "NEW_SCRIPT"];
const WAKE_COOLDOWN_MS = 3 * 60 * 1000;
// WAKE_PROVIDER = "runpod": an hourly rented RunPod pod instead of the Kaggle notebook (plan 2026-12-03). The Worker
// starts the pod on a chat and its cron stops it after IDLE_MINUTES without one, so the RunPod key never enters the pod.
const RUNPOD_API = "https://api.runpod.io/v2";
const POD_BUSY = ["PROVISIONING", "STARTING", "RUNNING"];
const ACTIVITY_WRITE_MS = 2 * 60 * 1000;   // Workers KV free tier: 1000 writes a day
const onRunpod = (env) => env.WAKE_PROVIDER === "runpod";
const wake = (env) => (onRunpod(env) ? wakePod(env) : wakeNotebook(env));
// Cheapest first, 16–24 GB; same list as runpod/create_pod.py. Used when the pod's own machine has no GPU left.
const POD_GPUS = ["NVIDIA RTX A4000", "NVIDIA RTX 4000 Ada Generation", "NVIDIA RTX A4500", "NVIDIA RTX A5000",
  "NVIDIA L4", "NVIDIA GeForce RTX 3090", "NVIDIA RTX 2000 Ada Generation", "NVIDIA GeForce RTX 4090"];

// A recreated pod gets a new id; KV keeps it ("<deploy-time id>:<current id>") so no redeploy is needed, and a
// redeploy with another RUNPOD_POD_ID ignores the stale clone.
async function withPod(env) {
  if (!onRunpod(env)) return env;
  const [from, cloned] = ((await env.WAKE_STATE.get("podId")) || "").split(":");
  const id = from === env.RUNPOD_POD_ID && cloned ? cloned : env.RUNPOD_POD_ID;
  return { ...env, DEPLOY_POD_ID: env.RUNPOD_POD_ID, RUNPOD_POD_ID: id, UPSTREAM: `https://${id}-8000.proxy.runpod.net` };
}

export default {
  async fetch(request, rawEnv) {
    const env = await withPod(rawEnv);
    const url = new URL(request.url);

    if (url.pathname === "/" || url.pathname === "/status") {
      const machine = onRunpod(env) ? { pod: await podStatus(env) } : { kaggle: await kaggleStatus(env) };
      return json({ service: "smartparking-llm-gateway", upstream: await upstreamUp(env), ...machine });
    }

    // Notebook vừa được Worker bật đổi mã khởi động lấy khoá (Kaggle không cho lần chạy bật bằng API đọc Secrets).
    if (url.pathname === "/bootstrap") {
      if (!(await validBootstrap(url.searchParams.get("token") || "", env))) return json({ error: "invalid token" }, 403);
      return json({ ngrok_authtoken: env.NGROK_AUTHTOKEN, llm_api_key: env.LLM_API_KEY });
    }

    // Danh sách model chỉ là tên – cho xem không cần khoá (health check của assistant không gửi Authorization).
    const isModels = request.method === "GET" && url.pathname === "/v1/models";
    if (!isModels && !(await sameSecret(request.headers.get("Authorization") || "", `Bearer ${env.LLM_API_KEY}`))) {
      return json({ error: "unauthorized" }, 401);
    }

    // Bật model trước (ví dụ trước buổi demo):  POST /wake  kèm Authorization: Bearer <LLM_API_KEY>
    if (url.pathname === "/wake" && request.method === "POST") {
      return json(await upstreamUp(env) ? { state: "ready" } : await wake(env));
    }

    let upstream = null;
    try {
      upstream = await fetch(env.UPSTREAM + url.pathname + url.search, {
        method: request.method,
        headers: {
          Authorization: `Bearer ${env.LLM_API_KEY}`,
          "Content-Type": request.headers.get("Content-Type") || "application/json",
          "ngrok-skip-browser-warning": "1",
        },
        body: ["GET", "HEAD"].includes(request.method) ? undefined : await request.arrayBuffer(),
      });
    } catch {
      upstream = null;
    }
    if (upstream && !isOffline(upstream, env)) {
      if (onRunpod(env) && url.pathname.endsWith("/chat/completions")) await touchActivity(env);
      return new Response(upstream.body, {
        status: upstream.status,
        headers: { "Content-Type": upstream.headers.get("Content-Type") || "application/json" },
      });
    }

    // Chỉ tin nhắn chat mới bật notebook – health check (GET /models) mà bật thì mở trang status cũng tốn GPU.
    if (!url.pathname.endsWith("/chat/completions")) return json({ error: "model offline" }, 503);
    return json(chatReply(env.MODEL_NAME, wakeMessage(await wake(env), onRunpod(env) ? "khoảng 2 phút" : "khoảng 5–10 phút")));
  },

  // Cron (wrangler.toml [triggers]): stop the rented pod once nobody has chatted for IDLE_MINUTES.
  async scheduled(_event, env) {
    if (onRunpod(env)) await stopIdlePod(await withPod(env));
  },
};

// ngrok trả lỗi riêng (ERR_NGROK_3200 khi tunnel tắt, 8012 khi tunnel còn mà proxy chết) kèm header ngrok-error-code.
// The RunPod proxy answers 404 for a stopped pod and 524 when it times out.
function isOffline(response, env) {
  // RunPod's proxy answers 404 while the pod is stopped; on Kaggle a 404 is a real error (e.g. unknown model).
  const down = onRunpod(env) ? [404, 502, 503, 504, 524] : [502, 503, 504, 524];
  return response.headers.has("ngrok-error-code") || down.includes(response.status);
}

async function upstreamUp(env) {
  try {
    const r = await fetch(`${env.UPSTREAM}/v1/models`, {
      headers: { Authorization: `Bearer ${env.LLM_API_KEY}`, "ngrok-skip-browser-warning": "1" },
    });
    return !isOffline(r, env);
  } catch {
    return false;
  }
}

async function kaggle(method, body, env) {
  const token = env.KAGGLE_API_TOKEN.trim();
  // Token mới của Kaggle (access_token) dùng Bearer; khoá cũ dạng "username:key" dùng Basic.
  const auth = token.includes(":") ? `Basic ${btoa(token)}` : `Bearer ${token}`;
  const r = await fetch(KAGGLE_API + method, {
    method: "POST",
    headers: { Authorization: auth, "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!r.ok) throw new Error(`Kaggle ${method} → HTTP ${r.status}`);
  return r.json();
}

function kernelRef(env) {
  const [userName, kernelSlug] = env.KAGGLE_KERNEL.split("/");
  return { userName, kernelSlug };
}

// Kaggle's API is proto3 JSON: a field equal to its enum default is left out, and the default of KernelWorkerStatus
// is QUEUED (0). A reply without "status" is therefore a queued session, never a stopped one.
const sessionStatus = (reply) => reply.status || "QUEUED";

async function kaggleStatus(env) {
  try {
    return sessionStatus(await kaggle("GetKernelSessionStatus", kernelRef(env), env));
  } catch (e) {
    return `ERROR: ${e.message}`;
  }
}

// Đang chạy / đang xếp hàng → chờ; đã tắt → chạy lại đúng phiên bản notebook hiện tại trên Kaggle.
async function wakeNotebook(env) {
  try {
    const status = sessionStatus(await kaggle("GetKernelSessionStatus", kernelRef(env), env));
    if (IN_PROGRESS.some((s) => status.includes(s))) return { state: "starting", status };
    // Vừa bật xong mà Kaggle chưa kịp báo QUEUED/RUNNING (hoặc không báo trạng thái) → đừng bật thêm phiên nữa:
    // mỗi tin nhắn tạo một phiên mới sẽ chạm giới hạn 2 phiên GPU chạy nền của Kaggle. (lastRunTime của Kaggle
    // không cập nhật theo từng lần chạy nên phải tự lưu.)
    const lastWake = Number((await env.WAKE_STATE.get("lastWake")) || 0);
    if (Date.now() - lastWake < WAKE_COOLDOWN_MS) return { state: "starting", status: status || "recently started" };
    const kernel = await kaggle("GetKernel", kernelRef(env), env);
    const m = kernel.metadata;
    const saved = await kaggle("SaveKernel", {
      id: m.id,
      slug: m.ref,
      newTitle: m.title,
      text: withBootstrap(kernel.blob.source, await makeBootstrap(env)),
      language: m.language || "python",
      kernelType: m.kernelType || "notebook",
      isPrivate: m.isPrivate ?? true,
      enableGpu: true,
      enableInternet: true,
      enableTpu: false,
      machineShape: m.machineShape || "NvidiaTeslaT4",
      datasetDataSources: [],
      kernelDataSources: [],
      competitionDataSources: [],
      modelDataSources: [],
      categoryIds: [],
    }, env);
    if (saved.error) return { state: "error", detail: saved.error };
    await env.WAKE_STATE.put("lastWake", String(Date.now()));
    return { state: "started", version: saved.versionNumber };
  } catch (e) {
    return { state: "error", detail: e.message };
  }
}

async function runpod(path, env, body, method = body ? "POST" : "GET") {
  return fetch(RUNPOD_API + path, {
    method,
    headers: { Authorization: `Bearer ${env.RUNPOD_API_KEY.trim()}`, "Content-Type": "application/json" },
    body: body ? JSON.stringify(body) : undefined,
  });
}

async function podStatus(env) {
  try {
    const r = await runpod(`/pods/${env.RUNPOD_POD_ID}`, env);
    if (!r.ok) return `ERROR: RunPod GET pod → HTTP ${r.status}`;
    return (await r.json()).status || "UNKNOWN";
  } catch (e) {
    return `ERROR: ${e.message}`;
  }
}

// Running or booting → wait; stopped → start the same pod (its network volume keeps the model, so no new download).
async function wakePod(env) {
  const status = await podStatus(env);
  if (POD_BUSY.includes(status)) return { state: "starting", status };
  if (status.startsWith("ERROR:")) return { state: "error", detail: status };
  const lastWake = Number((await env.WAKE_STATE.get("lastWake")) || 0);
  if (Date.now() - lastWake < WAKE_COOLDOWN_MS) return { state: "starting", status };
  // Claim the wake before the slow start/clone calls, so a second chat in the meantime waits instead of cloning too.
  await env.WAKE_STATE.put("lastWake", String(Date.now()));
  try {
    if (status === "TERMINATED") {
      const moved = await recreatePod(env);
      if (moved.error) return { state: "error", detail: moved.error };
      return started(env, status);
    }
    const r = await runpod(`/pods/${env.RUNPOD_POD_ID}/action`, env, { action: "start" });
    // 409 with a code: the account's GPU limit, or no GPU free on the pod's machine – retrying unchanged does not help
    if (!r.ok) {
      const body = await r.json().catch(() => ({}));
      const detail = `RunPod start → HTTP ${r.status} ${body.code || body.detail || ""}`.trim();
      if (!/free GPUs/i.test(body.detail || "")) return { state: "error", detail };
      const moved = await recreatePod(env);
      if (moved.error) return { state: "error", detail: `${detail}; ${moved.error}` };
    }
    return started(env, status);
  } catch (e) {
    return { state: "error", detail: e.message };
  }
}

async function started(env, status) {
  await env.WAKE_STATE.put("lastChat", String(Date.now()));   // the idle clock starts at the wake
  return { state: "started", status };
}

// A stopped pod can only restart on its own machine. When that machine is full, clone the pod (same image, env,
// command and network volume, so the model is not downloaded again) onto any free 16–24 GB GPU in its data center.
async function recreatePod(env) {
  const got = await runpod(`/pods/${env.RUNPOD_POD_ID}`, env);
  if (!got.ok) return { error: `cannot read the pod to clone (HTTP ${got.status})` };
  const old = await got.json();
  const base = {
    name: old.name, image: old.image, cloud: old.cloud, disk: old.disk, ports: old.ports, env: old.env, args: old.args,
    dataCenterIds: old.dataCenterId ? [old.dataCenterId] : undefined,
    mounts: { network: (old.mounts?.network || []).map((v) => ({ volumeId: v.volumeId, path: v.path })) },
  };
  const tried = [];
  for (const gpu of [old.gpu?.id, ...POD_GPUS.filter((g) => g !== old.gpu?.id)].filter(Boolean)) {
    const r = await runpod("/pods", env, { ...base, gpu: { id: gpu, count: 1 } });
    if (r.ok) {
      const { id } = await r.json();
      console.log(`RunPod: cloned pod ${env.RUNPOD_POD_ID} → ${id}`);   // findable in logs if the KV write fails
      await env.WAKE_STATE.put("podId", `${env.DEPLOY_POD_ID || env.RUNPOD_POD_ID}:${id}`);
      await runpod(`/pods/${env.RUNPOD_POD_ID}`, env, undefined, "DELETE");   // the old pod's disk still bills
      return { id };
    }
    tried.push(r.status);
  }
  return { error: `no free GPU to recreate the pod (HTTP ${tried.join(",")})` };
}

async function touchActivity(env) {
  const last = Number((await env.WAKE_STATE.get("lastChat")) || 0);
  if (Date.now() - last >= ACTIVITY_WRITE_MS) await env.WAKE_STATE.put("lastChat", String(Date.now()));
}

async function stopIdlePod(env) {
  const seen = await env.WAKE_STATE.get("lastChat");
  // No chat recorded yet (pod started by hand or before this Worker): start the idle clock now, never stop at once.
  if (!seen) {
    await env.WAKE_STATE.put("lastChat", String(Date.now()));
    return "busy";
  }
  const last = Number(seen);
  if (Date.now() - last < Number(env.IDLE_MINUTES || 30) * 60 * 1000) return "busy";
  if (!POD_BUSY.includes(await podStatus(env))) return "already stopped";
  const r = await runpod(`/pods/${env.RUNPOD_POD_ID}/action`, env, { action: "stop" });
  return r.ok ? "stopped" : `stop failed: HTTP ${r.status}`;
}

function wakeMessage(wake, eta) {
  if (wake.state === "started") {
    return `Trợ lý AI đang được khởi động (${eta}). Bạn gửi lại câu hỏi sau ít phút nhé.`;
  }
  if (wake.state === "starting") return "Trợ lý AI đang khởi động, bạn vui lòng thử lại sau ít phút nhé.";
  return "Trợ lý AI tạm thời không khả dụng. Bạn vui lòng thử lại sau hoặc liên hệ nhân viên hỗ trợ.";
}

function chatReply(model, content) {
  return {
    id: `chatcmpl-wake-${Date.now()}`,
    object: "chat.completion",
    created: Math.floor(Date.now() / 1000),
    model,
    choices: [{ index: 0, message: { role: "assistant", content }, finish_reason: "stop" }],
    usage: { prompt_tokens: 0, completion_tokens: 0, total_tokens: 0 },
  };
}

// Mã khởi động = "<giây>.<HMAC-SHA256(LLM_API_KEY, 'bootstrap:<giây>')>", hết hạn sau BOOTSTRAP_TTL giây. Mã nằm lại
// trong lịch sử phiên bản notebook (private) nhưng hết hạn nên vô dụng; khoá thật chỉ nằm trong Cloudflare.
const BOOTSTRAP_TTL = 3600;

async function hmacHex(key, message) {
  const enc = new TextEncoder();
  const k = await crypto.subtle.importKey("raw", enc.encode(key), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sig = await crypto.subtle.sign("HMAC", k, enc.encode(message));
  return [...new Uint8Array(sig)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

async function makeBootstrap(env) {
  const ts = Math.floor(Date.now() / 1000);
  return `${ts}.${await hmacHex(env.LLM_API_KEY, `bootstrap:${ts}`)}`;
}

async function validBootstrap(token, env) {
  const [ts, sig] = token.split(".");
  const age = Math.floor(Date.now() / 1000) - Number(ts);
  if (!sig || !Number.isFinite(age) || age < 0 || age > BOOTSTRAP_TTL) return false;
  return sameSecret(sig, await hmacHex(env.LLM_API_KEY, `bootstrap:${ts}`));
}

// Thay giá trị BOOTSTRAP = "..." trong ô cấu hình của notebook (source là JSON của file .ipynb).
function withBootstrap(source, token) {
  const nb = JSON.parse(source);
  for (const cell of nb.cells) {
    const text = Array.isArray(cell.source) ? cell.source.join("") : cell.source;
    if (cell.cell_type === "code" && /^BOOTSTRAP = /m.test(text)) {
      cell.source = text.replace(/^BOOTSTRAP = .*$/m, `BOOTSTRAP = "${token}"`);
    }
  }
  return JSON.stringify(nb);
}

// So sánh khoá không lộ thời gian (băm cả hai rồi so từng byte).
async function sameSecret(a, b) {
  const enc = new TextEncoder();
  const [x, y] = await Promise.all([a, b].map((s) => crypto.subtle.digest("SHA-256", enc.encode(s))));
  const ux = new Uint8Array(x), uy = new Uint8Array(y);
  let diff = 0;
  for (let i = 0; i < ux.length; i++) diff |= ux[i] ^ uy[i];
  return diff === 0;
}

function json(value, status = 200) {
  return new Response(JSON.stringify(value), { status, headers: { "Content-Type": "application/json; charset=utf-8" } });
}
