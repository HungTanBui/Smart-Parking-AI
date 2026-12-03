using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Directions;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure;
using SmartParking.Assistant.Infrastructure.Directions;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Hybrid mode without a SerpApi key: travel time and distance come from the Parking service (POST /api/v1/navigation/eta).</summary>
public class BackendDirectionsTests
{
    private static readonly GeoPoint BenThanh = new(10.7725, 106.6980), NguyenHue = new(10.774364, 106.70395);

    private sealed class FakeBackend(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public JsonNode? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://gateway.test/") };
    }

    private sealed class FakeToken : IUserAccessToken
    {
        public string? Current => null;
    }

    private static string Eta(bool fallback, string traffic = "null") => $$$"""
        {"success":true,"data":{"originAddress":"","destinationAddress":"","distance":{"meters":1850,"text":"1,9 km"},
         "duration":{"seconds":420,"text":"7 phút"},"durationInTraffic":{{{traffic}}},"travelMode":"driving","status":"OK",
         "isFallback":{{{(fallback ? "true" : "false")}}}}}
        """;

    [Fact]
    public async Task Travel_time_comes_from_the_backend_eta_with_traffic_when_it_has_it()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, Eta(fallback: false, traffic: """{"seconds":600,"text":"10 phút"}"""));
        var client = new BackendDirectionsClient(new Factory(backend));

        // Act
        var result = await client.GetDirectionsAsync(BenThanh, NguyenHue, TravelMode.TwoWheeler, CancellationToken.None);

        // Assert
        Assert.Equal("/api/v1/navigation/eta", backend.Path);
        Assert.Equal("motorcycle", (string?)backend.Body!["mode"]);
        Assert.Equal(NguyenHue.Latitude, (double)backend.Body["destinationLatitude"]!);
        var route = Assert.Single(result.Routes);
        Assert.Equal((600, 1850), (route.DurationSeconds, route.DistanceMeters));
        Assert.Equal("", route.Via);
        Assert.StartsWith("Goong Maps", result.Source);
    }

    [Fact]
    public async Task A_backend_estimate_is_labelled_as_an_estimate()
    {
        // Arrange
        var client = new BackendDirectionsClient(new Factory(new FakeBackend(HttpStatusCode.OK, Eta(fallback: true))));

        // Act
        var result = await client.GetDirectionsAsync(BenThanh, NguyenHue, TravelMode.Driving, CancellationToken.None);

        // Assert
        Assert.Equal(420, result.Routes[0].DurationSeconds);
        Assert.Contains("ước tính", result.Source);
        Assert.Contains(result.Routes[0].Notes, n => n.Contains("không tính kẹt xe"));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"success":false,"data":null}""")]
    public async Task A_backend_failure_means_no_route_not_made_up_figures(HttpStatusCode status, string body)
    {
        // Arrange
        var client = new BackendDirectionsClient(new Factory(new FakeBackend(status, body)));

        // Act
        var call = () => client.GetDirectionsAsync(BenThanh, NguyenHue, TravelMode.Driving, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DirectionsUnavailableException>(call);
    }

    [Theory]
    [InlineData("walking", "đi xe máy tới bãi Thảo Điền bao xa", "walking")]   // the model's argument wins
    [InlineData(null, "Đi XE MÁY tới bãi Thảo Điền bao xa?", "two_wheeler")]
    [InlineData(null, "đi bộ tới bãi Nguyễn Huệ mất bao lâu", "walking")]
    [InlineData(null, "đi xe buýt tới đó bao lâu", "transit")]
    [InlineData("plane", "tới bãi Nguyễn Huệ mất bao lâu", "driving")]
    public void The_travel_mode_falls_back_to_the_users_words(string? argument, string message, string expected) =>
        Assert.Equal(expected, SmartParking.Assistant.Application.Tools.Directions.TravelModes.Resolve(argument, message));

    [Theory]
    [InlineData(null, false, typeof(BackendDirectionsClient))]   // default Hybrid, no SerpApi key
    [InlineData("Mock", true, typeof(EstimatedDirectionsClient))]   // Demo / eval
    [InlineData("Mock", false, typeof(SerpApiDirectionsClient))]   // no provider → get_directions hidden
    public void Without_a_serpapi_key_the_backend_mode_picks_the_directions_provider(string? mode, bool estimate, Type expected)
    {
        // Arrange
        var settings = new Dictionary<string, string?> { ["MockData:EstimateDirections"] = estimate.ToString() };
        if (mode is not null) (settings["Backend:Mode"], settings["Backend:AllowMockForTests"]) = (mode, "true");
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IUserAccessToken>(new FakeToken())
            .AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        // Act
        var directions = services.BuildServiceProvider().GetRequiredService<IDirectionsService>();

        // Assert
        Assert.IsType(expected, directions);
    }
}
