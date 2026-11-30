using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// The /demo test page exists only in Development/Demo; Production must not expose the test page, the impersonation header or dev endpoints.
/// </summary>
public class DemoEnvironmentTests
{
    private sealed class Factory(string environment) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Disabled",
                ["Tts:Enabled"] = "false",
                ["SerpApi:ApiKey"] = "",
                ["LocalLlm:BaseUrl"] = "http://127.0.0.1:9/v1/",   // nothing listens here → status reports offline at once
                ["MockData:Seed"] = "42",
                ["Backend:AllowMockForTests"] = "true",
                ["Backend:Mode"] = "Mock"
            }));
        }
    }

    private static HttpClient Client(string environment) =>
        new Factory(environment).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Theory]
    [InlineData("Demo")]
    [InlineData("Development")]
    public async Task Demo_page_is_served_in_test_environments(string environment)
    {
        var client = Client(environment);

        var page = await client.GetAsync("/demo");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("smart-parking-theme", await page.Content.ReadAsStringAsync());   // same theme as the React web app

        var oldPage = await client.GetAsync("/dev/voice-test");
        Assert.Equal(HttpStatusCode.Redirect, oldPage.StatusCode);
        Assert.Equal("/demo", oldPage.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Production_hides_demo_page_and_dev_endpoints()
    {
        var client = Client("Production");

        foreach (var path in new[] { "/demo", "/demo/api/lots", "/demo/api/status", "/dev/voice-test", "/dev/mock-lots", "/dev/llm/spec" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Demo_hides_fine_tune_endpoints()
    {
        var client = Client("Demo");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/dev/llm/spec")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Demo_lists_hundreds_of_real_lots_across_cities()
    {
        var lots = await Client("Demo").GetFromJsonAsync<JsonElement[]>("/demo/api/lots");

        Assert.NotNull(lots);
        Assert.True(lots.Length >= 400, $"Only {lots.Length} lots");
        var cities = lots.Select(l => l.GetProperty("city").GetString()).Distinct().ToList();
        Assert.Contains("Hà Nội", cities);
        Assert.Contains("TP.HCM", cities);
        Assert.Contains("Đà Nẵng", cities);
        Assert.True(cities.Count >= 8, string.Join(", ", cities));
    }

    [Fact]
    public async Task Demo_status_reports_llm_offline_without_failing()
    {
        var status = await Client("Demo").GetFromJsonAsync<JsonElement>("/demo/api/status");

        Assert.Equal("Demo", status.GetProperty("environment").GetString());
        Assert.Equal("offline", status.GetProperty("llm").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Demo_user_data_is_available_only_for_seed_users()
    {
        var client = Client("Demo");

        var user = await client.GetFromJsonAsync<JsonElement>("/demo/api/users/user001");
        Assert.True(user.GetProperty("vehicles").GetArrayLength() > 0);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/demo/api/users/someone-else")).StatusCode);
    }
}
