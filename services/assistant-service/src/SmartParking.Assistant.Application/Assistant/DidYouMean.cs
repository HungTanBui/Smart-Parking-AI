using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// "Ý bạn là …?" (plan 27/11, GĐ 3): a lot, area, landmark or key phrase typed with a typo ("Bến Thàng"), without diacritics
/// ("bai tao dan") or with wrong ones ("Tao Đần") is asked back instead of the model silently guessing. Only the exact spelling
/// with diacritics passes without a question (Khôi chose 27/11). A lot named by its street address is always confirmed.
/// Answered here, without the model: the reply carries quick-reply chips whose value is the corrected sentence.
/// </summary>
public static partial class DidYouMean
{
    public const string NoLabel = "Không phải";
    private const int MaxChoices = 3;

    /// <summary>A phrase the user may have meant. <paramref name="Phrase"/> replaces the typed words; <paramref name="Label"/> is shown.</summary>
    private sealed record Target(string Phrase, string Label, Kind Kind)
    {
        public string Text { get; } = string.Join(' ', WordRegex().Matches(Phrase.Normalize().ToLowerInvariant()).Select(m => m.Value));
        public int Words => Text.Length == 0 ? 0 : Text.Count(c => c == ' ') + 1;
        public string Folded { get; } = TextSearch.Fold(string.Join(' ', WordRegex().Matches(Phrase.Normalize().ToLowerInvariant()).Select(m => m.Value)));
    }

    private enum Kind { Lot, Address, Area, Landmark, Intent }

    /// <summary>The question to ask and the sentences each chip sends.</summary>
    public sealed record Question(string Reply, IReadOnlyList<(string Label, string Corrected)> Choices);

    // Phrases of intent the model reads loosely: "Ván Bài Đỗ" must not turn into a price answer for "giá bãi đỗ" (Khôi 28/11).
    private static readonly string[] IntentPhrases = ["bãi đỗ", "giá bãi đỗ", "đặt chỗ", "còn chỗ", "chỉ đường", "vé tháng", "giờ cao điểm", "bãi gửi xe"];

    [GeneratedRegex(@"\b(?:bai|nha xe|giu xe|gui xe|do xe|parking|ham xe)\b")]
    private static partial Regex LotCue();

    // Real phrases that fold like an intent phrase: never a misspelling of it
    private static readonly string[] CorrectLookalikes = ["bãi đó", "đặt cho"];

