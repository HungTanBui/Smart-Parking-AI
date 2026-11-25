using System.Globalization;

namespace SmartParking.Assistant.Application.Knowledge;

public sealed record PolicyChunk(string DocKey, string Topic, string DocTitle, string Section, string Content, int Version, DateOnly EffectiveFrom, string? LotId);

public static class PolicyCorpus
{
    public static IReadOnlyList<PolicyChunk> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "---") return [];
        var end = Array.FindIndex(lines, 1, line => line.Trim() == "---");
        if (end < 0) return [];
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < end; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0 || !fields.TryAdd(lines[i][..colon].Trim(), lines[i][(colon + 1)..].Trim())) return [];
        }
        if (!fields.TryGetValue("docKey", out var key) || string.IsNullOrWhiteSpace(key)
            || !fields.TryGetValue("topic", out var topic) || string.IsNullOrWhiteSpace(topic)
            || !fields.TryGetValue("title", out var title) || string.IsNullOrWhiteSpace(title)
            || !fields.TryGetValue("version", out var v) || !int.TryParse(v, out var version) || version < 1
            || !fields.TryGetValue("effectiveFrom", out var date) || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var effective)
            || !fields.TryGetValue("lotId", out var lotId) || !fields.TryGetValue("source", out var source) || string.IsNullOrWhiteSpace(source)) return [];
        var chunks = new List<PolicyChunk>();
        for (var i = end + 1; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("## ", StringComparison.Ordinal)) continue;
            var section = lines[i][3..].Trim();
            var start = ++i;
            while (i < lines.Length && !lines[i].StartsWith("## ", StringComparison.Ordinal)) i++;
            chunks.Add(new(key, topic, title, section, string.Join("\n", lines[start..i]).Trim(), version, effective, string.IsNullOrEmpty(lotId) ? null : lotId));
            i--;
        }
        return chunks;
    }

    public static IReadOnlyList<PolicyChunk> LoadEmbedded()
    {
        var assembly = typeof(PolicyCorpus).Assembly;
        var chunks = new List<PolicyChunk>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Policies.", StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream);
            chunks.AddRange(Parse(reader.ReadToEnd()));
        }
        return chunks;
    }
}
