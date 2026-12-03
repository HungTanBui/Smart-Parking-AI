namespace SmartParking.Assistant.Application.Abstractions.Backend;

/// <summary>
/// The Backend has no API for this yet. ToolRegistry turns it into NOT_AVAILABLE so the assistant says so,
/// instead of answering from made-up data.
/// </summary>
/// <param name="feature">Vietnamese, shown to the user: "phần {feature} mình chưa hỗ trợ được".</param>
public sealed class BackendFeatureUnavailableException(string feature) : Exception($"The Backend has no API for '{feature}' yet")
{
    public string Feature { get; } = feature;
}