    [GeneratedRegex(@"[\p{L}\p{N}/]+")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"^\s*(\d+[a-z]?(?:/\d+)?)\s+(?:duong\s+)?([\p{L} ]+?)\s*(?:,|$)")]
    private static partial Regex HouseAddressRegex();

    /// <summary>The question for this message, or null when every name in it is spelled exactly (or none is near one).</summary>
    public static Question? Find(string? message, IReadOnlyList<ParkingLotInfo> lots)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        message = message.Normalize();   // NFC: one char per letter, so indexes in the lower-cased copy fit the message
        var words = WordRegex().Matches(message.ToLowerInvariant()).Select(m => (m.Value, m.Index, m.Length)).ToList();
        if (words.Count == 0) return null;
        // Typing without diacritics at all is asked back for names (Khôi 27/11) but not for everyday phrases like "bai do"
        var hasDiacritics = TextSearch.Fold(message) != message.ToLowerInvariant().Replace('đ', 'd');
        var windows = new Dictionary<(int, int), (string Text, string Folded)>();
        // Lot and area names are common words ("Khiêm", "Thành Đạt"): only a sentence about a lot is checked against them.
        var aboutLot = LotCue().IsMatch(TextSearch.Fold(message));

        var exactSpans = new List<(int Start, int End)>();
        var hits = new List<(Target Target, int Start, int End, int Distance)>();
        foreach (var target in Targets(lots).Concat(LandmarkTargets.Value))
        {
            var (k, targetText, targetFolded) = (target.Words, target.Text, target.Folded);
            if (k == 0 || targetFolded.Length < 4) continue;
            if (target.Kind is Kind.Lot or Kind.Area && !aboutLot) continue;

            for (var i = 0; i + k <= words.Count; i++)
            {
                var (start, end) = (words[i].Index, words[i + k - 1].Index + words[i + k - 1].Length);
                if (!windows.TryGetValue((i, k), out var w))
                {
                    var joined = string.Join(' ', words.GetRange(i, k).Select(x => x.Value));
                    windows[(i, k)] = w = (joined, TextSearch.Fold(joined));
                }
                if (target.Kind == Kind.Landmark && (i == 0 || !Locators.Contains(TextSearch.Fold(words[i - 1].Value)))) continue;
                var text = w.Text;
                if (text == targetText)
                {
                    if (target.Kind == Kind.Address) hits.Add((target, start, end, 0));   // an address is always confirmed
                    else exactSpans.Add((start, end));
                    continue;
                }
                var folded = w.Folded;
                // A one-word name is only matched by its diacritics: "kiem" is one typo from "Khiêm" but means "kiểm".
                var distance = folded == targetFolded ? 0 : k == 1 ? null : WordTypos(folded, targetFolded);
                if (distance is null) continue;
                // Typing without diacritics at all is asked back for names (Khôi 27/11) but not for everyday phrases like "bai do".
                // "bãi đó" (that lot) folds to "bãi đỗ" but is correct speech; "Bài Đỗ" is not a word and is asked (Khôi 28/11, review 28/11)
                if (target.Kind == Kind.Intent && distance == 0 && (!hasDiacritics || CorrectLookalikes.Any(text.EndsWith))) continue;
                hits.Add((target, start, end, distance.Value));
            }
        }

        // A name spelled exactly settles its words; an address is confirmed even so.
        var open = hits.Where(h => h.Target.Kind == Kind.Address || !exactSpans.Any(s => s.Start < h.End && h.Start < s.End)).ToList();
        if (open.Count == 0) return null;

        // Prefer names over intent phrases, longer matches, then closer spellings; several equally good targets → list them.
        var best = open.OrderBy(h => h.Target.Kind == Kind.Intent).ThenByDescending(h => h.End - h.Start).ThenBy(h => h.Distance).First();
        var tied = open.Where(h => h.Target.Kind == best.Target.Kind && h.Start == best.Start && h.End == best.End && h.Distance == best.Distance)
            .DistinctBy(h => h.Target.Label).Take(MaxChoices).ToList();

        var choices = tied.Select(h => (h.Target.Label, message[..h.Start] + h.Target.Phrase + message[h.End..])).ToList();
        var reply = choices.Count == 1
            ? $"Ý bạn là **{tied[0].Target.Label}**?"
            : $"Ý bạn là {string.Join(" hay ", tied.Select(h => $"**{h.Target.Label}**"))}?";
        return new Question(reply, choices);
    }

    private static readonly Lazy<Target[]> LandmarkTargets = new(() => Landmarks.All
        .SelectMany(place => place.Aliases.Where(a => a.Contains(' ') && LotNameMatcher.Distinctive(a).Count > 0)
            .Select(alias => new Target(alias, place.Name, Kind.Landmark)))
        .ToArray());

    // A landmark follows a place word ("gần Bến Thành"): 5.000 generated places otherwise match everyday words ("giá bao" ~ "Giáp Bát").
    private static readonly HashSet<string> Locators = ["gan", "o", "toi", "den", "quanh", "canh", "tai", "sat", "khu"];

    /// <summary>
    /// Typos word by word: each word starts with the same letter and is at most one edit away, a word under 4 letters must match.
    /// Comparing the whole phrase let "gan nhat" match "Sơn Nhất". Null when too far.
    /// </summary>
    private static int? WordTypos(string typed, string target)
    {
        var (a, b) = (typed.Split(' '), target.Split(' '));
        if (a.Length != b.Length) return null;
        var total = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            if (b[i].Length < 4 || a[i][0] != b[i][0] || TextSearch.EditDistance(a[i], b[i]) is not 1) return null;
            total++;
        }
        return total;
    }

    private static IEnumerable<Target> Targets(IReadOnlyList<ParkingLotInfo> lots)
    {
        foreach (var lot in lots)
        {
            var label = $"{lot.Name} · {lot.Address}";
            // Every run of ≥ 2 distinctive words of the name: "Tao Đàn" names "Bãi đỗ Công viên Tao Đàn".
            var name = WordRegex().Matches(lot.Name).Select(m => m.Value).Where(w => LotNameMatcher.Distinctive(w).Count > 0).ToList();
            // Runs that end the name only ("Tao Đàn", "viên Tao Đàn"): "Công viên" alone names no lot.
            for (var len = Math.Min(name.Count, 4); len >= 2; len--)
                yield return new Target(string.Join(' ', name.GetRange(name.Count - len, len)), label, Kind.Lot);
            if (name.Count == 1 && name[0].Length >= 5) yield return new Target(name[0], label, Kind.Lot);

            if (HouseAddressRegex().Match(TextSearch.Fold(lot.Address)) is { Success: true } && lot.Address.Split(',')[0].Trim() is { Length: > 0 } street)
                yield return new Target(street, label, Kind.Address);
        }
        foreach (var area in lots.Select(l => l.Area).OfType<string>().SelectMany(a => a.Split('–', '-', ',')).Select(a => a.Trim()).Distinct())
            if (area.Length >= 4) yield return new Target(area, area, Kind.Area);
        foreach (var phrase in IntentPhrases)
            yield return new Target(phrase, phrase, Kind.Intent);
    }

    private static readonly HashSet<string> Yes = ["dung", "dung roi", "u", "uh", "um", "co", "phai", "ok", "oke", "okay", "vang", "da", "chuan", "yes", "y", "dung vay"];
    private static readonly HashSet<string> No = ["khong", "khong phai", "ko", "k", "sai", "no", "khong dung"];

    /// <summary>The user's short answer to the question: true yes, false no, null something else.</summary>
    public static bool? Answer(string? message)
    {
        var folded = TextSearch.Fold(message).Trim().TrimEnd('.', '!', '?', ',').Trim();
        foreach (var tail in new[] { " nhe", " nha", " a", " ban", " luon" })
            if (folded.EndsWith(tail)) folded = folded[..^tail.Length].TrimEnd();
        return Yes.Contains(folded) ? true : No.Contains(folded) ? false : null;
    }

    public const string AskAgainReply = "Bạn nhắn lại giúp mình tên bãi, địa điểm hoặc khu vực chính xác nhé.";
}
