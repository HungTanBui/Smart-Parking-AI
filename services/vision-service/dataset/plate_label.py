"""Kiểm tra & định dạng biển số NHÃN ĐÚNG (người gán). Khác app.domain.plate (sửa lỗi OCR): ở đây không đoán,
chỉ chấp nhận chuỗi khớp đúng mẫu biển VN – sai là lỗi gõ nhãn cần sửa tay."""
from __future__ import annotations

from app.domain.plate import SERIES_LETTERS, VALID_PROVINCES, normalize

UNREADABLE = "###"   # biển có trong ảnh nhưng bị che / mờ, người không đọc được


def _head3(s: str) -> str:     # 30V-5759 · 51F-888.38
    return f"{s[:3]}-{s[3:]}" if len(s) == 7 else f"{s[:3]}-{s[3:6]}.{s[6:]}"


def _head4(s: str) -> str:     # 51LD-1234 · 51LD-123.45 · 59X1-123.45
    return f"{s[:4]}-{s[4:]}" if len(s) == 8 else f"{s[:4]}-{s[4:7]}.{s[7:]}"


# D = số, L = chữ seri. "DDLDDDDD" luôn hiểu là ô tô (51F-888.38) vì dự án chỉ nhận ô tô.
_TEMPLATES = [("DDLDDDD", _head3), ("DDLDDDDD", _head3), ("DDLLDDDD", _head4), ("DDLLDDDDD", _head4),
              ("DDLDDDDDD", _head4)]


def canonical_plate(text: str | None) -> str | None:
    """'51f 888 38' → '51F-888.38'; '###' giữ nguyên; chuỗi không phải biển VN hợp lệ → None."""
    if (text or "").strip() == UNREADABLE:
        return UNREADABLE
    s = normalize(text)
    for template, fmt in _TEMPLATES:
        if len(s) == len(template) and s[:2] in VALID_PROVINCES and all(
                ch.isdigit() if kind == "D" else ch in SERIES_LETTERS for ch, kind in zip(s, template)):
            return fmt(s)
    return None


def edit_distance(a: str, b: str) -> int:
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb)))
        prev = cur
    return prev[-1]


def snap_to_known(guess: str, known: list[str], max_distance: int = 2) -> str | None:
    """Ghép chuỗi đoán (vd tên file snapshot do hệ thống cũ tự đọc, có thể sai) với biển thật gần nhất đã biết."""
    g = normalize(guess)
    if not g or not known:
        return None
    best = min(known, key=lambda k: edit_distance(g, normalize(k)))
    return canonical_plate(best) if edit_distance(g, normalize(best)) <= max_distance else None
