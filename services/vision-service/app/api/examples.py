"""Ví dụ request / response cho Swagger (/docs) và tài liệu API Design (repo documents, SPS_BackEnd/Sprint3/Vision).

Lấy từ response thật của service (ảnh trong eval/ và dataset), chỉ rút gọn chuỗi base64. Khi đổi khuôn response
ở schemas.py thì sửa cả ở đây – tests/test_api.py kiểm tra ví dụ vẫn khớp schema.
"""
from __future__ import annotations

from typing import Any

IMAGE = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8U..."
CROPPED = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAIBAQEBAQIBAQECAgICAgQDAgICAgUEBAMEBgUG..."
TIMESTAMP = "2026-10-19T04:38:02.352Z"


def _envelope(success: bool, message: str, data: Any = None, error_code: str | None = None) -> dict:
    return {"success": success, "message": message, "errorCode": error_code, "data": data, "timestamp": TIMESTAMP}


def _plate(plate: str | None, confidence: float, auto_accepted: bool, vehicle: str, body: str | None) -> dict:
    return {"plate": plate, "confidence": confidence, "autoAccepted": auto_accepted, "vehicleType": vehicle,
            "bodyType": body, "croppedImage": CROPPED}


def _example(summary: str, value: Any, description: str | None = None) -> dict:
    out = {"summary": summary, "value": value}
    if description:
        out["description"] = description
    return out


def _json(examples: dict[str, dict]) -> dict:
    return {"content": {"application/json": {"examples": examples}}}


# ───────────────────────────── Request ─────────────────────────────
RECOGNIZE_REQUEST = {
    "data_url": _example("Gate camera image (data URL)", {"image": IMAGE},
                         "JPEG/PNG up to 8 MB. Resize the long side to ≤ 1600 px before sending."),
    "raw_base64": _example("Plain base64 (no data: prefix)", {"image": IMAGE.split(",", 1)[1]}),
}

SPOTS_REQUEST = {
    "two_spots": _example("Parking-area image + 2 spots (one booked, one free)", {
        "image": IMAGE,
        "spots": [
            {"spotId": "B2-07", "polygon": [[412, 300], [520, 298], [530, 410], [405, 415]],
             "expectedPlate": "51F-888.38", "allowedVehicleTypes": ["Car"], "reservedOnly": False},
            {"spotId": "B2-08", "polygon": [[522, 298], [630, 296], [642, 408], [532, 410]],
             "expectedPlate": None, "allowedVehicleTypes": ["Car"], "reservedOnly": False},
        ],
    }, "polygon: corners of the spot in the image (pixels), in order around the spot. expectedPlate: plate of the "
       "reservation / session assigned to the spot; null = free spot (no plate reading, faster)."),
}

# ───────────────────────────── Response ─────────────────────────────
OK_MESSAGE = "Nhận diện biển số thành công."
LOW_MESSAGE = "Đọc được biển số nhưng độ tin cậy thấp – cần nhân viên xác nhận."
NOT_READ_MESSAGE = "Phát hiện được xe nhưng ảnh chưa đủ rõ để đọc biển số."
MULTIPLE_MESSAGE = "Ảnh có nhiều biển số rõ – cần nhân viên xác nhận xe đang ở cổng."

ERROR_400 = _json({
    "invalid_image": _example("Broken file / not an image", _envelope(False, "Ảnh không hợp lệ hoặc không giải mã được.",
                                                                    error_code="INVALID_IMAGE")),
    "invalid_request": _example("Bad JSON (missing field, wrong type)", _envelope(
        False, "Request không hợp lệ – kiểm tra JSON (trường bắt buộc, kiểu dữ liệu).", error_code="INVALID_REQUEST")),
})
ERROR_401 = _json({"unauthorized": _example(
    "Missing / wrong X-Api-Key (when VISION_API_KEY is set)",
    _envelope(False, "Thiếu hoặc sai X-Api-Key.", error_code="UNAUTHORIZED"))})
ERROR_413 = _json({"too_large": _example("Image over 8 MB", _envelope(False, "Ảnh tối đa 8 MB.",
                                                                   error_code="IMAGE_TOO_LARGE"))})
