"""Sinh ảnh giả mặt sau "cà vẹt" (giấy chứng nhận đăng ký xe ô tô) để chấm điểm bộ đọc.

Dữ liệu hoàn toàn ngẫu nhiên, không lấy từ ảnh thật. Mỗi ảnh đi kèm một dòng nhãn trong labels.csv, nhờ vậy chạy
hàng trăm ảnh là có ngay bộ kiểm tra miễn phí cho reader (chỉ có vài ảnh thật trong tay).

    python -m training.registration.synth --out data/registration-synth --count 300 --seed 1

Font Times New Roman (có dấu tiếng Việt) lấy từ C:/Windows/Fonts; máy khác thì trỏ --font-dir tới thư mục chứa
times.ttf / timesbd.ttf / timesi.ttf.
"""
from __future__ import annotations

import argparse
import csv
import math
from dataclasses import dataclass
from datetime import date
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

from app.domain.plate import SERIES_LETTERS, VALID_PROVINCES

# Thẻ thật 85,6 × 54 mm.
CARD_W = 1000
CARD_H = round(CARD_W * 54 / 85.6)          # 631 px
DEFAULT_FONT_DIR = Path("C:/Windows/Fonts")
FONT_FILES = {
    "regular": ("times.ttf", "Times New Roman.ttf"),
    "bold": ("timesbd.ttf", "Times New Roman Bold.ttf"),
    "italic": ("timesi.ttf", "Times New Roman Italic.ttf"),
}
LAYOUTS = ("car_2021", "car_2024")
LABEL_FIELDS = ("file", "brand", "model_code", "color", "plate", "layout")

INK = (32, 28, 24)
RED_INK = (178, 28, 32)
BLUE_INK = (28, 48, 138)

# Khoảng một nửa danh sách là mã số loại kiểu nhà máy – khó cho OCR vì trộn chữ với số và đầy cặp ký tự nhìn giống
# nhau (0/O, 1/I, 2/Z, 5/S, 7/T, 8/B): QKR77HE4, NLR55E, NMR85H, FRR90N, KDH222L, NCP150L, GUN125L, ZRE172L, 520I,
# 330I, C200, GLC300, VF8, VF E34, FC9JLTA, XL7, D-MAX, MU-X, CX-5, CX-30, HR-V, BR-V, SANTA FE, LAND CRUISER, ATTO3,
# EV6, K5, 3008. Nhãn luôn là đúng chuỗi đã in trên thẻ (kể cả dấu cách / gạch nối).
BRAND_MODELS: dict[str, tuple[str, ...]] = {
    "TOYOTA": ("VIOS", "CAMRY", "COROLLA", "FORTUNER", "INNOVA", "HILUX", "LAND CRUISER", "RAV4", "YARIS", "ALPHARD",
               "KDH222L", "NCP150L", "GUN125L", "ZRE172L"),
    "HYUNDAI": ("ACCENT", "ELANTRA", "SANTA FE", "TUCSON", "SOLATI", "KONA", "CRETA", "STARIA"),
    "KIA": ("K3", "SELTOS", "SORENTO", "CARNIVAL", "CERATO", "SEDONA", "EV6", "K5"),
    "MAZDA": ("CX-5", "MAZDA3", "CX-8", "CX-30", "BT-50"),
    "FORD": ("RANGER", "EVEREST", "TRANSIT", "TERRITORY"),
    "VINFAST": ("VF8", "VF9", "VF5", "VFE34", "LUX A2.0", "VF E34"),
    "MITSUBISHI": ("XPANDER", "OUTLANDER", "TRITON", "PAJERO"),
    "HONDA": ("CITY", "CR-V", "CIVIC", "ACCORD", "HR-V", "BR-V"),
    "ISUZU": ("QKR77HE4", "NLR55E", "D-MAX", "MU-X", "NMR85H", "FRR90N"),
    "SUZUKI": ("SWIFT", "ERTIGA", "JIMNY", "XL7"),
    "NISSAN": ("NAVARA", "X-TRAIL", "ALMERA"),
    "MERCEDES-BENZ": ("C200", "E300", "GLC300", "S450"),
    "BMW": ("320I", "520I", "330I", "X3", "X5"),
    "LEXUS": ("ES250", "RX350", "LX570"),
    "PEUGEOT": ("3008", "5008", "2008"),
    "THACO": ("FORLAND", "K165", "OLINGO"),
    "HINO": ("FC9JLTA", "SG8JTKA"),
    "MG": ("ZS", "HS", "RX5"),
    "BYD": ("ATTO3", "DOLPHIN", "SEAL"),
}
COLORS = ("Trắng", "Đen", "Bạc", "Xám", "Đỏ", "Xanh", "Vàng", "Nâu", "Trắng Đen", "Xanh Đen", "Ghi", "Xanh Dương")
SURNAMES = ("NGUYỄN", "TRẦN", "LÊ", "PHẠM", "HOÀNG", "HUỲNH", "PHAN", "VŨ", "VÕ", "ĐẶNG", "BÙI", "ĐỖ", "HỒ", "NGÔ",
            "DƯƠNG")
