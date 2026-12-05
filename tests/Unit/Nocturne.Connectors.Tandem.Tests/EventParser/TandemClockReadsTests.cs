using FluentAssertions;
using Nocturne.Connectors.Tandem.EventParser;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.EventParser;

public class TandemClockReadsTests
{
    private sealed record Read(string? Id, DateTime Start, DateTime? End = null);

    private static readonly DateTime Noon = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    private static Func<Read, bool> ClockReads(IEnumerable<Read>? zone) =>
        TandemClockReads.Of(zone, read => read.Id, read => (read.Start, read.End));

    [Fact]
    public void A_record_its_zone_twin_reads_alike_is_not_the_clocks()
    {
        var clockReads = ClockReads([new Read("a", Noon, Noon.AddHours(1))]);

        clockReads(new Read("a", Noon, Noon.AddHours(1))).Should().BeFalse();
        clockReads(new Read("a", Noon.AddHours(-1), Noon.AddHours(1))).Should().BeTrue();
        clockReads(new Read("a", Noon, Noon.AddHours(2))).Should().BeTrue();
    }

    [Fact]
    public void A_record_with_no_id_or_no_twin_or_no_zone_records_is_the_clocks()
    {
        var clockReads = ClockReads([new Read("a", Noon), new Read(null, Noon)]);

        clockReads(new Read(null, Noon)).Should().BeTrue();
        clockReads(new Read("b", Noon)).Should().BeTrue();
        ClockReads(null)(new Read("a", Noon)).Should().BeTrue();
    }

    [Fact]
    public void Of_twins_sharing_an_id_the_last_is_the_zones_reading()
    {
        var clockReads = ClockReads([new Read("a", Noon), new Read("a", Noon.AddHours(1))]);

        clockReads(new Read("a", Noon.AddHours(1))).Should().BeFalse();
        clockReads(new Read("a", Noon)).Should().BeTrue();
    }
}
