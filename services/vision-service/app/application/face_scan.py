"""Use case quét mặt chấm công: đăng ký khuôn mặt (ảnh → mẫu) và xác minh (ảnh + mẫu đã lưu → có khớp không).

Service không lưu gì: Backend giữ mẫu (đã mã hoá) và gửi lại mỗi lần xác minh.
"""
from __future__ import annotations

import threading
import time
from dataclasses import dataclass

from app.application.ports import FaceDetector, FaceEmbedder, ImageProcessor
from app.domain.face import (MATCH_THRESHOLD, MIN_YAW_SPREAD, Challenge, Face, FaceIssue, FRONTAL_MAX_YAW,
                             check_quality, cosine, decode_template, encode_template, estimate_yaw, liveness_passed,
                             mean_vector, pick_face)

INVALID_IMAGE = "INVALID_IMAGE"
TEMPLATE_INVALID = "TEMPLATE_INVALID"
FACE_INCONSISTENT = "FACE_INCONSISTENT"     # các ảnh trong một lần gửi không phải cùng một người
FACE_MISMATCH = "FACE_MISMATCH"
LIVENESS_FAILED = "LIVENESS_FAILED"


@dataclass(frozen=True)
class _Shot:
    face: Face
    yaw: float
    embedding: list[float]


@dataclass(frozen=True)
class _Sequence:
    shots: list[_Shot]
    frontal: _Shot | None = None
    score: float | None = None
    live: bool | None = None
    error_code: str | None = None
    image_index: int | None = None


@dataclass(frozen=True)
class Enrollment:
    template: str | None
    image_count: int
    error_code: str | None = None       # INVALID_IMAGE | FACE_* | FACE_INCONSISTENT | LIVENESS_FAILED
    image_index: int | None = None      # ảnh thứ mấy (từ 1) bị lỗi
    elapsed_ms: int = 0


@dataclass(frozen=True)
class Verification:
    matched: bool
    score: float | None                 # cosine giữa ảnh nhìn thẳng nhất và mẫu; None khi chưa so được
    threshold: float
    liveness_checked: bool
    liveness_passed: bool | None
    error_code: str | None = None       # INVALID_IMAGE | TEMPLATE_INVALID | FACE_* | FACE_MISMATCH | LIVENESS_FAILED
    image_index: int | None = None
    elapsed_ms: int = 0


@dataclass(frozen=True)
class FaceCheckResult:
    """Kết quả kiểm tra nhanh tư thế một khung hình – không có vector đặc trưng (không có dữ liệu sinh trắc học)."""
    face_found: bool                    # False khi không chọn được mặt (FACE_NOT_FOUND | MULTIPLE_FACES)
    issue: str | None                   # INVALID_IMAGE | FACE_NOT_FOUND | MULTIPLE_FACES | FACE_TOO_SMALL | ...; None = đạt
    yaw: float | None = None            # chưa làm tròn; None khi không có mặt
    frontal: bool = False               # không có lỗi và |yaw| ≤ FRONTAL_MAX_YAW
    box: tuple[float, float, float, float] | None = None     # x1, y1, x2, y2 (pixel); None khi không có mặt
    image_width: int = 0
    image_height: int = 0


class _FaceReader:
    def __init__(self, detector: FaceDetector, embedder: FaceEmbedder | None, images: ImageProcessor,
                 lock: threading.Lock | None):
        self._detector, self._embedder, self._images = detector, embedder, images
        # Model OpenCV DNN không an toàn khi nhiều request dùng chung cùng lúc.
        self._lock = lock or threading.Lock()

    def _inspect(self, image, require_frontal: bool) -> tuple[Face | None, FaceIssue | None]:
        """Chọn mặt + kiểm tra chất lượng, KHÔNG trích vector đặc trưng. Phải gọi khi đang giữ khoá.

        Không chọn được mặt → (None, lỗi); chọn được nhưng chất lượng kém → (mặt, lỗi); đạt → (mặt, None).
        """
        face, issue = pick_face(self._detector.detect(image))
        if face is None:
            return None, issue
        crop = self._images.crop(image, face.box)
        if crop is None:
            return None, FaceIssue.NOT_FOUND
        issue = check_quality(face, self._images.sharpness(crop), self._images.brightness(crop), require_frontal)
        return face, issue

    def read(self, data: bytes, require_frontal: bool) -> tuple[_Shot | None, str | None]:
        image = self._images.decode(data)
        if image is None:
            return None, INVALID_IMAGE
        with self._lock:
            face, issue = self._inspect(image, require_frontal)
            if issue:
                return None, issue.value
            return _Shot(face, estimate_yaw(face), self._embedder.embed(image, face)), None

    def _read_sequence(self, images: list[bytes], challenge: Challenge | None, min_yaw_spread: float,
                       match_threshold: float, reference: list[float] | None = None) -> _Sequence:
        shots: list[_Shot] = []
        for index, data in enumerate(images, start=1):
            shot, error = self.read(data, require_frontal=False)
            if error:
                return _Sequence(shots, error_code=error, image_index=index)
            if reference is not None and len(shot.embedding) != len(reference):
                return _Sequence(shots, error_code=TEMPLATE_INVALID)
            shots.append(shot)

        frontal = min(shots, key=lambda shot: abs(shot.yaw))
        if abs(frontal.yaw) > FRONTAL_MAX_YAW:
            return _Sequence(shots, frontal, error_code=FaceIssue.NOT_FRONTAL.value,
                             image_index=shots.index(frontal) + 1)
        for index, shot in enumerate(shots, start=1):
            if shot is not frontal and cosine(shot.embedding, frontal.embedding) < match_threshold:
                return _Sequence(shots, frontal, error_code=FACE_INCONSISTENT, image_index=index)

        score = round(cosine(frontal.embedding, reference), 4) if reference is not None else None
        live = liveness_passed([shot.yaw for shot in shots], frontal.yaw, challenge, min_yaw_spread) \
            if len(images) >= 2 else None
        if score is not None and score < match_threshold:
            return _Sequence(shots, frontal, score, live, FACE_MISMATCH)
        if live is False:
            return _Sequence(shots, frontal, score, live, LIVENESS_FAILED)
        return _Sequence(shots, frontal, score, live)


