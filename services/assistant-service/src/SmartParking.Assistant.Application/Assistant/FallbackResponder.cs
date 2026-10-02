using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Chế độ suy giảm khi LLM không khả dụng (SRS 6.4.4 / 6.9.3):
/// - Có GPS → xếp hạng bãi theo khoảng cách (không dùng AI).
/// - Không có GPS → hướng dẫn dùng trang tìm kiếm / FAQ / hotline.
/// Tuyệt đối không đoán ý định rồi thực hiện hành động thay người dùng.
/// </summary>
public sealed class FallbackResponder(IParkingBackendClient backend, IOptions<AssistantOptions> options, ILogger<FallbackResponder> logger)
{
    private const int MaxLots = 3;
    private readonly AssistantOptions _options = options.Value;

    public async Task<(string Reply, IReadOnlyList<AssistantAction> Actions)> BuildAsync(GeoPoint? location, AssistantChannel channel, CancellationToken ct)
    {
        var sb = new StringBuilder("Trợ lý AI đang tạm thời gián đoạn. ");
        var actions = new List<AssistantAction>();

        if (location is not null)
        {
            try
            {
                var nearby = await backend.SearchNearbyLotsAsync(location, _options.DefaultSearchRadiusKm, ct);
                var available = nearby.Where(n => n.Lot.IsBookableForCars).Take(MaxLots).ToList();

                if (available.Count > 0)
                {
                    sb.Append("Các bãi còn chỗ gần bạn nhất (xếp theo khoảng cách):");
                    foreach (var n in available)
                    {
                        sb.Append(channel == AssistantChannel.Voice ? " " : "\n- ");
                        var distance = n.DistanceKm.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');
                        sb.Append($"{n.Lot.Name}, cách {distance} km, còn {n.Lot.AvailableSpots} chỗ, {Money.Format(n.Lot.HourlyRate)}/giờ.");
                        actions.Add(AssistantAction.Navigate(n.Lot));
                    }
                }
                else
                {
                    sb.Append($"Hiện không có bãi còn chỗ trong bán kính {_options.DefaultSearchRadiusKm} km.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Fallback: không lấy được danh sách bãi gần");
            }
        }

        sb.Append(channel == AssistantChannel.Voice ? " " : "\n\n");
        sb.Append($"Bạn có thể dùng trang tìm bãi đỗ, xem Câu hỏi thường gặp, hoặc liên hệ {_options.SupportContact}.");
        actions.Add(AssistantAction.ContactSupport(_options.SupportContact));

        return (sb.ToString(), actions);
    }
}
