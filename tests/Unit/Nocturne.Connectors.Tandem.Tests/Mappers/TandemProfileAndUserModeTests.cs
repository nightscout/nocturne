using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Tests.EventParser;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Mappers;

public class TandemProfileAndUserModeTests
{
    private const long Raw = 504921600L; // 2024-01-01T00:00:00Z
    private static readonly TandemTimeResolver Time = new(0);

    [Fact]
    public void ProfileMapper_builds_store_dropping_placeholder_segments()
    {
        var settings = new TandemPumpSettings
        {
            Profiles = new TandemPumpProfiles
            {
                ActiveIdp = 1,
                Profile =
                [
                    new TandemPumpProfile
                    {
                        Name = "Default",
                        Idp = 1,
                        InsulinDuration = 300, // -> DIA 5h
                        TDependentSegs =
                        [
                            new TandemPumpProfileSegment(), // all-zero placeholder -> skipped
                            new TandemPumpProfileSegment
                            {
                                StartTime = 360, BasalRate = 1000, Isf = 50, CarbRatio = 10000, TargetBg = 110,
                            },
                        ],
                    },
                ],
            },
            CgmSettings = new TandemPumpCgmSettings
            {
                LowGlucoseAlertMgPerDl = 70,
                HighGlucoseAlertMgPerDl = 180,
            },
        };

        var profile = new TandemProfileMapper(NullLogger.Instance).Map(settings, TandemTestClock.Now);

        profile.Should().NotBeNull();
        profile!.DefaultProfile.Should().Be("Default");
        var data = profile.Store["Default"];
        data.Dia.Should().Be(5);
        data.Basal.Should().ContainSingle();
        data.Basal[0].Time.Should().Be("06:00");
        data.Basal[0].Value.Should().Be(1.0); // 1000 mU -> 1.0 U
        data.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(10); // 10000 -> 10 g/u
        data.Sens.Should().ContainSingle().Which.Value.Should().Be(50);
        data.TargetLow.Should().ContainSingle().Which.Value.Should().Be(70);
        data.TargetHigh.Should().ContainSingle().Which.Value.Should().Be(180);
    }

    [Fact]
    public void ProfileMapper_sends_every_pump_profile_in_the_one_document()
    {
        TandemPumpProfile Pump(string name, int idp) => new()
        {
            Name = name,
            Idp = idp,
            InsulinDuration = 300,
            TDependentSegs = [new TandemPumpProfileSegment { StartTime = 0, BasalRate = 1000, Isf = 50, CarbRatio = 10000, TargetBg = 110 }],
        };
        var settings = new TandemPumpSettings
        {
            Profiles = new TandemPumpProfiles
            {
                ActiveIdp = 2,
                Profile = [Pump("Weekday", 1), Pump("Weekend", 2), Pump("Sick", 3)],
            },
        };

        var profile = new TandemProfileMapper(NullLogger.Instance).Map(settings, TandemTestClock.Now);

        profile!.Store.Keys.Should().BeEquivalentTo("Weekday", "Weekend", "Sick");
        profile.DefaultProfile.Should().Be("Weekend");
    }

    [Fact]
    public void ProfileMapper_names_a_profile_of_the_pump_when_the_active_one_is_not_among_them()
    {
        var settings = new TandemPumpSettings
        {
            Profiles = new TandemPumpProfiles { ActiveIdp = 9, Profile = [new TandemPumpProfile { Name = "Weekday", Idp = 1 }] },
        };

        new TandemProfileMapper(NullLogger.Instance).Map(settings, TandemTestClock.Now)!.DefaultProfile.Should().Be("Weekday");
    }

    private static ProfileData MapOne(TandemPumpCgmSettings? cgm, int insulinDuration, params TandemPumpProfileSegment[] segments) =>
        new TandemProfileMapper(NullLogger.Instance).Map(new TandemPumpSettings
        {
            Profiles = new TandemPumpProfiles
            {
                Profile = [new TandemPumpProfile { Name = "Default", InsulinDuration = insulinDuration, TDependentSegs = [.. segments] }],
            },
            CgmSettings = cgm,
        }, TandemTestClock.Now)!.Store["Default"];

    private static TandemPumpProfileSegment Segment(int start, int? basalRate = 1000, int isf = 50, int carbRatio = 10000) =>
        new() { StartTime = start, BasalRate = basalRate, Isf = isf, CarbRatio = carbRatio, TargetBg = 110 };

    public static TheoryData<TandemPumpCgmSettings?> WithoutBothLimits =>
    [
        null,
        new TandemPumpCgmSettings(),
        new TandemPumpCgmSettings { LowGlucoseAlertMgPerDl = 70 },
        new TandemPumpCgmSettings { HighGlucoseAlertMgPerDl = 180 },
    ];

