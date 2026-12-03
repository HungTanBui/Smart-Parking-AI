# dataset – Dataset biển số xe Việt Nam

Task Module 2 #6 *Collect VN License Plate Dataset* (05/10 → 18/10/2026). Dataset này dùng cho Module 3 (train YOLOv8
phát hiện biển + đọc chữ) và là **bộ test đo độ chính xác theo SRS 6.2.2**.

## Kết quả cần có (Definition of Done)

- [x] ~1.000–1.500 ảnh **ô tô**, mỗi biển có khung (YOLO) + chữ đúng + kiểu biển (1 dòng / 2 dòng) + màu
  (3.323 ảnh; màu mới điền cho ảnh camera cổng / eval, ảnh VNLP để trống)
- [x] Test set **≥ 200 ảnh camera / điện thoại thật**, đủ biển 1 dòng, 2 dòng, ngày, đêm – **không dùng để train**
  (325 ảnh; ảnh tự chụp tại cổng bãi xe vẫn nên bổ sung – xem cuối file)
- [x] `python -m dataset.validate` → 0 lỗi; mọi nhãn trong test đã duyệt (`verified=1`)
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
| `readable` | `1` = đọc đủ ký tự trên ảnh; `0` = `###` hoặc biển bị che một phần (chữ biết nhờ khung hình khác của cùng xe – `crop.py` bỏ qua) |
| `verified` | `1` = đã duyệt; `0` = gợi ý từ model / chưa kiểm |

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
#    dataset công khai đã gán khung (Roboflow "YOLOv8" export, Kaggle...) – --include lọc theo tên file
python -m dataset.import_yolo --src D:/downloads/LP_detection --source lp_detection_car --license "..." --include "^CarLongPlate\d"
#    bộ VNLP (đọc thẳng từ zip, có sẵn chữ biển số)
python -m dataset.import_vnlp --zip D:/downloads/VNLP_detection.zip --one-row 1200 --two-row 800
#    thêm một đợt VNLP KHÁC BIỂN SỐ làm test set (biển đã có trong dataset tự bỏ qua)
python -m dataset.import_vnlp --zip D:/downloads/VNLP_detection.zip --one-row 150 --two-row 100 --source vnlp_test --seed 7
#    dataset v3: thêm ô tô cho train / val, 1.000 biển ô tô mới làm test, biển xe máy
python -m dataset.import_vnlp --zip D:/downloads/VNLP_detection.zip --one-row 600 --two-row 400 --source vnlp_test2 --seed 2026
python -m dataset.import_vnlp --zip D:/downloads/VNLP_detection.zip --one-row 3600 --two-row 2400 --seed 11
python -m dataset.import_vnlp --zip D:/downloads/VNLP_detection.zip --one-row 0 --two-row 0 --motorbike 300 --source vnlp_moto_test --seed 7
python -m dataset.import_vnlp --zip D:/downloads/VNLP_detection.zip --one-row 0 --two-row 0 --motorbike 5000 --per-plate 2 --source vnlp_moto

# 2. Gán nhãn trước bằng model hiện có (cần requirements.txt: ultralytics, easyocr, torch)
python -m dataset.prelabel --ocr          # ảnh chưa có khung
python -m dataset.prelabel --fill-text    # khung đã có nhưng chưa có chữ (vd lp_detection_car)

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
python -m dataset.split --test-sources eval_khoi,vnlp_test          # có ảnh tự chụp: thêm ,self_captured
#    nhập thêm một đợt: chỉ chia ảnh mới, ảnh đã có tập giữ nguyên (val / test cũ không bị xáo lại)
python -m dataset.split --test-sources eval_khoi,vnlp_test,vnlp_test2,vnlp_moto_test --keep-existing
python -m dataset.crop
python -m dataset.stats

