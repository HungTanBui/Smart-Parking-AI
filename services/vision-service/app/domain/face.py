"""Luật quét mặt chấm công: chọn khuôn mặt, kiểm tra chất lượng ảnh, so khớp, kiểm tra người thật – chỉ thư viện chuẩn.

AI chỉ trả kết quả so khớp; Backend quyết định có ghi nhận chấm công hay chuyển quản lý duyệt.
Mẫu khuôn mặt (template) là dữ liệu sinh trắc học (Nghị định 13/2023: dữ liệu cá nhân nhạy cảm) → service không lưu ảnh
hay mẫu, không ghi chúng vào log; Backend lưu mẫu đã mã hoá, chỉ khi nhân viên đồng ý.
"""
from __future__ import annotations

import base64
import binascii
import math
import struct
from dataclasses import dataclass
from enum import Enum

Point = tuple[float, float]
Box = tuple[float, float, float, float]   # x1, y1, x2, y2 (pixel)

# Model SFace (OpenCV Zoo, 2021dec): đổi model thì mẫu cũ không so được → đổi tên phiên bản để Backend biết cần đăng ký lại.
TEMPLATE_VERSION = "sface-2021dec"
# Ngưỡng cosine của SFace do OpenCV công bố (LFW): ≥ 0,363 là cùng người.
MATCH_THRESHOLD = 0.363
MIN_DETECTION_SCORE = 0.80
MIN_FACE_SIZE_PX = 80               # cạnh ngắn khung mặt trên ảnh gốc; SFace căn mặt về 112×112
SECOND_FACE_MIN_AREA_RATIO = 0.5    # mặt thứ hai to ≥ nửa mặt chính → không biết ai đang chấm công
MIN_SHARPNESS = 25.0                # phương sai Laplacian của mặt thu về 112×112 (xám)
MIN_BRIGHTNESS, MAX_BRIGHTNESS = 40.0, 220.0
# |yaw| (xem estimate_yaw) tối đa của ảnh dùng để đăng ký / so khớp. Đo thật: mặt quay rõ ~45° chỉ ra 0,32.
FRONTAL_MAX_YAW = 0.15
# Người thật quay đầu thì mũi lệch so với hai mắt; ảnh in / ảnh trên màn hình là mặt phẳng nên nghiêng qua lại tỉ lệ này
# gần như không đổi (đo: ảnh phẳng nghiêng ±30 % chỉ dao động 0,09). Ngưỡng mới chỉnh trên ít ảnh – cần đo thêm bằng ảnh
# selfie thật của nhóm. Không chặn được video quay sẵn → Backend vẫn cần geofence + quản lý duyệt.
MIN_YAW_SPREAD = 0.15


class FaceIssue(str, Enum):
    NOT_FOUND = "FACE_NOT_FOUND"
    MULTIPLE = "MULTIPLE_FACES"
    TOO_SMALL = "FACE_TOO_SMALL"
    BLURRY = "FACE_BLURRY"
    TOO_DARK = "FACE_TOO_DARK"
    TOO_BRIGHT = "FACE_TOO_BRIGHT"
    NOT_FRONTAL = "FACE_NOT_FRONTAL"


class Challenge(str, Enum):
    """Hướng nhân viên được yêu cầu quay đầu – theo bên trái/phải của chính người đó, ảnh KHÔNG lật gương."""
    TURN_LEFT = "turnLeft"
    TURN_RIGHT = "turnRight"


@dataclass(frozen=True)
class Face:
    box: Box
    score: float
    # 5 điểm của YuNet theo thứ tự: mắt phải, mắt trái (của người trong ảnh), chóp mũi, mép miệng phải, mép miệng trái.
    landmarks: tuple[Point, Point, Point, Point, Point]

    @property
    def width(self) -> float:
        return self.box[2] - self.box[0]

    @property
    def height(self) -> float:
        return self.box[3] - self.box[1]

    @property
    def area(self) -> float:
        return max(0.0, self.width) * max(0.0, self.height)


