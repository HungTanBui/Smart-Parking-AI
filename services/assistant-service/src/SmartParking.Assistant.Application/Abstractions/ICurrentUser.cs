using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>
/// Identity of the current request's user. This is the ONLY source of userId:
/// the model is never allowed to fill a userId into a tool.
/// </summary>
public interface ICurrentUser
{
    string? UserId { get; }
    bool IsAuthenticated { get; }
}
