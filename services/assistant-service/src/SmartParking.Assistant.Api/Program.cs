using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

// Composition root: nơi DUY NHẤT ghép Application với Infrastructure.
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.Configure<AuthOptions>(config.GetSection(AuthOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(config.GetSection(RateLimitOptions.SectionName));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;   // giữ tiếng Việt dễ đọc
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new()
    {
        Title = "Smart Parking AI Assistant API",
        Version = "v1",
        Description = "Trợ lý hội thoại & giọng nói: tìm/gợi ý bãi, chỉ đường, hỏi đáp chính sách, soạn bản nháp đặt/huỷ chỗ. " +
                      "Frontend → Assistant (LLM function calling: model tự host hoặc Gemini) → Backend → Assistant → Frontend."
    });
});

// ── Auth: JWT RS256 do Backend cấp (SRS 4.3). Endpoint chat cho phép khách vãng lai. ──
var jwt = config.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;   // giữ nguyên claim "sub"
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = !string.IsNullOrWhiteSpace(jwt.Issuer),
            ValidIssuer = jwt.Issuer,
            ValidateAudience = !string.IsNullOrWhiteSpace(jwt.Audience),
            ValidAudience = jwt.Audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IssuerSigningKey = CreateRsaKey(jwt.PublicKeyPem)
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();

// ── CORS cho web React ──────────────────────────────────────────
var allowedOrigins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddPolicy("frontend", p => p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));

// ── Rate limit (SRS 4.3): 100 req/phút/user, 10 req/phút/IP chưa đăng nhập ──
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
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

        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

// ── Các layer ───────────────────────────────────────────────────
builder.Services.AddApplication(config);
builder.Services.AddInfrastructure(config);

var app = builder.Build();

var llmChain = app.Services.GetRequiredService<IOptions<LlmOptions>>().Value.EffectiveProviders;
var localLlm = app.Services.GetRequiredService<IOptions<LocalLlmOptions>>().Value;
app.Logger.LogInformation("LLM providers (theo thứ tự ưu tiên): {Providers}; model tự host: {Model} @ {BaseUrl}",
    string.Join(" → ", llmChain), localLlm.Model, localLlm.BaseUrl);
if (llmChain.Contains("Gemini", StringComparer.OrdinalIgnoreCase)
    && string.IsNullOrWhiteSpace(app.Services.GetRequiredService<IOptions<GeminiOptions>>().Value.ApiKey))
    app.Logger.LogWarning("Llm:Providers có Gemini nhưng Gemini:ApiKey chưa được cấu hình → provider này bị bỏ qua. " +
                          "Chạy: dotnet user-secrets set \"Gemini:ApiKey\" \"<key>\"");
if (string.IsNullOrWhiteSpace(jwt.PublicKeyPem))
    app.Logger.LogWarning("Jwt:PublicKeyPem chưa được cấu hình → mọi request được coi là khách vãng lai (trừ header dev ở Development).");

app.UseApiExceptionHandler();

if (app.Environment.IsDevelopment())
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
app.UseAuthorization();
app.UseRateLimiter();

app.MapAssistantEndpoints();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).WithTags("Health");

if (app.Environment.IsDevelopment())
{
    // Trang test giọng nói (STT/TTS) – cùng origin với API nên không vướng CORS. Không bật static files cho production.
    app.MapGet("/dev/voice-test", async (IWebHostEnvironment env) =>
            Results.Content(await File.ReadAllTextAsync(Path.Combine(env.WebRootPath, "dev", "voice-test.html")),
                "text/html; charset=utf-8"))
        .ExcludeFromDescription();

    // Cấp system prompt / schema tool / kết quả tool thật cho bộ sinh dữ liệu fine-tune.
    app.MapDevLlmEndpoints();

    // Xem toàn bộ bãi mock đang dùng (gồm phần sinh ngẫu nhiên) – tiện đối chiếu khi test trợ lý.
    app.MapGet("/dev/mock-lots", async (IParkingBackendClient backend, CancellationToken ct) =>
            Results.Ok((await backend.GetParkingLotsAsync(ct)).Select(l => new
            {
                l.Id, l.Name, l.Area, l.Address, l.Latitude, l.Longitude,
                l.AvailableSpots, l.TotalCapacity, l.HourlyRate, l.OvernightRate, l.OperatingHours, l.IsOpenNow,
                l.VehicleTypes, l.HasEvCharging, l.HasCoveredRoof, l.HasElevator, l.Phone, l.Rating, l.ReviewCount
            })))
        .ExcludeFromDescription();
}
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.Run();

static SecurityKey? CreateRsaKey(string pem)
{
    if (string.IsNullOrWhiteSpace(pem)) return null;
    var rsa = RSA.Create();
    rsa.ImportFromPem(pem);
    return new RsaSecurityKey(rsa);
}

/// <summary>Cho WebApplicationFactory trong IntegrationTests.</summary>
public partial class Program;
