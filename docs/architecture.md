# Architecture – AI group · Smart Parking System

**Microservices** at system level, **Clean Architecture** inside each service.

## 1. Services and communication contracts

```mermaid
flowchart LR
    FE[Frontend React] -- REST + JWT --> AS[assistant-service<br/>.NET 10]
    AS -- gRPC + user JWT --> BE[Backend Service<br/>Backend team]
    AS -- OpenAI-compatible API --> OL[Ollama / vLLM<br/>self-hosted LLM]
    AS -- speech --> AZ[Azure AI Speech]
    AS -. self-hosted speech .-> PI[Piper TTS]
    AS -- SerpApi --> MAP[Google Maps]
    CAM[Camera] --> VS[vision-service<br/>Python]
    VS -- event PlateRecognized... --> BE
```

| Contract | File | Status |
|---|---|---|
| Assistant REST (for the Frontend) | `contracts/assistant-api.json` (OpenAPI, exported from Swagger) | ✅ matches the code |
| gRPC Assistant → Backend | `contracts/protos/backend/*.proto` – the Backend's real protos (5 services) + the `[AI]` parts the assistant needs; reasons: `docs/integration/ai-backend-api.md` | 📝 proposed, waiting for the Backend; only Identity runs so far |
| vision-service REST | `contracts/vision-api.json` (OpenAPI, exported from FastAPI) | ✅ matches the code |
| Events (PlateRecognized...) | `contracts/events.md` | ⏳ once connected to the Backend |

Each service: its own folder in `services/`, builds/runs on its own (`Dockerfile`), never reads another service's database –
lot / vehicle / reservation data belongs to the **Backend**; the assistant only reads it through the `IParkingBackendClient` port.

## 2. assistant-service – Clean Architecture

```
services/assistant-service/
├── SmartParking.Assistant.slnx
├── Dockerfile
├── src/
│   ├── SmartParking.Assistant.Domain/          # Depends on nothing (not even NuGet)
│   │   ├── ValueObjects/                       # GeoPoint, GeoMath, PlateNumber, Money
│   │   └── Enums/                              # VehicleCategories, ReservationStatus
│   ├── SmartParking.Assistant.Application/     # → Domain (+ Microsoft.Extensions abstractions)
│   │   ├── Abstractions/                       # Outbound PORTS – implemented by Infrastructure
│   │   │   ├── ILlmClient, ICurrentUser, IConversationStore
│   │   │   ├── Backend/                        # IParkingBackendClient + the Backend data models
│   │   │   ├── Directions/                     # IDirectionsService + RouteInfo...
│   │   │   └── Speech/                         # ITextToSpeech, ISpeechStream, ISpeechStore
│   │   ├── Assistant/                          # AssistantOrchestrator, PendingActionExecutor, FallbackResponder, Conversation
│   │   ├── DTOs/                               # ChatTurnInput, AssistantTurnResult, ToolCallTrace...
│   │   ├── Llm/                                # LlmRouter (provider chain), LlmMessage/Request/Response
│   │   ├── Prompts/                            # SystemPromptBuilder (SRS §6.7 rules)
│   │   ├── Tools/                              # function calling: ParkingLots, Account, Reservations, Directions, Support
│   │   ├── Speech/                             # SpeechText, SpeechAudioFormat
│   │   ├── Common/                             # VietnamTime, TextSearch, TravelFormat, GoogleMaps (deep link)
│   │   ├── Configuration/                      # Assistant, Llm, GoogleMaps, Tts options
│   │   └── DependencyInjection.cs              # AddApplication()
│   ├── SmartParking.Assistant.Infrastructure/  # → Application
│   │   ├── Llm/                                # OpenAiCompatibleLlmClient (Ollama/vLLM)
│   │   ├── Speech/                             # Azure/PiperTtsClient, WavPcm, MemorySpeechStore
│   │   ├── Directions/                         # SerpApiDirectionsClient
│   │   ├── Backend/Mock/                       # MockParkingBackendClient, Generator, Seed, FeeCalculator, Data/*.json
│   │   ├── Backend/Grpc/                       # (waiting for the .proto) GrpcParkingBackendClient
│   │   ├── Persistence/                        # MemoryConversationStore (→ Redis with several instances)
│   │   ├── Configuration/                      # LocalLlm, AzureSpeech, Piper, SerpApi, MockData options
│   │   └── DependencyInjection.cs              # AddInfrastructure()
│   └── SmartParking.Assistant.Api/             # → Application, Infrastructure (only Program.cs uses it)
│       ├── Endpoints/                          # AssistantEndpoints, DemoEndpoints (Development/Demo), DevLlmEndpoints (Development only)
│       ├── Contracts/                          # ApiResponse<T>, ErrorCodes, ChatRequest...
│       ├── Auth/                               # HttpCurrentUser (Backend-issued JWT, RS256 or HS256)
│       ├── Middlewares/                        # ApiExceptionHandler
│       ├── Configuration/                      # Auth, Jwt, RateLimit options
│       ├── wwwroot/demo/index.html             # /demo test page: chat + voice + map (Development/Demo)
│       └── Program.cs                          # composition root
├── tests/
│   ├── SmartParking.Assistant.UnitTests/       # ArchitectureTests, LlmRouter, value object
│   └── SmartParking.Assistant.IntegrationTests/# the whole HTTP pipeline with the mock Backend
└── llm/                                        # Python – NOT part of the .NET solution
    ├── eval/                                   # eval_cases.json (held-out), run_eval.py, results/
    ├── finetune/                               # generate_dataset.py, train_qlora.ipynb, import_to_ollama.ps1
    └── Modelfile
```

