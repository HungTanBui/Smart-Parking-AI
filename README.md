# Smart Parking System – Nhóm AI

GROUP 1 · HCM26_CPL_NET_07. Microservice; mỗi service tự tổ chức theo Clean Architecture – chi tiết ở
[docs/architecture.md](docs/architecture.md).

| Service | Công nghệ | Chức năng | Trạng thái |
|---|---|---|---|
| [assistant-service](services/assistant-service) | .NET 10 | Trợ lý AI chat + giọng nói: tìm/gợi ý bãi, phí, chính sách, xe của tôi, soạn bản nháp đặt/huỷ chỗ, chỉ đường | Chạy được với Backend mock |
| [vision-service](services/vision-service) | Python · FastAPI · YOLOv8 · EasyOCR | Nhận diện biển số VN + loại xe từ ảnh camera | Chạy được; cần train lại để tăng độ chính xác |

```
SmartParkingSystem/
├── SmartParkingSystem.slnx       # mọi project .NET
├── docker-compose.yml            # assistant + Ollama (LLM tự host) + vision
├── contracts/                    # OpenAPI của assistant & vision, .proto gRPC đề xuất cho Backend
├── services/
│   ├── assistant-service/        # src/ (Domain, Application, Infrastructure, Api), tests/, llm/ (Python)
│   └── vision-service/           # app/ (domain, application, infrastructure, api), tests/, eval/
└── docs/                         # architecture.md, samples/ (âm thanh TTS mẫu)
```

## Chạy assistant-service (máy dev)

Yêu cầu: .NET SDK 10 (cùng phiên bản với Backend). Secret lưu bằng user-secrets, **không** ghi vào `appsettings.json`:

```powershell
cd services/assistant-service/src/SmartParking.Assistant.Api
dotnet user-secrets set "Gemini:ApiKey" "<key>"        # LLM dự phòng + giọng đọc
dotnet user-secrets set "SerpApi:ApiKey" "<key>"       # chỉ đường thời gian thực (tuỳ chọn)
dotnet run --launch-profile http
```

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
