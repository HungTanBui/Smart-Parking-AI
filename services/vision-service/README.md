# vision-service – Nhận diện biển số xe Việt Nam, ô đỗ & quét mặt chấm công

Python · FastAPI · YOLOv8 (phát hiện xe & vùng biển, train lại trên dataset biển VN) · model đọc chữ riêng cho biển VN
(CTC) · tất cả chạy bằng **ONNX Runtime** – không cần PyTorch lúc chạy. Clean Architecture, cùng nguyên tắc với
assistant-service – xem [docs/architecture.md](../../docs/architecture.md).

```
services/vision-service/
├── app/
│   ├── domain/            # luật biển số VN, ô đỗ (có xe / đỗ sai chỗ), quét mặt – chỉ thư viện chuẩn
│   ├── application/       # use case RecognizePlate, AnalyzeSpots, EnrollFace, VerifyFace + cổng (VehicleDetector...)
│   ├── infrastructure/    # detection/ (YOLO ONNX | Ultralytics), ocr/ (CRNN ONNX | EasyOCR), face/ (YuNet + SFace), imaging/
│   ├── api/               # FastAPI: route, schema, API key, giới hạn kích thước, xử lý lỗi
│   ├── core/              # cấu hình từ biến môi trường
│   └── main.py            # composition root – nơi duy nhất nạp model
├── models/                # *.onnx (chạy service) + *.pt (train / so sánh)
├── eval/                  # run_eval (độ chính xác), benchmark (tốc độ), spots_pklot (ô đỗ), results/
├── dataset/               # công cụ xây dataset biển số – xem dataset/README.md
├── training/              # train model đọc chữ (plate_ocr/, chạy máy hoặc Kaggle), xuất ONNX, notebook Kaggle
├── tests/                 # pytest: luật, use case (bản giả), API, kiến trúc, dataset, integration (model thật)
├── data/                  # dataset + dữ liệu cũ (dữ liệu cá nhân – KHÔNG commit)
├── requirements.txt       # chạy service (ONNX Runtime, OpenCV, FastAPI) – cũng là thứ cài trong Docker
├── requirements-ml.txt    # + PyTorch, Ultralytics, EasyOCR: train, xuất ONNX, chạy bản cũ
├── requirements-dev.txt   # + pytest
└── Dockerfile
```

## Chạy

```powershell
cd services/vision-service
python -m venv .venv; .venv\Scripts\pip install -r requirements.txt     # chỉ chạy service (~250 MB, không PyTorch)
$env:VISION_API_KEY = "<khoá dùng chung với Backend>"     # bỏ trống = không kiểm tra (chỉ dùng trên máy dev)
.venv\Scripts\python -m app.main                           # http://localhost:5005/docs

# phát triển / train / chạy test đầy đủ
.venv\Scripts\pip install -r requirements-dev.txt --extra-index-url https://download.pytorch.org/whl/cpu
.venv\Scripts\python -m pytest                             # unit + integration (integration tự bỏ qua khi thiếu model)
.venv\Scripts\python -m eval.run_eval --split test         # độ chính xác trên test set 325 ảnh (cần data/dataset)
.venv\Scripts\python -m eval.benchmark                     # thời gian / ảnh trên CPU
```

Độ phủ test và SonarQube (Windows):

- `test-coverage.bat [python]`: chạy pytest + coverage (app, dataset, eval; ngưỡng 90%), tạo `CoverageReport/index.html`, `coverage.xml`
  và `test-results/junit-vision.xml`. Python mặc định: `.venv` của service, rồi `D:\smart-parking\venv`, rồi `python` trên PATH.
- `sonar-scan.bat [token] [python]`: chạy `test-coverage.bat` rồi gửi lên SonarQube (project `SmartParkingAI-Vision`, cấu hình ở
  `sonar-project.properties`). Dùng `sonar-scanner` nếu có trên PATH, không thì image Docker `sonarsource/sonar-scanner-cli`.
  Chưa có server: `docker compose -f docker-compose.sonarqube.yml up -d` ở thư mục gốc repo → http://localhost:9000.
- CI (`vision:test`) cũng đo coverage và hiện % trên MR.

Docker: `docker compose up -d --build vision` ở thư mục gốc repo (image chỉ chứa `app/` + model ONNX, có
HEALTHCHECK, chạy user thường). Đã chạy thử (Docker Desktop 29.8, WSL2): image **723 MB** (gồm model kiểu thân xe), container healthy,
14 ảnh `eval/` gửi qua HTTP → đọc đúng 14 (OCR v3), sai-mà-chấp-nhận 0, p50 ~175 ms / request (kể cả mã hoá base64 + mạng).

