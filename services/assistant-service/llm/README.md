# LLM tự host cho Smart Parking Assistant

Thư mục `services/assistant-service/llm/` – công cụ Python, **không** thuộc solution .NET:
`eval/` (bộ câu held-out + `run_eval.py`, kết quả trong `eval/results/`), `finetune/` (sinh dữ liệu, notebook QLoRA, nạp vào Ollama), `Modelfile`.
Các lệnh dưới đây chạy từ thư mục `llm/`.

Assistant gọi LLM qua `ILlmClient`; nhà cung cấp chọn bằng cấu hình, không sửa code:

```json
"Llm":      { "Providers": [ "Local", "Gemini" ] },   // thử model tự host trước, lỗi thì Gemini
"LocalLlm": { "BaseUrl": "http://localhost:11434/v1/", "Model": "smartparking-qwen" }
```

- `["Local"]` – dữ liệu hội thoại **không bao giờ** rời server (khuyến nghị khi demo tuân thủ Nghị định 13/2023).
- `"Local"` dùng API chuẩn OpenAI nên chạy được với Ollama, vLLM, LM Studio, llama.cpp server.
- History lưu ở định dạng trung lập → provider lỗi giữa lượt thì provider kế tiếp tiếp quản được.

## 1. Chạy model bằng Ollama

```powershell
winget install Ollama.Ollama          # hoặc tải từ https://ollama.com/download
ollama pull qwen2.5:7b                # laptop chỉ CPU: qwen2.5:3b
ollama create smartparking-qwen -f Modelfile
ollama run smartparking-qwen "xin chào"   # thử nhanh
```

`Modelfile` tăng cửa sổ ngữ cảnh lên 8192 token (mặc định của Ollama không đủ cho ~12 tool + lịch sử).

## 2. Đánh giá trước khi quyết định fine-tune

```powershell
$env:MockData__Seed=42; dotnet run --project ..\src\SmartParking.Assistant.Api --launch-profile http
python eval/run_eval.py --base http://localhost:5006 --providers Local Gemini
```

`eval/eval_cases.json` gồm 33 tình huống (tìm bãi, phí, chính sách, xe của tôi, đặt/huỷ chỗ, chỉ đường, chuyển nhân viên,
ngoài phạm vi, prompt injection). Header `X-Dev-Llm-Provider` (chỉ Development) ép từng request dùng một provider.

Mốc so sánh: xem cuối mục 3 (bộ câu held-out).

## 3. Fine-tune cho model "hiểu" project (thư mục `finetune/`)

Mục tiêu: model tự host học **dùng đúng tool của Smart Parking** – hiểu người dùng cần gì, đọc đúng dữ liệu Backend
trả về (kể cả lỗi), biết chuỗi nhiều bước (tra `lot_id` → tính phí/đặt chỗ) và câu nối tiếp ("bãi đó").

| Bước | Ở đâu | Lệnh / file |
|---|---|---|
| 1. Sinh dữ liệu | máy dev (service chạy Development, `MockData:Seed=42`) | `python finetune/generate_dataset.py --base http://localhost:5006 --samples 2400` |
| 2. Train QLoRA | Kaggle / Colab (GPU T4 miễn phí, ~45–90 phút) | upload `finetune/data/train.jsonl`, `valid.jsonl` + mở `finetune/train_qlora.ipynb` |
| 3. Nạp vào Ollama | máy chạy service | `finetune/import_to_ollama.ps1 -Gguf <file .gguf tải về>` → `LocalLlm:Model = "smartparking-qwen-ft"` |
| 4. So sánh | máy dev | `python eval/run_eval.py --providers Local Gemini` |

**Dữ liệu (`generate_dataset.py`)**
- System prompt, schema tool, định dạng câu hỏi và **kết quả tool đều lấy thật** từ service qua `/dev/llm/*`
  (chỉ có ở Development) → dữ liệu train khớp từng byte với lúc chạy.
- ~20 loại tình huống: tìm bãi (lọc mái che/EV/giá/số chỗ), theo khu vực, chi tiết bãi, tính phí 2 bước, chính sách,
  xe/phiên đỗ/đặt chỗ của tôi, đặt chỗ (bản nháp + 5 loại lỗi Backend), hỏi lại khi thiếu thông tin, huỷ, chỉ đường,
  dẫn đường, câu nối tiếp, chuyển nhân viên, và ~11% câu **không được gọi tool** (ngoài phạm vi, prompt injection, chào hỏi...).
- Biến thể cách nói: không dấu, chữ thường, biển số đọc bằng lời (kênh voice), giờ tương đối ("7h tối mai").
- Câu trả lời cuối dựng bằng mẫu từ đúng số liệu tool. **Không** dùng output Gemini (điều khoản Google cấm).

**Đánh giá trung thực:** `eval/eval_cases.json` là bộ held-out – câu chữ cố ý khác dữ liệu train. Đừng chép câu eval
vào bộ sinh dữ liệu, nếu không điểm sau fine-tune sẽ cao giả.

Kết quả held-out (01/10/2026, seed 42, có kiểm tra chống bịa `replyNotContains`):

| Model | Đạt | p50 | Ghi chú |
|---|---|---|---|
| Qwen2.5-7B chưa train | 7/20 | 24 s (CPU) | tự trả lời không tra Backend, bịa `lot_id`, nhầm chỉ đường/dẫn đường |
| **smartparking-qwen-ft** (QLoRA 100 bước) | **18/20** | 42 s (CPU) | còn bịa khoảng cách khi tra theo khu vực; nhắc nút đăng nhập không tồn tại |
| Gemini 3.5-flash-lite | 19/20 | 2,6 s | 1 câu lỗi do Google quá tải 503 |

Mốc cho vòng 2 – 12 câu khó (`hard-*`, kỹ năng nhiều lượt/so sánh/phục hồi lỗi) với **smartparking-qwen-ft (v1)**: **9/12**.
Trượt: hiểu xe theo hãng (bịa biển số `30A-123.45`), 2 yêu cầu trong 1 câu (quên tính phí), có 2 xe mà không hỏi xe nào
(gọi `prepare_reservation` với biển số đoán rồi hỏi lại chung chung). Đây là 3 kỹ năng dữ liệu vòng 2 dạy thêm.

**Vòng 2 – smartparking-qwen-v2** (QLoRA 260 bước, 2.208 mẫu, 02/10/2026): **26/32** (cơ bản 17/20, khó 9/12), p50 41 s (CPU).
- Đã học được: hiểu xe theo hãng, 2 yêu cầu trong 1 câu, phục hồi lỗi, tra theo khu vực không GPS, nhiễu STT.
- Trượt mới do **lỗi dữ liệu**, không phải model: cả 2.400 mẫu đều có cùng bối cảnh "23:59 thứ Năm 01/10/2026"
  → model học thuộc "sáng mai" = 02/10 thay vì đọc dòng "Bây giờ" (4 câu đặt chỗ báo "giờ đã qua").
  Ngoài ra 2 câu bịa `lot_id` (10004, 12345) thay vì tra `get_parking_lots` trước.
- Sửa: bộ sinh dữ liệu chọn **thời điểm ngẫu nhiên cho từng mẫu** (`random_now`), `/dev/llm/execute-tool` cho Backend mock
  chạy theo đúng thời điểm đó (`VietnamTime.TravelTo`); lỗi `LOT_NOT_FOUND`/`START_IN_PAST` kèm gợi ý tự sửa để model gọi lại ngay.

