using System.Text.RegularExpressions;
using System.Text.Json;
using System.Reflection;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Application.Knowledge;

namespace SmartParking.Assistant.UnitTests;

public class PolicyRetrieverTests
{
    private static readonly DateOnly Today = new(2026, 11, 18);
    private readonly PolicyRetriever retriever = new();

    [Fact]
    public void Corpus_has_all_topics_and_safe_text()
    {
        var chunks = PolicyCorpus.LoadEmbedded();
        Assert.Equal(9, chunks.Select(c => c.DocKey).Distinct().Count());
        Assert.Equal(new[] { "cancellation", "grace_period", "monthly_fee", "overnight", "payment", "pricing", "privacy", "reservation", "security" }, chunks.Select(c => c.Topic).Distinct().Order().ToArray());
        Assert.All(chunks, c => Assert.DoesNotMatch(new Regex(@"\b[a-z]+(_[a-z]+)+\b"), $"{c.DocTitle} {c.Section} {c.Content}"));
    }

    [Fact]
    public void Searches_relevant_sections_and_rejects_unknown_question()
    {
        Assert.Equal("cancellation", retriever.Search(null, "huy cho co hoan tien ko", Today)[0].Topic);
        Assert.Contains(retriever.Search("cancellation", "nếu tôi không đi nữa và huỷ thì có lấy lại tiền được không", Today), c => c.Content.Contains("100%"));
        Assert.Contains(retriever.Search("reservation", "giữ chỗ bao lâu", Today), c => c.Content.Contains("15 phút"));
        Assert.Empty(retriever.Search(null, "xe tôi bị trầy xước ai bồi thường", Today));
    }

    [Theory]
    [InlineData("chính sách của spacein")]
    [InlineData("các chính sách")]
    [InlineData("quy định chung")]
    public void General_policy_question_returns_one_section_per_document(string question)
    {
        var hits = retriever.Search(null, question, Today);
        Assert.Equal(9, hits.Count);
        Assert.Equal(9, hits.Select(h => h.DocKey).Distinct().Count());
    }

    [Fact]
    public void Late_arrival_returns_the_confirmed_reservation_end_time_rule()
    {
        var top = retriever.Search(null, "đến trễ bao lâu thì bị mất chỗ đã đặt", Today)[0];

        Assert.Equal("policy.reservation", top.DocKey);
        Assert.Contains("giờ kết thúc ghi trên đơn", top.Content);
    }

    [Fact]
    public void Topic_fallback_returns_every_section()
    {
        Assert.Equal(PolicyCorpus.LoadEmbedded().Where(c => c.Topic == "privacy"), retriever.Search("privacy", "xyzzy", Today));
    }

    [Fact]
    public void Latest_effective_version_wins()
    {
        static string Doc(int version, string date) => $"---\ndocKey: test\ntopic: reservation\ntitle: Title\nversion: {version}\neffectiveFrom: {date}\nlotId:\nsource: test\n---\n## Section\nversion {version}";
        var chunks = PolicyCorpus.Parse(Doc(1, "2020-01-01")).Concat(PolicyCorpus.Parse(Doc(2, "2021-01-01"))).Concat(PolicyCorpus.Parse(Doc(3, "2099-01-01"))).ToArray();
        Assert.Equal(2, Assert.Single(new PolicyRetriever(chunks).Search("reservation", "xyzzy", Today)).Version);
    }
    [Fact]
    public async Task Tool_uses_corpus_or_falls_back_to_backend()
    {
        var backend = DispatchProxy.Create<IParkingBackendClient, PolicyBackend>();
        var stub = (PolicyBackend)backend;
        var context = new ToolContext { ConversationId = "test", Now = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero), PendingActionTtl = TimeSpan.FromMinutes(1), UserMessage = "giữ chỗ bao lâu" };
        var args = new ToolArguments(null);
        var result = await new GetParkingPoliciesTool(backend, retriever).InvokeAsync(args, context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.NotEmpty(JsonSerializer.SerializeToElement(result.Data).GetProperty("policies").EnumerateArray());
        Assert.False(stub.Called);
        stub.AllowCall = true;
        result = await new GetParkingPoliciesTool(backend, new PolicyRetriever([])).InvokeAsync(args, context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(stub.Called);
    }

    [Theory]
    [InlineData("xe tôi bị trầy xước ai bồi thường", null)]
    [InlineData("xe tôi bị trầy xước ai bồi thường", "refund")]
    [InlineData(null, null)]
    public async Task Tool_returns_policy_not_found_when_nothing_matches_and_no_known_topic(string? message, string? topic)
    {
        var backend = DispatchProxy.Create<IParkingBackendClient, PolicyBackend>();
        var context = new ToolContext { ConversationId = "test", Now = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero), PendingActionTtl = TimeSpan.FromMinutes(1), UserMessage = message };
        var raw = topic is null ? null : new System.Text.Json.Nodes.JsonObject { ["topic"] = topic };

        var result = await new GetParkingPoliciesTool(backend, retriever).InvokeAsync(new ToolArguments(raw), context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("POLICY_NOT_FOUND", result.ErrorCode);
        Assert.Equal("escalate_to_human", result.NextStep);
        Assert.False(((PolicyBackend)backend).Called);
    }

    [Fact]
    public void Known_topic_with_null_query_returns_every_chunk_of_that_topic()
    {
        var hits = retriever.Search("cancellation", null, Today, max: 3);
        Assert.True(hits.Count > 3);
        Assert.All(hits, h => Assert.Equal("cancellation", h.Topic));
    }

    [Theory]
    [InlineData("huỷ đặt chỗ thì có được hoàn tiền không", null, "Lượt đặt đã thanh toán")]
    [InlineData("huỷ đặt chỗ thì có được hoàn tiền không", "cancellation", "Lượt đặt đã thanh toán")]
    [InlineData("huỷ đặt chỗ có hoàn tiền không", null, "Lượt đặt đã thanh toán")]
    [InlineData("huỷ đặt chỗ có hoàn tiền không", "cancellation", "Lượt đặt đã thanh toán")]
    [InlineData("được đến sớm bao nhiêu phút trước giờ đặt", null, "Vào bãi")]
    [InlineData("được đến sớm bao nhiêu phút trước giờ đặt", "reservation", "Vào bãi")]
    public void Rule_section_outranks_short_sections_that_share_the_title(string query, string? topic, string expectedSection)
    {
        Assert.Equal(expectedSection, retriever.Search(topic, query, Today)[0].Section);
    }

    public class PolicyBackend : DispatchProxy
    {
        public bool AllowCall { get; set; }
        public bool Called { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (!AllowCall || method?.Name != nameof(IParkingBackendClient.GetPoliciesAsync)) throw new InvalidOperationException();
            Called = true;
            return Task.FromResult<IReadOnlyList<PolicyInfo>>([new PolicyInfo("reservation", "title", "content")]);
        }
    }}
