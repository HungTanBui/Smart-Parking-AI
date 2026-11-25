"""FastAPI app. Nhận use case qua tham số (DI) → test chạy được với bản giả, không cần nạp model."""
from __future__ import annotations

import base64
import binascii
import hmac
import logging
from typing import Annotated

from fastapi import Body, Depends, FastAPI, Header, Request
from fastapi.exceptions import RequestValidationError
from fastapi.middleware.cors import CORSMiddleware
from fastapi.openapi.utils import get_openapi
from fastapi.responses import JSONResponse

from app.api import examples as ex
from app.api.schemas import (AnalyzeSpotsRequest, ApiResponse, CheckFaceRequest, EnrollFaceRequest, FaceBox,
                             FaceCheckResult, FaceEnrollment, FaceVerification,
                             PlateResult, RecognizeRequest, RegistrationFieldInfo, RegistrationFieldsInfo,
                             RegistrationRequest, RegistrationResult, SpotOut, SpotsResult, VerifyFaceRequest)
from app.application.analyze_spots import AnalyzeSpots, SpotResult
from app.application.face_scan import FaceScan
from app.application.read_registration import ReadRegistration, RegistrationError
from app.application.recognize_plate import PlateRecognition, RecognizePlate
from app.core.config import Settings
from app.domain.face import Challenge
from app.domain.registration import FieldReading
from app.domain.spot import Spot
from app.domain.vehicle import VehicleType

log = logging.getLogger("vision.api")

MESSAGES = {
    "INVALID_IMAGE": "Ảnh không hợp lệ hoặc không giải mã được.",
    "PLATE_NOT_READ": "Phát hiện được xe nhưng ảnh chưa đủ rõ để đọc biển số.",
    "LOW_CONFIDENCE": "Đọc được biển số nhưng độ tin cậy thấp – cần nhân viên xác nhận.",
    "MULTIPLE_PLATES": "Ảnh có nhiều biển số rõ – cần nhân viên xác nhận xe đang ở cổng.",
    **ex.FACE_MESSAGES,
    **ex.REGISTRATION_MESSAGES,
}


class ApiError(Exception):
    def __init__(self, status: int, code: str, message: str):
        self.status, self.code, self.message = status, code, message


