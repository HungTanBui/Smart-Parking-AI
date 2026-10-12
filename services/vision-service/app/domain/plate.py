"""Luật biển số xe Việt Nam – lõi nghiệp vụ, chỉ dùng thư viện chuẩn.

Nhận các đoạn chữ OCR đọc được (kèm độ tin cậy, vị trí) → chọn cách ghép + sửa lỗi OCR ít tốn kém nhất sao cho
khớp một mẫu biển hợp lệ → trả biển đã định dạng và mức tin cậy (high / medium / low).
"""
from __future__ import annotations

import itertools
import re
from dataclasses import dataclass
from enum import Enum

# Mã tỉnh/thành đang cấp biển (2 số đầu).
VALID_PROVINCES = frozenset({
    "11", "12", "14", "15", "16", "17", "18", "19",
    "20", "21", "22", "23", "24", "25", "26", "27", "28", "29", "30", "31", "32", "33", "34", "35", "36", "37", "38", "39",
    "40", "43", "47", "48", "49",
    "50", "51", "52", "53", "54", "55", "56", "57", "58", "59",
    "60", "61", "62", "63", "64", "65", "66", "67", "68", "69",
    "70", "71", "72", "73", "74", "75", "76", "77", "78", "79",
    "80",                                               # xe cơ quan Trung ương (Cục CSGT cấp)
    "81", "82", "83", "84", "85", "86", "88", "89",
    "90", "92", "93", "94", "95", "97", "98", "99",
})

# Chữ cái seri biển số VN không dùng I, J, O, Q, W (dễ nhầm với 1, 0...). OCR đọc ra các chữ này thì phải sửa.
SERIES_LETTERS = frozenset("ABCDEFGHKLMNPRSTUVXYZ")

# Ngưỡng tin cậy của từng ký tự OCR: dưới ngưỡng mới thử sửa sang ký tự hay bị nhầm.
CORRECTION_THRESHOLD = 0.75
LOW_SEGMENT_CONFIDENCE = 0.50
LOW_AVERAGE_CONFIDENCE = 0.60
# Ký tự thừa ở đầu / cuối (tem dán, ốc, viền biển bị đọc thành chữ) chỉ bị bỏ khi model không chắc về nó.
EDGE_NOISE_MAX_CONFIDENCE = 0.90
# 2^n tổ hợp đoạn chữ: giới hạn để một ảnh nhiều chữ (biển quảng cáo, áo...) không làm treo server.
MAX_SEGMENTS = 8

TO_DIGIT = {"O": "0", "Q": "0", "D": "0", "I": "1", "L": "1", "T": "1", "Z": "2", "E": "3", "A": "4",
            "S": "5", "G": "6", "U": "6", "B": "38", "F": "7"}
TO_LETTER = {"0": "D", "1": "T", "2": "Z", "3": "BE", "4": "A", "5": "S", "6": "G", "7": "FT", "8": "B"}
DIGIT_TYPOS = {"7": "21", "2": "7", "1": "7", "3": "8", "8": "30", "5": "6", "6": "5"}
LETTER_TYPOS = {"F": "E", "E": "F", "O": "D", "I": "TL", "J": "U", "Q": "D", "W": "V"}


class ConfidenceStatus(str, Enum):
    HIGH = "high"
    MEDIUM = "medium"
    LOW = "low"


@dataclass(frozen=True)
class TextSegment:
    """Một đoạn chữ OCR đọc được. box = (x1, y1, x2, y2) trong ảnh biển số, nếu có.
    char_confidences: độ tin cậy từng ký tự của text, nếu bộ đọc cho biết (không thì dùng chung confidence)."""
    text: str
    confidence: float
    box: tuple[float, float, float, float] | None = None
    char_confidences: tuple[float, ...] = ()


@dataclass(frozen=True)
class PlateReading:
    success: bool
    formatted_plate: str = ""
    confidence_status: ConfidenceStatus = ConfidenceStatus.LOW
    average_confidence: float = 0.0
    corrected: bool = False                # có sửa ký tự OCR để khớp mẫu biển
    error_code: str | None = None          # INVALID_PATTERN | LOW_CONFIDENCE

    @property
    def is_trustworthy(self) -> bool:
        """Đủ tin để tự động mở barrier / tính tiền; ngược lại cần nhân viên xác nhận."""
        return self.success and self.confidence_status is not ConfidenceStatus.LOW


def normalize(text: str | None) -> str:
    return re.sub(r"[^A-Z0-9]", "", (text or "").upper())


def _fmt_one_letter(s: str) -> str:          # 30V-5759 · 51F-888.38
    return f"{s[:3]}-{s[3:]}" if len(s) == 7 else f"{s[:3]}-{s[3:6]}.{s[6:]}"


