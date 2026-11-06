# Cà vẹt giả để kiểm tra bộ đọc đăng ký xe

Sinh ảnh **giả hoàn toàn** mặt sau giấy chứng nhận đăng ký xe ô tô Việt Nam (cà vẹt), kèm nhãn đúng, để chấm điểm
bộ đọc trên hàng trăm ảnh (thực tế chỉ có vài ảnh thật). Mọi tên, địa chỉ, số máy, số khung, biển số đều ngẫu nhiên —
không lấy từ ảnh thật và không dùng được cho giấy tờ thật.

## Chạy

```bash
cd services/vision-service
python -m training.registration.synth --out data/registration-synth --count 300 --seed 1
```

Kết quả:

```
data/registration-synth/
├── images/000001.jpg …            # ảnh chụp giả lập: nghiêng, mờ, lóa, nhiễu, JPEG 40–90
└── labels.csv                     # file,brand,model_code,color,plate,layout
```

`layout` là `car_2021` hoặc `car_2024` (mẫu Thông tư 79/2024 có thêm `Loại xe` và `Tải trọng`).

## Font

Cần **Times New Roman** có dấu tiếng Việt: `times.ttf`, `timesbd.ttf`, `timesi.ttf`.
Mặc định lấy từ `C:/Windows/Fonts`; máy khác thì trỏ tới thư mục chứa font:

```bash
python -m training.registration.synth --out out --font-dir /path/to/fonts
```

Thiếu font thì chương trình dừng và báo tên file còn thiếu.

## Ảnh sinh ra gồm gì

- Mặt sau thẻ 85,6 × 54 mm vẽ ở bề rộng 1000 px: nhãn thường, phần tiếng Anh in nghiêng trong ngoặc, giá trị in đậm.
- Nền vàng nhạt với vân guilloche, huy hiệu mờ ở giữa, viền trắng, mã QR góc trên phải.
- Dấu tròn đỏ và nét ký tay màu xanh đè lên phần phải (như dấu thật đóng lệch).
- Tăng cường ngẫu nhiên: đặt lên nền tối (gỗ/vải đỏ/nhựa), phối cảnh ±8°, xoay ±5°, mờ, sáng/tương phản, đốm lóa,
  nhiễu, nén JPEG; 10% ảnh bị xoay 90° hoặc 180° để thử xử lý hướng.

Khoảng một nửa số loại là mã nhà máy khó đọc – trộn chữ với số và nhiều cặp ký tự nhìn giống nhau
(0/O, 1/I, 2/Z, 5/S, 7/T, 8/B): `QKR77HE4`, `NMR85H`, `NCP150L`, `520I`, `330I`, `GLC300`, `VF E34`, `FC9JLTA`, `CX-30`,
`HR-V`, `SANTA FE`, `ATTO3`, `EV6`… Nhãn trong `labels.csv` luôn là đúng chuỗi đã in trên thẻ.

## Đánh giá (baseline)

`eval_registration.py` chạy **bộ đọc thật** (`ReadRegistration(RapidOcrDocumentReader(), OpenCvImages())`, y như
`app/main.py build_registration_reader`) trên bộ ảnh có `labels.csv` và phân loại từng trường:

| Lớp | Nghĩa |
|---|---|
| `right_ok` | đọc đúng, không gắn cần xem lại |
| `right_flagged` | đọc đúng nhưng bị gắn cần xem lại (lãng phí – số loại đang mắc nhiều nhất) |
| `wrong_flagged` | đọc sai nhưng có gắn cần xem lại (an toàn) |
| `wrong_ok` | đọc sai mà **tự chấp nhận** (nguy hiểm) |
| `empty` | không đọc ra giá trị |
| `none_ok` / `value_flagged` / `value_returned` | dòng có nhãn rỗng (mẫu trống, biển mờ): không trả giá trị / trả nhưng có cờ / trả mà không có cờ |

So khớp đúng/sai dùng đúng quy tắc `_same` của `tests/test_integration_registration.py`. Chấp nhận cả hai cách bố
trí: ảnh trong `images/` (bộ sinh) và ảnh nằm ngay cạnh `labels.csv` (bộ ảnh thật).

```bash
cd services/vision-service
# 1. Sinh 300 thẻ (seed cố định để so sánh giữa các lần chạy)
python -m training.registration.synth --out D:/smart-parking/data/cavet-synth-300 --count 300 --seed 7
# 2. Chấm điểm – khoảng 3 s/ảnh, cả bộ mất ~18 phút
python -m training.registration.eval_registration \
    --data D:/smart-parking/data/cavet-synth-300 \
    --data D:/smart-parking/data/cavet-samples \
    --out D:/smart-parking/data/eval-baseline
```

Ghi `<out>/per_image.csv` (`file,field,expected,got,confidence,needs_review,class,ms`) và `<out>/summary.md`, in bản
tóm tắt ra stdout. Tất định – cùng dữ liệu, cùng máy → cùng kết quả. `--limit N` để chạy thử nhanh N ảnh đầu.

### Kết quả baseline (2026-11-06, 300 thẻ synth seed 7 + 7 ảnh thật)

| Bộ dữ liệu | Trường | Đúng | Đúng & tự nhận | Sai & tự nhận (`wrong_ok`) | Đọc đúng nhưng gắn cờ |
|---|---|---|---|---|---|
| synth-300 (300 ảnh) | plate | 298/300 | 298/300 | 0 | 0 |
| | brand | 299/300 | 299/300 | 0 | 0 |
| | **model_code** | **277/300** | **113/300** | **7** | **164** |
| | color | 285/300 | 260/300 | 0 | 25 |
| samples (7 ảnh) | plate | 1/2 | 1/2 | 0 | 0 |
| | brand | 5/5 | 5/5 | 0 | 0 |
| | **model_code** | **5/5** | **3/5** | **0** | **2** |
| | color | 5/5 | 4/5 | 0 | 1 |

- `model_code`: **164/300** mã đọc đúng vẫn bị gắn cờ (conf thường 0,94–1,00) – đây là thứ cần sửa. 7 trường hợp
  `wrong_ok` đều là OCR đọc `I` thành `1` (`330I`→`3301`, `520I`→`5201`, `320I`→`3201`) hoặc `-` thành `.`
  (`CR-V`→`CR.V`).
- `color`: 25 ảnh đọc đúng nhưng conf < 0,85 (chữ có dấu bị OCR đọc lệch một chút nhưng vẫn nhận ra).
- Thời gian mỗi ảnh: synth p50 **3,3 s** / p90 **4,6 s**; ảnh thật p50 **2,0 s** / p90 **3,8 s** (CPU, 4 luồng).
  1 ảnh trong bộ thật trả `REGISTRATION_UNREADABLE` (mẫu trống `mau-acc.png`).
