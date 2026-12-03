using SmartParking.Assistant.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>The business rules the mock Backend enforces (the real Backend must enforce the same): reservation limits, ownership, refunds.</summary>
public class MockBackendRulesTests
{
    private static MockParkingBackendClient NewBackend(string? catalog = null) => new(
        Options.Create(catalog is null ? new MockDataOptions { Seed = 42 } : new MockDataOptions { Seed = 42, CatalogPath = catalog }),
        NullLogger<MockParkingBackendClient>.Instance);

    private static DateTimeOffset TomorrowAt(int hour, int minute = 0)
    {
        var now = VietnamTime.Now;
        return new DateTimeOffset(now.Date.AddDays(1).AddHours(hour).AddMinutes(minute), now.Offset);
    }

    public static TheoryData<string, int, string, int, int, string> Refusals => new()
    {
        // user, lot, plate, start hour (tomorrow; -1 = an hour ago, 99 = 40 days ahead), minutes, expected code
        { "user001", 1, "51K-123.45", 10, 15, "DURATION_TOO_SHORT" },
        { "user001", 1, "51K-123.45", 10, 7 * 24 * 60 + 15, "DURATION_TOO_LONG" },
        { "user001", 1, "51K-123.45", -1, 60, "START_IN_PAST" },
        { "user001", 1, "51K-123.45", 99, 60, "START_TOO_FAR" },
        { "user001", 987654, "51K-123.45", 10, 60, "LOT_NOT_FOUND" },
        { "user001", 1, "51F-654.32", 10, 60, "VEHICLE_NOT_OWNED" },
        { "user001", 12, "51K-123.45", 10, 60, "VEHICLE_TYPE_NOT_SUPPORTED" },
        { "user001", 3, "51K-123.45", 4, 60, "OUTSIDE_OPERATING_HOURS" },
        { "user001", 3, "51K-123.45", 22, 120, "OUTSIDE_OPERATING_HOURS" },
        { "user001", 4, "51K-123.45", 10, 60, "LOT_FULL" },
        { "user001", 1, "30A-678.90", 9, 60, "OVERLAPPING_RESERVATION" },
        { "user003", 1, "30G-888.88", 10, 60, "ACCOUNT_LOCKED_UNPAID" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Reservations_breaking_a_rule_are_refused(string user, int lot, string plate, int hour, int minutes, string code)
    {
        var start = hour switch { -1 => VietnamTime.Now.AddHours(-1), 99 => VietnamTime.Now.AddDays(40), _ => TomorrowAt(hour) };
        var backend = NewBackend();

        var draft = await backend.ValidateReservationAsync(user, new ReservationRequest(lot, plate, start, minutes), CancellationToken.None);
        var created = await backend.CreateReservationAsync(user, new ReservationRequest(lot, plate, start, minutes), CancellationToken.None);

        Assert.Equal(code, draft.ErrorCode);
        Assert.Equal(code, created.ErrorCode);
    }

    [Fact]
    public async Task Booking_takes_a_slot_until_cancelled_and_falls_back_to_an_auto_slot_when_none_is_listed()
    {
        var backend = NewBackend();
        var lot11 = (await backend.GetParkingLotAsync(11, CancellationToken.None))!;   // Tân Hòa 2: 4 listed free slots

        var codes = new List<string>();
        foreach (var hour in new[] { 6, 9, 12, 15 })
            codes.Add((await backend.CreateReservationAsync("user001", new ReservationRequest(11, "51K-123.45", TomorrowAt(hour), 60), CancellationToken.None)).Value!.SlotCode);
        Assert.Equal(4, codes.Distinct().Count());
        Assert.Equal(lot11.AvailableSpots - 4, (await backend.GetParkingLotAsync(11, CancellationToken.None))!.AvailableSpots);
        Assert.Equal("LOT_FULL", (await backend.ValidateReservationAsync("user001",
            new ReservationRequest(11, "51K-123.45", TomorrowAt(18), 60), CancellationToken.None)).ErrorCode);

        // a lot whose listed slots run out hands out an AUTO code
        var lot1 = new List<string>();
        for (var i = 0; i < 13; i++)   // lot 1 lists 12 free slot codes
            lot1.Add((await backend.CreateReservationAsync("user001", new ReservationRequest(1, "51K-123.45", TomorrowAt(0).AddDays(1).AddHours(i), 30), CancellationToken.None)).Value!.SlotCode);
        Assert.Contains(lot1, c => c.EndsWith("-AUTO"));

        var mine = await backend.GetUserReservationsAsync("user001", CancellationToken.None);
        var first = mine.Single(r => r.SlotCode == codes[0]);
        var cancelled = await backend.CancelReservationAsync("user001", first.Id, CancellationToken.None);
        Assert.Equal(ReservationStatus.Cancelled, cancelled.Value!.Reservation.Status);
        Assert.Equal(0, cancelled.Value.RefundPercent);   // unpaid hold → nothing to refund
        Assert.Equal("RESERVATION_NOT_CANCELLABLE", (await backend.CancelReservationAsync("user001", first.Id, CancellationToken.None)).ErrorCode);
    }

    [Fact]
    public async Task Cancellation_rules_hide_other_users_bookings_and_refund_early_paid_ones()
    {
        var backend = NewBackend();

        Assert.Equal("RESERVATION_NOT_FOUND", (await backend.PreviewCancellationAsync("user001", 3, CancellationToken.None)).ErrorCode);   // user002's
        Assert.Equal("RESERVATION_NOT_CANCELLABLE", (await backend.PreviewCancellationAsync("user001", 1, CancellationToken.None)).ErrorCode); // completed
        var early = (await backend.PreviewCancellationAsync("user001", 2, CancellationToken.None)).Value!;
        Assert.Equal((100, 75000m), (early.RefundPercent, early.RefundAmount));
    }

    [Theory]
    [InlineData(987654, 60, "LOT_NOT_FOUND")]
    [InlineData(1, 0, "INVALID_DURATION")]
    [InlineData(1, 7 * 24 * 60 + 1, "INVALID_DURATION")]
    public async Task Fee_estimates_check_the_lot_and_duration(int lot, int minutes, string code)
    {
        var quote = await NewBackend().EstimateFeeAsync(lot, VietnamTime.Now, minutes, isGuest: true, CancellationToken.None);
        Assert.Equal(code, quote.ErrorCode);
    }

    [Fact]
    public async Task Without_the_place_catalogue_only_the_fixed_lots_and_the_system_lot_remain()
    {
        var lots = await NewBackend(catalog: "khong-co/catalog.json").GetParkingLotsAsync(CancellationToken.None);

        Assert.Equal(13, lots.Count);
        await Assert.ThrowsAsync<BackendFeatureUnavailableException>(() => NewBackend().GetLotSlotsAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task Sessions_and_reservations_follow_a_simulated_clock()
    {
        var backend = NewBackend();
        using (VietnamTime.TravelTo(VietnamTime.Now.AddDays(3)))
        {
            var sessions = await backend.GetActiveSessionsAsync("user001", CancellationToken.None);
            Assert.Single(sessions);
            Assert.True(sessions[0].CheckInTime > DateTimeOffset.UtcNow.AddDays(2));   // rebuilt relative to the simulated "now"
        }
    }
}