def _fmt_four_head(s: str) -> str:           # 51LD-1234 · 51LD-123.45 · 59X1-123.45
    return f"{s[:4]}-{s[4:]}" if len(s) == 8 else f"{s[:4]}-{s[4:7]}.{s[7:]}"


# (mẫu D=số / L=chữ, cách định dạng). Mẫu 8 ký tự "DDLDDDDD" có thể là ô tô (51F-888.38) hoặc xe máy cũ (59X1-1234).
_TEMPLATES = [
    ("DDLDDDD", _fmt_one_letter),
    ("DDLDDDDD", None),
    ("DDLLDDDD", _fmt_four_head),
    ("DDLLDDDDD", _fmt_four_head),
    ("DDLDDDDDD", _fmt_four_head),
]


def _candidates(char: str, conf: float, kind: str) -> list[tuple[str, float]]:
    """Các ký tự có thể đúng tại vị trí này, kèm 'chi phí' sửa (0 = giữ nguyên)."""
    unsure = conf < CORRECTION_THRESHOLD
    if kind == "D":
        if char.isdigit():
            return [(char, 0.0)] + ([(alt, conf) for alt in DIGIT_TYPOS.get(char, "")] if unsure else [])
        return [(alt, conf) for alt in TO_DIGIT.get(char, "")] if unsure else []
    if char.isalpha():
        keep = [(char, 0.0)] if char in SERIES_LETTERS else []
        # Chữ không thể có trên biển (I, O, Q...) luôn phải sửa, kể cả khi OCR rất tự tin.
        fixes = LETTER_TYPOS.get(char, "") if (unsure or not keep) else ""
        return keep + [(alt, conf if keep else max(conf, 0.5)) for alt in fixes if alt in SERIES_LETTERS]
    return [(alt, conf) for alt in TO_LETTER.get(char, "") if alt in SERIES_LETTERS] if unsure else []


def _best_fit(text: str, confs: list[float], template: str) -> tuple[str | None, float]:
    options = []
    for char, conf, kind in zip(text, confs, template):
        cands = _candidates(char, conf, kind)
        if not cands:
            return None, float("inf")
        options.append(cands)
    best, best_cost = None, float("inf")
    for combo in itertools.product(*options):
        candidate = "".join(c for c, _ in combo)
        if candidate[:2] not in VALID_PROVINCES:
            continue
        cost = sum(c for _, c in combo)
        if cost < best_cost:
            best, best_cost = candidate, cost
    return best, best_cost


def _reading_order(segments: list[TextSegment]) -> list[TextSegment]:
    """Biển 2 dòng: trên xuống dưới, trái sang phải (cần box). Không có box thì giữ thứ tự OCR trả về."""
    if not segments or any(s.box is None for s in segments):
        return segments
    lines: list[list[TextSegment]] = []
    for seg in sorted(segments, key=lambda s: s.box[1]):
        y1, y2 = seg.box[1], seg.box[3]
        for line in lines:
            ry1, ry2 = line[0].box[1], line[0].box[3]
            overlap = min(y2, ry2) - max(y1, ry1)
            if overlap > 0.4 * min(y2 - y1, ry2 - ry1) > 0:
                line.append(seg)
                break
        else:
            lines.append([seg])
    lines.sort(key=lambda line: sum(s.box[1] for s in line) / len(line))
    return [s for line in lines for s in sorted(line, key=lambda s: s.box[0])]


