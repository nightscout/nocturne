using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Each state of the relay plan as this instance acts on it: what the status shows, whether the
/// banner shows and to whom, and the notice owners and admins get on a channel that is not the relay.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayLapseTests : IAsyncLifetime
{
    private static readonly Guid FirstTenant = Guid.NewGuid();
    private static readonly Guid SecondTenant = Guid.NewGuid();

    private readonly RelayRig _rig = new();
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqliteWithTenant(FirstTenant, "first");
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly List<InAppNotification> _active = [];
    private readonly List<(string UserId, string Version, Dictionary<string, object> Metadata, NotificationUrgency? Urgency)> _sent = [];
    private readonly List<(Guid Id, NotificationArchiveReason Reason)> _archived = [];
    private readonly Dictionary<Guid, string[]> _owners = [];
    private readonly List<PlatformAdminMembership> _admins = [];
    private readonly HashSet<string> _failing = [];
    private readonly ServiceProvider _provider;

    public RelayLapseTests()
    {
        _database.SeedTenant(SecondTenant, "second");

        _notifications
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Returns((string userId, InAppNotificationType type, string _, NotificationCategory? _, NotificationUrgency? urgency,
                string? _, string? _, string? _, string? sourceId, List<NotificationActionDto>? _,
                ResolutionConditions? _, Dictionary<string, object>? metadata, CancellationToken _) =>
            {
                type.Should().Be(InAppNotificationType.SystemRelayEnding);
                if (_failing.Contains(userId))
                    throw new InvalidOperationException("send failed");
                _sent.Add((userId, sourceId!, metadata!, urgency));
                _active.Add(new InAppNotification
                {
                    Id = Guid.NewGuid(), UserId = userId, Type = type.ToWireString(), Source = RelayEndingNoticeJob.Source, SourceId = sourceId,
                });
                return Task.FromResult(new InAppNotificationDto());
            });
        _notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, NotificationArchiveReason reason, string _, CancellationToken _) =>
            {
                _archived.Add((id, reason));
                _active.RemoveAll(n => n.Id == id);
                return Task.FromResult(true);
            });

        var repository = new Mock<IInAppNotificationRepository>();
        repository
            .Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), RelayEndingNoticeJob.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string userId, string _, CancellationToken _) => _active.Where(n => n.UserId == userId).ToList());

        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid tenantId, CancellationToken _) => OwnersOf(tenantId));

        _members.Setup(m => m.ListPlatformAdminsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PlatformAdminDirectory(_admins, _admins.Count));

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(_ => owners.Object);
        services.AddScoped(_ => _notifications.Object);
        services.AddScoped(_ => repository.Object);
        _provider = services.BuildServiceProvider();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        _database.Dispose();
        await _rig.DisposeAsync();
    }

    private DateTimeOffset Now => _rig.Time.GetUtcNow();

    [Fact]
    public async Task AnActivePlanDeliversAndWarnsNoOne()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Active, PaidThrough: Now.AddDays(30)));

        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.State.Should().Be(RelayEntitlementState.Active);
        entitlement.RelayDelivers.Should().BeTrue();
        entitlement.EndingSoon.Should().BeFalse();

        (await NoticeFor(Caller.Owner)).Show.Should().BeFalse();
        await Job().CheckAsync(CancellationToken.None);
        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedPaymentStillDeliversAndWarnsEveryOwnerAndAdminOnce()
    {
        var admin = Guid.NewGuid();
        _admins.Add(new PlatformAdminMembership(admin, SecondTenant, "second", "Second"));
        var paidThrough = Now.AddDays(-1);
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.PastDue, PaidThrough: paidThrough));

        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.State.Should().Be(RelayEntitlementState.PastDue);
        entitlement.RelayDelivers.Should().BeTrue("a failed payment stops nothing until grace ends");
        entitlement.EndingSoon.Should().BeTrue();

        var notice = await NoticeFor(Caller.Owner);
        notice.Show.Should().BeTrue();
        notice.PaymentFailed.Should().BeTrue();
        notice.Ended.Should().BeFalse();

        await Job().CheckAsync(CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _sent.Select(s => s.UserId).Should().BeEquivalentTo(AllOwners().Append(admin.ToString()));
        _sent.Should().OnlyContain(s => s.Version == "past_due:" + paidThrough.ToUnixTimeSeconds());
        _sent.Should().OnlyContain(s => (bool)s.Metadata["PaymentFailed"] && !(bool)s.Metadata["Ended"]);
        _sent.Should().OnlyContain(s => s.Urgency == NotificationUrgency.Warn, "the relay still delivers");
        _sent.Should().OnlyContain(s => (bool)s.Metadata["ServerAdmin"] == (s.UserId == admin.ToString()),
            "only a server admin holds the plan, so only an admin is asked to pay");
    }

    [Fact]
    public async Task APlanThatEndsWithNoWarningIsToldOnceAsStopped()
    {
        var paidThrough = Now.AddDays(-3);
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended, PaidThrough: paidThrough));

        await Job().CheckAsync(CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _sent.Select(s => s.UserId).Should().BeEquivalentTo(AllOwners());
        _sent.Should().OnlyContain(s => s.Version == "ended:" + paidThrough.ToUnixTimeSeconds());
        _sent.Should().OnlyContain(s => (bool)s.Metadata["Ended"] && !(bool)s.Metadata["PaymentFailed"]);
        _sent.Should().OnlyContain(s => s.Urgency == NotificationUrgency.Urgent, "relayed alerts have stopped");
    }

    [Theory]
    [InlineData(Caller.Owner, false)]
    [InlineData(Caller.Admin, true)]
    public async Task TheBannerSaysWhetherTheCallerHoldsThePlan(Caller caller, bool serverAdmin)
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.PastDue, PaidThrough: Now.AddDays(-1)));

        var notice = await NoticeFor(caller);

        notice.Show.Should().BeTrue();
        notice.ServerAdmin.Should().Be(serverAdmin);
    }

    [Fact]
    public async Task GraceDeliversUntilItEndsAndCountsDownToThatDate()
    {
        var graceUntil = Now.AddDays(14);
        await _rig.ConnectAsync(new FakeRelay.TokenShape(
            RelayEntitlementState.Grace, PaidThrough: Now.AddDays(-1), GraceUntil: graceUntil));

        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.State.Should().Be(RelayEntitlementState.Grace);
        entitlement.RelayDelivers.Should().BeTrue();
        entitlement.GraceUntil.Should().Be(graceUntil);

        var notice = await NoticeFor(Caller.Admin);
        notice.Show.Should().BeTrue();
        notice.PaymentFailed.Should().BeFalse();
        notice.GraceUntil.Should().Be(graceUntil);

        await Job().CheckAsync(CancellationToken.None);
        _sent.Should().HaveCount(AllOwners().Count())
            .And.OnlyContain(s => s.Version == graceUntil.ToUnixTimeSeconds().ToString()
                && (string)s.Metadata["GraceUntil"] == graceUntil.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task OnceGraceEndsTheRelayStopsAndTheBannerSaysSoWithoutANewNotice()
    {
        var graceUntil = Now.AddHours(2);
        await _rig.ConnectAsync(new FakeRelay.TokenShape(
            RelayEntitlementState.Grace, PaidThrough: Now.AddDays(-13), GraceUntil: graceUntil));
        await Job().CheckAsync(CancellationToken.None);
        var told = _sent.Count;

        _rig.Time.Advance(TimeSpan.FromHours(3));

        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.State.Should().Be(RelayEntitlementState.Ended);
        entitlement.RelayDelivers.Should().BeFalse("the relay stops at grace_until even before a token says ended");
        entitlement.Standing.Should().Be(RelayEntitlementStanding.Current);

        var notice = await NoticeFor(Caller.Owner);
        notice.Show.Should().BeTrue();
        notice.Ended.Should().BeTrue();

        await Job().CheckAsync(CancellationToken.None);
        _sent.Should().HaveCount(told);
        _archived.Should().BeEmpty("the notice that the relay stopped stays");
    }

    [Fact]
    public async Task AnEndedPlanDoesNotDeliver()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended, PaidThrough: Now.AddDays(-20)));

        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.State.Should().Be(RelayEntitlementState.Ended);
        entitlement.RelayDelivers.Should().BeFalse();
        (await NoticeFor(Caller.Owner)).Ended.Should().BeTrue();
    }

    [Fact]
    public async Task AnExpiredTokenStopsDeliveryButIsNeverReadAsEnded()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Active, PaidThrough: Now.AddDays(30)));
        _rig.Relay.Unreachable = true;

        _rig.Time.Advance(TimeSpan.FromHours(7));

        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.Standing.Should().Be(RelayEntitlementStanding.Expired);
        entitlement.State.Should().Be(RelayEntitlementState.Active);
        entitlement.RelayDelivers.Should().BeFalse();
        entitlement.EndingSoon.Should().BeFalse();
        (await NoticeFor(Caller.Owner)).Show.Should().BeFalse();
    }

    [Fact]
    public async Task ARefusedKeyStopsDelivery()
    {
        await _rig.ConnectAsync();
        await _rig.Store.MarkKeyRefusedAsync(_rig.Store.Current.Key!.Thumbprint, CancellationToken.None);

        var status = await _rig.Status.GetAsync(CancellationToken.None);
        status.Phase.Should().Be(RelayConnectionPhase.KeyRefused);
        status.Entitlement!.RelayDelivers.Should().BeFalse();
    }

    [Fact]
    public async Task PayingAgainArchivesTheNotices()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(
            RelayEntitlementState.Grace, PaidThrough: Now.AddDays(-1), GraceUntil: Now.AddDays(13)));
        await Job().CheckAsync(CancellationToken.None);
        _active.Should().NotBeEmpty();

        _rig.Relay.DefaultPlan = new FakeRelay.TokenShape(RelayEntitlementState.Active, PaidThrough: Now.AddDays(30));
        _rig.Time.Advance(TimeSpan.FromHours(1));
        (await _rig.Entitlements.RefreshAsync(_rig.Store.Current, CancellationToken.None)).Outcome
            .Should().Be(RelayRefreshOutcome.Refreshed);
        await Job().CheckAsync(CancellationToken.None);

        _active.Should().BeEmpty();
        _archived.Should().OnlyContain(a => a.Reason == NotificationArchiveReason.Completed);
        (await NoticeFor(Caller.Owner)).Show.Should().BeFalse();
    }

    [Fact]
    public async Task ANewLapseIsToldAgainAndReplacesTheOldNotice()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.PastDue, PaidThrough: Now.AddDays(-1)));
        await Job().CheckAsync(CancellationToken.None);
        var first = _active.Select(n => n.Id).ToList();

        var graceUntil = Now.AddDays(14);
        _rig.Relay.DefaultPlan = new FakeRelay.TokenShape(
            RelayEntitlementState.Grace, PaidThrough: Now.AddDays(-1), GraceUntil: graceUntil);
        _rig.Time.Advance(TimeSpan.FromHours(1));
        await _rig.Entitlements.RefreshAsync(_rig.Store.Current, CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _archived.Select(a => a.Id).Should().BeEquivalentTo(first);
        _archived.Should().OnlyContain(a => a.Reason == NotificationArchiveReason.Superseded);
        _active.Should().HaveCount(AllOwners().Count())
            .And.OnlyContain(n => n.SourceId == graceUntil.ToUnixTimeSeconds().ToString());
    }

    [Fact]
    public async Task AFailedSendIsTriedAgainNextRun()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.PastDue, PaidThrough: Now.AddDays(-1)));
        var failing = AllOwners().First();
        _failing.Add(failing);

        await Job().CheckAsync(CancellationToken.None);
        _sent.Select(s => s.UserId).Should().NotContain(failing).And.HaveCount(AllOwners().Count() - 1);

        _failing.Clear();
        await Job().CheckAsync(CancellationToken.None);
        _sent.Select(s => s.UserId).Should().BeEquivalentTo(AllOwners());
    }

    [Fact]
    public async Task DisconnectingArchivesTheNotices()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.PastDue, PaidThrough: Now.AddDays(-1)));
        await Job().CheckAsync(CancellationToken.None);

        await _rig.Connector.DisconnectAsync(CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _active.Should().BeEmpty();
        (await NoticeFor(Caller.Owner)).Show.Should().BeFalse();
    }

    [Theory]
    [InlineData(Caller.Member)]
    [InlineData(Caller.FormerOwner)]
    [InlineData(Caller.ApiKey)]
    public async Task OnlyOwnersAndAdminsAreShownTheBanner(Caller caller)
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended));

        (await NoticeFor(caller)).Show.Should().BeFalse();
    }

    public enum Caller
    {
        Owner,
        FormerOwner,
        Member,
        Admin,
        ApiKey,
    }

    private async Task<RelayNoticeResponse> NoticeFor(Caller caller)
    {
        var tenantId = FirstTenant;
        var subjectId = Guid.NewGuid();
        var role = caller is Caller.Member
            ? new TenantMemberRoleRecord(Guid.NewGuid(), "Caretaker", RoleSeeds.Caretaker, [Scope.ReportsRead])
            : new TenantMemberRoleRecord(Guid.NewGuid(), "Owner", RoleSeeds.Owner, [Scope.FullAccess]);
        DateTime? endsAt = caller is Caller.FormerOwner ? Now.UtcDateTime.AddDays(-1) : null;
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.FindMemberAsync(tenantId, subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(new TenantMemberRecord(
            Guid.NewGuid(), tenantId, subjectId, "Member", "member", true, false, false, SubjectKind.Local, null,
            caller is Caller.Admin, true, [role], null, null, null, false, endsAt, null, null, DateTime.UnixEpoch, []));

        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = caller is Caller.ApiKey ? AuthType.ApiKey : AuthType.SessionCookie,
            SubjectId = subjectId,
            IsPlatformAdmin = caller is Caller.Admin,
        };
        var controller = new RelayNoticeController(
            _rig.Entitlements, _rig.Store, Mock.Of<ITenantAccessor>(t => t.TenantId == tenantId), members.Object, _rig.Time)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };

        var result = await controller.GetRelayNotice(CancellationToken.None);
        return (RelayNoticeResponse)((OkObjectResult)result.Result!).Value!;
    }

    private string[] OwnersOf(Guid tenantId)
    {
        if (!_owners.TryGetValue(tenantId, out var owners))
            _owners[tenantId] = owners = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
        return owners;
    }

    private IEnumerable<string> AllOwners() => new[] { FirstTenant, SecondTenant }.SelectMany(OwnersOf);

    private RelayEndingNoticeJob Job() => new(
        _provider,
        _rig.Entitlements,
        _rig.Store,
        new OwnerNoticeLedger(_provider.GetRequiredService<INocturneDbContextFactory>()),
        new ActiveTenantSnapshot(
            new TenantRepository(_provider.GetRequiredService<INocturneDbContextFactory>()),
            _rig.Time,
            NullLogger<ActiveTenantSnapshot>.Instance),
        _members.Object,
        _rig.Time,
        NullLogger<RelayEndingNoticeJob>.Instance);
}
