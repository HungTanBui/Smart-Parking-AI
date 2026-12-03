// Cổng vào model trợ lý Smart Parking: URL cố định cho cả nhóm.
//   assistant → Worker (kiểm tra LLM_API_KEY) → ngrok → notebook Kaggle GPU (Ollama)
// Model đang tắt → Worker bật notebook qua Kaggle API và trả ngay một câu "đang khởi động" đúng chuẩn OpenAI,
// nên assistant hiện nó như một tin nhắn bình thường (không phải sửa code assistant). Notebook tự tắt khi rảnh.

const KAGGLE_API = "https://api.kaggle.com/v1/kernels.KernelsApiService/";
const IN_PROGRESS = ["QUEUED", "RUNNING", "NEW_SCRIPT"];
const WAKE_COOLDOWN_MS = 3 * 60 * 1000;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === "/" || url.pathname === "/status") {
      return json({ service: "smartparking-llm-gateway", upstream: await upstreamUp(env), kaggle: await kaggleStatus(env) });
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
      return json(await upstreamUp(env) ? { state: "ready" } : await wakeNotebook(env));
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
    if (upstream && !isOffline(upstream)) {
      return new Response(upstream.body, {
        status: upstream.status,
        headers: { "Content-Type": upstream.headers.get("Content-Type") || "application/json" },
      });
    }

    // Chỉ tin nhắn chat mới bật notebook – health check (GET /models) mà bật thì mở trang status cũng tốn GPU.
    if (!url.pathname.endsWith("/chat/completions")) return json({ error: "model offline" }, 503);
    return json(chatReply(env.MODEL_NAME, wakeMessage(await wakeNotebook(env))));
  },
};

// ngrok trả lỗi riêng (ERR_NGROK_3200 khi tunnel tắt, 8012 khi tunnel còn mà proxy chết) kèm header ngrok-error-code.
function isOffline(response) {
  return response.headers.has("ngrok-error-code") || [502, 503, 504].includes(response.status);
}

async function upstreamUp(env) {
  try {
    const r = await fetch(`${env.UPSTREAM}/v1/models`, {
      headers: { Authorization: `Bearer ${env.LLM_API_KEY}`, "ngrok-skip-browser-warning": "1" },
    });
    return !isOffline(r);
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

function wakeMessage(wake) {
  if (wake.state === "started") {
    return "Trợ lý AI đang được khởi động (khoảng 5–10 phút). Bạn gửi lại câu hỏi sau ít phút nhé.";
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
