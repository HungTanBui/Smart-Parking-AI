using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools;

/// <summary>
/// Phrases of a booking conversation read on the folded user message, shared by <see cref="ToolCallRepair"/> (history repair) and
/// <see cref="Assistant.SlotUpdater"/> (session slots). Moved out of ToolCallRepair unchanged (slot design 03/12, step 1).
/// </summary>
internal static class BookingPhrases
{
    // "lùi 1 tiếng", "sớm hơn 1 tiếng", "thêm 1 tiếng": a shift or an extension, which "1 tiếng" alone would misread as the length.
    // Not "dời": it folds to "doi", as "đổi thành 9g" does. "thêm" only before a length: "thêm xe 51K-…" adds a car (N-14)
    internal static readonly Regex ShiftRegex = new(@"\b(?:(?:lui|dich|som hon|muon hon|tre hon|keo dai)\b(?=.*\d)|them\s+(?:\d+|mot|hai|ba|nua)\s*(?:tieng|gio|phut|h)\b)", RegexOptions.Compiled);

    // "tìm bãi", "xem bãi", "chỉ/dẫn đường", "thông tin bãi": a lookup the user asks for, not the lot answering a draft
    internal static readonly Regex BrowseRegex = new(@"\b(?:tim|xem|chi duong|dan duong|thong tin|danh sach|gan)\b", RegexOptions.Compiled);
    // Inside an active booking flow, "gần" ("bãi gần nhất", "bãi gần F-Town 1") selects a lot for the reservation rather than browsing
    internal static readonly Regex ExplicitBrowseRegex = new(@"\b(?:tim|xem|chi duong|dan duong|thong tin|danh sach)\b", RegexOptions.Compiled);

    // Only drop words, so "huỷ đặt chỗ ABC123" (cancel a real reservation) and "thôi đặt đi" (go ahead) are never a dropped draft
    internal static readonly Regex DropOnlyRegex = new(@"^(?:(?:thoi|khoi|huy|bo|qua|di|(?:khong|ko|k|hok|hong) (?:dat|can)|khong|ko|k|hok|nua|nhe|nha|a|ah|vay|the|thi|minh|em|toi|ok|oke)\s*)+$", RegexOptions.Compiled);
    // "không huỷ", "ko huy nha", "k huỷ": the user keeps the booking (review r1, R3). Read before commas are dropped and never on
    // "thôi"/"khỏi": "Không, thôi khỏi" answers the question with no and then drops the booking (re-review N1)
    internal static readonly Regex KeepRegex = new(@"\b(?:khong|ko|k|hok|hong|dung|chua)\s+(?:huy|bo)\b", RegexOptions.Compiled);

    // "cả xe 30A-678.90 nữa", "thêm xe 51K…": another car on top of the draft, not instead of it (re-review S2)
    internal static readonly Regex AnotherRegex = new(@"\b(?:ca|them|nua|luon|voi)\b", RegexOptions.Compiled);

    // "đặt chỗ", "giữ chỗ", "đặt bãi", "book": the user asks for a booking, not for their vehicle list
    internal static readonly Regex BookingRegex = new(@"\b(?:dat|giu)\s+(?:cho|truoc|bai)\b|\bbook\b", RegexOptions.Compiled);

    internal static readonly Regex MonthlyPassRegex = new(@"\b(?:ve|the|goi) thang\b",RegexOptions.Compiled);

    // "thôi", "huỷ", "khỏi", "bỏ qua", "không đặt": the booking is dropped ("thời gian" is not "thôi")
    // "hok đặt nữa", "ko cần nữa" are teencode for the same (review r1)
    internal static readonly Regex CancelRegex = new(@"\b(?:thoi(?!\s+gian)|huy|khoi(?=\s*(?:$|nhe|nha|di|dat|can|a\b))|bo qua|(?:khong|ko|k|hok|hong)\s+dat|(?:khong|ko|k|hok|hong)\s+can\s+nua)\b", RegexOptions.Compiled);
    // "hết bao nhiêu", "ở đâu", "mở cửa lúc 6h không", "xe điện của mình là xe nào": a question, not an answer to the draft
    // ("xe nào cũng được", "đặt đi nào" use "nào" as a particle)
    internal static readonly Regex QuestionRegex = new(@"\?|\b(?:bao nhieu|o dau|khong|ko|chua|sao|the nao|may gio|(?<!\bdi\s)nao(?!\s+cung)|gi)\b", RegexOptions.Compiled);

