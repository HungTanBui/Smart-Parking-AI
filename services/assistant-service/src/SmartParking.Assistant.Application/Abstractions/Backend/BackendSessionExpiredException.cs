namespace SmartParking.Assistant.Application.Abstractions.Backend;

/// <summary>
/// The Backend rejected the user's forwarded JWT (401): the session expired, was replaced by a login elsewhere, or was logged out.
/// Nothing in the assistant catches it: the API answers 401 SESSION_EXPIRED so the frontend refreshes the token and resends the
/// question (or sends the user to the login page), instead of the assistant blaming a "system error".
/// </summary>
public sealed class BackendSessionExpiredException() : Exception("The Backend rejected the user's session (401)");
