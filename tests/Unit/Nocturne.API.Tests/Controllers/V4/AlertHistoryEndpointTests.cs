using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class AlertHistoryEndpointTests
{
    private readonly DbContextOptions<NocturneDbContext> _options;
    private readonly Mock<INocturneDbContextFactory> _contextFactoryMock = new();
    private readonly Mock<IAlertAcknowledgementService> _acknowledgementServiceMock = new();
    private readonly Mock<IAlertDeliveryService> _deliveryServiceMock = new();
    private readonly ITenantAccessor _tenantAccessor;
    private readonly Mock<ILogger<AlertsController>> _loggerMock = new();

    private readonly Guid _tenantId = Guid.NewGuid();

    public AlertHistoryEndpointTests()
    {
        _options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alerts_history_endpoint_tests_{Guid.NewGuid()}")
            .Options;
        using (var db = new NocturneDbContext(_options))
        {
            db.Database.EnsureCreated();
        }

        _tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        _contextFactoryMock
            .Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var ctx = new NocturneDbContext(_options) { TenantId = _tenantId };
                return ValueTask.FromResult(ctx);
            });
    }

    private AlertsController CreateController()
    {
        var controller = new AlertsController(
            _contextFactoryMock.Object,
            _acknowledgementServiceMock.Object,
            _deliveryServiceMock.Object,
            Mock.Of<IAlertSnoozeService>(),
            _tenantAccessor,
            _loggerMock.Object, time: TimeProvider.System);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        return controller;
    }

    private async Task<Guid> SeedEndedExcursionAsync(
        DateTime? endedAt, bool isTest = false, AlertRuleEntity? ofRule = null, string? acknowledgedBy = null, bool raised = true,
        DateTime? startedAt = null, string? metBy = null)
    {
        await using var db = new NocturneDbContext(_options);
        db.TenantId = _tenantId;
        // The history query Includes AlertRule over a required FK, so the rule row must exist.
        var rule = ofRule ?? new AlertRuleEntity { Name = "Test rule" };
        rule.Id = Guid.NewGuid();
        rule.TenantId = _tenantId;
        db.AlertRules.Add(rule);
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            AlertRuleId = rule.Id,
            StartedAt = startedAt ?? DateTime.UtcNow.AddMinutes(-5),
            EndedAt = endedAt,
            AcknowledgedAt = acknowledgedBy is null ? null : endedAt,
            AcknowledgedBy = acknowledgedBy,
        };
        db.AlertExcursions.Add(excursion);
        if (raised)
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertExcursionId = excursion.Id,
                Status = isTest ? "test" : "resolved",
                TriggeredAt = excursion.StartedAt,
                ResolvedAt = excursion.StartedAt,
                IsTest = isTest,
                MetBy = metBy,
            });
        await db.SaveChangesAsync();
        return excursion.Id;
    }

    private static AlertHistoryResponse Body(ActionResult<AlertHistoryResponse> result)
    {
        return result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertHistoryResponse>().Subject;
    }

    [Fact]
    public async Task GetAlertHistory_FutureEndedTestFire_ExcludedUntilWindowLapses()
    {
        // A device_action test fire carries an EndedAt up to 90s in the future so it reads as
        // live in the active-intents snapshot; history is completed excursions only, so it must
        // not appear (pinned to the top by the EndedAt-desc ordering) while the window is open —
        // even when the caller opts into test fires.
        var pastId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-10));
        await SeedEndedExcursionAsync(DateTime.UtcNow.AddSeconds(90), isTest: true);

        var controller = CreateController();
        var result = await controller.GetAlertHistory(includeTest: true, ct: CancellationToken.None);

        var body = Body(result);
        body.TotalCount.Should().Be(1);
        body.Items.Should().ContainSingle().Which.Id.Should().Be(pastId);
    }

    [Fact]
    public async Task GetAlertHistory_PastEndedTestFire_IncludedOnlyWithIncludeTest()
    {
        var realId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-10));
        var testId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-5), isTest: true);

        var controller = CreateController();

        var withTest = Body(await controller.GetAlertHistory(includeTest: true, ct: CancellationToken.None));
        withTest.Items.Select(i => i.Id).Should().BeEquivalentTo([realId, testId]);
        withTest.Items.First(i => i.Id == testId).IsTest.Should().BeTrue();

        var withoutTest = Body(await controller.GetAlertHistory(ct: CancellationToken.None));
        withoutTest.Items.Should().ContainSingle().Which.Id.Should().Be(realId);
    }

    /// <summary>
    /// The range is of starts, its start included and its end not, and the count is of the whole range
    /// whatever the page holds.
    /// </summary>
    [Fact]
    public async Task GetAlertHistory_WithARange_CountsAndPagesTheAlertsThatStartedInIt()
    {
        var from = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(7);
        async Task<Guid> StartedAtAsync(DateTimeOffset at) =>
            await SeedEndedExcursionAsync(to.UtcDateTime.AddHours(1), startedAt: at.UtcDateTime);
        await StartedAtAsync(from.AddSeconds(-1));
        var first = await StartedAtAsync(from);
        var last = await StartedAtAsync(to.AddSeconds(-1));
        var after = await StartedAtAsync(to);
        var controller = CreateController();

        var week = Body(await controller.GetAlertHistory(from: from, to: to, pageSize: 1, ct: CancellationToken.None));
        week.TotalCount.Should().Be(2);
        week.TotalPages.Should().Be(2);
        week.StartedCount.Should().Be(2);
        week.Items.Should().ContainSingle();

        var whole = Body(await controller.GetAlertHistory(from: from, to: to, ct: CancellationToken.None));
        whole.Items.Select(i => i.Id).Should().BeEquivalentTo([first, last]);

        // The same instants written in another offset are the same range.
        Body(await controller.GetAlertHistory(
                from: from.ToOffset(TimeSpan.FromHours(11)), to: to.ToOffset(TimeSpan.FromHours(11)), ct: CancellationToken.None))
            .TotalCount.Should().Be(2);
        Body(await controller.GetAlertHistory(from: from, ct: CancellationToken.None)).TotalCount.Should().Be(3);
        Body(await controller.GetAlertHistory(from: to, ct: CancellationToken.None)).Items.Select(i => i.Id).Should().Equal(after);
    }

    [Fact]
    public async Task GetAlertHistory_CountsAnAlertStillOpenAsStartedAndDoesNotListIt()
    {
        var ended = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await SeedEndedExcursionAsync(endedAt: null);

        var body = Body(await CreateController().GetAlertHistory(from: DateTimeOffset.UtcNow.AddDays(-7), ct: CancellationToken.None));

        body.StartedCount.Should().Be(2);
        body.TotalCount.Should().Be(1);
        body.Items.Should().ContainSingle().Which.Id.Should().Be(ended);
    }

    [Fact]
    public async Task GetAlertHistory_SaysWhatMetAnAlertToAReaderOfGlucoseOnly()
    {
        var point = new AlertMetPoint(0, AlertConditionType.Predicted, ForecastCurve.Cob, 25, 62.5m);
        await SeedEndedExcursionAsync(
            DateTime.UtcNow.AddMinutes(-1), metBy: AlertMetPoints.ToJson([point])!.Value.GetRawText());
        async Task<IReadOnlyList<AlertMetPoint>?> ShownToAsync(params string[] scopes)
        {
            var controller = CreateController();
            controller.HttpContext.Items[AuthContextKeys.GrantedScopes] = scopes.ToHashSet();
            return Body(await controller.GetAlertHistory(ct: CancellationToken.None)).Items.Single().MetBy;
        }

        (await ShownToAsync(Scope.AlertsRead, Scope.GlucoseRead)).Should().Equal(point);
        (await ShownToAsync(Scope.AlertsRead)).Should().BeNull();
    }

    [Fact]
    public async Task GetAlertHistory_ASecondPageGoesOnFromTheFirst()
    {
        var oldest = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-30));
        var middle = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-20));
        var newest = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-10));

        var first = Body(await CreateController().GetAlertHistory(page: 1, pageSize: 2, ct: CancellationToken.None));
        var second = Body(await CreateController().GetAlertHistory(page: 2, pageSize: 2, ct: CancellationToken.None));

        first.Items.Select(i => i.Id).Should().Equal(newest, middle);
        second.Items.Select(i => i.Id).Should().Equal(oldest);
        (second.TotalCount, second.TotalPages).Should().Be((3, 2));
    }

    [Fact]
    public async Task GetAlertHistory_ShowsAnAlertAsItsRulesWithWhoAcknowledgedIt()
    {
        await SeedEndedExcursionAsync(
            DateTime.UtcNow.AddMinutes(-1),
            ofRule: new AlertRuleEntity
            {
                Name = "Low soon",
                ConditionType = AlertConditionType.Predicted,
                Severity = AlertRuleSeverity.Critical,
            },
            acknowledgedBy: "Alex");

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        (item.RuleName, item.ConditionType, item.Severity, item.AcknowledgedBy)
            .Should().Be(("Low soon", AlertConditionType.Predicted, AlertRuleSeverity.Critical, "Alex"));
    }

    [Fact]
    public async Task GetAlertHistory_AnAlertThatEndedBeforeItWasRaised_IsNotShownAsATest()
    {
        await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1), raised: false);

        Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single().IsTest.Should().BeFalse();
    }

    [Fact]
    public async Task GetAlertHistory_Fallbacks_AreTheSendsMadeInPlaceOfARelayChannelAndNameIt()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            var instance = (await db.AlertInstances.SingleAsync(i => i.AlertExcursionId == excursionId)).Id;
            AlertDeliveryEntity Delivery(ChannelType type, string status, int minute, AlertDeliveryEntity? inPlaceOf = null) => new()
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertInstanceId = instance,
                ChannelType = type,
                Destination = "channel",
                Status = status,
                CreatedAt = T0.AddMinutes(minute),
                FallbackForDeliveryId = inPlaceOf?.Id,
            };
            var discord = Delivery(ChannelType.DiscordChannel, "failed", 0);
            var slack = Delivery(ChannelType.SlackChannel, "failed", 0);
            db.AlertDeliveries.AddRange(
                discord, slack,
                Delivery(ChannelType.Webhook, "delivered", 0),
                Delivery(ChannelType.InApp, "delivered", 1, inPlaceOf: discord),
                Delivery(ChannelType.ResendEmail, "failed", 2, inPlaceOf: slack));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Fallbacks.Select(f => (f.At, f.ChannelType, f.FromChannelType, f.Status)).Should().Equal(
            (T0.AddMinutes(1), ChannelType.InApp, (ChannelType?)ChannelType.DiscordChannel, "delivered"),
            (T0.AddMinutes(2), ChannelType.ResendEmail, ChannelType.SlackChannel, "failed"));
    }

    [Fact]
    public async Task GetAlertHistory_PageSizeAtCeiling_IsServedUnchanged()
    {
        var controller = CreateController();

        var body = Body(await controller.GetAlertHistory(
            pageSize: V4ReadLimits.MaxOrdinalPageSize, ct: CancellationToken.None));

        body.PageSize.Should().Be(V4ReadLimits.MaxOrdinalPageSize);
    }

    [Fact]
    public async Task GetAlertHistory_PageSizeAboveCeiling_IsClamped()
    {
        var controller = CreateController();

        var body = Body(await controller.GetAlertHistory(
            pageSize: V4ReadLimits.MaxOrdinalPageSize + 1, ct: CancellationToken.None));

        body.PageSize.Should().Be(V4ReadLimits.MaxOrdinalPageSize);
    }

    [Fact]
    public async Task GetAlertHistory_PageBelowTheFirst_IsNormalized()
    {
        var controller = CreateController();

        var body = Body(await controller.GetAlertHistory(page: 0, ct: CancellationToken.None));

        body.Page.Should().Be(1);
    }

    [Fact]
    public async Task GetAlertHistory_PageAtTheDeepestReachable_IsServedUnchanged()
    {
        const int pageSize = V4ReadLimits.MaxOrdinalPageSize;
        var deepest = V4ReadLimits.MaxPageSize / pageSize;
        var controller = CreateController();

        var body = Body(await controller.GetAlertHistory(
            page: deepest, pageSize: pageSize, ct: CancellationToken.None));

        body.Page.Should().Be(deepest);
    }

    [Fact]
    public async Task GetAlertHistory_PagePastTheDeepestReachable_IsClamped()
    {
        const int pageSize = V4ReadLimits.MaxOrdinalPageSize;
        var deepest = V4ReadLimits.MaxPageSize / pageSize;
        var controller = CreateController();

        // int.MaxValue also overflows the page-to-offset multiplication when it is not clamped.
        var body = Body(await controller.GetAlertHistory(
            page: int.MaxValue, pageSize: pageSize, ct: CancellationToken.None));

        body.Page.Should().Be(deepest);
    }

    // ---- The alarm's timeline ----

    private static readonly DateTime T0 = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

    private static AlertExcursionEventEntity Event(
        Guid tenant, Guid excursion, AlertExcursionEventKind kind, DateTime at,
        AlertActorKind actorKind, Guid? actorId, string? label = null, DateTime? snoozedUntil = null) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            AlertExcursionId = excursion,
            Kind = kind,
            OccurredAt = at,
            ActorKind = actorKind,
            ActorId = actorId,
            ActorLabel = label,
            SnoozedUntil = snoozedUntil,
        };

    private AlertExcursionReceiptEntity Receipt(Guid excursion, AlertActorKind kind, Guid actor, string? label, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = _tenantId,
        AlertExcursionId = excursion,
        ActorKind = kind,
        ActorId = actor,
        ActorLabel = label,
        SeenAt = at,
    };

    [Fact]
    public async Task GetAlertHistory_Timeline_MergesEventsAndReceiptsInOrderAndNamesEachActor()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        var member = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var guestGrant = Guid.NewGuid();
        var appGrant = Guid.NewGuid();
        var client = Guid.NewGuid();
        var clock = Guid.NewGuid();
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            db.Subjects.Add(new SubjectEntity { Id = member, Name = "Alex", IsActive = true });
            db.OAuthClients.Add(new OAuthClientEntity { Id = client, ClientId = "xdrip", DisplayName = "xDrip+", RedirectUris = "[]" });
            db.OAuthGrants.AddRange(
                new OAuthGrantEntity { Id = guestGrant, TenantId = _tenantId, SubjectId = member, GrantType = "guest", Label = "Babysitter" },
                new OAuthGrantEntity { Id = appGrant, TenantId = _tenantId, SubjectId = member, ClientEntityId = client });
            db.AlertExcursionEvents.AddRange(
                Event(_tenantId, excursionId, AlertExcursionEventKind.Acknowledged, T0.AddMinutes(9), AlertActorKind.Credential, null, "instance-key:ab12"),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0, AlertActorKind.Member, member, "Alex (then)", T0.AddMinutes(15)),
                Event(_tenantId, excursionId, AlertExcursionEventKind.SnoozeExtended, T0.AddMinutes(15), AlertActorKind.System, null, "AlertSweepJob", T0.AddMinutes(30)),
                Event(_tenantId, excursionId, AlertExcursionEventKind.SnoozeEnded, T0.AddMinutes(30), AlertActorKind.System, null, "AlertSweepJob"),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Muted, T0.AddMinutes(5), AlertActorKind.Member, gone, "Former member"),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0.AddMinutes(7), AlertActorKind.App, appGrant, snoozedUntil: T0.AddMinutes(8)),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0.AddMinutes(8), AlertActorKind.Guest, guestGrant, snoozedUntil: T0.AddMinutes(9)));
            db.AlertExcursionReceipts.AddRange(
                Receipt(excursionId, AlertActorKind.Clock, clock, "Kitchen clock", T0.AddMinutes(2)),
                Receipt(excursionId, AlertActorKind.PublicLink, Guid.NewGuid(), null, T0.AddMinutes(10)));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => (e.Kind, e.At, e.ActorKind, e.ActorName, e.SnoozedUntil)).Should().Equal(
            (AlertTimelineEntryKind.Snoozed, T0, AlertActorKind.Member, "Alex", (DateTime?)T0.AddMinutes(15)),
            (AlertTimelineEntryKind.Seen, T0.AddMinutes(2), AlertActorKind.Clock, "Kitchen clock", null),
            (AlertTimelineEntryKind.Muted, T0.AddMinutes(5), AlertActorKind.Member, "Former member", null),
            (AlertTimelineEntryKind.Snoozed, T0.AddMinutes(7), AlertActorKind.App, "xDrip+", T0.AddMinutes(8)),
            (AlertTimelineEntryKind.Snoozed, T0.AddMinutes(8), AlertActorKind.Guest, "Babysitter", T0.AddMinutes(9)),
            (AlertTimelineEntryKind.Acknowledged, T0.AddMinutes(9), AlertActorKind.Credential, "instance-key:ab12", null),
            (AlertTimelineEntryKind.Seen, T0.AddMinutes(10), AlertActorKind.PublicLink, null, null),
            (AlertTimelineEntryKind.SnoozeExtended, T0.AddMinutes(15), AlertActorKind.System, null, T0.AddMinutes(30)),
            (AlertTimelineEntryKind.SnoozeEnded, T0.AddMinutes(30), AlertActorKind.System, null, null));
        item.Receipts.Should().HaveCount(2, "the receipts stay on the response beside the timeline");
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_SaysWhichScreenShowedTheAlarmAndWhetherItPlayedASound()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            foreach (var (label, sound, minute) in new[] { ("Bedroom", false, 3), ("Living room", true, 1) })
                db.AlertShowings.Add(new AlertShowingEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = _tenantId, AlertExcursionId = excursionId,
                    ClientDeviceId = Guid.CreateVersion7(), DeviceLabel = label, ShownAt = T0.AddMinutes(minute), SoundPlayed = sound,
                    SeenAt = sound ? T0.AddMinutes(2) : null,
                });
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => (e.Kind, e.At, e.ActorKind, e.ActorName, e.SoundPlayed)).Should().Equal(
            (AlertTimelineEntryKind.Shown, T0.AddMinutes(1), AlertActorKind.Screen, "Living room", (bool?)true),
            (AlertTimelineEntryKind.Seen, T0.AddMinutes(2), AlertActorKind.Screen, "Living room", null),
            (AlertTimelineEntryKind.Shown, T0.AddMinutes(3), AlertActorKind.Screen, "Bedroom", false));
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_SaysOnceWhichKindOfDeviceTheAlarmDidNotReachAndWhy()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            var instance = (await db.AlertInstances.SingleAsync(i => i.AlertExcursionId == excursionId)).Id;
            void Sent(int minute, string kind, string status, string? error = null, ChannelType type = ChannelType.DeviceAction) =>
                db.AlertDeliveries.Add(new AlertDeliveryEntity
                {
                    Id = Guid.NewGuid(), TenantId = _tenantId, AlertInstanceId = instance, ChannelType = type,
                    Destination = kind, Status = status, LastError = error, CreatedAt = T0.AddMinutes(minute),
                });
            Sent(0, DeviceKinds.Companion, "delivered");
            Sent(5, DeviceKinds.Companion, "failed", DeviceActionProvider.NotConnected);
            Sent(9, DeviceKinds.Companion, "failed", DeviceActionProvider.NotConnected);
            Sent(1, DeviceKinds.Prelude, "failed", DeviceActionProvider.NotSetUp);
            Sent(2, DeviceKinds.Tv, "failed", DeviceActionProvider.RateLimited);
            Sent(3, "someone", "failed", DeviceActionProvider.NotConnected, ChannelType.Webhook);
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Should().OnlyContain(e => e.Kind == AlertTimelineEntryKind.Undelivered && e.ActorKind == AlertActorKind.System);
        item.Timeline.Select(e => (e.At, e.UndeliveredTo, e.UndeliveredReason)).Should().Equal(
            (T0.AddMinutes(1), DeviceKinds.Prelude, (AlertUndeliveredReason?)AlertUndeliveredReason.NotSetUp),
            (T0.AddMinutes(2), DeviceKinds.Tv, AlertUndeliveredReason.RateLimited),
            (T0.AddMinutes(5), DeviceKinds.Companion, AlertUndeliveredReason.NotConnected));
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_LeavesOutASendThatADeviceOfThatKindMadeGoodLater()
    {
        var reached = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-2));
        var other = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            var instances = await db.AlertInstances.ToDictionaryAsync(i => i.AlertExcursionId, i => i.Id);
            void Sent(Guid excursion, int minute, string kind, string status) =>
                db.AlertDeliveries.Add(new AlertDeliveryEntity
                {
                    Id = Guid.NewGuid(), TenantId = _tenantId, AlertInstanceId = instances[excursion],
                    ChannelType = ChannelType.DeviceAction, Destination = kind, Status = status,
                    LastError = status == "failed" ? DeviceActionProvider.NotConnected : null, CreatedAt = T0.AddMinutes(minute),
                });
            Sent(reached, 0, DeviceKinds.Companion, "failed");
            Sent(reached, 5, DeviceKinds.Companion, "failed");
            Sent(reached, 9, DeviceKinds.Companion, "delivered");
            Sent(reached, 1, DeviceKinds.Tv, "failed");
            Sent(reached, 2, DeviceKinds.Tv, "delivered");
            Sent(reached, 3, DeviceKinds.Tv, "failed");
            Sent(other, 0, DeviceKinds.Companion, "failed");
            await db.SaveChangesAsync();
        }

        var items = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items;

        items.Single(i => i.Id == reached).Timeline.Select(e => (e.At, e.UndeliveredTo)).Should().Equal(
            (T0.AddMinutes(3), DeviceKinds.Tv));
        items.Single(i => i.Id == other).Timeline.Select(e => (e.At, e.UndeliveredTo)).Should().Equal(
            (T0, DeviceKinds.Companion));
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_NamesTheRuleThatSilencedTheAlarm()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            var silenced = Event(_tenantId, excursionId, AlertExcursionEventKind.Superseded, T0, AlertActorKind.System, null);
            silenced.SupersededBy = "Urgent low";
            db.AlertExcursionEvents.AddRange(
                silenced,
                Event(_tenantId, excursionId, AlertExcursionEventKind.SupersessionEnded, T0.AddMinutes(9), AlertActorKind.System, null));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => (e.Kind, e.At, e.ActorKind, e.ActorName, e.SupersededBy)).Should().Equal(
            (AlertTimelineEntryKind.Superseded, T0, AlertActorKind.System, (string?)null, "Urgent low"),
            (AlertTimelineEntryKind.SupersessionEnded, T0.AddMinutes(9), AlertActorKind.System, null, null));
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_ReadsEachExcursionsOwnEntries()
    {
        var first = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-2));
        var second = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        var unrelated = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-3));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            db.AlertExcursionEvents.AddRange(
                Event(_tenantId, first, AlertExcursionEventKind.Acknowledged, T0, AlertActorKind.System, null, "auto"),
                Event(_tenantId, second, AlertExcursionEventKind.Muted, T0, AlertActorKind.PublicLink, Guid.NewGuid()),
                Event(Guid.NewGuid(), unrelated, AlertExcursionEventKind.Muted, T0, AlertActorKind.System, null, "other tenant"));
            await db.SaveChangesAsync();
        }

        var items = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items;

        items.Single(i => i.Id == first).Timeline.Should().ContainSingle().Which.Kind.Should().Be(AlertTimelineEntryKind.Acknowledged);
        items.Single(i => i.Id == second).Timeline.Should().ContainSingle().Which.ActorName.Should().BeNull();
        items.Single(i => i.Id == unrelated).Timeline.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_ReadsOneSnoozeOfEveryInstanceAsOneEntry()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            db.AlertExcursionEvents.AddRange(
                Event(_tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0, AlertActorKind.NightscoutClient, null, snoozedUntil: T0.AddMinutes(30)),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0, AlertActorKind.NightscoutClient, null, snoozedUntil: T0.AddMinutes(30)),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0.AddMinutes(1), AlertActorKind.NightscoutClient, null, snoozedUntil: T0.AddMinutes(31)));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => (e.Kind, e.At, e.ActorKind, e.ActorName)).Should().Equal(
            (AlertTimelineEntryKind.Snoozed, T0, AlertActorKind.NightscoutClient, (string?)null),
            (AlertTimelineEntryKind.Snoozed, T0.AddMinutes(1), AlertActorKind.NightscoutClient, null));
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_LeavesOutTheReceiptAnAcknowledgementOrMuteRecordedWithIt()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        var acker = Guid.NewGuid();
        var muter = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            db.Subjects.AddRange(
                new SubjectEntity { Id = acker, Name = "Alex", IsActive = true },
                new SubjectEntity { Id = muter, Name = "Sam", IsActive = true },
                new SubjectEntity { Id = viewer, Name = "Jo", IsActive = true });
            db.AlertExcursionEvents.AddRange(
                Event(_tenantId, excursionId, AlertExcursionEventKind.Muted, T0.AddMinutes(5), AlertActorKind.Member, muter),
                Event(_tenantId, excursionId, AlertExcursionEventKind.Acknowledged, T0.AddMinutes(10), AlertActorKind.Member, acker));
            db.AlertExcursionReceipts.AddRange(
                Receipt(excursionId, AlertActorKind.Member, muter, null, T0.AddMinutes(5).AddSeconds(-1)),
                Receipt(excursionId, AlertActorKind.Member, acker, null, T0.AddMinutes(10).AddMilliseconds(40)),
                Receipt(excursionId, AlertActorKind.Member, viewer, null, T0.AddMinutes(10)));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => (e.Kind, e.ActorName)).Should().Equal(
            (AlertTimelineEntryKind.Muted, "Sam"),
            (AlertTimelineEntryKind.Acknowledged, "Alex"),
            (AlertTimelineEntryKind.Seen, "Jo"));
        item.Receipts.Should().HaveCount(3, "the receipts themselves stay, for the banner");
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_KeepsAReceiptMadeWellBeforeTheSameActorsAcknowledgement()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        var member = Guid.NewGuid();
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            db.Subjects.Add(new SubjectEntity { Id = member, Name = "Alex", IsActive = true });
            db.AlertExcursionEvents.Add(
                Event(_tenantId, excursionId, AlertExcursionEventKind.Acknowledged, T0.AddMinutes(10), AlertActorKind.Member, member));
            db.AlertExcursionReceipts.Add(Receipt(excursionId, AlertActorKind.Member, member, null, T0));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => e.Kind).Should().Equal(AlertTimelineEntryKind.Seen, AlertTimelineEntryKind.Acknowledged);
    }

    [Fact]
    public async Task GetAlertHistory_Timeline_KeepsTheReceiptOfAMemberWhoOnlySnoozed()
    {
        var excursionId = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-1));
        var member = Guid.NewGuid();
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            db.Subjects.Add(new SubjectEntity { Id = member, Name = "Alex", IsActive = true });
            db.AlertExcursionEvents.Add(Event(
                _tenantId, excursionId, AlertExcursionEventKind.Snoozed, T0.AddSeconds(10), AlertActorKind.Member, member,
                snoozedUntil: T0.AddMinutes(15)));
            db.AlertExcursionReceipts.Add(Receipt(excursionId, AlertActorKind.Member, member, null, T0));
            await db.SaveChangesAsync();
        }

        var item = Body(await CreateController().GetAlertHistory(ct: CancellationToken.None)).Items.Single();

        item.Timeline.Select(e => e.Kind).Should().Equal(AlertTimelineEntryKind.Seen, AlertTimelineEntryKind.Snoozed);
    }

    [Fact]
    public async Task GetAlertHistory_OfOneRule_CountsAndListsOnlyThatRules()
    {
        var wanted = await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-10));
        await SeedEndedExcursionAsync(DateTime.UtcNow.AddMinutes(-5));
        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        var rule = (await db.AlertExcursions.SingleAsync(e => e.Id == wanted)).AlertRuleId;

        var body = Body(await CreateController().GetAlertHistory(alertRuleId: rule, ct: CancellationToken.None));

        body.TotalCount.Should().Be(1);
        body.Items.Should().ContainSingle().Which.Id.Should().Be(wanted);
    }
}
