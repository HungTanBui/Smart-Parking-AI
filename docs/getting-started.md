# Getting started – chạy Navi (trợ lý AI) trên máy

Hướng dẫn cho thành viên team chưa từng chạy AI. Làm lần lượt từ trên xuống, mỗi bước có cách **kiểm tra** xem đã đúng chưa.
Mọi lệnh chạy trong **PowerShell** trên Windows.

> Cập nhật 25/10/2026: cả 3 repo dùng nhánh `features/Implementation_Sprint3` (mọi MR của AI đã vào Sprint3). Model AI chạy trên **GPU Kaggle trên mạng**: máy bạn **không cần** cài Ollama, không cần tải model 4 GB.

---

## 0. Bức tranh tổng thể

```
Trình duyệt (FE, cổng 5173)
   │  chat với Navi
   ▼
API Gateway của BE (cổng 8080) ──► Identity (5001), Parking (5002), Vehicle (5003), SQL Server, Redis
   │  /api/assistant/...
   ▼
assistant-service – repo AI (cổng 5006) ──► model AI trên GPU Kaggle (qua Cloudflare, cần LLM_API_KEY)
   │  hỏi lại BE: tên bạn, xe của bạn, số chỗ trống
   └──────────► API Gateway (8080)
```

Cả 3 phần (BE, AI, FE) đều phải chạy thì mới chat được với Navi.

---

## 1. Chuẩn bị (làm 1 lần)

| Cần | Ghi chú |
|---|---|
| **Git** | https://git-scm.com |
| **Docker Desktop** | https://www.docker.com/products/docker-desktop (chọn dùng WSL 2 khi cài). Cài xong mở lên, chờ góc dưới báo *Engine running* |
| **Node.js 22 LTS** | https://nodejs.org (FE dùng Vite 8, cần Node ≥ 20.19) |
| **RAM** | Máy 16 GB là chạy được. **Tắt game / app nặng** trước khi chạy (BE trong Docker ăn khoảng 4–5 GB) |
| **Khoá AI `LLM_API_KEY`** | **Xin Lộc qua tin nhắn riêng.** Không dán vào nhóm chat, không commit lên git |

Kiểm tra:

```powershell
git --version
docker --version
node --version      # v22.x hoặc ≥ v20.19
```

---

## 2. Clone 3 repo

Tạo một thư mục chung, ví dụ `D:\SmartParking`, rồi clone cả 3 vào đó:

```powershell
mkdir D:\SmartParking
cd D:\SmartParking

git clone -b features/Implementation_Sprint3 https://git.fsoft-academy.edu.vn/hcm26-cpl-net-07/team-01/smart-parking-backend.git
git clone -b features/Implementation_Sprint3 https://git.fsoft-academy.edu.vn/hcm26-cpl-net-07/team-01/smart-parking-frontend.git
git clone -b features/Implementation_Sprint3 https://git.fsoft-academy.edu.vn/hcm26-cpl-net-07/team-01/smart-parking-ai.git
```

> **Nhánh:** cả 3 repo dùng `features/Implementation_Sprint3`: đã có route `/api/assistant`, cổng Docker đúng, bãi thật, phí, thời gian đi tới bãi, nút **Chỗ tối ưu (AI)** và tự làm mới phiên đăng nhập. Ai đã clone theo bản hướng dẫn cũ (AI ở nhánh `features/Implementation_AIAssistant`) thì chuyển: `git fetch` rồi `git switch features/Implementation_Sprint3` trong `smart-parking-ai`.

Kết quả:

```
D:\SmartParking\
├── smart-parking-backend\
├── smart-parking-frontend\
└── smart-parking-ai\
```

---

## 3. Chạy Backend (Docker)

### 3.1 File `.env`

```powershell
cd D:\SmartParking\smart-parking-backend
copy .env.example .env
```

Mở `.env` và **đặt `ADMIN_PASSWORD`** (mật khẩu tài khoản admin được tạo lúc BE chạy lần đầu; giá trị mẫu `your-admin-password` chỉ là chỗ trống). Các dòng khác để nguyên là chạy được.

