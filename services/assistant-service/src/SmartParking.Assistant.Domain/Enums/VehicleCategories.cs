namespace SmartParking.Assistant.Domain.Enums;

/// <summary>Nhóm loại xe dùng để khớp xe của người dùng với loại xe bãi nhận.</summary>
public static class VehicleCategories
{
    public const string Motorbike = "motorbike";
    public const string Car = "car";        // ô tô 4–7 chỗ (gồm SUV)
    public const string Van = "van";        // xe 9–16 chỗ
    public const string Truck = "truck";    // xe tải nhỏ

    public static string Label(string category) => category switch
    {
        Motorbike => "xe máy",
        Car => "ô tô 4–7 chỗ",
        Van => "xe 9–16 chỗ",
        Truck => "xe tải nhỏ",
        _ => category
    };

    /// <summary>Loại xe đăng ký của người dùng (Car/SUV/Van/Truck/Motorbike) → nhóm bãi cần nhận.</summary>
    public static string FromVehicleType(string vehicleType) => vehicleType.ToLowerInvariant() switch
    {
        "motorbike" => Motorbike,
        "van" => Van,
        "truck" => Truck,
        _ => Car
    };
}
