using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

// Composition root: the ONLY place that wires Application to Infrastructure.
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// user-secrets load only in Development by default; a Demo run on a dev machine (dotnet run --launch-profile demo) needs the runner's keys too.
// Docker has no user-secrets → environment variables, as in Production.
if (builder.Environment.IsDemo())
{
    config.AddUserSecrets<Program>(optional: true);
    config.AddEnvironmentVariables().AddCommandLine(args);   // keep the standard precedence: env vars/args override user-secrets
}

builder.Services.Configure<AuthOptions>(config.GetSection(AuthOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(config.GetSection(RateLimitOptions.SectionName));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;   // keep Vietnamese readable
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new()
    {
        Title = "Smart Parking AI Assistant API",
        Version = "v1",
        Description = "Conversational & voice assistant: find/suggest lots, directions, policy Q&A, reservation/cancellation drafts. " +
                      "Frontend → Assistant (LLM function calling: self-hosted model) → Backend → Assistant → Frontend."
    });
});

// ── Auth: JWT issued by the Identity service (SRS 4.3): RS256 (public key) or HS256 (shared key – what the Backend does today).
//    The chat endpoint allows guests. ──
var jwt = config.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;   // keep the "sub" claim as is
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = !string.IsNullOrWhiteSpace(jwt.Issuer),
            ValidIssuer = jwt.Issuer,
            ValidateAudience = !string.IsNullOrWhiteSpace(jwt.Audience),
            ValidAudience = jwt.Audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = [string.IsNullOrWhiteSpace(jwt.PublicKeyPem) ? SecurityAlgorithms.HmacSha256 : SecurityAlgorithms.RsaSha256],
            IssuerSigningKey = CreateSigningKey(jwt),
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
builder.Services.AddSingleton<IUserAccessToken, HttpUserAccessToken>();

// ── CORS cho web React ──────────────────────────────────────────
var allowedOrigins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddPolicy("frontend", p => p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));

// ── Rate limit (SRS 4.3): 100 req/min per user, 10 req/min per anonymous IP ──
builder.Services.AddRateLimiter(o =>
{
    // The team uses only 400/401/403/404/500 for errors: a rate limit is a 400 told apart by errorCode RATE_LIMITED
    o.RejectionStatusCode = StatusCodes.Status400BadRequest;
    o.OnRejected = (ctx, ct) => new ValueTask(ctx.HttpContext.Response.WriteAsJsonAsync(
        ApiResponse<object>.Fail("Bạn gửi quá nhiều yêu cầu, vui lòng thử lại sau ít phút.", ErrorCodes.RateLimited), ct));

    o.AddPolicy(AssistantEndpoints.RateLimitPolicy, http =>
    {
        var limits = http.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        var userId = HttpCurrentUser.Resolve(http,
            http.RequestServices.GetRequiredService<IHostEnvironment>(),
            http.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value);

        var (key, permits) = userId is not null
            ? ($"user:{userId}", limits.AuthenticatedPermitPerMinute)
            : ($"ip:{http.Connection.RemoteIpAddress}", limits.AnonymousPermitPerMinute);

        if (userId is null)
            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });

        // Each turn can cost up to 6 LLM calls and several Backend calls: a daily cap stops one account from draining the shared quota
        // shortcut: in-memory counters reset on restart and are per instance; move to Redis when the assistant runs more than one instance
        return RateLimitPartition.Get(key, _ => RateLimiter.CreateChained(
            new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }),
            new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions { PermitLimit = limits.AuthenticatedPermitPerDay, Window = TimeSpan.FromDays(1), QueueLimit = 0 })));
    });

    // Replies are played once or twice each; this only stops a script from looping over /speech
    o.AddPolicy(AssistantEndpoints.SpeechRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        $"speech:{http.Connection.RemoteIpAddress}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// ── Client IP behind the Gateway ────────────────────────────────
// Every request arrives from the Gateway, so without this all guests share one rate limit bucket.
// X-Forwarded-For is trusted only from the configured proxy networks (plus loopback), so a direct caller cannot forge it.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    foreach (var network in config.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
        o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});

