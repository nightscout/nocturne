using System.Text.Json;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

[Trait("Category", "Unit")]
public class CareLinkPumpClocksTests
{
    /// <summary>17:59:00.418 UTC, as a CareLink snapshot is dated.</summary>
    private static readonly DateTime At = new(2026, 11, 30, 17, 59, 0, 418, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-11-30T18:59:00.418-00:00", 60)]
    [InlineData("2026-11-30T18:59:00.418Z", 60)]
    [InlineData("2026-11-30T18:59:00.418", 60)]
    [InlineData("2026-11-30T10:59:00.418+00:00", -420)]
    [InlineData("2026-11-30T23:29:00.418-00:00", 330)]
    [InlineData("2026-11-30T23:44:00.418-00:00", 345)]
    public void A_wall_clock_written_without_its_offset_is_misdated_by_the_pumps_offset(string clock, int minutes) =>
        CareLinkPumpClocks.MisdatedBy(At, clock).Should().Be(TimeSpan.FromMinutes(minutes));

    [Theory]
    [InlineData("2026-11-30T17:59:00.418-00:00")]
    [InlineData("2026-11-30T18:59:00.418+01:00")]
    [InlineData("2026-11-30T10:59:00.418-07:00")]
    [InlineData("2026-11-30T18:59:00.418+05:00")]
    [InlineData("2026-11-30T18:06:00.418Z")]
    [InlineData("not a time")]
    public void A_clock_that_names_the_instant_carries_an_offset_or_differs_by_no_whole_quarter_hour_is_not(string clock) =>
        CareLinkPumpClocks.MisdatedBy(At, clock).Should().BeNull();

    [Fact]
    public void A_misdated_snapshot_gets_the_clock_and_iob_time_the_connector_writes_now()
    {
        var snapshot = Snapshot("2026-11-30T18:59:00.418-00:00", iobTime: "2026-11-30T18:55:00.000-00:00");

        var corrected = CareLinkPumpClocks.Corrected(snapshot);

        corrected!.Clock.Should().Be("2026-11-30T18:59:00.418+01:00");
        IobTimeOf(corrected).Should().Be("2026-11-30T18:55:00.000+01:00");
        UploaderTimestamp.ParseUtcDateTime(corrected.Clock).Should().Be(At);
    }

    [Fact]
    public void A_corrected_snapshot_is_not_corrected_again()
    {
        var corrected = CareLinkPumpClocks.Corrected(Snapshot("2026-11-30T10:59:00.418-00:00", iobTime: "2026-11-30T10:55:00.000Z"));

        corrected!.Clock.Should().Be("2026-11-30T10:59:00.418-07:00");
        IobTimeOf(corrected).Should().Be("2026-11-30T10:55:00.000-07:00");
        CareLinkPumpClocks.Corrected(Stored(corrected)).Should().BeNull();
    }

    [Fact]
    public void An_iob_time_with_an_offset_of_its_own_is_left_as_it_is()
    {
        var corrected = CareLinkPumpClocks.Corrected(
            Snapshot("2026-11-30T18:59:00.418-00:00", iobTime: "2026-11-30T18:55:00.000+01:00"));

        IobTimeOf(corrected!).Should().Be("2026-11-30T18:55:00.000+01:00");
    }

    [Fact]
    public void A_snapshot_with_no_iob_time_gets_its_clock_corrected()
    {
        var corrected = CareLinkPumpClocks.Corrected(Snapshot("2026-11-30T18:59:00.418-00:00", iobTime: null));

        corrected!.Clock.Should().Be("2026-11-30T18:59:00.418+01:00");
        IobTimeOf(corrected).Should().BeNull();
    }

    /// <summary>A snapshot as the store reads it back, its extras deserialized from their JSON column.</summary>
    private static PumpSnapshot Snapshot(string clock, string? iobTime) => Stored(new PumpSnapshot
    {
        Timestamp = At,
        Clock = clock,
        AdditionalProperties = UploadedExtras.OfPump(new PumpStatus
        {
            Serial = "NG1234567H",
            Iob = iobTime is null ? null : new PumpIob { Iob = 1.2, Timestamp = iobTime },
        }),
    });

    private static PumpSnapshot Stored(PumpSnapshot snapshot) => new()
    {
        Timestamp = snapshot.Timestamp,
        Clock = snapshot.Clock,
        AdditionalProperties = snapshot.AdditionalProperties is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(snapshot.AdditionalProperties)),
    };

    private static string? IobTimeOf(PumpSnapshot snapshot)
    {
        var pump = new PumpStatus();
        UploadedExtras.RestorePump(pump, Stored(snapshot).AdditionalProperties);
        pump.Serial.Should().Be("NG1234567H");
        return pump.Iob?.Timestamp;
    }
}
