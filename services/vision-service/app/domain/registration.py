"""Đọc giấy đăng ký xe (cà vẹt) từ các ô chữ OCR – lõi nghiệp vụ, chỉ dùng thư viện chuẩn.

Chỉ lấy đúng 4 trường: biển số, nhãn hiệu, số loại, màu sơn. Họ tên chủ xe, địa chỉ, số máy, số khung là dữ liệu
cá nhân: module này chỉ nhận ra NHÃN của chúng để biết giá trị đứng ở đâu và dừng đọc, không bao giờ lấy giá trị.

Nhãn trên giấy luôn song ngữ, phần tiếng Anh trong ngoặc là mỏ neo đáng tin: "Nhãn hiệu(Brand): ISUZU". OCR hay đọc
sai ("Nhan hiet( Brand)", "Sj loai(Model code)") nên nhãn được so khớp mờ bằng difflib. Engine OCR có thể đổi → mọi thứ
ở đây chỉ phụ thuộc danh sách `TextBox`.
"""
from __future__ import annotations

import itertools
import re
import unicodedata
from dataclasses import dataclass
from difflib import SequenceMatcher

from app.domain.plate import CORRECTION_THRESHOLD, TextSegment, normalize, parse_plate

Box = tuple[float, float, float, float]   # x1, y1, x2, y2 (pixel)

# Nhãn: ngưỡng giống nhau tối thiểu (difflib) cho phần tiếng Anh / tiếng Việt. Phần tiếng Việt chặt hơn vì giá trị cũng
# có thể trông giống nhãn ("SOLATI" ~ "SO LOAI" = 0,83).
ENGLISH_LABEL_THRESHOLD = 0.78
VIETNAMESE_LABEL_THRESHOLD = 0.85
MAX_GAP_HEIGHTS = 8.0           # giá trị cách nhãn quá 8 lần chiều cao chữ thì không còn là "bên phải nhãn"
MAX_VALUE_PARTS = 4
PLATE_ZONE_HEIGHTS = 8.0        # biển số in to dưới nhãn, trong vòng 8 lần chiều cao nhãn
MAX_PLATE_CANDIDATES = 6
REREAD_CAP = CORRECTION_THRESHOLD - 0.05    # hạ độ tin cậy để parse_plate chịu sửa O→0, I→1...
PLATE_REVIEW_CONFIDENCE = 0.80
MODEL_REVIEW_CONFIDENCE = 0.70
TEXT_REVIEW_CONFIDENCE = 0.50
BRAND_CONFIDENT = 0.85          # khớp từ vựng ≥ mức này mới khỏi cần xem lại
BRAND_MIN = 0.72
COLOR_MIN = 0.70
COLOR_CONFIDENT = 0.85


@dataclass(frozen=True)
class CharBox:
    """Một ký tự trong ô chữ (engine nào trả được thì có): vị trí thật + độ tin cậy riêng của ký tự đó."""
    text: str
    box: Box
    confidence: float


@dataclass(frozen=True)
class TextBox:
    """Một ô chữ OCR đọc được; box = (x1, y1, x2, y2) theo ảnh đưa vào bộ đọc. chars: từng ký tự (cùng thứ tự với
    text, bỏ khoảng trắng) khi engine trả được – để biết chính xác giá trị bắt đầu ở đâu sau nhãn; rỗng = không có."""
    text: str
    box: Box
    confidence: float
    chars: tuple[CharBox, ...] = ()


@dataclass(frozen=True)
class FieldReading:
    """Một trường: value None = không đọc được (luôn cần nhân viên nhập / xem lại). box = vùng chứa giá trị (kể cả khi
    đọc không ra) để đọc lại bản cắt."""
    value: str | None = None
    confidence: float = 0.0
    needs_review: bool = True
    box: Box | None = None
    snap_score: float = 0.0  # Vocabulary evidence, independent of OCR character confidence; unknown = 0.


EMPTY = FieldReading()


@dataclass(frozen=True)
class RegistrationFields:
    plate: FieldReading = EMPTY
    brand: FieldReading = EMPTY
    model_code: FieldReading = EMPTY
    color: FieldReading = EMPTY
    anchors: int = 0        # số loại nhãn khác nhau tìm thấy (kể cả nhãn ta không lấy giá trị) – dùng đoán ảnh có xoay không

    @property
    def found(self) -> int:
        return sum(1 for f in (self.plate, self.brand, self.model_code, self.color) if f.value)


# ───────────────────────────── Chuẩn hoá chữ ─────────────────────────────

# Nhầm lẫn OCR hay gặp khi so nhãn / từ vựng (chỉ áp cho chữ cái, không dùng cho số loại hay biển số).
_CONFUSIONS = str.maketrans({"0": "O", "1": "I", "5": "S", "8": "B", "|": "I", "!": "I"})


def _strip_char(ch: str) -> str:
    if ch in "đĐ":
        return "d" if ch == "đ" else "D"
    base = "".join(c for c in unicodedata.normalize("NFD", ch) if not unicodedata.combining(c))
    return base[:1] or ch


def strip_accents(text: str) -> str:
    """Bỏ dấu tiếng Việt, giữ nguyên độ dài và hoa/thường (mỗi ký tự ra đúng một ký tự)."""
    return "".join(_strip_char(ch) for ch in text)


