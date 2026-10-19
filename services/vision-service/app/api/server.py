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
from app.api.schemas import (AnalyzeSpotsRequest, ApiResponse, BurstResult, PlateResult, PostProcessRequest,
                             RecognizeBurstRequest, RecognizeRequest, SpotOut, SpotsResult)
from app.application.analyze_spots import AnalyzeSpots, SpotResult
from app.application.recognize_burst import RecognizeBurst
from app.application.recognize_plate import PlateRecognition, RecognizePlate
from app.core.config import Settings
from app.domain.plate import TextSegment, parse_plate
from app.domain.spot import Spot
from app.domain.vehicle import VehicleType

log = logging.getLogger("vision.api")

MESSAGES = {
    "INVALID_IMAGE": "Ảnh không hợp lệ hoặc không giải mã được.",
    "PLATE_NOT_READ": "Phát hiện được xe nhưng ảnh chưa đủ rõ để đọc biển số.",
    "LOW_CONFIDENCE": "Đọc được biển số nhưng độ tin cậy thấp – cần nhân viên xác nhận.",
}
STATUS = {"INVALID_IMAGE": 400, "PLATE_NOT_READ": 422, "LOW_CONFIDENCE": 422}


class ApiError(Exception):
    def __init__(self, status: int, code: str, message: str):
        self.status, self.code, self.message = status, code, message


