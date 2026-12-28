using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A resend settles the pending rows it does not owe: those of a channel above the level it now sends
/// at, of a channel muted for the excursion, and of a channel no longer on the rule. A channel is known
/// across rule saves as <see cref="Nocturne.Core.Contracts.Alerts.IAlertDeliveryService.DispatchAsync"/>
/// says. A report of a row's send that lands first is kept (docs/alerts/engine-semantics.md §6.5.7).
/// On PostgreSQL under the runtime role, since the settling is a conditional update the in-memory store
/// cannot run.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AlertDeliveryResendPostgresTests(AlertDeliveryResendPostgresTests.Database database)
    : IClassFixture<AlertDeliveryResendPostgresTests.Database>
{
    private static readonly DateTime Ended = DateTime.UtcNow.AddDays(-1);

    public sealed class Database() : MigratedDatabase("delivery_resend");

    private readonly WebhookTestHarness.CapturingWebhookHandler _webhook = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();

    /// <summary>One tenant with one rule, whose channels are seeded as given, and one alert instance of it.</summary>
    private sealed record Seeded(Guid Tenant, Guid Instance, Guid Excursion, Func<NocturneDbContext> Context);

    private async Task<Seeded> SeedAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> channels, DateTime? renotifiedAt = null, int renotifyLevel = 0)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"resend-{tenant:N}", "resend-test");
        }

        var rule = _rule;
        var excursion = Guid.CreateVersion7();
        var instance = Guid.CreateVersion7();
        NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, tenant);
        await using (var db = Context())
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = rule,
                TenantId = tenant,
                Name = "Urgent low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":55}""",
                Severity = AlertRuleSeverity.Critical,
                IsEnabled = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            db.AlertRuleChannels.AddRange(channels.Select(c => new AlertRuleChannelEntity
            {
                Id = c.Id,
                TenantId = tenant,
                AlertRuleId = rule,
                ChannelType = c.ChannelType,
                Destination = c.Destination,
                SortOrder = c.SortOrder,
                FromLevel = c.FromLevel,
            }));
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursion,
                TenantId = tenant,
                AlertRuleId = rule,
                StartedAt = DateTime.UtcNow.AddMinutes(-30),
            });
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = instance,
                TenantId = tenant,
                AlertExcursionId = excursion,
                TriggeredAt = DateTime.UtcNow.AddMinutes(-30),
                RenotifiedAt = renotifiedAt,
                RenotifyLevel = renotifyLevel,
            });
            await db.SaveChangesAsync();
        }

        _members
            .Setup(m => m.ListLivePeopleAsync(tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return new Seeded(tenant, instance, excursion, Context);
    }

    private AlertDeliveryService Service(Seeded seeded) =>
        DeliveryServices.Build(
            new SuppliedContextFactory(seeded.Context),
            SettableTenantAccessor.Resolved(seeded.Tenant),
            providers: new ServiceCollection()
                .AddSingleton(new WebhookProvider(
                    WebhookTestHarness.Sender(_webhook), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance))
                .BuildServiceProvider(),
            members: _members.Object);

    private readonly Guid _rule = Guid.CreateVersion7();

    private AlertRuleChannelSnapshot Webhook(int fromLevel, DateTime? stopsAt = null, string? destination = null) =>
        new(Guid.CreateVersion7(), _rule, ChannelType.Webhook, destination ?? WebhookTestHarness.Url, null, fromLevel,
            StopsAt: stopsAt, FromLevel: fromLevel);

    private AlertRuleChannelSnapshot OtherWebhook(int fromLevel) =>
        Webhook(fromLevel, destination: $"{WebhookTestHarness.Url}?other={Guid.NewGuid():N}");

    private AlertRuleChannelSnapshot InApp(int fromLevel) =>
        new(Guid.CreateVersion7(), _rule, ChannelType.InApp, Guid.NewGuid().ToString(), null, fromLevel, FromLevel: fromLevel);

    private static AlertPayload Payload(Seeded seeded) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Urgent low",
        Severity = AlertRuleSeverity.Critical,
        TenantId = seeded.Tenant,
        GlucoseValue = 52,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Synthetic",
        ExcursionId = seeded.Excursion,
        InstanceId = seeded.Instance,
        ActiveExcursionCount = 1,
    };

    private static async Task<Guid> SeedRowAsync(
        Seeded seeded, AlertRuleChannelSnapshot channel, string status = "pending", DateTime? createdAt = null)
    {
        await using var db = seeded.Context();
        var row = new AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = seeded.Tenant,
            AlertInstanceId = seeded.Instance,
            AlertRuleChannelId = channel.Id,
            ChannelType = channel.ChannelType,
            Destination = channel.Destination,
            Payload = "{}",
            Status = status,
            CreatedAt = createdAt ?? DateTime.UtcNow.AddMinutes(-1),
        };
        db.AlertDeliveries.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task<Dictionary<Guid, AlertDeliveryEntity>> DeliveriesAsync(Seeded seeded)
    {
        await using var db = seeded.Context();
        return await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.AlertRuleChannelId != null)
            .ToDictionaryAsync(d => d.AlertRuleChannelId!.Value);
    }

    private async Task<AlertRuleChannelSnapshot> MutedInAppAsync(Seeded seeded)
    {
        var muter = await MuteAsync(seeded);
        var muted = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), _rule, ChannelType.InApp, muter.ToString(), null, 0, FromLevel: 0);
        await using var db = seeded.Context();
        db.AlertRuleChannels.Add(new AlertRuleChannelEntity
        {
            Id = muted.Id,
            TenantId = seeded.Tenant,
            AlertRuleId = _rule,
            ChannelType = muted.ChannelType,
            Destination = muted.Destination,
            SortOrder = 5,
            FromLevel = 0,
        });
        await db.SaveChangesAsync();
        return muted;
    }

    /// <summary>
    /// The rule's channels after one save removed them all and a second added
    /// <paramref name="channels"/>, so each has a new id and is known only by its type and destination.
    /// </summary>
    private async Task<IReadOnlyList<AlertRuleChannelSnapshot>> ResaveAsync(
        Seeded seeded, params AlertRuleChannelSnapshot[] channels)
    {
        await SaveChannelsAsync(seeded);
        return await SaveChannelsAsync(seeded, channels);
    }

    private async Task<IReadOnlyList<AlertRuleChannelSnapshot>> SaveChannelsAsync(
        Seeded seeded, params AlertRuleChannelSnapshot[] channels)
    {
        var repository = new AlertRuleRepository(new SuppliedContextFactory(seeded.Context), TimeProvider.System);
        (await repository.ReplaceChannelsAsync(
            _rule,
            [.. channels.Select(c => new AlertRuleChannelWrite(
                c.ChannelType, c.Destination, null, null, null, FromLevel: c.FromLevel))],
            kept: null,
            CancellationToken.None)).Should().BeTrue();
        await using var db = seeded.Context();
        return [.. (await db.AlertRuleChannels.AsNoTracking().Where(c => c.AlertRuleId == _rule).ToListAsync())
            .OrderBy(c => c.SortOrder)
            .Select(c => new AlertRuleChannelSnapshot(
                c.Id, _rule, c.ChannelType, c.Destination, null, c.SortOrder, FromLevel: c.FromLevel))];
    }

    private static async Task<List<AlertDeliveryEntity>> AllRowsAsync(Seeded seeded)
    {
        await using var db = seeded.Context();
        return await db.AlertDeliveries.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task A_resend_after_level_0_became_reachable_again_fails_the_pending_row_it_no_longer_owes()
    {
        var levelZero = Webhook(0);
        var levelOne = Webhook(1);
        var seeded = await SeedAsync([levelZero, levelOne]);
        await SeedRowAsync(seeded, levelZero);
        await SeedRowAsync(seeded, levelOne);

        await Service(seeded).DispatchAsync(seeded.Instance, [levelZero, levelOne], Payload(seeded), CancellationToken.None);

        var rows = await DeliveriesAsync(seeded);
        rows[levelZero.Id].Status.Should().Be("delivered");
        rows[levelOne.Id].Status.Should().Be("failed");
        rows[levelOne.Id].LastError.Should().Be("Level 0 became reachable again");
    }

    [Fact]
    public async Task A_resend_whose_owed_rows_all_settled_still_fails_a_pending_row_it_no_longer_owes()
    {
        var levelZero = Webhook(0);
        var levelOne = Webhook(1);
        var seeded = await SeedAsync([levelZero, levelOne]);
        await SeedRowAsync(seeded, levelZero, status: "delivered");
        await SeedRowAsync(seeded, levelOne);

        await Service(seeded).DispatchAsync(seeded.Instance, [levelZero, levelOne], Payload(seeded), CancellationToken.None);

        (await DeliveriesAsync(seeded))[levelOne.Id].Status.Should().Be("failed");
        _webhook.CapturedBody.Should().BeNull("nothing was owed");
    }

    [Fact]
    public async Task A_resend_leaves_a_pending_row_of_a_channel_it_still_owes()
    {
        var stopped = Webhook(0, stopsAt: Ended);
        var levelOne = Webhook(1);
        var seeded = await SeedAsync([stopped, levelOne]);
        await SeedRowAsync(seeded, stopped);
        await SeedRowAsync(seeded, levelOne);

        await Service(seeded).DispatchAsync(seeded.Instance, [stopped, levelOne], Payload(seeded), CancellationToken.None);

        var rows = await DeliveriesAsync(seeded);
        rows[levelOne.Id].Status.Should().Be("delivered");
        rows[levelOne.Id].LastError.Should().BeNull();
    }

    [Fact]
    public async Task A_resend_does_not_send_again_to_a_channel_whose_send_failed()
    {
        var failed = Webhook(fromLevel: 0);
        var owed = OtherWebhook(fromLevel: 0);
        var seeded = await SeedAsync([failed, owed]);
        var failedRow = await SeedRowAsync(seeded, failed, "failed");
        await SeedRowAsync(seeded, owed);

        await Service(seeded).DispatchAsync(seeded.Instance, [failed, owed], Payload(seeded), CancellationToken.None);

        var rows = await DeliveriesAsync(seeded);
        rows.Should().HaveCount(2);
        (rows[failed.Id].Id, rows[failed.Id].Status).Should().Be((failedRow, "failed"));
        rows[owed.Id].Status.Should().Be("delivered");
    }

    /// <summary>The bot reads the stored payload to send the alert again as a template, and a fallback carries it.</summary>
    [Fact]
    public async Task A_resend_stores_the_payload_it_sends_on_the_row_it_uses_again()
    {
        var channel = Webhook(fromLevel: 0);
        var seeded = await SeedAsync([channel]);
        var row = await SeedRowAsync(seeded, channel);

        await Service(seeded).DispatchAsync(
            seeded.Instance, [channel], Payload(seeded) with { GlucoseValue = 48 }, CancellationToken.None);

        var stored = (await DeliveriesAsync(seeded))[channel.Id];
        stored.Id.Should().Be(row);
        System.Text.Json.JsonSerializer.Deserialize<AlertPayload>(stored.Payload)!.GlucoseValue.Should().Be(48);
    }

    [Fact]
    public async Task A_resend_of_a_repeat_at_level_1_names_level_1_on_the_row_above_it()
    {
        var levelOne = Webhook(1);
        var levelTwo = Webhook(2);
        var seeded = await SeedAsync([levelOne, levelTwo], renotifiedAt: DateTime.UtcNow.AddMinutes(-5), renotifyLevel: 1);
        await SeedRowAsync(seeded, levelOne);
        await SeedRowAsync(seeded, levelTwo);

        await Service(seeded).DispatchAsync(seeded.Instance, [levelOne, levelTwo], Payload(seeded), CancellationToken.None);

        var rows = await DeliveriesAsync(seeded);
        rows[levelOne.Id].Status.Should().Be("delivered");
        rows[levelTwo.Id].Status.Should().Be("failed");
        rows[levelTwo.Id].LastError.Should().Be("Level 1 became reachable again");
    }

    [Fact]
    public async Task A_resend_leaves_a_pending_row_written_before_the_latest_send_started()
    {
        var levelZero = Webhook(0);
        var levelOne = Webhook(1);
        var seeded = await SeedAsync([levelZero, levelOne], renotifiedAt: DateTime.UtcNow.AddMinutes(-5));
        var earlier = await SeedRowAsync(seeded, levelOne, createdAt: DateTime.UtcNow.AddMinutes(-20));

        await Service(seeded).DispatchAsync(seeded.Instance, [levelZero, levelOne], Payload(seeded), CancellationToken.None);

        await using var db = seeded.Context();
        var row = await db.AlertDeliveries.AsNoTracking().SingleAsync(d => d.Id == earlier);
        row.Status.Should().Be("pending", "it belongs to a send before the latest one");
        row.LastError.Should().BeNull();
        _webhook.CapturedBody.Should().NotBeNull("the latest send still owes level 0");
    }

    [Fact]
    public async Task A_report_of_the_send_that_lands_before_the_resend_settles_the_row_is_kept()
    {
        var levelZero = Webhook(0);
        var levelOne = Webhook(1);
        var levelTwo = InApp(2);
        var seeded = await SeedAsync([levelZero, levelOne, levelTwo]);
        var handedOff = await SeedRowAsync(seeded, levelOne);
        _members
            .Setup(m => m.ListLivePeopleAsync(seeded.Tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, DateTime _, CancellationToken ct) =>
            {
                await Service(seeded).MarkDeliveredAsync(handedOff, "message-1", null, ct);
                return (IReadOnlyList<TenantMemberRecord>)[];
            });

        await Service(seeded).DispatchAsync(
            seeded.Instance, [levelZero, levelOne, levelTwo], Payload(seeded), CancellationToken.None);

        var row = (await DeliveriesAsync(seeded))[levelOne.Id];
        row.Status.Should().Be("delivered");
        row.LastError.Should().BeNull();
        row.PlatformMessageId.Should().Be("message-1");
    }

    private static async Task<Guid> MuteAsync(Seeded seeded, Guid? subject = null)
    {
        var muter = subject ?? Guid.CreateVersion7();
        await using var db = seeded.Context();
        db.Subjects.Add(new SubjectEntity { Id = muter, Name = "Member" });
        db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = seeded.Tenant,
            SubjectId = muter,
            AlertExcursionId = seeded.Excursion,
        });
        await db.SaveChangesAsync();
        return muter;
    }

    private static async Task UnmuteAsync(Seeded seeded)
    {
        await using var db = seeded.Context();
        await db.AlertExcursionMutes.ExecuteDeleteAsync();
    }

    private static async Task RemoveChannelAsync(Seeded seeded, AlertRuleChannelSnapshot channel)
    {
        await using var db = seeded.Context();
        await db.AlertRuleChannels.Where(c => c.Id == channel.Id).ExecuteDeleteAsync();
    }

    private static async Task<AlertDeliveryEntity> RowAsync(Seeded seeded, Guid id)
    {
        await using var db = seeded.Context();
        return await db.AlertDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    [Fact]
    public async Task A_resend_settles_the_pending_row_of_a_channel_removed_from_the_rule_and_still_sends_an_owed_one()
    {
        var kept = Webhook(0);
        var removed = OtherWebhook(0);
        var seeded = await SeedAsync([kept, removed]);
        var removedRow = await SeedRowAsync(seeded, removed);
        await SeedRowAsync(seeded, kept);
        await RemoveChannelAsync(seeded, removed);

        await Service(seeded).DispatchAsync(seeded.Instance, [kept], Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, removedRow);
        row.Status.Should().Be("failed");
        row.LastError.Should().Be("The channel was removed from the rule");
        row.AlertRuleChannelId.Should().BeNull();
        (await DeliveriesAsync(seeded))[kept.Id].Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_resend_settles_the_pending_row_of_a_muted_channel_and_still_sends_an_owed_one()
    {
        var webhook = Webhook(0);
        var seeded = await SeedAsync([webhook]);
        var muted = await MutedInAppAsync(seeded);
        var mutedRow = await SeedRowAsync(seeded, muted);
        await SeedRowAsync(seeded, webhook);

        await Service(seeded).DispatchAsync(seeded.Instance, [webhook, muted], Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, mutedRow);
        row.Status.Should().Be("failed");
        row.LastError.Should().Be("The channel was muted");
        (await DeliveriesAsync(seeded))[webhook.Id].Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_resend_leaves_a_removed_or_muted_channels_row_that_is_not_pending()
    {
        var kept = Webhook(0);
        var removed = OtherWebhook(0);
        var seeded = await SeedAsync([kept, removed]);
        var muted = await MutedInAppAsync(seeded);
        var removedRow = await SeedRowAsync(seeded, removed, status: "delivered");
        var mutedRow = await SeedRowAsync(seeded, muted, status: "failed");
        await SeedRowAsync(seeded, kept);
        await RemoveChannelAsync(seeded, removed);

        await Service(seeded).DispatchAsync(seeded.Instance, [kept, muted], Payload(seeded), CancellationToken.None);

        var delivered = await RowAsync(seeded, removedRow);
        (delivered.Status, delivered.LastError).Should().Be(("delivered", null));
        var failed = await RowAsync(seeded, mutedRow);
        (failed.Status, failed.LastError).Should().Be(("failed", null));
    }

    [Fact]
    public async Task An_unmute_does_not_revive_a_row_a_resend_settled_as_muted()
    {
        var webhook = Webhook(0);
        var seeded = await SeedAsync([webhook]);
        var muted = await MutedInAppAsync(seeded);
        var mutedRow = await SeedRowAsync(seeded, muted);
        await SeedRowAsync(seeded, webhook);
        var service = Service(seeded);
        await service.DispatchAsync(seeded.Instance, [webhook, muted], Payload(seeded), CancellationToken.None);

        await UnmuteAsync(seeded);
        await service.DispatchAsync(seeded.Instance, [webhook, muted], Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, mutedRow);
        (row.Status, row.LastError).Should().Be(("failed", "The channel was muted"));
        await using var check = seeded.Context();
        (await check.AlertDeliveries.CountAsync(d => d.AlertRuleChannelId == muted.Id)).Should().Be(1);
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_reuses_the_pending_row_of_a_re_saved_channel()
    {
        var webhook = Webhook(0);
        var seeded = await SeedAsync([webhook]);
        var pending = await SeedRowAsync(seeded, webhook);
        var current = await ResaveAsync(seeded, webhook);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var rows = await AllRowsAsync(seeded);
        var row = rows.Should().ContainSingle("the re-saved channel is the same channel").Subject;
        (row.Id, row.AlertRuleChannelId, row.Status, row.LastError).Should().Be((pending, current[0].Id, "delivered", null));
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_does_not_send_again_to_a_re_saved_channel_it_delivered()
    {
        var webhook = Webhook(0);
        var seeded = await SeedAsync([webhook]);
        var delivered = await SeedRowAsync(seeded, webhook, status: "delivered");
        var current = await ResaveAsync(seeded, webhook);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        _webhook.CapturedBody.Should().BeNull("the channel was already sent to");
        (await AllRowsAsync(seeded)).Should().ContainSingle().Which.Id.Should().Be(delivered);
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_settles_a_row_whose_channel_the_save_dropped_and_keeps_the_re_saved_one()
    {
        var kept = Webhook(0);
        var dropped = OtherWebhook(0);
        var seeded = await SeedAsync([kept, dropped]);
        var droppedRow = await SeedRowAsync(seeded, dropped);
        var keptRow = await SeedRowAsync(seeded, kept);
        var current = await ResaveAsync(seeded, kept);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var removed = await RowAsync(seeded, droppedRow);
        (removed.Status, removed.LastError).Should().Be(("failed", "The channel was removed from the rule"));
        var reused = await RowAsync(seeded, keptRow);
        (reused.Status, reused.AlertRuleChannelId).Should().Be(("delivered", current[0].Id));
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_settles_the_row_of_a_re_saved_muted_channel_as_muted()
    {
        var webhook = Webhook(0);
        var seeded = await SeedAsync([webhook]);
        var muted = await MutedInAppAsync(seeded);
        var mutedRow = await SeedRowAsync(seeded, muted);
        var current = await ResaveAsync(seeded, webhook, muted);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, mutedRow);
        (row.Status, row.LastError).Should().Be(("failed", "The channel was muted"));
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_settles_the_row_of_a_re_saved_channel_above_the_level_as_no_longer_owed()
    {
        var levelZero = Webhook(0);
        var levelOne = OtherWebhook(1);
        var seeded = await SeedAsync([levelZero, levelOne]);
        var aboveRow = await SeedRowAsync(seeded, levelOne);
        var current = await ResaveAsync(seeded, levelZero, levelOne);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, aboveRow);
        (row.Status, row.LastError).Should().Be(("failed", "Level 0 became reachable again"));
    }

    [Fact]
    public async Task A_resend_settles_the_row_of_a_channel_missing_from_the_callers_list_though_its_id_is_still_stored()
    {
        var kept = Webhook(0);
        var missing = OtherWebhook(0);
        var seeded = await SeedAsync([kept, missing]);
        var missingRow = await SeedRowAsync(seeded, missing);
        await SeedRowAsync(seeded, kept);

        await Service(seeded).DispatchAsync(seeded.Instance, [kept], Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, missingRow);
        (row.Status, row.LastError).Should().Be(("failed", "The channel was removed from the rule"));
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_sends_once_for_channels_that_share_a_type_and_destination()
    {
        var first = Webhook(0);
        var second = Webhook(0);
        var seeded = await SeedAsync([first, second]);
        var pending = await SeedRowAsync(seeded, first);
        var current = await ResaveAsync(seeded, first, second);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var row = (await AllRowsAsync(seeded)).Should().ContainSingle("both channels reach one place").Subject;
        (row.Id, row.AlertRuleChannelId, row.Status, row.LastError).Should().Be((pending, current[0].Id, "delivered", null));
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_does_not_send_for_channels_that_share_a_type_and_destination_with_a_delivered_row()
    {
        var first = Webhook(0);
        var second = Webhook(0);
        var seeded = await SeedAsync([first, second]);
        var delivered = await SeedRowAsync(seeded, first, status: "delivered");
        var current = await ResaveAsync(seeded, first, second);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        _webhook.CapturedBody.Should().BeNull("the place was already sent to");
        (await AllRowsAsync(seeded)).Should().ContainSingle().Which.Id.Should().Be(delivered);
    }

    [Fact]
    public async Task A_resend_after_a_save_that_keeps_the_channels_sends_each_pending_row_of_its_own_channel()
    {
        var first = Webhook(0);
        var second = Webhook(0);
        var seeded = await SeedAsync([first, second]);
        var delivered = await SeedRowAsync(seeded, first, status: "delivered");
        var pending = await SeedRowAsync(seeded, second);
        var current = await SaveChannelsAsync(seeded, first, second);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        (await AllRowsAsync(seeded)).Select(r => (r.Id, r.AlertRuleChannelId, r.Status)).Should().BeEquivalentTo(
            [(delivered, (Guid?)first.Id, "delivered"), (pending, (Guid?)second.Id, "delivered")]);
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_keeps_a_shared_row_while_one_of_its_channels_is_still_owed()
    {
        var levelZero = Webhook(0);
        var levelOne = Webhook(1);
        var seeded = await SeedAsync([levelZero, levelOne]);
        var pending = await SeedRowAsync(seeded, levelZero);
        var current = await ResaveAsync(seeded, levelZero, levelOne);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var row = (await AllRowsAsync(seeded)).Should().ContainSingle().Subject;
        (row.Id, row.Status, row.LastError).Should().Be((pending, "delivered", null));
    }

    [Fact]
    public async Task A_resend_settles_a_shared_row_as_muted_when_its_channels_are_one_above_the_level_and_one_muted()
    {
        var subject = Guid.CreateVersion7();
        var above = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), _rule, ChannelType.InApp, subject.ToString(), null, 0, FromLevel: 1);
        var mutedAtLevel = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), _rule, ChannelType.InApp, subject.ToString(), null, 1, FromLevel: 0);
        var seeded = await SeedAsync([above, mutedAtLevel]);
        await MuteAsync(seeded, subject);
        var pending = await SeedRowAsync(seeded, above);
        var current = await ResaveAsync(seeded, above, mutedAtLevel);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, pending);
        (row.Status, row.LastError).Should().Be(("failed", "The channel was muted"));
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_settles_the_pending_sibling_of_a_delivered_row_of_the_same_key()
    {
        var first = Webhook(0);
        var second = Webhook(0);
        var seeded = await SeedAsync([first, second]);
        await SeedRowAsync(seeded, first, status: "delivered");
        var pending = await SeedRowAsync(seeded, second);
        var current = await ResaveAsync(seeded, first, second);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, pending);
        (row.Status, row.LastError).Should().Be(("failed", "Level 0 became reachable again"));
        _webhook.CapturedBody.Should().BeNull("a delivered row of the key means nothing is owed");
    }

    [Fact]
    public async Task A_resend_after_a_rule_save_settles_the_row_of_a_duplicate_channel_the_save_dropped_as_removed()
    {
        var first = Webhook(0);
        var second = Webhook(0);
        var seeded = await SeedAsync([first, second]);
        var firstRow = await SeedRowAsync(seeded, first, createdAt: DateTime.UtcNow.AddMinutes(-2));
        var secondRow = await SeedRowAsync(seeded, second, createdAt: DateTime.UtcNow.AddMinutes(-1));
        var current = await ResaveAsync(seeded, first);

        await Service(seeded).DispatchAsync(seeded.Instance, current, Payload(seeded), CancellationToken.None);

        var reused = await RowAsync(seeded, firstRow);
        (reused.Status, reused.AlertRuleChannelId).Should().Be(("delivered", current[0].Id));
        var dropped = await RowAsync(seeded, secondRow);
        (dropped.Status, dropped.LastError).Should().Be(("failed", "The channel was removed from the rule"));
    }

    [Fact]
    public async Task A_resend_leaves_the_pending_rows_of_another_alert_of_the_rule()
    {
        var levelZero = Webhook(0);
        var levelOne = Webhook(1);
        var seeded = await SeedAsync([levelZero, levelOne]);
        var other = seeded with { Instance = Guid.CreateVersion7(), Excursion = Guid.CreateVersion7() };
        await using (var db = seeded.Context())
        {
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = other.Excursion,
                TenantId = other.Tenant,
                AlertRuleId = _rule,
                StartedAt = DateTime.UtcNow.AddMinutes(-20),
            });
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = other.Instance,
                TenantId = other.Tenant,
                AlertExcursionId = other.Excursion,
                TriggeredAt = DateTime.UtcNow.AddMinutes(-20),
            });
            await db.SaveChangesAsync();
        }
        var othersRow = await SeedRowAsync(other, levelOne);
        await SeedRowAsync(seeded, levelZero);
        var unowed = await SeedRowAsync(seeded, levelOne);

        await Service(seeded).DispatchAsync(seeded.Instance, [levelZero, levelOne], Payload(seeded), CancellationToken.None);

        (await RowAsync(seeded, unowed)).Status.Should().Be("failed");
        var kept = await RowAsync(seeded, othersRow);
        (kept.Status, kept.LastError).Should().Be(("pending", null));
    }

    /// <summary>A row settled here would keep a later report of its send from being recorded.</summary>
    [Fact]
    public async Task A_resend_leaves_the_row_of_a_chat_channel_it_sends_again_pending_until_the_bot_reports()
    {
        var chat = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), _rule, ChannelType.DiscordChannel, "1234567890123456789", null, 0);
        var seeded = await SeedAsync([chat]);
        var pending = await SeedRowAsync(seeded, chat);
        var service = Service(seeded);

        await service.DispatchAsync(seeded.Instance, [chat], Payload(seeded), CancellationToken.None);

        var row = await RowAsync(seeded, pending);
        (row.Status, row.LastError).Should().Be(("pending", null));
        await service.MarkFailedAsync(pending, "Cannot send to this channel", ChatSendFailure.Refused, CancellationToken.None);
        (await RowAsync(seeded, pending)).LastError.Should().Be("Cannot send to this channel");
    }
}
