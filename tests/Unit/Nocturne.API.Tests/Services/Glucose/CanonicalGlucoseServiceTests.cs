using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Glucose;

[Trait("Category", "Unit")]
public class CanonicalGlucoseServiceTests
{
    private readonly Mock<ISensorGlucoseRepository> _sgRepo = new();
    private readonly Mock<IDemoModeService> _demoMode = new();
    private readonly Mock<IPrimaryCgm> _primaryCgm = new();

    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    private CanonicalGlucoseService CreateSut(bool demoMode = false, bool demoTenant = false)
    {
        _demoMode.Setup(d => d.IsEnabled).Returns(demoMode);
        var tenant = new SettableTenantAccessor(new TenantContext(Guid.NewGuid(), "t", "T", true, demoTenant));
        return new CanonicalGlucoseService(_sgRepo.Object, new DemoReadScope(_demoMode.Object, tenant), _primaryCgm.Object, _time);
    }

    private static SensorGlucose Reading(double minutesAgo, double mgdl = 120) => new()
    {
        Id = Guid.NewGuid(),
        Mgdl = mgdl,
        Timestamp = Now.AddMinutes(-minutesAgo),
    };

    private void Serve(string? source, GlucoseStreams streams, params SensorGlucose[] readings) =>
        _sgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), null, null, source,
                It.IsAny<int>(), 0, true, null, null, It.IsAny<CancellationToken>(), null, streams))
            .ReturnsAsync(readings);

    [Fact]
    public async Task GetLatestAsync_ReadsTheNewestCanonicalRealReading()
    {
        var latest = Reading(0, mgdl: 110);
        Serve(null, GlucoseStreams.CanonicalExcludingEphemeral, latest);

        (await CreateSut().GetLatestAsync()).Should().BeSameAs(latest);
        _sgRepo.Verify(r => r.GetAsync(
            null, null, null, null, 1, 0, true, null, null, It.IsAny<CancellationToken>(), null,
            GlucoseStreams.CanonicalExcludingEphemeral), Times.Once);
    }

    [Theory]
    [InlineData(false, null, GlucoseStreams.CanonicalExcludingEphemeral)]
    [InlineData(true, DataSources.DemoService, GlucoseStreams.Canonical)]
    public async Task GetLatestTrustedAsync_ReadsTheNewestTrustedReading_UnderTheSameSelection(
        bool demoMode, string? source, GlucoseStreams streams)
    {
        var trusted = Reading(30, mgdl: 118);
        _sgRepo.Setup(r => r.GetTrustedAsync(null, Now.AddMinutes(5), 1, 0, true, It.IsAny<CancellationToken>(), source, streams))
            .ReturnsAsync([trusted]);

        (await CreateSut(demoMode).GetLatestTrustedAsync()).Should().BeSameAs(trusted);
        _sgRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
            It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()), Times.Never);
    }

    [Theory]
    [InlineData(false, null, GlucoseStreams.CanonicalExcludingEphemeral)]
    [InlineData(true, DataSources.DemoService, GlucoseStreams.Canonical)]
    public async Task TheLookBackReads_AreOfOneReadingUnderTheSameSelection(bool demoMode, string? source, GlucoseStreams streams)
    {
        var (since, notAfter) = (Now.AddHours(-24), Now);
        var (usable, first) = (Reading(30), Reading(25, mgdl: 0));
        _sgRepo.Setup(r => r.GetLatestUsableAsync(since, notAfter, source, streams, It.IsAny<CancellationToken>()))
            .ReturnsAsync(usable);
        _sgRepo.Setup(r => r.GetAsync(
                usable.Timestamp, notAfter, null, source, 1, 0, false, usable.Timestamp, usable.Id,
                It.IsAny<CancellationToken>(), null, streams))
            .ReturnsAsync([first]);
        var sut = CreateSut(demoMode);

        (await sut.GetLatestUsableAsync(since, notAfter)).Should().BeSameAs(usable);
        (await sut.GetEarliestAsync(usable.Timestamp, notAfter, after: usable)).Should().BeSameAs(first);
    }

    [Fact]
    public async Task GetLatestTrustedAsync_IgnoresAReadingDatedHoursAhead_AndKeepsOneInsideTheSkew()
    {
        var ahead = Reading(-180, mgdl: 300);
        var inside = Reading(-4, mgdl: 110);
        var earlier = Reading(5, mgdl: 100);
        ServeTrustedBy(ahead, inside, earlier);

        (await CreateSut().GetLatestTrustedAsync()).Should().BeSameAs(inside);

        ServeTrustedBy(ahead, earlier);

        (await CreateSut().GetLatestTrustedAsync()).Should().BeSameAs(earlier);
    }

    [Fact]
    public async Task GetLatestAsync_StillReadsAReadingDatedHoursAhead()
    {
        var ahead = Reading(-180, mgdl: 300);
        Serve(null, GlucoseStreams.CanonicalExcludingEphemeral, ahead);

        (await CreateSut().GetLatestAsync()).Should().BeSameAs(ahead);
    }

    private void ServeTrustedBy(params SensorGlucose[] readings) =>
        _sgRepo.Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), 0, true,
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? _, DateTime? to, int limit, int _, bool _, CancellationToken _, string? _, GlucoseStreams _) =>
                readings.OrderByDescending(r => r.Timestamp).Where(r => r.Timestamp <= to).Take(limit).ToList());

    [Fact]
    public async Task GetLatestAsync_InDemoMode_ReadsOnlyTheDemoSource()
    {
        var demo = Reading(0, mgdl: 140);
        Serve(DataSources.DemoService, GlucoseStreams.Canonical, demo);

        (await CreateSut(demoMode: true).GetLatestAsync()).Should().BeSameAs(demo);
    }

    [Fact]
    public async Task GetLatestAsync_ForADemoTenantWithDemoModeOff_ReadsOnlyTheDemoSource()
    {
        var demo = Reading(0, mgdl: 140);
        Serve(DataSources.DemoService, GlucoseStreams.Canonical, demo);

        (await CreateSut(demoTenant: true).GetLatestAsync()).Should().BeSameAs(demo);
    }

    [Fact]
    public async Task GetLatestAsync_NoReadings_ReturnsNull()
    {
        Serve(null, GlucoseStreams.CanonicalExcludingEphemeral);

        (await CreateSut().GetLatestAsync()).Should().BeNull();
    }

    [Fact]
    public async Task GetRecentAsync_LeavesOutAReadingDatedHoursAhead_AndKeepsOneInsideTheSkew()
    {
        var ahead = Reading(-180, mgdl: 300);
        var inside = Reading(-4, mgdl: 110);
        var earlier = Reading(5, mgdl: 100);
        _sgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), 0, true, null, null, It.IsAny<CancellationToken>(), null,
                GlucoseStreams.CanonicalExcludingEphemeral))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _,
                    DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                new[] { ahead, inside, earlier }
                    .Where(r => r.Timestamp >= from && r.Timestamp <= to)
                    .OrderByDescending(r => r.Timestamp).Take(limit).ToList());

        (await CreateSut().GetRecentAsync(Now.AddMinutes(-25))).Should().Equal(inside, earlier);
    }

    [Fact]
    public async Task GetRecentAsync_ReadsTheCanonicalRealReadingsFromSince()
    {
        var since = Now.AddMinutes(-25);
        var recent = new[] { Reading(1, mgdl: 90), Reading(6, mgdl: 95) };
        _sgRepo.Setup(r => r.GetAsync(
                since, Now.AddMinutes(5), null, null, It.IsAny<int>(), 0, true, null, null,
                It.IsAny<CancellationToken>(), null, GlucoseStreams.CanonicalExcludingEphemeral))
            .ReturnsAsync(recent);

        (await CreateSut().GetRecentAsync(since)).Should().Equal(recent);
        _sgRepo.Verify(r => r.GetAsync(
            since, Now.AddMinutes(5), null, null, It.IsAny<int>(), 0, true, null, null, It.IsAny<CancellationToken>(), null,
            GlucoseStreams.CanonicalExcludingEphemeral), Times.Once);
    }

    [Theory]
    [InlineData(1440)]
    [InlineData(2000)]
    [InlineData(3001)]
    public async Task GetWindowAsync_ReturnsEveryReadingOfTheWindowNewestFirstPastAnyPageSize(int count)
    {
        var all = Enumerable.Range(0, count).Select(i => Reading(i)).ToList();
        ServePaged(null, GlucoseStreams.CanonicalExcludingEphemeral, all);

        var window = await CreateSut().GetWindowAsync(Now.AddHours(-24), Now);

        window.Should().Equal(all);
    }

    [Fact]
    public async Task GetWindowAsync_InDemoModeReadsOnlyTheDemoSource()
    {
        var all = Enumerable.Range(0, 1440).Select(i => Reading(i)).ToList();
        ServePaged(DataSources.DemoService, GlucoseStreams.Canonical, all);

        var window = await CreateSut(demoMode: true).GetWindowAsync(Now.AddHours(-24), Now);

        window.Should().HaveCount(1440);
    }

    [Fact]
    public async Task GetWindowAsync_WithNoReadingsIsEmpty()
    {
        ServePaged(null, GlucoseStreams.CanonicalExcludingEphemeral, []);

        (await CreateSut().GetWindowAsync(Now.AddHours(-24), Now)).Should().BeEmpty();
    }

    private void ServePaged(string? source, GlucoseStreams streams, List<SensorGlucose> all) =>
        _sgRepo.Setup(r => r.GetAsync(
                Now.AddHours(-24), Now, null, source,
                It.IsAny<int>(), 0, true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), null, streams))
            .ReturnsAsync((DateTime? _, DateTime? _, string? _, string? _, int limit, int _, bool _,
                DateTime? afterTimestamp, Guid? afterId, CancellationToken _, Guid? _, GlucoseStreams _) =>
                all.Where(r => afterTimestamp is null
                        || r.Timestamp < afterTimestamp
                        || (r.Timestamp == afterTimestamp && r.Id.CompareTo(afterId!.Value) < 0))
                    .OrderByDescending(r => r.Timestamp).ThenByDescending(r => r.Id)
                    .Take(limit).ToList());

    [Fact]
    public async Task GetPrimaryAsync_WithNoPrimaryInUse_ReadsNothing()
    {
        (await CreateSut().GetPrimaryAsync(Now)).Should().BeNull();

        _sgRepo.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, DataSources.DemoService)]
    public async Task GetPrimaryAsync_ReadsTheNamedDevicesNewestValueOfTheLastTwelveMinutes(bool demoMode, string? source)
    {
        var primary = Guid.NewGuid();
        var reading = Reading(11);
        _primaryCgm.Setup(p => p.InUseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(primary);
        _sgRepo.Setup(r => r.GetLatestUsableOfDeviceAsync(
                primary, Now.AddMinutes(-12), Now.AddMinutes(5), source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(reading);

        (await CreateSut(demoMode).GetPrimaryAsync(Now)).Should().BeSameAs(reading);
    }
}