def create_app(recognizer: RecognizePlate, settings: Settings | None = None,
               spot_analyzer: AnalyzeSpots | None = None) -> FastAPI:
    settings = settings or Settings()
    app = FastAPI(title="Smart Parking – Vision Service",
                  description="Vietnamese license plate and vehicle type recognition from camera / uploaded images.",
                  version="1.1.0")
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
              description="Detect vehicles → detect plates → read the text. `data.plate` is set only when the reading "
                          "is confident enough to be processed automatically (≥ 0.90 and the same plate on re-reads "
                          "with tighter crops); otherwise **422** with `plateCandidate` for staff to confirm. One "
                          "plate per image: the clearest plate that sits on a vehicle.",
              responses=ex.responses(ex.RECOGNIZE_200, ex.RECOGNIZE_422, ApiResponse[PlateResult]))
    def recognize(body: Annotated[RecognizeRequest, Body(openapi_examples=ex.RECOGNIZE_REQUEST)]):
        result = recognizer.execute(_decode(body.image, settings))
        data = _to_dto(result)
        if result.accepted:
            return ApiResponse[PlateResult](success=True, message="Nhận diện biển số thành công.", data=data)
        payload = ApiResponse[PlateResult](success=False, message=MESSAGES[result.error_code],
                                           error_code=result.error_code, data=data)
        return JSONResponse(payload.model_dump(mode="json", by_alias=True), status_code=STATUS[result.error_code])

    burst = RecognizeBurst(recognizer)

    @app.post("/api/v1/plates/recognize-burst", tags=["Plates"], response_model=ApiResponse[BurstResult],
              response_model_by_alias=True, dependencies=[Depends(require_api_key)],
              summary="Read the plate from 3–5 frames of one vehicle pass (voting)",
              description="Reads every frame, then votes: accepted automatically only when **≥ 2 frames** read the "
                          "same plate and **no** frame confidently read a different one (`conflict`). Use it for "
                          "entry / exit gate cameras.",
              responses=ex.responses(ex.BURST_200, ex.BURST_422, ApiResponse[BurstResult]))
    def recognize_burst(body: Annotated[RecognizeBurstRequest, Body(openapi_examples=ex.BURST_REQUEST)]):
        result = burst.execute([_decode(image, settings) for image in body.images])
        if result.best_frame is None:
            raise ApiError(400, "INVALID_IMAGE", MESSAGES["INVALID_IMAGE"])
        v = result.vote
        base = _to_dto(result.best_frame).model_dump()
        base.update(plate=v.plate, plate_candidate=v.plate_candidate, confidence=v.confidence,
                    needs_review=not v.accepted and v.plate_candidate is not None)
        data = BurstResult(**base, frames=v.frames, agreeing_frames=v.agreeing, conflict=v.conflict)
        if v.accepted:
            return ApiResponse[BurstResult](success=True, message="Nhận diện biển số thành công.", data=data)
        payload = ApiResponse[BurstResult](success=False, message=MESSAGES[result.error_code],
                                           error_code=result.error_code, data=data)
        return JSONResponse(payload.model_dump(mode="json", by_alias=True), status_code=STATUS[result.error_code])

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
            data = SpotsResult(spots=[_spot_dto(r) for r in analysis.spots], vehicles=analysis.vehicles,
                               elapsed_ms=analysis.elapsed_ms)
            return ApiResponse[SpotsResult](success=True, message="Phân tích ô đỗ thành công.", data=data)

    # ── Tương thích frontend cũ (python-ai/main.py) – giữ nguyên đường dẫn & khuôn response, thêm trường mới. ──
    @app.post("/api/v1/stream/recognize_uploaded_image", tags=["Legacy"], dependencies=[Depends(require_api_key)],
              summary="(Legacy) Read the plate in one image – python-ai response shape",
              description="Kept for the old frontend. New code should use `POST /api/v1/plates/recognize`.",
              responses=ex.responses(ex.LEGACY_200, ex.LEGACY_422))
    def recognize_legacy(body: Annotated[RecognizeRequest, Body(openapi_examples=ex.RECOGNIZE_REQUEST)]):
        result = recognizer.execute(_decode(body.image, settings))
        common = {
            "vehicle_type_id": result.vehicle_type.legacy_id,
            "vehicle_type_name": "Motorbike" if result.vehicle_type.value == "Unknown" else result.vehicle_type.value,
            "confidence": result.confidence,
            "confidence_status": result.confidence_status.value,
            "cropped_image": _data_url(result.plate_image_jpeg),
        }
        if result.accepted:
            return {"success": True, "plate": result.plate, **common, "message": "AI single-image analysis completed successfully!"}
        return JSONResponse({"success": False, "error_code": result.error_code, "plate_candidate": result.plate_candidate,
                             "needs_review": result.needs_review, **common, "message": MESSAGES[result.error_code]},
                            status_code=STATUS[result.error_code])

    @app.post("/api/v1/post_process", tags=["Legacy"], dependencies=[Depends(require_api_key)],
              summary="(Legacy) Turn existing OCR text into a valid Vietnamese plate",
              description="Takes text segments from another OCR engine and fixes common confusions (O/0, B/8...) using "
                          "Vietnamese plate formats.",
              responses=ex.responses(ex.POST_PROCESS_200, upload=False))
    def post_process(body: Annotated[PostProcessRequest, Body(openapi_examples=ex.POST_PROCESS_REQUEST)]):
        boxes = body.bounding_boxes or []
        segments = [TextSegment(text, body.confidence_scores[i] if i < len(body.confidence_scores) else 1.0,
                                tuple(boxes[i]) if i < len(boxes) and len(boxes[i]) == 4 else None)
                    for i, text in enumerate(body.raw_ocr)]
        aspect = body.image_meta.get("aspect_ratio")
        reading = parse_plate(segments, square_plate={"square": True, "long": False}.get(aspect))
        return {"status": "success" if reading.success else "failed",
                "confidence_status": reading.confidence_status.value,
                "formatted_plate": reading.formatted_plate,
                "avg_conf": reading.average_confidence if reading.success else None,
                "error_code": reading.error_code}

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


def _to_dto(r: PlateRecognition) -> PlateResult:
    return PlateResult(plate=r.plate, plate_candidate=r.plate_candidate, needs_review=r.needs_review,
                       confidence=r.confidence, confidence_status=r.confidence_status.value,
                       vehicle_type=r.vehicle_type.value, vehicle_type_id=r.vehicle_type.legacy_id,
                       body_type=r.body_type.value if r.body_type else None,
                       used_fallback_region=r.used_fallback_region, cropped_image=_data_url(r.plate_image_jpeg),
                       elapsed_ms=r.elapsed_ms)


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
