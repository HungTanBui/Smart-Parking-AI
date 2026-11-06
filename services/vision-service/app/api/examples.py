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

TEMPLATE = "sface-2021dec.AAAAPZqZmT3NzEw+..."
SELFIE = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODw0..."

ENROLL_REQUEST = {
    "turn_left": _example("3 frames looking straight + 2 frames turning left", {
        "images": [SELFIE, SELFIE, SELFIE, SELFIE, SELFIE], "challenge": "turnLeft"},
        "Frames are taken in one go: first look straight, then turn to the person's own left. Not mirrored, long "
        "side ≤ 800 px."),
}
VERIFY_REQUEST = {
    "with_liveness": _example("3 frames while turning the head left (match + liveness)", {
        "template": TEMPLATE, "images": [SELFIE, SELFIE, SELFIE], "challenge": "turnLeft"},
        "Frames ~0.3 s apart: looking straight, then turning to the person's own left. challenge is picked at random "
        "by the Backend; null = any direction."),
    "single_photo": _example("1 photo (face match only, no liveness)", {"template": TEMPLATE, "images": [SELFIE]}),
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

FACE_MESSAGES = {
    "FACE_NOT_FOUND": "Không thấy khuôn mặt trong ảnh – hãy nhìn thẳng vào camera.",
    "MULTIPLE_FACES": "Có nhiều khuôn mặt trong ảnh – chỉ một người đứng trước camera.",
    "FACE_TOO_SMALL": "Khuôn mặt quá nhỏ – đưa mặt lại gần camera hơn.",
    "FACE_BLURRY": "Ảnh bị mờ – giữ yên máy và thử lại.",
    "FACE_TOO_DARK": "Ảnh quá tối – hãy ra chỗ sáng hơn.",
    "FACE_TOO_BRIGHT": "Ảnh bị chói – tránh đứng ngược sáng hoặc dưới đèn quá mạnh.",
    "FACE_NOT_FRONTAL": "Hãy nhìn thẳng vào camera.",
    "FACE_INCONSISTENT": "Các ảnh gửi lên không phải cùng một người.",
    "FACE_MISMATCH": "Khuôn mặt không khớp với khuôn mặt đã đăng ký.",
    "LIVENESS_FAILED": "Chưa xác nhận được người thật – hãy quay đầu theo hướng dẫn rồi thử lại.",
    "TEMPLATE_INVALID": "Mẫu khuôn mặt không hợp lệ hoặc thuộc phiên bản model khác – cần đăng ký lại khuôn mặt.",
}
ENROLL_MESSAGE = "Đăng ký khuôn mặt thành công."
VERIFY_MESSAGE = "Khuôn mặt khớp."


def _verify(matched: bool, score: float | None, checked: bool, passed: bool | None) -> dict:
    return {"matched": matched, "score": score, "threshold": 0.363, "livenessChecked": checked, "livenessPassed": passed}


ENROLL_200 = _json({"enrolled": _example("Template built", _envelope(
    True, ENROLL_MESSAGE, {"template": TEMPLATE, "imageCount": 3}),
    "Store template encrypted with the user (biometric data, Decree 13/2023) – the vision service keeps nothing.")})
ENROLL_400 = _json({
    "no_face": _example("A frame has no usable face", _envelope(False, "Ảnh 2: " + FACE_MESSAGES["FACE_NOT_FOUND"],
                                                               error_code="FACE_NOT_FOUND"),
                        "Same shape for MULTIPLE_FACES, FACE_TOO_SMALL, FACE_BLURRY, FACE_TOO_DARK, FACE_TOO_BRIGHT, "
                        "FACE_NOT_FRONTAL, FACE_INCONSISTENT (frames of different people) and LIVENESS_FAILED. The "
                        "message starts with the photo number when a specific frame failed."),
    "liveness_failed": _example("Head did not turn (printed photo or photo on a screen?)", _envelope(
        False, FACE_MESSAGES["LIVENESS_FAILED"], error_code="LIVENESS_FAILED")),
    "invalid_image": _example("Broken file / not an image", _envelope(
        False, "Ảnh không hợp lệ hoặc không giải mã được.", error_code="INVALID_IMAGE")),
    "invalid_request": _example("Bad JSON (missing field, wrong type, fewer than 2 or more than 6 frames)", _envelope(
        False, "Request không hợp lệ – kiểm tra JSON (trường bắt buộc, kiểu dữ liệu).", error_code="INVALID_REQUEST")),
})
VERIFY_200 = _json({
    "matched_live": _example("Same person, liveness passed", _envelope(True, VERIFY_MESSAGE, _verify(True, 0.712, True, True))),
    "matched_single": _example("Same person, 1 photo (liveness not checked)", _envelope(
        True, VERIFY_MESSAGE, _verify(True, 0.684, False, None)),
        "The Backend decides whether a match without liveness is enough (e.g. send it for manager review)."),
    "mismatch": _example("Another person", _envelope(True, FACE_MESSAGES["FACE_MISMATCH"],
                                                     _verify(False, 0.118, True, True), "FACE_MISMATCH")),
    "liveness_failed": _example("Head did not turn (photo held up to the camera?)", _envelope(
        True, FACE_MESSAGES["LIVENESS_FAILED"], _verify(False, 0.655, True, False), "LIVENESS_FAILED")),
    "no_face": _example("No usable face in a frame", _envelope(
        True, "Ảnh 1: " + FACE_MESSAGES["FACE_NOT_FOUND"], _verify(False, None, True, None), "FACE_NOT_FOUND"),
        "Same shape for MULTIPLE_FACES, FACE_TOO_SMALL, FACE_BLURRY, FACE_TOO_DARK, FACE_TOO_BRIGHT, "
        "FACE_NOT_FRONTAL (no frame looks straight) and FACE_INCONSISTENT (frames show different people)."),
})
VERIFY_400 = _json({
    "template_invalid": _example("Template broken or from another model version → enroll again", _envelope(
        False, FACE_MESSAGES["TEMPLATE_INVALID"], error_code="TEMPLATE_INVALID")),
    "invalid_image": _example("Broken file / not an image", _envelope(False, "Ảnh không hợp lệ hoặc không giải mã được.",
                                                                    error_code="INVALID_IMAGE")),
    "invalid_request": _example("Bad JSON (missing field, wrong type, more than 5 images)", _envelope(
        False, "Request không hợp lệ – kiểm tra JSON (trường bắt buộc, kiểu dữ liệu).", error_code="INVALID_REQUEST")),
})

CHECK_OK_MESSAGE = "Tư thế hợp lệ."
CHECK_REQUEST = {
    "frame": _example("One small frame from the live camera (data URL)", {"image": SELFIE},
                      "Sent ~4 times per second by the guided capture page. Not mirrored, long side ~480 px."),
}


def _check(face_found: bool, issue: str | None, yaw: float | None, frontal: bool, box: dict | None) -> dict:
    return {"faceFound": face_found, "issue": issue, "yaw": yaw, "frontal": frontal, "box": box,
            "imageWidth": 480, "imageHeight": 360}


CHECK_200 = _json({
    "frontal": _example("Looking straight – ready to capture", _envelope(
        True, CHECK_OK_MESSAGE, _check(True, None, 0.042, True, {"x": 212.0, "y": 96.5, "width": 180.2,
                                                                  "height": 221.7})),
        "frontal = true: no issue and |yaw| ≤ 0.15, the same limit enroll / verify use. Capture the frame."),
    "turned_left": _example("Head turned to the person's own left – ready for the turn step", _envelope(
        True, CHECK_OK_MESSAGE, _check(True, None, 0.31, False, {"x": 230.4, "y": 101.0, "width": 172.6,
                                                                  "height": 214.3})),
        "yaw > 0 = the person's own left (image not mirrored), yaw < 0 = right. frontal is false here, so the page "
        "decides the turn from yaw (liveness needs the frames to differ by ≥ 0.15)."),
    "too_dark": _example("Face found but the image is too dark – the box is still returned", _envelope(
        True, FACE_MESSAGES["FACE_TOO_DARK"], _check(True, "FACE_TOO_DARK", 0.02, False, {
            "x": 208.9, "y": 99.3, "width": 176.0, "height": 218.2}), "FACE_TOO_DARK"),
        "Same shape for FACE_TOO_SMALL, FACE_TOO_BRIGHT and FACE_BLURRY: faceFound = true, yaw and box filled so the "
        "page can draw the box and show the hint."),
    "no_face": _example("No usable face in the frame", _envelope(
        True, FACE_MESSAGES["FACE_NOT_FOUND"], _check(False, "FACE_NOT_FOUND", None, False, None), "FACE_NOT_FOUND"),
        "Same shape for MULTIPLE_FACES (two similar faces): faceFound = false, yaw and box = null."),
})

HEALTH_200 = _json({"ok": _example("Service is ready", {"status": "ok"})})

# ───────────────────────────── Đọc cà vẹt ─────────────────────────────
REGISTRATION_MESSAGES = {
    "REGISTRATION_UNREADABLE": "Không đọc được giấy đăng ký xe – chụp rõ, đủ sáng, thẳng mặt sau rồi thử lại.",
}
REGISTRATION_MESSAGE = "Đọc giấy đăng ký xe thành công."
CARD = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODw0..."

REGISTRATION_REQUEST = {
    "card": _example("Photo of the certificate (data URL)", {"image": CARD},
                     "Flat, well lit, the whole card in frame. Long side 1600–2500 px reads best; a small image is "
                     "enlarged and a card photographed sideways or upside down is rotated automatically."),
}


def _registration(plate: str | None, brand: str | None, model_code: str | None, color: str | None,
                  confidences: tuple[float, float, float, float], review: tuple[bool, bool, bool, bool]) -> dict:
    values = (plate, brand, model_code, color)
    names = ("plate", "brand", "modelCode", "color")
    return {"plate": plate, "brand": brand, "modelCode": model_code, "color": color,
            "fields": {name: {"confidence": 0.0 if value is None else conf, "needsReview": True if value is None else rv}
                       for name, value, conf, rv in zip(names, values, confidences, review)}}


REGISTRATION_200 = _json({
    "car": _example("Car card, all four values read", _envelope(True, REGISTRATION_MESSAGE, _registration(
        "71F-000.76", "Hyundai", "SOLATI", "Bạc", (0.93, 0.91, 0.88, 0.86), (False, False, False, False)))),
    "plate_blurred": _example("Plate blurred (the card's plate is often masked) → plate null, staff types it",
                              _envelope(True, REGISTRATION_MESSAGE, _registration(
                                  None, "Isuzu", "QKR77HE4", "Trắng", (0.0, 0.9, 0.82, 0.88),
                                  (True, False, False, False))),
                              "Same shape whenever a value cannot be read: the value is null, confidence 0 and "
                              "needsReview true."),
    "needs_review": _example("Motorbike card read with doubt → staff checks the flagged fields", _envelope(
        True, REGISTRATION_MESSAGE, _registration("59H2-204.88", "Honda", "PCX", "Xanh Đen",
                                                  (0.74, 0.9, 0.66, 0.71), (True, False, True, True))),
        "needsReview = true when the plate needed an OCR fix, the model code is uncertain or a colour word was "
        "guessed from a noisy read."),
})
REGISTRATION_400 = _json({
    "unreadable": _example("Blank template / not a certificate / too blurry", _envelope(
        False, REGISTRATION_MESSAGES["REGISTRATION_UNREADABLE"], error_code="REGISTRATION_UNREADABLE")),
    "invalid_image": _example("Broken file / not an image", _envelope(
        False, "Ảnh không hợp lệ hoặc không giải mã được.", error_code="INVALID_IMAGE")),
    "invalid_request": _example("Bad JSON (missing field, wrong type)", _envelope(
        False, "Request không hợp lệ – kiểm tra JSON (trường bắt buộc, kiểu dữ liệu).", error_code="INVALID_REQUEST")),
})


def responses(ok: dict, auth: bool = True, upload: bool = True, bad_request: dict | None = None,
              ok_description: str = "Image processed (check autoAccepted / errorCode)",
              bad_request_description: str = "Invalid image or JSON") -> dict:
    """Bảng response cho decorator của FastAPI: 200 + các lỗi chung."""
    out: dict[int | str, dict] = {200: {"description": ok_description, **ok}}
    out[400] = {"description": bad_request_description, **(bad_request or ERROR_400)}
    if auth:
        out[401] = {"description": "Missing / wrong X-Api-Key", **ERROR_401}
    if upload:
        out[413] = {"description": "Image too large", **ERROR_413}
    out[500] = {"description": "Server error", **ERROR_500}
    return out
