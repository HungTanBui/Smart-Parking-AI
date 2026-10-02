namespace SmartParking.Assistant.Api.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>Chỉ có hiệu lực ở môi trường Development: cho phép giả lập user bằng header.</summary>
    public bool AllowDevUserHeader { get; set; }
    public string DevUserHeaderName { get; set; } = "X-Dev-User-Id";
}

public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = "";
    public string Audience { get; set; } = "";

    /// <summary>Public key RSA (PEM) của Backend để verify access token RS256.</summary>
    public string PublicKeyPem { get; set; } = "";
}

public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    public int AuthenticatedPermitPerMinute { get; set; } = 100;
    public int AnonymousPermitPerMinute { get; set; } = 10;
}
