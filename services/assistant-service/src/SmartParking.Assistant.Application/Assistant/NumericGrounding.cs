using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Guards policy and pricing replies against hallucinated numbers: on topic turns where a figure is left to each lot,
/// the model tends to invent fees, durations or percentages that neither the user nor any tool result provided.
/// </summary>
public static partial class NumericGrounding
{
    /// <summary>Tools whose turns carry prices, rules or limits that the model tends to invent when left to each lot.</summary>
    public static readonly IReadOnlySet<string> TopicTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_parking_policies",
        "estimate_parking_fee",
        "get_parking_lots",
        "search_nearby_parking_lots",
        "get_monthly_pass_quote",
        "compare_parking_plans"
    };

    // shortcut: number words (một tiếng, nửa giờ) are not checked; add them if the model starts writing figures in words
    [GeneratedRegex(
        @"(?<![\p{L}\d:])(?<hour>[01]?\d|2[0-4])[:h](?<min>[0-5]\d)(?![\p{L}\d])" +
        @"|(?<![\p{L}\d])(?:hệ[ \t\u00A0]+số[ \t\u00A0]+|x[ \t\u00A0]*)(?<pnum>\d+(?:[.,]\d+)*)(?![\p{L}\d])" +
        @"|(?<![\p{L}\d.,])(?<num>\d+(?:[.,]\d+)*)[ \t\u00A0]*(?<unit>vnđ|vnd|đồng|đ|nghìn|ngàn|triệu|tr|k|phút|giờ|tiếng|h|lần|x)(?![\p{L}\d])" +
        @"|(?<![\p{L}\d.,])(?<snum>\d+(?:[.,]\d+)*)[ \t\u00A0]*(?<sunit>[₫%])",
        RegexOptions.IgnoreCase)]
    private static partial Regex ReplyQuantity();

    [GeneratedRegex(@"(?<num>\d+(?:[.,]\d+)*)(?:[ \t\u00A0]*(?<scale>nghìn|ngàn|triệu|tr|k)(?![\p{L}\d]))?", RegexOptions.IgnoreCase)]
    private static partial Regex SourceNumber();

    // Allows a preceding letter such as 'T' in ISO timestamps ("2026-12-02T17:00") while rejecting digits or ':' ("17:00:00").
    [GeneratedRegex(@"(?<![\d:])(?<hour>[01]?\d|2[0-4])[:h](?<min>[0-5]\d)(?![\p{L}\d])", RegexOptions.IgnoreCase)]
    private static partial Regex SourceClock();

    /// <summary>
    /// Extracts every number with a recognised unit from <paramref name="reply"/> and returns the matched text of each
    /// quantity whose normalised value (or clock time) does not appear anywhere in <paramref name="sources"/>.
    /// </summary>
    /// <param name="reply">The model reply to verify.</param>
    /// <param name="sources">User messages and tool JSON payloads of the conversation that ground allowed numbers.</param>
    /// <returns>The original matched substrings from <paramref name="reply"/> that are ungrounded.</returns>
    public static IReadOnlyList<string> Ungrounded(string reply, IEnumerable<string> sources)
    {
        if (string.IsNullOrEmpty(reply)) return [];

        var joined = string.Join("\n", sources.Where(s => !string.IsNullOrEmpty(s)));
        var sourceNumbers = new HashSet<decimal>();
        foreach (Match m in SourceNumber().Matches(joined))
        {
            if (!TryParseNumber(m.Groups["num"].Value, out var n)) continue;
            sourceNumbers.Add(n);
            if (!m.Groups["scale"].Success) continue;

            var scale = m.Groups["scale"].Value.ToLowerInvariant() is "triệu" or "tr" ? 1_000_000m : 1_000m;
            if (n <= decimal.MaxValue / scale) sourceNumbers.Add(n * scale);
        }

        var sourceClocks = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in SourceClock().Matches(joined))
        {
            var h = int.Parse(m.Groups["hour"].Value, CultureInfo.InvariantCulture);
            var min = int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture);
            sourceClocks.Add($"{h}:{min:00}");
        }

        var ungrounded = new List<string>();
        foreach (Match m in ReplyQuantity().Matches(reply))
        {
            bool grounded;
            if (m.Groups["hour"].Success)
            {
                var h = int.Parse(m.Groups["hour"].Value, CultureInfo.InvariantCulture);
                var min = int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture);
                grounded = sourceClocks.Contains($"{h}:{min:00}") || sourceNumbers.Contains(h);
            }
            else if (m.Groups["pnum"].Success)
            {
                if (!TryParseNumber(m.Groups["pnum"].Value, out var n)) continue;
                grounded = sourceNumbers.Contains(n);
            }
            else if (m.Groups["snum"].Success)
            {
                if (!TryParseNumber(m.Groups["snum"].Value, out var n)) continue;
                grounded = sourceNumbers.Contains(n);
            }
            else
            {
                if (!TryParseNumber(m.Groups["num"].Value, out var n)) continue;
                grounded = m.Groups["unit"].Value.ToLowerInvariant() switch
                {
                    "đ" or "vnd" or "vnđ" or "đồng" => sourceNumbers.Contains(n),
                    "k" or "nghìn" or "ngàn" => n <= decimal.MaxValue / 1_000m && sourceNumbers.Contains(n * 1_000m),
                    "triệu" or "tr" => n <= decimal.MaxValue / 1_000_000m && sourceNumbers.Contains(n * 1_000_000m),
                    "phút" => sourceNumbers.Contains(n) || sourceNumbers.Contains(n / 60m),
                    "tiếng" => sourceNumbers.Contains(n) || (n <= decimal.MaxValue / 60m && sourceNumbers.Contains(n * 60m)),
                    "giờ" or "h" => sourceNumbers.Contains(n)
                        || (n <= decimal.MaxValue / 60m && sourceNumbers.Contains(n * 60m))
                        || (n is >= 0m and <= 24m && n == decimal.Truncate(n) && sourceClocks.Contains($"{(int)n}:00")),
                    "lần" or "x" => sourceNumbers.Contains(n),
                    _ => true
                };
            }

            if (!grounded) ungrounded.Add(m.Value);
        }

        return ungrounded;
    }

    private static bool TryParseNumber(string raw, out decimal value)
    {
        var parts = raw.Split('.', ',');
        if (parts.Length == 1)
            return decimal.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value);

        if (parts[0] != "0" && parts.Skip(1).All(p => p.Length == 3))
            return decimal.TryParse(string.Concat(parts), NumberStyles.None, CultureInfo.InvariantCulture, out value);

        if (parts.Length == 2)
            return decimal.TryParse($"{parts[0]}.{parts[1]}", NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

        value = 0m;
        return false;
    }

    /// <summary>
    /// Builds a deterministic fallback reply directly from the turn's tool JSON payloads so no ungrounded figure is ever shown.
    /// </summary>
    /// <param name="toolResults">The tool result JSON payloads produced in the current turn.</param>
    /// <returns>A Vietnamese reply combining the first policy snippet, up to 5 lot price lines, and a closing note.</returns>
    public static string SafeReply(IEnumerable<JsonNode?> toolResults)
    {
        string? snippet = null;
        var seenLots = new HashSet<string>(StringComparer.Ordinal);
        var lotLines = new List<string>();

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (snippet is null
                        && obj["policies"] is JsonArray { Count: > 0 } policies
                        && policies[0] is JsonObject firstPolicy
                        && JsonString(firstPolicy["content"]) is { } content)
                    {
                        snippet = FirstTwoSentences(content);
                    }

                    if (lotLines.Count < 5)
                    {
                        if (JsonString(obj["lot_name"]) is { } lotName && JsonString(obj["estimated_amount"]) is { } amount)
                        {
                            var line = $"- {lotName}: ước tính {amount}";
                            if (seenLots.Add(line)) lotLines.Add(line);
                        }
                        else if (JsonString(obj["name"]) is { } name && JsonString(obj["hourly_rate"]) is { } hourly)
                        {
                            var overnight = JsonString(obj["overnight_rate"]) is { } night ? $", qua đêm {night}" : "";
                            var line = $"- {name}: {hourly}{overnight}";
                            if (seenLots.Add(line)) lotLines.Add(line);
                        }
                    }

                    foreach (var (_, child) in obj) Walk(child);
                    break;

                case JsonArray arr:
                    foreach (var item in arr) Walk(item);
                    break;
            }
        }

        foreach (var result in toolResults) Walk(result);

        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(snippet)) sections.Add(snippet);
        if (lotLines.Count > 0) sections.Add("Giá mình tra được:\n" + string.Join("\n", lotLines));
        sections.Add("Mức cụ thể tuỳ từng bãi, bạn xem bảng giá của bãi nhé.");
        return string.Join("\n\n", sections);
    }

    private static string? JsonString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string? FirstTwoSentences(string content)
    {
        var sentences = new List<string>(2);
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var parts = line.Split(". ");
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i].Trim();
                if (part.Length == 0) continue;
                sentences.Add(i < parts.Length - 1 ? part + "." : part);
                if (sentences.Count == 2) return string.Join(" ", sentences);
            }
        }

        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }
}
