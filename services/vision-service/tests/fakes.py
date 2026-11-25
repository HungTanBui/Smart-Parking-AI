"""Bản giả của các cổng – test use case và API không cần nạp YOLO/EasyOCR."""
from dataclasses import dataclass

from app.application.ports import Detection
from app.application.recognize_plate import RecognizePlate
from app.domain.plate import TextSegment
from app.domain.vehicle import BodyType, VehicleType


@dataclass
class FakeImage:
    width: int
    height: int


class FakeImages:
    def decode(self, data):
        return None if data == b"not-an-image" else FakeImage(1000, 600)

    def size(self, image):
        return image.width, image.height

    def crop(self, image, box):
        w, h = int(box[2] - box[0]), int(box[3] - box[1])
        return FakeImage(w, h) if w > 0 and h > 0 else None

    def enhance_for_ocr(self, plate_image):
        return plate_image

    def encode_jpeg(self, image):
        return b"jpeg"

    def sharpness(self, image):
        return 100.0

    def brightness(self, image):
        return 120.0


class FakeDetector:
    def __init__(self, detections):
        self.detections = detections

    def detect(self, image):
        return list(self.detections)


class FakeReader:
    def __init__(self, segments):
        self.segments = segments
        self.last_image = None

    def read(self, plate_image):
        self.last_image = plate_image
        return list(self.segments)


class FakeBodyTypes:
    def __init__(self, kind=BodyType.SUV, confidence=0.9):
        self.kind, self.confidence, self.seen = kind, confidence, []

    def classify(self, vehicle_image):
        self.seen.append(vehicle_image)
        return self.kind, self.confidence


CAR = Detection((100, 100, 900, 550), 0.9, VehicleType.CAR)
PLATE_ON_CAR = Detection((400, 450, 600, 500), 0.8)


def recognizer(segments, vehicles=(CAR,), plates=(PLATE_ON_CAR,), plate_detector=True, body_types=None):
    return RecognizePlate(FakeDetector(vehicles), FakeDetector(plates) if plate_detector else None,
                          FakeReader([TextSegment(*s) if isinstance(s, tuple) else s for s in segments]), FakeImages(),
                          body_types=body_types)