| Biến môi trường | Mặc định | |
|---|---|---|
| `VISION_API_KEY` | (trống) | Bắt buộc header `X-Api-Key` khi có giá trị |
| `VISION_RUNTIME` | `auto` | `onnx` (nhanh, không PyTorch) / `torch` (Ultralytics); auto = onnx nếu có file `.onnx` |
| `VISION_OCR_ENGINE` | `auto` | `crnn` (model đọc chữ biển VN) / `easyocr`; auto = crnn nếu có `models/plate_ocr_crnn.onnx` |
| `VISION_AUTO_ACCEPT_CONFIDENCE` | `0.90` | SRS: chỉ tự động chấp nhận khi độ tin cậy > 90 % |
| `VISION_SPOT_IMGSZ`, `VISION_SPOT_CONF` | `1280`, `0.10` | YOLO cho camera khu đỗ (xe nhỏ, nhìn từ trên cao) |
| `VISION_DEVICE` | `auto` | `cpu` / `cuda` (chỉ với `torch`) |
| `VISION_MAX_UPLOAD_MB` | `8` | Ảnh lớn hơn → 413 |
| `VISION_CORS_ORIGINS` | `http://localhost:5173` | Phân tách bằng dấu phẩy |
| `VISION_PORT` | `5005` | Cổng backend (Session / Parking / Vehicle) gọi tới; 5001 là Identity |
| `VISION_VEHICLE_MODEL`, `VISION_PLATE_MODEL`, `VISION_OCR_MODEL` | `models/...` | Đổi model không cần sửa code |
| `VISION_FACE_DETECTOR_MODEL`, `VISION_FACE_RECOGNIZER_MODEL` | `models/face_*.onnx` | Thiếu file → không mở API `/faces` |
| `VISION_FACE_MATCH_THRESHOLD` | `0.363` | Cosine ≥ ngưỡng → cùng người (ngưỡng OpenCV công bố cho SFace) |
| `VISION_FACE_MIN_YAW_SPREAD` | `0.15` | Kiểm tra người thật: đầu phải quay ít nhất chừng này giữa các khung hình |

## API (Swagger `/docs`, tài liệu API Design ở repo documents `SPS_BackEnd/Sprint3/Vision`; hợp đồng `contracts/vision-api.json`)

`POST /api/v1/plates/recognize` – body `{"image": "<base64 hoặc data URL>"}`, khuôn response giống assistant:

`data` có 6 trường: `plate` (biển đọc được, `null` nếu không đọc được), `confidence` (độ tin cậy trung bình của các
ký tự, 0..1; `0` khi không đọc được), `autoAccepted`, `vehicleType`
(`Car` / `Motorbike` / `Truck` / `Bus` / `Unknown`), `bodyType` (`Sedan` / `SUV` / `Hatchback` / `Pickup` / `Van`, chỉ
xe con) và `croppedImage` (ảnh biển cắt ra, JPEG data URL). Ảnh xử lý được luôn trả **200**:

| Kết quả | HTTP | `success` | `data.autoAccepted` | `errorCode` | Gợi ý xử lý ở cổng |
|---|---|---|---|---|---|
| Đọc chắc chắn (≥ 90 %) | 200 | true | true | – | Backend kiểm tra đặt chỗ / phiên gửi xe rồi mới mở barrier |
| Đọc được nhưng chưa chắc | 200 | true | false | `LOW_CONFIDENCE` | Hiện `plate` + `croppedImage` cho nhân viên xác nhận / sửa |
| Ảnh có ≥ 2 biển rõ, khác số | 200 | true | false | `MULTIPLE_PLATES` | Không biết xe nào ở cổng: nhân viên xác nhận `plate` |
| Thấy xe, không đọc được biển | 200 | true | false | `PLATE_NOT_READ` | `plate = null`, nhân viên nhập tay |
| Ảnh hỏng / sai JSON / sai khoá / quá lớn / lỗi server | 400 / 400 / 401 / 413 / 500 | false | (`data = null`) | `INVALID_IMAGE` / `INVALID_REQUEST` / `UNAUTHORIZED` / `IMAGE_TOO_LARGE` / `INTERNAL_ERROR` | |

Camera cổng: gửi một khung ~0,5 s/lần cho tới khi `autoAccepted = true` (hoặc hết thời gian → nhân viên xử lý).

