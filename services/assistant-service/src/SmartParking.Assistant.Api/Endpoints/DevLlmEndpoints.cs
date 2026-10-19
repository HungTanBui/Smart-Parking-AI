using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Api.Endpoints;

/// <summary>
/// DEVELOPMENT ONLY. Lets the fine-tune data generator (services/assistant-service/llm/finetune/generate_dataset.py) fetch the exact system prompt,
/// tool schemas, question format and REAL TOOL RESULTS of the service → training data matches production byte for byte.
/// No endpoint writes data: prepare_reservation/prepare_cancellation only build drafts (nothing is stored).
/// </summary>
public static class DevLlmEndpoints
{
    public sealed record TurnRequest(string Text, string? UserId, double? Latitude, double? Longitude, string? Channel, DateTimeOffset? Now);

    public sealed record ToolRequest(string Name, JsonObject? Arguments, string? UserId, double? Latitude, double? Longitude, string? Channel, DateTimeOffset? Now);

    public static IEndpointRouteBuilder MapDevLlmEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/dev/llm").ExcludeFromDescription();

        // Everything the model sees: the per-channel system prompt + the tool set for the sign-in state.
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

        // The user question after the turn context is attached – exactly what the OpenAI adapter sends to the model.
        group.MapPost("/turn", (TurnRequest request) =>
        {
            var context = Context(request.UserId, request.Latitude, request.Longitude, request.Channel, request.Now);
            return Results.Ok(new
            {
                user = OpenAiCompatibleLlmClient.FormatUserTurn(SystemPromptBuilder.BuildContext(context), request.Text),
                now = context.Now
            });
        });

        // Run the real tool and return the exact "content" string of the role=tool message.
        group.MapPost("/execute-tool", async (ToolRequest request, ToolRegistry tools, CancellationToken ct) =>
        {
            var context = Context(request.UserId, request.Latitude, request.Longitude, request.Channel, request.Now);
            // The mock Backend uses the same "now" as the context (opening hours, past times, sample sessions...).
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

        // Reference data for generating questions: each sample user's vehicles.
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