class EnrollFace(_FaceReader):
    def __init__(self, detector: FaceDetector, embedder: FaceEmbedder, images: ImageProcessor,
                 lock: threading.Lock | None = None, match_threshold: float = MATCH_THRESHOLD,
                 min_yaw_spread: float = MIN_YAW_SPREAD):
        super().__init__(detector, embedder, images, lock)
        self._threshold, self._min_yaw_spread = match_threshold, min_yaw_spread

    def execute(self, images: list[bytes], challenge: Challenge | None = None) -> Enrollment:
        started = time.perf_counter()
        if len(images) < 2:
            return Enrollment(None, len(images), LIVENESS_FAILED, elapsed_ms=_ms(started))
        sequence = self._read_sequence(images, challenge, self._min_yaw_spread, self._threshold)
        if sequence.error_code:
            return Enrollment(None, len(images), sequence.error_code, sequence.image_index, _ms(started))
        template_shots = [shot for shot in sequence.shots if abs(shot.yaw) <= FRONTAL_MAX_YAW]
        template = encode_template(mean_vector([shot.embedding for shot in template_shots]))
        return Enrollment(template, len(template_shots), elapsed_ms=_ms(started))


class VerifyFace(_FaceReader):
    def __init__(self, detector: FaceDetector, embedder: FaceEmbedder, images: ImageProcessor,
                 lock: threading.Lock | None = None, match_threshold: float = MATCH_THRESHOLD,
                 min_yaw_spread: float = MIN_YAW_SPREAD):
        super().__init__(detector, embedder, images, lock)
        self._threshold, self._min_yaw_spread = match_threshold, min_yaw_spread

    def execute(self, images: list[bytes], template: str, challenge: Challenge | None = None) -> Verification:
        """1 ảnh: chỉ so khớp. ≥ 2 khung hình (chụp liên tiếp khi nhân viên quay đầu): so khớp + kiểm tra người thật."""
        started = time.perf_counter()
        liveness_checked = len(images) >= 2

        def result(error: str | None, score: float | None = None, live: bool | None = None,
                   index: int | None = None) -> Verification:
            return Verification(error is None, score, self._threshold, liveness_checked, live, error, index,
                                _ms(started))

        reference = decode_template(template)
        if reference is None:
            return result(TEMPLATE_INVALID)
        sequence = self._read_sequence(images, challenge, self._min_yaw_spread, self._threshold, reference)
        return result(sequence.error_code, sequence.score, sequence.live, sequence.image_index)


class CheckFace(_FaceReader):
    """Kiểm tra nhanh một khung hình cho trang chụp có hướng dẫn (trang gọi vài lần mỗi giây, chờ đủ điều kiện).

    Chọn mặt, luật chất lượng và độ lệch yaw giống hệt đăng ký / xác minh → "sẵn sàng" trên trang nghĩa là server sẽ
    chấp nhận. Không trích vector đặc trưng (nhanh hơn, và không tạo dữ liệu sinh trắc học). Không trả NOT_FRONTAL:
    bước quay đầu cần ảnh nghiêng, trang tự quyết định theo `yaw`.
    """

    def __init__(self, detector: FaceDetector, images: ImageProcessor, lock: threading.Lock | None = None):
        super().__init__(detector, None, images, lock)

    def execute(self, data: bytes) -> FaceCheckResult:
        image = self._images.decode(data)
        if image is None:
            return FaceCheckResult(False, INVALID_IMAGE)
        width, height = self._images.size(image)
        with self._lock:
            face, issue = self._inspect(image, require_frontal=False)
        if face is None:
            return FaceCheckResult(False, issue.value, image_width=width, image_height=height)
        yaw = estimate_yaw(face)
        frontal = issue is None and abs(yaw) <= FRONTAL_MAX_YAW
        return FaceCheckResult(True, issue.value if issue else None, yaw, frontal, face.box, width, height)


@dataclass(frozen=True)
class FaceScan:
    """Ba use case dùng chung một bộ model – API chỉ mở /faces khi có bộ này."""
    enroll: EnrollFace
    verify: VerifyFace
    check: CheckFace


def _ms(started: float) -> int:
    return int((time.perf_counter() - started) * 1000)
