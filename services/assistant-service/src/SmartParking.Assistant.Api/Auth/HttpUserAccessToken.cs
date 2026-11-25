namespace SmartParking.Assistant.Api.Auth;

/// <summary>Reads the validated JWT of the current request (singleton: IHttpContextAccessor follows the async flow).</summary>
public sealed class HttpUserAccessToken(IHttpContextAccessor accessor) : IUserAccessToken
{
    private const string Scheme = "Bearer ";

    public string? Current
    {
        get
        {
            var http = accessor.HttpContext;
            if (http?.User.Identity?.IsAuthenticated != true) return null;
            var header = http.Request.Headers.Authorization.ToString();
            return header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? header[Scheme.Length..].Trim() : null;
        }
    }
}
