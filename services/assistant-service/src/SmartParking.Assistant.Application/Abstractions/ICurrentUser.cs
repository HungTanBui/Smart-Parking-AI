using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>
/// Danh tính người dùng của request hiện tại. Đây là nguồn DUY NHẤT cho userId:
/// model không bao giờ được tự điền userId vào tool.
/// </summary>
public interface ICurrentUser
{
    string? UserId { get; }
    bool IsAuthenticated { get; }
}
