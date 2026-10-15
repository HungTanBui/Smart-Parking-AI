using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Api.Endpoints;

/// <summary>
/// Assistant test page (/demo) and its supporting data – mapped only in Development/Demo (see <see cref="DemoEnvironment"/>).
/// Same origin as the API, so no CORS; the UI follows the React web app's design system (smart-parking-frontend).
/// Every endpoint here only READS mock data.
/// </summary>
public static class DemoEndpoints
{
    /// <summary>Sample users of the mock Backend (MockParkingSeed) – the test page lets testers pick one to try signed-in questions.</summary>
    private static readonly (string Id, string Label)[] DemoUsers =
    [
        ("user001", "2 xe (VinFast VF 8 điện, Toyota Vios), 1 xe đang đỗ, có lịch đặt chỗ"),
        ("user002", "1 xe (Mazda CX-5), 1 đặt chỗ đang chờ thanh toán"),
        ("user003", "SUV Mercedes GLC + xe van Ford Transit (bãi nào nhận van?)")
    ];

    public static IEndpointRouteBuilder MapDemoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/demo", async (IWebHostEnvironment env) =>
                Results.Content(await File.ReadAllTextAsync(Path.Combine(env.WebRootPath, "demo", "index.html")),
                    "text/html; charset=utf-8"))
            .ExcludeFromDescription();

        // Old path of the voice test page – /demo now covers everything it did.
        app.MapGet("/dev/voice-test", () => Results.Redirect("/demo")).ExcludeFromDescription();

        var api = app.MapGroup("/demo/api").ExcludeFromDescription();

        api.MapGet("/status", StatusAsync);

        // Every mock lot (fixed + generated from real places) for the map / list next to the chat.
        api.MapGet("/lots", async (IParkingBackendClient backend, CancellationToken ct) =>
            Results.Ok((await backend.GetParkingLotsAsync(ct)).Select(l => new
            {
                l.Id, l.Code, l.Name, l.Area, City = CityOf(l.Area), l.Address, l.Latitude, l.Longitude,
                l.AvailableSpots, l.TotalCapacity, l.HourlyRate, l.OvernightRate, l.OperatingHours, l.IsOpenNow,
                l.VehicleTypes, l.HasEvCharging, l.HasCoveredRoof, l.HasElevator, l.Phone, l.Rating, l.ReviewCount
            })));

        api.MapGet("/users", () => Results.Ok(DemoUsers.Select(u => new { id = u.Id, label = u.Label })));

        // Personal data of the sample user → testers know what to ask ("where is my car parked", "cancel reservation #2"…).
        api.MapGet("/users/{userId}", async (string userId, IParkingBackendClient backend, CancellationToken ct) =>
        {
            if (!DemoUsers.Any(u => u.Id == userId)) return Results.NotFound();
            return Results.Ok(new
            {
                vehicles = await backend.GetUserVehiclesAsync(userId, ct),
                sessions = await backend.GetActiveSessionsAsync(userId, ct),
                reservations = await backend.GetUserReservationsAsync(userId, ct)
            });
        });

        return app;
    }

    /// <summary>"TP.HCM – Quận 1" → "TP.HCM".</summary>
    private static string CityOf(string? area) =>
        string.IsNullOrWhiteSpace(area) ? "Khác" : area.Split(" – ", 2)[0].Trim();

    private static async Task<IResult> StatusAsync(
        ILlmHealthCheck llmHealth,
        LlmWarmupStatus warmup,
        IOptions<LlmOptions> llm,
        IOptions<TtsOptions> tts,
        ITextToSpeech speech,
        IDirectionsService directions,
        IConfiguration config,
        IHostEnvironment env,
        CancellationToken ct)
    {
        var health = await llmHealth.CheckAsync(ct);
        return Results.Ok(new
        {
            environment = env.EnvironmentName,
            llm = new { providers = llm.Value.EffectiveProviders, model = health.Model, state = health.State },
            warmup = new { state = warmup.State, completed = warmup.Completed, total = warmup.Total },
            tts = new { providers = tts.Value.EffectiveProviders, enabled = speech.IsConfigured },
            directions = directions.IsConfigured,
            mockSeed = config.GetValue<int?>("MockData:Seed")
        });
    }
}
