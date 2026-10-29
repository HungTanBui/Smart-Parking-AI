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
    assert body["data"]["plate"] == "51F-888.38" and body["data"]["autoAccepted"] is True
    assert body["data"]["vehicleType"] == "Car"
    assert body["data"]["croppedImage"].startswith("data:image/jpeg;base64,")
    assert set(body["data"]) == {"plate", "confidence", "autoAccepted", "vehicleType", "bodyType", "croppedImage"}
    assert 0.9 <= body["data"]["confidence"] <= 1


def test_low_confidence_is_200_but_not_auto_accepted():
    r = client(segments=(("31F-888.38", 0.47),)).post("/api/v1/plates/recognize", json={"image": IMAGE})
    assert r.status_code == 200
    body = r.json()
    assert body["success"] is True and body["errorCode"] == "LOW_CONFIDENCE"
    assert body["data"]["plate"] == "31F-888.38" and body["data"]["autoAccepted"] is False
    assert body["data"]["confidence"] < 0.9           # the reason it was not auto accepted


def test_unreadable_plate_is_200_with_null_plate():
    r = client(segments=()).post("/api/v1/plates/recognize", json={"image": IMAGE})
    assert r.status_code == 200
    body = r.json()
    assert body["errorCode"] == "PLATE_NOT_READ" and body["data"]["plate"] is None
    assert body["data"]["autoAccepted"] is False and body["data"]["confidence"] == 0


def test_broken_image_is_400_without_data():
    broken = base64.b64encode(b"not-an-image").decode()
    r = client().post("/api/v1/plates/recognize", json={"image": broken})
    assert r.status_code == 400
    assert r.json()["errorCode"] == "INVALID_IMAGE" and r.json()["data"] is None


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


def test_internal_errors_do_not_leak_details():
    app = create_app(_Exploding(), Settings(api_key=""))
    r = TestClient(app, raise_server_exceptions=False).post("/api/v1/plates/recognize", json={"image": IMAGE})
    assert r.status_code == 500 and "bí mật" not in r.text and r.json()["errorCode"] == "INTERNAL_ERROR"


class _Exploding:
    def execute(self, _):
        raise RuntimeError("chi tiết bí mật về server")


def test_swagger_examples_match_the_response_schemas():
    from app.api import examples as ex
    from app.api.schemas import ApiResponse, PlateResult, SpotsResult

    def values(block):
        return [e["value"] for e in block["content"]["application/json"]["examples"].values()]

    for model, blocks in ((ApiResponse[PlateResult], (ex.RECOGNIZE_200,)),
                          (ApiResponse[SpotsResult], (ex.SPOTS_200,)),
                          (ApiResponse[dict], (ex.ERROR_400, ex.ERROR_401, ex.ERROR_413, ex.ERROR_500))):
        for block in blocks:
            for value in values(block):
                model.model_validate(value)   # sai tên trường / kiểu dữ liệu → ValidationError
    fields = set(PlateResult.model_json_schema(by_alias=True)["properties"])
    for value in values(ex.RECOGNIZE_200):
        assert value["success"] is True and set(value["data"]) == fields   # không thừa trường cũ
        if not value["data"]["autoAccepted"]:
            assert value["errorCode"] in ("LOW_CONFIDENCE", "MULTIPLE_PLATES", "PLATE_NOT_READ")


def test_openapi_documents_real_error_shapes_only():
    spec = client().get("/openapi.json").json()
    assert "HTTPValidationError" not in str(spec)   # request sai trả 400 INVALID_REQUEST, không phải detail/loc/msg
    assert "/api/v1/plates/recognize-burst" not in spec["paths"]
    recognize = spec["paths"]["/api/v1/plates/recognize"]["post"]
    assert set(recognize["responses"]) == {"200", "400", "401", "413", "500"}
    assert "low_confidence" in recognize["responses"]["200"]["content"]["application/json"]["examples"]
    assert "data_url" in recognize["requestBody"]["content"]["application/json"]["examples"]
