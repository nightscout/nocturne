// Target test project: tests/Unit/Nocturne.Connectors.Tandem.Tests (place in Services/; it is a part of TandemE2eSyncTests)
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>
/// Summer time in New York ends on 1 November 2026 at 06:00 UTC. The person sets the pump back on 3 November at 18:00 on
/// its clock. Until then the pump runs an hour ahead of the zone.
/// </summary>
public partial class TandemE2eSyncTests
{
    private static async Task AuditRunAsync(
        StoringConnectorPublisher store, DateTime now, string newest, string[] log, params string[] sets)
    {
        var fixture = new Fixture(
            PumperUpTo(newest, "2026-11-01T00:00:00"), TandemPumpLogJson.PumpLogs(log, sets),
            clock: new FakeTimeProvider(new DateTimeOffset(now)), publisher: store, timezoneOffset: 0,
            timeZoneId: "America/New_York");

        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();
        store.Watermark = now;
    }

    [Fact]
    public async Task Audit_ADoseStoredBeforeAPumpClockWasSetLate_TakesItsTrueTime()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 11, 1, 12, 0, 0) };
        string[] second =
        [
            Logs.Basal(1000, "2026-11-02T10:00:00"),
            Logs.Event(64, 1001, "2026-11-02T12:00:00", """{"bolusId": 7, "bolusType": 1, "correctionBolusIncluded": 0, "carbAmount": 45, "bg": 120, "iob": 0, "carbRatio": 10000}"""),
            Logs.Event(20, 1002, "2026-11-02T12:00:30", """{"completionStatus": 3, "bolusId": 7, "iob": 2, "insulinDelivered": 5, "insulinRequested": 5}"""),
            Logs.Basal(1003, "2026-11-02T12:30:00"),
        ];
        string[] third = [.. second, Logs.Basal(1010, "2026-11-03T08:00:00")];

        await AuditRunAsync(store, Utc(2026, 11, 2, 18, 0, 0), "2026-11-02T12:30:00", second);
        await AuditRunAsync(store, Utc(2026, 11, 3, 14, 0, 0), "2026-11-03T08:00:00", third);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(
            Utc(2026, 11, 2, 17, 0, 30), "before the set nothing says that the pump runs an hour ahead");

        await AuditRunAsync(
            store, Utc(2026, 11, 3, 23, 0, 0), "2026-11-03T17:30:00",
            [.. third, Logs.Basal(1020, "2026-11-03T12:00:00"), Logs.Basal(1040, "2026-11-03T17:30:00")],
            Logs.Event(13, 1030, "2026-11-03T18:00:00", """{"timePrior": 64800000, "timeAfter": 61200000}"""));

        StoredAs<TempBasal>(store, "tandem_basal_1020")!.StartTimestamp.Should().Be(Utc(2026, 11, 3, 16, 0, 0), "the day of the set is read again");
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }
}