Mỗi ảnh trả **1 biển**: biển YOLO thấy rõ nhất có nằm trên một chiếc xe. Nếu ảnh còn biển khác to ≥ 50 % biển đó, đọc
chắc ra một biển VN hợp lệ **khác số** → `MULTIPLE_PLATES` (xe phía sau ở cổng có biển nhỏ hơn hẳn nên không bị tính; khung
"biển" nhầm của YOLO như lưới tản nhiệt / mã QR đọc không ra biển nên cũng không tính). Trên 2 bộ 1.000 biển VNLP mới
(không trùng nhau, không có trong dataset) luật này không chặn nhầm ảnh nào.

## Ô đỗ: có xe / đỗ sai chỗ – `POST /api/v1/spots/analyze`

Ảnh camera khu đỗ + danh sách ô (đa giác trên ảnh, biển số đang được gán, loại xe được phép) → từng ô: có xe không,
loại xe (`Car` / `Motorbike` / `Truck` / `Bus`), biển đọc được, và trạng thái:

| `status` | Ý nghĩa | `needsReview` |
|---|---|---|
| `Empty` / `ReservedEmpty` | Ô trống (chưa / đã có người đặt) | false |
| `Ok` | Có xe, đúng biển đã đặt (hoặc ô tự do, đúng loại xe) | false |
| `WrongVehicle` | Đọc **chắc chắn** biển khác biển đã đặt → đỗ sai chỗ | true |
| `WrongType` | Loại xe không được phép ở ô (xe tải ở ô ô tô con...) | true |
| `Unexpected` | Xe đỗ ở ô chỉ dành cho người đặt trước nhưng chưa ai đặt | true |
| `Unverified` | Có xe ở ô đã đặt nhưng chưa đọc chắc biển → nhân viên kiểm tra | true |

```json
{ "image": "<base64>", "spots": [ { "spotId": "B2-07", "polygon": [[412,300],[520,298],[530,410],[405,415]],
  "expectedPlate": "51F-888.38", "allowedVehicleTypes": ["Car"], "reservedOnly": false } ] }
```

AI **chỉ cảnh báo** (SRS: AI không tự thu tiền / cấp quyền) – Backend quyết định xử lý. Không chắc chắn thì trả
`Unverified`, không kết luận đỗ sai. Ô chưa gán biển thì không đọc biển (nhanh hơn).

Xe chiếm ô khi khung xe phủ ≥ 35 % diện tích ô hoặc điểm chạm đất của xe nằm trong ô; mỗi xe tối đa 1 ô. Camera khu
đỗ nhìn từ trên cao (xe nhỏ) → YOLO chạy ảnh 1280 px, ngưỡng 0,10 (`VISION_SPOT_IMGSZ`, `VISION_SPOT_CONF`).

