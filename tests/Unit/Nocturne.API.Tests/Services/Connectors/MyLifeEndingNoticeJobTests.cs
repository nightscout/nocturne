using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

[Trait("Category", "Unit")]
public sealed class MyLifeEndingNoticeJobTests : IDisposable
{
    private static readonly Guid OnMyLife = Guid.NewGuid();
    private static readonly Guid TurnedOff = Guid.NewGuid();
    private static readonly Guid OnGlooko = Guid.NewGuid();
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqlite();
    private readonly Dictionary<Guid, List<string>> _owners = new[] { OnMyLife, TurnedOff, OnGlooko }
        .ToDictionary(t => t, _ => new List<string> { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() });
    private readonly List<(Guid TenantId, string UserId, InAppNotificationType Type, string Title, string? Subtitle,
        List<NotificationActionDto>? Actions, Dictionary<string, object>? Metadata)> _sent = [];
    private readonly HashSet<string> _failing = [];
    private readonly ServiceProvider _provider;

    public MyLifeEndingNoticeJobTests()
    {
        foreach (var tenant in _owners.Keys)
            _database.SeedTenant(tenant, tenant.ToString("N"));

        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid tenant, CancellationToken _) => _owners.GetValueOrDefault(tenant) ?? []);
        var repository = new Mock<IInAppNotificationRepository>();
        repository.Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped<IConnectorConfigurationRepository>(provider => new ConnectorConfigurationRepository(
            _database.CreateContext(provider.GetRequiredService<ITenantAccessor>().TenantId).AsFactory(), time: TimeProvider.System));
        services.AddScoped(_ => owners.Object);
        services.AddScoped(_ => repository.Object);
        services.AddScoped(provider => Recording(provider.GetRequiredService<ITenantAccessor>()));
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task Each_owner_of_a_site_that_uses_mylife_is_told_once()
    {
        await ConfigureAsync();

        await RunAsync();
        await RunAsync();

        _sent.Select(s => (s.TenantId, s.UserId)).Should().BeEquivalentTo(_owners[OnMyLife].Select(o => (OnMyLife, o)));
        _sent.Should().OnlyContain(s => s.Type == InAppNotificationType.ConnectorSourceEnding
            && s.Title == NotificationLabel.MyLifeCloudEnding.ToWireString()
            && s.Subtitle == NotificationLabel.MyLifeCloudEndingSubtitle.ToWireString());
    }

    [Fact]
    public async Task The_notice_opens_the_mylife_connector()
    {
        await ConfigureAsync();

        await RunAsync();

        var sent = _sent[0];
        var action = sent.Actions.Should().ContainSingle().Subject;
        NotificationDestinations.Of(sent.Type.ToWireString(), action.ActionId.ParseNotificationActionId())
            .Should().Be(NotificationDestination.Connector);
        sent.Metadata.Should().Contain(NotificationDestinations.ConnectorIdKey, "mylife");
    }

    [Fact]
    public async Task An_owner_who_joins_and_a_site_that_starts_with_mylife_later_are_told_on_a_later_run()
    {
        await ConfigureAsync();
        await RunAsync();
        _sent.Clear();

        var joined = Guid.NewGuid().ToString();
        _owners[OnMyLife].Add(joined);
        await SaveAsync(TurnedOff, "mylife", enabled: true);
        await RunAsync();

        _sent.Select(s => s.UserId).Should().BeEquivalentTo([joined, .. _owners[TurnedOff]]);
    }

    [Fact]
    public async Task A_notice_that_could_not_be_sent_is_sent_on_the_next_run()
    {
        await ConfigureAsync();
        await SaveAsync(TurnedOff, "mylife", enabled: true);
        var failing = _owners[OnMyLife][0];
        _failing.Add(failing);

        await RunAsync();

        _sent.Select(s => s.UserId).Should().BeEquivalentTo([_owners[OnMyLife][1], .. _owners[TurnedOff]]);

        _failing.Clear();
        _sent.Clear();
        await RunAsync();

        _sent.Should().ContainSingle().Which.UserId.Should().Be(failing);
    }

    [Theory]
    [InlineData("false", 0)]
    [InlineData("true", 2)]
    public async Task Nobody_is_told_while_the_server_has_mylife_turned_off(string enabledOnServer, int told)
    {
        await ConfigureAsync();

        await RunAsync(enabledOnServer);

        _sent.Should().HaveCount(told);
    }

    [Fact]
    public async Task The_job_comes_due_again_an_hour_after_each_run()
    {
        (await RunAsync()).Should().Be(JobOutcome.Resume(null, StartedAt.AddHours(1)));
    }

    private async Task ConfigureAsync()
    {
        await SaveAsync(OnMyLife, "mylife", enabled: true);
        await SaveAsync(TurnedOff, "mylife", enabled: false);
        await SaveAsync(OnGlooko, "glooko", enabled: true);
    }

    private async Task SaveAsync(Guid tenant, string connector, bool enabled)
    {
        await using var scope = TenantJobScope.Open(
            _provider, new TenantContext(tenant, tenant.ToString("N"), "Test", true, IsDemo: false), "test");
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationRepository>()
            .SetActiveAsync(connector, enabled, null, CancellationToken.None);
    }

    private Task<JobOutcome> RunAsync(string? enabledOnServer = null)
    {
        var contexts = _provider.GetRequiredService<INocturneDbContextFactory>();
        var job = new MyLifeEndingNoticeJob(
            _provider,
            new OwnerNotices(
                _provider, new OwnerNoticeLedger(contexts), Mock.Of<ITenantMembershipRepository>(),
                NullLogger<OwnerNotices>.Instance),
            new ActiveTenantSnapshot(
                new TenantRepository(contexts), TimeProvider.System, NullLogger<ActiveTenantSnapshot>.Instance),
            new ConfigurationBuilder()
                .AddInMemoryCollection([new KeyValuePair<string, string?>("Connectors:MyLife:Enabled", enabledOnServer)])
                .Build(),
            NullLogger<MyLifeEndingNoticeJob>.Instance);
        return job.RunAsync(JobRuns.Platform(_provider, StartedAt), CancellationToken.None);
    }

    private IInAppNotificationService Recording(ITenantAccessor tenant)
    {
        var notifications = new Mock<IInAppNotificationService>();
        notifications
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Returns((string userId, InAppNotificationType type, string title, NotificationCategory? _, NotificationUrgency? _,
                string? _, string? _, string? subtitle, string? _, List<NotificationActionDto>? actions,
                ResolutionConditions? _, Dictionary<string, object>? metadata, CancellationToken _) =>
            {
                if (_failing.Contains(userId))
                    throw new InvalidOperationException("send failed");
                _sent.Add((tenant.TenantId, userId, type, title, subtitle, actions, metadata));
                return Task.FromResult(new InAppNotificationDto());
            });
        return notifications.Object;
    }
}
