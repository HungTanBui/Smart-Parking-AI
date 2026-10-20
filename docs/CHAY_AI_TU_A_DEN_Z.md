# Chạy Navi (trợ lý AI) từ A tới Z

Hướng dẫn cho thành viên team chưa từng chạy AI. Làm lần lượt từ trên xuống, mỗi bước có cách **kiểm tra** xem đã đúng chưa.
Mọi lệnh chạy trong **PowerShell** trên Windows.

> Cập nhật 20/10/2026. Model AI giờ chạy trên **GPU Kaggle trên mạng**: máy bạn **không cần** cài Ollama, không cần tải model 4 GB.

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

git clone -b feature/assistant-gateway https://git.fsoft-academy.edu.vn/hcm26-cpl-net-07/team-01/smart-parking-backend.git
git clone -b features/Implementation_NaviAssistant https://git.fsoft-academy.edu.vn/hcm26-cpl-net-07/team-01/smart-parking-frontend.git
git clone -b features/Implementation_Sprint3 https://git.fsoft-academy.edu.vn/hcm26-cpl-net-07/team-01/smart-parking-ai.git
```

> **Nhánh:** BE và FE đang dùng nhánh của Khôi vì MR !8 (BE) và !9 (FE) **chưa merge** vào Sprint3.
> Khi 2 MR đó đã merge, đổi cả hai sang `features/Implementation_Sprint3`: `git switch features/Implementation_Sprint3`.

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

Để nguyên giá trị mặc định là chạy được. Mail, Google, Supabase chỉ cần khi thử đăng ký, đăng nhập Google hay ảnh xe: hỏi BE (Tấn Hưng) nếu cần.

### 3.2 Sửa tạm cổng Parking và Vehicle

Hiện tại trong Docker, **Parking** nghe nhầm cổng 8080 và **Vehicle** chỉ nghe `localhost`, nên Gateway gọi không tới (lỗi 502). Chờ BE sửa, mình dùng một file vá tạm **đặt ngoài repo** để khỏi lỡ commit.

Tạo file `D:\SmartParking\be-ports.yml` với nội dung:

```yaml
services:
  parking-service:
    environment:
      - ASPNETCORE_HTTP_PORTS=5002
  vehicle-service:
    environment:
      - Kestrel__Endpoints__Http__Url=http://+:5003
      - Kestrel__Endpoints__gRpc__Url=http://+:5103
