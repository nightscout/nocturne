using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class DoNotDisturbNowTests
{
    private static readonly TenantAlertSettingsSnapshot Overnight =
        new(true, new TimeOnly(22, 0), new TimeOnly(7, 0));

    private readonly Mock<ITenantAlertSettingsRepository> _settings = new();
    private readonly Mock<IDndWindowRepository> _windows = new();
    private readonly Mock<ITherapySettingsResolver> _therapy = new();
    private IReadOnlyList<DndWindowSnapshot> _snapshots = [];

    private DoNotDisturbNow Service(string? zone, TenantAlertSettingsSnapshot? stored = null)
    {
        _settings.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored ?? TenantAlertSettingsSnapshot.Empty);
        _windows.Setup(w => w.GetUnexpiredSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _snapshots);
        _therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(zone);
        return DoNotDisturbNows.Over(_settings.Object, _windows.Object, _therapy.Object);
    }

    private static DateTime Utc(string iso) => DateTime.Parse(iso, null, System.Globalization.DateTimeStyles.AdjustToUniversal);

    [Theory]
    [InlineData("2026-03-10T12:00:00Z", true)]
    [InlineData("2026-03-10T17:00:00Z", true)]
    [InlineData("2026-03-10T02:00:00Z", false)]
    [InlineData("2026-03-10T20:00:00Z", false)]
    public async Task ASchedulePastMidnightIsReadInTheTenantZone(string nowUtc, bool expected)
    {
        var state = await Service("Australia/Sydney", Overnight).ReadAsync(Utc(nowUtc));

        state.ScheduleActive.Should().Be(expected);
        state.Active.Should().Be(expected);
        state.Resolution.Scopes.Contains(DndScope.All).Should().Be(expected);
        state.Resolution.ActiveDoNotDisturb.Should().Match<DoNotDisturbSnapshot?>(d => (d != null) == expected);
        state.ManualActive.Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-03-10T23:00:00Z", true)]
    [InlineData("2026-03-11T04:00:00Z", true)]
    [InlineData("2026-03-10T12:00:00Z", false)]
    public async Task AScheduleAcrossMidnightIsOnLateAndEarlyAndOffAtNoon(string nowUtc, bool expected)
    {
        var state = await Service("UTC", Overnight).ReadAsync(Utc(nowUtc));

        state.ScheduleActive.Should().Be(expected);
    }

    [Fact]
    public async Task ADisabledScheduleIsNeverActive()
    {
        var disabled = Overnight with { DndScheduleEnabled = false };

        var state = await Service("UTC", disabled).ReadAsync(Utc("2026-03-10T23:30:00Z"));

        state.ScheduleActive.Should().BeFalse();
        state.Active.Should().BeFalse();
    }

    [Fact]
    public async Task AManualAllScopeWindowCountsAndIsReturned()
    {
        var now = Utc("2026-03-10T12:00:00Z");
        _snapshots = [new DndWindowSnapshot(DndScope.All, now.AddHours(-2), now.AddHours(1), null, now.AddHours(-2))];

        var state = await Service("UTC").ReadAsync(now);

        state.ManualActive.Should().BeTrue();
        state.ScheduleActive.Should().BeFalse();
        state.Active.Should().BeTrue();
        state.ManualWindow!.StartedAt.Should().Be(now.AddHours(-2));
        state.Resolution.ActiveDoNotDisturb!.Source.Should().Be("manual");
    }

    [Fact]
    public async Task AScopedWindowDoesNotCount()
    {
        var now = Utc("2026-03-10T12:00:00Z");
        _snapshots = [new DndWindowSnapshot(DndScope.Lows, now.AddHours(-1), null, null, now.AddHours(-1))];

        var state = await Service("UTC").ReadAsync(now);

        state.ManualActive.Should().BeFalse();
        state.Active.Should().BeFalse();
        state.Resolution.Scopes.Should().Contain(DndScope.Lows);
        state.Resolution.ActiveDoNotDisturb.Should().BeNull();
    }

    [Fact]
    public async Task AnExpiredOrClearedWindowDoesNotCount()
    {
        var now = Utc("2026-03-10T12:00:00Z");
        _snapshots =
        [
            new DndWindowSnapshot(DndScope.All, now.AddHours(-3), now.AddHours(-1), null, now.AddHours(-3)),
            new DndWindowSnapshot(DndScope.All, now.AddHours(-3), null, now.AddMinutes(-5), now.AddHours(-3)),
        ];

        (await Service("UTC").ReadAsync(now)).ManualActive.Should().BeFalse();
    }

    [Fact]
    public async Task TheEarliestStartedManualWindowIsReturned()
    {
        var now = Utc("2026-03-10T12:00:00Z");
        _snapshots =
        [
            new DndWindowSnapshot(DndScope.All, now.AddHours(-1), null, null, now.AddHours(-1)),
            new DndWindowSnapshot(DndScope.All, now.AddHours(-4), null, null, now.AddHours(-4)),
        ];

        (await Service("UTC").ReadAsync(now)).ManualWindow!.StartedAt.Should().Be(now.AddHours(-4));
    }

    [Fact]
    public async Task SuppliedSettingsReplaceTheStoredOnes()
    {
        var service = Service("UTC", TenantAlertSettingsSnapshot.Empty);

        var state = await service.ReadAsync(Utc("2026-03-10T23:30:00Z"), Overnight);

        state.ScheduleActive.Should().BeTrue();
        _settings.Verify(s => s.GetAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AKnownZoneIsNotReadAgain()
    {
        var service = Service("UTC", Overnight);

        var state = await service.ReadAsync(Utc("2026-03-10T12:00:00Z"), knownZone: new KnownZone("Australia/Sydney"));

        state.ScheduleActive.Should().BeTrue();
        state.ZoneId.Should().Be("Australia/Sydney");
        _therapy.Verify(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFailedZoneReadFallsBackToUtcByDefault()
    {
        var service = Service("UTC", Overnight);
        _therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no profile"));

        var state = await service.ReadAsync(Utc("2026-03-10T23:30:00Z"));

        state.ScheduleActive.Should().BeTrue();
        state.ZoneId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AZoneTheCallerCouldNotReadLeavesOnlyAnEnabledScheduleInDoubt(bool scheduleEnabled)
    {
        var service = Service("UTC", Overnight with { DndScheduleEnabled = scheduleEnabled });

        var state = await service.ReadAsync(Utc("2026-03-10T23:30:00Z"), knownZone: new KnownZone(null, Unread: true));

        state.ZoneUnread.Should().Be(scheduleEnabled);
    }

    [Fact]
    public async Task AFailedZoneReadThrowsWhenAskedTo()
    {
        var service = Service("UTC", Overnight);
        _therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no profile"));

        var act = () => service.ReadAsync(Utc("2026-03-10T23:30:00Z"), zoneFailure: ZoneFailure.Throw);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task AWindowReceivedAfterNowStillCountsLive()
    {
        var now = Utc("2026-03-10T12:00:00Z");
        _snapshots = [new DndWindowSnapshot(DndScope.All, now.AddHours(-2), null, null, now.AddHours(1))];

        var state = await Service("UTC").ReadAsync(now);

        state.ManualActive.Should().BeTrue();
        state.Resolution.Scopes.Should().Contain(DndScope.All);
    }

    [Fact]
    public async Task AFailedZoneReadIsLoggedAsAWarning()
    {
        var logger = new Mock<ILogger<DoNotDisturbNow>>();
        Service("UTC", Overnight);
        _therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no profile"));
        var logged = new DoNotDisturbNow(_settings.Object, _windows.Object, _therapy.Object, logger.Object);

        await logged.ReadAsync(Utc("2026-03-10T23:30:00Z"));

        logger.Verify(l => l.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((message, _) => LoggedState.Text(message).Contains("timezone")),
            It.IsAny<InvalidOperationException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task NoZoneIsReadWhileTheScheduleIsDisabled()
    {
        var service = Service("UTC", Overnight with { DndScheduleEnabled = false });

        var state = await service.ReadAsync(Utc("2026-03-10T23:30:00Z"), zoneFailure: ZoneFailure.Throw);

        state.ZoneId.Should().BeNull();
        _therapy.Verify(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
