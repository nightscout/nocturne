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
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A resend picks the level again, so a pending row of a channel above the level it now sends at is
/// no longer owed and is settled failed, while a report of that row's send that lands first is kept
/// (docs/alerts/engine-semantics.md §6.5.7). On PostgreSQL under the runtime role, since the
/// settling is a conditional update the in-memory store cannot run.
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

    private AlertRuleChannelSnapshot Webhook(int fromLevel, DateTime? stopsAt = null) =>
        new(Guid.CreateVersion7(), _rule, ChannelType.Webhook, WebhookTestHarness.Url, null, fromLevel,
            StopsAt: stopsAt, FromLevel: fromLevel);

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
}