def create_app(recognizer: RecognizePlate, settings: Settings | None = None,
               spot_analyzer: AnalyzeSpots | None = None, faces: FaceScan | None = None,
               registrations: ReadRegistration | None = None) -> FastAPI:
    settings = settings or Settings()
    app = FastAPI(title="Smart Parking – Vision Service",
                  description="Vietnamese license plate and vehicle type recognition from camera / uploaded images.",
                  version="2.0.0")
    app.add_middleware(CORSMiddleware, allow_origins=list(settings.cors_origins), allow_methods=["GET", "POST"],
                       allow_headers=["Content-Type", "X-Api-Key"])
    if not settings.api_key:
        log.warning("VISION_API_KEY chưa cấu hình → API không yêu cầu khoá (chỉ chấp nhận khi chạy trên máy dev).")

    def require_api_key(x_api_key: str | None = Header(default=None)) -> None:
        if settings.api_key and not hmac.compare_digest(x_api_key or "", settings.api_key):
            raise ApiError(401, "UNAUTHORIZED", "Thiếu hoặc sai X-Api-Key.")

    @app.middleware("http")
    async def limit_body(request: Request, call_next):
        length = request.headers.get("content-length")
        # base64 tăng ~4/3 kích thước ảnh gốc.
        if length and length.isdigit() and int(length) > settings.max_upload_bytes * 4 // 3 + 1024:
            return _error(413, "IMAGE_TOO_LARGE", f"Ảnh tối đa {settings.max_upload_mb:g} MB.")
        return await call_next(request)

    @app.exception_handler(ApiError)
    async def api_error(_: Request, exc: ApiError):
        return _error(exc.status, exc.code, exc.message)

    @app.exception_handler(RequestValidationError)
    async def invalid_request(_: Request, __: RequestValidationError):
        return _error(400, "INVALID_REQUEST", "Request không hợp lệ – kiểm tra JSON (trường bắt buộc, kiểu dữ liệu).")

    @app.exception_handler(Exception)
    async def unexpected(_: Request, exc: Exception):
        log.exception("Lỗi không lường trước", exc_info=exc)   # chi tiết chỉ ghi log, không trả cho client
        return _error(500, "INTERNAL_ERROR", "Đã xảy ra lỗi hệ thống, vui lòng thử lại.")

    @app.get("/health", tags=["Health"], summary="Check that the service is up",
             responses={200: {"description": "Service is ready", **ex.HEALTH_200}})
    def health():
        return {"status": "ok"}

    # Hàm thường (không async): FastAPI chạy trong thread pool → suy luận CPU không chặn event loop.
    @app.post("/api/v1/plates/recognize", tags=["Plates"], response_model=ApiResponse[PlateResult],
              response_model_by_alias=True, dependencies=[Depends(require_api_key)],
              summary="Read the plate in one image",
              description="Detect vehicles → detect plates → read the text. Every processed image returns **200**: "
                          "`autoAccepted = true` when the reading is confident enough to be processed automatically "
                          "(≥ 0.90 and the same plate on re-reads with tighter crops); otherwise `autoAccepted = "
                          "false` and `errorCode` says why (`LOW_CONFIDENCE` – staff confirms `plate`; `MULTIPLE_PLATES` – "
                          "another clear plate with a different number is in the image, staff confirms which vehicle "
                          "is at the gate; `PLATE_NOT_READ` – `plate` is null, staff types it). One plate per image: "
                          "the clearest plate that sits on a vehicle. For a camera, send a frame every ~0.5 s until "
                          "`autoAccepted = true`.",
              responses=ex.responses(ex.RECOGNIZE_200))
    def recognize(body: Annotated[RecognizeRequest, Body(openapi_examples=ex.RECOGNIZE_REQUEST)]):
        result = recognizer.execute(_decode(body.image, settings))
        if result.error_code == "INVALID_IMAGE":
            raise ApiError(400, "INVALID_IMAGE", MESSAGES["INVALID_IMAGE"])
        if result.accepted:
            return ApiResponse[PlateResult](success=True, message="Nhận diện biển số thành công.", data=_to_dto(result))
        return ApiResponse[PlateResult](success=True, message=MESSAGES[result.error_code],
                                        error_code=result.error_code, data=_to_dto(result))

    # Camera khu đỗ: ô nào có xe, loại xe, đúng xe đã đặt hay đỗ sai chỗ. Chỉ cảnh báo – Backend quyết định xử lý.
    if spot_analyzer is not None:
        @app.post("/api/v1/spots/analyze", tags=["Spots"], response_model=ApiResponse[SpotsResult],
                  response_model_by_alias=True, dependencies=[Depends(require_api_key)],
                  summary="Which spots are occupied, and by the booked vehicle (wrong-spot parking)",
                  description="Parking-area camera image + list of spots (polygons on the image). Returns each "
                              "spot's status: Empty / ReservedEmpty / Ok / WrongVehicle / WrongType / Unexpected / "
                              "Unverified. The AI only warns (`needsReview`); the Backend decides what to do.",
                  responses=ex.responses(ex.SPOTS_200))
        def analyze_spots(body: Annotated[AnalyzeSpotsRequest, Body(openapi_examples=ex.SPOTS_REQUEST)]):
            spots = [Spot(s.spot_id, tuple(s.polygon), s.expected_plate,
                          frozenset(VehicleType(t) for t in s.allowed_vehicle_types), s.reserved_only)
                     for s in body.spots]
            analysis = spot_analyzer.execute(_decode(body.image, settings), spots)
            if analysis.error_code:
                raise ApiError(400, analysis.error_code, MESSAGES[analysis.error_code])
            log.info("Phân tích %d ô đỗ, %d xe trong %d ms", len(analysis.spots), analysis.vehicles, analysis.elapsed_ms)
            data = SpotsResult(spots=[_spot_dto(r) for r in analysis.spots], vehicles=analysis.vehicles)
            return ApiResponse[SpotsResult](success=True, message="Phân tích ô đỗ thành công.", data=data)

    # Quét mặt chấm công. Service không lưu ảnh hay mẫu khuôn mặt và không ghi chúng vào log (dữ liệu sinh trắc học).
    if faces is not None:
        @app.post("/api/v1/faces/enroll", tags=["Faces"], response_model=ApiResponse[FaceEnrollment],
                  response_model_by_alias=True, dependencies=[Depends(require_api_key)],
                  summary="Build a face template with liveness from 2–6 frames (staff face enrollment)",
                  description="Enrollment requires a clear frontal frame followed by a head turn for liveness. A "
                              "printed photo or a photo on a screen is rejected with `LIVENESS_FAILED`. Returns a "
                              "template the Backend stores **encrypted** with the user (biometric data – only with "
                              "the staff member's consent) and sends back to /api/v1/faces/verify. Nothing is stored "
                              "here. A frame that cannot be used → **400** with the reason in `errorCode`.",
                  responses=ex.responses(ex.ENROLL_200, bad_request=ex.ENROLL_400, ok_description="Template built",
                                         bad_request_description="A frame cannot be used, invalid image or JSON"))
        def enroll_face(body: Annotated[EnrollFaceRequest, Body(openapi_examples=ex.ENROLL_REQUEST)]):
            result = faces.enroll.execute([_decode(image, settings) for image in body.images],
                                          Challenge(body.challenge) if body.challenge else None)
            if result.error_code:
                raise ApiError(400, result.error_code, _face_message(result.error_code, result.image_index,
                                                                     len(body.images)))
            log.info("Đăng ký khuôn mặt từ %d ảnh trong %d ms", result.image_count, result.elapsed_ms)
            return ApiResponse[FaceEnrollment](success=True, message=ex.ENROLL_MESSAGE, data=FaceEnrollment(
                template=result.template, image_count=result.image_count))

        @app.post("/api/v1/faces/verify", tags=["Faces"], response_model=ApiResponse[FaceVerification],
                  response_model_by_alias=True, dependencies=[Depends(require_api_key)],
                  summary="Check that the person in front of the camera is the enrolled staff member",
                  description="Every processed request returns **200**: `matched = true` when the most frontal frame "
                              "matches the template (cosine ≥ `threshold`) and, with 2–5 frames, the head turned "
                              "enough (`livenessPassed`) – a printed photo or a photo on a screen does not pass. "
                              "Otherwise `matched = false` and `errorCode` says why (`FACE_MISMATCH`, "
                              "`LIVENESS_FAILED`, `FACE_NOT_FOUND`, ...). The AI only answers; the Backend decides "
                              "whether to record the attendance or send it to a manager. A video replay can still "
                              "pass liveness, so keep the geofence and manager review.",
                  responses=ex.responses(ex.VERIFY_200, bad_request=ex.VERIFY_400,
                                         ok_description="Request processed (check matched / errorCode)",
                                         bad_request_description="Invalid template, image or JSON"))
        def verify_face(body: Annotated[VerifyFaceRequest, Body(openapi_examples=ex.VERIFY_REQUEST)]):
            result = faces.verify.execute([_decode(image, settings) for image in body.images], body.template,
                                          Challenge(body.challenge) if body.challenge else None)
            if result.error_code in ("INVALID_IMAGE", "TEMPLATE_INVALID"):
                raise ApiError(400, result.error_code, MESSAGES[result.error_code])
            log.info("Xác minh khuôn mặt: khớp=%s, điểm=%s, người thật=%s, %d khung hình, %d ms", result.matched,
                     result.score, result.liveness_passed, len(body.images), result.elapsed_ms)
            data = FaceVerification(matched=result.matched, score=result.score, threshold=result.threshold,
                                    liveness_checked=result.liveness_checked, liveness_passed=result.liveness_passed)
            message = ex.VERIFY_MESSAGE if result.matched else                 _face_message(result.error_code, result.image_index, len(body.images))
            return ApiResponse[FaceVerification](success=True, message=message, error_code=result.error_code,
                                                 data=data)

        # Trang chụp gọi vài lần mỗi giây → KHÔNG ghi log mỗi lần gọi; không trích vector đặc trưng.
        @app.post("/api/v1/faces/check", tags=["Faces"], response_model=ApiResponse[FaceCheckResult],
                  response_model_by_alias=True, dependencies=[Depends(require_api_key)],
                  summary="Check face position for guided capture (no face template)",
                  description="Fast pose check of ONE small frame for the guided capture page, which polls it ~4 times "
                              "per second and captures a frame only when the answer says so: wait for `frontal = "
                              "true` (looking straight), then wait for `yaw` to reach the requested side (turn left: "
                              "`yaw` > 0, turn right: `yaw` < 0, the person's own side, image not mirrored). Uses the "
                              "same face picking, quality rules and yaw as enroll / verify, so a frame that is ready "
                              "here passes there. No face template is computed and nothing is stored or logged. Every "
                              "readable image returns **200**: `issue` is null when the frame is usable, otherwise "
                              "`FACE_NOT_FOUND`, `MULTIPLE_FACES` (no face picked: `yaw` and `box` are null) or "
                              "`FACE_TOO_SMALL` / `FACE_TOO_DARK` / `FACE_TOO_BRIGHT` / `FACE_BLURRY` (face picked: "
                              "`yaw` and `box` are filled, so the page can still draw the box and show the hint). "
                              "`FACE_NOT_FRONTAL` is never returned – turning is expected. A broken image → **400**.",
                  responses=ex.responses(ex.CHECK_200, ok_description="Frame checked (read faceFound / issue / yaw)",
                                         bad_request_description="Invalid image or JSON"))
        def check_face(body: Annotated[CheckFaceRequest, Body(openapi_examples=ex.CHECK_REQUEST)]):
            result = faces.check.execute(_decode(body.image, settings))
            if result.issue == "INVALID_IMAGE":
                raise ApiError(400, "INVALID_IMAGE", MESSAGES["INVALID_IMAGE"])
            x1, y1, x2, y2 = result.box or (0.0, 0.0, 0.0, 0.0)
            box = FaceBox(x=round(x1, 1), y=round(y1, 1), width=round(x2 - x1, 1), height=round(y2 - y1, 1)) \
                if result.box else None
            data = FaceCheckResult(face_found=result.face_found, issue=result.issue,
                                   yaw=round(result.yaw, 3) if result.yaw is not None else None,
                                   frontal=result.frontal, box=box, image_width=result.image_width,
                                   image_height=result.image_height)
            return ApiResponse[FaceCheckResult](success=True, message=MESSAGES[result.issue] if result.issue
                                                else ex.CHECK_OK_MESSAGE, error_code=result.issue, data=data)

    # Đọc cà vẹt: chỉ trả 4 trường (biển số, nhãn hiệu, số loại, màu sơn). Họ tên, địa chỉ, số máy, số khung không bao giờ
    # được trích; ảnh và kết quả không được ghi log hay lưu.
    if registrations is not None:
        @app.post("/api/v1/registrations/read", tags=["Registrations"], response_model=ApiResponse[RegistrationResult],
                  response_model_by_alias=True, dependencies=[Depends(require_api_key)],
                  summary="Read plate, brand, model code and colour from a vehicle registration certificate",
                  description="Photo of a Vietnamese car / motorbike registration certificate (cà vẹt) → exactly four "
                              "values: `plate`, `brand`, `modelCode`, `color`. Nothing else on the card (owner, address, "
                              "engine / chassis numbers) is read, returned, logged or stored. A value that cannot be "
                              "read is `null`; `fields.<name>.needsReview = true` means staff should check or type it "
                              "(always true for `null`). The brand is snapped to a list of brands sold in Vietnam; an "
                              "unknown brand comes back as read with `needsReview = true`. A photo with no readable "
                              "value at all (blank template, not a certificate, too blurry) → **400** "
                              "`REGISTRATION_UNREADABLE`.",
                  responses=ex.responses(ex.REGISTRATION_200, bad_request=ex.REGISTRATION_400, upload=False,
                                         ok_description="Certificate read (check fields.*.needsReview)",
                                         bad_request_description="Invalid image, unreadable certificate or JSON"))
        def read_registration(body: Annotated[RegistrationRequest, Body(openapi_examples=ex.REGISTRATION_REQUEST)]):
            try:
                reading = registrations.execute(_decode(body.image, settings))
            except RegistrationError as error:
                raise ApiError(400, error.code, MESSAGES[error.code])
            fields = reading.fields
            log.info("Đọc cà vẹt: %d / 4 trường, xoay %d°, %d ms", fields.found, reading.rotation * 90,
                     reading.elapsed_ms)       # chỉ ghi số lượng, không ghi giá trị
            data = RegistrationResult(
                plate=fields.plate.value, brand=fields.brand.value, model_code=fields.model_code.value,
                color=fields.color.value,
                fields=RegistrationFieldsInfo(plate=_field_dto(fields.plate), brand=_field_dto(fields.brand),
                                              model_code=_field_dto(fields.model_code),
                                              color=_field_dto(fields.color)))
            return ApiResponse[RegistrationResult](success=True, message=ex.REGISTRATION_MESSAGE, data=data)

    def openapi() -> dict:
        if app.openapi_schema is None:
            schema = get_openapi(title=app.title, version=app.version, description=app.description, routes=app.routes)
            for path in schema.get("paths", {}).values():
                for operation in path.values():
                    error = operation.get("responses", {}).get("422", {})
                    if "HTTPValidationError" in str(error):
                        del operation["responses"]["422"]
            for name in ("HTTPValidationError", "ValidationError"):
                schema.get("components", {}).get("schemas", {}).pop(name, None)
            app.openapi_schema = schema
        return app.openapi_schema

    app.openapi = openapi
    return app


