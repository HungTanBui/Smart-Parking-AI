namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>
/// Lưu hội thoại (lịch sử tin nhắn + bản nháp chờ xác nhận) theo conversationId.
/// Hiện cài bằng bộ nhớ (1 instance); chạy nhiều instance thì thay bằng Redis – chỉ đổi phần Infrastructure.
/// </summary>
public interface IConversationStore
{
    /// <summary>Lấy hội thoại của đúng người dùng, hoặc tạo mới khi id rỗng / không tồn tại / thuộc người khác.</summary>
    Conversation GetOrCreate(string? conversationId, string? userId);

    Conversation? Find(string conversationId, string? userId);

    bool Remove(string conversationId, string? userId);
}
