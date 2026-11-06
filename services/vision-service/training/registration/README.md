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
