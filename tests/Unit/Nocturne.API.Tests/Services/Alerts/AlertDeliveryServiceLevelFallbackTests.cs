using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A send at a level with no channel at or below it that delivers goes to the channels at the lowest
/// level above it with one that does, so a channel that stopped after the rule was saved never loses
/// an alert (docs/alerts/engine-semantics.md §6.5.7).
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryServiceLevelFallbackTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Member = Guid.CreateVersion7();
    private static readonly DateTime Ended = DateTime.UtcNow.AddDays(-1);

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"delivery_level_fallback_{Guid.NewGuid()}", Tenant);
    private readonly WebhookTestHarness.CapturingWebhookHandler _webhook = new();
    private readonly Mock<IInAppNotificationService> _inApp = new();
    private readonly ListLogger<AlertDeliveryService> _log = new();

    private AlertDeliveryService Service(ITenantMembershipRepository? members = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(new WebhookProvider(
                WebhookTestHarness.Sender(_webhook), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance))
            .AddSingleton(_inApp.Object)
            .AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>))
            .AddSingleton<InAppProvider>()
            .BuildServiceProvider();

        return DeliveryServices.Build(
            _factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services,
            members: members,
            logger: _log);
    }

    private static AlertRuleChannelSnapshot Webhook(int fromLevel, DateTime? stopsAt = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.Webhook, WebhookTestHarness.Url, null, 0,
            StopsAt: stopsAt, FromLevel: fromLevel);

    private static AlertRuleChannelSnapshot InApp(int fromLevel) =>
        new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.InApp, Member.ToString(), null, 0, FromLevel: fromLevel);

    private static AlertPayload Payload(Guid instanceId, Guid excursionId) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Urgent low",
        Severity = AlertRuleSeverity.Critical,
        TenantId = Tenant,
        GlucoseValue = 52,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Synthetic",
        ExcursionId = excursionId,
        InstanceId = instanceId,
        ActiveExcursionCount = 1,
    };

    private async Task<(Guid Instance, Guid Excursion)> SeedInstanceAsync(int? renotifyLevel = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddMinutes(-30),
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = excursion.StartedAt,
            RenotifiedAt = renotifyLevel is null ? null : DateTime.UtcNow.AddMinutes(-1),
            RenotifyLevel = renotifyLevel ?? 0,
        };
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        await db.SaveChangesAsync();
        return (instance.Id, excursion.Id);
    }

    private async Task AddMemberAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.Subjects.Add(new SubjectEntity { Id = Member, Name = "Member" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            SubjectId = Member,
            DirectPermissions = ["*"],
        });
        await db.SaveChangesAsync();
    }

    private async Task<Dictionary<Guid, AlertDeliveryEntity>> DeliveriesAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.AlertDeliveries.IgnoreQueryFilters()
            .Where(d => d.AlertRuleChannelId != null)
            .ToDictionaryAsync(d => d.AlertRuleChannelId!.Value);
    }

    private async Task<AlertDeliveryEntity?> AnchorAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.AlertDeliveries.IgnoreQueryFilters().SingleOrDefaultAsync(d => d.AlertRuleChannelId == null);
    }

    private async Task DispatchAsync(IReadOnlyList<AlertRuleChannelSnapshot> channels, int? renotifyLevel = null,
        ITenantMembershipRepository? members = null)
    {
        var (instance, excursion) = await SeedInstanceAsync(renotifyLevel);
        await Service(members).DispatchAsync(instance, channels, Payload(instance, excursion), CancellationToken.None);
    }

    [Fact]
    public async Task An_opening_whose_only_level_0_channel_stopped_goes_to_the_lowest_level_that_delivers()
    {
        var stopped = Webhook(0, stopsAt: Ended);
        var levelOne = Webhook(1);
        var levelTwo = Webhook(2);

        await DispatchAsync([stopped, levelOne, levelTwo]);

        var rows = await DeliveriesAsync();
        rows[levelOne.Id].Status.Should().Be("delivered");
        rows[stopped.Id].Status.Should().Be("failed", "the stopped channel's row keeps why it was passed over");
        rows[stopped.Id].LastError.Should().StartWith("Stopped at");
        rows.Should().NotContainKey(levelTwo.Id, "the send goes no higher than the lowest level that delivers");
        JsonSerializer.Deserialize<AlertPayload>(rows[levelOne.Id].Payload)!.Level
            .Should().Be(0, "the opening keeps its own level wherever it is sent");
        (await AnchorAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_repeat_at_a_level_with_no_channel_at_or_below_it_that_delivers_goes_to_the_next_level_that_does()
    {
        var levelZero = Webhook(0, stopsAt: Ended);
        var levelOne = Webhook(1, stopsAt: Ended);
        var levelTwo = Webhook(2, stopsAt: Ended);
        var levelThree = Webhook(3);
        var levelFour = Webhook(4);

        await DispatchAsync([levelZero, levelOne, levelTwo, levelThree, levelFour], renotifyLevel: 1);

        var rows = await DeliveriesAsync();
        rows[levelThree.Id].Status.Should().Be("delivered");
        rows[levelZero.Id].Status.Should().Be("failed");
        rows[levelOne.Id].Status.Should().Be("failed");
        rows[levelTwo.Id].Status.Should().Be("failed");
        rows.Should().NotContainKey(levelFour.Id);
        JsonSerializer.Deserialize<AlertPayload>(rows[levelThree.Id].Payload)!.Level.Should().Be(1);
    }

    [Fact]
    public async Task A_send_with_a_channel_at_or_below_its_level_that_delivers_does_not_reach_higher()
    {
        var stopped = Webhook(0, stopsAt: Ended);
        var live = Webhook(1);
        var higher = Webhook(2);

        await DispatchAsync([stopped, live, higher], renotifyLevel: 1);

        var rows = await DeliveriesAsync();
        rows.Keys.Should().BeEquivalentTo([stopped.Id, live.Id]);
        rows[live.Id].Status.Should().Be("delivered");
        _log.Warnings.Should().BeEmpty("the send did not fall back");
    }

    [Fact]
    public async Task A_send_that_falls_back_logs_the_level_it_went_out_at()
    {
        var (instance, excursion) = await SeedInstanceAsync(renotifyLevel: 1);

        await Service().DispatchAsync(
            instance, [Webhook(1, stopsAt: Ended), Webhook(3)], Payload(instance, excursion), CancellationToken.None);

        _log.Warnings.Should().ContainSingle().Which.Should().Be(
            $"Alert instance {instance} has no channel at level 1 or below that sends; sent to the channels at level 3");
    }

    [Fact]
    public async Task A_repeat_with_a_live_channel_below_its_level_still_records_a_stopped_channel_at_its_level()
    {
        var levelZero = Webhook(0);
        var stopped = Webhook(1, stopsAt: Ended);
        var levelTwo = Webhook(2);

        await DispatchAsync([levelZero, stopped, levelTwo], renotifyLevel: 1);

        var rows = await DeliveriesAsync();
        rows.Keys.Should().BeEquivalentTo([levelZero.Id, stopped.Id]);
        rows[stopped.Id].Status.Should().Be("failed");
    }

    [Fact]
    public async Task A_channel_whose_members_could_not_be_read_is_not_passed_over()
    {
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListLivePeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("The connection pool has been exhausted"));
        var unknown = InApp(0);
        var levelOne = Webhook(1);

        await DispatchAsync([unknown, levelOne], members: members.Object);

        var rows = await DeliveriesAsync();
        rows.Keys.Should().BeEquivalentTo([unknown.Id]);
        rows[unknown.Id].LastError.Should().Be("Not sent: the members of this site could not be read");
        _webhook.CapturedBody.Should().BeNull();
    }

    [Fact]
    public async Task A_level_0_channel_whose_member_muted_the_alert_still_holds_the_opening()
    {
        await AddMemberAsync();
        var (instance, excursion) = await SeedInstanceAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                SubjectId = Member,
                AlertExcursionId = excursion,
            });
            await db.SaveChangesAsync();
        }
        var muted = InApp(0);
        var levelOne = Webhook(1);

        await Service().DispatchAsync(instance, [muted, levelOne], Payload(instance, excursion), CancellationToken.None);

        (await DeliveriesAsync()).Should().BeEmpty("a mute is one member's, and does not send the alert higher");
        _webhook.CapturedBody.Should().BeNull();
    }

    [Fact]
    public async Task A_send_whose_channels_are_all_above_its_level_and_stopped_leaves_the_anchor()
    {
        await DispatchAsync([Webhook(1, stopsAt: Ended), Webhook(2, stopsAt: Ended)]);

        (await DeliveriesAsync()).Should().BeEmpty();
        var anchor = await AnchorAsync();
        anchor!.Status.Should().Be("failed");
        anchor.LastError.Should().Be("No channel of the rule starts at level 0 or below, and no channel above it sends");
    }

    [Fact]
    public async Task A_send_whose_channels_all_stopped_fails_each_at_its_level_and_reaches_no_higher()
    {
        var levelZero = Webhook(0, stopsAt: Ended);
        var levelOne = Webhook(1, stopsAt: Ended);

        await DispatchAsync([levelZero, levelOne]);

        var rows = await DeliveriesAsync();
        rows.Keys.Should().BeEquivalentTo([levelZero.Id]);
        rows[levelZero.Id].Status.Should().Be("failed");
        (await AnchorAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_notice_still_goes_to_every_channel_whatever_its_level()
    {
        var (instance, excursion) = await SeedInstanceAsync();
        var stopped = Webhook(0, stopsAt: Ended);
        var levelOne = Webhook(1);
        var levelTwo = Webhook(2);

        await Service().DispatchAsync(
            instance, [stopped, levelOne, levelTwo],
            Payload(instance, excursion) with { Kind = AlertPayloadKind.Unevaluable }, CancellationToken.None);

        (await DeliveriesAsync()).Keys.Should().BeEquivalentTo([stopped.Id, levelOne.Id, levelTwo.Id]);
    }
}
