using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertReadingsSelectionTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task SelectAsync_WithOnlyAReadingDatedHoursAhead_SelectsNoneAndStillNamesItAsNewest()
    {
        var ahead = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 300, Timestamp = Now.AddHours(3) };
        var older = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 100, Timestamp = Now.AddMinutes(-5) };

        var withOlder = await SelectAsync(ahead, older);
        withOlder.Selected.Should().BeSameAs(older);
        withOlder.Newest.Should().BeSameAs(ahead);

        var aloneAhead = await SelectAsync(ahead);
        aloneAhead.Selected.Should().BeNull();
        aloneAhead.Newest.Should().BeSameAs(ahead);
    }

    [Fact]
    public void TheAlertBound_IsTheBoundTheRecentReadEndsAt()
    {
        // A selected reading looks back through ICanonicalGlucoseService.GetRecentAsync, which ends at
        // DeviceClockSkew.LatestCredible; a wider alert bound would select a reading its own look-back leaves out.
        AlertReadings.Bound(Now).Should().Be(Nocturne.Core.Models.DeviceClockSkew.LatestCredible(Now));
    }

    [Fact]
    public async Task SelectAsync_WithAReadingInsideTheSkew_SelectsIt()
    {
        var inside = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 110, Timestamp = Now.AddMinutes(4) };

        var selection = await SelectAsync(inside);

        selection.Selected.Should().BeSameAs(inside);
        selection.Newest.Should().BeSameAs(inside);
    }

    private static async Task<AlertReadingSelection> SelectAsync(params SensorGlucose[] stored)
    {
        var repo = new Mock<ISensorGlucoseRepository>();
        repo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _,
                    DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                stored.OrderByDescending(r => r.Timestamp)
                    .Where(r => r.Timestamp >= from && r.Timestamp <= to || (from is null && (to is null || r.Timestamp <= to)))
                    .Take(limit).ToList());
        var demo = new Mock<IDemoModeService>();
        demo.Setup(d => d.IsEnabled).Returns(false);
        var tenant = new SettableTenantAccessor(new TenantContext(Guid.NewGuid(), "t", "T", true, false));
        var canonical = new CanonicalGlucoseService(
            repo.Object, new DemoReadScope(demo.Object, tenant), new FakeTimeProvider(new DateTimeOffset(Now)));

        return await AlertReadings.SelectAsync(canonical, Now, CancellationToken.None);
    }
}
