namespace SmartParking.Assistant.Domain.Enums;

/// <summary>Vehicle type groups used to match the user's vehicle with the types a lot accepts.</summary>
public static class VehicleCategories
{
    public const string Motorbike = "motorbike";
    public const string Car = "car";        // 4–7 seat car (incl. SUV)
    public const string Van = "van";        // 9–16 seat vehicle
    public const string Truck = "truck";    // small truck

    public static string Label(string category) => category switch
    {
        Motorbike => "xe máy",
        Car => "ô tô 4–7 chỗ",
        Van => "xe 9–16 chỗ",
        Truck => "xe tải nhỏ",
        _ => category
    };

    /// <summary>The user's registered vehicle type (Car/SUV/Van/Truck/Motorbike) → the lot group that must accept it.</summary>
    public static string FromVehicleType(string vehicleType) => vehicleType.ToLowerInvariant() switch
    {
        "motorbike" => Motorbike,
        "van" => Van,
        "truck" => Truck,
        _ => Car
    };
}