Mail, Google, Supabase chỉ cần khi thử đăng ký, đăng nhập Google hay ảnh xe. **Mail dùng Gmail và mật khẩu ứng dụng của chính bạn** (`MAIL_SENDER_EMAIL`, `MAIL_PASSWORD`, cách tạo ghi ngay trong `.env.example`); đừng dùng chung Gmail của người khác, và khi thử chỉ gửi mã tới email của chính bạn.

### 3.2 Chạy

```powershell
cd D:\SmartParking\smart-parking-backend
docker compose up -d --build
```

Lần đầu build mất khoảng 5–10 phút. Các lần sau nhanh hơn.

### 3.3 Kiểm tra

Đợi khoảng 30 giây cho SQL Server khởi động xong, rồi mở trình duyệt:

| Mở | Phải thấy |
|---|---|
| http://localhost:8080/health | `{"status":"Healthy","service":"ApiGateway"}` |
| http://localhost:8080/api/v1/slots/facility-info | JSON có `"name":"Bãi xe nhiều tầng A"` và `availableSlots` |
| http://localhost:8080/api/v1/parking-lots | JSON có danh sách bãi (`items`) |

Thấy `502 Bad Gateway` ở link thứ hai → xem mục 8.

---

## 4. Chạy AI (assistant-service)

### 4.1 File `.env`

```powershell
cd D:\SmartParking\smart-parking-ai
copy .env.example .env
notepad .env
```

Điền 2 dòng:

| Dòng | Giá trị |
|---|---|
| `LLM_API_KEY=` | khoá xin từ Lộc |
| `JWT_SIGNING_KEY=` | **giống hệt** dòng `JWT_SECRET=` trong `smart-parking-backend\.env` (chép từ `.env.example` của BE nếu bạn chưa đổi) |

> Thiếu hoặc sai `JWT_SIGNING_KEY` thì vẫn chat được, nhưng Navi coi ai cũng là khách: không biết tên, không thấy xe của bạn.

Các dòng khác giữ nguyên. `LOCAL_LLM_BASE_URL` đã trỏ sẵn lên GPU Kaggle.

### 4.2 Chạy

```powershell
docker compose up -d --build --no-deps assistant
```

- `--no-deps`: **bắt buộc**. Thiếu nó Docker sẽ tải thêm Ollama (vài GB) và Piper, những thứ không cần khi dùng model trên mạng.
- Cần nhận diện biển số thì chạy thêm `vision` (cổng 5005): `docker compose up -d --build --no-deps assistant vision`.
- `docker compose ps` phải thấy `assistant` (và `vision` nếu chạy) ở trạng thái `healthy`.

### 4.3 Kiểm tra

| Mở | Phải thấy |
|---|---|
| http://localhost:5006/health | `{"status":"ok"}` |
| https://smartparking-llm-gateway.smartparking-team.workers.dev/status | `"upstream":true` = model đang bật. `false` cũng không sao, xem mục 6 |

---

## 5. Chạy Frontend

```powershell
cd D:\SmartParking\smart-parking-frontend
copy .env.example .env
npm install
npm run dev
```

`.env.example` đã trỏ sẵn `VITE_ASSISTANT_API_URL=http://localhost:8080/api/assistant`, không cần sửa.

Kiểm tra: mở http://localhost:5173, thấy trang chủ SPACEIN.

> Cửa sổ `npm run dev` phải để mở suốt lúc test. Sửa `.env` của FE thì phải tắt (Ctrl+C) rồi chạy lại.

---

## 6. Chat với Navi

1. Mở http://localhost:5173 và **đăng nhập** bằng tài khoản admin có sẵn: email `ADMIN_EMAIL` (mặc định `admin@gmail.com`), mật khẩu `ADMIN_PASSWORD` bạn đặt ở 3.1.
2. Vào trang bãi xe: http://localhost:5173/lots/lot-central (trang chủ cũng có Navi, nhưng phải đăng nhập Navi mới biết bạn là ai).
3. Bấm vào Navi ở góc màn hình và gõ câu hỏi.

**Câu đầu tiên trong ngày** thường nhận được *"Trợ lý AI đang khởi động (khoảng 5–10 phút)…"*. Đó là model trên Kaggle đang bật. Chờ khoảng 5 phút rồi hỏi lại. Sau đó mỗi câu mất khoảng 3–15 giây.

### Hỏi thử

