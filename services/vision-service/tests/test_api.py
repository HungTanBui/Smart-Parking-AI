import base64

import pytest
from fastapi.testclient import TestClient

from app.api.server import create_app
from app.core.config import Settings
from tests.fakes import recognizer

IMAGE = base64.b64encode(b"img").decode()


def client(segments=(("51F-888.38", 0.95),), **settings):
    s = Settings(**{"api_key": "", "max_upload_mb": 1.0, **settings})
    return TestClient(create_app(recognizer(list(segments)), s), raise_server_exceptions=False)


def test_health():
    assert client().get("/health").json() == {"status": "ok"}


def test_recognize_returns_standard_envelope():
    body = client().post("/api/v1/plates/recognize", json={"image": "data:image/jpeg;base64," + IMAGE}).json()
    assert body["success"] is True and body["errorCode"] is None
    assert body["data"]["plate"] == "51F-888.38" and body["data"]["vehicleTypeId"] == 2
    assert body["data"]["croppedImage"].startswith("data:image/jpeg;base64,")


def test_low_confidence_is_422_with_candidate():
    r = client(segments=(("31F-888.38", 0.47),)).post("/api/v1/plates/recognize", json={"image": IMAGE})
    assert r.status_code == 422
    body = r.json()
    assert body["errorCode"] == "LOW_CONFIDENCE" and body["data"]["plateCandidate"] == "31F-888.38"
    assert body["data"]["plate"] is None and body["data"]["needsReview"] is True


def test_missing_image_is_400():
    r = client().post("/api/v1/plates/recognize", json={})
    assert r.status_code == 400 and r.json()["errorCode"] == "INVALID_REQUEST"


def test_too_large_image_is_413():
    big = base64.b64encode(b"x" * (2 * 1024 * 1024)).decode()
    r = client().post("/api/v1/plates/recognize", json={"image": big})
    assert r.status_code == 413 and r.json()["errorCode"] == "IMAGE_TOO_LARGE"


@pytest.mark.parametrize("key, status", [(None, 401), ("sai", 401), ("bi-mat", 200)])
def test_api_key_is_enforced_when_configured(key, status):
    headers = {"X-Api-Key": key} if key else {}
    r = client(api_key="bi-mat").post("/api/v1/plates/recognize", json={"image": IMAGE}, headers=headers)
    assert r.status_code == status


def test_legacy_endpoint_keeps_old_shape():
    body = client().post("/api/v1/stream/recognize_uploaded_image", json={"image": IMAGE}).json()
    assert body["success"] is True and body["plate"] == "51F-888.38"
    assert body["vehicle_type_id"] == 2 and body["vehicle_type_name"] == "Car"


def test_legacy_endpoint_no_longer_reports_success_for_low_confidence():
    r = client(segments=(("31F-888.38", 0.47),)).post("/api/v1/stream/recognize_uploaded_image", json={"image": IMAGE})
    assert r.status_code == 422 and r.json()["success"] is False and r.json()["plate_candidate"] == "31F-888.38"


def test_legacy_post_process():
    body = client().post("/api/v1/post_process", json={"raw_ocr": ["30E", "485.88"], "confidence_scores": [0.9, 0.9],
                                                       "bounding_boxes": [[0, 0, 60, 20], [0, 25, 90, 45]]}).json()
    assert body["status"] == "success" and body["formatted_plate"] == "30E-485.88"


def test_internal_errors_do_not_leak_details():
    app = create_app(_Exploding(), Settings(api_key=""))
    r = TestClient(app, raise_server_exceptions=False).post("/api/v1/plates/recognize", json={"image": IMAGE})
    assert r.status_code == 500 and "bí mật" not in r.text and r.json()["errorCode"] == "INTERNAL_ERROR"


class _Exploding:
    def execute(self, _):
        raise RuntimeError("chi tiết bí mật về server")


def test_swagger_examples_match_the_response_schemas():
    from app.api import examples as ex
    from app.api.schemas import ApiResponse, BurstResult, PlateResult, SpotsResult

    def values(block):
        return [e["value"] for e in block["content"]["application/json"]["examples"].values()]

    for model, blocks in ((ApiResponse[PlateResult], (ex.RECOGNIZE_200, ex.RECOGNIZE_422)),
                          (ApiResponse[BurstResult], (ex.BURST_200, ex.BURST_422)),
                          (ApiResponse[SpotsResult], (ex.SPOTS_200,)),
                          (ApiResponse[dict], (ex.ERROR_400, ex.ERROR_401, ex.ERROR_413, ex.ERROR_500))):
        for block in blocks:
            for value in values(block):
                model.model_validate(value)   # sai tên trường / kiểu dữ liệu → ValidationError
    for value in values(ex.RECOGNIZE_422) + values(ex.BURST_422):
        assert value["data"]["plate"] is None and value["errorCode"] in ("LOW_CONFIDENCE", "PLATE_NOT_READ")


def test_openapi_documents_real_error_shapes_only():
    spec = client().get("/openapi.json").json()
    assert "HTTPValidationError" not in str(spec)   # request sai trả 400 INVALID_REQUEST, không phải detail/loc/msg
    recognize = spec["paths"]["/api/v1/plates/recognize"]["post"]
    assert {"200", "400", "401", "413", "422", "500"} <= set(recognize["responses"])
    assert "low_confidence" in recognize["responses"]["422"]["content"]["application/json"]["examples"]
    assert "data_url" in recognize["requestBody"]["content"]["application/json"]["examples"]
