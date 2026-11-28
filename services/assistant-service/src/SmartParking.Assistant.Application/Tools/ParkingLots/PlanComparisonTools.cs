using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Compares paying per day with a monthly pass for a regular stay (plan 27/11 GĐ 5): Navi decides what to ask and which plan to
/// recommend, the numbers come from the Backend (fee-estimate for one sample weekday and one weekend day, subscriptions/quote) and the
/// sums are done here, so a recommendation never rests on the model's arithmetic.
/// </summary>
public sealed class CompareParkingPlansTool(IParkingBackendClient backend) : AssistantTool
{
    public const string DailyHoursNeeded = "DAILY_HOURS_NEEDED";
    public const string DaysNeeded = "DAYS_NEEDED";

    public override string Name => "compare_parking_plans";

    public override string Description =>
        "So sánh gói gửi xe cho người gửi nhiều ngày/tuần/tháng: trả theo lượt mỗi ngày (theo khung giờ mỗi ngày, ngày thường và cuối tuần " +
        "tính riêng vì giờ cao điểm có thể chỉ áp ngày thường) so với vé tháng; trả các phương án xếp theo tổng tiền kèm dòng tính. " +
        "Dùng khi người dùng gửi đều đặn (\"mỗi ngày\", \"2 tuần\", \"đi làm cả tháng\"). Thiếu khung giờ mỗi ngày thì hỏi lại.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ.")),
        Optional("days", Integer("Số ngày gửi (tính cả ngày thường và cuối tuần nếu có).")),
        Optional("weeks", Integer("Số tuần gửi.")),
        Optional("months", Integer("Số tháng gửi.")),
        Optional("daily_start", Text("Giờ vào mỗi ngày, HH:mm, vd 07:30.")),
        Optional("daily_end", Text("Giờ ra mỗi ngày, HH:mm, vd 17:30.")),
        Optional("weekdays_only", Bool("true nếu chỉ gửi thứ 2–6.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("lot_id") is not { } lotId)
            return ToolResult.Error("MISSING_LOT", "bạn định gửi ở bãi nào?", "Hỏi người dùng tên bãi.");
        var months = args.GetInt("months");
        var calendarDays = args.GetInt("days") ?? args.GetInt("weeks") * 7 ?? months * 30;
        if (calendarDays is not > 0)
            return ToolResult.Error(DaysNeeded, "bạn định gửi trong bao lâu – mấy ngày, mấy tuần hay mấy tháng?", "Hỏi người dùng gửi trong bao lâu.");
        if (Clock(args.GetString("daily_start")) is not { } from || Clock(args.GetString("daily_end")) is not { } to)
            return ToolResult.Error(DailyHoursNeeded, "mỗi ngày bạn gửi khoảng mấy giờ đến mấy giờ? Có gửi cả cuối tuần không?",
                "Hỏi khung giờ mỗi ngày và có gửi cuối tuần không, rồi gọi lại tool với daily_start, daily_end, weekdays_only.");
        var weekdaysOnly = args.GetBool("weekdays_only") ?? false;
        var minutes = to > from ? (int)(to - from).TotalMinutes : (int)(to - from).TotalMinutes + 24 * 60;

        var first = DateOnly.FromDateTime(context.Now.ToVietnam().DateTime).AddDays(1);
        var dates = Enumerable.Range(0, calendarDays.Value).Select(first.AddDays).ToList();
        var weekdays = dates.Count(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
        var weekends = weekdaysOnly ? 0 : dates.Count - weekdays;

        var lines = new List<string>();
        long daily = 0;
        foreach (var (count, day, label) in new[]
                 {
                     // FirstOrDefault: a span of only Saturday and Sunday has no weekday at all (review 28/11)
                     (weekdays, dates.FirstOrDefault(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)), "ngày thường"),
                     (weekends, dates.FirstOrDefault(d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday), "ngày cuối tuần")
                 })
        {
            if (count == 0) continue;
            var start = new DateTimeOffset(day.ToDateTime(from), VietnamTime.Offset);
            var fee = await backend.EstimateFeeAsync(lotId, start, minutes, isGuest: !context.IsAuthenticated, ct);
            if (!fee.Success) return ToolResult.Error(fee.ErrorCode!, fee.ErrorMessage!);
            var each = (long)fee.Value!.Amount;
            daily += each * count;
            lines.Add($"{count} {label} × {Money.Format(each)}");
        }

        var options = new List<(string Name, long Total, string Calculation)>
        {
            ($"Trả theo lượt mỗi ngày ({from:HH\\:mm}–{to:HH\\:mm})", daily, $"{string.Join(" + ", lines)} = {Money.Format(daily)}")
        };
        var passMonths = months ?? (int)Math.Ceiling(calendarDays.Value / 30.0);
        if (passMonths <= GetMonthlyPassQuoteTool.MaxMonths)
            foreach (var plan in new[] { "Random", "Fixed" })
                if (await backend.GetMonthlyPassQuoteAsync(lotId, plan, first, passMonths, ct) is { Success: true, Value: { } q })
                    options.Add(($"Vé tháng {(plan == "Fixed" ? "chỗ cố định" : "chỗ ngẫu nhiên")}", q.TotalAmount,
                        $"{passMonths} tháng × {Money.Format(q.MonthlyFee)} = {Money.Format(q.TotalAmount)}"));

        var ranked = options.OrderBy(o => o.Total).ToList();
        var (best, next) = (ranked[0], ranked.Count > 1 ? ranked[1] : default);
        return ToolResult.Ok(new
        {
            lot_id = lotId,
            days = calendarDays,
            options = ranked.Select(o => new { name = o.Name, total = Money.Format(o.Total), calculation = o.Calculation }),
            recommendation = ranked.Count > 1
                ? $"{best.Name} rẻ nhất, ít hơn {next.Name} {Money.Format(next.Total - best.Total)}."
                : $"{best.Name}: {Money.Format(best.Total)} (bãi chưa bán vé tháng cho khoảng này).",
            note = "Số tiền theo bảng giá hiện hành, đã gồm phụ phí giờ cao điểm nếu khung giờ trùng; chốt khi thanh toán."
        });
    }

    private static TimeOnly? Clock(string? text) =>
        TimeOnly.TryParseExact(text?.Trim(), ["H:mm", "HH:mm", "H"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
}

/// <summary>
/// A side calculation with a trace (plan 27/11 GĐ 5): + − × ÷, brackets and numbers only, parsed here – never evaluated as code.
/// </summary>
public sealed partial class CalculateTool : AssistantTool
{
    public override string Name => "calculate";

    public override string Description =>
        "Tính một phép tính số học (+ - * / và ngoặc) để có con số chính xác, vd tiền chênh giữa hai gói. KHÔNG dùng để ước tính phí gửi xe.";

    public override JsonObject? Parameters { get; } = ObjectOf(Required("expression", Text("Biểu thức, vd (45000*22)-1000000.")));

    public override Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct) =>
        Task.FromResult(Evaluate(args.GetString("expression")) is { } value
            ? ToolResult.Ok(new { expression = args.GetString("expression"), result = value.ToString("#,0.##", CultureInfo.GetCultureInfo("vi-VN")) })
            : ToolResult.Error("INVALID_EXPRESSION", "phép tính không hợp lệ.", "Chỉ dùng số, + - * / và ngoặc."));

    [GeneratedRegex(@"^[\d\s.,+\-*/×÷x()]+$")]
    private static partial Regex AllowedRegex();

    /// <summary>The value, or null for anything but arithmetic (letters, division by zero, unbalanced brackets).</summary>
    internal static decimal? Evaluate(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > 200 || !AllowedRegex().IsMatch(expression)) return null;
        // Vietnamese "45.000" is forty-five thousand: dots between digit groups are thousand separators
        // "45.000" and "45,000" are both forty-five thousand; any other comma is a decimal point (review 28/11: "45,000*22" gave 990)
        var text = Regex.Replace(expression.Replace('×', '*').Replace('x', '*').Replace('÷', '/'), @"(?<=\d)[.,](?=\d{3}\b)", "").Replace(',', '.');
        var pos = 0;
        try
        {
            var value = Sum(text, ref pos);
            Skip(text, ref pos);
            return pos == text.Length ? decimal.Round(value, 2) : null;
        }
        catch (Exception ex) when (ex is DivideByZeroException or OverflowException or FormatException) { return null; }
    }

    private static decimal Sum(string s, ref int i)
    {
        var v = Product(s, ref i);
        while (true)
        {
            Skip(s, ref i);
            if (i < s.Length && s[i] is '+' or '-') { var op = s[i++]; var r = Product(s, ref i); v = op == '+' ? v + r : v - r; }
            else return v;
        }
    }

    private static decimal Product(string s, ref int i)
    {
        var v = Factor(s, ref i);
        while (true)
        {
            Skip(s, ref i);
            if (i < s.Length && s[i] is '*' or '/') { var op = s[i++]; var r = Factor(s, ref i); v = op == '*' ? v * r : v / r; }
            else return v;
        }
    }

    private static decimal Factor(string s, ref int i)
    {
        Skip(s, ref i);
        if (i < s.Length && s[i] == '-') { i++; return -Factor(s, ref i); }
        if (i < s.Length && s[i] == '(')
        {
            i++;
            var v = Sum(s, ref i);
            Skip(s, ref i);
            if (i >= s.Length || s[i++] != ')') throw new FormatException();
            return v;
        }
        var start = i;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
        return decimal.Parse(s[start..i], CultureInfo.InvariantCulture);
    }

    private static void Skip(string s, ref int i) { while (i < s.Length && s[i] == ' ') i++; }
}
