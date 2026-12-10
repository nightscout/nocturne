using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.ChartData.Stages;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.ChartData.Stages;

public class ProfileLoadStageTests
{
    private readonly Mock<ITherapySettingsResolver> _therapySettingsResolver = new();
    private readonly Mock<ITargetRangeResolver> _targetRangeResolver = new();
    private readonly Mock<IBasalRateResolver> _basalRateResolver = new();

    private ProfileLoadStage CreateStage() =>
        new(
            _targetRangeResolver.Object,
            _basalRateResolver.Object,
            new TenantClockResolver(
                _therapySettingsResolver.Object,
                new CategoryReadContext(),
                new ShareClockDouble(_therapySettingsResolver.Object),
                NullLogger<TenantClockResolver>.Instance),
            NullLogger<ProfileLoadStage>.Instance
        );

    private static ChartDataContext CreateContext(long endTime = 1700086400000L) =>
        new()
        {
            StartTime = 1700000000000L,
            EndTime = endTime,
            IntervalMinutes = 5,
        };

    [Fact]
    public async Task ExecuteAsync_WithProfiles_UsesFixedClinicalBandAndCarriesPersonalTarget()
    {
        // Arrange
        var endTime = 1700086400000L;

        _therapySettingsResolver
            .Setup(s => s.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _therapySettingsResolver
            .Setup(s => s.GetTimezoneAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync("America/New_York");
        _targetRangeResolver
            .Setup(s => s.FindBGTargetRangeAsync(endTime, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((80.0, 160.0));
        _basalRateResolver
            .Setup(s => s.GetBasalRateAsync(endTime, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.8);

        var stage = CreateStage();
        var context = CreateContext(endTime);

        // Act
        var result = await stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Zone.Should().Be(TimeZoneHelper.GetTimeZoneInfoFromId("America/New_York"));
        // Coloring band is the fixed clinical range, independent of the personal target.
        result.Thresholds.VeryLow.Should().Be(54);
        result.Thresholds.Low.Should().Be(70);
        result.Thresholds.High.Should().Be(180);
        result.Thresholds.VeryHigh.Should().Be(250);
        // Personal target is carried separately for the target reference line.
        result.Thresholds.TargetLow.Should().Be(80.0);
        result.Thresholds.TargetHigh.Should().Be(160.0);
        result.DefaultBasalRate.Should().Be(0.8);
    }

    [Fact]
    public async Task ExecuteAsync_WithATargetScheduleAndNoTherapySettings_CarriesTheTarget()
    {
        var endTime = 1700086400000L;

        _therapySettingsResolver
            .Setup(s => s.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _targetRangeResolver
            .Setup(s => s.FindBGTargetRangeAsync(endTime, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((80.0, 160.0));

        var result = await CreateStage().ExecuteAsync(CreateContext(endTime), CancellationToken.None);

        result.Thresholds.TargetLow.Should().Be(80.0);
        result.Thresholds.TargetHigh.Should().Be(160.0);
    }

    [Fact]
    public async Task ExecuteAsync_WithProfileButNoTargetSchedule_CarriesNoTarget()
    {
        var endTime = 1700086400000L;

        _therapySettingsResolver
            .Setup(s => s.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _targetRangeResolver
            .Setup(s => s.FindBGTargetRangeAsync(endTime, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((double Low, double High)?)null);

        var result = await CreateStage().ExecuteAsync(CreateContext(endTime), CancellationToken.None);

        result.Thresholds.TargetLow.Should().BeNull();
        result.Thresholds.TargetHigh.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_WithNarrowTarget_KeepsBroadInRangeBand()
    {
        // Arrange — a single-point target (95-95) must not collapse the In Range band.
        var endTime = 1700086400000L;

        _therapySettingsResolver
            .Setup(s => s.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _targetRangeResolver
            .Setup(s => s.FindBGTargetRangeAsync(endTime, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((95.0, 95.0));

        var stage = CreateStage();
        var context = CreateContext(endTime);

        // Act
        var result = await stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Thresholds.Low.Should().Be(70);
        result.Thresholds.High.Should().Be(180);
        result.Thresholds.TargetLow.Should().Be(95.0);
        result.Thresholds.TargetHigh.Should().Be(95.0);
    }

    [Fact]
    public async Task ExecuteAsync_WithNoProfiles_UsesDefaultThresholdsNoTargetAndNoScheduledRate()
    {
        // Arrange
        _therapySettingsResolver
            .Setup(s => s.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _basalRateResolver
            .Setup(r => r.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);

        var stage = CreateStage();
        var context = CreateContext();

        // Act
        var result = await stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Zone.Should().BeNull();
        result.Thresholds.VeryLow.Should().Be(54);
        result.Thresholds.Low.Should().Be(70);
        result.Thresholds.High.Should().Be(180);
        result.Thresholds.VeryHigh.Should().Be(250);
        result.Thresholds.TargetLow.Should().BeNull();
        result.Thresholds.TargetHigh.Should().BeNull();
        result.DefaultBasalRate.Should().BeNull();
    }

    [Theory]
    [InlineData("Invalid/Timezone")]
    [InlineData("")]
    [InlineData(null)]
    public async Task ExecuteAsync_WithNoUsableTimezone_LeavesTheZoneNull(string? id)
    {
        _therapySettingsResolver
            .Setup(s => s.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _therapySettingsResolver
            .Setup(s => s.GetTimezoneAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(id);

        var result = await CreateStage().ExecuteAsync(CreateContext(), CancellationToken.None);

        result.Zone.Should().BeNull();
    }
}
