"""Bỏ phiếu nhiều khung hình của cùng một lượt xe qua cổng – lõi nghiệp vụ, chỉ thư viện chuẩn.

Một ảnh lẻ có thể đọc nhầm mà vẫn tự tin (nhầm 1/7, 5/6...). Camera cổng chụp 3–5 khung khi xe dừng: chỉ tự động
chấp nhận khi đủ khung đọc ra CÙNG một biển và không khung nào tự tin đọc ra biển khác.
"""
from __future__ import annotations

from dataclasses import dataclass

from app.domain.plate import normalize

MIN_AGREEING_FRAMES = 2


@dataclass(frozen=True)
class FrameReading:
    plate: str | None          # kết quả đọc được của khung (kể cả chưa đủ tin)
    confidence: float
    accepted: bool             # khung này tự nó đã đủ tin để tự động chấp nhận


@dataclass(frozen=True)
class VoteResult:
    accepted: bool
    plate: str | None          # chỉ khi accepted
    plate_candidate: str | None
    confidence: float
    agreeing: int              # số khung đọc ra plate_candidate
    frames: int
    conflict: bool             # có khung tự tin đọc ra biển khác → bắt buộc nhân viên xem


def vote(frames: list[FrameReading], min_agree: int = MIN_AGREEING_FRAMES) -> VoteResult:
    read = [f for f in frames if f.plate]
    if not read:
        return VoteResult(False, None, None, 0.0, 0, len(frames), False)
    groups: dict[str, list[FrameReading]] = {}
    for f in read:
        groups.setdefault(normalize(f.plate), []).append(f)
    best = max(groups.values(), key=lambda g: (len(g), sum(f.confidence for f in g)))
    conflict = any(f.accepted for g in groups.values() if g is not best for f in g)
    needed = min(min_agree, len(frames))
    accepted = len(best) >= needed and any(f.accepted for f in best) and not conflict
    top = max(best, key=lambda f: f.confidence)
    return VoteResult(accepted, top.plate if accepted else None, top.plate, round(top.confidence, 3), len(best),
                      len(frames), conflict)
