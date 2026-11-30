namespace SmartParking.Assistant.Api.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>Only effective in Development/Demo: lets a header impersonate a sample user.</summary>
    public bool AllowDevUserHeader { get; set; }
    public string DevUserHeaderName { get; set; } = "X-Dev-User-Id";
}

public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = "";
    public string Audience { get; set; } = "";

    /// <summary>Backend RSA public key (PEM) used to verify RS256 access tokens. Takes precedence over <see cref="SigningKey"/>.</summary>
    public string PublicKeyPem { get; set; } = "";

    /// <summary>
    /// HS256 key shared with the Identity service (JwtSettings:Secret on the Backend, 11/10/2026). Set it only through
    /// environment variables / user-secrets (Jwt__SigningKey) – never in appsettings.
    /// </summary>
    public string SigningKey { get; set; } = "";
}

public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    public int AuthenticatedPermitPerMinute { get; set; } = 20;

    /// <summary>
    /// Daily chat-turn cap per authenticated user: a turn can cost several LLM and Backend calls, so this stops one account from
    /// draining the shared quota. The counter is in memory, resets on restart and is per instance.
    /// </summary>
    public int AuthenticatedPermitPerDay { get; set; } = 300;
    public int AnonymousPermitPerMinute { get; set; } = 10;
}