def fold(text: str) -> str:
    """Bỏ dấu, viết hoa, gộp các nhầm lẫn OCR (0→O, 1→I, 5→S...). Giữ nguyên độ dài để đổi chỉ số về chuỗi gốc."""
    return "".join(_strip_char(ch).upper()[:1] for ch in text).translate(_CONFUSIONS)


def _compact(text: str) -> tuple[str, list[int]]:
    """Chỉ giữ chữ + số đã `fold`; trả kèm chỉ số của từng ký tự trong chuỗi gốc."""
    chars, index = [], []
    for i, ch in enumerate(fold(text)):
        if ch.isascii() and ch.isalnum():
            chars.append(ch)
            index.append(i)
    return "".join(chars), index


# ───────────────────────────── Nhãn (mỏ neo) ─────────────────────────────

# tên nhãn → (khoá tiếng Anh, khoá tiếng Việt), đều ở dạng compact. Bốn nhãn đầu là trường cần lấy; các nhãn sau chỉ để
# biết chỗ dừng (và loại khỏi vùng tìm biển số), KHÔNG lấy giá trị.
LABELS: dict[str, tuple[tuple[str, ...], tuple[str, ...]]] = {
    "brand": (("BRAND",), ("NHANHIEU",)),
    "model_code": (("MODELCODE",), ("SOLOAI",)),
    "color": (("COLOR",), ("MAUSON",)),
    "plate": (("NUMBERPLATE", "NPLATE", "PLATE"), ("BIENSODANGKY",)),
    "engine": (("ENGINE",), ("SOMAY",)),
    "chassis": (("CHASSIS",), ("SOKHUNG",)),
    "seats": ((), ("SOCHONGOI",)),      # khoá tiếng Anh "SIT" quá ngắn, khớp mờ sẽ dính nhiều chữ khác
    "owner": (("OWNER",), ("TENCHUXE", "CHUSOHUU")),
    "address": (("ADDRESS",), ("DIACHI",)),
    "capacity": (("CAPACITY",), ("DUNGTICH",)),
    "scope": ((), ("HOATDONGTRONGPHAMVI",)),
}


@dataclass(frozen=True)
class _Anchor:
    label: str
    start: int      # chỉ số trong text gốc của ô: nhãn bắt đầu
    end: int        # nhãn kết thúc (giá trị nằm sau đây)
    score: float


def _match_key(compact: str, key: str, threshold: float) -> tuple[float, int, int] | None:
    """Đoạn của `compact` giống `key` nhất (≥ ngưỡng): (điểm, đầu, cuối). Cùng điểm thì lấy đoạn nằm sau."""
    n = len(key)
    if len(compact) < max(3, n - 1):
        return None
    matcher = SequenceMatcher(None)
    matcher.set_seq2(key)
    best: tuple[float, int, int] | None = None
    for size in range(max(3, n - 1), n + 2):
        for start in range(len(compact) - size + 1):
            matcher.set_seq1(compact[start:start + size])
            if matcher.real_quick_ratio() < threshold or matcher.quick_ratio() < threshold:
                continue
            score = matcher.ratio()
            if score >= threshold and (best is None or (score, start + size) > (best[0], best[2])):
                best = (score, start, start + size)
    return best


def _anchors_in(text: str) -> list[_Anchor]:
    compact, index = _compact(text)
    found: list[_Anchor] = []
    for name, (english, vietnamese) in LABELS.items():
        matches = []
        for keys, threshold in ((english, ENGLISH_LABEL_THRESHOLD), (vietnamese, VIETNAMESE_LABEL_THRESHOLD)):
            for key in keys:
                match = _match_key(compact, key, threshold)
                if match:
                    matches.append(match)
        if not matches:
            continue
        best = max(matches, key=lambda m: (m[0], m[2]))
        # Nhãn bắt đầu từ phần tiếng Việt nằm ngay trước phần tiếng Anh; khớp nằm SAU (giá trị trông giống nhãn) bỏ qua.
        start = min([m[1] for m in matches if m[2] <= best[1] + 2] + [best[1]])
        found.append(_Anchor(name, index[start], index[best[2] - 1] + 1, best[0]))
    kept: list[_Anchor] = []
    for anchor in sorted(found, key=lambda a: -a.score):      # hai nhãn chồng lên nhau → giữ nhãn khớp hơn
        if all(anchor.end <= k.start or anchor.start >= k.end for k in kept):
            kept.append(anchor)
    kept.sort(key=lambda a: a.start)
    # Nhãn thứ hai trở đi trong cùng một ô phải sát dấu "(" ")" ":" của nhãn – không thì đó là giá trị trông giống nhãn
    # ("Màu sơn (Color): Tráng Đen": "TRANGDEN" ~ "BRAND").
    return kept[:1] + [a for a in kept[1:]
                       if "(" in text[max(0, a.start - 2):a.start + 1] or _CLOSE.search(text[a.end:a.end + 3])]


_CLOSE = re.compile(r"[):]")
# Ô chữ trông như một nhãn khác ("Số chỗ ngồi (Sit):16", "Tải trọng(Gross weight):") – giá trị dừng tại đây.
_LABEL_LIKE = re.compile(r"\([^()]{2,30}\)\s*:")


_LEAD = re.compile(r"^[\s)\]}:;,.|\-_=]+")
_REMAINDER = re.compile(r"\(?([^()]{0,24})\)")


