using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

[Trait("Category", "Unit")]
public class GlookoProfileMapperBolusTests
{
    private readonly Mock<ILogger> _logger = new();
    private readonly GlookoProfileMapper _mapper;

    public GlookoProfileMapperBolusTests()
    {
        _mapper = new GlookoProfileMapper("glooko-connector", _logger.Object);
    }

    private int Logged(string fragment, LogLevel level = LogLevel.Information) => _logger.Invocations.Count(i =>
        i.Method.Name == nameof(ILogger.Log)
        && i.Arguments[0] is LogLevel l && l == level
        && LoggedState.Text(i.Arguments[2]).Contains(fragment));

    private static GlookoV3BasalProfile Basal(string name) => new()
    {
        Segments = new GlookoV3ProfileSegmentSet
        {
            ProfileName = name,
            Data = [new GlookoV3SegmentData { SegmentStart = 0, Duration = 24, Value = 0.8 }],
        },
    };

    private static GlookoV3BolusProfile Bolus(string? name, double carbRatio) => new()
    {
        IsfSegments = new GlookoV3ProfileSegmentSet
        {
            ProfileName = name,
            Data = [new GlookoV3SegmentData { SegmentStart = 0, Duration = 24, Value = 45 }],
        },
        InsulinToCarbRatioSegments = new GlookoV3ProfileSegmentSet
        {
            ProfileName = name,
            Data = [new GlookoV3SegmentData { SegmentStart = 0, Duration = 24, Value = carbRatio }],
        },
        TargetBgSegments = new GlookoV3TargetBgSegmentSet
        {
            ProfileName = name,
            Data = [new GlookoV3TargetBgSegmentData { SegmentStart = 0, Duration = 24, ValueLow = 100, ValueHigh = 120 }],
        },
    };

    private Profile Map(string active, GlookoV3BasalProfile[] basal, GlookoV3BolusProfile[] bolus) =>
        _mapper.TransformDeviceSettingsToProfiles(new GlookoV3DeviceSettingsResponse
        {
            DeviceSettings = new GlookoV3DeviceSettings
            {
                Pumps = new()
                {
                    ["device-1"] = new()
                    {
                        ["2026-04-01T10:00:00Z"] = new GlookoV3PumpSettings
                        {
                            BasalSettings = new GlookoV3BasalSettings { ActiveBasalProgram = active },
                            PumpProfilesBasal = basal,
                            ProfilesBolus = bolus,
                        },
                    },
                },
            },
        }, GlucoseUnit.MgDl).Single();

    [Theory]
    [InlineData("Profile")]
    [InlineData("Default")]
    [InlineData(null)]
    [InlineData("Something else")]
    public void OneBolusProfileMatchingNoBasalProgram_GoesToEveryBasalProgram(string? bolusName)
    {
        var profile = Map("Weekday", [Basal("Weekday"), Basal("Weekend")], [Bolus(bolusName, carbRatio: 12)]);

        profile.Store.Keys.Should().BeEquivalentTo("Weekday", "Weekend");
        foreach (var program in profile.Store.Values)
        {
            program.Basal.Should().ContainSingle();
            program.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(12);
            program.Sens.Should().ContainSingle().Which.Value.Should().Be(45);
            program.TargetLow.Should().ContainSingle().Which.Value.Should().Be(100);
            program.TargetHigh.Should().ContainSingle().Which.Value.Should().Be(120);
        }
        profile.DefaultProfile.Should().Be("Weekday");
    }

    [Fact]
    public void BolusProfilesNamedLikeBasalPrograms_StayWithTheirOwn()
    {
        var profile = Map("Day", [Basal("Day"), Basal("Night")], [Bolus("Day", 10), Bolus("Night", 15)]);

        profile.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        profile.Store["Day"].CarbRatio.Single().Value.Should().Be(10);
        profile.Store["Night"].CarbRatio.Single().Value.Should().Be(15);
        Logged("no basal program").Should().Be(0);
    }

    [Fact]
    public void AnUnmatchedBolusProfile_DoesNotOverwriteAScheduleABasalProgramHas()
    {
        var profile = Map("Day", [Basal("Day"), Basal("Night")], [Bolus("Day", 10), Bolus("Profile", 99)]);

        profile.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        profile.Store["Day"].CarbRatio.Single().Value.Should().Be(10);
        profile.Store["Night"].CarbRatio.Single().Value.Should().Be(99);
    }

    [Fact]
    public void TwoUnmatchedBolusProfiles_StayAsTheirOwnEntries()
    {
        var profile = Map("Day", [Basal("Day")], [Bolus("Profile A", 10), Bolus("Profile B", 15)]);

        profile.Store.Keys.Should().BeEquivalentTo("Day", "Profile A", "Profile B");
        profile.Store["Day"].CarbRatio.Should().BeEmpty();
    }

    [Fact]
    public void ABolusProfileWithoutBasalPrograms_IsItsOwnEntry()
    {
        var profile = Map("Default", [], [Bolus("Profile", 12)]);

        profile.Store.Keys.Should().BeEquivalentTo("Profile");
    }

    [Fact]
    public void TheMergeOfAGlobalBolusProfile_IsLogged()
    {
        Map("Day", [Basal("Day")], [Bolus("Profile", 12)]);

        Logged("filled 1 of 1", LogLevel.Debug).Should().Be(1);
        Logged("kept as their own entries").Should().Be(0);
    }

    [Fact]
    public void BolusProfilesThatCannotBeAssigned_AreLogged()
    {
        Map("Day", [Basal("Day")], [Bolus("A", 10), Bolus("B", 15)]);

        Logged("kept as their own entries").Should().Be(1);
        Logged("filled", LogLevel.Debug).Should().Be(0);
    }

    [Fact]
    public void ABolusProfileWithoutBasalPrograms_IsNotLoggedAsUnassignable()
    {
        Map("Default", [], [Bolus("Profile", 12)]);

        Logged("kept as their own entries").Should().Be(0);
        Logged("filled", LogLevel.Debug).Should().Be(0);
    }

    [Fact]
    public void EveryBasalProgramMatchedByItsOwnBolusProfile_PlusOneUnmatched_FillsNothingAndKeepsNoEntry()
    {
        var profile = Map("Day", [Basal("Day"), Basal("Night")], [Bolus("Day", 10), Bolus("Night", 15), Bolus("Profile", 99)]);

        profile.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        profile.Store["Day"].CarbRatio.Single().Value.Should().Be(10);
        profile.Store["Night"].CarbRatio.Single().Value.Should().Be(15);
        Logged("filled nothing", LogLevel.Debug).Should().Be(1);
        Logged("kept as their own entries").Should().Be(0);
    }

    [Fact]
    public void AnUnmatchedBolusProfile_OnlyFillsTheSchedulesAMatchedProgramLacks()
    {
        var dayOnly = Bolus("Day", 10);
        dayOnly.TargetBgSegments = null;

        var profile = Map("Day", [Basal("Day")], [dayOnly, Bolus("Profile", 99)]);

        var day = profile.Store["Day"];
        day.CarbRatio.Single().Value.Should().Be(10);
        day.TargetLow.Single().Value.Should().Be(100);
        Logged("filled 1 of 1", LogLevel.Debug).Should().Be(1);
    }
}
