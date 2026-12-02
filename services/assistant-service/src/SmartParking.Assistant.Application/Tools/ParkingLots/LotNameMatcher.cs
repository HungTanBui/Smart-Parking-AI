using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Matches lot names by DISTINCTIVE WORDS rather than the whole phrase: users say "bãi ô tô 24/24", "Tao Đàn", "Landmark 81"
/// and rarely the full "Bãi giữ xe ô tô 24/24", "Bãi đỗ Công viên Tao Đàn". Diacritics and generic words (bãi, giữ, xe...) are dropped;
/// a number is its own word so "1" doesn't match "10", and "24/24" stays one word.
/// </summary>
public static partial class LotNameMatcher
{
    // Generic lot-name words + time/action/question words that come along ("sáng mai", "giữ giúp mình", "bao xa" –
    // without dropping "bao", "đi tới bãi 24/24 bao xa" wrongly matches "Bãi xe 24/24 Khang Gia Bảo").
    private static readonly HashSet<string> Generic =
    [
        "bai", "giu", "gui", "xe", "do", "dau", "o", "to", "oto", "nha", "cho", "dich", "vu", "khu", "tram", "va",
        "parking", "car", "lot", "may", "gan", "duong",
        "mai", "sang", "chieu", "toi", "trua", "nay", "gio", "tieng", "phut", "ruoi", "luc", "trong", "dat", "book",
        "giup", "minh", "ban", "con", "khong", "the", "nao", "cua", "di", "den", "tu", "day", "voi", "la", "co",
        "bien", "so", "bao", "xa", "lau", "nhieu", "tien", "het", "mat", "gia", "mo", "cua"
    ];

    [GeneratedRegex(@"[a-z0-9]+(?:/[a-z0-9]+)*")]
    private static partial Regex TokenRegex();

    public static IReadOnlyList<string> Tokens(string? text) =>
        TokenRegex().Matches(TextSearch.Fold(text)).Select(m => m.Value).ToList();

    public static IReadOnlyList<string> Distinctive(string? text) =>
        Tokens(text).Where(t => !Generic.Contains(t)).Distinct().ToList();

    /// <summary>
    /// Every distinctive word of the keyword lies in the SAME field (name, address or area) – mixing them lets "Quận 1" wrongly
    /// match a District 10 lot whose address is "1 Cư Xá Đồng Tiến".
    /// </summary>
    public static bool MatchesKeyword(ParkingLotInfo lot, string keyword)
    {
        var wanted = Distinctive(keyword);
        return wanted.Count > 0
               && new[] { lot.Name, lot.Address, lot.Area }.Any(field => Tokens(field).ToHashSet() is var tokens && wanted.All(tokens.Contains));
    }

    /// <summary>Asks the user to name the lot instead of guessing one; lists the lots from the Backend so the answer is a real lot.</summary>
    public static string AskWhichLot(string topic, IEnumerable<ParkingLotInfo> lots) =>
        $"Bạn muốn {topic} ở bãi nào? Hiện có: {string.Join(", ", lots.Select(l => $"**{l.Name}**"))}. Bạn nhắn tên bãi giúp mình nhé.";

    /// <summary>
    /// Lots the user's sentence names. A lot counts when the sentence holds ≥ 2 distinctive words of the name ("Tao Đàn" for
    /// "Công viên Tao Đàn"), or 1 special word: letters with digits / a "/" ("24/24", "20k/chiec"), or the whole name
    /// in letters ("KTX"). A bare number ("81", "45" in a plate) alone is not enough.
    /// Picks the lot matching the most words; several tied lots → return them all so the caller asks back, never pick one.
    /// </summary>
    public static IReadOnlyList<ParkingLotInfo> FindMentioned(string? message, IEnumerable<ParkingLotInfo> lots)
    {
        var said = Tokens(message).ToHashSet();
        if (said.Count == 0) return [];

        var folded = TextSearch.Fold(message);
        var scored = lots
            .Select(lot =>
            {
                var name = Distinctive(lot.Name);
                var hit = name.Where(said.Contains).ToList();
                var accepted = (hit.Count >= 2 || (hit.Count == 1 && (IsDistinctiveAlone(hit[0], name.Count) || NamesLotLetter(folded, name))))
                               && !OtherLetter(message, name, hit);
                // A lone letter says nothing about how much of the name was meant: "bãi A" ties every lot with that letter
                var coverage = name.Count == 0 || hit is [{ Length: 1 }] ? 0 : (double)hit.Count / name.Count;
                return (lot, hits: accepted ? hit.Count : 0, coverage);
            })
            .Where(x => x.hits > 0)
            .ToList();
        if (scored.Count == 0) return [];

        var best = scored.Max(x => (x.hits, x.coverage));
        return scored.Where(x => (x.hits, x.coverage) == best).Select(x => x.lot).ToList();
    }

    /// <summary>
    /// Lots named by a letter ("Bãi xe nhiều tầng A", "Bãi xe ngoài trời B") are called "bãi A", "bãi xe B": a one-letter word is too
    /// short to count alone, so it counts only right after "bãi (xe)". Anywhere in the name: "QA Lot A 11020926" is a "bãi A" too, so
    /// "bãi A" names both lots and the user is asked which (QA 02/12: the model drafted the full one without asking).
    /// </summary>
    // "bãi xe ngoài trời A" is not "Bãi xe ngoài trời B": another letter right after the name's words (live 02/12, R-C)
    // The last letter said after the name wins ("…trời A, không, …trời B"). Read with diacritics: "ở", "à", "ạ" fold to one letter
    // but are words, as is "k" (không)
    private static bool OtherLetter(string? message, IReadOnlyList<string> name, IReadOnlyList<string> hit)
    {
        var letters = name.Where(t => t.Length == 1 && char.IsAsciiLetter(t[0])).ToList();
        var text = (message ?? "").Normalize(System.Text.NormalizationForm.FormC);
        var folded = TextSearch.Fold(text);
        // shortcut: text whose folded form changes length (rare non-NFC leftovers) skips the letter check and may match the other
        // letter's lot; map folded indices back to the original if such input shows up
        if (letters.Count == 0 || folded.Length != text.Length) return false;
        var said = hit.Where(w => w.Length > 1)
            .SelectMany(w => Regex.Matches(folded, $@"\b{Regex.Escape(w)}(?:\s+|\s*-\s*)(?<x>[a-z])\b").Select(m => m.Groups["x"]))
            .Where(x => char.IsAsciiLetter(text[x.Index]) && x.Value != "k")
            .MaxBy(x => x.Index);
        return said is not null && !letters.Contains(said.Value);
    }

    private static bool NamesLotLetter(string foldedMessage, IReadOnlyList<string> name) =>
        name.Any(letter => letter.Length == 1 && char.IsLetter(letter[0]) && Regex.IsMatch(foldedMessage, $@"\bbai (?:xe )?{letter}\b"));

    // Numbers spelled in words count like bare numbers: "hai tiếng" doesn't name "Bãi Giữ Xe Hai Lục" (eval 11/10/2026, r083).
    private static readonly HashSet<string> NumberWords = ["mot", "hai", "ba", "bon", "nam", "sau", "bay", "tam", "chin", "muoi"];

    private static bool IsDistinctiveAlone(string token, int nameTokenCount)
    {
        if (token.Length < 3 || NumberWords.Contains(token)) return false;
        var hasDigit = token.Any(char.IsDigit);
        var hasLetterOrSlash = token.Any(c => char.IsLetter(c) || c == '/');
        return hasDigit ? hasLetterOrSlash : nameTokenCount == 1;
    }
}
