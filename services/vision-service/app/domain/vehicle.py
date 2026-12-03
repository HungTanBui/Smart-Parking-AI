from enum import Enum


class VehicleType(str, Enum):
    CAR = "Car"
    MOTORBIKE = "Motorbike"
    TRUCK = "Truck"          # xe tải / bán tải lớn – thường không được đỗ ô ô tô con
    BUS = "Bus"
    UNKNOWN = "Unknown"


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