def _is_label_remainder(label: str, inner: str) -> bool:
    compact, _ = _compact(inner)
    if not compact:
        return True
    english, vietnamese = LABELS[label]
    return any(SequenceMatcher(None, compact, key).ratio() >= 0.6 for key in english + vietnamese)


def _clean_tail(label: str, tail: str) -> tuple[str, int]:
    """Phần chữ sau nhãn → (giá trị, vị trí bắt đầu trong `tail`). Bỏ dấu ")" ":" còn sót và phần tiếng Anh của nhãn
    nếu mỏ neo chỉ khớp phần tiếng Việt ("(Model code): FCX")."""
    def skip(text: str, offset: int) -> tuple[str, int]:
        m = _LEAD.match(text)
        n = m.end() if m else 0
        return text[n:], offset + n

    text, offset = skip(tail, 0)
    m = _REMAINDER.match(text)
    if m and _is_label_remainder(label, m.group(1)):
        text, offset = skip(text[m.end():], offset + m.end())
    return text.rstrip(" |:;"), offset


# ───────────────────────────── Dòng chữ & giá trị cạnh nhãn ─────────────────────────────

@dataclass(frozen=True)
class _Part:
    text: str
    box: Box
    confidence: float


def _union(boxes: list[Box]) -> Box | None:
    if not boxes:
        return None
    return (min(b[0] for b in boxes), min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes))


def _group_lines(boxes: list[TextBox]) -> list[list[int]]:
    """Gom các ô cùng dòng (chồng nhau theo chiều dọc), mỗi dòng sắp từ trái sang phải."""
    lines: list[list[int]] = []
    for i in sorted(range(len(boxes)), key=lambda i: boxes[i].box[1] + boxes[i].box[3]):
        y1, y2 = boxes[i].box[1], boxes[i].box[3]
        for line in lines:
            ly1 = sum(boxes[j].box[1] for j in line) / len(line)
            ly2 = sum(boxes[j].box[3] for j in line) / len(line)
            if min(y2, ly2) - max(y1, ly1) > 0.5 * min(y2 - y1, ly2 - ly1) > 0:
                line.append(i)
                break
        else:
            lines.append([i])
    for line in lines:
        line.sort(key=lambda j: boxes[j].box[0])
    lines.sort(key=lambda line: sum(boxes[j].box[1] for j in line) / len(line))
    return lines


def _slice_box(box: Box, length: int, start: float) -> Box:
    """Ước vùng của phần chữ bắt đầu ở ký tự `start` trong một ô dài `length` ký tự (chữ coi như đều nhau)."""
    x1, y1, x2, y2 = box
    if length <= 0:
        return box
    return (min(x2, x1 + max(0.0, start - 0.5) * (x2 - x1) / length), y1, x2, y2)


def _value_box_and_confidence(box: TextBox, start: int, stop: int) -> tuple[Box, float]:
    """Cắt vùng và tính độ tin cậy của đoạn text[start:stop] trong box.

    Nếu box có `chars`:
    - vùng = union của các CharBox thuộc đoạn (ánh xạ chỉ số text gốc → chỉ số ký tự không khoảng trắng trong chars);
    - độ tin cậy = min confidence của các CharBox này (một ký tự xấu kéo giảm độ tin cậy của cả giá trị).
    Nếu không có chars (hoặc không khớp được ký tự nào):
    - vùng = ước lượng _slice_box;
    - độ tin cậy = box.confidence.
    """
    if box.chars:
        mapping = {}
        c_idx = 0
        for t_idx, ch in enumerate(box.text):
            if not ch.isspace():
                mapping[t_idx] = c_idx
                c_idx += 1
        val_chars = [box.chars[mapping[t]] for t in range(start, stop)
                     if t in mapping and mapping[t] < len(box.chars)]
        if val_chars:
            return _union([c.box for c in val_chars]), min(c.confidence for c in val_chars)
    return _slice_box(box.box, len(box.text), start), box.confidence


def _value_parts(boxes: list[TextBox], anchors: list[list[_Anchor]], i: int, k: int, line: list[int],
                 anchored: set[int]) -> list[_Part]:
    """Giá trị của nhãn thứ k trong ô i: phần chữ sau nhãn trong cùng ô, nếu chưa có / chưa hết thì các ô bên phải trên
    cùng dòng cho tới nhãn kế tiếp."""
    box, per = boxes[i], anchors[i]
    anchor = per[k]
    end = per[k + 1].start if k + 1 < len(per) else len(box.text)
    tail, offset = _clean_tail(anchor.label, box.text[anchor.end:end])
    parts: list[_Part] = []
    if tail:
        start = anchor.end + offset
        stop = start + len(tail)
        part_box, part_conf = _value_box_and_confidence(box, start, stop)
        parts.append(_Part(tail, part_box, part_conf))
    if k + 1 < len(per):
        return parts
    height = max(box.box[3] - box.box[1], 1.0)
    previous = box.box
    for j in line[line.index(i) + 1:]:
        if j in anchored or len(parts) >= MAX_VALUE_PARTS:
            break
        other = boxes[j]
        if _LABEL_LIKE.search(other.text):
            break
        # Ảnh nghiêng: dòng dưới ("Hoạt động trong phạm vi") có thể bị gom chung dòng – ô không thật sự nằm bên phải
        # thì bỏ qua.
        if other.box[0] < previous[2] - 0.5 * height:
            continue
        if other.box[0] - previous[2] > MAX_GAP_HEIGHTS * height:
            break
        text = other.text.strip()
        if text:
            other_box = other.box
            other_conf = other.confidence
            if other.chars:
                other_box = _union([c.box for c in other.chars])
                other_conf = min(c.confidence for c in other.chars)
            parts.append(_Part(text, other_box, other_conf))
            previous = other.box
    return parts