def pick_face(faces: list[Face]) -> tuple[Face | None, FaceIssue | None]:
    """Mặt to nhất đủ tin cậy; có mặt thứ hai gần bằng → MULTIPLE (người đứng sau nhỏ hơn hẳn thì bỏ qua)."""
    confident = sorted((f for f in faces if f.score >= MIN_DETECTION_SCORE), key=lambda f: f.area, reverse=True)
    if not confident:
        return None, FaceIssue.NOT_FOUND
    main = confident[0]
    if any(other.area >= main.area * SECOND_FACE_MIN_AREA_RATIO for other in confident[1:]):
        return None, FaceIssue.MULTIPLE
    return main, None


def estimate_yaw(face: Face) -> float:
    """Độ lệch ngang của chóp mũi so với điểm giữa hai mắt, chia cho khoảng cách hai mắt.

    0 = nhìn thẳng; dương = mũi lệch về phía phải ẢNH = người quay sang TRÁI của họ (ảnh không lật gương).
    """
    right_eye, left_eye, nose = face.landmarks[0], face.landmarks[1], face.landmarks[2]
    eye_distance = abs(left_eye[0] - right_eye[0])
    if eye_distance < 1e-6:
        return 0.0
    return (nose[0] - (right_eye[0] + left_eye[0]) / 2) / eye_distance


def check_quality(face: Face, sharpness: float, brightness: float, require_frontal: bool) -> FaceIssue | None:
    if min(face.width, face.height) < MIN_FACE_SIZE_PX:
        return FaceIssue.TOO_SMALL
    if brightness < MIN_BRIGHTNESS:
        return FaceIssue.TOO_DARK
    if brightness > MAX_BRIGHTNESS:
        return FaceIssue.TOO_BRIGHT
    if sharpness < MIN_SHARPNESS:
        return FaceIssue.BLURRY
    if require_frontal and abs(estimate_yaw(face)) > FRONTAL_MAX_YAW:
        return FaceIssue.NOT_FRONTAL
    return None


def liveness_passed(yaws: list[float], frontal_yaw: float, challenge: Challenge | None,
                    min_spread: float = MIN_YAW_SPREAD) -> bool:
    """Nhiều khung hình: đầu phải quay đủ xa so với khung nhìn thẳng (đúng hướng nếu Backend có ra yêu cầu)."""
    if len(yaws) < 2:
        return False
    if challenge is Challenge.TURN_LEFT:
        return max(yaws) - frontal_yaw >= min_spread
    if challenge is Challenge.TURN_RIGHT:
        return frontal_yaw - min(yaws) >= min_spread
    return max(yaws) - min(yaws) >= min_spread


# ── Vector đặc trưng ─────────────────────────────────────────────────────────────────────────────────────────────

def normalize(vector: list[float]) -> list[float]:
    norm = math.sqrt(sum(v * v for v in vector))
    return [v / norm for v in vector] if norm > 0 else list(vector)


def cosine(a: list[float], b: list[float]) -> float:
    a, b = normalize(a), normalize(b)
    return sum(x * y for x, y in zip(a, b))


def mean_vector(vectors: list[list[float]]) -> list[float]:
    """Mẫu từ nhiều ảnh đăng ký: trung bình các vector đã chuẩn hoá, rồi chuẩn hoá lại."""
    unit = [normalize(v) for v in vectors]
    return normalize([sum(column) / len(unit) for column in zip(*unit)])


def encode_template(vector: list[float]) -> str:
    """'sface-2021dec.' + base64(float32 little-endian) – Backend lưu như một chuỗi mờ (đã mã hoá)."""
    raw = struct.pack(f"<{len(vector)}f", *vector)
    return f"{TEMPLATE_VERSION}.{base64.b64encode(raw).decode()}"


def decode_template(template: str) -> list[float] | None:
    """None khi sai định dạng, sai phiên bản model hoặc vector hỏng."""
    version, _, payload = (template or "").partition(".")
    if version != TEMPLATE_VERSION or not payload:
        return None
    try:
        raw = base64.b64decode(payload, validate=True)
    except (binascii.Error, ValueError):
        return None
    if not raw or len(raw) % 4:
        return None
    vector = list(struct.unpack(f"<{len(raw) // 4}f", raw))
    if not all(math.isfinite(v) for v in vector) or not any(vector):
        return None
    return vector
