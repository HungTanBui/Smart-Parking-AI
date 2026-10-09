# Kiến trúc – Nhóm AI · Smart Parking System

**Microservice** ở cấp hệ thống, **Clean Architecture** bên trong từng service.

## 1. Các service và hợp đồng giao tiếp

```mermaid
flowchart LR
    FE[Frontend React] -- REST + JWT --> AS[assistant-service<br/>.NET 10]
    AS -- gRPC + JWT người dùng --> BE[Backend Service<br/>nhóm Backend]
    AS -- OpenAI-compatible API --> OL[Ollama / vLLM<br/>LLM tự host]
    AS -. dự phòng .-> GM[Gemini API]
    AS -- SerpApi --> MAP[Google Maps]
    CAM[Camera] --> VS[vision-service<br/>Python]
    VS -- event PlateRecognized... --> BE
```

| Hợp đồng | File | Trạng thái |
|---|---|---|
| REST của assistant (cho Frontend) | `contracts/assistant-api.json` (OpenAPI, xuất từ Swagger) | ✅ khớp code |
| gRPC Assistant → Backend | `contracts/protos/parking-backend.proto` | 📝 bản nháp đề xuất, chờ Backend chốt |
| REST của vision-service | `contracts/vision-api.json` (OpenAPI, xuất từ FastAPI) | ✅ khớp code |
| Event (PlateRecognized...) | `contracts/events.md` | ⏳ khi nối với Backend |

Mỗi service: thư mục riêng trong `services/`, build/chạy độc lập (`Dockerfile`), không đọc database của service khác –
dữ liệu bãi đỗ / xe / đặt chỗ thuộc **Backend**, assistant chỉ đọc qua cổng `IParkingBackendClient`.

## 2. assistant-service – Clean Architecture

```
services/assistant-service/
├── SmartParking.Assistant.slnx
├── Dockerfile
├── src/
│   ├── SmartParking.Assistant.Domain/          # Không phụ thuộc gì (kể cả NuGet)
│   │   ├── ValueObjects/                       # GeoPoint, GeoMath, PlateNumber, Money
│   │   └── Enums/                              # VehicleCategories, ReservationStatus
│   ├── SmartParking.Assistant.Application/     # → Domain (+ abstraction của Microsoft.Extensions)
│   │   ├── Abstractions/                       # CỔNG ra ngoài – Infrastructure cài đặt
│   │   │   ├── ILlmClient, ICurrentUser, IConversationStore
│   │   │   ├── Backend/                        # IParkingBackendClient + model dữ liệu Backend trả về
│   │   │   ├── Directions/                     # IDirectionsService + RouteInfo...
│   │   │   └── Speech/                         # ITextToSpeech, ISpeechStream, ISpeechStore
│   │   ├── Assistant/                          # AssistantOrchestrator, PendingActionExecutor, FallbackResponder, Conversation
│   │   ├── DTOs/                               # ChatTurnInput, AssistantTurnResult, ToolCallTrace...
│   │   ├── Llm/                                # LlmRouter (chuỗi provider), LlmMessage/Request/Response
│   │   ├── Prompts/                            # SystemPromptBuilder (luật SRS §6.7)
│   │   ├── Tools/                              # function calling: ParkingLots, Account, Reservations, Directions, Support
│   │   ├── Speech/                             # SpeechText, SpeechAudioFormat
│   │   ├── Common/                             # VietnamTime, TextSearch, TravelFormat, GoogleMaps (deep link)
│   │   ├── Configuration/                      # Assistant, Llm, GoogleMaps, Tts options
│   │   └── DependencyInjection.cs              # AddApplication()
│   ├── SmartParking.Assistant.Infrastructure/  # → Application
│   │   ├── Llm/                                # GeminiLlmClient, OpenAiCompatibleLlmClient (Ollama/vLLM)
│   │   ├── Speech/                             # GeminiTtsClient, MemorySpeechStore
│   │   ├── Directions/                         # SerpApiDirectionsClient
│   │   ├── Backend/Mock/                       # MockParkingBackendClient, Generator, Seed, FeeCalculator, Data/*.json
│   │   ├── Backend/Grpc/                       # (chờ .proto) GrpcParkingBackendClient
│   │   ├── Persistence/                        # MemoryConversationStore (→ Redis khi chạy nhiều instance)
│   │   ├── Configuration/                      # Gemini, LocalLlm, SerpApi, MockData options
│   │   └── DependencyInjection.cs              # AddInfrastructure()
│   └── SmartParking.Assistant.Api/             # → Application, Infrastructure (chỉ Program.cs dùng tới)
│       ├── Endpoints/                          # AssistantEndpoints, DevLlmEndpoints (chỉ Development)
│       ├── Contracts/                          # ApiResponse<T>, ErrorCodes, ChatRequest...
│       ├── Auth/                               # HttpCurrentUser (JWT RS256 do Backend cấp)
│       ├── Middlewares/                        # ApiExceptionHandler
│       ├── Configuration/                      # Auth, Jwt, RateLimit options
│       ├── wwwroot/dev/voice-test.html         # trang test STT/TTS (chỉ Development)
│       └── Program.cs                          # composition root
├── tests/
│   ├── SmartParking.Assistant.UnitTests/       # ArchitectureTests, LlmRouter, value object
│   └── SmartParking.Assistant.IntegrationTests/# toàn pipeline HTTP với Backend mock
└── llm/                                        # Python – KHÔNG thuộc solution .NET
    ├── eval/                                   # eval_cases.json (held-out), run_eval.py, results/
    ├── finetune/                               # generate_dataset.py, train_qlora.ipynb, import_to_ollama.ps1
    └── Modelfile
```

