using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The message people get once when Nocturne Relay stops delivering, and once when it delivers again.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayOutageNoticeTests : IAsyncLifetime
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private readonly RelayRig _rig = new();
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "first");
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<IAlertRepository> _alerts = new();
    private readonly Mock<IRelayFallbackChannels> _fallback = new();
    private readonly Mock<IRelayNoticeOutbox> _outbox = new();
    private readonly List<InAppNotification> _active = [];
    private readonly List<(string UserId, string Title, NotificationUrgency? Urgency, Dictionary<string, object> Metadata)> _sent = [];
    private readonly List<Guid> _archived = [];
    private readonly string[] _owners = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
    private readonly ServiceProvider _provider;

    public RelayOutageNoticeTests()
    {

        _notifications
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Returns((string userId, InAppNotificationType type, string title, NotificationCategory? _, NotificationUrgency? urgency,
                string? _, string? _, string? _, string? sourceId, List<NotificationActionDto>? _,
                ResolutionConditions? _, Dictionary<string, object>? metadata, CancellationToken _) =>
            {
                type.Should().Be(InAppNotificationType.SystemRelayOutage);
                _sent.Add((userId, title, urgency, metadata!));
                _active.Add(new InAppNotification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Type = type.ToWireString(),
                    Source = RelayOutageNoticeJob.Source,
                    SourceId = sourceId,
                });
                return Task.FromResult(new InAppNotificationDto());
            });
        _notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, NotificationArchiveReason _, string _, CancellationToken _) =>
            {
                _archived.Add(id);
                _active.RemoveAll(n => n.Id == id);
                return Task.FromResult(true);
            });

        var repository = new Mock<IInAppNotificationRepository>();
        repository
            .Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), RelayOutageNoticeJob.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string userId, string _, CancellationToken _) => _active.Where(n => n.UserId == userId).ToList());
        repository
            .Setup(r => r.GetEveryonesActiveBySourceAsync(RelayOutageNoticeJob.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _active.ToList());

        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_owners);

        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [RuleOn(ChannelType.DiscordChannel)]);
        _fallback.Setup(f => f.ChannelsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [.. _owners.Select(o => new AlertRuleChannelSnapshot(Guid.Empty, Guid.Empty, ChannelType.InApp, o, null, 0))]);

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(_ => owners.Object);
        services.AddScoped(_ => _notifications.Object);
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => _alerts.Object);
        services.AddScoped(_ => _fallback.Object);
        services.AddScoped(_ => _outbox.Object);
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

    private static AlertRuleRecord RuleOn(ChannelType type, Guid? recipient = null)
    {
        var id = Guid.NewGuid();
        return new AlertRuleRecord(
            new AlertRuleSnapshot(id, Tenant, "Low", AlertConditionType.Threshold, "{}", AlertRuleSeverity.Critical, "{}", 0, false, null),
            null, true, null, null,
            [new AlertRuleChannelSnapshot(Guid.NewGuid(), id, type, "1234567890123456789", null, 0, RecipientSubjectId: recipient)]);
    }

    private Task OpenSocketAsync() =>
        _rig.Store.TryHoldSocketAsync(
            Guid.NewGuid(), Now, Now + RelayWorker.LeaseDuration, new RelaySocketReport(true, Now, Now, []), CancellationToken.None);

    private async Task ConnectAsync(params string[] relayPlatforms)
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Active, PaidThrough: Now.AddDays(30)));
        await _rig.Store.RecordRelayPlatformsAsync(relayPlatforms.Length == 0 ? ["discord"] : relayPlatforms, CancellationToken.None);
        await OpenSocketAsync();
    }

    private async Task ConnectAndLoseTheSocketAsync()
    {
        await ConnectAsync();
        _rig.Time.Advance(RelayHealth.StaleReport + RelayOutageNoticeJob.NoticeAfter + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AnOutageIsToldOnceToThePeopleWhoGetTheFallback()
    {
        await ConnectAndLoseTheSocketAsync();

        await Job().CheckAsync(CancellationToken.None);
        _rig.Time.Advance(RelayOutageNoticeJob.CheckInterval);
        await Job().CheckAsync(CancellationToken.None);

        _sent.Select(s => s.UserId).Should().BeEquivalentTo(_owners);
        _sent.Should().OnlyContain(s => s.Title == NotificationLabel.RelayDown.ToWireString());
        _sent.Should().OnlyContain(s => s.Urgency == NotificationUrgency.Urgent);
        _sent.Should().OnlyContain(s => (string)s.Metadata["Hold"] == "not_reachable");
        _sent.Should().OnlyContain(s => ((IEnumerable<string>)s.Metadata["Channels"]).SequenceEqual(new[] { "in_app" }));
    }

    [Fact]
    public async Task TheRelayDeliveringAgainArchivesTheOutageAndSaysSo()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);
        var down = _active.Select(n => n.Id).ToList();

        await OpenSocketAsync();
        await Job().CheckAsync(CancellationToken.None);

        _archived.Should().BeEquivalentTo(down);
        _sent.Where(s => s.Title == NotificationLabel.RelayRestored.ToWireString()).Select(s => s.UserId)
            .Should().BeEquivalentTo(_owners);
        _sent.Where(s => s.Title == NotificationLabel.RelayRestored.ToWireString())
            .Should().OnlyContain(s => s.Urgency == NotificationUrgency.Info);
    }

    [Fact]
    public async Task TheFallbackChannelsAreToldOnceThatItStoppedAndOnceThatItDeliversAgain()
    {
        await ConnectAndLoseTheSocketAsync();
        var job = Job();
        var lost = _rig.Time.GetUtcNow() - RelayOutageNoticeJob.NoticeAfter - TimeSpan.FromSeconds(1);

        await job.CheckAsync(CancellationToken.None);
        await job.CheckAsync(CancellationToken.None);
        _outbox.Verify(o => o.StoppedAsync(
            It.IsAny<DateTimeOffset>(), It.Is<DateTimeOffset>(since => since <= lost), It.Is<RelayHealth>(h => h.Hold == RelayHold.NotReachable),
            It.IsAny<CancellationToken>()), Times.Once);
        _outbox.VerifyNoOtherCalls();

        await OpenSocketAsync();
        job = Job();
        await job.CheckAsync(CancellationToken.None);
        await job.CheckAsync(CancellationToken.None);
        _outbox.Verify(o => o.EndedAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        _outbox.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnInAppMessageThatFailsDoesNotKeepTheOutageFromTheFallbackChannels()
    {
        _notifications.Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        await ConnectAndLoseTheSocketAsync();

        await Job().CheckAsync(CancellationToken.None);

        VerifyStopped(Times.Once());
    }

    [Fact]
    public async Task AnotherProcessQueuesTheMessagesOfAnOutageThatTheFirstDidNotReach()
    {
        _outbox.SetupSequence(o => o.StoppedAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<RelayHealth>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        await ConnectAndLoseTheSocketAsync();
        var recordedAt = _rig.Time.GetUtcNow();
        await Job().CheckAsync(CancellationToken.None);
        _rig.Time.Advance(RelayOutageNoticeJob.CheckInterval);

        var second = Job();
        await second.CheckAsync(CancellationToken.None);
        await second.CheckAsync(CancellationToken.None);

        VerifyStopped(Times.Exactly(2));
        _outbox.Verify(o => o.StoppedAsync(
            recordedAt, It.IsAny<DateTimeOffset>(), It.IsAny<RelayHealth>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ACheckAfterAnOutageOfAnEndedPlanSaysWhenItBeganNotWhenItIsChecked()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended, PaidThrough: Now.AddDays(-30)));
        await _rig.Store.RecordRelayPlatformsAsync(["discord"], CancellationToken.None);
        var began = Now;
        await Job().CheckAsync(CancellationToken.None);
        _rig.Time.Advance(TimeSpan.FromHours(8));

        await Job().CheckAsync(CancellationToken.None);

        _outbox.Verify(o => o.StoppedAsync(began, began, It.IsAny<RelayHealth>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task TheEndOfAnOutageIsHandledAgainUntilEveryTenantWasReached()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);
        _outbox.SetupSequence(o => o.EndedAsync(true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        await OpenSocketAsync();
        var job = Job();

        await job.CheckAsync(CancellationToken.None);
        _sent.Should().Contain(s => s.Title == NotificationLabel.RelayRestored.ToWireString(), "the in-app message does not wait on it");
        await job.CheckAsync(CancellationToken.None);
        await job.CheckAsync(CancellationToken.None);

        _outbox.Verify(o => o.EndedAsync(true, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private void VerifyStopped(Times times) =>
        _outbox.Verify(o => o.StoppedAsync(
            It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<RelayHealth>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task ADisconnectTellsTheFallbackChannelsNothing()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);

        await Job().ClearAsync(CancellationToken.None);

        _outbox.Verify(o => o.EndedAsync(false, It.IsAny<CancellationToken>()), Times.Once);
        _outbox.Verify(o => o.EndedAsync(true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASecondReplicaDoesNotTellTheSameOutageAgain()
    {
        await ConnectAndLoseTheSocketAsync();

        await Job().CheckAsync(CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().HaveCount(_owners.Length);
    }

    [Fact]
    public async Task NoOneIsToldWhenNoRuleUsesTheRelay()
    {
        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [RuleOn(ChannelType.TelegramGroup)]);
        await ConnectAndLoseTheSocketAsync();

        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().BeEmpty();
        _outbox.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoOneIsToldWhileNoPlatformGoesThroughTheRelay()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Active, PaidThrough: Now.AddDays(30)));
        await _rig.Store.RecordRelayPlatformsAsync([], CancellationToken.None);
        await OpenSocketAsync();
        _rig.Time.Advance(RelayHealth.StaleReport + RelayOutageNoticeJob.NoticeAfter + TimeSpan.FromSeconds(1));

        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AShortDropTellsNoOne()
    {
        await ConnectAsync();
        _rig.Time.Advance(RelayHealth.StaleReport + RelayHealth.DownAfter + TimeSpan.FromSeconds(1));

        await Job().CheckAsync(CancellationToken.None);
        await OpenSocketAsync();
        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEndedPlanIsToldAtOnce()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended, PaidThrough: Now.AddDays(-30)));
        await _rig.Store.RecordRelayPlatformsAsync(["discord"], CancellationToken.None);

        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().NotBeEmpty();
        _sent.Should().OnlyContain(s => (string)s.Metadata["Hold"] != "none");
    }

    [Fact]
    public async Task TheMembersARelayChannelAlertsAreToldAsWell()
    {
        var caregiver = Guid.NewGuid();
        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [RuleOn(ChannelType.DiscordDm, caregiver)]);
        await ConnectAndLoseTheSocketAsync();

        await Job().CheckAsync(CancellationToken.None);

        _sent.Select(s => s.UserId).Should().BeEquivalentTo([.. _owners, caregiver.ToString()]);
    }

    [Fact]
    public async Task AnOutageStillRecordedWhenTheRelayIsLeftIsRemovedWithoutARestoredMessage()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);
        var down = _active.Select(n => n.Id).ToList();
        down.Should().NotBeEmpty();

        await Job().ClearAsync(CancellationToken.None);

        _archived.Should().BeEquivalentTo(down);
        _sent.Should().OnlyContain(s => s.Title == NotificationLabel.RelayDown.ToWireString());
        (await _rig.Store.ReadSummaryAsync(CancellationToken.None)).OutageSince.Should().BeNull();
    }

    [Fact]
    public async Task TheRestoredMessageArchivesTheOutageEvenWhenNoRuleUsesTheRelayAnyMore()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);
        var down = _active.Select(n => n.Id).ToList();
        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [RuleOn(ChannelType.Webhook)]);

        await OpenSocketAsync();
        await Job().CheckAsync(CancellationToken.None);

        _archived.Should().BeEquivalentTo(down);
    }

    [Fact]
    public async Task AServerNeverConnectedHasNoOutage()
    {
        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task TheHoldOnFailedSendsRunningOutDoesNotSayTheRelayIsBack()
    {
        var holder = Guid.NewGuid();
        var opened = Now;
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Active, PaidThrough: Now.AddDays(30)));
        await _rig.Store.RecordRelayPlatformsAsync(["discord"], CancellationToken.None);
        await HoldSocketAsync(holder, opened);
        for (var i = 0; i < RelayHealth.FailedSendsDown; i++)
            await _rig.Store.RecordSendAsync(false, Now, CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);
        _sent.Should().OnlyContain(s => s.Title == NotificationLabel.RelayDown.ToWireString()).And.NotBeEmpty();

        _rig.Time.Advance(RelayHealth.SendsFailingHold + TimeSpan.FromSeconds(1));
        await HoldSocketAsync(holder, opened);
        await Job().CheckAsync(CancellationToken.None);
        await _rig.Store.RecordSendAsync(false, Now, CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _sent.Should().OnlyContain(s => s.Title == NotificationLabel.RelayDown.ToWireString());
        _sent.Should().HaveCount(_owners.Length);
        _archived.Should().BeEmpty();

        await _rig.Store.RecordSendAsync(true, Now, CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _sent.Where(s => s.Title == NotificationLabel.RelayRestored.ToWireString()).Select(s => s.UserId)
            .Should().BeEquivalentTo(_owners);
    }

    [Fact]
    public async Task ADisconnectDuringAnOutageLeavesNoOutageMessage()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);
        _active.Should().NotBeEmpty();
        var connector = new RelayConnector(
            _rig.Store, _rig.Client, _rig.Entitlements, _rig.Wakeup, Job(), _rig.Options,
            Options.Create(_rig.BaseDomain), _rig.Time, NullLogger<RelayConnector>.Instance);

        await connector.DisconnectAsync(CancellationToken.None);
        await Job().CheckAsync(CancellationToken.None);

        _active.Should().BeEmpty();
        _sent.Should().OnlyContain(s => s.Title == NotificationLabel.RelayDown.ToWireString());
    }

    [Fact]
    public async Task AnOutageMessageLeftByADisconnectIsArchivedByTheNextCheckOfTheProcessThatSentIt()
    {
        var replica = Job();
        await ConnectAndLoseTheSocketAsync();
        await replica.CheckAsync(CancellationToken.None);
        _active.Should().NotBeEmpty();

        await _rig.Store.DeleteAsync(CancellationToken.None);
        _rig.Time.Advance(RelayOutageNoticeJob.CheckInterval);
        await replica.CheckAsync(CancellationToken.None);

        _active.Should().BeEmpty();
        _sent.Should().OnlyContain(s => s.Title == NotificationLabel.RelayDown.ToWireString());
    }

    [Fact]
    public async Task TheRestoredMessageArchivesTheOutageOfSomeoneNoLongerTold()
    {
        await ConnectAndLoseTheSocketAsync();
        await Job().CheckAsync(CancellationToken.None);
        var formerOwner = _owners[1];
        var theirs = _active.Single(n => n.UserId == formerOwner).Id;
        var owners = _provider.GetRequiredService<ITenantOwnerResolver>();
        Mock.Get(owners).Setup(o => o.GetOwnerSubjectIdsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([_owners[0]]);
        _fallback.Setup(f => f.ChannelsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new AlertRuleChannelSnapshot(Guid.Empty, Guid.Empty, ChannelType.InApp, _owners[0], null, 0)]);

        await OpenSocketAsync();
        await Job().CheckAsync(CancellationToken.None);

        _archived.Should().Contain(theirs);
    }

    private Task HoldSocketAsync(Guid holder, DateTimeOffset opened) =>
        _rig.Store.TryHoldSocketAsync(
            holder, Now, Now + RelayWorker.LeaseDuration, new RelaySocketReport(true, opened, Now, []), CancellationToken.None);

    /// <summary>A new job per run, as each replica has its own health cache.</summary>
    private RelayOutageNoticeJob Job() => new(
        _provider,
        new RelayHealthService(_rig.Store, _rig.Entitlements, _rig.Time, NullLogger<RelayHealthService>.Instance),
        _rig.Store,
        new ActiveTenantSnapshot(
            new TenantRepository(_provider.GetRequiredService<INocturneDbContextFactory>()),
            _rig.Time,
            NullLogger<ActiveTenantSnapshot>.Instance),
        _rig.Time,
        NullLogger<RelayOutageNoticeJob>.Instance);
}