### Dependency Rule – checked automatically

| Rule | Enforced by |
|---|---|
| Domain depends on no layer, no NuGet | ProjectReference + `ArchitectureTests` |
| Application knows nothing of Infrastructure, ASP.NET Core, `HttpClient`, `MemoryCache` | ProjectReference + `ArchitectureTests` |
| Infrastructure knows nothing of Api / ASP.NET Core | ProjectReference + `ArchitectureTests` |
| Endpoints only use Application ports (deliberate exception: `DevLlmEndpoints` exports fine-tune data in the OpenAI format) | `ArchitectureTests` |

Accidentally add an Application class using `HttpClient` → `dotnet test` reports
`Dependency Rule violation: SmartParking.Assistant.Application.<ClassName>`.

### Adding a feature – where does the code go?

| Question | Layer |
|---|---|
| Is the rule true even without an app (plates, money, distance)? | Domain |
| Does it orchestrate a use case / an assistant tool? | Application |
| Does it call something outside the process (HTTP, gRPC, cache, file)? | Infrastructure (+ interface in `Application/Abstractions`) |
| Does it exist only because the client speaks HTTP (route, status code, request DTO)? | Api |

## 3. Changes from the original design (`Clean Architecture AI.txt`)

- **Backend data models** (`ParkingLotInfo`, `ReservationInfo`...) live in `Application/Abstractions/Backend`, not
  `Domain/Entities`: the Backend owns this data; to the assistant it is read-only data behind a port. Domain only holds what
  the assistant truly owns (value objects, shared enums).
- **`Conversation` lives in Application**, not Domain: it holds `LlmMessage` (the conversation format for the LLM) – a use-case
  concept, not a business rule.
- **Options split by layer** instead of all in `Infrastructure/Configuration`: use-case options (`Assistant`, `Llm`,
  `Tts`, `GoogleMaps`) in Application; adapter options (`LocalLlm`, `AzureSpeech`, `Piper`, `SerpApi`, `MockData`) in Infrastructure;
  `Auth`, `Jwt`, `RateLimiting` in Api.
- **`GoogleMaps` (deep links) in `Application/Common`**: it only builds public Google Maps URL strings, no network calls;
  the navigation tool needs it to return links to the frontend.

## 4. vision-service – Clean Architecture (Python)

```
services/vision-service/app/
├── domain/          # VN plate rules (patterns, province codes, series, confidence), parking spots (occupied / wrong spot,
│                    # geometry), multi-frame voting – standard library only
├── application/     # RecognizePlate, RecognizeBurst, AnalyzeSpots + ports VehicleDetector, PlateDetector, TextReader,
│                    # ImageProcessor (Protocol)
├── infrastructure/  # detection/ (YOLOv8 via ONNX Runtime | Ultralytics), ocr/ (own VN plate reader via ONNX | EasyOCR),
│                    # imaging/ (OpenCV)
├── api/             # FastAPI: routes, schemas, X-Api-Key, size limits, errors without internals
├── core/            # Settings from environment variables
└── main.py          # composition root – the only place models are loaded, picks the ONNX / PyTorch runtime
```

```mermaid
flowchart LR
    G[Gate camera<br/>3–5 frames] -->|recognize-burst| R[RecognizeBurst] --> P[RecognizePlate ×N]
    P --> V[YOLO vehicle] & D[YOLO plate] --> O[CRNN reader] --> L[VN plate rules<br/>+ 90 % threshold] --> B[vote]
    B -->|plate / plateCandidate| BE[Backend: checks the reservation<br/>before opening the barrier]
    S[Spot camera] -->|spots/analyze| A[AnalyzeSpots] --> V2[YOLO vehicle 1280 px] --> J[spot rules] -->|Ok / WrongVehicle ...| BE
```

AI only suggests: it never opens the barrier or takes payment – the Backend decides (SRS). Models are shared between use cases
behind a lock (YOLO / ONNX sessions are not safe to call in parallel).

`tests/test_architecture.py` scans imports (AST): domain uses only the standard library; application doesn't import cv2, numpy,
torch, ultralytics, easyocr, onnxruntime, FastAPI/pydantic or infrastructure; infrastructure knows nothing of FastAPI.
Details, evaluation results and accuracy plans: `services/vision-service/README.md`.
