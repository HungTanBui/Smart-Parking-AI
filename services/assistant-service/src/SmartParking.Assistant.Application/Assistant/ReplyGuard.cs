using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Last check before replying: the reply must not leak internals (tool names, snake_case parameters such as lot_id,
/// area_keyword). Eval 09/10/2026: model v3 read the error hint "…Call get_parking_lots with area_keyword…" verbatim
/// to the user. On a leak, replace it with a follow-up question based on the latest error code.
/// </summary>
public static partial class ReplyGuard
{
    [GeneratedRegex(@"\b[a-z]+(?:_[a-z]+)+\b")]
    private static partial Regex SnakeCase();

    public static bool LeaksInternals(string reply) => SnakeCase().IsMatch(reply);

    /// <param name="lastErrorMessage">The tool's own user-facing reason: "lỗi nào báo lỗi đó" (26/11) beats a generic apology.</param>
    public static string SafeReply(string? lastErrorCode, string? lastErrorMessage = null) => lastErrorCode switch
    {
        ToolGrounding.LotNotLookedUp or ToolCallRepair.AmbiguousLot =>
            "Mình chưa xác định được chính xác bãi bạn muốn. Bạn cho mình tên bãi (hoặc khu vực) để mình tra nhé.",
        ToolGrounding.PlateNotVerified =>
            "Bạn muốn dùng xe nào? Bạn cho mình biển số xe đã đăng ký trong tài khoản nhé.",
        _ when !string.IsNullOrWhiteSpace(lastErrorMessage) && !LeaksInternals(lastErrorMessage) =>
            $"Mình chưa thực hiện được: {char.ToLowerInvariant(lastErrorMessage[0])}{lastErrorMessage[1..]}",
        _ => "Xin lỗi, mình chưa xử lý được yêu cầu này. Bạn nói rõ hơn tên bãi, thời gian hoặc biển số giúp mình nhé."
    };

    /// <summary>
    /// Every call of the round hit a feature with no Backend API → its message word for word (null otherwise).
    /// Live test 20/10/2026: the model dropped the feature name in 3 of 5 rephrasings; this also saves a model round.
    /// </summary>
    public static string? NotAvailableReply(IReadOnlyList<ToolResult> roundResults) =>
        roundResults.Count > 0 && roundResults.All(r => r.ErrorCode == ToolRegistry.NotAvailable)
            ? string.Join(" ", roundResults.Select(r => r.ErrorMessage).Distinct())
            : null;

    private static readonly Dictionary<string, string> TravelModeWords = new()
    {
        ["two_wheeler"] = "xe máy", ["walking"] = "bộ", ["transit"] = "xe buýt"
    };

    [GeneratedRegex(@"\bĐi ô tô\b", RegexOptions.IgnoreCase)]
    private static partial Regex ByCar();

    /// <summary>
    /// get_directions ran for another travel mode but the reply says "Đi ô tô…": model v6 learned that sentence from car trips only
    /// (live test 21/10/2026, a motorbike question). The figures are right, only the wording is fixed.
    /// </summary>
    public static string WithTravelMode(string reply, string travelMode) =>
        TravelModeWords.TryGetValue(travelMode, out var word) ? ByCar().Replace(reply, m => m.Value[..3] + word) : reply;

    [GeneratedRegex(@"(?<verb>còn|đã hết|hết)\s+(?:\*\*)?(?:(?<n>\d+)(?:/(?<m>\d+))?(?:\*\*)?\s+)?chỗ(?<free>\s+trống)?|còn trống(?!\s+\d)", RegexOptions.IgnoreCase)]
    private static partial Regex SpotClaim();

    private const string UnknownSpotsNote = " (Hệ thống tạm chưa lấy được số chỗ, bạn hỏi lại sau ít phút nhé.)";

    /// <summary>
    /// For a turn whose lot results had no spot count (spots_note): the fine-tuned model ignores the note and still says
    /// "còn chỗ" (live test 20/10/2026), so the claim is replaced here.
    /// </summary>
    public static string WithoutSpotClaims(string reply)
    {
        var fixedReply = SpotClaim().Replace(reply, "chưa rõ số chỗ trống");
        return fixedReply == reply ? reply : fixedReply + UnknownSpotsNote;
    }

    /// <summary>
    /// A lot's live count as the tools returned it this turn; <see cref="Available"/> null = unknown (spots_note).
    /// <see cref="Counts"/>: the lot's and its floors' spot counts, which a claim may quote without being wrong.
    /// </summary>
    public sealed record LotSpots(string Name, int? Available, int? Total)
    {
        public IReadOnlySet<int> Counts { get; init; } = new HashSet<int>();
    }

    /// <summary>Every lot with a spot count or a spots_note in the turn's tool results (lot objects carry "name").</summary>
    public static IReadOnlyList<LotSpots> SpotsIn(IEnumerable<JsonNode?> toolResults)
    {
        var found = new Dictionary<string, LotSpots>();
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    if (o["name"] is JsonValue name && name.TryGetValue<string>(out var n) && (o.ContainsKey("spots_note") || o.ContainsKey("available_spots")))
                    {
                        var counts = new HashSet<int>(found.GetValueOrDefault(n)?.Counts ?? new HashSet<int>());
                        counts.UnionWith(SpotCounts(o));
                        found[n] = new LotSpots(n, Int(o["available_spots"]), Int(o["total_capacity"])) { Counts = counts };
                    }
                    foreach (var (_, child) in o) Walk(child);
                    break;
                case JsonArray a:
                    foreach (var child in a) Walk(child);
                    break;
            }
        }
        foreach (var result in toolResults) Walk(result);
        return found.Values.ToList();
    }

    private static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    /// <summary>Spot counts only: prices, ids and distances of the lot must not make a made-up count look quoted.</summary>
    private static IEnumerable<int> SpotCounts(JsonObject lot)
    {
        var floors = lot["floors"] as JsonArray ?? [];
        return new[] { Int(lot["available_spots"]), Int(lot["total_capacity"]) }
            .Concat(floors.OfType<JsonObject>().SelectMany(f => new[] { Int(f["available_spots"]), Int(f["total_spots"]) }))
            .OfType<int>();
    }

    /// <summary>
    /// Spot claims checked lot by lot: a claim belongs to the lot named last before it, so a reply listing several lots keeps each
    /// lot's own count. A wrong count is replaced by the tool's; a lot without a count gets "chưa rõ số chỗ trống" (the fine-tuned
    /// model ignores spots_note, live test 20/10/2026). With one lot, a claim before its name is that lot's too.
    /// </summary>
    public static string WithGroundedSpots(string reply, IReadOnlyList<LotSpots> lots)
    {
        if (lots.Count == 0) return reply;
        var mentions = lots
            .SelectMany(l => Occurrences(reply, l.Name).Select(i => (Start: i, End: i + l.Name.Length, Lot: l)))
            .OrderBy(m => m.Start).ThenByDescending(m => m.End)
            .ToList();
        var owners = new List<(int Start, LotSpots Lot)>();
        var lastEnd = -1;
        foreach (var m in mentions)
        {
            if (m.Start < lastEnd) continue;   // a shorter name inside a longer one ("Bãi A" in "Bãi A2")
            owners.Add((m.Start, m.Lot));
            lastEnd = m.End;
        }

        if (owners.Count == 0)
        {
            if (lots.Count == 1) owners.Add((0, lots[0]));
            else return lots.All(l => l.Available is null) ? WithoutSpotClaims(reply) : reply;
        }
        // shortcut: with several lots, text before the first lot name has no owner and is not checked; give it the lot the
        // previous sentence was about if the model starts putting counts there
        if (lots.Count == 1) owners[0] = (0, owners[0].Lot);

        var unknownReplaced = false;
        var result = new System.Text.StringBuilder(reply[..owners[0].Start]);
        for (var i = 0; i < owners.Count; i++)
        {
            var (start, lot) = owners[i];
            var end = i + 1 < owners.Count ? owners[i + 1].Start : reply.Length;
            result.Append(SpotClaim().Replace(reply[start..end], m =>
            {
                var grounded = Grounded(m, lot);
                unknownReplaced |= lot.Available is null && grounded != m.Value;
                return grounded;
            }));
        }
        var fixedReply = result.ToString();
        return fixedReply == reply ? reply : fixedReply + (unknownReplaced ? UnknownSpotsNote : "");
    }

    private static IEnumerable<int> Occurrences(string text, string term)
    {
        for (var i = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); i >= 0 && term.Length > 0;
             i = text.IndexOf(term, i + term.Length, StringComparison.OrdinalIgnoreCase))
            yield return i;
    }

    private static string Grounded(Match m, LotSpots lot)
    {
        if (lot.Available is not { } free) return "chưa rõ số chỗ trống";
        var full = m.Groups["verb"].Value.EndsWith("hết", StringComparison.OrdinalIgnoreCase);
        var spotWord = "chỗ" + m.Groups["free"].Value;
        var bold = m.Value.Contains("**") ? "**" : "";
        string text;
        if (free == 0) text = full ? m.Value : "hết chỗ" + m.Groups["free"].Value;
        else if (full) text = lot.Counts.Contains(0) ? m.Value : $"còn {free} {spotWord}";   // a full floor of a lot with free spots
        else if (!m.Groups["n"].Success) text = m.Value;   // "còn chỗ" with no number is true
        else if (Quoted(m.Groups["n"], lot) && (!m.Groups["m"].Success || Quoted(m.Groups["m"], lot))) text = m.Value;
        else text = $"còn {bold}{free}{(m.Groups["m"].Success ? $"/{lot.Total}" : "")}{bold} {spotWord}";
        return char.IsUpper(m.Value[0]) && text != m.Value ? char.ToUpper(text[0]) + text[1..] : text;
    }

    /// <summary>The number is one of the lot's own counts (its free spots, a floor's...), so not made up.</summary>
    private static bool Quoted(Group number, LotSpots lot) =>
        int.TryParse(number.Value, out var n) && (n == lot.Available || n == lot.Total || lot.Counts.Contains(n));
}