# 5. Đo model (tìm biển / cả pipeline) + train
python -m dataset.eval_detector --split test                          # model trong cấu hình
python -m eval.run_eval --split test                                  # tìm biển + đọc chữ, kết quả vào reports/
python -m dataset.export --out D:/smart-parking/export/vn-plates.zip  # đóng gói → train trên Kaggle (bên dưới)
yolo detect train data=data/dataset/splits/data.yaml model=yolov8n.pt imgsz=640 epochs=50   # hoặc train trên máy có GPU
```

## Train trên Kaggle (GPU miễn phí)

Máy nhóm không có GPU → train trên Kaggle: notebook [`training/kaggle_train_plate_detector.ipynb`](../training/kaggle_train_plate_detector.ipynb).

1. `python -m dataset.export --out D:/smart-parking/export/vn-plates.zip` (thêm `--exclude-sources self_captured` nếu
   không muốn đưa ảnh tự chụp lên mạng – khi đó chấm test trên máy bằng `dataset.eval_detector --split test`).
2. Kaggle → Datasets → New Dataset → upload zip, **Private**.
3. Import notebook, Add Input dataset đó, bật **GPU T4 x2** + **Internet** (tài khoản phải xác minh số điện thoại), Run All.
4. Tải `best.pt` / `best.onnx` ở tab Output, chấm lại trên máy bằng `dataset.eval_detector` và `eval.run_eval`.

`split.py` chia **theo xe**: mọi ảnh cùng biển số (và cả cụm ảnh gần trùng do `dedupe.py` tìm ra) luôn chung một tập;
nhóm nào chạm một ảnh thuộc `--test-sources` thì cả nhóm vào test. Nhờ vậy điểm test không bị "ăn gian". Phần còn lại chia
train/val **riêng từng nguồn** để val có đủ ảnh camera cổng lẫn ảnh cận cảnh.

Phiên bản: `plate_yolov8n_vn.pt` train trên **v1** (07/10 sáng – chữ `lp_detection_car` còn là gợi ý OCR, chia tập theo
chữ sai nên 55/59 ảnh val của nguồn này trùng xe với train). **v2** (hiện tại): chữ đã duyệt, chia lại, thêm `vnlp_test`.
Khung biển không đổi nên chưa bắt buộc train lại; nếu train lại thì upload v2 thành *New Version* của dataset Kaggle.
**v3**: thêm `vnlp_test2`, 6.000 ảnh `vnlp`, `vnlp_moto`, `vnlp_moto_test` (chia bằng `--keep-existing`: ảnh của v2 giữ nguyên
tập), sửa 27 nhãn sai lộ ra khi soát lỗi model (5 ở `vnlp_test2`, 22 ở biển xe máy val / test). `plate_yolov8n_vn` hiện tại
train trên v3. Lưu ý: dataset Kaggle mới upload cần vài phút mới thành bản mới nhất – chạy notebook ngay sau khi upload có thể
vẫn dùng bản cũ (in số ảnh train ở đầu log để kiểm tra).

## Nguồn dữ liệu

| Nguồn (`source`) | Số ảnh | Giấy phép | Ghi chú |
|---|---:|---|---|
| `eval_khoi` | 14 | nội bộ nhóm | `eval/images` – đưa trọn vào test |
| `legacy_snapshots` | 59 | nội bộ (python-ai cũ) | chụp lại màn hình, có khung vẽ đè; 3 xe 27F-222.27 / 30F-557.75 / 30E-485.88 |
| `lp_detection_car` | 1000 | không ghi license – chia sẻ công khai cho học tập | ảnh **camera cổng bãi xe ô tô**, có khung; chữ đã duyệt từng biển (gợi ý EasyOCR ban đầu chỉ đúng 105/747). Nguồn: [trungdinh22/License-Plate-Recognition](https://github.com/trungdinh22/License-Plate-Recognition) (gốc Mì AI, winter2897) – chỉ lấy `CarLongPlate*` (bỏ xe máy, biển quân đội và ~3.900 ảnh `CarLongPlateGen` là augment của chính các ảnh này) |
| `vnlp` | 8000 | không ghi license – tải công khai, ghi nguồn | ảnh cận cảnh tại trung tâm đăng kiểm, có khung + **chữ do tác giả gán**; lấy mẫu 1.200 + 3.600 (v3) biển 1 dòng, 800 + 2.400 (v3) biển 2 dòng, mỗi biển 1 ảnh. Nguồn: [fict-labs/VNLP](https://github.com/fict-labs/VNLP) (~31.700 ảnh ô tô – còn nhiều để lấy thêm) |
| `vnlp_test` | 250 | như `vnlp` | 150 biển 1 dòng + 100 biển 2 dòng, **không trùng biển số** nào trong train/val – đưa trọn vào test |
| `vnlp_test2` | 1000 | như `vnlp` | 600 biển 1 dòng + 400 biển 2 dòng, không trùng biển số nào – đưa trọn vào test |
| `vnlp_moto` | 4082 | như `vnlp` | biển **xe máy** (`two_rows_label_xe_may`, camera IP ở cổng bãi), mỗi biển tối đa 2 ảnh; nhãn gốc sai ~3 % |
| `vnlp_moto_test` | 300 | như `vnlp` | biển xe máy không trùng biển số nào – đưa trọn vào test |
| `self_captured` | | tự chụp | bổ sung test set đúng bối cảnh cổng bãi xe (chưa có) |

Gợi ý tìm dataset công khai: Roboflow Universe (tìm "vietnam license plate", "bien so xe"), Kaggle (tìm
"vietnamese license plate"). **Nhiều bộ là ảnh xe máy** – chỉ lấy ô tô. Trước khi tải: kiểm tra giấy phép (ưu tiên
CC BY 4.0 / public domain; bộ "non-commercial" chỉ dùng cho đồ án và phải ghi rõ), ghi nguồn + link vào bảng trên.

**Lưu ý:** 9/14 ảnh `eval/images` trùng từng byte với snapshot của python-ai cũ – nếu nạp snapshot trước, các ảnh eval sẽ
bị coi là ảnh trùng. Luôn nạp `eval_khoi` **trước** rồi mới đến `legacy_snapshots`.

## Hiện trạng (07/10/2026, dataset v2)

3.323 ảnh / 3.323 biển (2.413 biển 1 dòng · 910 biển 2 dòng) · 2.360 xe khác nhau · train 2.563 / val 435 / test 325 ·
**mọi biển đã duyệt** (8 biển `###`, 39 biển bị che một phần `readable=0`) · `validate`: 0 lỗi · 0 xe nằm ở 2 tập.
Test set đạt đủ checklist SRS 6.2.2 (`reports/stats.md`).

