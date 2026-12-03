using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Api.Auth;

public sealed class HttpCurrentUser : ICurrentUser
{
    private static readonly string[] UserIdClaimTypes = ["sub", ClaimTypes.NameIdentifier, "uid", "userId"];

    public HttpCurrentUser(IHttpContextAccessor accessor, IHostEnvironment environment, IOptions<AuthOptions> options)
    {
        UserId = Resolve(accessor.HttpContext, environment, options.Value);
    }

    public string? UserId { get; }
    public bool IsAuthenticated => UserId is not null;

    public static string? Resolve(HttpContext? http, IHostEnvironment environment, AuthOptions options)
    {
        if (http is null) return null;

        if (http.User.Identity?.IsAuthenticated == true)
        {
            foreach (var type in UserIdClaimTypes)
            {
                var value = http.User.FindFirst(type)?.Value;
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }

        // Test-only, until the Backend issues JWTs (dev machine or the Demo deployment on the mock Backend). Never active in Production.
        if (environment.AllowsTestTools() && options.AllowDevUserHeader
            && http.Request.Headers.TryGetValue(options.DevUserHeaderName, out var header))
        {
            var devUser = header.ToString().Trim();
            if (devUser.Length is > 0 and <= 64) return devUser;
        }

        return null;
    }
}