def _mean(values: list[float]) -> float:
    return sum(values) / len(values) if values else 0.0


def _clamp(value: float) -> float:
    return max(0.0, min(1.0, value))


# ───────────────────────────── Nhãn hiệu ─────────────────────────────

# Tên hiển thị → các cách viết khác (dạng compact). Tên hiển thị tự thành một khoá.
BRANDS: dict[str, tuple[str, ...]] = {
    "Toyota": (), "Honda": (), "Hyundai": ("HUYNDAI",), "Kia": (), "Mazda": (), "Ford": (), "VinFast": (),
    "Mitsubishi": (), "Suzuki": (), "Nissan": (), "Isuzu": (), "Hino": (), "Thaco": (),
    "Mercedes-Benz": ("MERCEDES", "MERCEDESBENZ"), "BMW": (), "Audi": (), "Lexus": (), "Porsche": (),
    "Volkswagen": ("VW",), "Peugeot": (), "Subaru": (), "Chevrolet": (), "MG": (), "Volvo": (),
    "Land Rover": ("LANDROVER", "ROVER"), "Jaguar": (), "BYD": (), "Wuling": (), "Yamaha": (), "Piaggio": (),
    "SYM": (), "Daewoo": (), "Dongben": (), "Kenbo": (), "JAC": (), "Chenglong": (), "Howo": (), "Fuso": (),
    "UAZ": (), "Ssangyong": (), "Dongfeng": (), "Foton": (), "Veam": (), "Vespa": (), "Kymco": (),
}


def _brand_keys() -> list[tuple[str, str]]:
    keys = []
    for name, aliases in BRANDS.items():
        for alias in (_compact(name)[0], *aliases):
            keys.append((alias, name))
    return keys


_BRAND_KEYS = _brand_keys()


def _brand_variants(compact: str) -> list[str]:
    variants = [compact]
    for wrong, right in (("II", "H"), ("VV", "W")):      # "IIONDA" → "HONDA"
        if wrong in compact:
            variants.append(compact.replace(wrong, right))
    return variants


def _snap_brand(text: str) -> tuple[str, float] | None:
    words = re.findall(r"[^\W_]+", text)
    best: tuple[float, int, str] | None = None
    for start in range(len(words)):
        for end in range(start + 1, min(len(words), start + 3) + 1):
            raw, _ = _compact("".join(words[start:end]))
            for candidate in _brand_variants(raw):
                for alias, name in _BRAND_KEYS:
                    score = SequenceMatcher(None, candidate, alias).ratio()
                    if len(alias) <= 3 and score < 0.99:    # tên ngắn (MG, BMW, KIA) phải khớp hẳn
                        continue
                    if score >= BRAND_MIN and (best is None or (score, len(candidate)) > best[:2]):
                        best = (score, len(candidate), name)
    return (best[2], best[0]) if best else None


def read_brand(text: str, confidence: float, box: Box | None = None) -> FieldReading:
    """Nhãn hiệu: gắn về tên chuẩn trong từ vựng; không có trong từ vựng mà trông như tên hãng → chữ gốc viết hoa đầu
    từ + cần xem lại."""
    snapped = _snap_brand(text)
    if snapped:
        name, score = snapped
        return FieldReading(name, round(_clamp(confidence * score), 3),
                            score < BRAND_CONFIDENT or confidence < TEXT_REVIEW_CONFIDENCE, box, score)
    cleaned = re.sub(r"\s+", " ", re.sub(r"[^\w\- ]|_|\d", " ", strip_accents(text))).strip(" -")
    letters = sum(ch.isalpha() for ch in cleaned)
    if letters >= 2 and len(cleaned) <= 30 and letters >= 0.8 * len(cleaned.replace(" ", "")):
        return FieldReading(cleaned.title(), round(_clamp(confidence * 0.5), 3), True, box)
    return FieldReading(None, 0.0, True, box)


# ───────────────────────────── Màu sơn ─────────────────────────────

COLORS: dict[str, str] = {
    "TRANG": "Trắng", "DEN": "Đen", "BAC": "Bạc", "XAM": "Xám", "DO": "Đỏ", "XANH": "Xanh", "VANG": "Vàng",
    "NAU": "Nâu", "CAM": "Cam", "HONG": "Hồng", "TIM": "Tím", "GHI": "Ghi", "KEM": "Kem", "BE": "Be", "LAM": "Lam",
    "LUC": "Lục", "NGOC": "Ngọc", "TRAI": "Trai", "DONG": "Đồng", "DUONG": "Dương", "SUA": "Sữa", "REU": "Rêu",
}

# Cặp chữ OCR hay nhầm: thay nhau chỉ tốn 0,4 thay vì 1 ("Dca" ~ "Đen").
_LOOKALIKE = {frozenset(pair) for pair in ("EC", "NA", "NH", "MN", "OD", "OQ", "UV", "IL", "IT", "BR", "GC", "RP", "AO")}