// ── Layers ──────────────────────────────────────────────────────
builder.Services.AddApplication(config);
builder.Services.AddInfrastructure(config);
builder.Services.AddHostedService<LlmWarmupHostedService>();

var app = builder.Build();

var llmChain = app.Services.GetRequiredService<IOptions<LlmOptions>>().Value.EffectiveProviders;
var localLlm = app.Services.GetRequiredService<IOptions<LocalLlmOptions>>().Value;
app.Logger.LogInformation("LLM providers (in priority order): {Providers}; self-hosted model: {Model} @ {BaseUrl}",
    string.Join(" → ", llmChain), localLlm.Model, localLlm.BaseUrl);
if (string.IsNullOrWhiteSpace(jwt.PublicKeyPem) && string.IsNullOrWhiteSpace(jwt.SigningKey))
    app.Logger.LogWarning("Neither Jwt:PublicKeyPem nor Jwt:SigningKey is configured → every request is treated as a guest (except the dev header in Development/Demo).");

app.UseForwardedHeaders();
app.UseApiExceptionHandler();

if (app.Environment.AllowsTestTools())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Smart Parking AI Assistant API v1");
        c.RoutePrefix = "swagger";
    });
}

app.UseHttpsRedirection();
app.UseCors("frontend");
app.UseAuthentication();
// Guests may chat, so a rejected token would silently turn a signed-in user into a guest: answer 401 instead,
// the frontend then refreshes the token and resends. Skipped when no key is configured (everyone is a guest).
if (!string.IsNullOrWhiteSpace(jwt.PublicKeyPem) || !string.IsNullOrWhiteSpace(jwt.SigningKey))
    app.Use(async (ctx, next) =>
    {
        if (ctx.User.Identity?.IsAuthenticated != true
            && ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("Phiên đăng nhập đã hết hạn, vui lòng đăng nhập lại.", ErrorCodes.SessionExpired));
            return;
        }
        await next();
    });
app.UseAuthorization();
app.UseRateLimiter();

app.MapAssistantEndpoints();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).WithTags("Health");

// Assistant test page (chat + voice + mock lot map) – Development and the Demo deployment. No static files in production.
if (app.Environment.AllowsTestTools())
{
    app.MapDemoEndpoints();
    if (app.Environment.IsDemo())
        app.Logger.LogInformation("Demo environment: test page at /demo (mock Backend, sample users selectable).");
}

if (app.Environment.IsDevelopment())
{
    // Serve the system prompt / tool schemas / real tool results to the fine-tune data generator.
    app.MapDevLlmEndpoints();

    // Inspect every mock lot in use (including generated ones) – handy when testing the assistant.
    app.MapGet("/dev/mock-lots", async (IParkingBackendClient backend, CancellationToken ct) =>
            Results.Ok((await backend.GetParkingLotsAsync(ct)).Select(l => new
            {
                l.Id, l.Name, l.Area, l.Address, l.Latitude, l.Longitude,
                l.AvailableSpots, l.TotalCapacity, l.HourlyRate, l.OvernightRate, l.OperatingHours, l.IsOpenNow,
                l.VehicleTypes, l.HasEvCharging, l.HasCoveredRoof, l.HasElevator, l.Phone, l.Rating, l.ReviewCount
            })))
        .ExcludeFromDescription();
}
app.MapGet("/", (IHostEnvironment env) => Results.Redirect(env.IsDemo() ? "/demo" : "/swagger")).ExcludeFromDescription();

app.Run();

static SecurityKey? CreateSigningKey(JwtOptions jwt)
{
    if (!string.IsNullOrWhiteSpace(jwt.PublicKeyPem))
    {
        var rsa = RSA.Create();
        rsa.ImportFromPem(jwt.PublicKeyPem);
        return new RsaSecurityKey(rsa);
    }
    if (string.IsNullOrWhiteSpace(jwt.SigningKey)) return null;
    var bytes = System.Text.Encoding.UTF8.GetBytes(jwt.SigningKey);
    if (bytes.Length < 32) throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes (HS256).");
    return new SymmetricSecurityKey(bytes);
}

/// <summary>Cho WebApplicationFactory trong IntegrationTests.</summary>
public partial class Program;