### Dependency Rule – được kiểm tra tự động

| Quy tắc | Cách chặn |
|---|---|
| Domain không phụ thuộc layer nào, không NuGet | ProjectReference + `ArchitectureTests` |
| Application không biết Infrastructure, ASP.NET Core, `HttpClient`, `MemoryCache` | ProjectReference + `ArchitectureTests` |
| Infrastructure không biết Api / ASP.NET Core | ProjectReference + `ArchitectureTests` |
| Endpoint chỉ dùng cổng của Application (ngoại lệ có chủ đích: `DevLlmEndpoints` xuất dữ liệu fine-tune theo định dạng OpenAI) | `ArchitectureTests` |

Lỡ thêm một class Application dùng `HttpClient` → `dotnet test` báo
`Vi phạm Dependency Rule: SmartParking.Assistant.Application.<Tên class>`.

### Thêm tính năng mới – code đặt ở đâu?

| Câu hỏi | Layer |
|---|---|
| Luật vẫn đúng dù không có app (biển số, tiền, khoảng cách)? | Domain |
| Điều phối một use case / một tool của trợ lý? | Application |
| Gọi thứ bên ngoài process (HTTP, gRPC, cache, file)? | Infrastructure (+ interface ở `Application/Abstractions`) |
| Tồn tại chỉ vì client nói HTTP (route, status code, DTO request)? | Api |

## 3. Điều chỉnh so với bản thiết kế ban đầu (`Clean Architecture AI.txt`)

- **Model dữ liệu Backend** (`ParkingLotInfo`, `ReservationInfo`...) đặt ở `Application/Abstractions/Backend`, không ở
  `Domain/Entities`: dữ liệu này do Backend sở hữu, với assistant nó chỉ là dữ liệu đọc qua cổng. Domain chỉ giữ thứ
  assistant thật sự sở hữu (value object, enum dùng chung).
- **`Conversation` ở Application**, không ở Domain: nó chứa `LlmMessage` (định dạng hội thoại với LLM) – khái niệm
  của tầng use case, không phải luật nghiệp vụ.
- **Options chia theo layer** thay vì dồn vào `Infrastructure/Configuration`: options use case dùng (`Assistant`, `Llm`,
  `Tts`, `GoogleMaps`) ở Application; options của adapter (`Gemini`, `LocalLlm`, `SerpApi`, `MockData`) ở Infrastructure;
  `Auth`, `Jwt`, `RateLimiting` ở Api.
- **`GoogleMaps` (deep link) ở `Application/Common`**: chỉ ghép chuỗi URL công khai của Google Maps, không gọi mạng;
  tool dẫn đường cần nó để trả link cho frontend.

## 4. vision-service – Clean Architecture (Python)

```
services/vision-service/app/
├── domain/          # luật biển số VN (mẫu, mã tỉnh, seri, mức tin cậy), ô đỗ (có xe / đỗ sai chỗ, hình học),
│                    # bỏ phiếu nhiều khung hình – chỉ thư viện chuẩn
├── application/     # RecognizePlate, RecognizeBurst, AnalyzeSpots + cổng VehicleDetector, PlateDetector, TextReader,
│                    # ImageProcessor (Protocol)
├── infrastructure/  # detection/ (YOLOv8 qua ONNX Runtime | Ultralytics), ocr/ (model đọc chữ biển VN qua ONNX |
│                    # EasyOCR), imaging/ (OpenCV)
├── api/             # FastAPI: route, schema, X-Api-Key, giới hạn kích thước, lỗi không lộ chi tiết
├── core/            # Settings từ biến môi trường
└── main.py          # composition root – nơi duy nhất nạp model, chọn runtime ONNX / PyTorch
```

```mermaid
flowchart LR
    G[Camera cổng<br/>3–5 khung] -->|recognize-burst| R[RecognizeBurst] --> P[RecognizePlate ×N]
    P --> V[YOLO xe] & D[YOLO biển] --> O[đọc chữ CRNN] --> L[luật biển VN<br/>+ ngưỡng 90 %] --> B[bỏ phiếu]
    B -->|plate / plateCandidate| BE[Backend: kiểm tra đặt chỗ<br/>rồi mới mở barrier]
    S[Camera khu đỗ] -->|spots/analyze| A[AnalyzeSpots] --> V2[YOLO xe 1280 px] --> J[luật ô đỗ] -->|Ok / WrongVehicle ...| BE
```

AI chỉ đề xuất: không tự mở barrier, không thu tiền – Backend quyết định (SRS). Model dùng chung giữa các use case qua
một khoá (YOLO / ONNX session không an toàn khi gọi song song).

`tests/test_architecture.py` quét import (AST): domain chỉ dùng thư viện chuẩn; application không import cv2, numpy,
torch, ultralytics, easyocr, onnxruntime, FastAPI/pydantic hay infrastructure; infrastructure không biết FastAPI.
Chi tiết, kết quả đánh giá và hướng tăng độ chính xác: `services/vision-service/README.md`.
