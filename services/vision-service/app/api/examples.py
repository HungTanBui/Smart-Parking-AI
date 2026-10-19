"""Ví dụ request / response cho Swagger (/docs) và contracts/vision-api.json.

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


def _plate(plate: str | None, candidate: str | None, confidence: float, status: str, vehicle: str, vehicle_id: int,
           body: str | None, fallback: bool = False, elapsed: int = 127, cropped: bool = True) -> dict:
    return {"plate": plate, "plateCandidate": candidate, "needsReview": plate is None and candidate is not None,
            "confidence": confidence, "confidenceStatus": status, "vehicleType": vehicle, "vehicleTypeId": vehicle_id,
            "bodyType": body, "usedFallbackRegion": fallback, "croppedImage": CROPPED if cropped else None,
            "elapsedMs": elapsed}


def _example(summary: str, value: Any, description: str | None = None) -> dict:
    out = {"summary": summary, "value": value}
    if description:
        out["description"] = description
    return out


def _json(examples: dict[str, dict]) -> dict:
    return {"content": {"application/json": {"examples": examples}}}


# ───────────────────────────── Request ─────────────────────────────
RECOGNIZE_REQUEST = {
    "data_url": _example("Ảnh camera cổng (data URL)", {"image": IMAGE},
                         "Ảnh JPEG/PNG tối đa 8 MB. Nên thu nhỏ cạnh dài về ≤ 1600 px trước khi gửi."),
    "raw_base64": _example("Chỉ chuỗi base64 (không có tiền tố data:)", {"image": IMAGE.split(",", 1)[1]}),
}

BURST_REQUEST = {
    "gate_3_frames": _example("3 khung liên tiếp của một lượt xe ở cổng", {"images": [IMAGE, IMAGE, IMAGE]},
                              "Chụp cách nhau ~0,2–0,5 s khi xe dừng ở vạch. Tối đa 10 khung, khuyên dùng 3–5."),
}

SPOTS_REQUEST = {
    "two_spots": _example("Ảnh camera khu đỗ + 2 ô (1 ô đã đặt, 1 ô tự do)", {
        "image": IMAGE,
        "spots": [
            {"spotId": "B2-07", "polygon": [[412, 300], [520, 298], [530, 410], [405, 415]],
             "expectedPlate": "51F-888.38", "allowedVehicleTypes": ["Car"], "reservedOnly": False},
            {"spotId": "B2-08", "polygon": [[522, 298], [630, 296], [642, 408], [532, 410]],
             "expectedPlate": None, "allowedVehicleTypes": ["Car"], "reservedOnly": False},
        ],
    }, "polygon: các góc của ô trên ảnh (pixel) theo thứ tự quanh ô. expectedPlate: biển của lượt đặt / phiên đang gán "
       "vào ô; null = ô tự do (không đọc biển, nhanh hơn)."),
}

POST_PROCESS_REQUEST = {
    "two_line": _example("Biển 2 dòng OCR tách thành 2 đoạn", {
        "raw_ocr": ["51F", "888.38"], "confidence_scores": [0.98, 0.95],
        "bounding_boxes": [[12, 4, 88, 40], [6, 44, 120, 82]], "image_meta": {"aspect_ratio": "square"}}),
    "not_a_plate": _example("Chữ không phải biển số", {"raw_ocr": ["HELLO"], "confidence_scores": [0.9]}),
}

# ───────────────────────────── Response ─────────────────────────────
OK_MESSAGE = "Nhận diện biển số thành công."
LOW_MESSAGE = "Đọc được biển số nhưng độ tin cậy thấp – cần nhân viên xác nhận."
NOT_READ_MESSAGE = "Phát hiện được xe nhưng ảnh chưa đủ rõ để đọc biển số."

_ACCEPTED = _plate("51G-999.99", "51G-999.99", 1.0, "high", "Car", 2, "Sedan")
_LOW = _plate(None, "36A-245.67", 0.62, "low", "Car", 2, "SUV", elapsed=118)
_NOT_READ = _plate(None, None, 0.0, "low", "Car", 2, None, fallback=True, elapsed=99)

ERROR_400 = _json({
    "invalid_image": _example("Ảnh hỏng / không phải ảnh", _envelope(False, "Ảnh không hợp lệ hoặc không giải mã được.",
                                                                    error_code="INVALID_IMAGE")),
    "invalid_request": _example("JSON sai (thiếu trường, sai kiểu)", _envelope(
        False, "Request không hợp lệ – kiểm tra JSON (trường bắt buộc, kiểu dữ liệu).", error_code="INVALID_REQUEST")),
})
ERROR_401 = _json({"unauthorized": _example(
    "Thiếu / sai X-Api-Key (khi service đặt VISION_API_KEY)",
    _envelope(False, "Thiếu hoặc sai X-Api-Key.", error_code="UNAUTHORIZED"))})
ERROR_413 = _json({"too_large": _example("Ảnh quá 8 MB", _envelope(False, "Ảnh tối đa 8 MB.",
                                                                   error_code="IMAGE_TOO_LARGE"))})
ERROR_500 = _json({"internal": _example("Lỗi không lường trước (chi tiết chỉ ghi log)", _envelope(
    False, "Đã xảy ra lỗi hệ thống, vui lòng thử lại.", error_code="INTERNAL_ERROR"))})

RECOGNIZE_200 = _json({"accepted": _example(
    "Đọc chắc chắn – được phép tự động xử lý", _envelope(True, OK_MESSAGE, _ACCEPTED),
    "plate có giá trị chỉ khi độ tin cậy ≥ 0,90 và đọc lại với khung cắt hẹp hơn vẫn ra cùng biển.")})
RECOGNIZE_422 = _json({
    "low_confidence": _example("Đọc được nhưng chưa chắc → nhân viên xác nhận", _envelope(
        False, LOW_MESSAGE, _LOW, "LOW_CONFIDENCE"), "plate = null; hiện plateCandidate + croppedImage cho nhân viên."),
    "plate_not_read": _example("Thấy xe nhưng không đọc được biển", _envelope(
        False, NOT_READ_MESSAGE, _NOT_READ, "PLATE_NOT_READ"),
        "usedFallbackRegion = true: không tìm thấy biển, đã thử đọc vùng đoán theo vị trí xe."),
})

BURST_200 = _json({"agreed": _example("3/3 khung đọc giống nhau", _envelope(True, OK_MESSAGE, {
    **_plate("30V-5759", "30V-5759", 1.0, "high", "Car", 2, "Sedan", elapsed=135),
    "frames": 3, "agreeingFrames": 3, "conflict": False}))})
BURST_422 = _json({
    "conflict": _example("Có khung đọc chắc chắn ra biển khác", _envelope(False, LOW_MESSAGE, {
        **_plate(None, "51F-888.38", 0.97, "high", "Car", 2, "Sedan", elapsed=402),
        "needsReview": True, "frames": 3, "agreeingFrames": 2, "conflict": True}, "LOW_CONFIDENCE"),
        "Thường do xe phía sau lọt vào khung hình → bắt buộc nhân viên xem."),
    "not_enough_agreement": _example("Chỉ 1 khung đọc được", _envelope(False, LOW_MESSAGE, {
        **_plate(None, "29A-061.31", 0.93, "high", "Car", 2, "Hatchback", elapsed=388),
        "needsReview": True, "frames": 3, "agreeingFrames": 1, "conflict": False}, "LOW_CONFIDENCE"),
        "Cần ≥ 2 khung đọc giống nhau mới tự động chấp nhận."),
})

SPOTS_200 = _json({"ok_and_free": _example("Ô đã đặt có đúng xe, ô bên cạnh trống", _envelope(True, "Phân tích ô đỗ thành công.", {
    "spots": [
        {"spotId": "B2-07", "occupied": True, "occupancyScore": 0.82, "vehicleType": "Car", "vehicleScore": 0.91,
         "bodyType": "Sedan", "plate": "51F-888.38", "plateCandidate": "51F-888.38", "status": "Ok",
         "needsReview": False, "message": "Đúng xe đã đặt."},
        {"spotId": "B2-08", "occupied": False, "occupancyScore": 0.0, "vehicleType": None, "vehicleScore": 0.0,
         "bodyType": None, "plate": None, "plateCandidate": None, "status": "Empty", "needsReview": False,
         "message": "Ô trống."},
    ],
    "vehicles": 1, "elapsedMs": 310})),
    "wrong_vehicle": _example("Đỗ sai chỗ: đọc chắc chắn biển khác biển đã đặt", _envelope(True, "Phân tích ô đỗ thành công.", {
        "spots": [{"spotId": "B2-07", "occupied": True, "occupancyScore": 0.79, "vehicleType": "Car",
                   "vehicleScore": 0.88, "bodyType": "SUV", "plate": "30G-916.32", "plateCandidate": "30G-916.32",
                   "status": "WrongVehicle", "needsReview": True,
                   "message": "Xe 30G-916.32 đỗ vào ô đã đặt cho 51F-888.38."}],
        "vehicles": 1, "elapsedMs": 296}),
        "AI chỉ cảnh báo – Backend quyết định ghi vi phạm. Không chắc biển thì status = Unverified."),
})

HEALTH_200 = _json({"ok": _example("Service sẵn sàng", {"status": "ok"})})

LEGACY_200 = _json({"accepted": _example("Đọc chắc chắn (khuôn response của python-ai cũ)", {
    "success": True, "plate": "51G-999.99", "vehicle_type_id": 2, "vehicle_type_name": "Car", "confidence": 1.0,
    "confidence_status": "high", "cropped_image": CROPPED,
    "message": "AI single-image analysis completed successfully!"})})
LEGACY_422 = _json({"low_confidence": _example("Chưa chắc → nhân viên xác nhận", {
    "success": False, "error_code": "LOW_CONFIDENCE", "plate_candidate": "36A-245.67", "needs_review": True,
    "vehicle_type_id": 2, "vehicle_type_name": "Car", "confidence": 0.62, "confidence_status": "low",
    "cropped_image": CROPPED, "message": LOW_MESSAGE})})

POST_PROCESS_200 = _json({
    "success": _example("Ghép thành biển hợp lệ", {"status": "success", "confidence_status": "high",
                                                   "formatted_plate": "51F-888.38", "avg_conf": 0.961,
                                                   "error_code": None}),
    "failed": _example("Không khớp mẫu biển VN", {"status": "failed", "confidence_status": "low",
                                                  "formatted_plate": "", "avg_conf": None,
                                                  "error_code": "INVALID_PATTERN"}),
})


def responses(ok: dict, review: dict | None = None, model: Any = None, review_description: str | None = None,
              auth: bool = True, upload: bool = True) -> dict:
    """Bảng response cho decorator của FastAPI: 200 (+ 422 nếu có) + các lỗi chung."""
    out: dict[int | str, dict] = {200: {"description": "Thành công", **ok}}
    if review is not None:
        out[422] = {"description": review_description or "Đọc được nhưng chưa đủ tin cậy / không đọc được biển – "
                                                          "vẫn có data, KHÔNG phải lỗi request", **review}
        if model is not None:
            out[422]["model"] = model
    out[400] = {"description": "Ảnh hoặc JSON không hợp lệ", **ERROR_400}
    if auth:
        out[401] = {"description": "Thiếu / sai X-Api-Key", **ERROR_401}
    if upload:
        out[413] = {"description": "Ảnh quá lớn", **ERROR_413}
    out[500] = {"description": "Lỗi hệ thống", **ERROR_500}
    return out
