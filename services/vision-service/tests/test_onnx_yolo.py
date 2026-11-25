"""Tiền / hậu xử lý YOLO chạy bằng ONNX Runtime – phiên ONNX thay bằng bản giả, không cần file model."""
import numpy as np

from app.domain.vehicle import VehicleType
from app.infrastructure.detection.onnx_yolo import OnnxVehicleDetector, OnnxYolo, letterbox


def test_letterbox_keeps_aspect_and_pads_like_ultralytics():
    image = np.zeros((360, 640, 3), np.uint8)
    blob, scale, left, top = letterbox(image, 640)
    assert blob.shape == (1, 3, 640, 640) and scale == 1.0 and (left, top) == (0, 140)
    blob, _, _, top = letterbox(image, 640, rect=True)      # model "dynamic": chỉ đệm tới bội số 32
    assert blob.shape == (1, 3, 384, 640) and top == 12


class FakeSession:
    """Trả 3 khung theo toạ độ ảnh vào 640x640: 2 ô tô trùng nhau (NMS bỏ 1) + 1 người (không phải xe)."""

    def run(self, _, feeds):
        out = np.zeros((1, 84, 3), np.float32)
        out[0, :4, 0], out[0, 4 + 2, 0] = [320, 320, 100, 50], 0.9        # car
        out[0, :4, 1], out[0, 4 + 2, 1] = [322, 321, 100, 50], 0.6        # car trùng
        out[0, :4, 2], out[0, 4 + 0, 2] = [100, 100, 20, 40], 0.95        # person
        return [out]


def detector() -> OnnxVehicleDetector:
    model = OnnxYolo.__new__(OnnxYolo)
    model._session, model._input, model.imgsz, model.rect = FakeSession(), "images", 640, False
    d = OnnxVehicleDetector.__new__(OnnxVehicleDetector)
    d._model, d._imgsz, d._conf = model, 640, 0.25
    return d


def test_vehicle_boxes_are_filtered_deduplicated_and_mapped_back_to_the_image():
    found = detector().detect(np.zeros((640, 1280, 3), np.uint8))    # ảnh gấp đôi → toạ độ x2, đệm trên 160
    assert len(found) == 1 and found[0].vehicle_type is VehicleType.CAR
    x1, y1, x2, y2 = found[0].box
    assert (round(x1), round(x2)) == (540, 740) and (round(y1), round(y2)) == (270, 370)
