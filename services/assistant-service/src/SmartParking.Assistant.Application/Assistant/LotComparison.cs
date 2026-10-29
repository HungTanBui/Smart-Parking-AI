using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// "So sánh hai bãi, nên chọn bãi nào cho xe 7 chỗ?" answered from the lots' Backend data without the model.
/// Team audit 29/10/2026: the model searched for made-up places ("Bãi đỗ xe 30-4") and answered with lots that do not exist.
/// </summary>
public static partial class LotComparison
{
    private const int MaxComparedLots = 5;   // more lots (Mock mode) → the model and its search tools

    // On folded text: "so sanh (hai|cac) bai", "uu nhuoc diem", "nen chon bai nao", "bai nao tot hon"; price comparisons go to PriceQuestion
    [GeneratedRegex(@"\b(?:so sanh (?:hai |2 |cac )?bai|uu nhuoc diem|nen (?:chon|gui|do) (?:o )?bai nao|bai nao tot hon)\b")]
    private static partial Regex Asked();

    [GeneratedRegex(@"\b(?:o ?to|xe hoi|\d\s*cho|ban tai)\b")]
    private static partial Regex MentionsCar();

    /// <summary>The reply, or null when the message is not a lot comparison or there are too many lots to list.</summary>
    public static string? Answer(string message, IReadOnlyList<ParkingLotInfo> lots)
    {
        var folded = TextSearch.Fold(message);
        if (!Asked().IsMatch(folded) || lots.Count is < 2 or > MaxComparedLots) return null;

        var lines = new List<string> { "So sánh các bãi trên hệ thống:" };
        foreach (var lot in lots)
        {
            var facts = new List<string>
            {
                lot.SpotsUnknown ? "chưa rõ số chỗ trống" : $"còn {lot.AvailableSpots}/{lot.TotalCapacity} chỗ",
                lot.HasCoveredRoof ? "có mái che" : "ngoài trời",
                lot.HasEvCharging ? "có ô sạc xe điện" : "không có ô sạc",
                $"nhận {string.Join(", ", lot.VehicleTypes.Select(VehicleCategories.Label))}",
            };
            if (lot.HasElevator) facts.Add("có thang máy");
            if (lot.PriceNote is { } price and not "chưa có bảng giá") facts.Add(price.Split("; ").FirstOrDefault(p => p.Contains('đ')) ?? price);
            lines.Add($"- **{lot.Name}**: {string.Join(", ", facts)}");
        }

        if (MentionsCar().IsMatch(folded))
        {
            var forCars = lots.Where(l => l.AcceptsCars && !l.IsFull).ToList();
            lines.Add(forCars switch
            {
                [] => "Hiện chưa bãi nào còn chỗ cho ô tô.",
                [var only] => $"Với ô tô, bạn chọn **{only.Name}** nhé.",
                _ => $"Bãi nào cũng nhận ô tô; cần mái che hoặc sạc điện thì xem dòng tương ứng ở trên, còn lại chọn bãi tiện đường nhất nhé.",
            });
        }
        else lines.Add("Bạn cho mình biết loại xe và thời gian gửi, mình gợi ý bãi hợp nhất nhé.");
        return string.Join("\n", lines);
    }
}
