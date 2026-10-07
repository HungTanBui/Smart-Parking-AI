# vision-service – Nhận diện biển số xe Việt Nam

Python · FastAPI · YOLOv8 (phát hiện xe & vùng biển) · EasyOCR (đọc chữ). Clean Architecture, cùng nguyên tắc với
assistant-service – xem [docs/architecture.md](../../docs/architecture.md).

```
services/vision-service/
├── app/
│   ├── domain/            # luật biển số VN (mẫu biển, mã tỉnh, seri, mức tin cậy) – chỉ thư viện chuẩn
│   ├── application/       # use case RecognizePlate + cổng (VehicleDetector, PlateDetector, TextReader, ImageProcessor)
│   ├── infrastructure/    # YOLO (detection/), EasyOCR (ocr/), OpenCV (imaging/)
│   ├── api/               # FastAPI: route, schema, API key, giới hạn kích thước, xử lý lỗi
│   ├── core/              # cấu hình từ biến môi trường
│   └── main.py            # composition root – nơi duy nhất nạp model
├── models/                # yolov8n.pt (xe, COCO), license_plate_detector.pt (vùng biển)
├── eval/                  # labels.csv (nhãn gán bằng mắt), images/, run_eval.py, results/
├── dataset/               # công cụ xây dataset train/test: nhập ảnh, gán nhãn trước, Label Studio, chia tập – xem README
├── training/              # notebook train YOLO trên Kaggle (GPU miễn phí)
├── tests/                 # pytest: luật biển số, use case (bản giả), API, kiến trúc, dataset – không cần nạp model
├── data/legacy/           # snapshot + lịch sử cũ (dữ liệu cá nhân – KHÔNG commit)
├── data/dataset/          # ảnh + nhãn của dataset (dữ liệu cá nhân – KHÔNG commit)
├── requirements.txt, requirements-dev.txt, Dockerfile
```

## Chạy

```powershell
cd services/vision-service
python -m venv .venv; .venv\Scripts\pip install -r requirements-dev.txt
$env:VISION_API_KEY = "<khoá dùng chung với Backend>"     # bỏ trống = không kiểm tra (chỉ dùng trên máy dev)
.venv\Scripts\python -m app.main                           # http://localhost:5001/docs
.venv\Scripts\python -m pytest                             # 53 test, vài giây
.venv\Scripts\python -m eval.run_eval                      # đo chất lượng trên bộ ảnh có nhãn
```

| Biến môi trường | Mặc định | |
|---|---|---|
| `VISION_API_KEY` | (trống) | Bắt buộc header `X-Api-Key` khi có giá trị |
| `VISION_DEVICE` | `auto` | `cpu` / `cuda` |
| `VISION_MAX_UPLOAD_MB` | `8` | Ảnh lớn hơn → 413 |
| `VISION_CORS_ORIGINS` | `http://localhost:5173` | Phân tách bằng dấu phẩy |
| `VISION_PORT` | `5001` | |
| `VISION_VEHICLE_MODEL`, `VISION_PLATE_MODEL` | `models/*.pt` | Đổi model không cần sửa code |

## API (`contracts/vision-api.json`)

`POST /api/v1/plates/recognize` – body `{"image": "<base64 hoặc data URL>"}`, khuôn response giống assistant:

| Kết quả | HTTP | `success` | `errorCode` | Gợi ý xử lý ở cổng |
|---|---|---|---|---|
| Đọc chắc chắn | 200 | true | – | Tự động mở barrier / ghi nhận |
| Đọc được nhưng chưa chắc | 422 | false | `LOW_CONFIDENCE` | Hiện `data.plateCandidate` + ảnh `croppedImage` cho nhân viên xác nhận |
| Không đọc được | 422 | false | `PLATE_NOT_READ` | Nhân viên nhập tay |
| Ảnh hỏng / quá lớn / sai khoá | 400 / 413 / 401 | false | `INVALID_IMAGE` / `IMAGE_TOO_LARGE` / `UNAUTHORIZED` | |

Endpoint cũ của `python-ai` (`/api/v1/stream/recognize_uploaded_image`, `/api/v1/post_process`) **vẫn giữ nguyên đường dẫn
và khuôn response** để frontend cũ không phải sửa; khác biệt duy nhất: kết quả độ tin cậy thấp giờ trả `success: false`
kèm `plate_candidate` thay vì báo thành công.

## Chất lượng hiện tại (eval/labels.csv, 14 ảnh)

| | python-ai (bản gốc) | vision-service |
|---|---|---|
| **Đọc SAI nhưng vẫn tự động chấp nhận** | **5** | **0** |
| Đọc đúng (kể cả cần xác nhận) | 3 | 3 |
| Tự động chấp nhận đúng | 3 | 1 |
| Cần nhân viên xác nhận | 0 | 7 |
| Không đọc được | 6 | 6 |
| Thời gian / ảnh (CPU) | ~0,7–1,5 s | ~0,6–1,4 s |

Tái cấu trúc chỉ làm hệ thống **an toàn** (không tự động chấp nhận kết quả đoán). Muốn **đọc đúng nhiều hơn** cần train lại:
YOLO phát hiện biển trên dataset biển số VN + bộ nhận diện ký tự cho biển VN (1 và 2 dòng), so sánh bằng `eval/run_eval.py`.
Ảnh trong `eval/images` phần lớn là ảnh chụp lại màn hình điện thoại – nên bổ sung ảnh camera thật tại bãi.

## Ghi chú

- Mã nguồn gốc: `python-ai` (dựa trên tutorial ANPR YOLOv8 + EasyOCR, giấy phép **AGPL-3.0** – Ultralytics cũng AGPL;
  cần lưu ý nếu phân phối sản phẩm).
- Nhánh PaddleOCR ONNX trong bản gốc chưa từng chạy (thiếu file weights) nên đã bỏ; có thể thêm lại thành một
  `TextReader` khác trong `infrastructure/ocr/` mà không phải sửa use case.