MIDDLE_NAMES = ("VĂN", "THỊ", "MINH", "NGỌC", "QUANG", "HỮU", "ĐỨC", "THANH", "THU", "ANH", "GIA", "KHÁNH")
GIVEN_NAMES = ("AN", "BÌNH", "CHI", "DŨNG", "GIANG", "HÀ", "HẢI", "HIẾU", "HOA", "HÙNG", "HƯƠNG", "KHÁNH", "LAN",
               "LINH", "LONG", "MAI", "NAM", "NGA", "NGỌC", "NHÂN", "PHONG", "QUÂN", "SƠN", "TÂM", "THẢO", "THẮNG",
               "THÚY", "TRANG", "TRUNG", "TUẤN", "VÂN", "VIỆT", "YẾN")
STREETS = ("Lê Lợi", "Nguyễn Huệ", "Trần Hưng Đạo", "Lý Thường Kiệt", "Hai Bà Trưng", "Nguyễn Trãi", "Phan Chu Trinh",
           "Điện Biên Phủ", "Cách Mạng Tháng Tám", "Võ Văn Tần", "Pasteur", "Nguyễn Văn Cừ", "Hoàng Diệu",
           "Bạch Đằng", "Lê Duẩn", "Trường Chinh", "Nguyễn Tất Thành")
CITIES = ("Hà Nội", "Hồ Chí Minh", "Đà Nẵng", "Hải Phòng", "Cần Thơ", "Bến Tre", "Đồng Nai", "Bình Dương",
          "Khánh Hòa", "Nghệ An", "Thanh Hóa", "Quảng Ninh", "Lâm Đồng", "Bà Rịa - Vũng Tàu", "Thừa Thiên Huế")
DISTRICTS = ("Bình Thạnh", "Tân Bình", "Gò Vấp", "Phú Nhuận", "Bình Chánh", "Nhà Bè", "Củ Chi", "Hóc Môn",
             "Thanh Xuân", "Cầu Giấy", "Long Biên", "Hoàng Mai", "Hà Đông", "Sơn Trà", "Hải Châu", "Ngũ Hành Sơn",
             "Thuận An", "Dĩ An", "Bến Cát", "Diên Khánh", "Cam Lâm", "Vạn Ninh", "Xuân Lộc", "Trảng Bom")
VEHICLE_TYPES = ("Ô tô con", "Ô tô tải", "Ô tô khách", "Ô tô chuyên dùng")
OFFICERS = ("Nguyễn Hữu Thông", "Trần Văn Hùng", "Lê Đình Dương", "Phạm Quốc Bảo", "Đỗ Minh Tuấn", "Võ Thành Nam")
RANKS = ("Thượng tá", "Đại tá", "Trung tá")
VIN_CHARS = "ABCDEFGHJKLMNPRSTUVWXYZ0123456789"


@dataclass(frozen=True)
class Card:
    """Một cà vẹt giả: nhãn + các chuỗi in trên thẻ."""
    brand: str
    model_code: str
    color: str
    plate: str
    layout: str
    owner: str
    address: str
    engine: str
    chassis: str
    seats: int
    vehicle_type: str
    gross_weight: str
    issue_date: date
    expiry_date: date
    city: str
    series_mark: str
    officer: str
    rank: str


class Fonts:
    """Cache font Times New Roman theo kiểu chữ + cỡ."""

    def __init__(self, paths: dict[str, Path]) -> None:
        self.paths = paths
        self._cache: dict[tuple[str, int], ImageFont.FreeTypeFont] = {}

    def get(self, style: str, size: int) -> ImageFont.FreeTypeFont:
        key = (style, size)
        if key not in self._cache:
            self._cache[key] = ImageFont.truetype(str(self.paths[style]), size)
        return self._cache[key]


