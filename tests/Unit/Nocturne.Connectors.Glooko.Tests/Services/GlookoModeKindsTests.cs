using FluentAssertions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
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

        var (part, state) = GlookoModeKinds.Change(Settings(mode), now, [], before: null, new HashSet<Type>());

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
    [InlineData(GlookoReadMode.V3, "glooko_ssv2_alarm_", 0, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.V3, "glooko_ssv2_alarm_raw_", 0, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.Ssv2, "glooko_alarm_", 0, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.V2, "glooko_alarm_", 0, GlookoReadMode.V2)]
    public async Task A_lost_state_is_judged_by_the_records_of_the_newest_day(
        GlookoReadMode asked, string stored, int day, GlookoReadMode expected)
    {
        var judged = await GlookoModeKinds.OfNewestDayAsync(
            Settings(asked), Day.AddHours(9),
            (_, prefix) => Task.FromResult<IReadOnlySet<DateTime>>(
                prefix == stored ? new HashSet<DateTime> { Day.AddDays(day) } : new HashSet<DateTime>()));

        judged.Should().Be(expected);
    }

    /// <summary>An alarm carries the id of the feed it came from, so a change deletes those the new mode reads again and no others.</summary>
    [Theory]
    [InlineData(GlookoReadMode.V2, false)]
    [InlineData(GlookoReadMode.V3, true)]
    [InlineData(GlookoReadMode.Ssv2, true)]
    public void A_change_deletes_the_alarms_only_for_a_mode_that_reads_them(GlookoReadMode mode, bool deleted)
    {
        var (part, state) = GlookoModeKinds.Change(Settings(mode), Day, [], before: null, new HashSet<Type>());

        part.Kinds.ContainsKey(typeof(SystemEvent)).Should().Be(deleted);
        GlookoModeKinds.ShownModesOf(mode).Any(shown => shown.Kind == typeof(SystemEvent)).Should().Be(deleted);
        if (deleted && part.From is { } from)
            state.NotBefore.Should().Contain(nameof(SystemEvent), from);
    }

    /// <summary>
    /// An earlier release let the alarms of another mode stay and started the new ones after them, at a time of day. That day
    /// has records of both modes and none twice, also after the change that follows.
    /// </summary>
    [Fact]
    public void The_day_on_which_the_alarms_of_another_mode_ended_is_not_one_that_is_stored_twice()
    {
        var state = new GlookoReadState(
            GlookoReadMode.V3, Day.AddDays(-90),
            new Dictionary<string, DateTime> { ["Bolus"] = Day.AddDays(-90), [nameof(SystemEvent)] = Day.AddHours(15) },
            SplitDays: [Day.AddDays(-3)]);

        state.DaysOfTwoModes.Should().BeEquivalentTo([Day.AddDays(-3), Day]);
        GlookoReadState.Read(state.ToJson())!.DaysOfTwoModes.Should().BeEquivalentTo([Day.AddDays(-3), Day]);
        GlookoModeKinds.Change(Settings(GlookoReadMode.V2), Day.AddDays(5), [], state, new HashSet<Type>())
            .State.SplitDays.Should().BeEquivalentTo([Day.AddDays(-3), Day]);
    }

    /// <summary>A meal without a guid is stored under a hash as carbs of the app are, and only its time and carbs tell it apart.</summary>
    [Fact]
    public void Only_carbs_that_V2_cannot_read_again_stay()
    {
        var at = Day.AddHours(12);
        var meal = GlookoV4TreatmentMapper.MealCarbIntakeLegacyId(null, at.AddHours(-5), 60);

        GlookoV4TreatmentMapper.StaysInV2(new KeyedCarbs(meal, at, 60, null)).Should().BeFalse("its hash holds the pump's local time");
        GlookoV4TreatmentMapper.StaysInV2(new KeyedCarbs(meal, at, 61, null)).Should().BeTrue();
        GlookoV4TreatmentMapper.StaysInV2(new KeyedCarbs("glooko_v3meal_m1", at, 60, null)).Should().BeFalse();
        GlookoV4TreatmentMapper.StaysInV2(new KeyedCarbs("glooko_0123", at, 60, "glooko_key")).Should().BeFalse("it came with a pump bolus");
    }
}
