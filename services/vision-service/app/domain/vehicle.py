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