**Tìm biển** trên test set (325 ảnh, `dataset.eval_detector --split test`):

| Model | Tìm đúng (recall) | Khung đúng (precision) | Biển 1 dòng | Biển 2 dòng |
|---|---:|---:|---:|---:|
| `license_plate_detector.pt` (python-ai) | 77,8 % | 72,3 % | 68,2 % | 98,1 % |
| **`plate_yolov8n_vn.pt`** (train lại trên dataset này) | **100 %** | **99,4 %** | **100 %** | **100 %** |

(Khung của `eval_khoi` / `legacy_snapshots` lấy từ model cũ rồi duyệt lại → IoU của model cũ trên 2 nguồn này cao giả.)

**Cả pipeline** (tìm biển + EasyOCR, `eval.run_eval --split test`, model mới + nới khung 15 %):

| | Model cũ | Model mới |
|---|---:|---:|
| Đọc đúng (kể cả cần xác nhận) | 98 / 325 | **109 / 325** |
| – biển 1 dòng / 2 dòng | 89 / 220 · 9 / 105 | 102 / 220 · 7 / 105 |
| Tự động chấp nhận đúng | 75 | 72 |
| **Đọc SAI mà vẫn tự động chấp nhận** | **21** | **18** |
| Không đọc được | 136 | 132 |

→ Tìm biển đã xong; **đọc chữ là điểm nghẽn**: EasyOCR sai cả khi tự tin "high" (nhầm 1↔7, 5↔6, mất ký tự, đọc thừa
số vào seri như `36B3-016.42`), biển 2 dòng gần như không đọc được. Gợi ý EasyOCR cho 747 biển `lp_detection_car`
cũng chỉ đúng 105. Sprint 3: train bộ đọc ký tự riêng trên `ocr/` (3.276 ảnh cắt có chữ đúng) + bắt buộc nhân viên xác
nhận khi chưa đủ tin; Sprint 5: bỏ phiếu nhiều frame trước khi mở barrier.

**Còn nên làm:** chụp thêm ảnh tại cổng / hầm bãi xe thật (đặc biệt ban đêm – test set mới có 10 ảnh đêm).

## Tự chụp bổ sung test set

| Nhóm | Tối thiểu |
|---|---:|
| Biển 1 dòng, ban ngày | 80 |
| Biển 1 dòng, ban đêm / hầm tối | 50 |
| Biển 2 dòng (vuông, gồm biển vàng/xanh) | 40 |
| Góc nghiêng, xa, mưa / bẩn | 30 |

Chụp ở cổng / hầm gửi xe, bãi đỗ, lề đường; tầm cao camera cổng (~1–1,5 m), cả đầu và đuôi xe. Mỗi xe 1–3 ảnh là đủ
(nhiều frame giống nhau không thêm thông tin). Ghi biển số vào `hints.csv` ngay lúc chụp.
