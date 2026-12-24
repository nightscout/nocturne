using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

public class GlookoProfileMapperDiaTests
{
    private readonly GlookoProfileMapper _mapper = new("glooko-connector", Mock.Of<ILogger>());

    private static GlookoV3DeviceSettingsResponse Settings(GlookoV3GeneralSettings? general) => new()
    {
        DeviceSettings = new GlookoV3DeviceSettings
        {
            Pumps = new()
            {
                ["device-1"] = new()
                {
                    ["2026-04-01T10:00:00Z"] = new GlookoV3PumpSettings
                    {
                        SyncTimestamp = "2026-04-01T10:00:00Z",
                        GeneralSettings = general,
                        PumpProfilesBasal =
                        [
                            new GlookoV3BasalProfile
                            {
                                Segments = new GlookoV3ProfileSegmentSet
                                {
                                    ProfileName = "A",
                                    Data = [new GlookoV3SegmentData { SegmentStart = 0, Duration = 24, Value = 0.8 }],
                                },
                            },
                        ],
                    },
                },
            },
        },
    };

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public void AProfileWithNoActiveInsulinTime_HasNoDia(double? hours)
    {
        var profiles = _mapper.TransformDeviceSettingsToProfiles(
            Settings(hours is { } sent ? new GlookoV3GeneralSettings { ActiveInsulinTime = sent } : null));

        profiles.Single().Store["A"].Dia.Should().BeNull();
    }

    [Fact]
    public void AProfileWithAnActiveInsulinTime_TakesIt()
    {
        var profiles = _mapper.TransformDeviceSettingsToProfiles(
            Settings(new GlookoV3GeneralSettings { ActiveInsulinTime = 4.5 }));

        profiles.Single().Store["A"].Dia.Should().Be(4.5);
        profiles.Single().IsExternallyManaged.Should().BeTrue("else the primary insulin of the person sets the DIA");
    }

    [Fact]
    public void AProfile_IsInMgDl()
    {
        var profile = _mapper.TransformDeviceSettingsToProfiles(Settings(null)).Single();

        profile.Units.Should().Be("mg/dL");
        profile.Store["A"].Units.Should().Be("mg/dL");
    }
}
