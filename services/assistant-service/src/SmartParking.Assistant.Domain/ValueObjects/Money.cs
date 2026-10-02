using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Domain.ValueObjects;

public static class Money
{
    /// <summary>20000 → "20.000đ" (không phụ thuộc ICU/culture của container).</summary>
    public static string Format(decimal amount) =>
        amount.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', '.') + "đ";
}
