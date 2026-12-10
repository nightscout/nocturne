using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Alerts.Native;
using Xunit;

namespace Nocturne.Alerts.Native.Tests;

/// <summary>Every timestamp crosses the boundary as a UTC instant, whatever its kind.</summary>
public class AlertEnvelopeJsonTests
{
    private static readonly DateTime Utc = new(2026, 7, 3, 4, 5, 6, DateTimeKind.Utc);

    public static TheoryData<DateTime> TheSameInstant =>
    [
        Utc,
        Utc.ToLocalTime(),
        DateTime.SpecifyKind(Utc, DateTimeKind.Unspecified),
    ];

    [Theory]
    [MemberData(nameof(TheSameInstant))]
    public void A_timestamp_of_any_kind_is_written_as_its_utc_instant(DateTime at) =>
        JsonSerializer.Serialize(at, AlertEnvelopeJson.Options).Should().Be("\"2026-07-03T04:05:06Z\"");

    [Theory]
    [InlineData("\"2026-07-03T14:05:06+10:00\"")]
    [InlineData("\"2026-07-03T04:05:06Z\"")]
    [InlineData("\"2026-07-03T04:05:06\"")]
    public void A_timestamp_is_read_as_its_utc_instant(string json)
    {
        var read = JsonSerializer.Deserialize<DateTime>(json, AlertEnvelopeJson.Options);

        (read.Kind, read).Should().Be((DateTimeKind.Utc, Utc));
    }
}
