"""Dữ liệu giả cho test đọc cà vẹt: ô chữ OCR dựng theo bố cục thật (toạ độ gần đúng), không có ảnh thật trong repo."""
from app.domain.registration import TextBox


def tb(text: str, x: float, y: float, w: float = 300, h: float = 30, conf: float = 0.9) -> TextBox:
    return TextBox(text, (x, y, x + w, y + h), conf)


def tb_chars(text: str, x: float, y: float, w: float = 300, h: float = 30, conf: float = 0.9,
             chars: tuple = ()) -> TextBox:
    return TextBox(text, (x, y, x + w, y + h), conf, tuple(chars))


def hyundai_card() -> list[TextBox]:
    """Thẻ ô tô: nhãn + giá trị cùng ô (trừ màu sơn tách ô), có số máy / số khung (dữ liệu cá nhân, không được lấy)."""
    return [
        tb("GIAY CHUNG NHAN DANG KY XE", 100, 20, 600, 40, 0.95),
        tb("Nhan hieu (Brand): HYUNDAI", 60, 120, 420),
        tb("So loai (Model code): SOLATI", 60, 160, 420),
        tb("So may (Engine N°): D4GA1234567", 60, 200, 420),
        tb("So khung (Chassis N°): RLSECRET9876", 60, 240, 420),
        tb("Mau son (Color):", 60, 280, 200),
        tb("Bac", 270, 280, 60, 30, 0.8),
        tb("Bien so dang ky (N° plate | Number Plate)", 60, 340, 500),
        tb("71F-000.76", 80, 380, 260, 70, 0.93),
    ]


def honda_motorbike_card() -> list[TextBox]:
    """Thẻ xe máy: hai cột (nhãn hiệu trái, số loại + màu sơn phải), biển số in hai dòng."""
    return [
        tb("Nhan hieu (Brand): HONDA", 60, 120, 330),
        tb("So loai (Model code): PCX", 450, 120, 330),
        tb("Mau son (Color):", 450, 160, 200),
        tb("Xanh", 660, 160, 80),
        tb("Bien so dang ky (N° plate)", 60, 220, 330),
        tb("59H2", 80, 260, 120, 50, 0.92),
        tb("204.88", 80, 320, 160, 50, 0.90),
    ]


def blank_template() -> list[TextBox]:
    """Mẫu trống: chỉ có nhãn (và dòng chấm), không có giá trị nào."""
    return [
        tb("GIAY CHUNG NHAN DANG KY XE", 100, 20, 600, 40, 0.95),
        tb("Ho va ten chu xe (Owner's full name):", 60, 70, 420),
        tb("Nhan hieu (Brand):", 60, 120, 300),
        tb("...........", 370, 120, 60),
        tb("So loai (Model code):", 450, 120, 300),
        tb("Mau son (Color):", 60, 160, 250),
        tb("............", 320, 160, 80),
        tb("So may (Engine N°):", 60, 200, 300),
        tb("Bien so dang ky (N° plate | Number Plate)", 60, 260, 500),
    ]
