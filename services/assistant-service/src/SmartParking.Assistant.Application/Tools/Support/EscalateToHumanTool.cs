using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.Support;

public sealed class EscalateToHumanTool(IOptions<AssistantOptions> options) : AssistantTool
{
    private readonly string _supportContact = options.Value.SupportContact;

    public override string Name => "escalate_to_human";

    public override string Description =>
        "Chuyển người dùng sang nhân viên hỗ trợ. Gọi khi: người dùng muốn gặp người thật; khiếu nại, tranh chấp, " +
        "yêu cầu hoàn tiền ngoại lệ; người dùng bức xúc; hoặc cùng một vấn đề đã hỏi nhiều lần mà chưa giải quyết được.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("category", Text("Loại vấn đề.", "user_request", "refund", "complaint", "dispute", "frustration", "unresolved", "other")),
        Required("reason", Text("Tóm tắt ngắn vấn đề của người dùng để nhân viên nắm bối cảnh.")));

    public override Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var escalation = new EscalationInfo(
            args.GetString("category") ?? "other",
            args.GetString("reason") ?? "",
            _supportContact);

        return Task.FromResult(new ToolResult
        {
            Success = true,
            Data = new
            {
                handed_over = true,
                support_contact = _supportContact,
                instruction = "Thông báo đã chuyển yêu cầu cho nhân viên hỗ trợ và cung cấp kênh liên hệ. Không hứa hẹn kết quả hoàn tiền/khiếu nại."
            },
            Actions = [AssistantAction.ContactSupport(_supportContact)],
            Escalation = escalation
        });
    }
}