| Câu hỏi | Navi trả lời đúng là |
|---|---|
| Tên của tôi là gì? | Họ tên, SĐT, email trong hồ sơ tài khoản |
| Hệ thống có những bãi nào? | Mọi bãi admin đã tạo (trang quản lý bãi), kèm số chỗ trống và giá |
| Bãi A tầng nào còn nhiều chỗ nhất? | Tầng còn nhiều chỗ trống nhất và số chỗ từng tầng (mọi bãi đã có sơ đồ ô) |
| Gợi ý chỗ đỗ tối ưu ở bãi A (hoặc bãi B) | Một ô trống thật (ví dụ **G-D10**, tầng G, gần thang máy) và nút **Xem ô G-D10** |
| Từ chỗ tôi tới bãi A mất bao lâu? (bật định vị) | Thời gian, quãng đường từ ETA của BE; BE chưa có khoá Goong thì ghi "ước tính" |
| Gửi ô tô ở bãi A 3 tiếng bao nhiêu tiền? | 45.000đ (30.000đ cho 90 phút đầu + 90 phút × 10.000đ/giờ, tính theo từng 15 phút) |
| Bảng giá bãi B thế nào? / So sánh giá các bãi | Bảng giá thật từ trang quản trị (tab Bảng giá); so sánh phí 2 tiếng của các bãi. Bãi chưa có bảng giá thì Navi nói rõ |
| Bãi B có sạc xe điện không? | Số ô sạc và số ô sạc còn trống, kèm một ô sạc gợi ý |
| Bãi nào gần đây còn chỗ? (bật định vị) | Các bãi gần bạn nhất, kèm khoảng cách và nút **Chỉ đường** |
| Xe của tôi có những xe nào? | Xe bạn đã thêm ở trang http://localhost:5173/vehicles (admin mới tạo thì chưa có xe) |
| Đặt chỗ / Xe tôi đang đỗ ở đâu / Số dư tài khoản | *"Xin lỗi bạn nhé, phần … mình chưa hỗ trợ được vì hệ thống đang hoàn thiện tính năng này…"* |

> **Navi chỉ dùng dữ liệu thật.** Hiện BE có API cho: hồ sơ, xe, **bãi đỗ** (vị trí, giờ mở cửa, số chỗ, bảng giá; số chỗ từng tầng, thời gian đi tới bãi). Câu nào chưa có API (đặt chỗ, tìm xe đang đỗ, tài khoản…) thì Navi nói "chưa hỗ trợ": **đúng như thiết kế, không phải lỗi**. Admin tạo thêm bãi thì Navi biết ngay (chậm nhất 15 giây); bãi chưa có sơ đồ ô thì Navi nói "chưa rõ số chỗ trống".

### Nút "Chỗ tối ưu (AI)" trên trang bãi (2D và 3D)

