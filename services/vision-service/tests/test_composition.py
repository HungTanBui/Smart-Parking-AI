"""Composition root (app/main.py) và 2 adapter dự phòng (YOLO Ultralytics, EasyOCR).

Không nạp model thật: ultralytics / easyocr / torch / uvicorn được thay bằng module giả qua sys.modules, nên test chạy
được cả trong image CI chỉ có ONNX Runtime.
"""
import sys
import threading
import types
from dataclasses import replace

import numpy as np
import pytest

import app.main as main_module
from app.core.config import Settings
from app.domain.vehicle import VehicleType


# ───────────────────────── thư viện giả ─────────────────────────

class _Rows:
    def __init__(self, rows):
        self._rows = rows

    def tolist(self):
        return list(self._rows)


class FakeYolo:
    created = []

    def __init__(self, weights):
        self.weights, self.device, self.calls = weights, None, []
        FakeYolo.created.append(self)

    def to(self, device):
        self.device = device

    def __call__(self, image, **kwargs):
        self.calls.append(kwargs)
        car = [10, 20, 110, 220, 0.9, 2]          # COCO 2 = car
        person = [0, 0, 5, 5, 0.8, 0]             # COCO 0 = người → bỏ
        bike = [1, 2, 3, 4, 0.7, 3]               # COCO 3 = xe máy
        return [types.SimpleNamespace(boxes=types.SimpleNamespace(data=_Rows([car, person, bike]))),
                types.SimpleNamespace(boxes=None)]


class FakeEasyReader:
    def __init__(self, langs, gpu):
        self.langs, self.gpu, self.calls = langs, gpu, 0

    def readtext(self, image):
        self.calls += 1
        if self.calls == 1:
            raise RuntimeError("biến thể lỗi")   # một biến thể lỗi không làm hỏng cả lượt
        if self.calls == 2:
            return []
        if self.calls == 3:
            return [([(0, 0), (10, 0), (10, 5), (0, 5)], "51F", 0.6)]
        return [([(0, 0), (40, 0), (40, 12), (0, 12)], "51F", 0.95),
                ([(42, 0), (90, 0), (90, 12), (42, 12)], "888.38", 0.9)]


@pytest.fixture
def fake_ultralytics(monkeypatch):
    FakeYolo.created = []
    monkeypatch.setitem(sys.modules, "ultralytics", types.SimpleNamespace(YOLO=FakeYolo))
    monkeypatch.delitem(sys.modules, "app.infrastructure.detection.yolo", raising=False)
    import app.infrastructure.detection.yolo as yolo
    return yolo


@pytest.fixture
def fake_easyocr(monkeypatch):
    monkeypatch.setitem(sys.modules, "easyocr", types.SimpleNamespace(Reader=FakeEasyReader))
    monkeypatch.delitem(sys.modules, "app.infrastructure.ocr.easyocr_reader", raising=False)
    import app.infrastructure.ocr.easyocr_reader as easy
    return easy


def settings_in(tmp_path, **over):
    base = Settings(vehicle_model=tmp_path / "yolov8n.pt", plate_model=tmp_path / "plate.pt",
                    ocr_model=tmp_path / "ocr.onnx", body_type_model=tmp_path / "body.onnx",
                    device="cpu", runtime="auto", ocr_engine="auto")
    return replace(base, **over)


# ───────────────────────── app/main.py ─────────────────────────

def test_resolve_device_keeps_explicit_choice():
    assert main_module.resolve_device("cuda") == "cuda"


def test_resolve_device_auto_uses_torch_when_available(monkeypatch):
    fake_torch = types.SimpleNamespace(cuda=types.SimpleNamespace(is_available=lambda: True))
    monkeypatch.setitem(sys.modules, "torch", fake_torch)
    assert main_module.resolve_device("auto") == "cuda"
    fake_torch.cuda.is_available = lambda: False
    assert main_module.resolve_device("auto") == "cpu"


def test_resolve_device_auto_without_torch_is_cpu(monkeypatch):
    monkeypatch.setitem(sys.modules, "torch", None)          # import torch → ImportError
    assert main_module.resolve_device("auto") == "cpu"


def test_resolve_runtime_prefers_onnx_only_when_every_model_has_an_onnx_file(tmp_path):
    s = settings_in(tmp_path)
    assert main_module.resolve_runtime(replace(s, runtime="torch")) == "torch"
    assert main_module.resolve_runtime(s) == "torch"                       # chưa có .onnx nào
    (tmp_path / "yolov8n.onnx").write_bytes(b"x")
    assert main_module.resolve_runtime(s) == "onnx"                        # chưa có model biển .pt → chỉ cần model xe
    (tmp_path / "plate.pt").write_bytes(b"x")
    assert main_module.resolve_runtime(s) == "torch"                       # có model biển nhưng thiếu plate.onnx
    (tmp_path / "plate.onnx").write_bytes(b"x")
    assert main_module.resolve_runtime(s) == "onnx"


