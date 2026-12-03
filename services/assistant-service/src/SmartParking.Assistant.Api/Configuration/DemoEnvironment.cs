namespace SmartParking.Assistant.Api.Configuration;

/// <summary>
/// "Demo" environment (ASPNETCORE_ENVIRONMENT=Demo): a deployment where lecturers / FE / testers try the assistant on the mock Backend.
/// Enables the /demo test page, Swagger, picking a sample user via header (when Auth:AllowDevUserHeader=true) and debug info.
/// Does NOT enable the fine-tune data endpoints (/dev/llm) – those exist only in Development.
/// Production is unchanged: no test page, no user impersonation, JWT only.
/// </summary>
public static class DemoEnvironment
{
    public const string Name = "Demo";

    public static bool IsDemo(this IHostEnvironment env) => env.IsEnvironment(Name);

    /// <summary>Development or Demo – where test tooling is allowed (/demo page, impersonation header).</summary>
    public static bool AllowsTestTools(this IHostEnvironment env) => env.IsDevelopment() || env.IsDemo();
}
