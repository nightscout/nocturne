using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.GlookoXt.Tests.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.GlookoXt.Tests.Mappers;

public class GlookoXtExportMapperTests
{
    private static readonly DateTime Noon = new(2026, 9, 6, 12, 0, 0, DateTimeKind.Utc);

    private readonly GlookoXtExportMapper _mapper = new(NullLogger.Instance, TimeProvider.System);
    private readonly GlookoXtExport _export = GlookoXtExportParser.Parse(GlookoXtExportParserTests.SampleCsv);

    [Fact]
    public void PumpModes_BecomeSpansWithTheirDuration()
    {
        var batch = Map(_export);

        var modes = batch.StateSpans.Where(s => s.OriginalId!.Contains("_mode_")).ToList();
        modes.Should().HaveCount(2);
        var attempting = modes.Single(s => s.State == PumpModeState.Limited.ToString());
        attempting.EndTimestamp.Should().Be(attempting.StartTimestamp.AddMilliseconds(103_000));
        attempting.Category.Should().Be(StateSpanCategory.PumpMode);
        attempting.Metadata!["label"].Should().Be("Attempting");
        modes.Single(s => s.State == PumpModeState.Automatic.ToString()).Metadata!["label"].Should().Be("Closed loop");
    }

    /// <summary>The same two modes that the Glooko connector stores for them.</summary>
    [Fact]
    public void BoostAndEaseOff_ArePumpModes()
    {
        var batch = Map(_export);

        batch.StateSpans.Should().OnlyContain(s => s.Category == StateSpanCategory.PumpMode);
        var boost = batch.StateSpans.Single(s => s.State == nameof(PumpModeState.Boost));
        boost.EndTimestamp.Should().Be(boost.StartTimestamp.AddHours(1));
        batch.StateSpans.Should().ContainSingle(s => s.State == nameof(PumpModeState.EaseOff));
    }

    [Fact]
    public void AnOverrideThatIsNotKnown_IsLeftOut()
    {
        Map(Rows((0, 60, "pumpSettingsOverride - hibernate"))).StateSpans.Should().BeEmpty();
    }

    [Fact]
    public void AutomaticIsCutDuringBoost_SoThatThePumpIsInOneModeAtATime()
    {
        Spans(Rows((0, 240, Loop), (60, 30, Boost), (120, 30, "pumpSettingsOverride - easeOff"))).Should().Equal(
            ("Automatic", 0, 60), ("Boost", 60, 90), ("Automatic", 90, 120), ("EaseOff", 120, 150), ("Automatic", 150, 240));
    }

    /// <summary>Boost adjusts a loop that runs, so what says that it does not run is what the person must see.</summary>
    [Theory]
    [InlineData("pumpMode - Suspended", "Suspended")]
    [InlineData("pumpMode - Attempting", "Limited")]
    public void ASuspensionOrALostLoop_IsWholeDuringBoost(string row, string state)
    {
        Spans(Rows((0, 60, Boost), (20, 10, row))).Should().Equal(
            ("Boost", 0, 20), (state, 20, 30), ("Boost", 30, 60));
    }

    [Theory]
    [InlineData(0, 60, 0, 90)]
    [InlineData(0, 60, 0, 60)]
    [InlineData(10, 20, 0, 60)]
    public void AModeThatBoostCovers_IsNotStored(int from, int minutes, int boostFrom, int boostMinutes)
    {
        Spans(Rows((from, minutes, Loop), (boostFrom, boostMinutes, Boost)))
            .Should().Equal(("Boost", boostFrom, boostFrom + boostMinutes));
    }

    [Fact]
    public void AModeThatOnlyTouchesBoost_IsNotCut()
    {
        Spans(Rows((0, 60, Loop), (60, 30, Boost), (90, 60, Loop))).Should().Equal(
            ("Automatic", 0, 60), ("Boost", 60, 90), ("Automatic", 90, 150));
    }

    [Fact]
    public void EachPieceOfACutMode_KeepsItsOwnKeyOnEverySync()
    {
        var export = Rows((0, 240, Loop), (60, 30, Boost));

        var first = Map(export).StateSpans.Select(s => s.OriginalId).ToList();
        var second = Map(export).StateSpans.Select(s => s.OriginalId).ToList();

        first.Should().OnlyHaveUniqueItems().And.HaveCount(3);
        second.Should().Equal(first);
        first.Should().Contain(Map(Rows((0, 240, Loop))).StateSpans.Single().OriginalId, "Boost can reach Glooko XT after the mode");
    }