def test_resolve_ocr_engine(tmp_path):
    s = settings_in(tmp_path)
    assert main_module.resolve_ocr_engine(s) == "easyocr"
    (tmp_path / "ocr.onnx").write_bytes(b"x")
    assert main_module.resolve_ocr_engine(s) == "crnn"
    assert main_module.resolve_ocr_engine(replace(s, ocr_engine="easyocr")) == "easyocr"


def test_build_body_types_is_optional(tmp_path, monkeypatch):
    s = settings_in(tmp_path)
    assert main_module.build_body_types(s) is None
    (tmp_path / "body.onnx").write_bytes(b"x")
    import app.infrastructure.classification.onnx_body_type as body
    monkeypatch.setattr(body, "OnnxBodyTypeClassifier", lambda path: ("classifier", path))
    assert main_module.build_body_types(s) == ("classifier", str(tmp_path / "body.onnx"))


def test_build_reader_picks_crnn_or_easyocr(tmp_path, monkeypatch, fake_easyocr):
    import app.infrastructure.ocr.crnn_reader as crnn
    monkeypatch.setattr(crnn, "CrnnReader", lambda path: ("crnn", path))
    s = settings_in(tmp_path, ocr_engine="crnn")
    assert main_module.build_reader(s, "cpu") == ("crnn", str(tmp_path / "ocr.onnx"))
    reader = main_module.build_reader(settings_in(tmp_path, ocr_engine="easyocr"), "cuda")
    assert isinstance(reader, fake_easyocr.EasyOcrReader) and reader._reader.gpu is True


class _Recorder:
    """Thay cho detector: ghi lại tham số khởi tạo."""
    made = []

    def __init__(self, path, **kwargs):
        self.path, self.kwargs = path, kwargs
        _Recorder.made.append(self)


def test_build_components_with_onnx_runtime(tmp_path, monkeypatch):
    import app.infrastructure.detection.onnx_yolo as onnx_yolo
    import app.infrastructure.ocr.crnn_reader as crnn
    _Recorder.made = []
    monkeypatch.setattr(onnx_yolo, "OnnxVehicleDetector", _Recorder)
    monkeypatch.setattr(onnx_yolo, "OnnxPlateDetector", _Recorder)
    monkeypatch.setattr(crnn, "CrnnReader", lambda path: "crnn-reader")
    for name in ("yolov8n.onnx", "plate.pt", "plate.onnx", "ocr.onnx"):
        (tmp_path / name).write_bytes(b"x")
    s = settings_in(tmp_path)
    parts = main_module.build_components(s)
    plate, vehicles, spots = _Recorder.made
    assert plate.path.endswith("plate.onnx") and vehicles.path.endswith("yolov8n.onnx")
    assert spots.kwargs["shared"] is vehicles and spots.kwargs["imgsz"] == s.spot_imgsz
    assert "device" not in vehicles.kwargs                    # ONNX không nhận tham số device
    assert parts.reader == "crnn-reader" and parts.body_types is None
    assert isinstance(parts.lock, type(threading.Lock()))
    recognizer = main_module.build_recognizer(s, parts)
    analyzer = main_module.build_spot_analyzer(s, parts)
    assert recognizer is not None and analyzer is not None


def test_build_components_with_torch_runtime_and_no_plate_model(tmp_path, monkeypatch, fake_ultralytics, fake_easyocr):
    s = settings_in(tmp_path, runtime="torch", ocr_engine="easyocr")
    parts = main_module.build_components(s)
    assert parts.plates is None                               # thiếu model biển → đoán vùng biển bằng hình học
    assert [m.device for m in FakeYolo.created] == ["cpu"]    # model xe nạp 1 lần, khu đỗ dùng chung
    assert parts.spot_vehicles._model is parts.vehicles._model
    # build_recognizer / build_spot_analyzer tự dựng component khi không truyền sẵn
    assert main_module.build_recognizer(s) is not None
    assert main_module.build_spot_analyzer(s) is not None


def test_main_serves_the_app_with_uvicorn(tmp_path, monkeypatch):
    served = {}
    monkeypatch.setitem(sys.modules, "uvicorn", types.SimpleNamespace(run=lambda app, host, port: served.update(app=app, host=host, port=port)))
    parts = main_module.Components("veh", "spot", None, "reader", "images", threading.Lock())
    monkeypatch.setattr(main_module, "build_components", lambda settings: parts)
    import app.api.server as server
    monkeypatch.setattr(main_module, "build_face_scan", lambda settings: "faces")
    monkeypatch.setattr(main_module, "build_registration_reader", lambda settings: "registrations")
    monkeypatch.setattr(server, "create_app",
                        lambda recognizer, settings, analyzer, faces, registrations:
                        ("app", recognizer, analyzer, faces, registrations))
    monkeypatch.setenv("VISION_PORT", "5099")
    main_module.main()
    assert served["port"] == 5099 and served["app"][0] == "app" and served["app"][3] == "faces"
    assert served["app"][4] == "registrations"