def _similarity(a: str, b: str) -> float:
    """1 − khoảng cách sửa có trọng số / độ dài dài hơn."""
    previous = [float(j) for j in range(len(b) + 1)]
    for i, ca in enumerate(a, start=1):
        row = [float(i)]
        for j, cb in enumerate(b, start=1):
            sub = 0.0 if ca == cb else (0.4 if frozenset((ca, cb)) in _LOOKALIKE else 1.0)
            row.append(min(previous[j] + 1, row[j - 1] + 1, previous[j - 1] + sub))
        previous = row
    return 1 - previous[-1] / max(len(a), len(b), 1)


_VOWELS = set("AEIOUY")


def _skeleton(word: str) -> str:
    return "".join(ch for ch in word if ch not in _VOWELS)


# OCR hay làm rơi nguyên âm có dấu nặng / ngã ("Bạc" → "Bc"): khung phụ âm của mỗi màu, chỉ giữ khung không trùng màu khác.
_SKELETONS: dict[str, str] = {}
for _key in COLORS:
    _SKELETONS.setdefault(_skeleton(_key), _key)
    if _SKELETONS[_skeleton(_key)] != _key:
        _SKELETONS[_skeleton(_key)] = ""
_SKELETONS = {k: v for k, v in _SKELETONS.items() if v and len(k) >= 2}
SKELETON_SCORE = 0.80       # nhận nhưng < COLOR_CONFIDENT → luôn cần xem lại


def read_color(text: str, confidence: float, box: Box | None = None) -> FieldReading:
    """Màu sơn: gắn từng từ về từ vựng màu tiếng Việt, giữ thứ tự từ, trả có dấu. Không có từ nào khớp → None."""
    words: list[str] = []
    scores: list[float] = []
    dropped = False
    for word in re.findall(r"[^\W_]+", text):
        folded, _ = _compact(word)
        best = max(((_similarity(folded, key), key) for key in COLORS), default=(0.0, ""))
        skeleton = best[0] < 0.99 and not any(ch in _VOWELS for ch in folded) and folded in _SKELETONS
        if skeleton:
            best = (SKELETON_SCORE, _SKELETONS[folded])
        # Từ ngắn (Đỏ, Be) phải khớp hẳn, nếu không "DE" cũng thành "Đỏ".
        if best[0] >= COLOR_MIN and (len(folded) > 2 or best[0] >= 0.99 or skeleton):
            words.append(COLORS[best[1]])
            scores.append(best[0])
        elif len(folded) >= 3:
            dropped = True
    if not words:
        return FieldReading(None, 0.0, True, box)
    review = dropped or min(scores) < COLOR_CONFIDENT or confidence < TEXT_REVIEW_CONFIDENCE
    return FieldReading(" ".join(words), round(_clamp(confidence * _mean(scores)), 3), review, box,
                        0.0 if dropped else min(scores))


# ───────────────────────────── Số loại ─────────────────────────────

def clean_model_code(text: str) -> str | None:
    """Số loại: chữ hoa + số + ' .-/', 2–30 ký tự. Không có từ điển nên giữ nguyên những gì đọc được."""
    cleaned = re.sub(r"[^A-Z0-9 .\-/]", "", strip_accents(text).upper())
    cleaned = re.sub(r"\s+", " ", cleaned).strip(" .-/")
    return cleaned if 2 <= len(cleaned) <= 30 and any(ch.isalnum() for ch in cleaned) else None


def read_model_code(text: str, confidence: float, box: Box | None = None) -> FieldReading:
    value = clean_model_code(text)
    if value is None:
        return FieldReading(None, 0.0, True, box)
    return FieldReading(value, round(_clamp(confidence), 3), confidence < MODEL_REVIEW_CONFIDENCE, box)


# ───────────────────────────── Biển số ─────────────────────────────

def _plausible_plate_text(text: str) -> bool:
    plain = normalize(text)
    return 2 <= len(plain) <= 12 and any(ch.isdigit() for ch in plain)


def _segments(parts, cap: float | None) -> list[TextSegment]:
    return [TextSegment(p.text, p.confidence if cap is None else min(p.confidence, cap), p.box) for p in parts]


def _best_plate(parts: list[_Part]):
    """parse_plate của biển số; không khớp thì thử lại với độ tin cậy bị hạ để cho phép sửa lỗi OCR (O→0...).
    Trả (kết quả, các ô thực sự dùng, cap) hoặc None."""
    for cap in (None, REREAD_CAP):
        reading = parse_plate(_segments(parts, cap))
        if reading.success:
            break
    else:
        return None
    # Tập con nhỏ nhất cho ra đúng biển số; không có tập con nhỏ hơn thì dùng cả danh sách.
    for size in range(1, len(parts)):
        for subset in itertools.combinations(parts, size):
            again = parse_plate(_segments(subset, cap))
            if again.success and again.formatted_plate == reading.formatted_plate:
                return reading, list(subset)
    return reading, list(parts)