def parse_plate(segments: list[TextSegment], square_plate: bool | None = None) -> PlateReading:
    """
    square_plate: biển vuông/2 dòng (xe máy, biển xanh/vàng 2 dòng) hay biển dài 1 dòng – dùng để phân biệt mẫu
    8 ký tự (59X1-1234 với 51F-888.38). None = không biết.
    """
    cleaned = [TextSegment(normalize(s.text), s.confidence, s.box,
                           s.char_confidences if len(s.char_confidences) == len(normalize(s.text)) else ())
               for s in segments]
    cleaned = [s for s in cleaned if s.text]
    if not cleaned:
        return PlateReading(success=False, error_code="INVALID_PATTERN")
    if len(cleaned) > MAX_SEGMENTS:
        cleaned = sorted(cleaned, key=lambda s: s.confidence, reverse=True)[:MAX_SEGMENTS]
    ordered = _reading_order(cleaned)

    subsets = [[ordered[j] for j in range(len(ordered)) if mask >> j & 1] for mask in range(1, 1 << len(ordered))]
    confident = [sub for sub in subsets if all(s.confidence >= LOW_SEGMENT_CONFIDENCE for s in sub)]
    risky = [sub for sub in subsets if sub not in confident]

    results = _fit_subsets(confident, square_plate) or _fit_subsets(risky, square_plate)
    if not results:
        top = max(s.confidence for s in cleaned)
        return PlateReading(success=False, error_code="INVALID_PATTERN" if top >= LOW_SEGMENT_CONFIDENCE else "LOW_CONFIDENCE")

    results.sort(key=lambda r: (r[1], -len(r[0]), -r[2]))
    plate, cost, avg, used = results[0]
    min_seg = min(s.confidence for s in used)
    if min_seg < CORRECTION_THRESHOLD:
        status = ConfidenceStatus.MEDIUM
    else:
        status = ConfidenceStatus.HIGH
    # Các trường hợp dưới đây đều là "đoán": trên bộ eval, cả 3 ca đọc sai mà vẫn được tự động chấp nhận đều thuộc
    # nhóm này (29T-0613, 18DF-557.75 do sửa ký tự; 82FF-222.27 seri 2 chữ). Đoán sai ở cổng bãi tệ hơn hỏi lại.
    if (min_seg < LOW_SEGMENT_CONFIDENCE or avg < LOW_AVERAGE_CONFIDENCE
            or cost > 0                                                        # đã phải sửa ký tự OCR
            or (_is_two_letter_series(plate) and status is not ConfidenceStatus.HIGH)):   # seri LD, NG... hiếm gặp
        status = ConfidenceStatus.LOW
    return PlateReading(success=True, formatted_plate=plate, confidence_status=status,
                        average_confidence=avg, corrected=cost > 0)


def _fit_subsets(subsets: list[list[TextSegment]], square_plate: bool | None):
    found = []
    for sub in subsets:
        lines = [s.text for s in sub]
        text = "".join(lines)
        per_char = all(s.char_confidences for s in sub)
        confs = [c for s in sub for c in (s.char_confidences or (s.confidence,) * len(s.text))]
        average = sum(s.confidence for s in sub for _ in s.text) / len(text)
        # (các dòng chữ, độ tin cậy từng ký tự, chi phí đã mất): nguyên văn + bản bỏ ký tự thừa ở đầu / cuối mà model
        # không chắc.
        variants = [(lines, confs, 0.0)]
        if per_char and len(text) > 1:
            if confs[0] < EDGE_NOISE_MAX_CONFIDENCE:
                variants.append(([lines[0][1:], *lines[1:]], confs[1:], max(confs[0], 0.01)))
            if confs[-1] < EDGE_NOISE_MAX_CONFIDENCE:
                variants.append(([*lines[:-1], lines[-1][:-1]], confs[:-1], max(confs[-1], 0.01)))
        for variant, char_confs, spent in variants:
            chars = "".join(variant)
            for template, formatter in _TEMPLATES:
                if len(chars) != len(template):
                    continue
                fitted, cost = _best_fit(chars, char_confs, template)
                if fitted is None:
                    continue
                if formatter is None:   # 8 ký tự: xe máy cũ hay ô tô?
                    formatter = _fmt_four_head if _looks_like_motorbike(variant, square_plate) else _fmt_one_letter
                found.append((formatter(fitted), cost + spent, average, sub))
    return found


def _looks_like_motorbike(lines: list[str], square_plate: bool | None) -> bool:
    """
    8 ký tự DDLDDDDD: xe máy cũ (dòng trên 4 ký tự "59X1" / dòng dưới "1234") hay ô tô (dòng trên 3 ký tự "29A" /
    "061.31" – cả biển 1 dòng "51F-888.38"). Ưu tiên cách OCR tách dòng; biển 2 dòng ô tô cũng vuông nên tỉ lệ khung
    ảnh chỉ dùng khi không còn dấu hiệu nào khác. Cả 8 ký tự nằm trên MỘT dòng thì là biển dài của ô tô dù khung ảnh
    gần vuông (biển chụp nghiêng) – biển xe máy luôn 2 dòng.
    """
    lines = [line for line in lines if line]
    if len(lines) == 1:
        return False
    if len(lines) >= 2:
        first = lines[0]
        if len(first) == 3:
            return False
        if len(first) == 4 or (len(first) == 2 and len(lines[1]) == 2):
            return True
    return bool(square_plate)


def _is_two_letter_series(formatted: str) -> bool:
    head = normalize(formatted)[:4]
    return len(head) == 4 and head[2].isalpha() and head[3].isalpha()


def same_plate(a: str | None, b: str | None) -> bool:
    return bool(a) and normalize(a) == normalize(b)
