"""Phát hiện xe và vùng biển số bằng YOLOv8 (Ultralytics)."""
from __future__ import annotations

from ultralytics import YOLO

from app.application.ports import Detection
from app.domain.vehicle import VehicleType

# Lớp COCO của yolov8n: 2 = car, 3 = motorcycle, 5 = bus, 7 = truck.
COCO_VEHICLES = {2: VehicleType.CAR, 3: VehicleType.MOTORBIKE, 5: VehicleType.BUS, 7: VehicleType.TRUCK}


def _load(weights: str, device: str) -> YOLO:
    model = YOLO(weights)
    model.to(device)
    return model


def _rows(result) -> list[list[float]]:
    boxes = getattr(result, "boxes", None)
    data = getattr(boxes, "data", None)
    return data.tolist() if data is not None else []


class YoloVehicleDetector:
    """imgsz / conf: camera cổng (xe to, gần) dùng mặc định 640 / 0.25; camera khu đỗ nhìn từ trên cao, xe nhỏ → cần
    ảnh vào lớn hơn và ngưỡng thấp hơn (chỉnh trên PKLot – eval/spots_pklot.py). `shared` dùng lại model đã nạp."""

    def __init__(self, weights: str, device: str, imgsz: int = 640, conf: float = 0.25,
                 shared: "YoloVehicleDetector | None" = None):
        self._model = shared._model if shared else _load(weights, device)
        self._imgsz, self._conf = imgsz, conf

    def detect(self, image) -> list[Detection]:
        found = []
        for result in self._model(image, imgsz=self._imgsz, conf=self._conf, verbose=False):
            for x1, y1, x2, y2, score, cls in _rows(result):
                if int(cls) in COCO_VEHICLES:
                    found.append(Detection((x1, y1, x2, y2), float(score), COCO_VEHICLES[int(cls)]))
        return found


class YoloPlateDetector:
    def __init__(self, weights: str, device: str):
        self._model = _load(weights, device)

    def detect(self, image) -> list[Detection]:
        return [Detection((x1, y1, x2, y2), float(score))
                for result in self._model(image, verbose=False)
                for x1, y1, x2, y2, score, _ in _rows(result)]
