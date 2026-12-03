namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>
/// Bearer token of the request being handled, so the Backend can be called on the user's behalf (e.g. "my vehicles").
/// Null for guests and for demo users picked with the dev header – they only exist in the mock data.
/// </summary>
public interface IUserAccessToken
{
    string? Current { get; }
}