def _plate_from_parts(parts: list[_Part]) -> FieldReading:
    parts = [p for p in parts if _plausible_plate_text(p.text)][:MAX_PLATE_CANDIDATES]
    if not parts:
        return EMPTY
    region = _union([p.box for p in parts])
    found = _best_plate(parts)
    if found is None:
        return FieldReading(None, 0.0, True, region)
    reading, used = found
    # Biển VN luôn có chữ seri: toàn số (ngày tháng, số máy...) mà "sửa" ra biển là bịa.
    if not any(ch.isalpha() for p in used for ch in normalize(p.text)):
        return FieldReading(None, 0.0, True, region)
    weights = [max(len(normalize(p.text)), 1) for p in used]
    confidence = sum(p.confidence * w for p, w in zip(used, weights)) / sum(weights)
    if reading.corrected:
        confidence *= 0.85
    confidence = _clamp(confidence)
    review = (not reading.is_trustworthy or confidence < PLATE_REVIEW_CONFIDENCE
              or not _same_series(used, reading.formatted_plate))
    return FieldReading(reading.formatted_plate, round(confidence, 3), review, _union([p.box for p in used]))


def _same_series(used: list[_Part], formatted: str) -> bool:
    """Chữ in có dấu "-" thì phần trước dấu là mã tỉnh + seri; biển ghép ra phải có đúng phần đó. "59H2-204.8" (xe
    máy, thiếu 1 số) mà ra "59H-220.48" là biển bịa từ ký tự dư."""
    for part in used:
        if "-" in part.text:
            head = normalize(part.text.split("-", 1)[0])
            if head and head != normalize(formatted.split("-", 1)[0]):
                return False
    return True


def _plate_below(boxes: list[TextBox], i: int, anchored: set[int]) -> list[_Part]:
    ref = boxes[i].box
    height = max(ref[3] - ref[1], 1.0)
    below = []
    for j, other in enumerate(boxes):
        centre = (other.box[1] + other.box[3]) / 2
        if j != i and j not in anchored and ref[3] < centre <= ref[3] + PLATE_ZONE_HEIGHTS * height:
            below.append((centre, j))
    return [_Part(boxes[j].text, boxes[j].box, boxes[j].confidence) for _, j in sorted(below)]


def _plate_fallback(boxes: list[TextBox], anchored: set[int]) -> FieldReading:
    """Không thấy biển ở dưới nhãn: ô nào ở nửa dưới tự nó là một biển hợp lệ (không phải sửa ký tự) thì lấy, luôn cần
    xem lại."""
    middle = (min(b.box[1] for b in boxes) + max(b.box[3] for b in boxes)) / 2
    best: FieldReading | None = None
    for j, item in enumerate(boxes):
        plain = normalize(item.text)
        if (j in anchored or (item.box[1] + item.box[3]) / 2 < middle or not _plausible_plate_text(item.text)
                or not any(ch.isalpha() for ch in plain)):
            continue
        reading = parse_plate([TextSegment(item.text, item.confidence, item.box)])
        if reading.success and not reading.corrected and (best is None or item.confidence > best.confidence):
            best = FieldReading(reading.formatted_plate, round(_clamp(item.confidence), 3), True, item.box)
    return best or EMPTY


# ───────────────────────────── Ghép kết quả & bỏ phiếu ─────────────────────────────

def _key(value: str) -> str:
    """Khoá so sánh: chỉ chữ + số, viết hoa ("CR-V" → "CRV") – dấu "-" "." "/" và khoảng trắng hay bị đọc lệch."""
    return "".join(ch for ch in value.upper() if ch.isalnum())


def _is_truncation(short: str, long: str) -> bool:
    """short (đã qua _key) là đoạn đầu hoặc đoạn cuối của long, ngắn hơn: bản cắt lẹm mất ký tự ở rìa."""
    return 0 < len(short) < len(long) and (long.startswith(short) or long.endswith(short))


LOOKALIKE_GROUPS = [
    frozenset("0O"),
    frozenset("1IL"),
    frozenset("2Z"),
    frozenset("5S"),
    frozenset("7T"),
    frozenset("8B"),
    frozenset("6G"),
    frozenset("4A"),
    frozenset("UV"),
]


def merge_readings(first: FieldReading, second: FieldReading) -> FieldReading:
    """Lần đọc cả ảnh (first) và lần đọc lại vùng cắt (second) của cùng một trường.

    - Một bản không đọc ra → giữ bản kia.
    - Giống nhau (so chữ + số) → tin hơn; chỉ cần xem lại khi cả hai đều cần.
    - Bản cắt chỉ mất ký tự ở rìa ("CR-V" → "RV", "TERRITORY" → "ERRITORY") → lỗi cắt ảnh, không phải bất đồng: giữ
      lần đầu với cờ của chính nó.
    - Bất đồng thực sự → giữ bản tự tin hơn (hoà → bản đọc lại), luôn cần xem lại.
    """
    if second.value is None:
        return first
    if first.value is None:
        return second
    box = first.box or second.box
    k1, k2 = _key(first.value), _key(second.value)
    if k1 == k2:
        return FieldReading(first.value, max(first.confidence, second.confidence),
                            first.needs_review and second.needs_review, box)
    if _is_truncation(k2, k1):
        return FieldReading(first.value, first.confidence, first.needs_review, box)
    chosen = max((first, second), key=lambda r: (not r.needs_review, r.confidence))
    if chosen is first and first.confidence == second.confidence:
        chosen = second
    return FieldReading(chosen.value, chosen.confidence, True, box)