```

### 3.3 Chạy

```powershell
cd D:\SmartParking\smart-parking-backend
docker compose -f docker-compose.yml -f ..\be-ports.yml up -d --build
```

Lần đầu build mất khoảng 5–10 phút. Các lần sau nhanh hơn.

### 3.4 Kiểm tra

Đợi khoảng 30 giây cho SQL Server khởi động xong, rồi mở trình duyệt:

| Mở | Phải thấy |
|---|---|
| http://localhost:8080/health | `{"status":"Healthy","service":"ApiGateway"}` |
| http://localhost:8080/api/v1/slots/facility-info | JSON có `"name":"Bãi xe Nguyễn Huệ"` và `availableSlots` |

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
| `JWT_SIGNING_KEY=` | **giống hệt** `JWT_SECRET` trong `smart-parking-backend\.env`. Nếu bên BE để trống thì lấy giá trị mặc định ở dòng `JwtSettings__Secret=${JWT_SECRET:-…}` trong `smart-parking-backend\docker-compose.yml` (phần sau dấu `:-`, bỏ dấu `}` cuối) |

> Thiếu hoặc sai `JWT_SIGNING_KEY` thì vẫn chat được, nhưng Navi coi ai cũng là khách: không biết tên, không thấy xe của bạn.

Các dòng khác giữ nguyên. `LOCAL_LLM_BASE_URL` đã trỏ sẵn lên GPU Kaggle.

### 4.2 Chạy

```powershell
docker compose up -d --build --no-deps assistant
```

- `--no-deps`: **bắt buộc**. Thiếu nó Docker sẽ tải thêm Ollama (vài GB) và Piper, những thứ không cần khi dùng model trên mạng.
- **Đừng** chạy `vision` khi đang chạy BE: vision dùng cổng 5001, trùng Identity.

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

1. Mở http://localhost:5173 và **đăng nhập** bằng tài khoản admin có sẵn: email `admin@gmail.com`, mật khẩu là `DefaultAdmin:Password` trong `smart-parking-backend\src\Services\Identity\SmartParking.Identity.API\appsettings.json`.
2. Vào trang bãi xe: http://localhost:5173/lots/lot-central (trang chủ cũng có Navi, nhưng phải đăng nhập Navi mới biết bạn là ai).
3. Bấm vào Navi ở góc màn hình và gõ câu hỏi.

**Câu đầu tiên trong ngày** thường nhận được *"Trợ lý AI đang khởi động (khoảng 5–10 phút)…"*. Đó là model trên Kaggle đang bật. Chờ khoảng 5 phút rồi hỏi lại. Sau đó mỗi câu mất khoảng 3–15 giây.

### Hỏi thử

| Câu hỏi | Navi trả lời đúng là |
|---|---|
| Bãi Nguyễn Huệ còn chỗ không? | Số chỗ trống thật, từng tầng (lấy từ Parking service) |
| Gửi ô tô ở bãi Nguyễn Huệ 3 tiếng bao nhiêu tiền? | Khoảng 50.000đ |
| Tìm bãi gần chợ Bến Thành | Bãi xe Nguyễn Huệ, cách khoảng 0,6 km, có nút **Chỉ đường** |
| Xe của tôi có những xe nào? | Xe bạn đã thêm ở trang http://localhost:5173/vehicles (admin mới tạo thì chưa có xe) |
| Đặt chỗ / Xe tôi đang đỗ ở đâu / Số dư tài khoản | *"Xin lỗi bạn nhé, phần … mình chưa hỗ trợ được vì hệ thống đang hoàn thiện tính năng này…"* |

> **Navi chỉ dùng dữ liệu thật.** Hiện BE mới có API cho: hồ sơ, xe, chỗ trống của **Bãi xe Nguyễn Huệ**. Câu nào chưa có API thì Navi nói "chưa hỗ trợ": **đúng như thiết kế, không phải lỗi**. BE thêm API nào thì Navi biết thêm phần đó.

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

Không cần làm gì với model Kaggle: không ai hỏi trong 30 phút thì nó tự tắt.

Lần sau chạy lại: mở Docker Desktop, chạy lại lệnh ở 3.3, 4.2 (bỏ `--build` cho nhanh nếu không kéo code mới) và `npm run dev`.

---

## 8. Lỗi thường gặp

| Hiện tượng | Nguyên nhân | Cách xử lý |
|---|---|---|
| `docker` báo *cannot connect to the Docker daemon* | Docker Desktop chưa mở / chưa chạy xong | Mở Docker Desktop, chờ *Engine running* |
| `facility-info` trả **502** | Thiếu file vá cổng ở 3.2 | Chạy lại 3.3 đúng lệnh có `-f ..\be-ports.yml` |
| `port is already allocated` (5001, 5002, 8080, 6379…) | Có thứ khác đang giữ cổng: vision của repo AI, BE chạy `dotnet run`, Redis cũ… | Tắt thứ đó. Xem ai giữ cổng: `netstat -ano \| findstr :5001` |
| Chat báo *Navi chưa kết nối được tới máy chủ trợ lý* ngay lập tức | assistant (5006) hoặc Gateway (8080) chưa chạy | Kiểm tra lại 3.4 và 4.3 |
| Navi trả lời *đang khởi động* mãi | Model Kaggle chưa bật xong | Chờ 5 phút. Quá 15 phút → xem link `/status` ở 4.3 và báo Lộc |
| Navi trả lời có nhãn *chế độ dự phòng*, hoặc log có `401` | Sai `LLM_API_KEY` | Kiểm tra lại khoá trong `smart-parking-ai\.env` (không có dấu cách thừa), rồi chạy lại 4.2 |
| Đã đăng nhập mà Navi vẫn coi là khách, không thấy xe | `JWT_SIGNING_KEY` khác `JWT_SECRET` của BE | Sửa theo 4.1, rồi chạy lại 4.2 |
| Navi nói *"chưa rõ số chỗ trống"* | Parking service không chạy hoặc lỗi | `docker ps` xem `parking-service` có `Up` không; kiểm tra 3.4 |
| Hỏi "xe của tôi" thì Navi báo *hệ thống đang gặp sự cố* | Vehicle service không nhận request | Kiểm tra file vá ở 3.2 |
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

Sau đó chạy lại 3.3 và 4.2 **có `--build`** để Docker dựng lại bản mới.

---

Tài liệu sâu hơn (cách AI hoạt động, chạy không cần Docker, cấu hình chi tiết): `docs/HUONG_DAN_AI.md`. Hỏi về AI: Khôi (trợ lý Navi), Lộc (model trên Kaggle, vision).
