using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Speech;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Speech;
using SmartParking.Assistant.Infrastructure.Configuration;
using SmartParking.Assistant.Infrastructure.Speech;

namespace SmartParking.Assistant.UnitTests;

public class TtsRouterTests
{
    [Fact]
    public async Task Falls_back_to_next_provider_when_first_fails()
    {
        var azure = new FakeTts("Azure", error: new TtsUnavailableException("429"));
        var piper = new FakeTts("Piper");

        using var stream = await Router(["Azure", "Piper"], azure, piper).OpenAsync("xin chào", CancellationToken.None);

        Assert.Equal("Piper:fake", stream.Model);
        Assert.Equal(1, azure.Calls);
    }

    [Fact]
    public async Task Skips_providers_without_key()
    {
        var azure = new FakeTts("Azure", configured: false);
        var piper = new FakeTts("Piper");

        using var stream = await Router(["Azure", "Piper"], azure, piper).OpenAsync("xin chào", CancellationToken.None);

        Assert.Equal(0, azure.Calls);
        Assert.Equal("Piper:fake", stream.Model);
    }

    [Fact]
    public void Not_configured_when_disabled_or_no_provider_has_key()
    {
        Assert.False(Router(["Azure"], new FakeTts("Azure", configured: false)).IsConfigured);
        Assert.False(Router(["Azure"], enabled: false, new FakeTts("Azure")).IsConfigured);
        Assert.True(Router(["Azure"], new FakeTts("Azure")).IsConfigured);
    }

    [Fact]
    public async Task Throws_when_every_provider_fails()
    {
        await Assert.ThrowsAsync<TtsUnavailableException>(() =>
            Router(["Azure", "Piper"], new FakeTts("Azure", error: new("401")), new FakeTts("Piper", error: new("429")))
                .OpenAsync("xin chào", CancellationToken.None));
    }

    [Fact]
    public void Default_chain_is_azure_then_self_hosted_piper()
    {
        Assert.Equal(["Azure", "Piper"], new TtsOptions().EffectiveProviders);
    }

    private static TtsRouter Router(List<string> chain, params ITextToSpeechProvider[] providers) =>
        Router(chain, true, providers);

    private static TtsRouter Router(List<string> chain, bool enabled, params ITextToSpeechProvider[] providers) =>
        new(providers, Options.Create(new TtsOptions { Providers = chain, Enabled = enabled }), NullLogger<TtsRouter>.Instance);

    private sealed class FakeTts(string name, TtsUnavailableException? error = null, bool configured = true) : ITextToSpeechProvider
    {
        public int Calls { get; private set; }
        public string Name => name;
        public bool IsConfigured => configured;

        public Task<ISpeechStream> OpenAsync(string text, CancellationToken ct)
        {
            Calls++;
            return error is null ? Task.FromResult<ISpeechStream>(new FakeStream($"{name}:fake")) : Task.FromException<ISpeechStream>(error);
        }
    }

    private sealed class FakeStream(string model) : ISpeechStream
    {
        public string Model => model;

        public async IAsyncEnumerable<byte[]> ReadChunksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return [0, 0];
        }

        public void Dispose() { }
    }
}

public class AzureTtsClientTests
{
    [Fact]
    public async Task Sends_escaped_ssml_with_key_voice_and_pcm_format()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) });

        using var stream = await Client(handler).OpenAsync("Phí <30 nghìn> & giữ chỗ 15 phút", CancellationToken.None);

        var request = handler.Requests.Single();
        Assert.Equal("https://southeastasia.tts.speech.microsoft.com/cognitiveservices/v1", request.Uri);
        Assert.Equal("test-key", request.Headers["Ocp-Apim-Subscription-Key"]);
        Assert.Equal(AzureTtsClient.OutputFormat, request.Headers["X-Microsoft-OutputFormat"]);
        Assert.Contains("<voice name=\"vi-VN-HoaiMyNeural\">", request.Body);
        Assert.Contains("Phí &lt;30 nghìn&gt; &amp; giữ chỗ 15 phút", request.Body);
        Assert.Equal("azure:vi-VN-HoaiMyNeural", stream.Model);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "key")]
    [InlineData(HttpStatusCode.TooManyRequests, "quota")]
    public async Task Http_errors_become_tts_unavailable(HttpStatusCode status, string messagePart)
    {
        var client = Client(new FakeHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("err") }));

        var ex = await Assert.ThrowsAsync<TtsUnavailableException>(() => client.OpenAsync("xin chào", CancellationToken.None));
        Assert.Contains(messagePart, ex.Message);
    }

    [Fact]
    public void Not_configured_without_key()
    {
        var client = new AzureTtsClient(new HttpClient(), Options.Create(new AzureSpeechOptions()), NullLogger<AzureTtsClient>.Instance);
        Assert.False(client.IsConfigured);
    }

    [Fact]
    public async Task Chunks_always_contain_whole_16_bit_samples()
    {
        // The network delivers 3-byte (odd) pieces → every emitted chunk must still have an even byte count, in order.
        var audio = Enumerable.Range(0, 1001).Select(i => (byte)i).ToArray();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TrickleStream(audio, 3)) };
        using var stream = new AzureSpeechStream("azure:test", new HttpRequestMessage(), response);

        var received = new List<byte>();
        await foreach (var chunk in stream.ReadChunksAsync(CancellationToken.None))
        {
            Assert.True(chunk.Length % 2 == 0);
            received.AddRange(chunk);
        }

        Assert.Equal(audio[..1000], received.ToArray());   // the last odd byte (half a sample) is dropped
    }

    private static AzureTtsClient Client(HttpMessageHandler handler) =>
        new(new HttpClient(handler),
            Options.Create(new AzureSpeechOptions { Key = "test-key", Region = "southeastasia" }),
            NullLogger<AzureTtsClient>.Instance);

    private sealed record CapturedRequest(string Uri, Dictionary<string, string> Headers, string Body);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new CapturedRequest(
                request.RequestUri!.ToString(),
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return respond(request);
        }
    }

    /// <summary>A stream returning at most <paramref name="step"/> bytes per read – simulates chunked audio over the network.</summary>
    private sealed class TrickleStream(byte[] data, int step) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(step, buffer.Length)], ct);
    }
}

