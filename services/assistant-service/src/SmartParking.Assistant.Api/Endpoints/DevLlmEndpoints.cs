using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Api.Endpoints;

/// <summary>
/// CHỈ DEVELOPMENT. Cho bộ sinh dữ liệu fine-tune (services/assistant-service/llm/finetune/generate_dataset.py) lấy đúng system prompt,
/// schema tool, định dạng câu hỏi và KẾT QUẢ TOOL THẬT của service → dữ liệu train khớp từng byte với lúc chạy thật.
/// Không có endpoint nào ghi dữ liệu: prepare_reservation/prepare_cancellation chỉ tạo bản nháp (không lưu).
/// </summary>
public static class DevLlmEndpoints
{
    public sealed record TurnRequest(string Text, string? UserId, double? Latitude, double? Longitude, string? Channel, DateTimeOffset? Now);

    public sealed record ToolRequest(string Name, JsonObject? Arguments, string? UserId, double? Latitude, double? Longitude, string? Channel, DateTimeOffset? Now);

    public static IEndpointRouteBuilder MapDevLlmEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/dev/llm").ExcludeFromDescription();

        // Toàn bộ "đề bài" model nhìn thấy: system prompt theo kênh + bộ tool theo trạng thái đăng nhập.
        group.MapGet("/spec", (ToolRegistry tools) => Results.Ok(new
        {
            system = new
            {
                text = SystemPromptBuilder.BuildStatic(Context(null, null, null, "text", null)),
                voice = SystemPromptBuilder.BuildStatic(Context(null, null, null, "voice", null))
            },
            tools = new
            {
                anonymous = tools.GetAvailable(isAuthenticated: false).Select(ToOpenAi).ToList(),
                authenticated = tools.GetAvailable(isAuthenticated: true).Select(ToOpenAi).ToList()
            }
        }));

        // Câu hỏi của người dùng sau khi ghép bối cảnh lượt – đúng như adapter OpenAI gửi cho model.
        group.MapPost("/turn", (TurnRequest request) =>
        {
            var context = Context(request.UserId, request.Latitude, request.Longitude, request.Channel, request.Now);
            return Results.Ok(new
            {
                user = OpenAiCompatibleLlmClient.FormatUserTurn(SystemPromptBuilder.BuildContext(context), request.Text),
                now = context.Now
            });
        });

        // Chạy tool thật và trả về đúng chuỗi "content" của tin nhắn role=tool.
        group.MapPost("/execute-tool", async (ToolRequest request, ToolRegistry tools, CancellationToken ct) =>
        {
            var context = Context(request.UserId, request.Latitude, request.Longitude, request.Channel, request.Now);
            // Backend mock dùng cùng "bây giờ" với bối cảnh (giờ mở cửa, giờ đã qua, phiên đỗ mẫu...).
            using var clock = request.Now is { } now ? VietnamTime.TravelTo(now) : null;
            var call = new LlmToolCall("dev", request.Name, request.Arguments ?? new JsonObject());
            var result = await tools.InvokeAsync(call, context, ct);
            return Results.Ok(new
            {
                content = OpenAiCompatibleLlmClient.SerializeToolResult(result.ToModelPayload()),
                status = result.Status,
                errorCode = result.ErrorCode
            });
        });

        // Dữ liệu tham chiếu để sinh câu hỏi: xe của từng user mẫu.
        group.MapGet("/vehicles/{userId}", async (string userId, IParkingBackendClient backend, CancellationToken ct) =>
            Results.Ok(await backend.GetUserVehiclesAsync(userId, ct)));

        return app;
    }

    private static JsonObject ToOpenAi(AssistantTool tool) =>
        OpenAiCompatibleLlmClient.ToOpenAiTool(new LlmToolDeclaration(tool.Name, tool.Description, tool.Parameters));

    private static ToolContext Context(string? userId, double? lat, double? lng, string? channel, DateTimeOffset? now) => new()
    {
        ConversationId = "dev-finetune",
        UserId = string.IsNullOrWhiteSpace(userId) ? null : userId,
        Location = lat is { } la && lng is { } lo ? new GeoPoint(la, lo) : null,
        Channel = string.Equals(channel, "voice", StringComparison.OrdinalIgnoreCase) ? AssistantChannel.Voice : AssistantChannel.Text,
        Now = now?.ToVietnam() ?? VietnamTime.Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };
}