def find_fonts(font_dir: Path) -> dict[str, Path]:
    """Tìm 3 file Times New Roman. Thiếu file nào thì báo rõ thư mục và tên file cần có."""
    if not font_dir.is_dir():
        raise FileNotFoundError(f"không có thư mục font {font_dir}")
    available = {p.name.lower(): p for p in font_dir.iterdir() if p.is_file()}
    paths: dict[str, Path] = {}
    missing = []
    for style, names in FONT_FILES.items():
        for name in names:
            if name.lower() in available:
                paths[style] = available[name.lower()]
                break
        else:
            missing.append(names[0])
    if missing:
        raise FileNotFoundError(
            f"thiếu font trong {font_dir}: {', '.join(missing)} – cần Times New Roman có dấu tiếng Việt. "
            "Trỏ --font-dir tới thư mục chứa times.ttf, timesbd.ttf, timesi.ttf (Windows: C:/Windows/Fonts)."
        )
    return paths


# ───────────────────────── dữ liệu ngẫu nhiên ─────────────────────────

def random_plate(rng: np.random.Generator) -> str:
    """Biển ô tô VN hợp lệ với parse_plate: 30V-5759 · 51K-123.45 · 29LD-1234 · 29LD-123.45."""
    province = str(rng.choice(sorted(VALID_PROVINCES)))
    letters = "".join(rng.choice(list(SERIES_LETTERS), size=1))
    if rng.random() < 0.12:                                     # seri 2 chữ cái (hiếm)
        letters += str(rng.choice(list(SERIES_LETTERS)))
        if rng.random() < 0.5:
            return f"{province}{letters}-{int(rng.integers(0, 10000)):04d}"
        return f"{province}{letters}-{int(rng.integers(0, 1000)):03d}.{int(rng.integers(0, 100)):02d}"
    if rng.random() < 0.35:                                     # biển cũ 4 số
        return f"{province}{letters}-{int(rng.integers(0, 10000)):04d}"
    return f"{province}{letters}-{int(rng.integers(0, 1000)):03d}.{int(rng.integers(0, 100)):02d}"


def random_name(rng: np.random.Generator) -> str:
    return f"{rng.choice(SURNAMES)} {rng.choice(MIDDLE_NAMES)} {rng.choice(GIVEN_NAMES)}"


def random_address(rng: np.random.Generator) -> str:
    number = int(rng.integers(1, 400))
    street = rng.choice(STREETS)
    if rng.random() < 0.5:
        ward = f"Phường {int(rng.integers(1, 26))}"
    else:
        ward = f"Xã {rng.choice(GIVEN_NAMES).title()}"
    district = f"{rng.choice(('Quận', 'Huyện'))} {rng.choice(DISTRICTS)}"
    city = rng.choice(CITIES)
    return f"Số {number} đường {street}, {ward}, {district}, {city}"


def make_card(rng: np.random.Generator, layout: str) -> Card:
    brand = str(rng.choice(list(BRAND_MODELS)))
    model_code = str(rng.choice(BRAND_MODELS[brand]))
    issue = date(int(rng.integers(2005, 2026)), int(rng.integers(1, 13)), int(rng.integers(1, 29)))
    expiry = issue.replace(year=issue.year + int(rng.integers(10, 21)))
    weight = int(rng.integers(1200, 12001))
    return Card(
        brand=brand,
        model_code=model_code,
        color=str(rng.choice(COLORS)),
        plate=random_plate(rng),
        layout=layout,
        owner=random_name(rng),
        address=random_address(rng),
        engine="".join(rng.choice(list("ABCDEFGHJKLMNPRSTUVWXYZ0123456789"), size=int(rng.integers(9, 14)))),
        chassis="".join(rng.choice(list(VIN_CHARS), size=17)),
        seats=int(rng.choice([4, 5, 5, 5, 7, 7, 9, 16, 24, 29, 45])),
        vehicle_type=str(rng.choice(VEHICLE_TYPES)),
        gross_weight=f"{weight:,}".replace(",", ".") + " kg",
        issue_date=issue,
        expiry_date=expiry,
        city=str(rng.choice(CITIES)),
        series_mark=str(rng.choice(["V", "V", "V", "T", "X"])),
        officer=str(rng.choice(OFFICERS)),
        rank=str(rng.choice(RANKS)),
    )


