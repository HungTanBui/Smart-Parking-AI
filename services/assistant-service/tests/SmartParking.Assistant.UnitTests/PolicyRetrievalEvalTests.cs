using System.Text.Json;
using SmartParking.Assistant.Application.Knowledge;
using Xunit.Abstractions;

namespace SmartParking.Assistant.UnitTests;

public class PolicyRetrievalEvalTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Offline_policy_search_meets_recall_rank_and_rejection_targets()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? path = null;
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "llm", "eval", "rag_eval_cases.json");
            if (directory.Name == "assistant-service" && File.Exists(candidate))
            {
                path = candidate;
                break;
            }
            directory = directory.Parent;
        }
        Assert.True(path is not null, "Could not find assistant-service/llm/eval/rag_eval_cases.json above AppContext.BaseDirectory.");
        var cases = JsonSerializer.Deserialize<EvalCase[]>(await File.ReadAllTextAsync(path!),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(26, cases.Length);
        Assert.Equal(26, cases.Select(c => c.Id).Distinct().Count());
        Assert.Equal(19, cases.Count(c => c.Expect is not null));
        Assert.Equal(8, cases.Count(c => c.Topic is not null));

        var corpus = PolicyCorpus.LoadEmbedded();
        Assert.Equal(9, cases.Where(c => c.Expect is not null)
            .Select(c => corpus.Single(chunk => chunk.DocKey == c.Expect!.DocKey && chunk.Section == c.Expect.Section).Topic)
            .Distinct().Count());

        var retriever = new PolicyRetriever();
        var today = new DateOnly(2026, 11, 19);
        var missed = new List<string>();
        var rejectedIncorrectly = new List<string>();
        var hits = 0;
        var reciprocalRankSum = 0d;
        foreach (var item in cases)
        {
            var results = retriever.Search(item.Topic, item.Question, today, max: 3).Take(3).ToArray();
            if (item.Expect is null)
            {
                if (results.Length > 0) rejectedIncorrectly.Add(item.Id);
                output.WriteLine($"{item.Id}: {(results.Length == 0 ? "correct rejection" : "false positive")}; {item.Question}");
            }
            else
            {
                var rank = Array.FindIndex(results, c => c.DocKey == item.Expect.DocKey && c.Section == item.Expect.Section) + 1;
                if (rank > 0)
                {
                    hits++;
                    reciprocalRankSum += 1d / rank;
                }
                else missed.Add(item.Id);
                output.WriteLine($"{item.Id}: rank={rank}; {item.Question}");
            }
            output.WriteLine($"  Returned: {string.Join(" | ", results.Select(c => $"{c.DocKey} / {c.Section}"))}");
        }

        var expectedCount = cases.Count(c => c.Expect is not null);
        var recall = (double)hits / expectedCount;
        var mrr = reciprocalRankSum / expectedCount;
        var failure = $"Missed expected case ids: {string.Join(", ", missed)}; out-of-corpus false-positive case ids: {string.Join(", ", rejectedIncorrectly)}";
        output.WriteLine($"Recall@3: {recall:F4} ({hits}/{expectedCount}); MRR: {mrr:F4}; correct out-of-corpus: {cases.Count(c => c.Expect is null) - rejectedIncorrectly.Count}/{cases.Count(c => c.Expect is null)}");
        output.WriteLine(failure);
        // This is the DEV set: the retriever gate and two corpus phrases were tuned on it, so its numbers are optimistic.
        // The blind held-out numbers are in Held_out_questions_written_without_the_corpus.
        // shortcut: lexical search cannot tell "nhân viên trông xe" (a job question) from staff mentions in policies,
        // so one out-of-corpus slip is tolerated; tighten to 0 once dense embeddings are added (plan step 5).
        Assert.True(recall >= 0.90 && mrr >= 0.80 && rejectedIncorrectly.Count <= 1,
            $"Recall@3={recall:F4} (target >= 0.90), MRR={mrr:F4} (target >= 0.80), out-of-corpus slips <= 1. {failure}");
    }

    // Written by a model that saw only the topic names, never the corpus or the dev set, so these numbers estimate
    // how the search generalises. No threshold on purpose: tuning to pass it would leak it into the dev set.
    [Fact]
    public async Task Held_out_questions_written_without_the_corpus()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "llm", "eval", "rag_eval_heldout.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var cases = JsonSerializer.Deserialize<HeldOutCase[]>(
            await File.ReadAllTextAsync(Path.Combine(directory.FullName, "llm", "eval", "rag_eval_heldout.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(10, cases.Length);

        var retriever = new PolicyRetriever();
        var inScope = cases.Where(c => c.ExpectTopic is not null).ToArray();
        var outOfScope = cases.Where(c => c.ExpectTopic is null).ToArray();
        var found = inScope.Count(c => retriever.Search(null, c.Question, Today).Any(h => h.Topic == c.ExpectTopic));
        var rejected = outOfScope.Count(c => retriever.Search(null, c.Question, Today).Count == 0);
        foreach (var c in cases)
            output.WriteLine($"{c.Id}: {string.Join(" | ", retriever.Search(null, c.Question, Today).Select(h => $"{h.Topic} / {h.Section}"))}");
        output.WriteLine($"Held-out: topic found in top 3 for {found}/{inScope.Length}; out-of-scope rejected {rejected}/{outOfScope.Length}");
    }

    private static readonly DateOnly Today = new(2026, 11, 19);

    private sealed record HeldOutCase(string Id, string Question, string? ExpectTopic);

    private sealed record EvalCase(string Id, string Question, string? Topic, ExpectedChunk? Expect);
    private sealed record ExpectedChunk(string DocKey, string Section);
}