# Số loại dễ đọc nhầm mà bỏ phiếu không phát hiện được (mọi lần đọc cùng nhầm):
# - "." giữa hai chữ cái: số loại dùng "-" ("CR-V" đọc thành "CR.V"); "." giữa hai số là hợp lệ ("VIOS 1.5G");
# - BMW "320I", "520I": chữ I cuối in serif trông như số 1 → đọc thành "3201", "5201".
_DOT_BETWEEN_LETTERS = re.compile(r"[A-Z]\.[A-Z]")
_BMW_I_AS_ONE = re.compile(r"(?:^|\s)\d{3}1(?:\s|$)")


def model_code_is_doubtful(model_code: str | None, brand: str | None) -> bool:
    """Số loại có dạng hay bị đọc nhầm (xem trên) → luôn cần người dùng xem lại. Chỉ gắn cờ, không sửa chữ."""
    if not model_code:
        return False
    code = model_code.upper()
    if _DOT_BETWEEN_LETTERS.search(code):
        return True
    return brand == "BMW" and bool(_BMW_I_AS_ONE.search(code))


def vote_model_code(first: FieldReading, variants: list[FieldReading]) -> FieldReading:
    """Bỏ phiếu số loại giữa lần đọc cả ảnh (first) và các lần đọc lại vùng cắt trên vài biến thể ảnh (variants).

    Lần đầu (tìm chữ trên cả ảnh) quyết định độ dài; các biến thể chỉ để xác nhận. Một biến thể:
    - giống lần đầu, hoặc dài hơn mà chứa trọn lần đầu ở đầu / cuối (vùng cắt dính thêm chữ của nhãn) → đồng ý;
    - ngắn hơn, chỉ mất ký tự ở rìa → bỏ qua (lỗi cắt ảnh);
    - còn lại → một phiếu cho giá trị của nó.
    Không cần xem lại CHỈ KHI lần đầu được ≥ 2 biến thể đồng ý (một biến thể lạc – "CRY" bên cạnh hai "CR-V" – không
    phủ quyết) và độ tin cậy của lần đầu (ký tự kém nhất, khi có) ≥ MODEL_REVIEW_CONFIDENCE. Còn lại: lấy giá trị nhiều phiếu nhất (hoà → nhóm tự tin
    hơn), luôn cần xem lại. Độ tin cậy = cao nhất trong nhóm thắng.
    """
    return _vote_readings(first, variants)


def vote_brand(first: FieldReading, variants: list[FieldReading]) -> FieldReading:
    """Vote on canonical brands; unknown brands have no snap evidence and remain flagged."""
    return _vote_readings(first, variants, snap_threshold=BRAND_CONFIDENT)


def vote_color(first: FieldReading, variants: list[FieldReading]) -> FieldReading:
    """Vote on the complete sequence of snapped colour words, without accepting truncations."""
    return _vote_readings(first, variants, snap_threshold=COLOR_CONFIDENT)


def _vote_readings(first: FieldReading, variants: list[FieldReading], *,
                   snap_threshold: float | None = None) -> FieldReading:
    """Shared majority vote. Model codes use crop tolerance and first-pass OCR confidence;
    vocabulary fields require exact snapped agreement and one confident vocabulary match.
    """
    model_code = snap_threshold is None
    key = _key if model_code else lambda value: " ".join(value.casefold().split())
    readings = [v for v in variants if v is not None and v.value and key(v.value)]
    if first.value is None or not key(first.value):
        if not readings:
            return first
        groups: dict[str, list[FieldReading]] = {}
        for v in readings:
            groups.setdefault(key(v.value), []).append(v)
        best = max(groups.values(), key=lambda g: (len(g), max(r.confidence for r in g)))
        return FieldReading(best[0].value, round(max(r.confidence for r in best), 3), True,
                            first.box or best[0].box, max(r.snap_score for r in best))

    k1 = key(first.value)
    agree: list[FieldReading] = []
    others: dict[str, list[FieldReading]] = {}
    for v in readings:
        kv = key(v.value)
        # Biến thể dài hơn mà chữ thừa ở ĐẦU = dính đuôi nhãn ("CODE SOLATI") → đồng ý. Chữ thừa ở CUỐI nghĩa là lần
        # đầu đọc thiếu ("SG8JTK" so với "SG8JTKA") → không phải đồng ý.
        if kv == k1 or (model_code and len(kv) > len(k1) and kv.endswith(k1)):
            agree.append(v)
        elif model_code and _is_truncation(kv, k1):
            continue
        else:
            others.setdefault(kv, []).append(v)

    snap_score = max(r.snap_score for r in [first] + agree)
    confident = (first.confidence >= MODEL_REVIEW_CONFIDENCE if model_code
                 else snap_score >= snap_threshold)
    if len(agree) >= 2 and confident:
        return FieldReading(first.value, round(max([first.confidence] + [min(v.confidence, 1.0) for v in agree
                                                                          if key(v.value) == k1]), 3), False,
                            first.box, snap_score)

    first_group = [first] + agree
    best_other = max(others.values(), key=lambda g: (len(g), max(r.confidence for r in g)), default=None)
    if best_other is not None and (len(best_other), max(r.confidence for r in best_other)) > (
            len(first_group), max(r.confidence for r in first_group)):
        return FieldReading(best_other[0].value, round(max(r.confidence for r in best_other), 3), True,
                            first.box or best_other[0].box, max(r.snap_score for r in best_other))
    return FieldReading(first.value, round(max([first.confidence] + [v.confidence for v in agree
                                                                     if key(v.value) == k1]), 3), True,
                        first.box, snap_score)