# ───────────────────────── vẽ thẻ ─────────────────────────

def _runs(d: ImageDraw.ImageDraw, x: float, y: float, runs, fonts: Fonts, size: int,
          fill=INK) -> float:
    """Vẽ các đoạn chữ liền nhau (regular / italic / bold) trên cùng một dòng, trả về x cuối."""
    for text, style in runs:
        font = fonts.get(style, size)
        d.text((x, y), text, font=font, fill=fill, anchor="ls")
        x += font.getlength(text)
    return x


def _fit_font(text: str, fonts: Fonts, style: str, size: int, max_width: float) -> ImageFont.FreeTypeFont:
    """Cỡ chữ nhỏ nhất (tới 12) để cả dòng vừa bề rộng – giữ nguyên chữ thay vì cắt bớt địa chỉ."""
    for candidate in range(size, 12, -1):
        font = fonts.get(style, candidate)
        if font.getlength(text) <= max_width:
            return font
    return fonts.get(style, 12)


def _draw_guilloche(rng: np.random.Generator) -> Image.Image:
    """Nền vàng nhạt với các đường sóng guilloche + lưới chéo mảnh."""
    img = Image.new("RGB", (CARD_W, CARD_H), (253, 246, 224))
    d = ImageDraw.Draw(img)
    for k in range(-CARD_H, CARD_W, 7):                       # lưới chéo rất nhạt
        d.line([(k, 0), (k + CARD_H, CARD_H)], fill=(240, 225, 180), width=1)
    step = int(rng.integers(3, 6))
    for y0 in range(0, CARD_H, step):
        amp = rng.uniform(1.0, 4.5)
        period = rng.uniform(30, 90)
        phase = rng.uniform(0, 2 * math.pi)
        color = (int(rng.integers(228, 244)), int(rng.integers(186, 208)), int(rng.integers(128, 164)))
        points = [(x, y0 + amp * math.sin(2 * math.pi * x / period + phase)) for x in range(0, CARD_W + 1, 4)]
        d.line(points, fill=color, width=1)
    for x0 in range(0, CARD_W, int(rng.integers(9, 15))):     # sóng dọc
        amp = rng.uniform(1.0, 3.0)
        period = rng.uniform(40, 120)
        phase = rng.uniform(0, 2 * math.pi)
        points = [(x0 + amp * math.sin(2 * math.pi * y / period + phase), y) for y in range(0, CARD_H + 1, 4)]
        d.line(points, fill=(238, 200, 140), width=1)
    return img


