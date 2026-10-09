"""Use case: nhiều khung hình của cùng một lượt xe qua cổng → bỏ phiếu ra một biển số (an toàn hơn 1 ảnh lẻ)."""
from __future__ import annotations

import time
from dataclasses import dataclass

from app.application.recognize_plate import PlateRecognition, RecognizePlate
from app.domain.vote import FrameReading, VoteResult, vote

MAX_FRAMES = 10


@dataclass(frozen=True)
class BurstRecognition:
    vote: VoteResult
    best_frame: PlateRecognition | None     # khung có kết quả tốt nhất (ảnh cắt biển, loại xe...) để hiển thị
    error_code: str | None                  # INVALID_IMAGE (mọi khung hỏng) | PLATE_NOT_READ | LOW_CONFIDENCE
    elapsed_ms: int


class RecognizeBurst:
    def __init__(self, single: RecognizePlate):
        self._single = single

    def execute(self, frames: list[bytes]) -> BurstRecognition:
        started = time.perf_counter()
        results = [self._single.execute(f) for f in frames[:MAX_FRAMES]]
        valid = [r for r in results if r.error_code != "INVALID_IMAGE"]
        if not valid:
            return BurstRecognition(vote([]), None, "INVALID_IMAGE", _ms(started))
        outcome = vote([FrameReading(r.plate_candidate, r.confidence, r.accepted) for r in valid])
        same = [r for r in valid if outcome.plate_candidate and r.plate_candidate == outcome.plate_candidate]
        best = max(same or valid, key=lambda r: r.confidence)
        code = None if outcome.accepted else ("LOW_CONFIDENCE" if outcome.plate_candidate else "PLATE_NOT_READ")
        return BurstRecognition(outcome, best, code, _ms(started))


def _ms(started: float) -> int:
    return int((time.perf_counter() - started) * 1000)