    /// <summary>Glooko XT can send the Boost, or more of it, after the mode was stored.</summary>
    [Fact]
    public void WhatALongerBoostTakesFromTheStoredPieces_IsNamed()
    {
        var before = Map(Rows((0, 240, Loop), (60, 30, Boost)));
        var after = Map(Rows((0, 240, Loop), (60, 180, Boost)));

        var kept = after.StateSpans.Concat(after.CoveredModes).Select(s => s.OriginalId);
        kept.Should().Contain(before.StateSpans.Select(s => s.OriginalId));
        after.CoveredModes.Should().OnlyContain(s => s.EndTimestamp == s.StartTimestamp);
    }

    [Fact]
    public void AModeThatGrows_KeepsItsKey()
    {
        Map(Rows((0, 60, Loop))).StateSpans.Single().OriginalId
            .Should().Be(Map(Rows((0, 240, Loop))).StateSpans.Single().OriginalId);
    }

    [Fact]
    public void TwoRowsOfOneModeInOneMinute_AreTheLongerOne()
    {
        Spans(Rows((0, 1, Loop), (0, 60, Loop), (0, 2, Loop))).Should().Equal(("Automatic", 0, 60));
    }

    /// <summary>An open mode would cover all that follows.</summary>
    [Fact]
    public void AModeWithNoLength_OrInTheHourThatTheClockRepeats_IsLeftOut()
    {
        var export = new GlookoXtExport
        {
            Rows =
            [
                new() { TimestampUtc = Noon, Event = Loop },
                new() { TimestampUtc = Noon, DurationMs = 0, Event = Boost },
                new() { TimestampUtc = Noon, DurationMs = 60_000, Event = Loop, TimeIsAmbiguous = true },
                new() { TimestampUtc = Noon, Event = "ReservoirChange", TimeIsAmbiguous = true },
            ],
        };

        var batch = Map(export);

        batch.StateSpans.Should().BeEmpty();
        batch.DeviceEvents.Should().ContainSingle();
    }

    /// <summary>The rows beside the window only cut its modes; the step they start in stores them.</summary>
    [Fact]
    public void OnlyWhatStartsInTheWindow_IsMapped_WithEachOfItsPieces()
    {
        var export = Rows((0, 90, Loop), (100, 200, Loop), (190, 30, Boost), (10, 0, "ReservoirChange"), (180, 0, "ReservoirChange"));

        var batch = Map(export, Noon.AddMinutes(60), Noon.AddMinutes(180));

        batch.StateSpans.Select(s => (s.StartTimestamp - Noon).TotalMinutes).Should().Equal(100, 220);
        batch.DeviceEvents.Should().BeEmpty();
        GlookoXtExportMapper.LatestModeEnd(export, Noon.AddMinutes(60), Noon.AddMinutes(180)).Should().Be(Noon.AddMinutes(300));
    }

    /// <summary>Glooko XT did not say what the pump did then, so the timeline and the reports show no mode.</summary>
    [Fact]
    public void AGapBetweenModes_StaysEmpty()
    {
        Spans(Rows((0, 60, Loop), (180, 60, Loop))).Should().Equal(("Automatic", 0, 60), ("Automatic", 180, 240));
    }

    [Theory]
    [InlineData("Closed loop", PumpModeState.Automatic)]
    [InlineData("Attempting", PumpModeState.Limited)]
    [InlineData("Manual", PumpModeState.Manual)]
    [InlineData("Open loop", PumpModeState.Manual)]
    [InlineData("Suspended", PumpModeState.Suspended)]
    [InlineData("Off", PumpModeState.Off)]
    [InlineData("Pining", PumpModeState.Limited)]
    public void ModeState_NamesEveryStateThePumpReports(string label, PumpModeState expected)
    {
        GlookoXtExportMapper.ModeState(label).Should().Be(expected);
    }

    [Fact]
    public void SafetyAlert_BecomesACgmHazardWithTheReading()
    {
        var batch = Map(_export);

        var alert = batch.SystemEvents.Single(e => e.Code == "safety_low");
        alert.EventType.Should().Be(SystemEventType.Hazard);
        alert.Category.Should().Be(SystemEventCategory.Cgm);
        alert.Metadata!["mgdl"].Should().Be(69.0);
    }

