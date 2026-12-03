# Hướng dẫn cài đặt và sử dụng trợ lý AI Navi

> **Dành cho:** thành viên nhóm (FE, BE, AI) muốn chạy trợ lý AI trên máy mình, và các trợ lý AI lập trình (Claude, Copilot…) đang hỗ trợ họ.
> **Đọc nhanh:** làm lần lượt mục 1 → 6. Gặp lỗi thì xem mục 9. Trợ lý AI đọc thêm mục 11.
> **Máy yếu / không muốn tải model 4,4 GB?** Dùng model trên cloud (mục 12): bỏ qua mục 3 và 4, chỉ cần đặt 2 biến môi trường.

## Mục lục

1. [Tổng quan](#1-tổng-quan)
2. [Cần chuẩn bị](#2-cần-chuẩn-bị)
3. [Tải model v6](#3-tải-model-v6)
4. [Cài model vào Ollama](#4-cài-model-vào-ollama-làm-1-lần)
5. [Chạy assistant-service](#5-chạy-assistant-service)
6. [Nối với Backend và Frontend](#6-nối-với-backend-và-frontend)
7. [Kiểm tra nhanh](#7-kiểm-tra-nhanh)
8. [Cách sử dụng trên web](#8-cách-sử-dụng-trên-web)
9. [Lỗi thường gặp](#9-lỗi-thường-gặp)
10. [Bảng tra cứu cổng và cấu hình](#10-bảng-tra-cứu-cổng-và-cấu-hình)
11. [Ghi chú cho trợ lý AI](#11-ghi-chú-cho-trợ-lý-ai)
12. [Dùng model trên cloud (không cần Ollama)](#12-dùng-model-trên-cloud-không-cần-ollama)

---

## 1. Tổng quan

Trợ lý AI là **một service riêng** (`assistant-service`, .NET 10), deploy riêng, **không nằm trong Backend**. Backend chỉ có một route trên API Gateway chuyển tiếp `/api/assistant/**` sang nó.

```
Trình duyệt (FE, Vite :5173)
   │  /api/assistant/**
   ▼
API Gateway (BE)  :5169 khi chạy dotnet run  |  :8080 khi chạy Docker
   │
   ▼
assistant-service (repo AI)  :5006
   │  OpenAI-compatible API
   ▼
Ollama  :11434  ── model fine-tune "smartparking-qwen-v7-step260"
   hoặc
Cloudflare Worker ─► GPU Kaggle  ── cùng model, không cần cài gì (mục 12)
```

| Thành phần | Repo / nhánh | Ghi chú |
|---|---|---|
| assistant-service + tài liệu AI | `smart-parking-ai`, nhánh `features/Implementation_AIAssistant` | Có cả vision-service (nhận diện biển số), không bắt buộc chạy |
| Route Gateway `/api/assistant/**` | `smart-parking-backend`, nhánh `feature/assistant-gateway` | Không cần sửa gì |
| Khung chat Navi, giọng nói, Navi 3D, Navi dẫn đường trên bản đồ 2D | `smart-parking-frontend`, nhánh `features/Implementation_NaviAssistant` | |
| File model `.gguf` (4,4 GB) | Google Drive (mục 3) | **Không** có trong git |

> Không chạy AI thì FE và BE vẫn hoạt động bình thường. Khung chat chỉ báo *"Navi chưa kết nối được tới máy chủ trợ lý"*.

## 2. Cần chuẩn bị

| Thứ cần có | Phiên bản / yêu cầu | Kiểm tra |
|---|---|---|
| .NET SDK | 10 | `dotnet --version` |
| Ollama | Bản mới nhất, https://ollama.com/download | `ollama --version` |
| RAM trống | **≥ 6 GB** | Task Manager |
| Ổ đĩa trống | ≥ 10 GB (file tải về + bản Ollama tự chép) | |
| Trình duyệt | Chrome hoặc Edge (để dùng micro) | |
| GPU NVIDIA ≥ 8 GB VRAM | Không bắt buộc, có thì nhanh hơn rất nhiều | `nvidia-smi` |

## 3. Tải model v6

> Dùng model trên cloud (mục 12) thì **bỏ qua mục 3 và 4**.

| | |
|---|---|
| **Link tải** | **[Thư mục Google Drive](https://drive.google.com/drive/folders/1yB2y1jvf8i7ozJ8Edig-TRslJQVB_hHM?usp=sharing)**: tải file `.gguf` bên trong |
| Tên file | `smartparking-qwen-v7-step260-q4_k_m.gguf` |
| Dung lượng | 4,36 GB (`4.683.073.600` byte) |
| SHA-256 | `543d09d556de9bc0a40f3ddeef11e0039aaf17f8b534edb25549f7ff766e1b53` |
| Gốc | Qwen2.5-7B fine-tune (QLoRA) cho bãi đỗ xe, lượng tử hoá Q4_K_M |

Tải xong, kiểm tra file không bị hỏng (PowerShell):

```powershell
Get-FileHash "D:\Downloads\smartparking-qwen-v7-step260-q4_k_m.gguf" -Algorithm SHA256
```

Mã in ra phải **trùng** dòng SHA-256 ở bảng trên. Không trùng thì tải lại.

## 4. Cài model vào Ollama (làm 1 lần)

1. Cài và mở Ollama (có biểu tượng ở khay hệ thống).
2. Chép file `.gguf` vào thư mục `models/` của repo `smart-parking-ai` và **đổi tên thành `smartparking.gguf`**. File `models/Modelfile` trỏ tới đúng tên này và đã có sẵn chat template của Qwen, nên không cần tải thêm model gốc.

   ```powershell
   cd <đường-dẫn>\smart-parking-ai
   copy "D:\Downloads\smartparking-qwen-v7-step260-q4_k_m.gguf" models\smartparking.gguf
   cd models
   ollama create smartparking-qwen-v7-step260 -f Modelfile
   ollama list          # phải thấy dòng smartparking-qwen-v7-step260
   ```

3. Giữ model trong RAM. Mặc định Ollama gỡ model sau 5 phút rảnh, câu hỏi sau phải nạp lại rất lâu. Chạy 2 lệnh này, rồi **thoát Ollama ở khay hệ thống và mở lại**:

   ```powershell
   setx OLLAMA_KEEP_ALIVE 24h
   setx OLLAMA_NUM_PARALLEL 2
   ```

4. Có thể xoá `models\smartparking.gguf` sau khi import cho đỡ tốn ổ, vì Ollama đã giữ bản riêng. File `.gguf` nằm trong `.gitignore` nên không lo bị commit nhầm.

## 5. Chạy assistant-service

```powershell
cd <đường-dẫn>\smart-parking-ai\services\assistant-service\src\SmartParking.Assistant.Api

# Cùng key HS256 với Identity (JwtSettings:Secret của BE) → assistant nhận ra người đã đăng nhập
$env:Jwt__SigningKey = "SuperSecretKeyForSmartParkingSystem_MakeItAtLeast32BytesLong!"
# Giọng đọc Piper mặc định gọi localhost:5002, trùng cổng Parking service của BE → tắt đi
$env:Piper__BaseUrl = ""

dotnet run --launch-profile http        # → http://localhost:5006
```

- Không đặt `Jwt__SigningKey` vẫn chạy được, nhưng ai cũng bị coi là khách: vẫn tìm bãi, hỏi giá, chỉ đường; không xem được xe hay đặt chỗ của mình.
- Muốn trang thử nghiệm `/demo` (chat + micro ngay trên assistant, không cần FE): dùng `dotnet run --launch-profile demo`.
- Dữ liệu BE (`Backend:Mode`, mặc định **`Hybrid`**): **"xe của tôi" lấy thật** từ Vehicle service và **hồ sơ (tên, số điện thoại) lấy thật** từ Identity (`GET /api/user/profile`, mỗi lượt chat đưa vào phần bối cảnh của prompt) qua Gateway (`Backend:BaseUrl`, mặc định `http://localhost:5169`, chuyển tiếp JWT của người dùng). Identity lỗi thì AI vẫn trả lời, chỉ là không biết tên (có log warning). **Bãi xe Nguyễn Huệ** (bãi duy nhất BE có, mã `bai-xe-nguyen-hue`, `lot_id` 100000): số chỗ trống và từng tầng lấy thật từ `GET /api/v1/slots/facility-info` (cache 15 giây); giá, giờ, quy định, vé tháng chép từ trang chi tiết bãi của FE (`NguyenHueLot.cs`), có biểu phí riêng: 30.000đ/90 phút đầu, +10.000đ/giờ, cao điểm +20% theo phần thời gian trong khung giờ, còn dưới 15% chỗ +30%, quá 24h +75.000đ/12h. Parking lỗi thì bãi vẫn hiện nhưng ghi "chưa lấy được số chỗ". Chạy thử đủ cả hồ sơ, xe và bãi thật: chạy Gateway ngay trên máy (`dotnet run --launch-profile http`, cổng 5169, trỏ `localhost:5001/5002/5003`); Gateway trong Docker không gọi được Vehicle và Parking (container Parking của compose đang lỗi). **Chỉ dùng dữ liệu thật** (từ 20/10): bãi đỗ lấy từ API bãi của Parking service (`GET /api/v1/parking-lots`, bảng giá `…/{id}/pricing`, từ 21/10): mọi bãi admin tạo, toạ độ, giờ mở cửa, số chỗ, giá; số chỗ từng tầng của mọi bãi đã có sơ đồ ô (`GET /api/v1/slots/facility-info?lotId=`). Thời gian / quãng đường tới bãi (`get_directions`): không có khoá SerpApi thì lấy từ ETA của BE (`POST /api/v1/navigation/eta`, Goong Maps; BE chưa đặt `GOONG_API_KEY` thì là ước tính theo khoảng cách, Navi nói rõ "ước tính"). Phương tiện lấy từ câu hỏi (xe máy, đi bộ, xe buýt) khi model không truyền. Phí lấy từ Session service (`GET /api/v1/sessions/fee-estimate`, giá thường); lượt gửi bắt đầu ngay thì nhân hệ số giá động đang áp dụng (`GET /api/v1/parking-lots/{id}/dynamic-pricing`, chỉ phần tiền theo giờ, làm tròn lên 1.000đ, phí qua đêm không nhân) và ghi "giá tạm tính, chốt khi thanh toán"; API phí lỗi thì Navi tự tính theo bảng giá và nói rõ là ước tính. "Xe tôi đang đỗ ở đâu" tra `GET /api/v1/sessions/mine/active` (danh sách lượt gửi đang mở của chính chủ xe; `active-lookup` là của nhân viên bãi, khách gọi bị 403). Số dư ví (`GET /api/v1/wallet`), 5 giao dịch gần nhất (`GET /api/v1/payments/history`) và số thông báo chưa đọc (`GET /api/v1/notifications/unread-count`) trả lời bằng câu cố định, không qua model, không lưu vào lịch sử hội thoại (`AccountQuestion.cs`). Tin nhắn có số thẻ / CVV không gửi model, không lưu (`PaymentCardGuard.cs`). Đặt chỗ xong (chưa thanh toán) có thêm action `open_payment` (`detail` = mã đặt chỗ, không có `url`). Hỏi "tên / SĐT / email của tôi" thì trả lời thẳng từ hồ sơ, không qua model. Cũng không qua model (`SpotSuggestion.cs`, `FloorQuestion.cs`): "gợi ý chỗ đỗ (tối ưu) ở bãi X" (nút **Chỗ tối ưu (AI)** của FE gửi đúng câu này) → chọn ô trống thật từ `GET /api/v1/slots?lotId=` + `…/floors` theo xe của người dùng (xe điện → ô sạc; chỉ ô thường; gần thang máy → tầng thấp), trả action `select_slot` (`lotCode`, `slotCode`, `floorNumber`) để FE chọn ô trên bản đồ 2D/3D; "bãi X tầng nào còn nhiều chỗ" → trả lời từ số chỗ từng tầng; "bảng giá bãi X", "gửi N tiếng (ở bãi X) bao nhiêu", "so sánh giá các bãi" (`PriceQuestion.cs`) → từ bảng giá BE (`…/pricing`, kể cả mức tăng giá tối đa `maxDynamicMultiplier`); câu nối tiếp không nêu bãi dùng bãi của câu trả lời trước. Bãi có ô sạc (`slotType` EV) được tính là có sạc xe điện dù `amenities` thiếu. Phương tiện khác ô tô mà model vẫn viết "Đi ô tô…" thì `ReplyGuard.WithTravelMode` sửa lại. Phần BE **chưa có API** (quy định chung, tóm tắt tài khoản / vé tháng) → Navi trả lời *"Xin lỗi bạn nhé, phần … mình chưa hỗ trợ được vì hệ thống đang hoàn thiện tính năng này…"* (mã lỗi tool `NOT_AVAILABLE`, ném `BackendFeatureUnavailableException` trong `HybridParkingBackendClient`). BE có API mới → thêm lời gọi vào `HybridParkingBackendClient` thay cho dòng ném lỗi. BE tắt mà người dùng đã đăng nhập hỏi "xe của tôi" → AI báo hệ thống đang gặp sự cố (không bịa xe giả). Muốn demo với dữ liệu giả (khoảng 440 bãi quanh 5 cơ sở ĐH FPT, đặt chỗ, phiên gửi xe…) thì đặt `Backend__Mode=Mock`; môi trường `Demo` (trang `/demo`) luôn dùng Mock.

## 6. Nối với Backend và Frontend

**Backend.** Route đã có sẵn trong `src/ApiGateway/SmartParking.ApiGateway/appsettings.json`, trỏ tới `http://localhost:5006`.

| Cách chạy BE | Cần làm |
|---|---|
| `dotnet run` | Không cần gì. Gateway ở cổng **5169** |
| `docker compose up` | Gateway trong container gọi ra máy thật qua `ASSISTANT_URL` (mặc định `http://host.docker.internal:5006`). Assistant chạy ở máy khác thì sửa `ASSISTANT_URL=http://<ip>:5006` trong `.env`. Gateway ở cổng **8080** |

> Chạy BE bằng Docker thì Gateway trong container phải gọi được tới assistant. Nếu gọi không tới, chạy assistant với `--urls http://0.0.0.0:5006` thay vì để mặc định `localhost`.

**Frontend.** Trong `smart-parking-frontend/.env`:

```ini
# BE chạy Docker
VITE_ASSISTANT_API_URL=http://localhost:8080/api/assistant
# BE chạy dotnet run:
# VITE_ASSISTANT_API_URL=http://localhost:5169/api/assistant
```

Sửa `.env` xong phải tắt và chạy lại `npm run dev`.

## 7. Kiểm tra nhanh

| Bước | Lệnh / thao tác | Kết quả đúng |
|---|---|---|
| Assistant sống | Mở http://localhost:5006/health | `{"status":"ok"}` |
| Ollama có model | `ollama list` | Có `smartparking-qwen-v7-step260` |
| Hỏi thẳng assistant | Lệnh bên dưới | `"success":true` kèm câu trả lời |
| Qua Gateway | Lệnh bên dưới, đổi `5006` thành `5169` hoặc `8080` | Như trên |

```powershell
curl.exe -X POST http://localhost:5006/api/assistant/chat -H "Content-Type: application/json" `
  -d '{\"message\":\"Bãi nào gần đây còn chỗ?\",\"channel\":\"text\",\"location\":{\"latitude\":10.8411,\"longitude\":106.8098}}'
```

> **Câu hỏi đầu tiên sau khi bật máy rất chậm** (vài phút): model phải nạp vào RAM và đọc prompt hệ thống khoảng 3.000 token. Trước khi demo, tự hỏi thử 1 câu.

## 8. Cách sử dụng trên web

**Khung chat Navi** có ở trang chủ và trang chi tiết bãi (nút Navi góc dưới bên phải).

| Muốn | Làm |
|---|---|
| Hỏi bằng chữ | Gõ rồi **Enter**. **Shift + Enter** để xuống dòng |
| Hỏi bằng giọng nói | Bấm 🎤, nói, nói xong câu hỏi tự gửi. Navi đọc to câu trả lời |
| Ngắt Navi đang đọc | Bấm ⏹, hoặc bấm 🎤 để nói tiếp |
| Huỷ câu đang chờ | Nút **Huỷ câu hỏi** dưới Navi đang suy nghĩ |
| Hỏi lại câu bị lỗi | Nút **Thử lại** trong tin báo lỗi |
| Đặt / huỷ chỗ | Navi tạo bản nháp, chỉ thực hiện khi bạn bấm **Xác nhận** |
| Chỉ đường | Bấm nút **Chỉ đường** trong câu trả lời (mở Google Maps) |
| Phóng to khung chat | Nút ⤢ trên đầu khung chat. **Esc** để đóng |

Lần đầu mở chat, trình duyệt xin quyền **vị trí** (để trả lời "bãi gần tôi") và lúc bấm micro thì xin quyền **micro**. Hãy bấm Cho phép.

**Câu hỏi mẫu:**
- "Bãi nào gần đây còn chỗ trống?"
- "Bãi gần chợ Bến Thành, rẻ nhất?"
- "Bãi nào gần F-Town 1 còn chỗ?" (danh bạ khoảng 5.000 địa điểm nổi tiếng, trường học, bệnh viện, TTTM, công ty… ở 5 thành phố; chuỗi cửa hàng phải kèm tên đường, ví dụ "Highlands Coffee Đường Ngô Quyền")
- "Gửi xe ô tô 3 tiếng ở bãi đó hết bao nhiêu?"
- "Chỉ đường tới bãi đó"
- "Xe của tôi đang đỗ ở đâu?" (cần đăng nhập)
- "Đặt cho tôi một chỗ lúc 8 giờ sáng mai" (cần đăng nhập)

**Navi dẫn đường trên bản đồ 2D:** trang chi tiết bãi → chế độ 2D → bấm một ô **màu xanh lá (còn trống)**. Navi đi từ lối vào của tầng, theo vòng làn một chiều, tới ô đó rồi chỉ tay vào. Ô đang đỗ, đã đặt hoặc bảo trì thì không dẫn đường. Phần này chạy hoàn toàn ở FE, không gọi AI.

**Thời gian trả lời:**

| Máy | Câu thường | Câu cần tra dữ liệu (tìm bãi, chỉ đường) |
|---|---|---|
| Chỉ CPU (laptop) | khoảng 1 phút | khoảng 2–3 phút |
| GPU NVIDIA ≥ 8 GB | 2–5 giây | vài giây |

FE và Gateway chờ tối đa **5 phút**. Mỗi lần gọi model chờ tối đa **270 giây**, quá thì assistant trả câu soạn sẵn, gắn nhãn *"chế độ dự phòng"*.

## 9. Lỗi thường gặp

| Hiện tượng | Nguyên nhân | Cách xử lý |
|---|---|---|
| Chat báo "Navi chưa kết nối được tới máy chủ trợ lý" **ngay lập tức** | assistant (5006) chưa chạy, hoặc sai `VITE_ASSISTANT_API_URL`, hoặc Gateway chưa chạy | Kiểm tra mục 7 từng bước |
| Báo lỗi trên sau **đúng khoảng 5 phút** | Model quá chậm (thường là lần đầu nạp) | Hỏi lại. Lâu dài: chạy trên GPU |
| Câu trả lời có nhãn "chế độ dự phòng" | Ollama tắt, chưa import model, hoặc model chạy quá 270 giây | `ollama list`; mở lại Ollama |
| Đã đăng nhập mà Navi vẫn coi là khách | Thiếu `Jwt__SigningKey` hoặc khác `JwtSettings:Secret` của Identity | Đặt lại biến ở mục 5 rồi chạy lại assistant |
| "Xe của tôi đâu" không thấy xe | Phiên gửi xe / vị trí xe vẫn là dữ liệu giả, tài khoản thật không có trong đó | Bình thường ở giai đoạn này |
| Hỏi "xe của tôi" thì AI báo hệ thống gặp sự cố | `Backend:Mode=Hybrid` nhưng Gateway hoặc Vehicle service không chạy, hoặc JWT hết hạn | Bật Gateway + Vehicle (`dotnet run`), đăng nhập lại; hoặc đặt `Backend__Mode=Mock` |
| Bãi xe Nguyễn Huệ ghi "chưa lấy được số chỗ" | Parking service hoặc Gateway không chạy (log `Could not fetch the spot counts`) | Bật Parking + Gateway (5169) |
| Hỏi "tên của tôi là gì" mà AI không biết | Gateway/Identity không chạy hoặc `Backend:BaseUrl` không trỏ vào Gateway (log `Could not load the profile`) | Bật Identity + Gateway, kiểm tra `Backend:BaseUrl` |
| Bấm 🎤 không có gì / báo lỗi micro | Trình duyệt không hỗ trợ, chưa cho quyền micro, hoặc không có internet (STT của Chrome cần mạng) | Dùng Chrome/Edge, cho phép micro |
| Navi đọc bằng giọng tiếng Anh lạ | Server chưa có giọng đọc, máy không có giọng tiếng Việt | Đặt `AzureSpeech__Key` (Azure Speech gói F0 miễn phí), hoặc cài giọng tiếng Việt cho Windows |
| `dotnet run` báo file DLL bị khoá | Một bản assistant khác đang chạy | Tắt bản cũ (Ctrl+C) rồi chạy lại |
| Cổng 5002 bị chiếm | Piper (5002) của repo AI trùng cổng Parking | Không bật Piper khi chạy cùng BE. vision-service chạy ở 5005 (cổng backend gọi tới), không còn trùng Identity (5001) |
| Đăng nhập lỗi "An unexpected error occurred" | SQL Server chưa chạy, hoặc SQL trên máy và SQL trong Docker tranh nhau cổng 1433 | Chỉ chạy **một** trong hai |

## 10. Bảng tra cứu cổng và cấu hình

| Service | Cổng | Ghi chú |
|---|---|---|
| Frontend (Vite) | 5173 | |
| API Gateway | 5169 (dotnet run) / 8080 (Docker) | |
| Identity | 5001 (REST), 5101 (gRPC) | |
| Parking | 5002 | |
| **assistant-service** | **5006** | `/health`, `/swagger`, `/demo` |
| Ollama | 11434 | Không mở ra Internet (không có xác thực) |
| SQL Server | 1433 | |
| Redis | 6379 (Docker) | |

| Cấu hình | Ở đâu | Giá trị |
|---|---|---|
| `LocalLlm:Model` | assistant `appsettings.json` | `smartparking-qwen-v7-step260` |
| `LocalLlm:BaseUrl` | biến `LocalLlm__BaseUrl` (Docker: `LOCAL_LLM_BASE_URL`) | Mặc định Ollama `http://localhost:11434/v1/`; cloud: mục 12 |
| `LocalLlm:ApiKey` | biến `LocalLlm__ApiKey` (Docker: `LLM_API_KEY`) | Trống với Ollama; khoá cloud xin nhóm AI |
| `LocalLlm:TimeoutSeconds` | assistant `appsettings.json` | `270` |
| `Backend:BaseUrl` | biến `Backend__BaseUrl` (Docker: `BACKEND_BASE_URL`) | `dotnet run`: `http://localhost:5169/` (Gateway `develop`) hoặc `http://localhost:8080/` (Gateway Sprint3); Docker: mặc định `http://host.docker.internal:8080/` |
| `Jwt:SigningKey` | biến môi trường `Jwt__SigningKey` | Trùng `JwtSettings:Secret` của Identity |
| `Piper:BaseUrl` | biến môi trường `Piper__BaseUrl` | `""` khi chạy cùng BE |
| `AzureSpeech:Key` | biến môi trường hoặc user-secrets | Tuỳ chọn, giọng đọc server |
| `SerpApi:ApiKey` | user-secrets | Tuỳ chọn, thời gian/quãng đường theo Google Maps; không có thì dùng ETA của BE (Hybrid) |
| `assistant-cluster.HttpRequest.ActivityTimeout` | Gateway `appsettings.json` | `00:05:00` |
| `ASSISTANT_URL` | BE `.env` (Docker) | `http://host.docker.internal:5006` |
| `VITE_ASSISTANT_API_URL` | FE `.env` | `http://localhost:8080/api/assistant` |
| `TIMEOUT_MS` | FE `src/services/api/assistant.service.ts` | `300000` |

Tài liệu sâu hơn trong repo AI: `docs/deploy-assistant.md` (deploy Docker/tunnel/server), `docs/architecture.md`, `contracts/assistant-api.json` (hợp đồng API), `services/assistant-service/llm/README.md` (fine-tune, đánh giá model).

## 11. Ghi chú cho trợ lý AI

Phần này viết gọn để trợ lý AI lập trình nắm nhanh hệ thống trước khi sửa code hoặc hướng dẫn người dùng.

**Ràng buộc kiến trúc (không được phá):**
- assistant-service là service độc lập, deploy riêng. Không chuyển code AI vào repo Backend. BE chỉ được thêm route/cluster YARP.
- FE chỉ gọi AI qua `src/services/api/assistant.service.ts` → Gateway `/api/assistant/**`. Không gọi Ollama trực tiếp từ FE.
- Thao tác ghi (đặt chỗ, huỷ chỗ) luôn đi qua bản nháp `pendingActions` và chỉ chạy khi người dùng bấm Xác nhận (`POST /conversations/{id}/actions/{actionId}/confirm`). Model không được tự ghi.
- URL trong `actions` do server dựng, không lấy từ chữ của model.

**API (đầy đủ ở `contracts/assistant-api.json`):**

| Method | Path | Dùng để |
|---|---|---|
| POST | `/api/assistant/chat` | `{message, conversationId?, channel: "text"\|"voice", location?: {latitude, longitude}}` → `{conversationId, reply, isAiGenerated, degraded, actions[], pendingActions[], speechId?}` |
| POST | `/api/assistant/conversations/{id}/actions/{actionId}/confirm` | `{confirm: bool}` |
| DELETE | `/api/assistant/conversations/{id}` | Xoá hội thoại |
| GET | `/api/assistant/speech/{speechId}` | Luồng âm thanh PCM 16-bit, 24 kHz, mono (header `X-Audio-Sample-Rate`) |
| GET | `/health` | Kiểm tra sống |

Mọi response bọc trong `{success, message, errorCode, data, timestamp}`. `actions[].type` ∈ `navigate`, `start_navigation`, `route_map`, `contact_support`.

**File quan trọng:**

| Việc | File |
|---|---|
| Vòng hội thoại, gọi tool, chế độ dự phòng | `services/assistant-service/src/SmartParking.Assistant.Application/Assistant/AssistantOrchestrator.cs` |
| Endpoint | `services/assistant-service/src/SmartParking.Assistant.Api/Endpoints/AssistantEndpoints.cs` |
| Cấu hình LLM, timeout | `services/assistant-service/src/SmartParking.Assistant.Api/appsettings.json` |
| Import model vào Ollama | `models/Modelfile` |
| Unit test (136 test, phải pass) | `services/assistant-service/tests/SmartParking.Assistant.UnitTests` |
| Route Gateway | BE `src/ApiGateway/SmartParking.ApiGateway/appsettings.json` |
| Client API phía FE | FE `src/services/api/assistant.service.ts` |
| Khung chat | FE `src/components/landing/NaviChatbot.tsx` |
| Giọng nói (STT/TTS) | FE `src/services/voice/naviVoice.ts` |
| Navi 3D | FE `src/components/mascot/navi/Navi.tsx` |
| Navi dẫn đường bản đồ 2D | FE `src/components/lot-detail/ParkingSVGMap.tsx` |

**Chính sách bãi (Navi trả lời bằng tài liệu, từ 19/11):**
- Tool `get_parking_policies` tìm trong `services/assistant-service/knowledge/policies/*.md` (BM25, bỏ dấu, lọc theo `topic` và `effectiveFrom`), code ở `src/SmartParking.Assistant.Application/Knowledge/`. Mock đọc cùng các file này.
- Mỗi file một văn bản: front-matter `docKey`, `topic` (9 giá trị cố định của tool), `title`, `version`, `effectiveFrom` (yyyy-MM-dd), `lotId` (trống = mọi bãi), `source` (code BE làm căn cứ); thân chia mục bằng `## `.
- Đổi chính sách: viết theo code BE đang chạy, không theo chữ FE. Ra bản mới thì tăng `version` và đặt `effectiveFrom`; tool tự lấy bản mới nhất đã có hiệu lực.
- Không ghi số theo từng bãi (giá, số phút miễn phí, phí qua đêm): Navi lấy số qua tool giá. Không viết chữ dạng `abc_def` trong nội dung: `ReplyGuard` sẽ thay cả câu trả lời (test `PolicyRetrieverTests` kiểm).

**Lệnh kiểm tra:**
- Test assistant: `dotnet test services/assistant-service/tests/SmartParking.Assistant.UnitTests`. Nếu assistant đang chạy và khoá DLL, thêm `--artifacts-path <thư-mục-tạm>`.
- Coverage + SonarQube (giống BE): `services/assistant-service/test-coverage.bat` chạy unit + integration test, mở báo cáo HTML `CoverageReport/index.html` (2026-10-19: 76,1% lines, 60,6% branches). `services/assistant-service/sonar-scan.bat <token>` quét lên SonarQube local `http://localhost:9000`, project `SmartParkingAI-Assistant` (cần `docker start sonarqube`, token tạo ở My Account → Security). Chạy từ PowerShell bằng đường dẫn đầy đủ, tắt assistant đang chạy trước (khoá DLL). Không đếm coverage: `Program`, `DependencyInjection`, adapter chỉ gọi dịch vụ ngoài (Infrastructure `Llm`, `Speech`, `SerpApi`).
- FE: `npx tsc -b --noEmit` và `npx oxlint <file>`.

**Model chạy ở đâu:** `LocalLlm:BaseUrl` trỏ Ollama tại máy, hoặc Cloudflare Worker `https://smartparking-llm-gateway.smartparking-team.workers.dev/v1/` (GPU Kaggle, mục 12). Đang dùng cloud thì bước đầu chẩn đoán là `GET <worker>/status`, không phải `ollama list`.

**Khi người dùng báo lỗi, chẩn đoán theo thứ tự:** `ollama list` → `GET :5006/health` → `curl` chat thẳng 5006 → `curl` qua Gateway → biến `VITE_ASSISTANT_API_URL` → console trình duyệt. Thời gian trả lời 1–3 phút trên CPU là **bình thường**, không phải lỗi.

## 12. Dùng model trên cloud (không cần Ollama)

Cùng model v6, chạy trên **GPU miễn phí của Kaggle**, đi qua một **Cloudflare Worker** có URL cố định. Máy bạn **không cần cài Ollama, không tải file `.gguf`**, trả lời nhanh như máy có GPU.

```
assistant-service ─► Cloudflare Worker (kiểm tra khoá) ─► ngrok ─► notebook Kaggle (Ollama trên GPU T4)
```

| | |
|---|---|
| URL | `https://smartparking-llm-gateway.smartparking-team.workers.dev/v1/` |
| Khoá | `LLM_API_KEY`: **xin nhóm AI (Lộc) qua tin nhắn riêng**, không đưa lên git, README hay nhóm chat chung |
| Tự bật | Có tin nhắn mà model đang tắt → Worker bật notebook, khoảng **5 phút** là sẵn sàng |
| Tự tắt | Không có câu hỏi nào trong **60 phút** (tối đa 6 giờ mỗi lần bật) |
| Tốc độ khi đã bật | Câu ngắn ~2 giây, câu cần tra dữ liệu 5–15 giây |

**Cấu hình**

`dotnet run` (PowerShell, chạy cùng các biến ở mục 5):

```powershell
$env:LocalLlm__BaseUrl = "https://smartparking-llm-gateway.smartparking-team.workers.dev/v1/"
$env:LocalLlm__ApiKey  = "<LLM_API_KEY>"
dotnet run --launch-profile http
```

Docker (`docker compose` của repo AI) – trong file `.env`:

```ini
LOCAL_LLM_BASE_URL=https://smartparking-llm-gateway.smartparking-team.workers.dev/v1/
LLM_API_KEY=<LLM_API_KEY>
```

Container `ollama` vẫn được bật theo compose nhưng không dùng tới (không cần import model). Để trống 2 biến trên là quay về Ollama tại máy.

**Khi model đang tắt**

Câu hỏi đầu tiên nhận được câu trả lời soạn sẵn *"Trợ lý AI đang được khởi động (khoảng 5–10 phút). Bạn gửi lại câu hỏi sau ít phút nhé."* Khoảng 5 phút sau hỏi lại là có câu trả lời thật. 1–2 phút đầu ngay sau khi bật có thể còn chậm.

Trước buổi demo nên bật sẵn (thay `<LLM_API_KEY>`):

```powershell
curl.exe -X POST https://smartparking-llm-gateway.smartparking-team.workers.dev/wake -H "Authorization: Bearer <LLM_API_KEY>"
curl.exe https://smartparking-llm-gateway.smartparking-team.workers.dev/status
```

`/status` trả `"upstream":true` là model đã sẵn sàng; `"kaggle":"RUNNING"` mà `upstream` còn `false` là đang khởi động.

**Lỗi thường gặp**

| Hiện tượng | Nguyên nhân | Cách xử lý |
|---|---|---|
| Câu trả lời "chế độ dự phòng", log assistant có `401` | Sai hoặc thiếu `LocalLlm__ApiKey` | Kiểm tra lại khoá (không có dấu cách thừa) |
| Mãi báo "đang khởi động" quá 15 phút | Kaggle xếp hàng GPU lâu hoặc notebook lỗi | Xem `/status`; báo nhóm AI |
| "Trợ lý AI tạm thời không khả dụng" | Worker không bật được notebook (hết quota GPU tuần, Kaggle lỗi) | Báo nhóm AI; tạm thời chuyển về Ollama tại máy |
| Script Python gọi Worker bị `403 error code: 1010` | Cloudflare chặn User-Agent mặc định của Python | Đặt header `User-Agent` khác, ví dụ `smartparking-test/1.0` |

**Giới hạn cần biết**

- Quota GPU Kaggle: **30 giờ/tuần** cho cả nhóm (cùng một tài khoản). Dùng xong thì để nó tự tắt, đừng gửi câu hỏi chỉ để giữ máy chạy.
- Gói miễn phí ngrok: 20.000 request/tháng; Cloudflare Worker: 100.000 request/ngày. Đủ cho test và demo, **không** dùng cho chạy thật lâu dài.
- Câu hỏi đi qua Cloudflare, ngrok và Kaggle, không nằm trên máy của nhóm. Không nhập dữ liệu cá nhân thật khi thử.
- Notebook Kaggle và Worker do nhóm AI (Lộc) quản lý; có sự cố thì báo nhóm AI. Mã nguồn và cách cài lại: `deploy/llm-cloud/README.md`.
