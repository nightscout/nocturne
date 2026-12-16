using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The notice that Nocturne Relay holds no link for a member's Discord account goes once that is no
/// longer so: the relay links the account, the member unlinks it, no rule sends it a Discord alert,
/// or Discord stops going through the relay.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayDiscordNoticeSweepTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly Guid Tenant = Guid.NewGuid();

    private const string Held = "111111111111111111";
    private const string Unheld = "222222222222222222";

    private readonly RelayRig _rig = new();
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "first");
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<IAlertRepository> _alerts = new();
    private readonly Mock<IRelayChannelGate> _gate = new();
    private readonly List<InAppNotification> _active = [];
    private readonly List<Guid> _archived = [];
    private readonly Guid _member = Guid.CreateVersion7();
    private readonly ServiceProvider _provider;
    private RelayHealth _health = Carrying("discord");
    private bool _ruleEnabled = true;

    public RelayDiscordNoticeSweepTests()
    {
        _notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), NotificationArchiveReason.ConditionMet, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, NotificationArchiveReason _, string _, CancellationToken _) =>
            {
                _archived.Add(id);
                return Task.FromResult(true);
            });

        var repository = new Mock<IInAppNotificationRepository>();
        repository
            .Setup(r => r.GetEveryonesActiveBySourceAsync(RelayDiscordNotice.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _active.Where(n => !_archived.Contains(n.Id)).ToList());

        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [DiscordRule(Unheld, _ruleEnabled)]);
        _gate.Setup(g => g.HealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _health);

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(_ => _notifications.Object);
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => _alerts.Object);
        _provider = services.BuildServiceProvider();
    }

    public async Task InitializeAsync()
    {
        _rig.Relay.DiscordHello = $$"""{"application_id":"1100000000000000001","connect_code":"K7Q2.M9XD","links":["{{Held}}"],"guilds":[]}""";
        await _rig.ConnectAsync();
        await _rig.Worker.TickAsync(CancellationToken.None);
        await _rig.Worker.TickAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow + Wait;
        while (_rig.Chat.Discord is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD");

        await using var db = _database.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _member, Name = "dana" });
        foreach (var user in new[] { Held, Unheld })
            db.ChatIdentityDirectory.Add(Link(user));
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_rig.Worker.SessionTask is { } session)
        {
            foreach (var peer in _rig.Relay.OpenSockets)
                await peer.CloseAsync(1000);
            await session.WaitAsync(Wait).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        await _provider.DisposeAsync();
        _database.Dispose();
        await _rig.DisposeAsync();
    }

    private static RelayHealth Carrying(params string[] platforms) =>
        new(RelayHealthState.Up, RelayHold.None, null, new Dictionary<string, RelayTransportStatus>())
        {
            RelayPlatforms = platforms.ToHashSet(),
        };

    private ChatIdentityDirectoryEntry Link(string user) => new()
    {
        Id = Guid.CreateVersion7(),
        Platform = "discord",
        PlatformUserId = user,
        TenantId = Tenant,
        NocturneUserId = _member,
        Label = "home",
        DisplayName = "home",
    };

    private static AlertRuleRecord DiscordRule(string user, bool enabled)
    {
        var id = Guid.NewGuid();
        return new AlertRuleRecord(
            new AlertRuleSnapshot(id, Tenant, "Low", AlertConditionType.Threshold, "{}", AlertRuleSeverity.Critical, "{}", 0, false, null),
            null, enabled, null, null,
            [new AlertRuleChannelSnapshot(Guid.NewGuid(), id, ChannelType.DiscordDm, user, null, 0)]);
    }

    private Guid Notice(string user)
    {
        var notice = new InAppNotification
        {
            Id = Guid.NewGuid(),
            UserId = _member.ToString(),
            Type = InAppNotificationType.SystemRelayDiscordNotLinked.ToWireString(),
            Source = RelayDiscordNotice.Source,
            SourceId = user,
        };
        _active.Add(notice);
        return notice.Id;
    }

    private RelayDiscordNoticeSweep Sweep() => new(
        _provider,
        _gate.Object,
        _rig.DiscordStore,
        _rig.Chat,
        new ActiveTenantSnapshot(
            new TenantRepository(_provider.GetRequiredService<INocturneDbContextFactory>()),
            _rig.Time,
            NullLogger<ActiveTenantSnapshot>.Instance),
        _provider.GetRequiredService<INocturneDbContextFactory>(),
        NullLogger<RelayDiscordNoticeSweep>.Instance);

    [Fact]
    public async Task ANoticeStaysWhileTheRelayCarriesDiscordAndHoldsNoLinkForAnAccountARuleAlerts()
    {
        Notice(Unheld);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().BeEmpty();
    }

    [Fact]
    public async Task ANoticeGoesOnceTheRelayLinksTheAccount()
    {
        var notice = Notice(Held);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task ANoticeGoesWhenTheMemberNoLongerLinksTheAccount()
    {
        var notice = Notice(Unheld);
        await using (var db = _database.CreateContext())
        {
            db.ChatIdentityDirectory.RemoveRange(db.ChatIdentityDirectory.Where(d => d.PlatformUserId == Unheld));
            await db.SaveChangesAsync();
        }

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task ANoticeGoesWhenNoEnabledRuleSendsTheAccountADiscordAlert()
    {
        var notice = Notice(Unheld);
        _ruleEnabled = false;

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(notice);
    }

    [Theory]
    [InlineData("not_connected")]
    [InlineData("own_bot")]
    [InlineData("withdrawn")]
    public async Task ANoticeGoesWhenDiscordStopsGoingThroughTheRelay(string why)
    {
        var notice = Notice(Unheld);
        switch (why)
        {
            case "not_connected":
                _health = RelayHealth.NotConnected;
                break;
            case "own_bot":
                _health = Carrying("telegram");
                break;
            default:
                _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", null);
                break;
        }

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task WhenTheRelayTakesALinkTheNoticesOfEveryMemberWithThatAccountGo()
    {
        await Sweep().ClearLinkedAsync(Unheld, CancellationToken.None);

        _notifications.Verify(n => n.ArchiveBySourceAsync(
            _member.ToString(), InAppNotificationType.SystemRelayDiscordNotLinked, Unheld,
            NotificationArchiveReason.ConditionMet, It.IsAny<CancellationToken>()), Times.Once);
        _notifications.Verify(n => n.ArchiveBySourceAsync(
            It.IsAny<string>(), It.IsAny<InAppNotificationType>(), Held,
            It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheSweepRunsAgainAfterItsInterval()
    {
        var run = new Nocturne.Core.Contracts.Jobs.JobRun(null, null, 0, _provider, RelayRig.Start);

        var outcome = await Sweep().RunAsync(run, CancellationToken.None);

        outcome.Should().Be(Nocturne.Core.Contracts.Jobs.JobOutcome.Resume(null, RelayRig.Start + RelayDiscordNoticeSweep.Interval));
    }
}
