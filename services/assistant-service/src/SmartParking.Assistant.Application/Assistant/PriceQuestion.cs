using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Price questions answered from the lots' Backend tariffs (Duy's pricing API) without the model: the tariff of a lot,
/// the fee for a stated duration, and a comparison between lots. Same numbers as the fee tool, without a model round
/// that can drop or reword them.
/// </summary>
public static partial class PriceQuestion
{
    private const int CompareMinutes = 120;   // a comparison without a stated duration: a typical 2-hour stay
    private const int MaxComparedLots = 5;    // more lots (Mock mode: hundreds) → the model and its search tools

    // On folded text: "bang gia", "gia gui xe", "gia bao nhieu", "bao nhieu tien", "phi gui", "tinh phi", "het bao nhieu"
    [GeneratedRegex(@"\b(?:bang gia|gia (?:gui|do|ve|ca)|gia (?:o day )?(?:bao nhieu|the nao|sao)|bao nhieu tien|phi (?:gui|do)|tinh phi|het bao nhieu|mat bao nhieu tien)\b")]
    private static partial Regex AskedPrice();

    [GeneratedRegex(@"\b(?:so sanh gia|re hon|re nhat|dat hon|dat nhat|bai nao re)\b")]
    private static partial Regex AskedComparison();

    // The user's own account or a stay already under way – not a tariff question
    [GeneratedRegex(@"\b(?:cua (?:toi|minh|tui)|so du|tai khoan|da gui|dang gui|hoa don)\b")]
    private static partial Regex AboutOwnStay();

    public static async Task<ServerAnswer?> AnswerAsync(string message, string? previousReply, IParkingBackendClient backend,
        DateTimeOffset now, CancellationToken ct)
    {
        var folded = TextSearch.Fold(message);
        var comparison = AskedComparison().IsMatch(folded);
        if (!(comparison || AskedPrice().IsMatch(folded)) || AboutOwnStay().IsMatch(folded)) return null;

        var lots = await backend.GetParkingLotsAsync(ct);
        if (lots.Count is 0 or > MaxComparedLots) return null;
        var minutes = DurationMention.Find(message);

        if (comparison) return new ServerAnswer(await CompareAsync(lots, minutes ?? CompareMinutes, now, backend, ct));

        var named = LotNameMatcher.FindMentioned(message, lots);
        if ((named.Count == 0 ? LotNameMatcher.FindMentioned(previousReply, lots) : named) is not [var lot]) return null;
        if (lot.PriceNote is null or "chưa có bảng giá")
            return new ServerAnswer($"{lot.Name} chưa có bảng giá trên hệ thống nên mình chưa báo giá được. Bạn hỏi giúp mình bãi khác nhé.");

        if (minutes is not { } stay)
            return new ServerAnswer($"Bảng giá {lot.Name}: {lot.PriceNote}." + (lot.OvernightNote is { } night ? $" Ngoài ra, {night}." : "") +
                                    " Bạn cho mình biết định gửi bao lâu, mình tính luôn số tiền cụ thể nhé!");

        var quote = await backend.EstimateFeeAsync(lot.Id, now, stay, isGuest: false, ct);
        return new ServerAnswer(quote.Success
            ? $"Gửi xe {Stay(stay)} ở {lot.Name} khoảng **{Money.Format(quote.Value!.Amount)}**: " +
              string.Join(". ", quote.Value.Breakdown).TrimEnd('.') + "."
            : quote.ErrorMessage ?? "Mình chưa tính được phí lúc này, bạn thử lại sau ít phút nhé.");
    }

    /// <summary>"3 tiếng", "1 tiếng 30 phút", "45 phút".</summary>
    internal static string Stay(int minutes) =>
        minutes < 60 ? $"{minutes} phút" : $"{minutes / 60} tiếng" + (minutes % 60 > 0 ? $" {minutes % 60} phút" : "");

    private static async Task<string> CompareAsync(IReadOnlyList<ParkingLotInfo> lots, int minutes, DateTimeOffset now,
        IParkingBackendClient backend, CancellationToken ct)
    {
        var priced = new List<(ParkingLotInfo Lot, decimal Amount)>();
        var unpriced = new List<string>();
        foreach (var lot in lots)
        {
            var quote = await backend.EstimateFeeAsync(lot.Id, now, minutes, isGuest: false, ct);
            if (quote.Success) priced.Add((lot, quote.Value!.Amount));
            else unpriced.Add(lot.Name);
        }

        if (priced.Count == 0) return "Các bãi trên hệ thống chưa có bảng giá nên mình chưa so sánh được.";
        var lines = priced.OrderBy(p => p.Amount).Select(p => $"- **{p.Lot.Name}**: {Money.Format(p.Amount)}");
        var cheapest = priced.MinBy(p => p.Amount);
        var allSame = priced.All(p => p.Amount == cheapest.Amount);
        return $"Gửi {Stay(minutes)} ở các bãi:\n{string.Join("\n", lines)}\n" +
               (priced.Count > 1
                   ? allSame ? "Các bãi đang cùng mức giá, bạn chọn bãi tiện đường nhất là được nhé!" : $"Rẻ nhất là **{cheapest.Lot.Name}**."
                   : "") +
               (unpriced.Count > 0 ? $" {string.Join(", ", unpriced)} chưa có bảng giá." : "");
    }
}
