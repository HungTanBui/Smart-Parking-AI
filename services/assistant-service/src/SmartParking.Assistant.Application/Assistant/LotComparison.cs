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

    // On folded text: address lookup for a named lot ("địa chỉ bãi C", "bãi C ở đâu", "vị trí bãi C")
    [GeneratedRegex(@"\b(?:dia chi|o dau|vi tri)\b")]
    private static partial Regex AskedAddress();

    // Excludes finding the user's car, slot locations, directions, charging, booking, price, or sign-in
    [GeneratedRegex(@"\b(?:bai nao|tim xe|xe (?:cua )?(?:toi|minh|tui|em)|dang (?:do|gui|dau)|vi tri (?:xe|o|cho)|sac|duong di|chi duong|dan duong|bao xa|bao lau|dat (?:cho|truoc|bai|luon|di|giup|ho|dum|gium|ve|lich|ngay|lai|slot|vi tri|xe)|giu (?:cho|giup|ho|dum|gium|bai|slot|luon)|book|huy|gia|phi|bao nhieu tien|dang nhap|login)\b")]
    private static partial Regex NotAddressQuestion();

    // On folded text: whole-system ranking by free spots ("bãi nào đang còn nhiều chỗ nhất")
    [GeneratedRegex(@"\bbai nao (?:dang )?(?:con )?nhieu cho(?: trong)? nhat\b")]
    private static partial Regex AskedMostFreeSpots();

    // Location, amenity, vehicle, or price filters must use the search tools instead of ranking all lots
    [GeneratedRegex(@"\b(?:gan|quan|phuong|duong|khu vuc|o (?!hien tai|luc nay|bay gio|he thong)|tai|sac|mai che|co mai|re|gia|xe may)\b")]
    private static partial Regex HasFilter();

    /// <summary>The reply, or null when the message is not a lot comparison or there are too many lots to list.</summary>
    public static string? Answer(string message, IReadOnlyList<ParkingLotInfo> lots)
    {
        var folded = TextSearch.Fold(message);
        if (AskedAddress().IsMatch(folded) && !NotAddressQuestion().IsMatch(folded))
        {
            if (LotNameMatcher.FindMentioned(message, lots) is not [var lot] || string.IsNullOrWhiteSpace(lot.Address))
                return null;
            var area = !string.IsNullOrWhiteSpace(lot.Area) && !lot.Address.Contains(lot.Area, StringComparison.OrdinalIgnoreCase)
                ? $" ({lot.Area})"
                : "";
            return $"Địa chỉ **{lot.Name}**: {lot.Address}{area}.";
        }

        if (AskedMostFreeSpots().IsMatch(folded) && !HasFilter().IsMatch(folded))
        {
            var known = lots.Where(l => !l.SpotsUnknown).OrderByDescending(l => l.AvailableSpots).ToList();
            if (known.Count == 0) return null;
            var best = known[0];
            if (best.AvailableSpots <= 0)
                return "Hiện tất cả các bãi trên hệ thống đều đã hết chỗ trống.";
            var top = known.Where(l => l.AvailableSpots == best.AvailableSpots).ToList();
            var header = top.Count == 1
                ? $"Bãi đang còn nhiều chỗ trống nhất là **{best.Name}** (còn {best.AvailableSpots}/{best.TotalCapacity} chỗ):"
                : $"Các bãi đang còn nhiều chỗ trống nhất (cùng còn {best.AvailableSpots} chỗ) là {string.Join(", ", top.Select(l => $"**{l.Name}**"))}:";
            var ranked = known.Take(MaxComparedLots)
                .Select(l => $"- **{l.Name}**: còn {l.AvailableSpots}/{l.TotalCapacity} chỗ");
            return header + "\n" + string.Join("\n", ranked);
        }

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