def test_build_registration_reader_picks_the_engine(tmp_path, monkeypatch):
    import app.infrastructure.ocr.document_easyocr as easy
    import app.infrastructure.ocr.document_rapidocr as rapid
    monkeypatch.setattr(rapid, "RapidOcrDocumentReader", lambda: "rapid")
    monkeypatch.setattr(easy, "EasyOcrDocumentReader", lambda path, use_gpu: ("easy", path))
    model_dir = tmp_path / "easyocr"

    assert main_module.build_registration_reader(settings_in(tmp_path, doc_ocr_engine="none")) is None
    assert main_module.build_registration_reader(settings_in(tmp_path, doc_ocr_engine="paddle")) is None
    # auto → RapidOCR khi đã cài (model nằm trong gói)
    assert main_module.build_registration_reader(settings_in(tmp_path, doc_ocr_engine="auto"))._reader == "rapid"
    # easyocr → cần file model trong thư mục, không tự tải
    easy_settings = settings_in(tmp_path, doc_ocr_engine="easyocr", doc_ocr_model_dir=model_dir)
    assert main_module.build_registration_reader(easy_settings) is None
    model_dir.mkdir()
    for name in ("craft_mdl.pth", "english_g2.pth"):
        (model_dir / name).write_bytes(b"x")
    assert main_module.build_registration_reader(easy_settings)._reader == ("easy", model_dir)


def test_build_face_scan_is_optional(tmp_path, monkeypatch):
    s = settings_in(tmp_path, face_detector_model=tmp_path / "yunet.onnx",
                    face_recognizer_model=tmp_path / "sface.onnx")
    assert main_module.build_face_scan(s) is None            # thiếu file model → không mở API /faces
    (tmp_path / "yunet.onnx").write_bytes(b"x")
    assert main_module.build_face_scan(s) is None            # vẫn thiếu model so khớp
    (tmp_path / "sface.onnx").write_bytes(b"x")
    import app.infrastructure.face.opencv_face as face_adapters
    monkeypatch.setattr(face_adapters, "YuNetFaceDetector", lambda path: ("detector", path))
    monkeypatch.setattr(face_adapters, "SFaceEmbedder", lambda path: ("embedder", path))
    faces = main_module.build_face_scan(s)
    assert faces.enroll._detector == ("detector", str(tmp_path / "yunet.onnx"))
    assert faces.verify._embedder == ("embedder", str(tmp_path / "sface.onnx"))
    assert faces.enroll._min_yaw_spread == s.face_min_yaw_spread
    assert faces.enroll._lock is faces.verify._lock         # hai use case dùng chung model → chung khoá


# ───────────────────────── YOLO (Ultralytics) ─────────────────────────

def test_yolo_vehicle_detector_keeps_only_vehicle_classes(fake_ultralytics):
    detector = fake_ultralytics.YoloVehicleDetector("yolov8n.pt", "cpu", imgsz=1280, conf=0.1)
    found = detector.detect(np.zeros((10, 10, 3), np.uint8))
    assert [d.vehicle_type for d in found] == [VehicleType.CAR, VehicleType.MOTORBIKE]
    assert found[0].box == (10, 20, 110, 220) and found[0].score == pytest.approx(0.9)
    assert detector._model.calls[0] == {"imgsz": 1280, "conf": 0.1, "verbose": False}
    shared = fake_ultralytics.YoloVehicleDetector("ignored.pt", "cpu", shared=detector)
    assert shared._model is detector._model and len(FakeYolo.created) == 1


def test_yolo_plate_detector_returns_every_box(fake_ultralytics):
    detector = fake_ultralytics.YoloPlateDetector("plate.pt", "cuda")
    found = detector.detect(np.zeros((10, 10, 3), np.uint8))
    assert len(found) == 3 and FakeYolo.created[0].device == "cuda"


# ───────────────────────── EasyOCR ─────────────────────────

def test_easyocr_variants_upscale_small_plates(fake_easyocr):
    small = np.full((20, 80, 3), 200, np.uint8)
    variants = fake_easyocr.ocr_variants(small)
    assert len(variants) == 5 and all(v.shape[0] == fake_easyocr.MIN_HEIGHT_PX for v in variants)
    gray = np.full((100, 300), 120, np.uint8)               # ảnh xám, đủ cao → giữ nguyên kích thước
    assert fake_easyocr.ocr_variants(gray)[0].shape == (100, 300)


def test_easyocr_reader_keeps_the_most_confident_variant(fake_easyocr):
    reader = fake_easyocr.EasyOcrReader(use_gpu=False)
    segments = reader.read(np.full((80, 240, 3), 180, np.uint8))
    assert [s.text for s in segments] == ["51F", "888.38"]
    assert segments[0].box == (0.0, 0.0, 40.0, 12.0)
    assert reader._reader.langs == ["en"] and reader._reader.gpu is False
