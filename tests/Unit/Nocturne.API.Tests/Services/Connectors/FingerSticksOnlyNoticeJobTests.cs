using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

[Trait("Category", "Unit")]
public sealed class FingerSticksOnlyNoticeJobTests : IDisposable
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqlite();
    private readonly List<BGCheck> _checks = [];
    private readonly List<DateTime> _readings = [];
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly ServiceProvider _provider;

    public FingerSticksOnlyNoticeJobTests()
    {
        _database.SeedTenant(Tenant, Tenant.ToString("N"));
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Guid.NewGuid().ToString()]);
        var repository = new Mock<IInAppNotificationRepository>();
        repository.Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var checks = new Mock<IBGCheckRepository>();
        checks.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), null, null, DataSources.TidepoolConnector, It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? _, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                _checks.Where(check => check.Timestamp >= from).Take(limit));
        var readings = new Mock<ISensorGlucoseRepository>();
        readings.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), null, null, null, It.IsAny<int>(), 0, true, null, null,
                It.IsAny<CancellationToken>(), null, GlucoseStreams.All))
            .ReturnsAsync((DateTime? from, DateTime? _, string? _, string? _, int _, int _, bool _, DateTime? _, Guid? _,
                    CancellationToken _, Guid? _, GlucoseStreams _) =>
                _readings.Where(at => at >= from).Select(at => new SensorGlucose { Timestamp = at }));

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped<IConnectorConfigurationRepository>(provider => new ConnectorConfigurationRepository(
            _database.CreateContext(provider.GetRequiredService<ITenantAccessor>().TenantId).AsFactory(), time: TimeProvider.System));
        services.AddScoped(_ => owners.Object);
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => checks.Object);
        services.AddScoped(_ => readings.Object);
        services.AddScoped(_ => _notifications.Object);
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _database.Dispose();
    }

    [Theory]
    [InlineData("tidepool", true, GlucoseType.Finger, 1, null, 1)]
    [InlineData("tidepool", true, null, 1, null, 1)]
    [InlineData("tidepool", true, GlucoseType.Finger, 1, 31, 1)]
    [InlineData("tidepool", true, GlucoseType.Finger, 1, 29, 0)]
    [InlineData("tidepool", true, GlucoseType.Sensor, 1, null, 1)]
    [InlineData("tidepool", true, GlucoseType.Finger, 31, null, 0)]
    [InlineData("tidepool", false, GlucoseType.Finger, 1, null, 0)]
    [InlineData("glooko", true, GlucoseType.Finger, 1, null, 0)]
    public async Task An_owner_is_told_once_when_finger_sticks_come_and_no_sensor_does(
        string connector, bool enabled, GlucoseType? type, int checkDaysAgo, int? sensorDaysAgo, int told)
    {
        await using (var scope = TenantJobScope.Open(
                         _provider, new TenantContext(Tenant, Tenant.ToString("N"), "Test", true, IsDemo: false), "test"))
            await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationRepository>()
                .SetActiveAsync(connector, enabled, null, CancellationToken.None);
        _checks.Add(new BGCheck { Timestamp = Now.AddDays(-checkDaysAgo), GlucoseType = type });
        if (sensorDaysAgo is { } days)
            _readings.Add(Now.AddDays(-days));

        await RunAsync();
        await RunAsync();

        _notifications.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(), InAppNotificationType.ConnectorFingerSticksOnly, NotificationLabel.FingerSticksOnly.ToWireString(),
            It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            NotificationLabel.FingerSticksOnlySubtitle.ToWireString(), It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()), Times.Exactly(told));
        _notifications.Invocations.Should().HaveCount(told);
    }

    [Fact]
    public void The_notice_opens_the_tidepool_connector() =>
        NotificationDestinations.Of(
                FingerSticksOnlyNoticeJob.Notice.Type.ToWireString(),
                FingerSticksOnlyNoticeJob.Notice.Actions![0].ActionId.ParseNotificationActionId())
            .Should().Be(NotificationDestination.Connector);

    private Task RunAsync()
    {
        var contexts = _provider.GetRequiredService<INocturneDbContextFactory>();
        return new FingerSticksOnlyNoticeJob(
                _provider,
                new OwnerNotices(
                    _provider, new OwnerNoticeLedger(contexts), Mock.Of<ITenantMembershipRepository>(), NullLogger<OwnerNotices>.Instance),
                new ActiveTenantSnapshot(new TenantRepository(contexts), TimeProvider.System, NullLogger<ActiveTenantSnapshot>.Instance),
                new ConfigurationBuilder().Build(), new FakeTimeProvider(Now), NullLogger<FingerSticksOnlyNoticeJob>.Instance)
            .RunAsync(JobRuns.Platform(_provider, new DateTimeOffset(Now)), CancellationToken.None);
    }
}
