using FluentAssertions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

public class GlookoModeKindsTests
{
    private static readonly DateTime Day = new(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc);

    private static GlookoConnectorConfiguration Settings(GlookoReadMode mode)
    {
        var settings = new GlookoConnectorConfiguration();
        settings.GoOnReading(new GlookoReadState(mode));
        return settings;
    }

    [Theory]
    [InlineData(GlookoReadMode.V2)]
    [InlineData(GlookoReadMode.V3)]
    public void What_is_deleted_starts_with_a_day_that_a_walk_of_the_next_day_still_reads(GlookoReadMode mode)
    {
        var now = Day.AddHours(23.9);

        var (part, state) = GlookoModeKinds.Change(Settings(mode), now, [], before: null, new HashSet<Type>(), alarm: null);

        part.From!.Value.TimeOfDay.Should().Be(TimeSpan.Zero);
        part.From.Should().BeAfter(GlookoConnectorService.FullWalkStart(now.AddDays(1)));
        state.From.Should().Be(part.From);
    }

    /// <summary>The ids of the newest day, each with the day it is on, and what a connector without a state then reads in.</summary>
    [Theory]
    [InlineData(GlookoReadMode.V3, "glooko_injection_bolus_", 0, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.V3, "glooko_injection_basal_", 0, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.V3, "glooko_meter_", 0, GlookoReadMode.V2)]
    [InlineData(GlookoReadMode.V3, "glooko_injection_bolus_", -1, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.V3, "glooko_egv_", 0, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.V3, "glooko_v3_bg_", 0, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.Ssv2, "glooko_v3_bg_", 0, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.Ssv2, "glooko_meter_", 0, GlookoReadMode.Ssv2)]
    public async Task A_lost_state_is_judged_by_the_records_of_the_newest_day(
        GlookoReadMode asked, string stored, int day, GlookoReadMode expected)
    {
        var judged = await GlookoModeKinds.OfNewestDayAsync(
            Settings(asked), Day.AddHours(9),
            (_, prefix) => Task.FromResult<IReadOnlySet<DateTime>>(
                prefix == stored ? new HashSet<DateTime> { Day.AddDays(day) } : new HashSet<DateTime>()));

        judged.Should().Be(expected);
    }
}
