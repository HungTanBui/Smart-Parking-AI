using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Domain.ValueObjects;

namespace SmartParking.Assistant.UnitTests;

public class ValueObjectTests
{
    [Theory]
    [InlineData("51K-123.45", "51k 12345")]
    [InlineData("51K12345", "51K-123.45")]
    [InlineData(" 30a-678.90 ", "30A67890")]
    public void Plate_numbers_match_regardless_of_formatting(string a, string b) =>
        Assert.True(PlateNumber.AreEqual(a, b));

    [Fact]
    public void Different_plates_do_not_match() =>
        Assert.False(PlateNumber.AreEqual("51K-123.45", "51K-123.46"));

    [Fact]
    public void Money_uses_vietnamese_format() =>
        Assert.Equal("20.000đ", Money.Format(20000m));

    [Fact]
    public void Time_without_offset_is_vietnam_time()
    {
        Assert.True(VietnamTime.TryParse("2026-10-03T08:00", out var value));
        Assert.Equal(TimeSpan.FromHours(7), value.Offset);
        Assert.Equal(new DateTime(2026, 10, 3, 1, 0, 0), value.UtcDateTime);
    }

    [Fact]
    public void Travel_to_changes_now_only_inside_scope()
    {
        var target = new DateTimeOffset(2030, 1, 2, 9, 30, 0, TimeSpan.FromHours(7));
        using (VietnamTime.TravelTo(target))
            Assert.InRange((VietnamTime.Now - target).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.Zero, VietnamTime.Skew);
    }

    [Theory]
    [InlineData(45, "45 giây")]
    [InlineData(600, "10 phút")]
    [InlineData(3900, "1 giờ 5 phút")]
    public void Durations_are_spoken_in_vietnamese(int seconds, string expected) =>
        Assert.Equal(expected, TravelFormat.Duration(seconds));

    [Theory]
    [InlineData("Motorbike", "motorbike", "xe máy")]
    [InlineData("SUV", "car", "ô tô 4–7 chỗ")]
    [InlineData("Van", "van", "xe 9–16 chỗ")]
    [InlineData("TRUCK", "truck", "xe tải nhỏ")]
    public void Vehicle_types_map_to_the_lot_group_and_its_label(string vehicleType, string category, string label)
    {
        Assert.Equal(category, SmartParking.Assistant.Domain.Enums.VehicleCategories.FromVehicleType(vehicleType));
        Assert.Equal(label, SmartParking.Assistant.Domain.Enums.VehicleCategories.Label(category));
        Assert.Equal("bus", SmartParking.Assistant.Domain.Enums.VehicleCategories.Label("bus"));
    }
}
