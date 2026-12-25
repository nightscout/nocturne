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

    /// <summary>A Boost that cuts it can lie before the rows that were read.</summary>
    [Fact]
    public void AModeThatStartsBeforeTheWindow_IsLeftOut()
    {
        Map(Rows((0, 60, Loop), (60, 60, Loop)), Noon.AddMinutes(30)).StateSpans
            .Should().ContainSingle().Which.StartTimestamp.Should().Be(Noon.AddMinutes(60));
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
        data.TargetLow.Single().Value.Should().Be(70, "the pump's own band outranks the single target");
        data.TargetHigh.Single().Value.Should().Be(180);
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

        doubled.Total.Should().Be(once.Total);
    }

    private const string Loop = "pumpMode - Closed loop";
    private const string Boost = "pumpSettingsOverride - boost";

    private GlookoXtMappedBatch Map(GlookoXtExport export, DateTime from = default)
    {
        var batch = new GlookoXtMappedBatch();
        _mapper.Map([export], from, GlucoseUnit.MgDl, batch);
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
