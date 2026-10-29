using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Degraded mode when the LLM is unavailable (SRS 6.4.4 / 6.9.3):
/// - With GPS → rank lots by distance (no AI).
/// - Without GPS → point to the search page / FAQ / hotline.
/// Never guess the intent and act on the user's behalf.
/// </summary>
public sealed class FallbackResponder(IParkingBackendClient backend, IOptions<AssistantOptions> options, ILogger<FallbackResponder> logger)
{
    private const int MaxLots = 3;
    private readonly AssistantOptions _options = options.Value;

    public async Task<(string Reply, IReadOnlyList<AssistantAction> Actions)> BuildAsync(GeoPoint? location, AssistantChannel channel, CancellationToken ct,
        LlmErrorKind? reason = null)
    {
        var sb = new StringBuilder(reason == LlmErrorKind.Starting
            ? "Trợ lý AI đang khởi động (khoảng 5–10 phút), bạn bấm Thử lại sau ít phút nhé. "
            : "Trợ lý AI đang tạm thời gián đoạn. ");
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
                        sb.Append($"{n.Lot.Name}, cách khoảng {distance} km (đường chim bay), {(n.Lot.SpotsUnknown ? "chưa rõ số chỗ trống" : $"còn {n.Lot.AvailableSpots} chỗ")}, {Money.Format(n.Lot.HourlyRate)}/giờ.");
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
                logger.LogError(ex, "Fallback: could not fetch nearby lots");
            }
        }

        sb.Append(channel == AssistantChannel.Voice ? " " : "\n\n");
        sb.Append($"Bạn có thể dùng trang tìm bãi đỗ, xem Câu hỏi thường gặp, hoặc liên hệ {_options.SupportContact}.");
        actions.Add(AssistantAction.ContactSupport(_options.SupportContact));

        return (sb.ToString(), actions);
    }
}
