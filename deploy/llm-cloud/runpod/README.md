# Model trợ lý trên RunPod (GPU thuê theo giờ)

Thay cho notebook Kaggle khi hết quota hoặc phải xếp hàng lâu. Worker vẫn là URL cố định cho assistant.

```
assistant → Worker (kiểm LLM_API_KEY, tự bật pod khi có chat, cron 5 phút tự dừng pod sau IDLE_MINUTES rảnh)
          → https://<podId>-8000.proxy.runpod.net → proxy.py (kiểm key) → Ollama trên GPU
```

- Pod gắn **network volume 20 GB** giữ Ollama + model: chỉ lần đầu tải GGUF (~5 GB, kiểm SHA-256); các lần bật sau ~1–2 phút.
- Tiền: GPU chỉ tính khi pod chạy (dừng sau 30 phút không ai chat); volume tính lưu trữ (~$1.4/tháng cho 20 GB).
- Model, Modelfile và mã proxy dùng chung với notebook Kaggle (`../kaggle/make_notebook.py`, `models/Modelfile`).

## Cài lần đầu

1. Tạo tài khoản RunPod, nạp tiền, tạo API key (Settings → API Keys).
2. Tạo volume + pod (PowerShell, key không in ra màn hình):
   ```powershell
   $env:RUNPOD_API_KEY = Read-Host -MaskInput "RunPod key"; $env:LLM_API_KEY = Read-Host -MaskInput "LLM_API_KEY"
   python deploy/llm-cloud/runpod/create_pod.py
   ```
   Script thử GPU 16–24 GB rẻ nhất ở từng data center, in `RUNPOD_POD_ID` và `UPSTREAM`.
3. Đợi lần khởi động đầu (~5–10 phút), kiểm tra: `curl https://<podId>-8000.proxy.runpod.net/v1/models`.
4. Đưa key vào Worker và deploy:
   ```powershell
   cd deploy/llm-cloud/worker
   npx wrangler secret put RUNPOD_API_KEY
   npx wrangler deploy --var WAKE_PROVIDER:runpod --var RUNPOD_POD_ID:<podId> --var UPSTREAM:https://<podId>-8000.proxy.runpod.net
   ```
5. `GET <worker>/status` trả `{"upstream":true,"pod":"RUNNING"}`.

## Khi pod không bật lại được

Pod dừng rồi bật lại phải đúng máy cũ; máy đó hết GPU thì Worker báo `RunPod start → HTTP 4xx`.
Tạo pod mới trên volume cũ (model giữ nguyên), rồi deploy lại Worker với `RUNPOD_POD_ID` / `UPSTREAM` mới:

```powershell
python deploy/llm-cloud/runpod/create_pod.py --volume <volumeId> --dc <dataCenter>
```

Xoá pod cũ trên trang RunPod để khỏi tính tiền ổ đĩa của nó.