**Độ chính xác phát hiện ô có xe** trên [PKLot](https://web.inf.ufpr.br/vri/databases/parking-lot-database/)
(CC BY 4.0; 135 ảnh nắng / mây / mưa của 3 bãi, chụp vào các ngày KHÁC phần dùng để chỉnh ngưỡng) –
`python -m eval.spots_pklot --root <PKLot/PKLot> --images 15`:

| Bãi | Ô | Đúng | Bắt được ô có xe | Báo có xe đúng |
|---|---:|---:|---:|---:|
| UFPR04 | 1.119 | 99,6 % | 99,6 % | 99,6 % |
| UFPR05 | 1.782 | 99,4 % | 99,2 % | 99,9 % |
| PUCPR (camera rất cao, ~100 ô / ảnh) | 4.401 | 88,6 % | 80,7 % | 97,4 % |
| **Tất cả** | **7.302** | **92,9 %** (SRS: > 85 %) | 88,2 % | 98,5 % |

Lỗi chủ yếu là bỏ sót xe nhỏ ở hàng xa nhất của PUCPR → camera thật nên đặt sao cho mỗi ô cao ≥ 40 px trên ảnh.

### Kiểu thân ô tô (`bodyType`: Sedan / SUV / Hatchback / Pickup / Van)

YOLO COCO chỉ phân biệt Car / Motorbike / Truck / Bus. Ô tô con được phân loại thêm kiểu thân bằng MobileNetV3-Large
ONNX (`models/vehicle_body_type.onnx`, 17 MB, ~10 ms / xe trên CPU), có trong kết quả `/plates/recognize` và
`/spots/analyze`; `null` khi không phải ô tô con, model không chắc (< 0,5) hoặc thiếu file model. Chỉ để hiển thị /
thống kê – **không dùng để chặn xe**. Coupe gộp vào Sedan, wagon vào Hatchback, MPV vào Van (camera cổng chỉ thấy đầu /
đuôi xe nên không phân biệt được).

Train (`training/body_type/train.py`, Kaggle GPU ~30 phút): [Stanford Cars](https://ai.stanford.edu/~jkrause/cars/car_dataset.html)
(16 nghìn ảnh, chỉ dùng cho nghiên cứu / học tập; kiểu thân lấy từ tên mẫu xe) + 67 xe VN cắt từ tập train của dataset,
nhãn gán bằng mắt (`data/dataset/body_types.csv`).

| | Chỉ Stanford Cars | **+ 67 xe VN** |
|---|---|---|
| Test Stanford Cars (8 nghìn ảnh) | 95,5–95,8 % | 95,8 % |
| **34 xe VN** (camera cổng, tập test, `python -m eval.body_type`) | 62–74 % | **94 %** (32/34) |

Còn yếu: MPV (Innova, Xpander) nhìn từ đuôi dễ thành Hatchback / SUV (đúng 1/3); ảnh chụp thẳng đầu xe trong `eval/`
đúng 9/14 (Santa Fe → Sedan, VinFast Lux A lẫn Sedan / SUV). Thêm ảnh xe VN (nhất là MPV, chụp thẳng đầu xe) vào
`body_types.csv` rồi train lại để cải thiện.

## Quét mặt chấm công – `POST /api/v1/faces/enroll`, `POST /api/v1/faces/verify`

Nhân viên đăng ký khuôn mặt một lần, sau đó mỗi lần vào / ra ca chụp selfie để xác minh. Model của
[OpenCV Zoo](https://github.com/opencv/opencv_zoo) chạy qua `cv2` (không thêm thư viện):
**YuNet** 2023mar (tìm mặt + 5 điểm mốc, 0,2 MB, MIT) và **SFace** 2021dec (vector 128 chiều, 37 MB, Apache 2.0).

- **Đăng ký** (`/enroll`): **2–6 khung hình chụp liền một lượt** – 1–3 khung nhìn thẳng, sau đó quay đầu (theo
  `challenge` nếu Backend gửi: `turnLeft` / `turnRight`, bên trái/phải của chính người đó, ảnh **không lật gương**) →
  `template` (chuỗi `sface-2021dec.` + base64). Bắt buộc qua kiểm tra người thật như lúc xác minh → ảnh in / ảnh trên
  màn hình bị từ chối với `LIVENESS_FAILED`. Mỗi ảnh phải có đúng một mặt đủ to (≥ 80 px), đủ nét, đủ sáng; các ảnh phải
  cùng một người. Mẫu (`template`) chỉ tạo từ các khung nhìn thẳng; `imageCount` = số khung dùng làm mẫu. Lỗi vẫn là
  **400** với lý do trong `errorCode` (`FACE_NOT_FOUND`, `FACE_NOT_FRONTAL`, `FACE_INCONSISTENT`, `LIVENESS_FAILED`, ...)
  và số thứ tự ảnh trong `message`.
- **Xác minh** (`/verify`): `template` + 1–5 khung hình → `matched`, `score` (cosine), `threshold`. Gửi **2–5 khung
  hình chụp khi nhân viên quay đầu** thì kiểm tra thêm người thật (`livenessPassed`); Backend có thể yêu cầu hướng quay
  (`challenge`: `turnLeft` / `turnRight`, theo bên trái / phải của chính người đó, ảnh **không lật gương**). Mọi ảnh xử
  lý được đều trả **200**, không khớp thì `matched = false` + `errorCode` (`FACE_MISMATCH`, `LIVENESS_FAILED`,
  `FACE_NOT_FOUND`...). `TEMPLATE_INVALID` (400) = mẫu hỏng hoặc của model khác → đăng ký lại.
- **Không lưu gì**: service không giữ ảnh hay mẫu và không ghi chúng vào log. Mẫu khuôn mặt là dữ liệu sinh trắc học
  (Nghị định 13/2023: dữ liệu cá nhân nhạy cảm) → Backend lưu **mã hoá**, chỉ khi nhân viên **đồng ý**, xoá khi nhân
  viên nghỉ việc; AI chỉ trả kết quả, Backend quyết định ghi nhận chấm công hay chuyển quản lý duyệt.
- **Ai được đăng ký:** API chỉ biết các khung hình là cùng một người thật, không biết người đó là ai → Backend phải để
  mẫu mới ở trạng thái **chờ quản lý duyệt** (quản lý xem ảnh lúc đăng ký và nhận mặt nhân viên), đăng ký lại cũng
  phải duyệt lại; chưa duyệt thì không dùng để chấm công.

Kiểm tra người thật dựa vào 5 điểm mốc: người thật quay đầu thì chóp mũi lệch so với hai mắt, còn ảnh in / ảnh trên
màn hình là mặt phẳng nên nghiêng qua lại tỉ lệ này gần như không đổi. Để điểm mốc ổn định, mặt được tìm lại lần hai
trên vùng cắt quanh mặt ở độ phân giải gốc (cùng khuôn mặt, ảnh to gấp đôi: lệch < 0,03; ảnh phẳng nghiêng ±30 %:
dao động 0,09 < ngưỡng 0,15). **Giới hạn:** ngưỡng mới chỉnh trên rất ít ảnh – cần đo thêm bằng selfie thật của nhóm
(nhìn thẳng / quay trái / quay phải / giơ ảnh in / giơ điện thoại); không chặn được video quay sẵn → vẫn cần geofence và
quản lý duyệt. Muốn chặt hơn: thêm model chống giả mạo riêng (ví dụ MiniFASNet).

## Đọc cà vẹt – `POST /api/v1/registrations/read`

Form "Thêm xe": ảnh giấy đăng ký xe → đúng **4 trường** `plate`, `brand`, `modelCode` (Số loại), `color` (Màu sơn).
Tên chủ xe, địa chỉ, số máy, số khung là dữ liệu cá nhân: không đọc, không trả, không ghi log, không lưu (log chỉ ghi
số trường đọc được và thời gian).

- **Engine** `VISION_DOC_OCR_ENGINE=auto|rapidocr|easyocr|none`: auto = RapidOCR (PP-OCR chạy ONNX Runtime, model nằm
  sẵn trong gói `rapidocr`, không tải thêm) nếu đã cài, không thì EasyOCR (cần PyTorch + model trong
  `VISION_DOC_OCR_MODEL_DIR`).
- **Cách đọc** (`app/domain/registration.py`, không phụ thuộc engine): nhãn song ngữ, phần tiếng Anh trong ngoặc là
  mỏ neo – "Nhãn hiệu(Brand)", "Số loại(Model code)", "Màu sơn(Color)", "Biển số đăng ký (N° plate)" – so khớp mờ để
  chịu lỗi OCR; giá trị là chữ bên phải nhãn trên cùng dòng (dừng ở nhãn kế tiếp / ô có dạng "(...):"), biển số là chữ
  in to bên dưới nhãn (kiểm bằng `parse_plate`). Nhãn hiệu gắn về danh sách hãng bán ở VN; màu gắn về từ vựng màu
  tiếng Việt (kể cả khi OCR rơi nguyên âm có dấu: "Bc" → Bạc, cần xem lại). Số loại và biển số được đọc lại trên vùng
  cắt (chỉ bước nhận dạng); hai lần đọc khác nhau → `needsReview`.
- **Không bịa**: không đọc được → `null` + `needsReview`; biển ghép ra khác seri in trước dấu "-" (biển xe máy thiếu số
  "59H2-204.8" ghép thành "59H-220.48") → `needsReview`; ảnh không có trường nào (mẫu trắng, không phải cà vẹt) → 400
  `REGISTRATION_UNREADABLE`.
- **Thử**: ảnh thật để ngoài repo (dữ liệu cá nhân), `VISION_REGISTRATION_SAMPLES=<thư mục có labels.csv>` rồi
  `pytest tests/test_integration_registration.py`. Ảnh giả có nhãn: `python -m training.registration.synth --out <dir>
  --count 300` (xem `training/registration/README.md`).

Kết quả (CPU, RapidOCR; `python -m training.registration.eval_registration`, 300 ảnh giả seed 7 – nhiều mã nhà máy
khó, 10 % ảnh xoay – + 7 ảnh thật):

| Trường | Đọc đúng | Đúng nhưng vẫn gắn `needsReview` | Sai mà KHÔNG gắn `needsReview` |
|---|---|---|---|
| Biển số | 301/302 | 0 | 0 |
| Nhãn hiệu | 304/305 | 0 | 0 |
| Số loại | 284/305 | 21 (7 %) – trước đây 166 (59 %) | 0 – trước đây 7 |
| Màu sơn | 289/305 | 5 (2 %) – trước đây 26 | 0 |

Thời gian p50 ~2,7 s, p90 ~5 s / ảnh. Cách giảm cờ thừa: hộp từng ký tự để cắt đúng vùng giá trị; đọc lại vùng trên
3 biến thể ảnh rồi bỏ phiếu (nhãn hiệu / màu: bỏ phiếu theo từ trong từ vựng); bản đọc lại chỉ mất ký tự ở rìa không
tính là bất đồng; chữ nằm dọc (ảnh xoay 90°) thì xoay ảnh; dạng hay nhầm ("CR.V", BMW "ddd1") luôn gắn cờ.

So engine trên cùng ảnh thật: EasyOCR tiếng Anh đọc sai nhiều ký tự ("YAMAHLA", "QKRTTHEA", "Tring Dca") và mất 4–8 s;
RapidOCR đọc được cả chữ có dấu ("Tráng Đen") và nhanh hơn. Phóng ảnh 550–800 px lên ×2 làm RapidOCR đọc kém hơn
("Bąc" → "Bc") và chậm gấp đôi → chỉ phóng ảnh < 480 px.

## Chất lượng hiện tại (eval/labels.csv, 14 ảnh)

| | python-ai (bản gốc) | vision-service (license_plate_detector.pt) | **+ plate_yolov8n_vn.pt, nới khung 15%** |
|---|---|---|---|
| **Đọc SAI nhưng vẫn tự động chấp nhận** | **5** | **0** | **0** |
| Đọc đúng (kể cả cần xác nhận) | 3 | 3 | **8** |
| Tự động chấp nhận đúng | 3 | 1 | **6** |
| Cần nhân viên xác nhận | 0 | 7 | 4 |
| Không đọc được | 6 | 6 | 4 |
| Thời gian / ảnh (CPU, p50) | ~0,7–1,5 s | ~1,0 s | ~1,7 s |

`plate_yolov8n_vn.pt` = YOLOv8n train lại trên dataset biển VN (3.073 ảnh, xem [dataset/README.md](dataset/README.md),
notebook `training/`). Trên 450 ảnh val: tìm đúng biển **100 %** (model cũ 74,4 %; biển 1 dòng 62 %), khung đúng 99,6 %,
IoU 0,88. Khung model mới ôm sát hơn nên use case nới khung 15% (`PLATE_PADDING`) trước khi OCR – không nới thì OCR mất
ký tự ở mép và có 4 ca sai-mà-chấp-nhận. Đổi lại model cũ: `VISION_PLATE_MODEL=models/license_plate_detector.pt`.

Bộ eval 14 ảnh quá nhỏ: trên **test set 325 ảnh** của dataset (camera thật, không trùng xe với train) model mới đọc
đúng 109/325 (cũ 98), nhưng **vẫn có 18 ca đọc sai mà tự động chấp nhận** (cũ 21) – lỗi nằm ở EasyOCR (sai cả khi tự
tin "high"), biển 2 dòng chỉ đọc đúng 7/105, thời gian > 1 s/ảnh trên CPU. Chi tiết: [dataset/README.md](dataset/README.md).
→ Module 3 train bộ đọc ký tự riêng (dữ liệu: `data/dataset/ocr/`), Module 5 tối ưu tốc độ (ONNX) + bỏ phiếu nhiều frame.
**Chưa dùng để tự động mở barrier** khi chưa có các bước đó.

### Bộ đọc ký tự riêng (Sprint 3) – `models/plate_ocr_crnn.onnx`

CRNN nhỏ (CNN + Conv1D, CTC, 4,2 MB, chạy bằng ONNX Runtime) train trên ảnh cắt biển của dataset (`training/plate_ocr/`,
notebook `training/kaggle_train_plate_ocr.ipynb`, GPU T4 80 epoch ~27 phút). Biển 2 dòng được ghép thành 1 dòng rồi tách lại theo
vị trí ký tự. Dataset thật ~60 % biển tỉnh 36 → model đầu tiên học thuộc tiền tố ("30E-…" đọc thành "36A-…" mà vẫn tự tin);
mỗi epoch trộn thêm cùng số lượng **biển tổng hợp** (`training/plate_ocr/synth.py`, mã tỉnh / seri / số ngẫu nhiên) đã
sửa được. Biển xanh / đỏ chữ trắng: đọc cả ảnh gốc và ảnh đảo màu, giữ cách đọc tự tin hơn.
Chọn bằng `VISION_OCR_ENGINE=auto|crnn|easyocr` (auto = crnn khi có file model).

| Test set 325 ảnh (cả pipeline) | EasyOCR | CRNN v2 | **CRNN v3** |
|---|---|---|---|
| Đọc đúng | 109 | 262 | **300** |
| **Đọc SAI nhưng vẫn tự động chấp nhận** | 18 | 3 | **3** |
| Biển 2 dòng đọc đúng | 7/105 | 87/105 | **87/105** |
| Không đọc được / cần xác nhận | – | 49 / 13 | **19 / 4** |

v3 = sửa 2 nhãn sai trong dataset, biển tổng hợp chỉ dùng mã tỉnh hợp lệ, 80 epoch. Eval 14 ảnh: v2 đúng 10/14 →
**v3 đúng 14/14**, sai-mà-chấp-nhận 0. v2 không đọc được 45 ảnh của cùng một xe 27F-222.27 (camera cổng cũ, miếng dán đỏ
bên trái biển bị đọc thành "5"); v3 đọc được – xe này chỉ có trong tập test nên không phải học thuộc. 3 ca sai còn lại
lệch 1 ký tự (1975→1976, 7880→2880, 19C→79C) → Sprint 5 thêm ngưỡng tự động chấp nhận + bỏ phiếu nhiều khung hình.

**Chọn cách đọc + chặn đọc sai (không train lại).** Soát từng ca lỗi trên val / test / train: phần lớn không nằm ở model mà ở
cách dùng nó.

- Giữa ảnh gốc và ảnh đảo màu, bản đọc tự tin hơn thắng → một bản ngắn vô nghĩa ("22222") thắng bản đọc đủ biển. Giờ xét
  bản nào khớp mẫu biển trước, rồi mới tới độ tin cậy.
- ~5 % biển 1 dòng chụp nghiêng có khung gần vuông nên bị ghép như biển 2 dòng: hàng chữ bị cắt ngang, rơi ký tự mà vẫn
  rất tự tin ("36A-442.83" → "36A-4283"). Khung có tỉ lệ lưng chừng (1,2–2,6) được đọc theo cả 2 cách chia dòng; hai
  cách ra hai biển khác nhau thì chuyển nhân viên xác nhận.
- Ký tự thừa ở mép (tem dán cạnh biển đọc thành "5") mà model không chắc → bỏ, chuyển nhân viên xác nhận.
- Biển nằm ngoài mọi xe (ảnh chụp sát đuôi xe nên không nhận ra chiếc xe, ~1 % ảnh) trước bị bỏ qua, nay vẫn đọc để nhân
  viên có gợi ý nhưng không tự động chấp nhận. Ảnh có nhiều xe: lấy biển rõ nhất thay vì biển của xe rõ nhất.
- Trước khi tự động chấp nhận, đọc lại biển 2 lần với khung cắt hẹp hơn 3 % / 6 %: cách đọc sai-mà-tự-tin đổi theo khung
  cắt, cách đọc đúng thì không.
- Sửa 12 nhãn sai của dataset (2 val, 10 train) lộ ra khi soát – model đọc đúng, nhãn gốc sai.

| Cả pipeline, cùng model v3 | Test 325 ảnh: trước | **sau** | Val 424 ảnh: sau |
|---|---|---|---|
| Đọc đúng | 300 | **319** (98,2 %) | 418 (98,6 %) |
| **Đọc SAI nhưng vẫn tự động chấp nhận** | 3 | **0** | 0 |
| Tự động chấp nhận đúng | 299 | 298 | 399 |
| Biển 2 dòng đọc đúng | 87/105 | 101/105 | 112/115 |
| Không đọc được | 19 | 1 | 0 |

Eval 14 ảnh vẫn 14/14. Lưu ý: các luật trên rút ra từ chính lỗi của val + test (kiểm tra chéo trên 2.527 ảnh train với
pipeline đầy đủ của Sprint 5: đọc đúng 2459 → 2503, 1 ca tệ đi) nên con số còn lạc quan – cần ảnh mới từ camera thật của
bãi để khẳng định. 6 ca test chưa đọc đúng đều là lỗi model (biển nhỏ / mờ, 4/6 là biển 2 dòng) → cần thêm dữ liệu rồi
train lại.

**OCR v5 + model tìm biển v3 (thêm dữ liệu, train lại).** Kiến trúc model và các luật đọc ở trên giữ nguyên.

- Dataset v3 ([dataset/README.md](dataset/README.md)): thêm 6.000 ảnh ô tô VNLP cho train / val, **1.000 biển ô tô VNLP chưa
  từng dùng** làm test mới (`vnlp_test2`) và 4.382 ảnh biển xe máy chụp từ camera cổng (`vnlp_moto`, test riêng
  `vnlp_moto_test` 300 ảnh). Test set giờ 1.625 ảnh (1.328 ảnh ô tô).
- OCR train 100 epoch trên cả ô tô lẫn xe máy (`--synth 0.5`). Bản chỉ train ô tô (`--exclude-sources vnlp_moto,vnlp_moto_test`)
  đọc ô tô **kém hơn** (test ô tô 1.303 so với 1.318) nên giữ bản trộn.
- `plate_yolov8n_vn` train lại trên dataset v3: test 625 ảnh mAP50 0,995, recall 0,997. Biển chỉ cần nằm ≥ 50 % trong khung
  xe (`PLATE_ON_VEHICLE_MIN_OVERLAP`) thay vì nằm trọn – biển xe máy nhìn chéo thò ra ngoài khung xe.

| Ô tô, cả pipeline (cùng model tìm biển v3) | OCR v3 | OCR v4 | **OCR v5** |
|---|---|---|---|
| 1.000 biển mới (`vnlp_test2`) – đọc đúng | 976 | 983 | **994** (99,4 %) |
| Test cũ 325 ảnh – đọc đúng | 319 | 302 | **321** |
| Toàn bộ 1.328 ảnh ô tô – đọc đúng | 1.295 | 1.288 | **1.318** (99,2 %) |
| Tự động chấp nhận đúng | 1.241 | 1.218 | **1.289** |
| **Đọc SAI nhưng vẫn tự động chấp nhận** | 3 | 2 | **1** |
| Không đọc được | 8 | 8 | 4 |

Ca sai-mà-chấp-nhận còn lại: `36C-095.40` đọc thành `36C-095.49` – ảnh mờ, số cuối nhìn giống 9 hơn 0 (nhãn có thể sai).
Val ô tô 1.329 ảnh: đọc đúng 1.310, sai-mà-chấp-nhận 6. Xe máy (300 ảnh test): v3 đọc đúng 84 → v5 283, nhưng sai-mà-chấp-nhận
3 (1 %) – chưa đủ tin để tự động mở barrier cho xe máy.

### Tốc độ + ngưỡng tự động chấp nhận (Sprint 5)

YOLO xe / biển xuất ONNX (`training/export_onnx.py`) + CRNN ONNX, chạy hoàn toàn bằng ONNX Runtime trên CPU
(`eval.benchmark`, 14 ảnh × 5 lần, laptop Intel 22 luồng): **p50 97 ms · p95 128 ms** – mục tiêu < 500 ms. Hai điều
làm chậm đã sửa: luồng ONNX Runtime quay vòng chờ việc giành CPU giữa 3 model chạy nối tiếp (tắt `allow_spinning`:
262 → 74 ms cho xe + biển) và nạp PyTorch vào cùng tiến trình (chỉ nạp khi dùng YOLO .pt hoặc EasyOCR).

Chỉ tự động chấp nhận khi độ tin cậy ≥ `VISION_AUTO_ACCEPT_CONFIDENCE` (0,90, SRS) và hai lần đọc lại với khung cắt hẹp
hơn cho cùng kết quả (mục trên; thêm ~10–35 ms / ảnh, p50 trên test set từ ~105 lên 130–150 ms). Với OCR v3:

| Cả pipeline | Test 325 ảnh | Val 424 ảnh |
|---|---|---|
| Đọc đúng | **319** (98,2 %; 2 dòng 101/105) | **418** (98,6 %) |
| Tự động chấp nhận đúng | 302 | 400 |
| **Đọc SAI nhưng vẫn tự động chấp nhận** | **0** | **0** |
| Cần nhân viên xác nhận / không đọc được | 22 / 1 | 24 / 0 |

Bỏ phiếu nhiều khung (`recognize-burst`) đã thử ở Sprint 5 rồi bỏ để API gọn: với OCR v5, đọc từng ảnh lẻ trên 21 xe có
≥ 3 ảnh trong val + test được tự động chấp nhận đúng 134/138 ảnh, **0 sai** (bỏ phiếu 3 ảnh: 46/46) – tức chỉ đỡ ~3 %
số lần phải chờ khung sau, không tăng độ an toàn. Camera cổng gọi `recognize` liên tục là đủ.
(Bảng trên là OCR v3; số của OCR v5 trên test set 1.625 ảnh ở mục OCR v5 phía trên.)

## Ghi chú

- Mã nguồn gốc: `python-ai` (dựa trên tutorial ANPR YOLOv8 + EasyOCR, giấy phép **AGPL-3.0** – Ultralytics cũng AGPL;
  cần lưu ý nếu phân phối sản phẩm).
- Nhánh PaddleOCR ONNX trong bản gốc chưa từng chạy (thiếu file weights) nên đã bỏ; có thể thêm lại thành một
  `TextReader` khác trong `infrastructure/ocr/` mà không phải sửa use case.
