using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Knowledge;

public interface IPolicyRetriever
{
    IReadOnlyList<PolicyChunk> Search(string? topic, string? query, DateOnly today, int max = 3);
    bool HasCorpus { get; }
}

public sealed class PolicyRetriever(IReadOnlyList<PolicyChunk> chunks) : IPolicyRetriever
{
    private static readonly HashSet<string> Topics = ["reservation", "cancellation", "pricing", "grace_period", "overnight", "payment", "monthly_fee", "security", "privacy"];
    // Matched after diacritics are folded, so words like "cho" (= "chỗ", a slot) must stay searchable; the same goes for "ve" (vé), "the" (thẻ) and "bao" (bảo). "toi" stays a stopword: "tôi" (I) is far more common in questions than "tối" (night).
    private static readonly HashSet<string> Stopwords = ["la", "va", "cua", "co", "khong", "ko", "thi", "toi", "minh", "ban", "duoc", "nhu", "nao", "gi", "nhieu", "o", "a", "nhe", "vay", "de", "khi", "neu", "mot", "cac", "nhung", "voi", "tai", "den", "xe", "bi", "ai"];
    // Policy sections are short and all repeat their document title, so strong length normalisation lets one-line sections outrank the rule.
    private const double LengthNormalisation = 0.3;
    public PolicyRetriever() : this(PolicyCorpus.LoadEmbedded()) { }
    public bool HasCorpus => chunks.Count > 0;

    private static string[] Tokens(string? text) => Regex.Split(TextSearch.Fold(text), @"[^\p{L}\p{Nd}]+")
        .Where(t => t.Length >= 2 && !Stopwords.Contains(t)).ToArray();

    private static HashSet<string> Pairs(string? text)
    {
        var words = Regex.Split(TextSearch.Fold(text), @"[^\p{L}\p{Nd}]+").Where(w => w.Length > 0).ToArray();
        return words.Zip(words.Skip(1), (a, b) => $"{a} {b}").Where(p => !p.Split(' ').Any(Stopwords.Contains)).ToHashSet();
    }

    /// <summary>Sections of the newest version of each document already in force on <paramref name="today"/> (all lots).</summary>
    public IReadOnlyList<PolicyChunk> Current(DateOnly today)
    {
        var eligible = chunks.Where(c => c.EffectiveFrom <= today && string.IsNullOrEmpty(c.LotId)).ToArray();
        var versions = eligible.GroupBy(c => c.DocKey).ToDictionary(g => g.Key, g => g.Max(c => c.Version));
        return eligible.Where(c => c.Version == versions[c.DocKey]).ToArray();
    }

    public IReadOnlyList<PolicyChunk> Search(string? topic, string? query, DateOnly today, int max = 3)
    {
        var knownTopic = topic is not null && Topics.Contains(topic);
        var candidates = Current(today).Where(c => !knownTopic || c.Topic == topic).ToArray();
        if (candidates.Length == 0) return [];
        if (!knownTopic)
        {
            // Vietnamese syllables ("bai", "mo", "nhan") repeat across unrelated questions; without a topic from the
            // model, a section only counts when it shares a two-syllable word with the question ("hoan tien", "goi thang").
            var queryPairs = Pairs(query);
            // A one-word question ("VNPay") has no pair to check; keep plain ranking for it.
            if (Tokens(query).Length > 1)
                candidates = candidates.Where(c => Pairs($"{c.DocTitle} {c.Section} {c.Content}").Overlaps(queryPairs)).ToArray();
            if (candidates.Length == 0) return [];
        }
        var documents = candidates.Select(c => Tokens($"{c.DocTitle} {c.Section} {c.Content}")).ToArray();
        var terms = Tokens(query).Distinct().ToArray();
        var averageLength = documents.Average(d => d.Length);
        var scores = documents.Select(d => terms.Sum(term =>
        {
            var frequency = d.Count(t => t == term);
            if (frequency == 0) return 0d;
            var documentFrequency = documents.Count(doc => doc.Contains(term));
            var idf = Math.Log(1 + (documents.Length - documentFrequency + 0.5) / (documentFrequency + 0.5));
            return idf * frequency * 2.2 / (frequency + 1.2 * (1 - LengthNormalisation + LengthNormalisation * d.Length / averageLength));
        })).ToArray();
        var hits = candidates.Select((chunk, i) => (chunk, score: scores[i])).Where(x => x.score > 0)
            .OrderByDescending(x => x.score).Take(Math.Max(0, max)).Select(x => x.chunk).ToArray();
        return hits.Length > 0 ? hits : knownTopic && !scores.Any(s => s > 0) ? candidates : [];
    }
}
