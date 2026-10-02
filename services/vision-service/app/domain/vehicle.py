from enum import Enum


class VehicleType(str, Enum):
    CAR = "Car"
    MOTORBIKE = "Motorbike"
    UNKNOWN = "Unknown"

    @property
    def legacy_id(self) -> int:
        """Mã frontend cũ đang dùng: 2 = ô tô, 1 = xe máy (ảnh cận cảnh không thấy xe cũng trả 1 như bản cũ)."""
        return 2 if self is VehicleType.CAR else 1