ERROR_500 = _json({"internal": _example("Unexpected error (details only in the log)", _envelope(
    False, "Đã xảy ra lỗi hệ thống, vui lòng thử lại.", error_code="INTERNAL_ERROR"))})

RECOGNIZE_200 = _json({
    "auto_accepted": _example("Confident read → may be processed automatically", _envelope(
        True, OK_MESSAGE, _plate("51G-999.99", 0.987, True, "Car", "Sedan")),
        "autoAccepted = true only when confidence ≥ 0.90, nothing had to be guessed, the plate sits on a vehicle and "
        "re-reads with tighter crops give the same plate."),
    "low_confidence": _example("Read but not sure → staff confirms", _envelope(
        True, LOW_MESSAGE, _plate("36A-434.30", 0.712, False, "Car", "SUV"), "LOW_CONFIDENCE"),
        "Show plate + croppedImage to staff to confirm or correct."),
    "multiple_plates": _example("Several clear plates with different numbers → staff confirms which vehicle", _envelope(
        True, MULTIPLE_MESSAGE, _plate("30G-976.07", 0.954, False, "Car", "Sedan"), "MULTIPLE_PLATES"),
        "plate is the clearest plate on a vehicle, but another plate of similar size reads as a different valid "
        "plate, so the AI cannot tell which vehicle is at the gate."),
    "plate_not_read": _example("Vehicle found but the plate could not be read → staff types it", _envelope(
        True, NOT_READ_MESSAGE, _plate(None, 0.0, False, "Car", None), "PLATE_NOT_READ"),
        "plate = null; croppedImage is the area where the plate was expected."),
    "motorbike": _example("Motorbike (bodyType only for passenger cars)", _envelope(
        True, OK_MESSAGE, _plate("59X1-123.45", 0.971, True, "Motorbike", None))),
})

SPOTS_200 = _json({"ok_and_free": _example("Booked spot has the right vehicle, the next one is empty", _envelope(True, "Phân tích ô đỗ thành công.", {
    "spots": [
        {"spotId": "B2-07", "occupied": True, "occupancyScore": 0.82, "vehicleType": "Car", "vehicleScore": 0.91,
         "bodyType": "Sedan", "plate": "51F-888.38", "plateCandidate": "51F-888.38", "status": "Ok",
         "needsReview": False, "message": "Đúng xe đã đặt."},
        {"spotId": "B2-08", "occupied": False, "occupancyScore": 0.0, "vehicleType": None, "vehicleScore": 0.0,
         "bodyType": None, "plate": None, "plateCandidate": None, "status": "Empty", "needsReview": False,
         "message": "Ô trống."},
    ],
    "vehicles": 1})),
    "wrong_vehicle": _example("Wrong-spot parking: a different plate than the booked one", _envelope(True, "Phân tích ô đỗ thành công.", {
        "spots": [{"spotId": "B2-07", "occupied": True, "occupancyScore": 0.79, "vehicleType": "Car",
                   "vehicleScore": 0.88, "bodyType": "SUV", "plate": "30G-916.32", "plateCandidate": "30G-916.32",
                   "status": "WrongVehicle", "needsReview": True,
                   "message": "Xe 30G-916.32 đỗ vào ô đã đặt cho 51F-888.38."}],
        "vehicles": 1}),
        "The AI only warns – the Backend decides whether to record a violation. If the plate is uncertain, status = Unverified."),
})

HEALTH_200 = _json({"ok": _example("Service is ready", {"status": "ok"})})


def responses(ok: dict, auth: bool = True, upload: bool = True) -> dict:
    """Bảng response cho decorator của FastAPI: 200 + các lỗi chung."""
    out: dict[int | str, dict] = {200: {"description": "Image processed (check autoAccepted / errorCode)", **ok}}
    out[400] = {"description": "Invalid image or JSON", **ERROR_400}
    if auth:
        out[401] = {"description": "Missing / wrong X-Api-Key", **ERROR_401}
    if upload:
        out[413] = {"description": "Image too large", **ERROR_413}
    out[500] = {"description": "Server error", **ERROR_500}
    return out