    // "bãi lúc nãy", "quay lại bãi cũ", "bãi trước đó": the lot of an earlier draft, by reference rather than by name.
    // Read with diacritics: "bãi lúc này" (the lot right now) folds to the same text; unaccented "luc nay" is how Khôi types "lúc nãy"
    private static readonly Regex PreviousLotRegex = new(@"(?<!\p{L})(?:bãi|bai)(?:\s+\p{L}+){0,2}?\s+(?:lúc nãy|luc nay|hồi nãy|hoi nay|ban nãy|ban nay|cũ|cu|trước đó|truoc do)(?!\p{L})", RegexOptions.Compiled);

    internal static readonly Regex SpaceOrHyphenRegex = new(@"[\s\-]+", RegexOptions.Compiled);
    private static readonly Regex LetterBeforeDigitRegex = new(@"(?<=[a-z])(?=\d)", RegexOptions.Compiled);

    // "xe xăng", "xe máy xăng" → petrol; "xe điện", "xe máy điện" → electric ("điện thoại" is not a vehicle)
    private static readonly Regex PetrolRegex = new(@"\bxang\b", RegexOptions.Compiled);
    private static readonly Regex ElectricRegex = new(@"\bxe(?:\s+[a-z]+)?\s+dien\b", RegexOptions.Compiled);

    internal static bool? ElectricMention(string? message) =>
        TextSearch.Fold(message) is var folded && ElectricRegex.IsMatch(folded) ? true : PetrolRegex.IsMatch(folded) ? false : null;

    /// <summary>Only drop words ("thôi khỏi", "không đặt nữa"), never "không huỷ": the user drops the booking being drafted.</summary>
    internal static bool IsDropOnly(string? message) =>
        !KeepRegex.IsMatch(TextSearch.Fold(message))
        && Regex.Replace(TextSearch.Fold(message), @"[^\w\s]+", " ").Trim() is var folded
        && CancelRegex.IsMatch(folded) && DropOnlyRegex.IsMatch(folded);

    internal static bool MentionsPreviousLot(string? message) =>
        PreviousLotRegex.IsMatch((message ?? "").Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant());

    // Matches a vehicle brand or model as a whole word, tolerating spaces and hyphens between letters and digits.
    internal static bool MatchesVehicleTerm(string normText, string? term)
    {
        var folded = TextSearch.Fold(term).Trim();
        if (folded.Length < 2) return false;
        var normTerm = SpaceOrHyphenRegex.Replace(folded, " ").Trim();
        if (normTerm.Length >= 2 && TextSearch.ContainsTerm(normText, normTerm, wholeWord: true)) return true;
        var joined = SpaceOrHyphenRegex.Replace(folded, "");
        if (joined != normTerm && joined.Length >= 2 && TextSearch.ContainsTerm(normText, joined, wholeWord: true)) return true;
        var spaced = LetterBeforeDigitRegex.Replace(joined, " ");
        return spaced != normTerm && spaced != joined && TextSearch.ContainsTerm(normText, spaced, wholeWord: true);
    }

    // Resolves vehicles named by brand/model in the current message; prefers brand+model, then model, then brand.
    internal static List<VehicleInfo> NamedVehicles(string? message, IReadOnlyList<VehicleInfo> vehicles)
    {
        var normText = SpaceOrHyphenRegex.Replace(TextSearch.Fold(message), " ");
        if (normText.Length < 2 || vehicles.Count == 0) return [];
        var both = vehicles.Where(v => MatchesVehicleTerm(normText, v.Brand) && MatchesVehicleTerm(normText, v.Model)).ToList();
        if (both.Count > 0) return both;
        var byModel = vehicles.Where(v => MatchesVehicleTerm(normText, v.Model)).ToList();
        if (byModel.Count > 0) return byModel;
        return vehicles.Where(v => MatchesVehicleTerm(normText, v.Brand)).ToList();
    }
}
