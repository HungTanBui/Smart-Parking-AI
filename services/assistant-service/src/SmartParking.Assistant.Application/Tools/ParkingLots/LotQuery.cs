using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Shared filter + sort for the two lot-search tools (US-3.1, US-3.2). The server filters/sorts the WHOLE result before cutting
/// – the model used to compare "cheapest" within the first 10 lots and got it wrong in areas with more lots.
/// </summary>
internal static class LotQuery
{
    public static readonly string[] SortOptions = ["distance", "price", "rating", "available_spots"];

    /// <summary>
    /// Parameters are declared only when <c>Assistant:ExtendedTools</c> is on (model v6+ learned them). Off keeps the schema exactly as
    /// v3 was trained on – adding words to the prompt changes the input the model is used to.
    /// </summary>
    public static SchemaProperty[] ExtendedSchema(bool enabled) => !enabled ? [] :
    [
        Optional("open_now", Bool("true nếu chỉ lấy bãi đang mở cửa lúc này.")),
        Optional("sort_by", Text("Sắp xếp: distance (gần nhất, cần GPS), price (rẻ nhất), rating (đánh giá cao), " +
                                 "available_spots (nhiều chỗ trống nhất). Dùng khi người dùng hỏi 'rẻ nhất', 'tốt nhất', 'nhiều chỗ nhất'.",
            SortOptions))
    ];

    public static IEnumerable<T> Filter<T>(IEnumerable<T> items, Func<T, ParkingLotInfo> lot, ToolArguments args)
    {
        var onlyAvailable = args.GetBool("only_available") == true;
        var openNow = args.GetBool("open_now") == true;
        var needEv = args.GetBool("require_ev_charging") == true;
        var needCovered = args.GetBool("require_covered") == true;
        var minSpots = args.GetInt("min_available_spots");
        var maxRate = args.GetDouble("max_hourly_rate");

        return items.Where(item => lot(item) is var l
                                   && (!onlyAvailable || l.IsBookableForCars)
                                   && (!openNow || l.IsOpenNow)
                                   && (!needEv || l.HasEvCharging)
                                   && (!needCovered || l.HasCoveredRoof)
                                   && (minSpots is null || l.AvailableSpots >= minSpots)
                                   && (maxRate is null || l.HourlyRate <= (decimal)maxRate.Value));
    }

    /// <returns>null without a valid sort_by – the caller keeps its own default order.</returns>
    public static IOrderedEnumerable<T>? Sort<T>(IEnumerable<T> items, Func<T, ParkingLotInfo> lot, Func<T, double?> distance, ToolArguments args) =>
        args.GetString("sort_by") switch
        {
            // Lots that can't take a car right now go last – "cheapest" but full is useless.
            "price" => items.OrderByDescending(i => lot(i).IsBookableForCars).ThenBy(i => lot(i).HourlyRate),
            "rating" => items.OrderByDescending(i => lot(i).IsBookableForCars).ThenByDescending(i => lot(i).Rating ?? 0),
            "available_spots" => items.OrderByDescending(i => lot(i).AvailableSpots),
            "distance" => items.OrderBy(i => distance(i) ?? double.MaxValue),
            _ => null
        };
}