def _decode(image: str, settings: Settings) -> bytes:
    data = image.split(",", 1)[1] if image.startswith("data:") else image
    try:
        raw = base64.b64decode(data, validate=False)
    except (binascii.Error, ValueError):
        raise ApiError(400, "INVALID_IMAGE", MESSAGES["INVALID_IMAGE"])
    if len(raw) > settings.max_upload_bytes:
        raise ApiError(413, "IMAGE_TOO_LARGE", f"Ảnh tối đa {settings.max_upload_mb:g} MB.")
    return raw


def _face_message(code: str, image_index: int | None, image_count: int) -> str:
    """Nhiều ảnh thì nói rõ ảnh thứ mấy có vấn đề."""
    message = MESSAGES[code]
    return f"Ảnh {image_index}: {message}" if image_index and image_count > 1 else message


def _field_dto(field: FieldReading) -> RegistrationFieldInfo:
    return RegistrationFieldInfo(confidence=round(field.confidence, 3), needs_review=field.needs_review)


def _to_dto(r: PlateRecognition) -> PlateResult:
    return PlateResult(plate=r.plate_candidate, confidence=r.confidence, auto_accepted=r.accepted,
                       vehicle_type=r.vehicle_type.value,
                       body_type=r.body_type.value if r.body_type else None,
                       cropped_image=_data_url(r.plate_image_jpeg))


def _spot_dto(r: SpotResult) -> SpotOut:
    return SpotOut(spot_id=r.spot_id, occupied=r.occupied, occupancy_score=r.occupancy_score,
                   vehicle_type=r.vehicle_type.value if r.vehicle_type else None, vehicle_score=r.vehicle_score,
                   body_type=r.body_type.value if r.body_type else None,
                   plate=r.plate, plate_candidate=r.plate_candidate, status=r.verdict.status.value,
                   needs_review=r.verdict.needs_review, message=r.verdict.reason)


def _data_url(jpeg: bytes | None) -> str | None:
    return f"data:image/jpeg;base64,{base64.b64encode(jpeg).decode()}" if jpeg else None


def _error(status: int, code: str, message: str) -> JSONResponse:
    body = ApiResponse[dict](success=False, message=message, error_code=code)
    return JSONResponse(body.model_dump(mode="json", by_alias=True), status_code=status)
