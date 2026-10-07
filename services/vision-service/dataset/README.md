# dataset – Dataset biển số xe Việt Nam

Task Module 2 #6 *Collect VN License Plate Dataset* (05/10 → 18/10/2026). Dataset này dùng cho Module 3 (train YOLOv8
phát hiện biển + đọc chữ) và là **bộ test đo độ chính xác theo SRS 6.2.2**.

## Kết quả cần có (Definition of Done)

- [ ] ~1.000–1.500 ảnh **ô tô**, mỗi biển có khung (YOLO) + chữ đúng + kiểu biển (1 dòng / 2 dòng) + màu
- [ ] Test set **≥ 200 ảnh camera / điện thoại thật**, đủ biển 1 dòng, 2 dòng, ngày, đêm – **không dùng để train**
- [ ] `python -m dataset.validate` → 0 lỗi; mọi nhãn trong test đã duyệt (`verified=1`)
- [ ] `reports/stats.md` dán vào mô tả Merge Request; mục **Nguồn dữ liệu** bên dưới điền đủ giấy phép

## Dữ liệu cá nhân – đọc trước

Biển số là dữ liệu cá nhân (NĐ 13/2023, SRS 6.2.3). Vì vậy:

- Ảnh, nhãn, CSV nằm trong `data/dataset/` – **đã .gitignore, không bao giờ commit**. Git chỉ chứa code + README này.
  Chia sẻ trong nhóm qua Google Drive của nhóm (chỉ thành viên).
- **Roboflow bản miễn phí = project công khai** → chỉ dùng cho ảnh vốn đã công khai. Ảnh tự chụp gán nhãn bằng
  **Label Studio chạy trên máy** (bên dưới).
- Tự chụp: chỉ chụp đuôi / đầu xe, tránh mặt người; ảnh có người rõ mặt thì làm mờ hoặc bỏ. Không đăng ảnh lên mạng.

## Cấu trúc

```
data/dataset/                         (không lên git)
├── images/<source>/<id>.jpg          labels/<source>/<id>.txt   (YOLO: "0 cx cy w h", 1 dòng / biển)
├── images.csv                        1 dòng / ảnh
├── plates.csv                        1 dòng / biển (box_index = số thứ tự dòng trong file nhãn)
├── splits/  train.txt val.txt test.txt data.yaml
├── ocr/     ảnh cắt từng biển + labels.csv
├── labelstudio/tasks.json
└── reports/ validation.txt duplicates.csv stats.md
```

| images.csv | |
|---|---|
| `source` | nguồn: `eval_khoi`, `legacy_snapshots`, `self_captured`, `rf_<tên>`... |
| `license` | giấy phép / quyền dùng ảnh |
| `capture` | `camera` · `phone` · `screen` (chụp lại màn hình) · `web` · `unknown` |
| `lighting` | `day` · `night` (tự đoán theo độ sáng, người gán nhãn xác nhận lại) |
| `plate_hint` | biển số biết trước (từ file hints / tên file) – dùng để gom ảnh cùng xe |
| `group`, `dup_of`, `split` | do `dedupe.py` / `split.py` ghi |

| plates.csv | |
|---|---|
| `plate_text` | định dạng chuẩn `51F-888.38`, `30V-5759`, `51LD-123.45`; không đọc được → `###` |
| `layout` | `1line` · `2line` |
| `color` | `white` (xe cá nhân) · `yellow` (kinh doanh vận tải) · `blue` (cơ quan nhà nước) · `red` · `other` |
| `verified` | `1` = người đã duyệt; `0` = gợi ý từ model / chưa kiểm |

## Quy tắc gán nhãn

1. **Khung**: ôm sát viền ngoài tấm biển (gồm cả viền), không lấy khung biển của xe/đèn. Một lớp duy nhất `license_plate`.
2. Vẽ khung cho **mọi biển ô tô thấy đủ 4 góc và cao ≥ 12 px**, kể cả xe phụ phía sau. Nhỏ hơn / bị che > 50% → không vẽ.
3. **Chữ**: gõ đúng như trên biển, công cụ tự chuẩn hoá (`51f 888 38` → `51F-888.38`). Thấy biển nhưng không đọc chắc
   từng ký tự → `###`, **không đoán**.
4. Biển 2 dòng (biển vuông) chọn `2line` – kể cả biển xanh/vàng của ô tô.
5. Ảnh chụp lại màn hình (`screen`) hoặc có khung/chữ vẽ đè từ hệ thống cũ: vẫn gán nhãn, nhưng không chọn vào test set.
6. Ảnh không có biển nào: giữ lại, để file nhãn rỗng (ảnh âm giúp model bớt nhận nhầm).