def _draw_watermark(img: Image.Image) -> Image.Image:
    """Huy hiệu mờ ở giữa thẻ."""
    overlay = Image.new("RGBA", img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(overlay)
    cx, cy = CARD_W * 0.42, CARD_H * 0.50
    w, h = 78, 108
    shield = [(cx, cy - h / 2), (cx + w, cy - h * 0.28), (cx + w, cy + h * 0.16),
              (cx, cy + h / 2), (cx - w, cy + h * 0.16), (cx - w, cy - h * 0.28)]
    color = (196, 158, 82)
    d.polygon(shield, outline=color + (46,), width=3)
    d.ellipse([cx - 34, cy - 40, cx + 34, cy + 28], outline=color + (40,), width=2)
    star = [(cx + 26 * math.cos(math.radians(-90 + 72 * i)), cy - 6 + 26 * math.sin(math.radians(-90 + 72 * i)))
            for i in range(5)]
    d.polygon(star, outline=color + (44,), width=2)
    return Image.alpha_composite(img.convert("RGBA"), overlay).convert("RGB")


def _draw_qr(img: Image.Image, card: Card) -> None:
    payload = f"CAVET|{card.plate}|{card.chassis}|{card.engine}"
    code = cv2.QRCodeEncoder_create().encode(payload)
    size = 104
    quiet = np.full((code.shape[0] + 8, code.shape[1] + 8), 255, np.uint8)
    quiet[4:-4, 4:-4] = code
    qr = cv2.resize(quiet, (size, size), interpolation=cv2.INTER_NEAREST)
    img.paste(Image.fromarray(qr, "L"), (CARD_W - size - 44, 40))


def _draw_stamp(img: Image.Image, rng: np.random.Generator, fonts: Fonts) -> Image.Image:
    """Dấu tròn đỏ mờ đè lên phần phải (như dấu thật đóng lệch)."""
    overlay = Image.new("RGBA", img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(overlay)
    cx = 830 + rng.uniform(-25, 25)
    cy = 474 + rng.uniform(-12, 12)
    r = rng.uniform(82, 92)
    red = (188, 26, 28)
    d.ellipse([cx - r, cy - r, cx + r, cy + r], outline=red + (150,), width=3)
    d.ellipse([cx - r + 8, cy - r + 8, cx + r - 8, cy + r - 8], outline=red + (120,), width=1)
    star = [(cx + r * 0.36 * math.cos(math.radians(-90 + 72 * i)),
             cy + r * 0.36 * math.sin(math.radians(-90 + 72 * i))) for i in range(5)]
    d.polygon(star, fill=red + (110,))
    small = fonts.get("bold", 11)
    top = "CỤC CẢNH SÁT GIAO THÔNG"
    bottom = "PHÒNG CSGT ĐƯỜNG BỘ"
    d.text((cx, cy - r * 0.46), top, font=small, fill=red + (130,), anchor="ms")
    d.text((cx, cy + r * 0.62), bottom, font=fonts.get("bold", 10), fill=red + (130,), anchor="ms")
    d.text((cx, cy + r * 0.86), f"{int(rng.integers(1, 40)):02d}", font=fonts.get("regular", 9),
           fill=red + (120,), anchor="ms")
    return Image.alpha_composite(img.convert("RGBA"), overlay).convert("RGB")


def _draw_signature(img: Image.Image, rng: np.random.Generator) -> Image.Image:
    """Nét ký tay màu xanh, vẽ đè lên dấu đỏ."""
    overlay = Image.new("RGBA", img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(overlay)
    x0, y0 = rng.uniform(600, 660), rng.uniform(425, 455)
    width = rng.uniform(200, 280)
    a1, a2 = rng.uniform(10, 26), rng.uniform(4, 12)
    p1, p2 = rng.uniform(0, 2 * math.pi), rng.uniform(0, 2 * math.pi)
    points = []
    for t in np.linspace(0, 1, 100):
        x = x0 + width * t
        y = y0 + a1 * math.sin(2 * math.pi * 1.7 * t + p1) + a2 * math.sin(2 * math.pi * 4.3 * t + p2)
        points.append((float(x), float(y)))
    color = BLUE_INK + (205,)
    d.line(points, fill=color, width=int(rng.integers(2, 4)), joint="curve")
    loop_x, loop_y = points[0]
    d.ellipse([loop_x - 22, loop_y - 13, loop_x + 9, loop_y + 9], outline=color, width=2)
    d.line([(x0 + width * 0.55, y0 + 42), (x0 + width, y0 + 36)], fill=color, width=2)
    return Image.alpha_composite(img.convert("RGBA"), overlay).convert("RGB")


def _label_value(d, fonts: Fonts, x: float, y: float, runs, value: str, size: int = 22) -> None:
    all_runs = list(runs) + [(" ", "regular"), (value, "bold")]
    _runs(d, x, y, all_runs, fonts, size)


# Nhãn từng trường: (chữ tiếng Việt, chú thích tiếng Anh in nghiêng).
FIELDS = {
    "brand": ("Nhãn hiệu ", "(Brand)"),
    "model": ("Số loại ", "(Model code)"),
    "engine": ("Số máy ", "(Engine N°)"),
    "chassis": ("Số khung ", "(Chassis N°)"),
    "color": ("Màu sơn ", "(Color)"),
    "seats_2021": ("Số chỗ ngồi ", "(Sit)"),
    "seats_2024": ("Số chỗ ngồi ", "(Seats)"),
    "type": ("Loại xe ", "(Type)"),
    "weight": ("Tải trọng ", "(Gross weight)"),
}

# Toạ độ chân chữ (anchor="ls") của hai mẫu thẻ. Mỗi dòng giữa thẻ có trường bên trái + bên phải (None = trống).
LAYOUT_SPECS = {
    "car_2021": {
        "text_size": 22, "value_size": 22, "plate_size": 58, "plate_note": "(N° plate)",
        "rows": {"name_label": 62, "name": 94, "addr_label": 132, "addr": 164},
        "field_rows": {
            205: ("brand", "model"), 236: ("engine", None), 267: ("chassis", None), 298: ("color", "seats_2021"),
        },
        "operation": 329, "plate_label": 358, "plate_note_y": 380, "plate_big": 452,
        "expiry_label": 508, "expiry": 536,
    },
    "car_2024": {
        "text_size": 21, "value_size": 21, "plate_size": 54, "plate_note": "(Number Plate)",
        "rows": {"name_label": 54, "name": 84, "addr_label": 116, "addr": 146},
        "field_rows": {
            182: ("brand", "model"), 211: ("engine", None), 240: ("chassis", None),
            269: ("type", "seats_2024"), 298: ("color", "weight"),
        },
        "operation": 327, "plate_label": 356, "plate_note_y": 379, "plate_big": 444,
        "expiry_label": 500, "expiry": 528,
    },
}
LEFT_X, RIGHT_X = 46, 515
PLATE_MARK_X = 320
VALUE_MAX_WIDTH = CARD_W - 110


def render_card(card: Card, fonts: Fonts, rng: np.random.Generator) -> np.ndarray:
    """Vẽ mặt sau cà vẹt, trả ảnh BGR chưa qua tăng cường (chụp ảnh / nghiêng / nhiễu)."""
    spec = LAYOUT_SPECS[card.layout]
    rows, text_size = spec["rows"], spec["text_size"]
    values = {
        "brand": card.brand, "model": card.model_code, "engine": card.engine, "chassis": card.chassis,
        "color": card.color, "type": card.vehicle_type, "weight": card.gross_weight,
        "seats_2021": str(card.seats), "seats_2024": str(card.seats),
    }

    img = _draw_guilloche(rng)
    img = _draw_watermark(img)
    d = ImageDraw.Draw(img)
    d.rectangle([0, 0, CARD_W - 1, CARD_H - 1], outline=(255, 255, 255), width=10)
    d.rectangle([11, 11, CARD_W - 12, CARD_H - 12], outline=(200, 164, 96), width=1)

    _runs(d, LEFT_X, rows["name_label"],
          [("Tên chủ xe ", "regular"), ("(Owner's full name)", "italic"), (":", "regular")], fonts, text_size)
    _runs(d, LEFT_X, rows["name"], [(card.owner, "bold")], fonts, text_size)
    _runs(d, LEFT_X, rows["addr_label"], [("Địa chỉ ", "regular"), ("(Address)", "italic"), (":", "regular")],
          fonts, text_size)
    d.text((LEFT_X, rows["addr"]), card.address,
           font=_fit_font(card.address, fonts, "bold", text_size - 1, VALUE_MAX_WIDTH), fill=INK, anchor="ls")

    for y, (left, right) in spec["field_rows"].items():
        for key, x in ((left, LEFT_X), (right, RIGHT_X)):
            if key:
                vi, en = FIELDS[key]
                _label_value(d, fonts, x, y, [(vi, "regular"), (en, "italic"), (":", "regular")],
                             values[key], size=spec["value_size"])

    _runs(d, LEFT_X, spec["operation"], [("Hoạt động trong phạm vi:", "regular")], fonts, text_size)
    _runs(d, LEFT_X, spec["plate_label"], [("Biển số đăng ký", "regular")], fonts, text_size)
    _runs(d, LEFT_X + 14, spec["plate_note_y"], [(spec["plate_note"], "italic")], fonts, 19)
    _runs(d, PLATE_MARK_X, spec["plate_note_y"] - 4, [(f"({card.series_mark})", "regular")], fonts, 20)
    _runs(d, LEFT_X, spec["expiry_label"], [("Giá trị đến ngày", "regular")], fonts, 21)
    _label_value(d, fonts, LEFT_X, spec["expiry"], [("(Date of expiry):", "italic")],
                 card.expiry_date.strftime("%d/%m/%Y"), size=20)

    # Ngày cấp nằm bên phải, cùng dòng với "Biển số đăng ký"; chức danh ở dưới, đè lên dấu đỏ.
    date_text = (f"{card.city}, ngày {card.issue_date.day:02d} tháng {card.issue_date.month:02d} "
                 f"năm {card.issue_date.year}")
    date_font = fonts.get("bold", 17)
    d.text((CARD_W - 32 - date_font.getlength(date_text), spec["plate_label"]), date_text,
           font=date_font, fill=INK, anchor="ls")
    _runs(d, 735, spec["plate_note_y"] + 20, [("TRƯỞNG PHÒNG", "bold")], fonts, 18)
    _runs(d, 735, spec["plate_note_y"] + 42, [(card.rank + " " + card.officer, "bold")], fonts, 13, fill=RED_INK)

    d.text((44, spec["plate_big"]), card.plate, font=fonts.get("bold", spec["plate_size"]), fill=INK, anchor="ls")
    _draw_qr(img, card)

    img = _draw_stamp(img, rng, fonts)
    img = _draw_signature(img, rng)
    return cv2.cvtColor(np.array(img), cv2.COLOR_RGB2BGR)


# ───────────────────────── tăng cường kiểu ảnh chụp ─────────────────────────

BACKDROPS = ((26, 24, 22), (34, 26, 20), (72, 40, 30), (58, 44, 34), (88, 30, 28), (44, 48, 52), (96, 72, 52))


def _photo_background(rng: np.random.Generator, size: tuple[int, int]) -> np.ndarray:
    """Nền tối kiểu mặt bàn gỗ / vải đỏ / nhựa, có vân nhiễu mịn (BGR)."""
    w, h = size
    base = np.array(BACKDROPS[int(rng.integers(len(BACKDROPS)))], np.float32)
    noise = rng.normal(0, 6, (h, w, 1)).astype(np.float32)
    bg = np.clip(base[None, None, :] + noise, 0, 255).astype(np.uint8)
    if rng.random() < 0.5:                                     # vân gỗ: sóng dọc
        phase = rng.uniform(0, math.pi)
        wave = np.sin(np.linspace(phase, phase + rng.uniform(6, 18), w))[None, :, None]
        bg = np.clip(bg.astype(np.float32) + wave * 9, 0, 255).astype(np.uint8)
    return bg


def _perspective_warp(card: np.ndarray, rng: np.random.Generator) -> np.ndarray:
    """Đặt thẻ lên nền, nghiêng phối cảnh nhẹ (±8°) như cầm điện thoại chụp."""
    h, w = card.shape[:2]
    margin_x, margin_y = int(w * 0.10), int(h * 0.10)
    canvas_w, canvas_h = w + 2 * margin_x, h + 2 * margin_y
    canvas = _photo_background(rng, (canvas_w, canvas_h))
    jitter = rng.uniform(-0.035, 0.035, (4, 2)).astype(np.float32)
    src = np.float32([(0, 0), (w, 0), (w, h), (0, h)])
    dst = (np.float32([(margin_x, margin_y), (margin_x + w, margin_y),
                       (margin_x + w, margin_y + h), (margin_x, margin_y + h)])
           + jitter * np.float32([w, h]))
    matrix = cv2.getPerspectiveTransform(src, dst)
    warped = cv2.warpPerspective(card, matrix, (canvas_w, canvas_h), flags=cv2.INTER_AREA,
                                 borderMode=cv2.BORDER_TRANSPARENT)
    mask = cv2.warpPerspective(np.full((h, w), 255, np.uint8), matrix, (canvas_w, canvas_h),
                               flags=cv2.INTER_NEAREST)
    out = canvas.copy()
    out[mask > 0] = warped[mask > 0]
    return out


def _rotate(card: np.ndarray, rng: np.random.Generator) -> np.ndarray:
    angle = float(rng.uniform(-5, 5))
    h, w = card.shape[:2]
    matrix = cv2.getRotationMatrix2D((w / 2, h / 2), angle, 1.0)
    cos, sin = abs(matrix[0, 0]), abs(matrix[0, 1])
    new_w, new_h = int(h * sin + w * cos), int(h * cos + w * sin)
    matrix[0, 2] += new_w / 2 - w / 2
    matrix[1, 2] += new_h / 2 - h / 2
    return cv2.warpAffine(card, matrix, (new_w, new_h), flags=cv2.INTER_LINEAR,
                          borderMode=cv2.BORDER_REPLICATE)


def _glare(image: np.ndarray, rng: np.random.Generator) -> np.ndarray:
    h, w = image.shape[:2]
    overlay = image.astype(np.float32)
    cx, cy = rng.uniform(0.15, 0.85) * w, rng.uniform(0.1, 0.9) * h
    radius = rng.uniform(0.08, 0.22) * w
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    # đốm sáng elip, mép mềm
    r2 = ((xx - cx) / (radius * rng.uniform(0.7, 1.4))) ** 2 + ((yy - cy) / radius) ** 2
    spot = np.exp(-r2 * 2.2)[..., None]
    strength = rng.uniform(70, 145)
    overlay += spot * strength
    if rng.random() < 0.45:                                    # vệt phản chiếu của túi nilon
        y0 = rng.uniform(0.1, 0.9) * h
        band = np.exp(-(((yy - y0 - 0.15 * (xx - w / 2) / w * h) / (0.045 * h)) ** 2))[..., None]
        overlay += band * rng.uniform(30, 70)
    return np.clip(overlay, 0, 255).astype(np.uint8)


def augment(card: np.ndarray, rng: np.random.Generator) -> np.ndarray:
    """Biến thẻ phẳng thành ảnh chụp: nền + phối cảnh + xoay + sáng/mờ/nhiễu + ánh sáng + JPEG."""
    image = _perspective_warp(card, rng)
    image = _rotate(image, rng)

    if rng.random() < 0.5:
        image = cv2.GaussianBlur(image, (0, 0), rng.uniform(0.4, 1.6))
    if rng.random() < 0.3:
        image = cv2.blur(image, (rng.integers(2, 4), rng.integers(2, 4)))

    alpha = rng.uniform(0.85, 1.22)                            # độ tương phản
    beta = rng.uniform(-32, 22)                                # độ sáng
    image = cv2.convertScaleAbs(image, alpha=alpha, beta=beta)

    if rng.random() < 0.55:
        image = _glare(image, rng)
    if rng.random() < 0.5:
        image = np.clip(image.astype(np.float32) + rng.normal(0, rng.uniform(1.5, 6.0), image.shape), 0, 255)
        image = image.astype(np.uint8)

    if rng.random() < 0.10:                                    # thử thách xoay hướng 90/180°
        image = np.ascontiguousarray(np.rot90(image, int(rng.integers(1, 4))))
    return image


def write_jpeg(image: np.ndarray, path: Path, rng: np.random.Generator) -> None:
    quality = int(rng.integers(40, 91))
    ok, buf = cv2.imencode(".jpg", image, [cv2.IMWRITE_JPEG_QUALITY, quality])
    if not ok:
        raise RuntimeError(f"không mã hoá được JPEG cho {path}")
    buf.tofile(str(path))


# ───────────────────────── CLI ─────────────────────────

def generate(out_dir: Path, count: int, seed: int = 1, font_dir: Path = DEFAULT_FONT_DIR) -> list[dict[str, str]]:
    """Sinh `count` ảnh + labels.csv, trả về các dòng nhãn."""
    fonts = Fonts(find_fonts(font_dir))
    images_dir = out_dir / "images"
    images_dir.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(seed)
    rows = []
    for index in range(1, count + 1):
        file_name = f"{index:06d}.jpg"
        layout = LAYOUTS[int(rng.integers(len(LAYOUTS)))]
        card = make_card(rng, layout)
        image = render_card(card, fonts, rng)
        write_jpeg(augment(image, rng), images_dir / file_name, rng)
        rows.append({"file": file_name, "brand": card.brand, "model_code": card.model_code,
                     "color": card.color, "plate": card.plate, "layout": layout})
    with (out_dir / "labels.csv").open("w", newline="", encoding="utf-8") as fh:
        writer = csv.DictWriter(fh, fieldnames=LABEL_FIELDS)
        writer.writeheader()
        writer.writerows(rows)
    return rows


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(description="Sinh cà vẹt ô tô Việt Nam giả để kiểm tra bộ đọc.")
    parser.add_argument("--out", type=Path, required=True, help="thư mục đầu ra (images/ + labels.csv)")
    parser.add_argument("--count", type=int, default=300, help="số ảnh (mặc định 300)")
    parser.add_argument("--seed", type=int, default=1, help="seed ngẫu nhiên (mặc định 1)")
    parser.add_argument("--font-dir", type=Path, default=DEFAULT_FONT_DIR,
                        help="thư mục chứa times.ttf, timesbd.ttf, timesi.ttf (mặc định C:/Windows/Fonts)")
    args = parser.parse_args(argv)
    if args.count < 1:
        parser.error("--count phải >= 1")
    rows = generate(args.out, args.count, args.seed, args.font_dir)
    print(f"đã ghi {len(rows)} ảnh vào {args.out / 'images'} và nhãn {args.out / 'labels.csv'}")


if __name__ == "__main__":
    main()