def mostly_vertical(boxes: list[TextBox]) -> bool:
    """Phần lớn ô chữ (≥ 4 ký tự) cao hơn rộng rõ rệt → chữ đang nằm dọc (ảnh xoay 90°). OCR vẫn đọc được chữ dọc nên
    vẫn thấy nhãn, nhưng vùng giá trị khi đó là dải dọc – đọc lại ra rác. Ảnh như vậy phải xoay cho chữ nằm ngang."""
    long_boxes = [b for b in boxes if len(b.text.strip()) >= 4]
    if not long_boxes:
        return False
    vertical = sum(1 for b in long_boxes if (b.box[3] - b.box[1]) > 1.5 * (b.box[2] - b.box[0]))
    return vertical * 2 > len(long_boxes)


def _ordered(boxes: list[TextBox]) -> list[TextBox]:
    return [boxes[j] for line in _group_lines(boxes) for j in line]


def _text_from_region(boxes: list[TextBox], read_field) -> FieldReading:
    ordered = _ordered([b for b in boxes if b.text.strip()])
    return read_field(" ".join(b.text for b in ordered), _mean([b.confidence for b in ordered]),
                      _union([b.box for b in ordered]))


def brand_from_region(boxes: list[TextBox]) -> FieldReading:
    return _text_from_region(boxes, read_brand)


def color_from_region(boxes: list[TextBox]) -> FieldReading:
    return _text_from_region(boxes, read_color)


def model_code_from_region(boxes: list[TextBox]) -> FieldReading:
    """Ô chữ của lần đọc lại vùng số loại → một trường. Ô chỉ 1 ký tự (rìa nhãn lọt vào bản cắt) bị bỏ."""
    boxes = [b for b in boxes if b.text.strip()]
    useful = [b for b in boxes if len(clean_model_code(b.text) or "") > 1 or len(boxes) == 1]
    if not useful:
        return EMPTY
    ordered = _ordered(useful)
    return read_model_code(" ".join(b.text for b in ordered), _mean([b.confidence for b in ordered]),
                           _union([b.box for b in ordered]))


def plate_from_region(boxes: list[TextBox]) -> FieldReading:
    """Ô chữ của lần đọc lại vùng biển số → một trường. Bản cắt hay dính đuôi nhãn ("No) 51G-246.80", hoặc
    "NO51G-246.80" khi chỉ cho phép chữ + số), nên khi cả ô không ra biển thì thử phần đuôi bắt đầu từ mã tỉnh
    (2 chữ số liền nhau)."""
    whole = [_Part(b.text, b.box, b.confidence) for b in _ordered(boxes) if b.text.strip()]
    reading = _plate_from_parts(whole)
    if reading.value or len(whole) != 1:
        return reading
    part = whole[0]
    text = part.text.strip()
    for i in range(1, len(text) - 1):
        if text[i].isdigit() and text[i + 1].isdigit() and not text[i - 1].isdigit():
            tail = _plate_from_parts([_Part(text[i:], part.box, part.confidence)])
            if tail.value:
                return tail
    return reading


# ───────────────────────────── Trích 4 trường ─────────────────────────────

def extract_fields(boxes: list[TextBox]) -> RegistrationFields:
    """Từ các ô chữ OCR của MỘT ảnh (đã xoay đúng chiều) → 4 trường. Không thấy nhãn / giá trị thì None, không đoán."""
    boxes = [b for b in boxes if b.text and b.text.strip()]
    if not boxes:
        return RegistrationFields()
    anchors = [_anchors_in(b.text) for b in boxes]
    anchored = {i for i, per in enumerate(anchors) if per}
    lines = _group_lines(boxes)
    line_of = {i: line for line in lines for i in line}

    def occurrences(label: str) -> list[tuple[int, int]]:
        found = [(i, k) for i, per in enumerate(anchors) for k, a in enumerate(per) if a.label == label]
        return sorted(found, key=lambda o: (-anchors[o[0]][o[1]].score, boxes[o[0]].box[1]))

    def parts_of(i: int, k: int) -> list[_Part]:
        return _value_parts(boxes, anchors, i, k, line_of[i], anchored)

    def labelled(label: str, build) -> FieldReading:
        region: Box | None = None
        for i, k in occurrences(label):
            parts = parts_of(i, k)
            if not parts:
                continue
            text = " ".join(p.text for p in parts)
            box = _union([p.box for p in parts])
            reading = build(text, _mean([p.confidence for p in parts]), box)
            if reading.value:
                return reading
            region = region or box
        return FieldReading(None, 0.0, True, region) if region else EMPTY

    plate = EMPTY
    for i, k in occurrences("plate"):
        reading = _plate_from_parts(parts_of(i, k) + _plate_below(boxes, i, anchored))
        if reading.value:
            plate = reading
            break
        if plate.box is None:
            plate = reading
    if not plate.value:
        fallback = _plate_fallback(boxes, anchored)
        plate = fallback if fallback.value else plate

    return RegistrationFields(plate, labelled("brand", read_brand), labelled("model_code", read_model_code),
                              labelled("color", read_color), len({a.label for per in anchors for a in per}))