    [Theory]
    [MemberData(nameof(WithoutBothLimits))]
    public void ProfileMapper_gives_no_target_when_the_pump_does_not_state_both_sides(TandemPumpCgmSettings? cgm)
    {
        var data = MapOne(cgm, 300, Segment(0));

        data.TargetLow.Should().BeEmpty();
        data.TargetHigh.Should().BeEmpty();
    }

    [Fact]
    public void ProfileMapper_gives_no_schedule_of_a_setting_one_segment_lacks_and_keeps_the_others()
    {
        MapOne(null, 0, Segment(0), Segment(60)).Dia.Should().BeNull();

        var noRatio = MapOne(null, 300, Segment(0), Segment(60, carbRatio: 0));
        noRatio.CarbRatio.Should().BeEmpty();
        noRatio.Sens.Should().HaveCount(2);

        MapOne(null, 300, Segment(0, isf: 0), Segment(60)).Sens.Should().BeEmpty();
        MapOne(null, 300, Segment(0, basalRate: null), Segment(60)).Basal.Should().BeEmpty();
        MapOne(null, 300, Segment(0, basalRate: 0), Segment(60)).Basal.Select(b => b.Value).Should().Equal(0, 1);
    }

    /// <summary>
    /// Settings as the vendor writes them: the active profile named by its id and not its place, a segment on the
    /// half hour, and two segments of 0 U/h, one of them at midnight.
    /// </summary>
    [Fact]
    public void ProfileMapper_reads_every_segment_of_the_vendors_settings_in_its_own_units()
    {
        var settings = JsonSerializer.Deserialize<TandemPumpSettings>("""
            {
              "profiles": {"activeIdp": 1, "profile": [
                {"name": "Old", "idp": 4, "insulinDuration": 300, "timeDependentSegments": []},
                {"name": "Daily", "idp": 1, "insulinDuration": 270, "timeDependentSegments": [
                  {"startTime": 0, "basalRate": 0, "isf": 50, "carbRatio": 12000, "targetBg": 110},
                  {"startTime": 390, "basalRate": 675, "isf": 45, "carbRatio": 9500, "targetBg": 110},
                  {"startTime": 720, "basalRate": 0, "isf": 40, "carbRatio": 8000, "targetBg": 110}]}]},
              "cgmSettings": {"highGlucoseAlertMgPerDl": 200, "lowGlucoseAlertMgPerDl": 80}
            }
            """);
        var now = new DateTime(2026, 5, 14, 10, 0, 0, DateTimeKind.Utc);

        var profile = new TandemProfileMapper(NullLogger.Instance).Map(settings, now)!;

        profile.Mills.Should().Be(new DateTimeOffset(now).ToUnixTimeMilliseconds());
        profile.DefaultProfile.Should().Be("Daily");
        var daily = profile.Store["Daily"];
        daily.Dia.Should().Be(4.5);
        Segments(daily.Basal).Should().Equal(("00:00", 0, 0), ("06:30", 23_400, 0.675), ("12:00", 43_200, 0));
        Segments(daily.Sens).Should().Equal(("00:00", 0, 50), ("06:30", 23_400, 45), ("12:00", 43_200, 40));
        Segments(daily.CarbRatio).Should().Equal(("00:00", 0, 12), ("06:30", 23_400, 9.5), ("12:00", 43_200, 8));
        Segments(daily.TargetLow).Should().Equal(("00:00", 0, 80));
        Segments(daily.TargetHigh).Should().Equal(("00:00", 0, 200));

        static IEnumerable<(string, int?, double)> Segments(IEnumerable<TimeValue> values) =>
            values.Select(value => (value.Time, value.TimeAsSeconds, value.Value));
    }

    private static TandemEventBuilder Exercise(long at, uint seqNum, byte action, byte choice = 0, byte stoppedByTimer = 0) =>
        new TandemEventBuilder(229, Raw + at, seqNum).UInt8(1, action).UInt8(10, choice).UInt8(11, stoppedByTimer);