Ở trang bãi (http://localhost:5173/lots/lot-central hoặc http://localhost:5173/lots/lot-outdoor), bấm **Chỗ tối ưu (AI)**: chat Navi mở ra và tự hỏi *"Gợi ý chỗ đỗ tối ưu cho mình ở <tên bãi>"*. Navi chọn ô từ **dữ liệu ô trống thật của BE** và trả lời kèm lý do trong vài giây (không cần model):

- chỉ chọn ô **thường** đang trống; tài khoản có **xe điện** thì ưu tiên ô có trụ sạc; không bao giờ chọn ô VIP, khuyết tật, vé tháng;
- thứ tự: gần thang máy → tầng thấp → khu và số ô nhỏ;
- **2D**: bản đồ chuyển sang tầng của ô, Navi đi từ lối vào tới ô; **3D**: camera bay tới ô;
- gõ trong chat (ở bất kỳ trang nào) *"gợi ý chỗ đỗ ở bãi …"* cũng được; ngoài trang bãi thì bấm nút **Xem ô …** trong chat để mở bản đồ.

Bãi chưa có sơ đồ ô thì Navi nói chưa chỉ được ô cụ thể.

---

## 7. Tắt khi xong

```powershell
cd D:\SmartParking\smart-parking-ai
docker compose stop

cd D:\SmartParking\smart-parking-backend
docker compose stop
```

- Cửa sổ `npm run dev`: bấm Ctrl+C.
- Thoát Docker Desktop: chuột phải icon cá voi ở khay hệ thống → *Quit Docker Desktop*.
- Giải phóng RAM của Docker: `wsl --shutdown`.

Không cần làm gì với model Kaggle: không ai hỏi trong 60 phút thì nó tự tắt.

Lần sau chạy lại: mở Docker Desktop, chạy lại lệnh ở 3.2, 4.2 (bỏ `--build` cho nhanh nếu không kéo code mới) và `npm run dev`.

---

## 8. Lỗi thường gặp

| Hiện tượng | Nguyên nhân | Cách xử lý |
|---|---|---|
| `docker` báo *cannot connect to the Docker daemon* | Docker Desktop chưa mở / chưa chạy xong | Mở Docker Desktop, chờ *Engine running* |
| `facility-info` / `parking-lots` trả **502** | Bản BE cũ chưa sửa cổng Parking / Vehicle trong Docker | `git pull` trong `smart-parking-backend`, chạy lại 3.2 |
| `port is already allocated` (5001, 5002, 8080, 6379…) | Có thứ khác đang giữ cổng: vision của repo AI, BE chạy `dotnet run`, Redis cũ… | Tắt thứ đó. Xem ai giữ cổng: `netstat -ano \| findstr :5001` |
| Chat báo *Navi chưa kết nối được tới máy chủ trợ lý* ngay lập tức | assistant (5006) hoặc Gateway (8080) chưa chạy | Kiểm tra lại 3.3 và 4.3 |
| Navi trả lời *đang khởi động* mãi | Model Kaggle chưa bật xong | Chờ 5 phút. Quá 15 phút → xem link `/status` ở 4.3 và báo Lộc |
| Navi trả lời có nhãn *chế độ dự phòng*, hoặc log có `401` | Sai `LLM_API_KEY` | Kiểm tra lại khoá trong `smart-parking-ai\.env` (không có dấu cách thừa), rồi chạy lại 4.2 |
| Đã đăng nhập mà Navi vẫn coi là khách, không thấy xe | `JWT_SIGNING_KEY` khác `JWT_SECRET` của BE | Sửa theo 4.1, rồi chạy lại 4.2 |
| Navi nói *"chưa rõ số chỗ trống"* | Parking service không chạy hoặc lỗi | `docker ps` xem `parking-service` có `Up` không; kiểm tra 3.3 |
| Hỏi "xe của tôi" thì Navi báo *hệ thống đang gặp sự cố* | Vehicle service không nhận request | `docker ps` xem `vehicle-service` có `Up` không; `git pull` BE rồi chạy lại 3.2 |
| Đang chat thì bị đưa về trang đăng nhập (`/login?reason=…`) | Phiên đăng nhập hết hạn và không làm mới được (access token sống 60 phút, `JWT_EXPIRY_MINUTES`) | Đăng nhập lại. Bị liên tục → kiểm tra `JWT_SIGNING_KEY` (4.1) và đồng hồ máy |
| Không đăng nhập được admin | `ADMIN_PASSWORD` đổi sau lần chạy đầu (tài khoản đã được tạo bằng mật khẩu cũ) | Dùng mật khẩu đã đặt lúc chạy lần đầu, hoặc hỏi BE cách đặt lại |
| Navi hỏi lại *"Bạn muốn đặt chỗ hay chỉ đường?"* | Thói quen của model; đặt chỗ chưa có API | Bình thường. Chọn chỉ đường |

Xem log khi cần báo lỗi cho Khôi:

```powershell
cd D:\SmartParking\smart-parking-ai;      docker compose logs assistant --tail 50     # AI
cd D:\SmartParking\smart-parking-backend; docker compose logs api-gateway --tail 50   # Gateway
```

---

## 9. Kéo code mới

```powershell
cd D:\SmartParking\smart-parking-backend;  git pull
cd D:\SmartParking\smart-parking-ai;       git pull
cd D:\SmartParking\smart-parking-frontend; git pull; npm install
```

Sau đó chạy lại 3.2 và 4.2 **có `--build`** để Docker dựng lại bản mới.

---

Tài liệu sâu hơn (cách AI hoạt động, chạy không cần Docker, cấu hình chi tiết): `docs/HUONG_DAN_AI.md`. Hỏi về AI: Khôi (trợ lý Navi), Lộc (model trên Kaggle, vision).