## Quy trình (chạy từ `services/vision-service`)

```powershell
# 1. Đưa ảnh vào – tự chụp (kèm file hints.csv: file,plate ghi lúc chụp – không bắt buộc)
python -m dataset.register --src D:/anh-tu-chup --source self_captured --capture phone --license own --hints D:/anh-tu-chup/hints.csv
#    dataset công khai đã gán khung (Roboflow "YOLOv8" export, Kaggle...)
python -m dataset.import_yolo --src D:/downloads/ten-dataset.yolov8 --source rf_ten_dataset --license "CC BY 4.0"

# 2. Gán nhãn trước bằng model hiện có (cần requirements.txt: ultralytics, easyocr, torch)
python -m dataset.prelabel --ocr

# 3. Duyệt / sửa trong Label Studio (pip install label-studio)
$env:LABEL_STUDIO_LOCAL_FILES_SERVING_ENABLED = "true"
$env:LABEL_STUDIO_LOCAL_FILES_DOCUMENT_ROOT = (Resolve-Path data/dataset).Path
label-studio start
#    Tạo project → Settings › Labeling Interface: dán kết quả của `python -m dataset.labelstudio config`
#    → Import file data/dataset/labelstudio/tasks.json (sinh bằng `python -m dataset.labelstudio tasks`)
#    → gán xong: Export › JSON → python -m dataset.labelstudio import <file-export>.json

# 4. Kiểm tra, lọc trùng, chia tập, cắt ảnh OCR, thống kê
python -m dataset.validate
python -m dataset.dedupe --apply
python -m dataset.split --test-sources eval_khoi,self_captured
python -m dataset.crop
python -m dataset.stats

# 5. Train thử (Module 3)
yolo detect train data=data/dataset/splits/data.yaml model=yolov8n.pt imgsz=640 epochs=50
```

`split.py` chia **theo xe**: mọi ảnh cùng biển số (và cả cụm ảnh gần trùng do `dedupe.py` tìm ra) luôn chung một tập;
nhóm nào chạm một ảnh thuộc `--test-sources` thì cả nhóm vào test. Nhờ vậy điểm test không bị "ăn gian".

## Nguồn dữ liệu

| Nguồn (`source`) | Số ảnh | Giấy phép | Ghi chú |
|---|---:|---|---|
| `eval_khoi` | 14 | nội bộ nhóm | `eval/images` – đưa trọn vào test |
| `legacy_snapshots` | 59 | nội bộ (python-ai cũ) | chụp lại màn hình, có khung vẽ đè; 3 xe 27F-222.27 / 30F-557.75 / 30E-485.88 |
| `self_captured` | | tự chụp | **test set chính** – ≥ 200 ảnh |
| `rf_...` / `kaggle_...` | | ghi đúng license gốc | phần lớn dùng để train |

Gợi ý tìm dataset công khai: Roboflow Universe (tìm "vietnam license plate", "bien so xe"), Kaggle (tìm
"vietnamese license plate"). **Nhiều bộ là ảnh xe máy** – chỉ lấy ô tô. Trước khi tải: kiểm tra giấy phép (ưu tiên
CC BY 4.0 / public domain; bộ "non-commercial" chỉ dùng cho đồ án và phải ghi rõ), ghi nguồn + link vào bảng trên.

**Lưu ý:** 9/14 ảnh `eval/images` trùng từng byte với snapshot của python-ai cũ – nếu nạp snapshot trước, các ảnh eval sẽ
bị coi là ảnh trùng. Luôn nạp `eval_khoi` **trước** rồi mới đến `legacy_snapshots`.

## Tự chụp test set (≥ 200 ảnh)

| Nhóm | Tối thiểu |
|---|---:|
| Biển 1 dòng, ban ngày | 80 |
| Biển 1 dòng, ban đêm / hầm tối | 50 |
| Biển 2 dòng (vuông, gồm biển vàng/xanh) | 40 |
| Góc nghiêng, xa, mưa / bẩn | 30 |

Chụp ở cổng / hầm gửi xe, bãi đỗ, lề đường; tầm cao camera cổng (~1–1,5 m), cả đầu và đuôi xe. Mỗi xe 1–3 ảnh là đủ
(nhiều frame giống nhau không thêm thông tin). Ghi biển số vào `hints.csv` ngay lúc chụp.
