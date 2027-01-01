using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertAcknowledgementServiceTests
{
    private readonly string _databaseName = $"acknowledgement_tests_{Guid.NewGuid()}";
    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly DbContextOptions<NocturneDbContext> _options;
    private readonly INocturneDbContextFactory _factory;
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IEngineAlarmRelay> _alarmRelay = new();
    private readonly Mock<ITenantMemberService> _members = new();
    private readonly AlertAcknowledgementService _service;
    private readonly ReadAtPublishRecordChanges<int> _changes;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly ITenantAccessor _tenantAccessor;

    public AlertAcknowledgementServiceTests()
    {
        _options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(_databaseName, _databaseRoot)
            .Options;
        using (var db = new NocturneDbContext(_options))
        {
            db.Database.EnsureCreated();
        }
        _factory = TestDbContextFactory.ForOptions(_options, _tenantId);

        var tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        _tenantAccessor = tenantAccessor;

        _changes = new ReadAtPublishRecordChanges<int>(AcknowledgedCountAsync);
        _service = new AlertAcknowledgementService(
            _factory,
            _broadcast.Object,
            _members.Object,
            _alarmRelay.Object,
            AlertReceipts.Over(_factory),
            Lifecycles.Engine(),
            NullLogger<AlertAcknowledgementService>.Instance,
            TimeProvider.System,
            _changes);
    }

    private async Task<int> AcknowledgedCountAsync()
    {
        await using var db = NewUnfilteredContext();
        return await db.AlertExcursions.IgnoreQueryFilters().CountAsync(e => e.AcknowledgedAt != null);
    }

    /// <summary>The excursions stored as acknowledged when each acknowledgement was announced.</summary>
    private IReadOnlyList<int> AnnouncedAcknowledgements => _changes.ReadsAtEachPublishOf(typeof(AlertExcursion));

    /// <summary>
    /// Returns a context with query filters disabled — convenient for seed/assert paths
    /// that work across tenants. The service-under-test uses the real factory which sets
    /// <c>TenantId</c> per-test, so filters are intact during the actual call.
    /// </summary>
    private NocturneDbContext NewUnfilteredContext()
    {
        var ctx = new NocturneDbContext(_options);
        ctx.TenantId = _tenantId;
        return ctx;
    }

    private async Task<(Guid excursionId, Guid instanceId)> SeedActiveExcursionAsync(
        Guid? tenantId = null,
        DateTime? endedAt = null,
        DateTime? acknowledgedAt = null,
        bool isTest = false)
    {
        var t = tenantId ?? _tenantId;
        await using var db = new NocturneDbContext(_options);
        db.TenantId = t;
        var ruleId = Guid.NewGuid();
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = t,
            AlertRuleId = ruleId,
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            EndedAt = endedAt,
            AcknowledgedAt = acknowledgedAt,
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = t,
            AlertExcursionId = excursion.Id,
            Status = "triggered",
            TriggeredAt = excursion.StartedAt,
            IsTest = isTest,
        };
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        await db.SaveChangesAsync();
        return (excursion.Id, instance.Id);
    }

    // ---- AcknowledgeExcursionAsync ----

    [Fact]
    public async Task AcknowledgeExcursion_OpenExcursion_StampsAckAndSilencesInstances()
    {
        var (excursionId, instanceId) = await SeedActiveExcursionAsync();

        await _service.AcknowledgeExcursionAsync(_tenantId, excursionId, "system:auto-ack-on-trigger", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        await using var db = NewUnfilteredContext();
        var excursion = await db.AlertExcursions.IgnoreQueryFilters()
            .FirstAsync(e => e.Id == excursionId);
        excursion.AcknowledgedAt.Should().NotBeNull();
        excursion.AcknowledgedBy.Should().Be("system:auto-ack-on-trigger");

        var instance = await db.AlertInstances.IgnoreQueryFilters()
            .FirstAsync(i => i.Id == instanceId);
        instance.Status.Should().Be("acknowledged");
        AnnouncedAcknowledgements.Should().Equal([1], "the acknowledgement is saved before it is announced");

        _broadcast.Verify(
            x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeExcursion_KeepsTheAppAndTheTimeItWasGiven_BesideThePersonAndTheArrival()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var givenAt = DateTime.UtcNow.AddMinutes(-2);

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true,
            CancellationToken.None, new AcknowledgementOrigin(" Phone app ", givenAt));

        await using var db = NewUnfilteredContext();
        var stored = await db.AlertExcursions.SingleAsync();
        stored.AcknowledgedBy.Should().Be("user:bob");
        stored.AcknowledgedApp.Should().Be("Phone app");
        stored.AcknowledgementGivenAt.Should().Be(givenAt);
        stored.AcknowledgedAt.Should().BeAfter(givenAt.AddMinutes(1), "it is when the acknowledgement arrived");
        Broadcasts().Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            AcknowledgedBy = "user:bob",
            AcknowledgedApp = "Phone app",
            AcknowledgementGivenAt = (DateTime?)givenAt,
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task AcknowledgeExcursion_FromAClientThatSaysNothing_KeepsNoOrigin(string? app)
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true,
            CancellationToken.None, new AcknowledgementOrigin(app, null));

        await using var db = NewUnfilteredContext();
        var stored = await db.AlertExcursions.SingleAsync();
        stored.AcknowledgedAt.Should().NotBeNull();
        stored.AcknowledgedApp.Should().BeNull();
        stored.AcknowledgementGivenAt.Should().BeNull();
    }

    [Fact]
    public async Task AcknowledgeExcursion_ALaterAcknowledgementLeavesTheOriginOfTheFirst()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true,
            CancellationToken.None, new AcknowledgementOrigin("first", null));

        await _service.AcknowledgeAllAsync(
            _tenantId, "user:eve", CancellationToken.None, new AcknowledgementOrigin("second", DateTime.UtcNow));

        await using var db = NewUnfilteredContext();
        var stored = await db.AlertExcursions.SingleAsync();
        stored.AcknowledgedApp.Should().Be("first");
        stored.AcknowledgementGivenAt.Should().BeNull();
    }

    private async Task StartedAtAsync(Guid excursionId, DateTime startedAt)
    {
        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.SingleAsync(e => e.Id == excursionId)).StartedAt = startedAt;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AcknowledgeAll_LeavesAloneAnAlertThatOpenedAfterItWasGiven()
    {
        var givenAt = DateTime.UtcNow.AddMinutes(-2);
        var (early, _) = await SeedActiveExcursionAsync();
        var (sameMoment, _) = await SeedActiveExcursionAsync();
        await StartedAtAsync(sameMoment, givenAt);
        var (late, lateInstance) = await SeedActiveExcursionAsync();
        await StartedAtAsync(late, givenAt.AddSeconds(1));

        var answered = await _service.AcknowledgeAllAsync(
            _tenantId, "user:bob", CancellationToken.None, new AcknowledgementOrigin("Phone app", givenAt));

        answered.Should().BeEquivalentTo([early, sameMoment]);
        await using var db = NewUnfilteredContext();
        var stored = await db.AlertExcursions.ToDictionaryAsync(e => e.Id);
        stored[early].AcknowledgementGivenAt.Should().Be(givenAt);
        stored[sameMoment].AcknowledgementGivenAt.Should().Be(givenAt);
        stored[late].Should().BeEquivalentTo(
            new { AcknowledgedAt = (DateTime?)null, AcknowledgedBy = (string?)null, AcknowledgedApp = (string?)null });
        (await db.AlertInstances.SingleAsync(i => i.Id == lateInstance)).Status.Should().Be("triggered", "its escalation goes on");
        var broadcast = Broadcasts().Should().ContainSingle().Subject;
        broadcast.ExcursionIds.Should().BeEquivalentTo([early, sameMoment]);
        broadcast.AcknowledgementGivenAt.Should().Be(givenAt);
        _alarmRelay.Verify(
            r => r.ClearIfQuietAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids => !ids.Contains(late)), It.IsAny<CancellationToken>()),
            Times.Once);
        _alarmRelay.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AcknowledgeAll_WhenEveryAlertOpenedAfterItWasGiven_AnswersNone()
    {
        await SeedActiveExcursionAsync();

        var answered = await _service.AcknowledgeAllAsync(
            _tenantId, "user:bob", CancellationToken.None,
            new AcknowledgementOrigin("Phone app", DateTime.UtcNow.AddMinutes(-20)));

        answered.Should().BeEmpty();
        (await AcknowledgedCountAsync()).Should().Be(0);
        AnnouncedAcknowledgements.Should().BeEmpty();
        Broadcasts().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(600)]
    public async Task AcknowledgeAll_WithoutATimeOrWithOneStillToCome_AnswersEveryOpenAlert(int? minutesAhead)
    {
        var (first, _) = await SeedActiveExcursionAsync();
        var (second, _) = await SeedActiveExcursionAsync();
        var givenAt = minutesAhead is { } ahead ? DateTime.UtcNow.AddMinutes(ahead) : (DateTime?)null;

        var answered = await _service.AcknowledgeAllAsync(
            _tenantId, "user:bob", CancellationToken.None, new AcknowledgementOrigin("Phone app", givenAt));

        answered.Should().BeEquivalentTo([first, second]);
        Broadcasts().Should().ContainSingle().Which.AcknowledgementGivenAt.Should().BeNull();
        (await AcknowledgedCountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task AcknowledgeExcursion_NamedByItsId_AppliesAlthoughItOpenedAfterTheAnswerWasGiven()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true,
            CancellationToken.None, new AcknowledgementOrigin("Phone app", DateTime.UtcNow.AddMinutes(-20)));

        await using var db = NewUnfilteredContext();
        var stored = await db.AlertExcursions.SingleAsync();
        stored.AcknowledgedAt.Should().NotBeNull();
        stored.AcknowledgementGivenAt.Should().BeNull();
    }

    [Fact]
    public async Task Mute_KeepsTheAppAndTheTimeOfTheFirstAnswer()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var viewer = Member(Guid.NewGuid(), ViewerPermissions, Scope.DeviceNotify);
        var givenAt = DateTime.UtcNow.AddMinutes(-2);

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", viewer, broadcast: true, CancellationToken.None,
            new AcknowledgementOrigin(" Phone app ", givenAt));
        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", viewer, broadcast: true, CancellationToken.None,
            new AcknowledgementOrigin("Other phone app", DateTime.UtcNow));

        var mute = (await MutesAsync()).Should().ContainSingle().Subject;
        mute.App.Should().Be("Phone app");
        mute.GivenAt.Should().Be(givenAt);
        mute.CreatedAt.Should().BeAfter(givenAt.AddMinutes(1), "it is when the mute arrived");
    }

    [Fact]
    public async Task Mute_GivenBeforeTheAlertOpened_KeepsNoTime()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", Member(Guid.NewGuid(), ViewerPermissions, Scope.DeviceNotify),
            broadcast: true, CancellationToken.None, new AcknowledgementOrigin(" ", DateTime.UtcNow.AddMinutes(-20)));

        var mute = (await MutesAsync()).Should().ContainSingle().Subject;
        mute.App.Should().BeNull();
        mute.GivenAt.Should().BeNull();
    }

    private IReadOnlyList<AlertAcknowledgedEvent> Broadcasts() =>
        [.. _broadcast.Invocations
            .Where(i => i.Method.Name == nameof(ISignalRBroadcastService.BroadcastAlertAcknowledgedAsync))
            .Select(i => (AlertAcknowledgedEvent)i.Arguments[0]!)];

    [Fact]
    public async Task AcknowledgeExcursion_AcknowledgesOnlyTheAlertAsked()
    {
        var before = await SeedActiveExcursionAsync();
        var asked = await SeedActiveExcursionAsync();
        var after = await SeedActiveExcursionAsync();

        await _service.AcknowledgeExcursionAsync(
            _tenantId, asked.excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.Where(e => e.AcknowledgedAt != null).Select(e => e.Id).ToListAsync())
            .Should().Equal(asked.excursionId);
        (await db.AlertInstances.ToDictionaryAsync(i => i.Id, i => i.Status)).Should().BeEquivalentTo(
            new Dictionary<Guid, string>
            {
                [before.instanceId] = "triggered",
                [asked.instanceId] = "acknowledged",
                [after.instanceId] = "triggered",
            });
    }

    [Fact]
    public async Task AcknowledgeExcursion_BroadcastsNothingWhenTheCallerAsksForNoBroadcast()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "system:auto-ack-on-trigger", AlertAcknowledgementAuthority.System,
            broadcast: false, CancellationToken.None);

        AnnouncedAcknowledgements.Should().Equal(1);
        _broadcast.Verify(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()), Times.Never);
    }

    [Fact]
    public async Task AcknowledgeExcursion_AlreadyAcked_NoOp()
    {
        var (excursionId, instanceId) = await SeedActiveExcursionAsync(
            acknowledgedAt: DateTime.UtcNow.AddMinutes(-1));

        await using (var db = NewUnfilteredContext())
        {
            var instance = await db.AlertInstances.IgnoreQueryFilters()
                .FirstAsync(i => i.Id == instanceId);
            instance.Status = "acknowledged";
            await db.SaveChangesAsync();
        }

        await _service.AcknowledgeExcursionAsync(_tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        await using var db2 = NewUnfilteredContext();
        var excursion = await db2.AlertExcursions.IgnoreQueryFilters()
            .FirstAsync(e => e.Id == excursionId);
        excursion.AcknowledgedBy.Should().NotBe("user:bob");
        AnnouncedAcknowledgements.Should().BeEmpty();

        _broadcast.Verify(
            x => x.BroadcastAlertEventAsync(It.IsAny<HubEvent>(), It.IsAny<object>()),
            Times.Never);
    }

    [Fact]
    public async Task AcknowledgeExcursion_ClosedExcursion_NoOp()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync(endedAt: DateTime.UtcNow.AddMinutes(-1));

        await _service.AcknowledgeExcursionAsync(_tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        await using var db = NewUnfilteredContext();
        var excursion = await db.AlertExcursions.IgnoreQueryFilters()
            .FirstAsync(e => e.Id == excursionId);
        excursion.AcknowledgedAt.Should().BeNull();
        AnnouncedAcknowledgements.Should().BeEmpty();

        _broadcast.Verify(
            x => x.BroadcastAlertEventAsync(It.IsAny<HubEvent>(), It.IsAny<object>()),
            Times.Never);
    }

    [Fact]
    public async Task AcknowledgeExcursion_FutureEndedTestFire_StampsAck()
    {
        // A device_action test fire carries a short future EndedAt so it surfaces in the
        // active-intents snapshot (AlertDeliveryService.TestFireAsync). While that window is
        // open the tray is flashing — acknowledging it must work, not silently no-op.
        var (excursionId, instanceId) = await SeedActiveExcursionAsync(
            endedAt: DateTime.UtcNow.AddSeconds(90), isTest: true);

        await _service.AcknowledgeExcursionAsync(_tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        await using var db = NewUnfilteredContext();
        var excursion = await db.AlertExcursions.IgnoreQueryFilters()
            .FirstAsync(e => e.Id == excursionId);
        excursion.AcknowledgedAt.Should().NotBeNull();
        excursion.AcknowledgedBy.Should().Be("user:bob");

        var instance = await db.AlertInstances.IgnoreQueryFilters()
            .FirstAsync(i => i.Id == instanceId);
        instance.Status.Should().Be("acknowledged");

        _broadcast.Verify(
            x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()),
            Times.Once);
    }

    /// <summary>A device test fire is resolved as it is made.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Acknowledging_LeavesTheStatusOfAResolvedInstance(bool all)
    {
        var (excursionId, instanceId) = await SeedActiveExcursionAsync(
            endedAt: DateTime.UtcNow.Add(AlertDeliveryService.DeviceActionTestFireWindow), isTest: true);
        await using (var seed = NewUnfilteredContext())
        {
            var instance = await seed.AlertInstances.IgnoreQueryFilters().SingleAsync(i => i.Id == instanceId);
            (instance.Status, instance.ResolvedAt) = ("test", DateTime.UtcNow);
            await seed.SaveChangesAsync();
        }

        if (all)
            await _service.AcknowledgeAllAsync(_tenantId, "user:alice", CancellationToken.None);
        else
            await _service.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user:alice", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.IgnoreQueryFilters().SingleAsync()).AcknowledgedAt.Should().NotBeNull();
        (await db.AlertInstances.IgnoreQueryFilters().SingleAsync()).Status.Should().Be("test");
    }

    [Fact]
    public async Task AcknowledgeExcursion_NotFound_NoOp()
    {
        await _service.AcknowledgeExcursionAsync(_tenantId, Guid.NewGuid(), "user:bob", AlertAcknowledgementAuthority.System, broadcast: true, CancellationToken.None);

        _broadcast.Verify(
            x => x.BroadcastAlertEventAsync(It.IsAny<HubEvent>(), It.IsAny<object>()),
            Times.Never);
    }

    // ---- AcknowledgeExcursionAsync: acknowledge for everyone or mute for the caller ----

    private static readonly string[] ViewerPermissions =
        [Scope.GlucoseRead, Scope.ReportsRead, Scope.DeviceNotify, Scope.DeviceActuate];

    private AlertAcknowledgementAuthority Member(
        Guid subjectId, IEnumerable<string> membership, params string[] credentialScopes)
    {
        _members
            .Setup(m => m.GetMemberAccessAsync(subjectId, _tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantMemberAccess(membership.ToHashSet(), LimitTo24Hours: false, null));
        return new AlertAcknowledgementAuthority(subjectId, credentialScopes.ToHashSet());
    }

    private async Task<List<AlertExcursionMuteEntity>> MutesAsync()
    {
        await using var db = NewUnfilteredContext();
        return await db.AlertExcursionMutes.IgnoreQueryFilters().ToListAsync();
    }

    [Fact]
    public async Task AcknowledgeExcursion_ViewerWithDeviceNotifyOnly_MutesForThemselvesAndLeavesEscalationRunning()
    {
        var (excursionId, instanceId) = await SeedActiveExcursionAsync();
        var viewer = Guid.NewGuid();

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", Member(viewer, ViewerPermissions, Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Muted);
        await using var db = NewUnfilteredContext();
        var excursion = await db.AlertExcursions.IgnoreQueryFilters().FirstAsync(e => e.Id == excursionId);
        excursion.AcknowledgedAt.Should().BeNull("a mute must not acknowledge the excursion for everyone");
        var instance = await db.AlertInstances.IgnoreQueryFilters().FirstAsync(i => i.Id == instanceId);
        instance.Status.Should().Be("triggered");

        var mute = (await MutesAsync()).Should().ContainSingle().Subject;
        mute.SubjectId.Should().Be(viewer);
        mute.AlertExcursionId.Should().Be(excursionId);
        mute.TenantId.Should().Be(_tenantId);
        AnnouncedAcknowledgements.Should().BeEmpty("a mute moves no alert's state");

        _broadcast.Verify(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()), Times.Never);
        _broadcast.Verify(
            x => x.BroadcastDeviceActionToSubjectAsync(
                viewer,
                It.Is<DeviceActionIntent>(i =>
                    i.ExcursionId == excursionId && i.Acknowledged && i.Intent == "acknowledged")),
            Times.Once);
        _alarmRelay.Verify(
            r => r.ClearIfQuietAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()),
            Times.Never, "a member's mute never clears the tenant's alarm");
    }

    [Fact]
    public async Task AcknowledgesForEveryone_ACallerWithNoSubjectAndNoAlertsWrite_IsFalse()
    {
        var share = new AlertAcknowledgementAuthority(null, new HashSet<string> { Scope.AlertsRead });

        (await _service.AcknowledgesForEveryoneAsync(_tenantId, share, CancellationToken.None)).Should().BeFalse();
        _members.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, Scope.AlertsRead, true)]
    [InlineData(DeviceKinds.Tv, Scope.AlertsReadWrite, false)]
    [InlineData(DeviceKinds.Companion, Scope.DeviceNotify, false)]
    public async Task An_owners_TV_answers_an_alert_only_when_it_was_connected_to(string kind, string scope, bool onlyShows)
    {
        var grant = Guid.NewGuid();
        await using (var db = NewUnfilteredContext())
        {
            db.TenantId = _tenantId;
            db.ClientDevices.Add(new ClientDeviceEntity
            {
                Id = Guid.NewGuid(), TenantId = _tenantId, SubjectId = Guid.NewGuid(), InstallId = "tv-1", Kind = kind, GrantId = grant,
            });
            await db.SaveChangesAsync();
        }
        var caller = Member(Guid.NewGuid(), [Scope.FullAccess], scope) with { GrantId = grant };

        (await _service.IsScreenThatOnlyShowsAsync(_tenantId, caller, CancellationToken.None)).Should().Be(onlyShows);
        (await _service.AcknowledgesForEveryoneAsync(_tenantId, caller, CancellationToken.None)).Should().Be(!onlyShows);
    }

    [Fact]
    public async Task AcknowledgeExcursion_ATVThatOnlyShows_IsRefusedAndMutesNoOne()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var caller = await OwnersTvAsync(Scope.AlertsRead, Scope.DeviceNotify);

        var act = () => _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "Owner", caller, broadcast: true, CancellationToken.None);

        await act.Should().ThrowAsync<AlertScreenOnlyShowsException>();
        (await MutesAsync()).Should().BeEmpty();
        (await AcknowledgedCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AcknowledgeExcursion_OnATVThatMay_IsRecordedAsTheTVsAndNotAsItsOwnerHavingSeenIt()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var caller = await OwnersTvAsync(Scope.AlertsReadWrite);

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "Owner", caller, broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.IgnoreQueryFilters().SingleAsync(e => e.Id == excursionId))
            .AcknowledgedBy.Should().Be("Living room");
        (await db.AlertExcursionEvents.IgnoreQueryFilters().SingleAsync())
            .Should().Match<AlertExcursionEventEntity>(e => e.ActorKind == AlertActorKind.App && e.ActorId == caller.GrantId);
        (await ReceiptsAsync()).Should().BeEmpty();
    }

    private async Task<AlertAcknowledgementAuthority> OwnersTvAsync(params string[] scopes)
    {
        var (owner, grant) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = NewUnfilteredContext();
        db.ClientDevices.Add(new ClientDeviceEntity
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, SubjectId = owner, InstallId = "tv-1", Kind = DeviceKinds.Tv, GrantId = grant,
            Label = "Living room",
        });
        await db.SaveChangesAsync();
        return Member(owner, [Scope.FullAccess], scopes) with { GrantId = grant };
    }

    [Fact]
    public async Task AcknowledgeAll_OnATV_IsRecordedAsTheTVsAndNotAsItsOwnerHavingSeenThem()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var tv = await OwnersTvAsync(Scope.AlertsReadWrite);

        await ServiceActingAs(new TestAuditActor { SubjectId = tv.SubjectId, AuthType = "OAuthAccessToken", TokenId = tv.GrantId })
            .AcknowledgeAllAsync(_tenantId, "Owner", CancellationToken.None);

        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.IgnoreQueryFilters().SingleAsync(e => e.Id == excursionId))
            .AcknowledgedBy.Should().Be("Living room");
        (await db.AlertExcursionEvents.IgnoreQueryFilters().SingleAsync())
            .Should().Match<AlertExcursionEventEntity>(e => e.ActorKind == AlertActorKind.App && e.ActorId == tv.GrantId);
        (await ReceiptsAsync()).Should().BeEmpty();
        _broadcast.Verify(b => b.BroadcastAlertAcknowledgedAsync(
            It.Is<AlertAcknowledgedEvent>(e => e.AcknowledgedBy == "Living room")), Times.Once);
    }

    [Fact]
    public async Task AcknowledgeExcursion_ACallerWithNoSubjectAndNoAlertsWrite_IsRefusedBeforeItMutesOrAcknowledges()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var share = new AlertAcknowledgementAuthority(null, new HashSet<string> { Scope.AlertsRead });

        var act = () => _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "share", share, broadcast: true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await MutesAsync()).Should().BeEmpty();
        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.IgnoreQueryFilters().FirstAsync(e => e.Id == excursionId))
            .AcknowledgedAt.Should().BeNull();
    }

    [Fact]
    public async Task AcknowledgeExcursion_RepeatMute_KeepsOneRow()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var authority = Member(Guid.NewGuid(), ViewerPermissions, Scope.DeviceNotify);

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", authority, broadcast: true, CancellationToken.None);
        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", authority, broadcast: true, CancellationToken.None);

        (await MutesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task AcknowledgeExcursion_AMuteIsOneMembersAndOneAlerts()
    {
        var (low, _) = await SeedActiveExcursionAsync();
        var (urgentLow, _) = await SeedActiveExcursionAsync();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());

        foreach (var (member, excursionId) in new[] { (first, low), (first, urgentLow), (second, low) })
            await _service.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user:viewer", Member(member, ViewerPermissions, Scope.DeviceNotify),
                broadcast: true, CancellationToken.None);

        (await MutesAsync()).Select(m => (m.SubjectId, m.AlertExcursionId))
            .Should().BeEquivalentTo([(first, low), (first, urgentLow), (second, low)]);
    }

    [Fact]
    public async Task AcknowledgeExcursion_MuteThatLosesTheInsertRace_StillReportsMutedAndNudgesTheDevices()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var viewer = Guid.NewGuid();
        var racingOptions = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(_databaseName, _databaseRoot)
            .AddInterceptors(new ConcurrentMuteWinsInterceptor(_options))
            .Options;
        var service = new AlertAcknowledgementService(
            TestDbContextFactory.ForOptions(racingOptions, _tenantId),
            _broadcast.Object,
            _members.Object,
            _alarmRelay.Object,
            AlertReceipts.Over(_factory),
            Lifecycles.Engine(),
            NullLogger<AlertAcknowledgementService>.Instance,
            TimeProvider.System);

        var outcome = await service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", Member(viewer, ViewerPermissions, Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Muted);
        (await MutesAsync()).Should().ContainSingle().Which.SubjectId.Should().Be(viewer);
        (await EventsAsync()).Should().BeEmpty("the mute that won the race records its own event");
        _broadcast.Verify(
            x => x.BroadcastDeviceActionToSubjectAsync(viewer, It.IsAny<DeviceActionIntent>()), Times.Once);
    }

    [Fact]
    public async Task AcknowledgeAll_InsertRefusedOnEveryTry_TriesAgainAndThenFails()
    {
        await SeedActiveExcursionAsync();
        var refusal = new RefusedInsertInterceptor();
        var refusing = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(_databaseName, _databaseRoot).AddInterceptors(refusal).Options;
        var service = new AlertAcknowledgementService(
            TestDbContextFactory.ForOptions(refusing, _tenantId), _broadcast.Object, _members.Object, _alarmRelay.Object,
            AlertReceipts.Over(_factory), Lifecycles.Engine(), NullLogger<AlertAcknowledgementService>.Instance, TimeProvider.System);

        await service.Awaiting(s => s.AcknowledgeAllAsync(_tenantId, "user:sam", CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>();

        refusal.Tries.Should().BeInRange(2, 9);
    }

    [Fact]
    public async Task AcknowledgeExcursion_CredentialWithAlertsReadWrite_AcknowledgesForEveryone()
    {
        var (excursionId, instanceId) = await SeedActiveExcursionAsync();
        var authority = new AlertAcknowledgementAuthority(
            Guid.NewGuid(), new HashSet<string> { Scope.AlertsReadWrite, Scope.DeviceNotify });

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:caretaker", authority, broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.IgnoreQueryFilters().FirstAsync(e => e.Id == excursionId))
            .AcknowledgedBy.Should().Be("user:caretaker");
        (await db.AlertInstances.IgnoreQueryFilters().FirstAsync(i => i.Id == instanceId))
            .Status.Should().Be("acknowledged");
        (await MutesAsync()).Should().BeEmpty();
        _broadcast.Verify(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()), Times.Once);
        _alarmRelay.Verify(
            r => r.ClearIfQuietAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { excursionId })),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeExcursion_OwnersDeviceScopedCredential_AcknowledgesForEveryone()
    {
        // The Companion's grant resolves to device.notify alone even for an owner, so the decision
        // has to look past the token to the membership.
        var (excursionId, _) = await SeedActiveExcursionAsync();

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:owner", Member(Guid.NewGuid(), [Scope.FullAccess], Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        await using var db = NewUnfilteredContext();
        (await db.AlertExcursions.IgnoreQueryFilters().FirstAsync(e => e.Id == excursionId))
            .AcknowledgedAt.Should().NotBeNull();
        (await MutesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AcknowledgeExcursion_DeviceCredentialOfMemberHoldingAlertsReadWrite_AcknowledgesForEveryone()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:caretaker",
            Member(Guid.NewGuid(), [Scope.GlucoseRead, Scope.AlertsReadWrite], Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
    }

    [Fact]
    public async Task AcknowledgeExcursion_ClinicianWithAlertsRead_Mutes()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:clinician",
            Member(Guid.NewGuid(), [Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify], Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Muted);
    }

    [Fact]
    public async Task AcknowledgeExcursion_SubjectWithNoMembership_Mutes()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var subject = Guid.NewGuid();
        _members
            .Setup(m => m.GetMemberAccessAsync(subject, _tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantMemberAccess?)null);

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:someone",
            new AlertAcknowledgementAuthority(subject, new HashSet<string> { Scope.DeviceNotify }),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Muted);
    }

    [Fact]
    public async Task AcknowledgeExcursion_ViewerOnAlreadyAcknowledgedExcursion_ReportsAcknowledgedWithoutMuting()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync(acknowledgedAt: DateTime.UtcNow.AddMinutes(-1));

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", Member(Guid.NewGuid(), ViewerPermissions, Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        (await MutesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AcknowledgeExcursion_ViewerOnClosedExcursion_ReportsClosedWithoutMuting()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync(endedAt: DateTime.UtcNow.AddMinutes(-1));

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:viewer", Member(Guid.NewGuid(), ViewerPermissions, Scope.DeviceNotify),
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Closed);
        (await MutesAsync()).Should().BeEmpty();
    }

    // ---- The alarm's timeline ----

    private AlertAcknowledgementService ServiceActingAs(
        TestAuditActor actor, INocturneDbContextFactory? receiptContexts = null) => new(
        new TestNocturneDbContextFactory(new NocturneDbContext(_options) { TenantId = _tenantId }.ActingAs(actor)),
        _broadcast.Object,
        _members.Object,
        _alarmRelay.Object,
        AlertReceipts.Over(receiptContexts ?? _factory),
        Lifecycles.Engine(),
        NullLogger<AlertAcknowledgementService>.Instance,
        TimeProvider.System);

    private async Task<List<AlertExcursionEventEntity>> EventsAsync()
    {
        await using var db = NewUnfilteredContext();
        return await db.AlertExcursionEvents.IgnoreQueryFilters().OrderBy(e => e.OccurredAt).ToListAsync();
    }

    [Fact]
    public async Task AcknowledgeExcursion_PutsTheMemberWhoAcknowledgedOnTheTimeline()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var caretaker = Guid.NewGuid();
        var authority = new AlertAcknowledgementAuthority(caretaker, new HashSet<string> { Scope.AlertsReadWrite });

        await ServiceActingAs(new TestAuditActor { SubjectId = caretaker, SubjectName = "Sam", AuthType = "SessionCookie" })
            .AcknowledgeExcursionAsync(_tenantId, excursionId, "user:caretaker", authority, broadcast: false, CancellationToken.None);

        var recorded = (await EventsAsync()).Should().ContainSingle().Subject;
        (recorded.TenantId, recorded.AlertExcursionId, recorded.AlertInstanceId, recorded.Kind)
            .Should().Be((_tenantId, excursionId, (Guid?)null, AlertExcursionEventKind.Acknowledged));
        (recorded.ActorKind, recorded.ActorId, recorded.ActorLabel)
            .Should().Be((AlertActorKind.Member, (Guid?)caretaker, "Sam"));
    }

    [Fact]
    public async Task AcknowledgeExcursion_ForTheMemberAChatBotActsFor_NamesTheMemberNotTheInstanceKey()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var linked = Guid.NewGuid();
        var authority = Member(linked, [Scope.AlertsReadWrite]);

        await ServiceActingAs(new TestAuditActor { AuthType = "InstanceKey", CredentialFingerprint = "instance-key:ab12" })
            .AcknowledgeExcursionAsync(_tenantId, excursionId, linked.ToString(), authority, broadcast: false, CancellationToken.None);

        var recorded = (await EventsAsync()).Should().ContainSingle().Subject;
        (recorded.Kind, recorded.ActorKind, recorded.ActorId)
            .Should().Be((AlertExcursionEventKind.Acknowledged, AlertActorKind.Member, (Guid?)linked));
    }

    [Fact]
    public async Task AcknowledgeExcursion_BySystem_NamesTheSystemWhateverCredentialTheScopeHolds()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();

        await ServiceActingAs(new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "OAuthAccessToken", TokenId = Guid.NewGuid() })
            .AcknowledgeExcursionAsync(
                _tenantId, excursionId, "system:auto-ack-on-trigger", AlertAcknowledgementAuthority.System,
                broadcast: false, CancellationToken.None);

        var recorded = (await EventsAsync()).Should().ContainSingle().Subject;
        (recorded.ActorKind, recorded.ActorId, recorded.ActorLabel, recorded.GrantId)
            .Should().Be((AlertActorKind.System, (Guid?)null, "system:auto-ack-on-trigger", (Guid?)null));
    }

    [Fact]
    public async Task AcknowledgeExcursion_AlreadyAcknowledged_AddsNothingToTheTimeline()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync(acknowledgedAt: DateTime.UtcNow.AddMinutes(-1));

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System, broadcast: false, CancellationToken.None);

        (await EventsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Mute_PutsTheMemberWhoMutedOnTheTimelineOnce()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var viewer = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var authority = Member(viewer, ViewerPermissions, Scope.DeviceNotify);
        var service = ServiceActingAs(new TestAuditActor { SubjectId = viewer, AuthType = "OAuthAccessToken", TokenId = grant });

        await service.AcknowledgeExcursionAsync(_tenantId, excursionId, "user:viewer", authority, broadcast: true, CancellationToken.None);
        await service.AcknowledgeExcursionAsync(_tenantId, excursionId, "user:viewer", authority, broadcast: true, CancellationToken.None);

        var recorded = (await EventsAsync()).Should().ContainSingle().Subject;
        (recorded.AlertExcursionId, recorded.Kind, recorded.ActorKind, recorded.ActorId, recorded.GrantId)
            .Should().Be((excursionId, AlertExcursionEventKind.Muted, AlertActorKind.Member, (Guid?)viewer, (Guid?)grant));
    }

    [Fact]
    public async Task AcknowledgeAll_PutsOneAcknowledgementPerExcursionOnTheTimeline()
    {
        var (e1, _) = await SeedActiveExcursionAsync();
        var (e2, _) = await SeedActiveExcursionAsync();
        var member = Guid.NewGuid();

        await ServiceActingAs(new TestAuditActor { SubjectId = member, AuthType = "SessionCookie" })
            .AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        (await EventsAsync()).Select(e => (e.AlertExcursionId, e.Kind, e.ActorKind, e.ActorId))
            .Should().BeEquivalentTo([
                (e1, AlertExcursionEventKind.Acknowledged, AlertActorKind.Member, (Guid?)member),
                (e2, AlertExcursionEventKind.Acknowledged, AlertActorKind.Member, (Guid?)member),
            ]);
    }

    // ---- Who has seen the alert ----

    private static readonly TestAuditActor InstanceKey =
        new() { AuthType = "InstanceKey", CredentialFingerprint = "instance-key:ab12" };

    private async Task<List<(Guid Excursion, AlertActorKind Kind, Guid Actor, string? Label)>> ReceiptsAsync()
    {
        await using var db = NewUnfilteredContext();
        return (await db.AlertExcursionReceipts.IgnoreQueryFilters().ToListAsync())
            .Select(r => (r.AlertExcursionId, r.ActorKind, r.ActorId, r.ActorLabel)).ToList();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_for_a_linked_member_records_that_the_member_saw_that_alert(bool forEveryone)
    {
        var (answered, _) = await SeedActiveExcursionAsync();
        await SeedActiveExcursionAsync();
        var linked = Guid.NewGuid();

        await ServiceActingAs(InstanceKey).AcknowledgeExcursionAsync(
            _tenantId, answered, "chat user", Member(linked, forEveryone ? [Scope.AlertsReadWrite] : ViewerPermissions),
            broadcast: true, CancellationToken.None);

        (await ReceiptsAsync()).Should().Equal((answered, AlertActorKind.Member, linked, (string?)null));
    }

    [Fact]
    public async Task An_answer_to_an_alert_already_answered_records_each_member_once()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var (viewer, owner, late) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var viewers = Member(viewer, ViewerPermissions);
        var owners = Member(owner, [Scope.AlertsReadWrite]);
        var lates = Member(late, ViewerPermissions);

        foreach (var caller in new[] { viewers, viewers, owners, owners, lates })
            await _service.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user", caller, broadcast: true, CancellationToken.None);

        (await ReceiptsAsync()).Select(r => r.Actor).Should().BeEquivalentTo([viewer, owner, late]);
    }

    [Fact]
    public async Task Acknowledging_all_records_that_the_member_saw_each_alert_it_answered_and_no_other()
    {
        var givenAt = DateTime.UtcNow.AddMinutes(-2);
        var (open, _) = await SeedActiveExcursionAsync();
        var (acknowledged, _) = await SeedActiveExcursionAsync(acknowledgedAt: DateTime.UtcNow.AddMinutes(-3));
        var (later, _) = await SeedActiveExcursionAsync();
        await StartedAtAsync(later, givenAt.AddSeconds(1));
        var member = Guid.NewGuid();

        await ServiceActingAs(new TestAuditActor { SubjectId = member, SubjectName = "Sam", AuthType = "SessionCookie" })
            .AcknowledgeAllAsync(
                _tenantId, "user:sam", CancellationToken.None, new AcknowledgementOrigin("Phone app", givenAt));

        (await ReceiptsAsync()).Should().BeEquivalentTo(
        [
            (open, AlertActorKind.Member, member, (string?)null),
            (acknowledged, AlertActorKind.Member, member, (string?)null),
        ]);
    }

    [Fact]
    public async Task An_answer_by_the_system_a_clock_or_a_credential_with_no_member_records_no_receipt()
    {
        var member = new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "SessionCookie" };
        var scopes = new HashSet<string> { Scope.AlertsReadWrite };
        foreach (var (scope, caller) in new[]
                 {
                     (member, AlertAcknowledgementAuthority.System),
                     (member, AlertAcknowledgementAuthority.ForClock(Guid.NewGuid(), "Kitchen")),
                     (InstanceKey, new AlertAcknowledgementAuthority(null, scopes)),
                     (new TestAuditActor { AuthType = "OAuthAccessToken", TokenId = Guid.NewGuid() },
                         new AlertAcknowledgementAuthority(null, scopes)),
                 })
        {
            var (excursionId, _) = await SeedActiveExcursionAsync();
            (await ServiceActingAs(scope).AcknowledgeExcursionAsync(
                    _tenantId, excursionId, "someone", caller, broadcast: true, CancellationToken.None))
                .Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        }

        foreach (var scope in new[] { InstanceKey, new TestAuditActor { IsSystem = true, Endpoint = "AlertSweepJob" } })
        {
            await SeedActiveExcursionAsync();
            (await ServiceActingAs(scope).AcknowledgeAllAsync(_tenantId, "someone", CancellationToken.None))
                .Should().NotBeEmpty();
        }

        (await ReceiptsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_answer_from_before_the_alert_was_sent_again_records_no_receipt()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var member = Member(Guid.NewGuid(), [Scope.AlertsReadWrite]);
        await using (var db = NewUnfilteredContext())
        {
            AlertExcursionEventLog.Add(
                    db, _tenantId, excursionId, AlertExcursionEventKind.Acknowledged, AlertActor.System(),
                    DateTime.UtcNow.AddMinutes(-4))
                .EndedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var outcome = await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:sam", member, broadcast: true, CancellationToken.None,
            new AcknowledgementOrigin("Phone app", DateTime.UtcNow.AddMinutes(-2)));

        outcome.Should().Be(AlertAcknowledgementOutcome.SentAgain);
        (await ReceiptsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_receipt_is_stored_when_the_answer_is_broadcast(bool all)
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var member = Guid.NewGuid();
        var storedAtBroadcast = -1;
        _broadcast.Setup(b => b.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()))
            .Returns(async () => storedAtBroadcast = (await ReceiptsAsync()).Count);
        var service = ServiceActingAs(new TestAuditActor { SubjectId = member, AuthType = "SessionCookie" });

        if (all)
            await service.AcknowledgeAllAsync(_tenantId, "user:sam", CancellationToken.None);
        else
            await service.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user:sam", Member(member, [Scope.AlertsReadWrite]), broadcast: true,
                CancellationToken.None);

        storedAtBroadcast.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_stands_and_is_broadcast_although_its_receipt_fails(bool all)
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var member = Guid.NewGuid();
        var failing = new Mock<INocturneDbContextFactory>();
        failing.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        var service = ServiceActingAs(
            new TestAuditActor { SubjectId = member, AuthType = "SessionCookie" }, failing.Object);

        if (all)
            (await service.AcknowledgeAllAsync(_tenantId, "user:sam", CancellationToken.None)).Should().Equal(excursionId);
        else
            (await service.AcknowledgeExcursionAsync(
                    _tenantId, excursionId, "user:sam", Member(member, [Scope.AlertsReadWrite]), broadcast: true,
                    CancellationToken.None))
                .Should().Be(AlertAcknowledgementOutcome.Acknowledged);

        failing.Verify(f => f.CreateAsync(It.IsAny<CancellationToken>()), Times.Once);
        (await AcknowledgedCountAsync()).Should().Be(1);
        Broadcasts().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_whose_caller_leaves_after_it_is_stored_is_recorded_broadcast_and_quiets_the_alarm(bool all)
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        var member = Guid.NewGuid();
        using var caller = new CancellationTokenSource();
        var receiptContexts = new Mock<INocturneDbContextFactory>();
        receiptContexts.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>())).Returns((CancellationToken ct) =>
        {
            caller.Cancel();
            ct.ThrowIfCancellationRequested();
            return _factory.CreateAsync(ct);
        });
        var quieted = false;
        _alarmRelay
            .Setup(r => r.ClearIfQuietAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<Guid> _, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                quieted = true;
                return Task.CompletedTask;
            });
        var service = ServiceActingAs(
            new TestAuditActor { SubjectId = member, AuthType = "SessionCookie" }, receiptContexts.Object);

        if (all)
            await service.AcknowledgeAllAsync(_tenantId, "user:sam", caller.Token);
        else
            await service.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user:sam", Member(member, [Scope.AlertsReadWrite]), broadcast: true, caller.Token);

        caller.IsCancellationRequested.Should().BeTrue();
        (await ReceiptsAsync()).Should().ContainSingle();
        Broadcasts().Should().ContainSingle();
        quieted.Should().BeTrue();
    }

    // ---- AcknowledgeAllAsync ----

    [Fact]
    public async Task AcknowledgeAll_MultipleOpenExcursions_AcksAllAndBroadcastsOnce()
    {
        var (e1, i1) = await SeedActiveExcursionAsync();
        var (e2, i2) = await SeedActiveExcursionAsync();
        // Different tenant should be untouched
        var (eOther, iOther) = await SeedActiveExcursionAsync(tenantId: Guid.NewGuid());

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        await using var db = NewUnfilteredContext();
        var allExc = await db.AlertExcursions.IgnoreQueryFilters().ToListAsync();
        allExc.First(e => e.Id == e1).AcknowledgedBy.Should().Be("user:bob");
        allExc.First(e => e.Id == e2).AcknowledgedBy.Should().Be("user:bob");
        allExc.First(e => e.Id == eOther).AcknowledgedBy.Should().BeNull();

        var allInst = await db.AlertInstances.IgnoreQueryFilters().ToListAsync();
        allInst.First(i => i.Id == i1).Status.Should().Be("acknowledged");
        allInst.First(i => i.Id == i2).Status.Should().Be("acknowledged");
        allInst.First(i => i.Id == iOther).Status.Should().Be("triggered");

        _broadcast.Verify(
            x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeAll_ClearsTheAlarmOfEveryAlertItCovers()
    {
        var (first, _) = await SeedActiveExcursionAsync();
        var (second, _) = await SeedActiveExcursionAsync();

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        _alarmRelay.Verify(
            r => r.ClearIfQuietAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.ToHashSet().SetEquals(new[] { first, second })),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeAll_KeepsTheFirstAcknowledgementOfAnExcursionAlreadyAcknowledged()
    {
        var first = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        var (acked, _) = await SeedActiveExcursionAsync(acknowledgedAt: first);
        var (open, _) = await SeedActiveExcursionAsync();
        await using (var seed = NewUnfilteredContext())
        {
            var row = await seed.AlertExcursions.IgnoreQueryFilters().FirstAsync(e => e.Id == acked);
            row.AcknowledgedBy = "user:alice";
            await seed.SaveChangesAsync();
        }

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        await using var db = NewUnfilteredContext();
        var rows = await db.AlertExcursions.IgnoreQueryFilters().ToListAsync();
        rows.First(e => e.Id == acked).AcknowledgedAt.Should().Be(first);
        rows.First(e => e.Id == acked).AcknowledgedBy.Should().Be("user:alice");
        rows.First(e => e.Id == open).AcknowledgedBy.Should().Be("user:bob");
        rows.First(e => e.Id == open).AcknowledgedAt.Should().BeAfter(first);
    }

    [Fact]
    public async Task AcknowledgeAll_BroadcastNamesOnlyTheExcursionsItNewlyAcknowledged()
    {
        var (acked, _) = await SeedActiveExcursionAsync(acknowledgedAt: DateTime.UtcNow.AddMinutes(-5));
        var (open, _) = await SeedActiveExcursionAsync();
        AlertAcknowledgedEvent? sent = null;
        _broadcast.Setup(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()))
            .Callback<AlertAcknowledgedEvent>(e => sent = e)
            .Returns(Task.CompletedTask);

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        sent!.ExcursionIds.Should().Equal(open);
        sent.ExcursionIds.Should().NotContain(acked, "its stored acknowledgement is the first one, not this caller's");
    }

    [Fact]
    public async Task AcknowledgeAll_BroadcastsNothingWhenEveryExcursionWasAlreadyAcknowledged()
    {
        await SeedActiveExcursionAsync(acknowledgedAt: DateTime.UtcNow.AddMinutes(-5));

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        _broadcast.Verify(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()), Times.Never);
        AnnouncedAcknowledgements.Should().BeEmpty();
    }

    [Fact]
    public async Task AcknowledgeAll_BroadcastNamesEveryExcursionItAcknowledged()
    {
        var (e1, _) = await SeedActiveExcursionAsync();
        var (e2, _) = await SeedActiveExcursionAsync();
        await SeedActiveExcursionAsync(endedAt: DateTime.UtcNow.AddMinutes(-1));
        AlertAcknowledgedEvent? sent = null;
        _broadcast.Setup(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()))
            .Callback<AlertAcknowledgedEvent>(e => sent = e)
            .Returns(Task.CompletedTask);

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        sent.Should().NotBeNull();
        sent!.TenantId.Should().Be(_tenantId);
        sent.ExcursionIds.Should().BeEquivalentTo([e1, e2]);
        sent.AcknowledgedBy.Should().Be("user:bob");
        sent.AcknowledgedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        AnnouncedAcknowledgements.Should().Equal([2], "both acknowledgements are saved before one announcement");
    }

    [Fact]
    public async Task AcknowledgeExcursion_BroadcastNamesTheExcursion()
    {
        var (excursionId, _) = await SeedActiveExcursionAsync();
        AlertAcknowledgedEvent? sent = null;
        _broadcast.Setup(x => x.BroadcastAlertAcknowledgedAsync(It.IsAny<AlertAcknowledgedEvent>()))
            .Callback<AlertAcknowledgedEvent>(e => sent = e)
            .Returns(Task.CompletedTask);

        await _service.AcknowledgeExcursionAsync(
            _tenantId, excursionId, "user:bob", AlertAcknowledgementAuthority.System,
            broadcast: true, CancellationToken.None);

        sent.Should().NotBeNull();
        sent!.TenantId.Should().Be(_tenantId);
        sent.ExcursionIds.Should().Equal(excursionId);
        sent.AcknowledgedBy.Should().Be("user:bob");
    }

    [Fact]
    public async Task AcknowledgeAll_IncludesFutureEndedTestFire_ExcludesPastEnded()
    {
        var (openId, _) = await SeedActiveExcursionAsync();
        var (testFireId, _) = await SeedActiveExcursionAsync(endedAt: DateTime.UtcNow.AddSeconds(90), isTest: true);
        var (closedId, _) = await SeedActiveExcursionAsync(endedAt: DateTime.UtcNow.AddMinutes(-1));

        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        await using var db = NewUnfilteredContext();
        var allExc = await db.AlertExcursions.IgnoreQueryFilters().ToListAsync();
        allExc.First(e => e.Id == openId).AcknowledgedBy.Should().Be("user:bob");
        allExc.First(e => e.Id == testFireId).AcknowledgedBy.Should().Be("user:bob");
        allExc.First(e => e.Id == closedId).AcknowledgedBy.Should().BeNull();
    }

    [Fact]
    public async Task AcknowledgeAll_NoActiveExcursions_NoOp()
    {
        await _service.AcknowledgeAllAsync(_tenantId, "user:bob", CancellationToken.None);

        _broadcast.Verify(
            x => x.BroadcastAlertEventAsync(It.IsAny<HubEvent>(), It.IsAny<object>()),
            Times.Never);
    }

    /// <summary>
    /// Commits the same mute from another context just before the service's own insert, then
    /// rejects that insert the way PostgreSQL's unique index would. The in-memory provider does
    /// not enforce unique indexes, so the rejection is raised here.
    /// </summary>
    private sealed class ConcurrentMuteWinsInterceptor(DbContextOptions<NocturneDbContext> winnerOptions)
        : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var losing = eventData.Context!.ChangeTracker.Entries<AlertExcursionMuteEntity>()
                .SingleOrDefault(e => e.State == EntityState.Added)?.Entity;
            if (losing is null)
                return result;

            await using var winner = new NocturneDbContext(winnerOptions) { TenantId = losing.TenantId };
            winner.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = losing.TenantId,
                SubjectId = losing.SubjectId,
                AlertExcursionId = losing.AlertExcursionId,
                CreatedAt = losing.CreatedAt,
            });
            await winner.SaveChangesAsync(ct);

            throw UniqueViolation();
        }
    }

    /// <summary>Refuses every save as a unique index would, up to a tenth, so retries without a limit still end.</summary>
    private sealed class RefusedInsertInterceptor : SaveChangesInterceptor
    {
        public int Tries { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            ++Tries < 10 ? throw UniqueViolation() : ValueTask.FromResult(result);
    }

    private static DbUpdateException UniqueViolation() => new(
        "duplicate key value violates unique constraint",
        new PostgresException(
            "duplicate key value violates unique constraint", "ERROR", "ERROR",
            PostgresErrorCodes.UniqueViolation));
}