public class PiperTtsClientTests
{
    [Fact]
    public async Task Converts_piper_wav_to_24khz_pcm_stream()
    {
        string? body = null;
        var wav = Wav(sampleRate: 22050, samples: 2205);   // 0,1 s
        var handler = new LambdaHandler(async request =>
        {
            Assert.Equal("http://localhost:5002/synthesize", request.RequestUri!.ToString());
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(wav) };
        });

        using var stream = await Client(handler).OpenAsync("Bãi An Khang còn chỗ", CancellationToken.None);
        var pcm = new List<byte>();
        await foreach (var chunk in stream.ReadChunksAsync(CancellationToken.None)) pcm.AddRange(chunk);

        Assert.Equal("piper:vi_VN-vais1000-medium", stream.Model);
        Assert.Equal(2400 * 2, pcm.Count);                  // 0.1 s at 24 kHz, 16-bit
        var json = System.Text.Json.Nodes.JsonNode.Parse(body!)!;
        Assert.Equal("Bãi An Khang còn chỗ", json["text"]!.GetValue<string>());
        Assert.Equal("vi_VN-vais1000-medium", json["voice"]!.GetValue<string>());
    }

    [Fact]
    public async Task Piper_not_running_becomes_tts_unavailable()
    {
        var client = Client(new LambdaHandler(_ => throw new HttpRequestException("connection refused")));

        var ex = await Assert.ThrowsAsync<TtsUnavailableException>(() => client.OpenAsync("xin chào", CancellationToken.None));
        Assert.Contains("not running", ex.Message);
    }

    [Fact]
    public void Rejects_non_pcm16_mono_wav()
    {
        var stereo = Wav(sampleRate: 22050, samples: 10, channels: 2);
        Assert.Throws<InvalidDataException>(() => WavPcm.ToSpeechFormat(stereo));
        Assert.Throws<InvalidDataException>(() => WavPcm.ToSpeechFormat([1, 2, 3]));
    }

    [Fact]
    public void Resample_keeps_constant_signal()
    {
        var pcm = new byte[200];
        for (var i = 0; i < pcm.Length; i += 2) BitConverter.GetBytes((short)1234).CopyTo(pcm, i);

        var output = WavPcm.Resample(pcm, 22050, 24000);

        Assert.Equal(108 * 2, output.Length);
        for (var i = 0; i < output.Length; i += 2) Assert.Equal(1234, BitConverter.ToInt16(output, i));
    }

    private static byte[] Wav(int sampleRate, int samples, short channels = 1)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        var data = samples * 2 * channels;
        w.Write("RIFF"u8); w.Write(36 + data); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write(channels); w.Write(sampleRate);
        w.Write(sampleRate * 2 * channels); w.Write((short)(2 * channels)); w.Write((short)16);
        w.Write("data"u8); w.Write(data); w.Write(new byte[data]);
        return ms.ToArray();
    }

    private static PiperTtsClient Client(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5002/") }, Options.Create(new PiperOptions()));

    private sealed class LambdaHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request);
    }
}

public class VietnameseNumbersTests
{
    [Theory]
    [InlineData(0, "không")]
    [InlineData(10, "mười")]
    [InlineData(15, "mười lăm")]
    [InlineData(21, "hai mươi mốt")]
    [InlineData(24, "hai mươi tư")]
    [InlineData(25, "hai mươi lăm")]
    [InlineData(105, "một trăm linh năm")]
    [InlineData(110, "một trăm mười")]
    [InlineData(1005, "một nghìn không trăm linh năm")]
    [InlineData(15000, "mười lăm nghìn")]
    [InlineData(1500000, "một triệu năm trăm nghìn")]
    public void Reads_integers(long n, string expected) =>
        Assert.Equal(expected, VietnameseNumbers.ReadInteger(n));

    [Theory]
    [InlineData("giữ chỗ trong 15 phút.", "giữ chỗ trong mười lăm phút.")]
    [InlineData("phí 15.000đ một giờ", "phí mười lăm nghìn đồng một giờ")]
    [InlineData("xe 51K-123.45 của bạn", "xe năm một ca một hai ba bốn năm của bạn")]
    [InlineData("lúc 8:00 sáng mai", "lúc tám giờ sáng mai")]
    [InlineData("lúc 7h30 tối", "lúc bảy giờ ba mươi phút tối")]
    [InlineData("còn 12 chỗ, cách 1,5 km", "còn mười hai chỗ, cách một phẩy năm km")]
    [InlineData("gọi 0908491727", "gọi không chín không tám bốn chín một bảy hai bảy")]
    [InlineData("Đường Võ Văn Ngân, không có số", "Đường Võ Văn Ngân, không có số")]
    public void Spells_numbers_in_replies(string text, string expected) =>
        Assert.Equal(expected, VietnameseNumbers.Spell(text));
}
