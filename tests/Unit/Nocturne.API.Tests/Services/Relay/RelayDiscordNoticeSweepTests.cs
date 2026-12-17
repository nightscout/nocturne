using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private const string Held = "111111111111111111";
    private const string Unheld = "222222222222222222";

    private readonly RelayRig _rig = new();
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "first");
    private readonly Mock<IAlertRepository> _alerts = new();
    private readonly Mock<IRelayChannelGate> _gate = new();
    private readonly List<(Guid Tenant, InAppNotification Notice)> _active = [];
    private readonly HashSet<Guid> _failingTenants = [];
    private readonly HashSet<string> _alerted = [Unheld];
    private readonly List<Guid> _archived = [];
    private readonly List<(Guid Tenant, string Member, string UserId)> _cleared = [];
    private readonly Guid _member = Guid.CreateVersion7();
    private readonly ServiceProvider _provider;
    private RelayHealth _health = Carrying("discord");
    private bool _ruleEnabled = true;

    /// <summary>
    /// The active-tenant list's clock, which the settle tests do not advance: a refresh in the
    /// background would share the test database's one connection with the sweep.
    /// </summary>
    private readonly FakeTimeProvider _tenantClock = new(RelayRig.Start);

    public RelayDiscordNoticeSweepTests()
    {
        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _alerted.Select(user => DiscordRule(user, _ruleEnabled)).ToList());
        _gate.Setup(g => g.HealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _health);

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(sp => NotificationsOf(sp.GetRequiredService<ITenantAccessor>().TenantId));
        services.AddScoped(sp => NoticesOf(sp.GetRequiredService<ITenantAccessor>().TenantId));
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
        db.Tenants.Add(new TenantEntity { Id = OtherTenant, Slug = "second" });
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

    /// <summary>The notification service a scope of <paramref name="tenant"/> gets; its archives fail in a failing tenant.</summary>
    private IInAppNotificationService NotificationsOf(Guid tenant)
    {
        var notifications = new Mock<IInAppNotificationService>();
        notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), NotificationArchiveReason.ConditionMet, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, NotificationArchiveReason _, string _, CancellationToken _) =>
            {
                _archived.Add(id);
                return Task.FromResult(true);
            });
        notifications
            .Setup(n => n.ArchiveBySourceAsync(
                It.IsAny<string>(), InAppNotificationType.SystemRelayDiscordNotLinked, It.IsAny<string>(),
                NotificationArchiveReason.ConditionMet, It.IsAny<CancellationToken>()))
            .Returns((string member, InAppNotificationType _, string userId, NotificationArchiveReason _, CancellationToken _) =>
            {
                if (_failingTenants.Contains(tenant))
                    throw new InvalidOperationException("archive failed");
                _cleared.Add((tenant, member, userId));
                return Task.FromResult(true);
            });
        return notifications.Object;
    }

    /// <summary>The active notices of <paramref name="tenant"/>; the read fails in a failing tenant.</summary>
    private IInAppNotificationRepository NoticesOf(Guid tenant)
    {
        var repository = new Mock<IInAppNotificationRepository>();
        repository
            .Setup(r => r.GetEveryonesActiveBySourceAsync(RelayDiscordNotice.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _failingTenants.Contains(tenant)
                ? throw new InvalidOperationException("read failed")
                : _active.Where(n => n.Tenant == tenant && !_archived.Contains(n.Notice.Id)).Select(n => n.Notice).ToList());
        return repository.Object;
    }

    private ChatIdentityDirectoryEntry Link(string user, Guid? tenant = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Platform = "discord",
        PlatformUserId = user,
        TenantId = tenant ?? Tenant,
        NocturneUserId = _member,
        Label = tenant == OtherTenant ? "away" : "home",
        DisplayName = tenant == OtherTenant ? "away" : "home",
    };

    private static AlertRuleRecord DiscordRule(string user, bool enabled)
    {
        var id = Guid.NewGuid();
        return new AlertRuleRecord(
            new AlertRuleSnapshot(id, Tenant, "Low", AlertConditionType.Threshold, "{}", AlertRuleSeverity.Critical, "{}", 0, false, null),
            null, enabled, null, null,
            [new AlertRuleChannelSnapshot(Guid.NewGuid(), id, ChannelType.DiscordDm, user, null, 0)]);
    }

    private Guid Notice(string user, Guid? tenant = null)
    {
        var notice = new InAppNotification
        {
            Id = Guid.NewGuid(),
            UserId = _member.ToString(),
            Type = InAppNotificationType.SystemRelayDiscordNotLinked.ToWireString(),
            Source = RelayDiscordNotice.Source,
            SourceId = user,
        };
        _active.Add((tenant ?? Tenant, notice));
        return notice.Id;
    }

    private RelayDiscordNoticeSweep Sweep(RelayChat? chat = null) => new(
        _provider,
        _gate.Object,
        _rig.DiscordStore,
        chat ?? _rig.Chat,
        new ActiveTenantSnapshot(
            new TenantRepository(_provider.GetRequiredService<INocturneDbContextFactory>()),
            _tenantClock,
            NullLogger<ActiveTenantSnapshot>.Instance),
        _provider.GetRequiredService<INocturneDbContextFactory>(),
        _rig.Time,
        NullLogger<RelayDiscordNoticeSweep>.Instance);

    [Fact]
    public async Task ANoticeStaysWhileTheRelayCarriesDiscordAndHoldsNoLinkForAnAccountARuleAlerts()
    {
        Notice(Unheld);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().BeEmpty();
    }

    [Fact]
    public async Task ANoticeGoesOnceTheRelayLinksTheAccountThoughARuleStillAlertsIt()
    {
        _alerted.Add(Held);
        var notice = Notice(Held);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(notice);
    }

    [Theory]
    [InlineData(RelayHealthState.Down)]
    [InlineData(RelayHealthState.Degraded)]
    public async Task ANoticeStaysWhileTheRelayIsNotDelivering(RelayHealthState state)
    {
        _health = new RelayHealth(state, RelayHold.None, null, new Dictionary<string, RelayTransportStatus>())
        {
            RelayPlatforms = new HashSet<string> { "discord" },
        };
        Notice(Unheld);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().BeEmpty();
    }

    [Fact]
    public async Task ANoticeStaysWhileThisProcessHasNotHeardWhichAccountsTheRelayLinks()
    {
        _alerted.Add(Held);
        Notice(Held);
        var chat = new RelayChat(new RelayConnectionState(_rig.Time), _rig.Time, NullLogger<RelayChat>.Instance);

        await Sweep(chat).SweepAsync(CancellationToken.None);

        _archived.Should().BeEmpty();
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
    public async Task ALinkInAnotherTenantDoesNotKeepTheNotice()
    {
        var here = Notice(Unheld);
        var there = Notice(Unheld, OtherTenant);
        await using (var db = _database.CreateContext())
        {
            db.ChatIdentityDirectory.RemoveRange(db.ChatIdentityDirectory.Where(d => d.PlatformUserId == Unheld));
            db.ChatIdentityDirectory.Add(Link(Unheld, OtherTenant));
            await db.SaveChangesAsync();
        }

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(here);
        _archived.Should().NotContain(there);
    }

    [Fact]
    public async Task ATenantThatFailsDoesNotStopTheOthers()
    {
        _failingTenants.Add(Tenant);
        var there = Notice(Unheld, OtherTenant);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().ContainSingle().Which.Should().Be(there, "the member links no account in the other tenant");
    }

    [Theory]
    [InlineData("no_rule")]
    [InlineData("own_bot")]
    public async Task ANoticeGoesForAReasonThatCanBeBriefOnlyOnceItHasHeldForTheSettleTime(string why)
    {
        var notice = Notice(Unheld);
        if (why == "no_rule")
            _ruleEnabled = false;
        else
            _health = Carrying("telegram");
        var sweep = Sweep();

        await sweep.SweepAsync(CancellationToken.None);
        _rig.Time.Advance(RelayDiscordNoticeSweep.SettleTime - TimeSpan.FromMinutes(1));
        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().BeEmpty();

        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task AReasonThatEndsBeforeTheSettleTimeStartsItsClockAgain()
    {
        Notice(Unheld);
        var sweep = Sweep();

        _ruleEnabled = false;
        await sweep.SweepAsync(CancellationToken.None);
        _rig.Time.Advance(RelayDiscordNoticeSweep.SettleTime - TimeSpan.FromMinutes(1));
        _ruleEnabled = true;
        await sweep.SweepAsync(CancellationToken.None);
        _ruleEnabled = false;
        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        await sweep.SweepAsync(CancellationToken.None);

        _archived.Should().BeEmpty();
    }

    [Theory]
    [InlineData("not_connected")]
    [InlineData("withdrawn")]
    public async Task ANoticeGoesAtOnceWhenDiscordStopsGoingThroughTheRelay(string why)
    {
        var notice = Notice(Unheld);
        if (why == "not_connected")
            _health = RelayHealth.NotConnected;
        else
            _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", null);

        await Sweep().SweepAsync(CancellationToken.None);

        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task WithoutTheRelaysDiscordApplicationTheSweepStopsVisitingTenantsOnceNoNoticeIsLeft()
    {
        var notice = Notice(Unheld);
        _health = RelayHealth.NotConnected;
        _rig.DiscordStore.Record = RelayDiscordRecord.None;
        var sweep = Sweep();

        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().Equal(notice);

        _alerts.Invocations.Clear();
        Notice(Unheld);
        await sweep.SweepAsync(CancellationToken.None);
        _alerts.Invocations.Should().BeEmpty("no relayed Discord alert can raise a notice without the application");
        _gate.Verify(g => g.HealthAsync(It.IsAny<CancellationToken>()), Times.Once);

        _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD");
        _health = Carrying("discord");
        await sweep.SweepAsync(CancellationToken.None);
        _alerts.Invocations.Should().NotBeEmpty();
        _gate.Verify(g => g.HealthAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ANoticeKeptWhileItSettlesKeepsTheSweepFromGoingQuiet()
    {
        var notice = Notice(Unheld);
        _rig.DiscordStore.Record = RelayDiscordRecord.None;
        _health = Carrying("telegram");
        var sweep = Sweep();

        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().BeEmpty();

        _rig.Time.Advance(RelayDiscordNoticeSweep.SettleTime);
        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task ATenantWhoseReadFailedKeepsTheSweepFromGoingQuiet()
    {
        var notice = Notice(Unheld);
        _rig.DiscordStore.Record = RelayDiscordRecord.None;
        _health = RelayHealth.NotConnected;
        _failingTenants.Add(Tenant);
        var sweep = Sweep();

        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().BeEmpty();

        _failingTenants.Clear();
        await sweep.SweepAsync(CancellationToken.None);
        _archived.Should().Equal(notice);
    }

    [Fact]
    public async Task ASweepThatFindsTheRelaysDiscordApplicationDoesNotGoQuiet()
    {
        var sweep = Sweep();
        await sweep.SweepAsync(CancellationToken.None);

        var notice = Notice(Unheld);
        _rig.DiscordStore.Record = RelayDiscordRecord.None;
        _health = RelayHealth.NotConnected;
        await sweep.SweepAsync(CancellationToken.None);

        _archived.Should().Equal([notice], "the first sweep after the application is cleared visits every tenant");
    }

    [Fact]
    public async Task WhenTheRelayTakesALinkTheNoticesOfEveryMemberWithThatAccountGo()
    {
        await Sweep().ClearLinkedAsync(Unheld, CancellationToken.None);

        _cleared.Should().Equal((Tenant, _member.ToString(), Unheld));
    }

    [Fact]
    public async Task ClearingALinkCarriesOnPastATenantThatFails()
    {
        await using (var db = _database.CreateContext())
        {
            db.ChatIdentityDirectory.Add(Link(Unheld, OtherTenant));
            await db.SaveChangesAsync();
        }
        _failingTenants.Add(Tenant);

        await Sweep().ClearLinkedAsync(Unheld, CancellationToken.None);

        _cleared.Should().Equal((OtherTenant, _member.ToString(), Unheld));
    }

    [Fact]
    public async Task TheSweepRunsAgainAfterItsInterval()
    {
        var run = new Nocturne.Core.Contracts.Jobs.JobRun(null, null, 0, _provider, RelayRig.Start);

        var outcome = await Sweep().RunAsync(run, CancellationToken.None);

        outcome.Should().Be(Nocturne.Core.Contracts.Jobs.JobOutcome.Resume(null, RelayRig.Start + RelayDiscordNoticeSweep.Interval));
    }
}