    [Fact]
    public void OtherAlarm_IsUnclassifiedInfo_AndOcclusionIsLeftToTheRecordStream()
    {
        var batch = Map(_export);

        var other = batch.SystemEvents.Should().ContainSingle(e => e.Code == "AlarmOther").Subject;
        other.Category.Should().Be(SystemEventCategory.Pump);
        other.EventType.Should().Be(SystemEventType.Info, "Glooko XT keeps no detail for it, so it cannot warn of anything specific");
        other.Description.Should().Contain("not reported");
        batch.SystemEvents.Should().NotContain(e => e.Code == "AlarmOcclusion");
    }

    [Fact]
    public void ReservoirChange_IsADeviceEvent_AndDailyTotalsAreIgnored()
    {
        var batch = Map(_export);

        batch.DeviceEvents.Should().ContainSingle().Which.EventType.Should().Be(DeviceEventType.ReservoirChange);
        batch.Notes.Should().BeEmpty();
    }

    [Fact]
    public void PumpSettings_BecomeAProfile()
    {
        var batch = Map(_export);

        var profile = batch.Profiles.Should().ContainSingle().Subject;
        profile.Id.Should().Be("glookoxt_settings_1789814335895");
        profile.DefaultProfile.Should().Be("1");
        profile.IsExternallyManaged.Should().BeTrue();
        profile.EnteredBy.Should().Be("mylife YpsoPump");
        var data = profile.Store["1"];
        data.Dia.Should().Be(2.5);
        data.Basal.Select(b => (b.Time, b.Value)).Should().Equal([("00:00", 0.8), ("08:00", 0.7)]);
        data.CarbRatio.Single().Value.Should().Be(10);
        data.Sens.Single().Value.Should().Be(40);
        data.TargetLow.Single().Value.Should().Be(90, "the low and high limits are for reports, not for the loop");
        data.TargetHigh.Single().Value.Should().Be(90);
    }

    [Fact]
    public void PumpSettingsThatNameNoGlucoseUnit_AreLeftOut()
    {
        var export = GlookoXtExportParser.Parse(GlookoXtExportParserTests.SampleCsv.Replace(",\"\"bg\"\":\"\"mg/dl\"\"", ""));

        Map(export).Profiles.Should().BeEmpty();
    }

    [Fact]
    public void ARowSeenTwice_IsMappedOnce()
    {
        var twice = new GlookoXtExport { Rows = [.. _export.Rows, .. _export.Rows] };

        var once = Map(_export);
        var doubled = Map(twice);

        doubled.StateSpans.Select(s => s.OriginalId).Should().Equal(once.StateSpans.Select(s => s.OriginalId));
        doubled.SystemEvents.Should().HaveCount(once.SystemEvents.Count);
        doubled.DeviceEvents.Should().HaveCount(once.DeviceEvents.Count);
        doubled.Profiles.Should().HaveCount(once.Profiles.Count);
    }

    private const string Loop = "pumpMode - Closed loop";
    private const string Boost = "pumpSettingsOverride - boost";

    private GlookoXtMappedBatch Map(GlookoXtExport export, DateTime from = default, DateTime? to = null)
    {
        var batch = new GlookoXtMappedBatch();
        _mapper.Map([export], from, to ?? DateTime.MaxValue, GlucoseUnit.MgDl, batch);
        return batch;
    }

    /// <summary>Rows that start some minutes after noon and last some minutes.</summary>
    private static GlookoXtExport Rows(params (int From, int Minutes, string Event)[] rows) => new()
    {
        Rows =
        [
            .. rows.Select(r => new GlookoXtExportRow
            {
                TimestampUtc = Noon.AddMinutes(r.From), DurationMs = r.Minutes * 60_000L, Event = r.Event,
            }),
        ],
    };

    private List<(string? State, double From, double To)> Spans(GlookoXtExport export) =>
    [
        .. Map(export).StateSpans.OrderBy(s => s.StartTimestamp)
            .Select(s => (s.State, (s.StartTimestamp - Noon).TotalMinutes, (s.EndTimestamp!.Value - Noon).TotalMinutes)),
    ];
}