    private static List<StateSpan> MapExercises(params TandemEventBuilder[] events) =>
        new TandemUserModeMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare)
            .Map(TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(events)));

    [Fact]
    public void An_exercise_is_named_by_its_start_while_it_runs_and_after_it_ends()
    {
        var running = MapExercises(Exercise(0, 1, 3)).Single();
        var ended = MapExercises(Exercise(0, 1, 3), Exercise(3600, 2, 4)).Single();

        running.OriginalId.Should().Be("tandem_usermode_1");
        ended.OriginalId.Should().Be(running.OriginalId);
        ended.EndTimestamp.Should().Be(Time.ToUtc(Raw + 3600));
    }

    [Fact]
    public void Stopping_every_mode_ends_a_running_exercise() =>
        MapExercises(Exercise(0, 1, 3), Exercise(3600, 2, 5)).Should().ContainSingle()
            .Which.EndTimestamp.Should().Be(Time.ToUtc(Raw + 3600));

    [Fact]
    public void A_second_start_with_no_stop_before_it_ends_the_first_exercise()
    {
        var spans = MapExercises(Exercise(0, 1, 3, choice: 1), Exercise(1800, 2, 3), Exercise(3600, 3, 4, stoppedByTimer: 1));

        spans.Select(s => (s.OriginalId, s.StartTimestamp, s.EndTimestamp, s.State)).Should().Equal(
            ("tandem_usermode_1", Time.ToUtc(Raw), Time.ToUtc(Raw + 1800), "Exercise (Timed)"),
            ("tandem_usermode_2", Time.ToUtc(Raw + 1800), Time.ToUtc(Raw + 3600), "Exercise (Stopped by timer)"));
    }

    [Theory]
    [InlineData(0, 0, "Exercise")]
    [InlineData(1, 0, "Exercise (Timed)")]
    [InlineData(0, 1, "Exercise (Stopped by timer)")]
    [InlineData(1, 1, "Exercise (Timed) (Stopped by timer)")]
    public void The_state_says_whether_the_exercise_was_timed_and_whether_its_timer_stopped_it(int choice, int stoppedByTimer, string state) =>
        MapExercises(Exercise(0, 1, 3, (byte)choice), Exercise(3600, 2, 4, stoppedByTimer: (byte)stoppedByTimer)).Single().State.Should().Be(state);

    [Fact]
    public void A_running_exercise_is_not_stopped_by_a_timer()
    {
        var timedStart = Exercise(0, 1, 3, choice: 1, stoppedByTimer: 1);

        MapExercises(timedStart).Single().State.Should().Be("Exercise (Timed)");
        MapExercises(timedStart, Exercise(1800, 2, 3, stoppedByTimer: 1))[0].State.Should().Be("Exercise (Timed)");
    }

    [Theory]
    [InlineData(null, "tandem_usermode_5", true)]
    [InlineData(null, "tandem_usermode_3-5", true)]
    [InlineData(null, "tandem_usermode_5_6", false)]
    [InlineData(null, "tandem_usermode_1111111.5", false)]
    [InlineData(null, "tandem_basal_5", false)]
    [InlineData(null, "tandem_usermode_", false)]
    [InlineData("1111111", "tandem_usermode_1111111.5", true)]
    [InlineData("1111111", "tandem_usermode_1111111.3-5", true)]
    [InlineData("1111111", "tandem_usermode_1111111.5_1111111.6", false)]
    [InlineData("1111111", "tandem_usermode_2222222.5", false)]
    [InlineData("1111111", "tandem_usermode_5", false)]
    public void An_exercise_id_names_its_pump(string? serial, string legacyId, bool named)
    {
        var pump = serial is null ? TandemPumpKey.Bare("a") : new TandemPumpKey("b", serial);

        TandemUserModeMapper.IsExerciseOf(pump, legacyId).Should().Be(named);
    }

    [Fact]
    public void UserModeMapper_ignores_sleep_mode_events()
    {
        // Control-IQ Sleep-mode events no longer produce a span: StateSpanCategory.Sleep was
        // removed (sleep now lives in the sleep_sessions tables). A lone sleep start/stop pair
        // yields no state spans.
        var start = new TandemEventBuilder(229, Raw, seqNum: 1)
            .UInt8(1, 1)  // RequestedAction -> "Start Sleep"
            .UInt8(7, 1); // SleepStartedByGUI -> "TRUE"
        var stop = new TandemEventBuilder(229, Raw + 3600, seqNum: 2)
            .UInt8(1, 2); // RequestedAction -> "Stop Sleep"
        var events = TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(start, stop));

        var spans = new TandemUserModeMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(events);

        spans.Should().BeEmpty();
    }

    [Fact]
    public void UserModeMapper_leaves_unmatched_start_open()
    {
        var start = new TandemEventBuilder(229, Raw, seqNum: 1).UInt8(1, 3); // "Start Exercise"
        var spans = new TandemUserModeMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare)
            .Map(TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(start)));

        spans.Should().ContainSingle();
        spans[0].Category.Should().Be(StateSpanCategory.Exercise);
        spans[0].EndTimestamp.Should().BeNull();
    }
}
