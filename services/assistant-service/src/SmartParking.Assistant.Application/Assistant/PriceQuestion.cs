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

    // On folded text: "bang gia", "gia gui xe", "gia bai B", "gia bao nhieu", "bao nhieu tien", "phi gui", "tinh phi", "het bao nhieu"
    [GeneratedRegex(@"\b(?:bang gia|gia (?:gui|do|ve|ca|bai)|gia (?:o day )?(?:bao nhieu|the nao|sao)|bao nhieu tien|phi (?:gui|do)|tinh phi|het bao nhieu|mat bao nhieu tien)\b")]
    private static partial Regex AskedPrice();

    [GeneratedRegex(@"\b(?:so sanh gia|re hon|re nhat|dat hon|dat nhat|bai nao re)\b")]
    private static partial Regex AskedComparison();

    // The user's own account or a stay already under way – not a tariff question
    [GeneratedRegex(@"\b(?:cua (?:toi|minh|tui)|so du|tai khoan|da gui|dang gui|hoa don|vi (?:dien tu )?(?:cua )?(?:toi|minh|tui|em) (?:con|co))\b")]
    private static partial Regex AboutOwnStay();

    // Ignore "do" right after "bai" because folded "bãi đó" ("that lot") is not the verb "đỗ"
    // "gui 13 tieng o bai B" – a stay without any price word; a booking ("dat cho 2 tieng") stays with the booking flow
    [GeneratedRegex(@"\b(?:gui|(?<!\bbai\s+)do)\b")]
    private static partial Regex StatesStay();

    // folded "đặt" is also "đắt", so only booking phrases count
    [GeneratedRegex(@"\b(?:dat (?:cho|truoc|bai|luon|di|giup|ho|dum|gium|ve|lich|ngay|lai|slot|vi tri|xe|(?:o|tai) bai|(?:tu )?\d{1,2}\s*(?:h|g|gio))|giu (?:cho|giup|ho|dum|gium|bai|slot|luon)|book|huy|xac nhan)\b")]
    private static partial Regex AboutBooking();

    // Follow-up naming another lot after a price reply keeps the price topic instead of falling through
    [GeneratedRegex(@"^(?:(?:the |vay )?con\s+.+|.+\s+(?:thi )?sao)$")]
    private static partial Regex PriceFollowUp();

    // Other topics in a follow-up must not be answered with a price
    [GeneratedRegex(@"\b(?:dia chi|o dau|nam o dau|vi tri|bao xa|bao lau|duong|cao|met|chieu cao|cho trong|bao nhieu cho|may cho|con cho|tang nao|tang may|sac|mo cua|may gio|dien thoai|sdt|hotline|quy dinh|ve thang)\b")]
    private static partial Regex OtherTopic();

    private static bool IsPriceReply(string? previousReply) =>
        previousReply is not null && (
            previousReply.StartsWith("Bảng giá ", StringComparison.Ordinal) ||
            previousReply.StartsWith("Gửi xe ", StringComparison.Ordinal) ||
            previousReply.Contains("đang cùng bảng giá", StringComparison.Ordinal) ||
            previousReply.Contains("chưa có bảng giá", StringComparison.Ordinal) ||
            previousReply.Contains("ước tính theo bảng giá", StringComparison.Ordinal));

    /// <summary>Answers tariff, stay cost, and price comparison questions using backend prices.</summary>
    /// <param name="message">The current user message.</param>
    /// <param name="previousReply">The previous reply, used to resolve a lot in a follow-up question.</param>
    /// <param name="backend">The source of parking lots and fee estimates.</param>
    /// <param name="now">The current time used to resolve dates and label future stays.</param>
    /// <param name="ct">The token that cancels backend requests.</param>
    /// <returns>The price answer, or null when the question cannot be answered here.</returns>
    public static async Task<ServerAnswer?> AnswerAsync(string message, string? previousReply, IParkingBackendClient backend,
        DateTimeOffset now, CancellationToken ct, bool inBookingFlow = false)
    {
        var folded = TextSearch.Fold(message);
        if (AboutBooking().IsMatch(folded) || AboutOwnStay().IsMatch(folded)) return null;
        var comparison = AskedComparison().IsMatch(folded);
        // During an active reservation flow, bare time/duration replies ("từ bây giờ đến 6h sáng") fill the booking draft, not a fee quote.
        if (inBookingFlow && !comparison && !AskedPrice().IsMatch(folded)) return null;
        // "bây giờ đến 6h sáng mai" states both the start and the length (live test 02/12)
        var fromNow = DurationMention.FindFromNow(message, now);
        var minutes = fromNow?.Minutes ?? DurationMention.Find(message);
        var statedStay = minutes is not null && (fromNow is not null || StatesStay().IsMatch(folded));
        var trimmed = folded.Trim().TrimEnd('?', '.', '!', ',').Trim();
        var followUp = !comparison && !statedStay && !AskedPrice().IsMatch(folded)
            && IsPriceReply(previousReply) && PriceFollowUp().IsMatch(trimmed) && !OtherTopic().IsMatch(folded);
        // QA r3 B-FE-09: "vậy 1 tiếng thôi?" / "5 tiếng thì sao?" after a fee reply is the same fee question, not a booking:
        // only a new length (a start or clock range here is a booking step), same lot and start as that reply
        var lengthFollowUp = !comparison && !statedStay && minutes is not null && fromNow is null
            && previousReply?.StartsWith("Gửi xe ", StringComparison.Ordinal) == true
            && DurationMention.FindStart(message, now) is null && !OtherTopic().IsMatch(folded);
        followUp |= lengthFollowUp;
        if (!(comparison || statedStay || AskedPrice().IsMatch(folded) || followUp)) return null;

        var lots = await backend.GetParkingLotsAsync(ct);
        if (lots.Count == 0) return null;
        // The cap only limits listing every lot; a question naming one lot is answered whatever the number of lots
        // Too many lots to list: the open priced lots with the most free spots, never a hand-off to the model
        // (live test 02/12: the model read "Bảng giá các bãi" as an area named "Bảng giá")
        var tooManyToList = lots.Count > MaxComparedLots;
        var shown = tooManyToList
            ? lots.Where(l => l.IsOpenNow && l.PriceNote is not (null or "chưa có bảng giá")).OrderByDescending(l => l.AvailableSpots).Take(MaxComparedLots).ToList()
            : lots;
        var more = tooManyToList && shown.Count > 0 ? $"\nĐây là {shown.Count} bãi đang mở còn nhiều chỗ nhất; bạn nhắn tên bãi khác để xem giá bãi đó nhé." : "";
        var statedStart = fromNow?.Start ?? DurationMention.FindStart(message, now) ?? (followUp ? StartOf(previousReply!, now) : null);
        var start = statedStart ?? now;

        if (comparison)
            return shown.Count == 0 ? null : new ServerAnswer(await CompareAsync(shown, minutes ?? CompareMinutes, start, now, statedStart is not null, backend, ct) + more);

        var named = LotNameMatcher.FindMentioned(message, lots);
        if (followUp)
        {
            if (named.Count != 1 && !(lengthFollowUp && named.Count == 0)) return null;
            // Reuse the prior estimate's duration when the user asks "còn bãi X thì sao?" after a stay estimate
            if (minutes is null && previousReply!.StartsWith("Gửi xe ", StringComparison.Ordinal)
                && previousReply.IndexOf(" ở ", StringComparison.Ordinal) is var at and > 0)
                minutes = DurationMention.Find(previousReply[..at]);
        }
        var mentioned = named.Count == 0 ? LotNameMatcher.FindMentioned(previousReply, lots) : named;
        if (mentioned.Count == 0)   // "bảng giá" / "gửi 3 tiếng bao nhiêu tiền?" with no lot in sight: every lot, not the model
            return shown.Count == 0 ? null
                : new ServerAnswer((minutes is { } any ? await CompareAsync(shown, any, start, now, statedStart is not null, backend, ct) : AllTariffs(shown)) + more);
        if (mentioned is not [var lot]) return null;
        if (lot.PriceNote is null or "chưa có bảng giá")
            return new ServerAnswer($"{lot.Name} chưa có bảng giá trên hệ thống nên mình chưa báo giá được. Bạn hỏi giúp mình bãi khác nhé.");

        if (minutes is not { } stay)
            return new ServerAnswer($"Bảng giá {lot.Name}: {lot.PriceNote}." + (lot.OvernightNote is { } night ? $" Ngoài ra, {night}." : "") +
                                    " Bạn cho mình biết định gửi bao lâu, mình tính luôn số tiền cụ thể nhé!");

        var quote = await backend.EstimateFeeAsync(lot.Id, start, stay, isGuest: false, ct);
        return new ServerAnswer(quote.Success
            ? $"Gửi xe {Stay(stay)}{(statedStart is { } s ? $" từ {Clock(s, now)}" : "")} ở {lot.Name} khoảng **{Money.Format(quote.Value!.Amount)}**: " +
              string.Join(". ", quote.Value.Breakdown).TrimEnd('.') + "."
            : quote.ErrorMessage ?? "Mình chưa tính được phí lúc này, bạn thử lại sau ít phút nhé.");
    }

    private static string AllTariffs(IReadOnlyList<ParkingLotInfo> lots)
    {
        var priced = lots.Where(l => l.PriceNote is not (null or "chưa có bảng giá")).ToList();
        if (priced.Count == 0) return "Các bãi trên hệ thống chưa có bảng giá nên mình chưa báo giá được.";
        var unpriced = lots.Except(priced).Select(l => l.Name).ToList();
        var note = unpriced.Count > 0 ? $"{string.Join(", ", unpriced)} chưa có bảng giá. " : "";
        const string ask = "Bạn cho mình biết định gửi bao lâu, mình tính luôn số tiền cụ thể nhé!";
        var first = priced[0];
        if (priced.Count > 1 && priced.All(l => l.PriceNote == first.PriceNote && l.OvernightNote == first.OvernightNote))
            return $"{string.Join(" và ", priced.Select(l => l.Name))} đang cùng bảng giá: {first.PriceNote}." +
                   (first.OvernightNote is { } night ? $" Ngoài ra, {night}." : "") + $" {note}{ask}";
        return "Bảng giá các bãi:\n" +
               string.Join("\n", priced.Select(l => $"- **{l.Name}**: {l.PriceNote}" + (l.OvernightNote is { } n ? $"; {n}" : ""))) +
               $"\n{note}{ask}";
    }

    /// <summary>"3 tiếng", "1 tiếng 30 phút", "45 phút".</summary>
    internal static string Stay(int minutes) =>
        minutes < 60 ? $"{minutes} phút" : $"{minutes / 60} tiếng" + (minutes % 60 > 0 ? $" {minutes % 60} phút" : "");

    // Inverse of Clock inside a "Gửi xe … từ 21:00 05/12 ở …" reply
    [GeneratedRegex(@"^Gửi xe [^*]*? từ (?<h>\d\d):(?<m>\d\d)(?: (?<d>\d\d)/(?<mo>\d\d))? ở ")]
    private static partial Regex ReplyStart();

    /// <summary>The start a previous fee reply stated; null when it was priced from now.</summary>
    private static DateTimeOffset? StartOf(string previousReply, DateTimeOffset now)
    {
        if (ReplyStart().Match(previousReply) is not { Success: true } m) return null;
        var vn = now.ToVietnam();
        var date = m.Groups["d"].Success ? new DateTime(vn.Year, int.Parse(m.Groups["mo"].Value), int.Parse(m.Groups["d"].Value)) : vn.Date;
        if (date < vn.Date) date = date.AddYears(1);   // "02/01" said in late December
        return new DateTimeOffset(date.AddHours(int.Parse(m.Groups["h"].Value)).AddMinutes(int.Parse(m.Groups["m"].Value)), vn.Offset);
    }

    /// <summary>"21:00", with the date when the stay starts on another day than today.</summary>
    private static string Clock(DateTimeOffset start, DateTimeOffset now)
    {
        var vn = start.ToVietnam();
        return vn.Date == now.ToVietnam().Date ? $"{vn:HH:mm}" : $"{vn:HH:mm dd/MM}";
    }

    /// <summary>Compares estimated fees and describes the start time in Vietnam time.</summary>
    /// <param name="lots">The lots to compare.</param>
    /// <param name="minutes">The stay duration in minutes.</param>
    /// <param name="start">The start time used for every estimate.</param>
    /// <param name="now">The current time used to decide whether the start date must be shown.</param>
    /// <param name="startStated">Whether the user explicitly stated the start time.</param>
    /// <param name="backend">The source of fee estimates.</param>
    /// <param name="ct">The token that cancels backend requests.</param>
    /// <returns>The comparison reply, including any unavailable tariffs.</returns>
    private static async Task<string> CompareAsync(IReadOnlyList<ParkingLotInfo> lots, int minutes, DateTimeOffset start, DateTimeOffset now, bool startStated,
        IParkingBackendClient backend, CancellationToken ct)
    {
        var priced = new List<(ParkingLotInfo Lot, decimal Amount)>();
        var unpriced = new List<string>();
        foreach (var lot in lots)
        {
            var quote = await backend.EstimateFeeAsync(lot.Id, start, minutes, isGuest: false, ct);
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
               (unpriced.Count > 0 ? $" {string.Join(", ", unpriced)} chưa có bảng giá." : "") +
               // Bare totals read as final prices; the overnight fee makes them depend on when the stay starts
               $"\nĐây là ước tính theo bảng giá, tính từ {(startStated ? Clock(start, now) : $"bây giờ ({start.ToVietnam():HH:mm})")}" +
               ", đã gồm phí qua đêm nếu lượt gửi chạm khung đêm.";
    }
}
