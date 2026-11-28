namespace SmartParking.Assistant.Application.Abstractions.Backend;

/// <summary>
/// The Backend refused a request with a reason written for the user (rate limit, invalid time window...). Shown as is, because a
/// generic "system error" hides what the user can do about it (wait, change the time).
/// </summary>
public sealed class BackendRejectedException(string errorCode, string userMessage) : Exception(userMessage)
{
    public string ErrorCode { get; } = errorCode;
}
