using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// Covers <see cref="GlookoSettingsProfileMapper"/> — the SSV2 <c>pumps/settings</c> → Nocturne Profile
/// mapping (segment seconds-of-day conversion, mg/dL × 100 scaling, DIA-in-seconds, current-profile
/// selection, soft-delete skip), the SSV2-native replacement for the v3 devices_and_settings profile source.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoSettingsProfileMapperTests
{
    private const string ConnectorSource = "glooko-connector";
    private readonly GlookoSettingsProfileMapper _mapper;

    public GlookoSettingsProfileMapperTests()
    {
        _mapper = new GlookoSettingsProfileMapper(ConnectorSource, Mock.Of<ILogger>(), TimeProvider.System);
    }

    /// <summary>Builds a settings record matching the live shape from the task brief.</summary>
    internal static GlookoSsv2PumpSettings Sample(
        string guid = "f6b48506-0000-0000-0000-000000000000",
        string timestamp = "2025-05-12T03:19:49.859Z",
        bool softDeleted = false,
        double activeInsulinTime = 10800,
        bool basalCurrent = true,
        bool bolusCurrent = true) => new()
        {
            Guid = guid,
            PumpTimestamp = timestamp,
            SoftDeleted = softDeleted,
            ActiveInsulinTime = activeInsulinTime,
            BasalSettings =
        [
            new GlookoSsv2BasalSettings
            {
                IsCurrent = basalCurrent,
                ProfileId = "1",
                ProfileName = "1",
                Segments = [new GlookoSsv2BasalSegment { Start = 0, End = 86399, SegmentId = "0", Rate = 1 }],
            },
        ],
            BolusSettings =
        [
            new GlookoSsv2BolusSettings
            {
                Current = bolusCurrent,
                ProfileId = "Bolus Program",
                ProfileName = "Bolus Program",
                InsulinToCarbRatioSegments =
                    [new GlookoSsv2CarbRatioSegment { Start = 0, End = 86399, SegmentId = "0", InsulinToCarbsRatio = 20 }],
                IsfSegments =
                    [new GlookoSsv2IsfSegment { Start = 0, End = 86399, SegmentId = "0", InsulinSensitivityFactor = 9008 }],
                TargetBgSegments =
                    [new GlookoSsv2TargetBgSegment { Start = 0, End = 86399, SegmentId = "0", TargetBg = 10809 }],
            },
        ],
        };

    [Fact]
    public void TransformSettingsToProfile_MapsBasalCarbRatioIsfAndTarget()
    {
        var profile = _mapper.TransformSettingsToProfile([Sample()]);

        profile.Should().NotBeNull();
        profile!.Units.Should().Be("mg/dL");
        profile.EnteredBy.Should().Be("Glooko");
        profile.IsExternallyManaged.Should().BeTrue();
        profile.Store.Keys.Should().BeEquivalentTo("1");
        profile.Store["1"].Units.Should().Be("mg/dL");

        var basal = profile.Store["1"].Basal;
        basal.Should().HaveCount(1);
        basal[0].Value.Should().Be(1);              // rate U/hr passed through
        basal[0].Time.Should().Be("00:00");         // start 0 sec → midnight
        basal[0].TimeAsSeconds.Should().Be(0);

        var bolus = profile.Store["1"];
        bolus.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(20);    // g/U passed through
        bolus.Sens.Should().ContainSingle().Which.Value.Should().Be(90.08);      // 9008 / 100
        bolus.TargetLow.Should().ContainSingle().Which.Value.Should().Be(108.09); // 10809 / 100
        bolus.TargetHigh.Should().ContainSingle().Which.Value.Should().Be(108.09);
    }

    [Fact]
    public void TransformSettingsToProfile_ConvertsSecondsOfDayToSegmentTimes()
    {
        var record = Sample();
        record.BasalSettings![0].Segments =
        [
            new GlookoSsv2BasalSegment { Start = 0, End = 23399, Rate = 1 },
            new GlookoSsv2BasalSegment { Start = 23400, End = 86399, Rate = 0.8 }, // 23400s = 06:30
        ];

        var profile = _mapper.TransformSettingsToProfile([record]);

        var basal = profile!.Store["1"].Basal;
        basal.Should().HaveCount(2);
        basal[1].Time.Should().Be("06:30");
        basal[1].TimeAsSeconds.Should().Be(23400);
        basal[1].Value.Should().Be(0.8);
    }

    [Fact]
    public void TransformSettingsToProfile_ConvertsDiaFromSeconds()
    {
        var profile = _mapper.TransformSettingsToProfile([Sample(activeInsulinTime: 10800)]);

        profile!.Store["1"].Dia.Should().Be(3.0);   // 10800s / 3600
    }

    [Fact]
    public void TransformSettingsToProfile_ZeroActiveInsulinTime_HasNoDia()
    {
        var profile = _mapper.TransformSettingsToProfile([Sample(activeInsulinTime: 0)]);

        profile!.Store["1"].Dia.Should().BeNull();
    }

    [Fact]
    public void TransformSettingsToProfile_PicksRecordWithCurrentProgram()
    {
        // Older record flagged current; newer record not current → the current one wins despite older ts.
        var current = Sample(guid: "current", timestamp: "2025-01-01T00:00:00.000Z", basalCurrent: true, bolusCurrent: true);
        current.BasalSettings![0].ProfileName = "ActiveProg";
        var notCurrent = Sample(guid: "stale", timestamp: "2025-09-09T00:00:00.000Z", basalCurrent: false, bolusCurrent: false);
        notCurrent.BasalSettings![0].ProfileName = "StaleProg";

        var profile = _mapper.TransformSettingsToProfile([notCurrent, current]);

        // Id uses the v3-compatible glooko_{mills} scheme; picking the "current" record is proven by the
        // ActiveProg store/default below and the 2025-01-01 StartDate (not the stale 2025-09-09 record).
        profile!.Id.Should().Be($"glooko_{profile.Mills}");
        profile.StartDate.Should().StartWith("2025-01-01");
        profile.Store.Should().ContainKey("ActiveProg");
        profile.DefaultProfile.Should().Be("ActiveProg");
    }

    /// <summary>A kind of program that a snapshot does not hold says nothing about whether it is current.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransformSettingsToProfile_ACurrentBasalProgramAlone_BeatsANewerSnapshotWithoutOne(bool newerHasBasal)
    {
        var current = Sample(timestamp: "2025-01-01T00:00:00.000Z");
        current.BolusSettings = null;
        var newer = Sample(timestamp: "2025-09-09T00:00:00.000Z", basalCurrent: false, bolusCurrent: false);
        if (newerHasBasal)
            newer.BolusSettings = null;
        else
            newer.BasalSettings = null;

        _mapper.TransformSettingsToProfile([newer, current])!.StartDate.Should().StartWith("2025-01-01");
    }

    [Fact]
    public void TransformSettingsToProfile_ProgramsMeetByTheirName_NotByTheirIdOfAnotherList()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: false, id: "1"), Basal("Night", current: true, id: "2")];
        record.BolusSettings = [Bolus("Day", carbRatio: 10, id: "7"), Bolus("Night", carbRatio: 15, id: "8")];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Store.Select(p => (p.Key, p.Value.CarbRatio.Single().Value)).Should().BeEquivalentTo([("Day", 10.0), ("Night", 15.0)]);
        profile.DefaultProfile.Should().Be("Night");
    }

    [Fact]
    public void TransformSettingsToProfile_NoCurrentBasalProgram_TakesTheNameOfTheCurrentBolusProgram()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: false, id: "1"), Basal("Night", current: false, id: "2")];
        record.BolusSettings = [Bolus("Night", carbRatio: 15, id: "8")];
        record.BolusSettings[0].Current = true;

        _mapper.TransformSettingsToProfile([record])!.DefaultProfile.Should().Be("Night");
    }

    [Fact]
    public void TransformSettingsToProfile_NoCurrentFlag_PicksLatestByTimestamp()
    {
        var older = Sample(guid: "older", timestamp: "2025-01-01T00:00:00.000Z", basalCurrent: false, bolusCurrent: false);
        var newer = Sample(guid: "newer", timestamp: "2025-09-09T00:00:00.000Z", basalCurrent: false, bolusCurrent: false);

        var profile = _mapper.TransformSettingsToProfile([older, newer]);

        profile!.Id.Should().Be($"glooko_{profile.Mills}");
        profile.StartDate.Should().StartWith("2025-09-09", "the latest-by-timestamp record is selected");
    }

    [Fact]
    public void TransformSettingsToProfile_SkipsSoftDeletedRecords()
    {
        var deleted = Sample(guid: "deleted", softDeleted: true);

        var profile = _mapper.TransformSettingsToProfile([deleted]);

        profile.Should().BeNull();
    }

    [Fact]
    public void TransformSettingsToProfile_DefaultProfileFromCurrentBasalProgram()
    {
        var record = Sample();
        record.BasalSettings![0].ProfileName = "Weekday";

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.DefaultProfile.Should().Be("Weekday");
    }

    [Fact]
    public void TransformSettingsToProfile_StableId_MatchesV3Scheme()
    {
        var first = _mapper.TransformSettingsToProfile([Sample()]);
        var second = _mapper.TransformSettingsToProfile([Sample()]);

        // glooko_{mills} (same scheme as the v3 GlookoProfileMapper) so a v3↔SSV2 path switch upserts the
        // same Profile row rather than duplicating; deterministic across repeated syncs of one snapshot.
        first!.Id.Should().Be($"glooko_{first.Mills}").And.NotContain("settings");
        first.Id.Should().Be(second!.Id);
    }

    [Fact]
    public void TransformSettingsToProfile_NullTargetLowHigh_UsesSingleTargetForBoth()
    {
        var record = Sample();
        record.BolusSettings![0].TargetBgSegments =
        [
            new GlookoSsv2TargetBgSegment { Start = 0, End = 86399, TargetBg = 10809, TargetBgLow = null, TargetBgHigh = null },
        ];

        var profile = _mapper.TransformSettingsToProfile([record]);

        var bolus = profile!.Store["1"];
        bolus.TargetLow[0].Value.Should().Be(108.09);
        bolus.TargetHigh[0].Value.Should().Be(108.09);
    }

    [Theory]
    [InlineData(11000.0, 0.0, 0.0, 110.0, 110.0)]
    [InlineData(11000.0, 9000.0, 0.0, 90.0, 110.0)]
    [InlineData(11000.0, 0.0, 12000.0, 110.0, 120.0)]
    [InlineData(null, 9000.0, 12000.0, 90.0, 120.0)]
    [InlineData(0.0, 9000.0, 12000.0, 90.0, 120.0)]
    public void TransformSettingsToProfile_ATargetSideOfZero_TakesTheSingleTarget(
        double? target, double? low, double? high, double expectedLow, double expectedHigh)
    {
        var program = WithTargets(new GlookoSsv2TargetBgSegment { TargetBg = target, TargetBgLow = low, TargetBgHigh = high });

        program.TargetLow.Should().ContainSingle().Which.Value.Should().Be(expectedLow);
        program.TargetHigh.Should().ContainSingle().Which.Value.Should().Be(expectedHigh);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(0.0, 0.0, 0.0)]
    [InlineData(null, 9000.0, null)]
    [InlineData(0.0, 0.0, 12000.0)]
    public void TransformSettingsToProfile_ASegmentWithoutBothSides_IsNoTarget(double? target, double? low, double? high)
    {
        var program = WithTargets(
            new GlookoSsv2TargetBgSegment { Start = 0, TargetBg = 11000 },
            new GlookoSsv2TargetBgSegment { Start = 3600, TargetBg = target, TargetBgLow = low, TargetBgHigh = high });

        program.TargetLow.Should().ContainSingle().Which.TimeAsSeconds.Should().Be(0);
        program.TargetHigh.Should().ContainSingle().Which.TimeAsSeconds.Should().Be(0);
    }

    private ProfileData WithTargets(params GlookoSsv2TargetBgSegment[] segments)
    {
        var record = Sample();
        record.BolusSettings![0].TargetBgSegments = segments;
        return _mapper.TransformSettingsToProfile([record])!.Store["1"];
    }

    [Fact]
    public void TransformSettingsToProfile_ASensitivityOrCarbRatioOfZero_IsNotStored()
    {
        var record = Sample();
        record.BolusSettings![0].IsfSegments =
            [new GlookoSsv2IsfSegment { InsulinSensitivityFactor = 9008 }, new GlookoSsv2IsfSegment { Start = 3600 }];
        record.BolusSettings[0].InsulinToCarbRatioSegments =
            [new GlookoSsv2CarbRatioSegment { InsulinToCarbsRatio = 20 }, new GlookoSsv2CarbRatioSegment { Start = 3600 }];

        var program = _mapper.TransformSettingsToProfile([record])!.Store["1"];

        program.Sens.Should().ContainSingle().Which.Value.Should().Be(90.08);
        program.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(20);
    }

    private static GlookoSsv2BasalSettings Basal(string name, bool current, int? rate = null, string? id = null) => new()
    {
        IsCurrent = current,
        ProfileId = id ?? name,
        ProfileName = name,
        Segments = [new GlookoSsv2BasalSegment { Start = 0, End = 86399, Rate = rate ?? 1 }],
    };

    private static GlookoSsv2BolusSettings Bolus(string name, int carbRatio, string? id = null) => new()
    {
        ProfileId = id ?? name,
        ProfileName = name,
        InsulinToCarbRatioSegments =
            [new GlookoSsv2CarbRatioSegment { Start = 0, End = 86399, InsulinToCarbsRatio = carbRatio }],
        IsfSegments =
            [new GlookoSsv2IsfSegment { Start = 0, End = 86399, InsulinSensitivityFactor = 9008 }],
        TargetBgSegments =
            [new GlookoSsv2TargetBgSegment { Start = 0, End = 86399, TargetBg = 10809 }],
    };

    [Fact]
    public void TransformSettingsToProfile_OneGlobalBolusProfile_GoesToEveryBasalProgram()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Weekday", current: true), Basal("Weekend", current: false)];
        record.BolusSettings = [Bolus("Profile", carbRatio: 12)];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Store.Keys.Should().BeEquivalentTo("Weekday", "Weekend");
        foreach (var program in profile.Store.Values)
        {
            program.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(12);
            program.Sens.Should().ContainSingle().Which.Value.Should().Be(90.08);
            program.TargetLow.Should().ContainSingle().Which.Value.Should().Be(108.09);
            program.TargetHigh.Should().ContainSingle().Which.Value.Should().Be(108.09);
        }
        profile.DefaultProfile.Should().Be("Weekday");
    }

    [Fact]
    public void TransformSettingsToProfile_SendsTheWholeDocument_UnderOneIdWithEveryProgramTheSnapshotHolds()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: true), Basal("Night", current: false), Basal("Sick", current: false)];
        record.BolusSettings = [Bolus("Day", carbRatio: 10)];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Id.Should().Be($"glooko_{profile.Mills}");
        profile.Store.Keys.Should().BeEquivalentTo("Day", "Night", "Sick");
    }

    [Fact]
    public void TransformSettingsToProfile_BolusProfilesNamedLikeBasalPrograms_StayWithTheirOwn()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: true), Basal("Night", current: false)];
        record.BolusSettings = [Bolus("Day", carbRatio: 10), Bolus("Night", carbRatio: 15)];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        profile.Store["Day"].CarbRatio.Single().Value.Should().Be(10);
        profile.Store["Night"].CarbRatio.Single().Value.Should().Be(15);
    }

    [Fact]
    public void TransformSettingsToProfile_GlobalBolusProfile_DoesNotOverwriteAScheduleABasalProgramHas()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: true), Basal("Night", current: false)];
        record.BolusSettings = [Bolus("Day", carbRatio: 10), Bolus("Profile", carbRatio: 99)];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        profile.Store["Day"].CarbRatio.Single().Value.Should().Be(10);
        profile.Store["Night"].CarbRatio.Single().Value.Should().Be(99);
    }

    [Fact]
    public void TransformSettingsToProfile_GlobalBolusProfile_LeavesSchedulesItDoesNotCarryEmpty()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: true)];
        record.BolusSettings =
        [
            new GlookoSsv2BolusSettings
            {
                ProfileName = "Profile",
                InsulinToCarbRatioSegments =
                    [new GlookoSsv2CarbRatioSegment { Start = 0, End = 86399, InsulinToCarbsRatio = 12 }],
            },
        ];

        var profile = _mapper.TransformSettingsToProfile([record]);

        var program = profile!.Store["Day"];
        program.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(12);
        program.Sens.Should().BeEmpty();
        program.TargetLow.Should().BeEmpty();
        program.TargetHigh.Should().BeEmpty();
    }

    [Fact]
    public void TransformSettingsToProfile_TwoUnmatchedBolusProfiles_StayAsTheirOwnEntries()
    {
        var record = Sample();
        record.BasalSettings = [Basal("Day", current: true)];
        record.BolusSettings = [Bolus("Profile A", carbRatio: 10), Bolus("Profile B", carbRatio: 15)];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Store.Keys.Should().BeEquivalentTo("Day", "Profile A", "Profile B");
        profile.Store["Day"].CarbRatio.Should().BeEmpty();
        profile.Store["Profile A"].CarbRatio.Single().Value.Should().Be(10);
    }

    [Fact]
    public void TransformSettingsToProfile_BolusProfileWithoutBasalPrograms_IsItsOwnEntry()
    {
        var record = Sample();
        record.BasalSettings = null;
        record.BolusSettings = [Bolus("Profile", carbRatio: 12)];

        var profile = _mapper.TransformSettingsToProfile([record]);

        profile!.Store.Keys.Should().BeEquivalentTo("Profile");
    }

    [Fact]
    public void TransformSettingsToProfile_EmptyList_ReturnsNull()
    {
        _mapper.TransformSettingsToProfile([]).Should().BeNull();
    }
}
