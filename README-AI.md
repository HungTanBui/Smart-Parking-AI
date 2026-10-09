# Smart Parking System – Nhóm AI

GROUP 1 · HCM26_CPL_NET_07. Microservice; mỗi service tự tổ chức theo Clean Architecture – chi tiết ở
[docs/architecture.md](docs/architecture.md).

| Service | Công nghệ | Chức năng | Trạng thái |
|---|---|---|---|
| [assistant-service](services/assistant-service) | .NET 10 | Trợ lý AI chat + giọng nói: tìm/gợi ý bãi, phí, chính sách, xe của tôi, soạn bản nháp đặt/huỷ chỗ, chỉ đường | Chạy được với Backend mock |
| [vision-service](services/vision-service) | Python · FastAPI · YOLOv8 + model đọc chữ riêng, chạy ONNX Runtime | Nhận diện biển số VN, loại xe, ô đỗ có xe / đỗ sai chỗ từ ảnh camera | Chạy được; model train trên dataset biển VN |

```
SmartParkingSystem/
├── SmartParkingSystem.slnx       # mọi project .NET
├── docker-compose.yml, .env.example  # assistant + Ollama (LLM tự host) + vision; mẫu biến môi trường
├── contracts/                    # OpenAPI của assistant & vision, .proto gRPC đề xuất cho Backend
├── services/
│   ├── assistant-service/        # src/ (Domain, Application, Infrastructure, Api), tests/, llm/ (Python)
│   └── vision-service/           # app/ (domain, application, infrastructure, api), tests/, eval/
└── docs/                         # architecture.md, samples/ (âm thanh TTS mẫu)
```

## Chạy lần đầu (sau khi clone)

Repo **không chứa API key nào**. Clone về chạy được ngay; thiếu key thì tính năng tương ứng tự tắt, không lỗi:

| Thiếu | Điều xảy ra | Cách bật |
|---|---|---|
| Gemini key **và** Ollama | Trợ lý trả lời ở **chế độ dự phòng** (theo luật, dùng dữ liệu Backend) – chưa hiểu câu phức tạp | Gemini key, hoặc cài Ollama + model tự host |
| Gemini key | Không có giọng đọc phía server → trang voice-test dùng giọng của trình duyệt | Gemini key |
| SerpApi key | Ẩn tool chỉ đường thời gian thực (vẫn trả link Google Maps) | SerpApi key |
| Model tự host (`.gguf` ~4,7 GB, không có trong git) | Bỏ qua provider `Local`, dùng Gemini | Xin file từ người phụ trách AI → `llm/finetune/import_to_ollama.ps1` |

**Mỗi người dùng key của riêng mình** (dùng chung → chung hạn mức, dễ lộ). Gemini: lấy miễn phí ở
https://aistudio.google.com · SerpApi: https://serpapi.com.

### Cách 1 – chạy trực tiếp (máy dev, khuyến nghị)

Yêu cầu: .NET SDK 10 (cùng phiên bản với Backend).

```powershell
cd services/assistant-service/src/SmartParking.Assistant.Api
dotnet user-secrets set "Gemini:ApiKey" "<key của bạn>"     # tuỳ chọn
dotnet user-secrets set "SerpApi:ApiKey" "<key của bạn>"    # tuỳ chọn
dotnet run --launch-profile http                            # http://localhost:5006/dev/voice-test
```

`user-secrets` lưu key **trên máy bạn**, ngoài thư mục project
(`%APPDATA%\Microsoft\UserSecrets\smartparking-assistant-service\secrets.json`) → không bao giờ lên git.
Chưa cài Ollama mà có Gemini key: chạy nhanh hơn nếu đặt Gemini trước –
`$env:Llm__Providers__0="Gemini"; $env:Llm__Providers__1="Local"` rồi `dotnet run`.

vision-service không cần key: xem [services/vision-service/README.md](services/vision-service/README.md)
(chỉ chạy service: `pip install -r requirements.txt` – không cần PyTorch; train / chạy test đầy đủ:
`requirements-dev.txt`, có PyTorch nên tải khá lâu).

### Cách 2 – Docker Compose (assistant + Ollama + vision)

```powershell
copy .env.example .env      # rồi điền key của bạn vào .env (file này đã nằm trong .gitignore)
docker compose up -d --build
```

## Chạy assistant-service – ghi chú

- Swagger: http://localhost:5006/swagger · Trang test giọng nói: http://localhost:5006/dev/voice-test
- LLM theo thứ tự `Llm:Providers` (mặc định `["Local", "Gemini"]`): model tự host qua Ollama trước, lỗi thì Gemini,
  không có LLM nào thì chế độ dự phòng vẫn trả lời bằng dữ liệu Backend. Model tự host & fine-tune:
  [services/assistant-service/llm/README.md](services/assistant-service/llm/README.md).
- Backend hiện là **mock** (105 bãi từ địa điểm thật quanh 5 cơ sở ĐH FPT; `MockData:Seed` để tái hiện).
  Khi Backend công bố gRPC → thêm `GrpcParkingBackendClient`, xem `contracts/protos/parking-backend.proto`.

## API cho Frontend

`contracts/assistant-api.json` (OpenAPI). Mọi response cùng một khuôn:

```json
{ "success": true, "message": "Xử lý thành công.", "errorCode": null, "data": { "conversationId": "…", "reply": "…" }, "timestamp": "…" }
```

| Endpoint | Mô tả |
|---|---|
| `POST /api/assistant/chat` | Tin nhắn text hoặc transcript giọng nói (`channel: "voice"`), kèm GPS nếu có |
| `POST /api/assistant/conversations/{id}/actions/{actionId}/confirm` | Người dùng xác nhận / huỷ bản nháp đặt hoặc huỷ chỗ |
| `DELETE /api/assistant/conversations/{id}` | Kết thúc hội thoại |
| `GET /api/assistant/speech/{speechId}` | Stream giọng đọc câu trả lời (PCM 16-bit, 24 kHz) |

## Chạy vision-service

Xem [services/vision-service/README.md](services/vision-service/README.md) – `python -m app.main`, API ở http://localhost:5001/docs.

## Kiểm thử

```powershell
dotnet test SmartParkingSystem.slnx                       # unit + architecture + integration
cd services/assistant-service/llm; python eval/run_eval.py --providers Gemini   # chất lượng trợ lý (service phải đang chạy)
cd services/vision-service; .venv\Scripts\python -m pytest; .venv\Scripts\python -m eval.run_eval
```
