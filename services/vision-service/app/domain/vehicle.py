from enum import Enum


class VehicleType(str, Enum):
    CAR = "Car"
    MOTORBIKE = "Motorbike"
    TRUCK = "Truck"          # xe tải / bán tải lớn – thường không được đỗ ô ô tô con
    BUS = "Bus"
    UNKNOWN = "Unknown"

    @property
    def legacy_id(self) -> int:
        """Mã frontend cũ đang dùng: 2 = ô tô, 1 = xe máy (ảnh cận cảnh không thấy xe cũng trả 1 như bản cũ)."""
        return 1 if self in (VehicleType.MOTORBIKE, VehicleType.UNKNOWN) else 2


class BodyType(str, Enum):
    """Kiểu thân xe ô tô con (chỉ phân loại khi YOLO thấy Car). Camera cổng chỉ thấy đầu / đuôi xe nên không tách
    coupe khỏi sedan, wagon khỏi hatchback."""
    SEDAN = "Sedan"          # gồm coupe / mui trần
    SUV = "SUV"
    HATCHBACK = "Hatchback"  # gồm wagon
    PICKUP = "Pickup"        # bán tải
    VAN = "Van"              # gồm MPV / minivan


# Dưới ngưỡng này trả "không rõ" thay vì đoán – kiểu thân xe chỉ để hiển thị / thống kê, không dùng để chặn xe.
BODY_TYPE_MIN_CONFIDENCE = 0.5
