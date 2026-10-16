using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Infrastructure;
using SmartParking.Assistant.Infrastructure.Backend.Http;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Backend:Mode = Hybrid – real Backend (API Gateway) for "my vehicles", mock for what the Backend doesn't have yet.</summary>
public class HybridBackendTests
{
    private static readonly MockParkingBackendClient Mock =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private sealed class FakeToken(string? value) : IUserAccessToken
    {
        public string? Current => value;
    }

    private sealed class FakeBackend(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://gateway.test/") };
    }

    private const string TwoVehicles = """
        [
          {"vehicleId":"V1","licensePlate":"51K-123.45","engineType":"ev","vehicleBrand":"VinFast","vehicleModel":"VF8","vehicleColor":"Trắng","isActive":true},
          {"vehicleId":"V2","licensePlate":"30A-999.99","engineType":"gas/oil","vehicleBrand":null,"vehicleModel":null,"vehicleColor":null,"isActive":true},
          {"vehicleId":"V3","licensePlate":"59X-000.00","engineType":"gas/oil","isActive":false}
        ]
        """;

    [Fact]
    public async Task Signed_in_user_gets_their_vehicles_from_the_backend_with_their_token()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, TwoVehicles);
        var client = new HybridParkingBackendClient(Mock, new Factory(backend), new FakeToken("jwt-abc"));

        // Act
        var vehicles = await client.GetUserVehiclesAsync("b2c1e0f4-guid", CancellationToken.None);

        // Assert
        var request = Assert.Single(backend.Requests);
        Assert.Equal("http://gateway.test/api/user/vehicle/my-vehicles", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("jwt-abc", request.Headers.Authorization.Parameter);
        Assert.Equal(["51K-123.45", "30A-999.99"], vehicles.Select(v => v.PlateNumber));   // inactive one dropped
        Assert.True(vehicles[0].IsElectric);
        Assert.Equal("VinFast", vehicles[0].Brand);
        Assert.False(vehicles[1].IsElectric);
        Assert.Equal("", vehicles[1].Brand);
    }

    [Fact]
    public async Task Demo_user_without_a_token_keeps_the_mock_vehicles()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, "[]");
        var client = new HybridParkingBackendClient(Mock, new Factory(backend), new FakeToken(null));

        // Act
        var vehicles = await client.GetUserVehiclesAsync("user001", CancellationToken.None);

        // Assert
        Assert.Empty(backend.Requests);
        Assert.Equal(await Mock.GetUserVehiclesAsync("user001", CancellationToken.None), vehicles);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task A_backend_failure_is_reported_not_replaced_by_mock_data(HttpStatusCode status)
    {
        // Arrange
        var client = new HybridParkingBackendClient(Mock, new Factory(new FakeBackend(status, "{}")), new FakeToken("jwt-abc"));

        // Act
        var call = () => client.GetUserVehiclesAsync("b2c1e0f4-guid", CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<HttpRequestException>(call);
    }

    [Fact]
    public async Task What_the_backend_does_not_have_yet_comes_from_the_mock()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, "[]");
        var client = new HybridParkingBackendClient(Mock, new Factory(backend), new FakeToken("jwt-abc"));

        // Act
        var lots = await client.GetParkingLotsAsync(CancellationToken.None);
        var policies = await client.GetPoliciesAsync(CancellationToken.None);

        // Assert
        Assert.Equal((await Mock.GetParkingLotsAsync(CancellationToken.None)).Count, lots.Count);
        Assert.NotEmpty(policies);
        Assert.Empty(backend.Requests);
    }

    [Theory]
    [InlineData(null, typeof(HybridParkingBackendClient))]   // default
    [InlineData("Hybrid", typeof(HybridParkingBackendClient))]
    [InlineData("mock", typeof(MockParkingBackendClient))]
    public void Backend_mode_picks_the_implementation(string? mode, Type expected)
    {
        // Arrange
        var settings = new Dictionary<string, string?> { ["MockData:Seed"] = "42" };
        if (mode is not null) settings["Backend:Mode"] = mode;
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IUserAccessToken>(new FakeToken(null))
            .AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        // Act
        var backend = services.BuildServiceProvider().GetRequiredService<IParkingBackendClient>();

        // Assert
        Assert.IsType(expected, backend);
    }
}
