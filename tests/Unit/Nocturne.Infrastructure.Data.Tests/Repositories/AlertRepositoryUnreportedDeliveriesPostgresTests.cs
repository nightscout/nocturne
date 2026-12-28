using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The chat deliveries a sweep acts on: those with no report since they were handed over, and those whose
/// next try is due. On PostgreSQL under the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRepositoryUnreportedDeliveriesPostgresTests(AlertRepositoryUnreportedDeliveriesPostgresTests.Database database)
    : IClassFixture<AlertRepositoryUnreportedDeliveriesPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 12, 8, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = Now.AddMinutes(-5);
    private static readonly ChannelType[] Chat = [ChannelType.DiscordDm, ChannelType.WhatsAppDm];

    public sealed class Database() : MigratedDatabase("alert_unreported_deliveries");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRepository Repository(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"unreported-{tenant:N}", "alert-unreported-deliveries-test");
        return tenant;
    }

    private async Task<Guid> SeedDeliveryAsync(
        Guid tenant, ChannelType type, string status, TimeSpan age, Guid? instance = null,
        Action<AlertDeliveryEntity>? shape = null, DateTime? hysteresisSince = null)
    {
        await using var db = Context(tenant);
        if (instance is null)
        {
            var rule = Guid.CreateVersion7();
            var excursion = Guid.CreateVersion7();
            instance = Guid.CreateVersion7();
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = rule,
                TenantId = tenant,
                Name = "Low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
                Severity = AlertRuleSeverity.Warning,
                ScopeClass = RuleScopeClass.Low,
                IsEnabled = true,
                CreatedAt = Now.AddHours(-1),
                UpdatedAt = Now.AddHours(-1),
            });
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursion,
                TenantId = tenant,
                AlertRuleId = rule,
                StartedAt = Now.AddHours(-1),
                HysteresisStartedAt = hysteresisSince,
            });
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = instance.Value,
                TenantId = tenant,
                AlertExcursionId = excursion,
                Status = "triggered",
                TriggeredAt = Now.AddHours(-1),
            });
        }

        var id = Guid.CreateVersion7();
        var row = new AlertDeliveryEntity
        {
            Id = id,
            TenantId = tenant,
            AlertInstanceId = instance.Value,
            ChannelType = type,
            Destination = "dest",
            Payload = "{}",
            Status = status,
            CreatedAt = Now - age,
        };
        shape?.Invoke(row);
        db.AlertDeliveries.Add(row);
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task A_chat_delivery_pending_past_the_bound_is_found()
    {
        var tenant = await SeedTenantAsync();
        var old = await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, "pending", TimeSpan.FromMinutes(6));

        (await Repository(tenant).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().Equal(old);
    }

    [Fact]
    public async Task A_chat_delivery_pending_inside_the_bound_is_not_found()
    {
        var tenant = await SeedTenantAsync();
        await SeedDeliveryAsync(tenant, ChannelType.WhatsAppDm, "pending", TimeSpan.FromMinutes(4));

        (await Repository(tenant).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_chat_delivery_created_exactly_at_the_cutoff_is_not_found()
    {
        var tenant = await SeedTenantAsync();
        await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, "pending", TimeSpan.FromMinutes(5));

        (await Repository(tenant).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pending_delivery_of_another_channel_type_is_not_found()
    {
        var tenant = await SeedTenantAsync();
        await SeedDeliveryAsync(tenant, ChannelType.Webhook, "pending", TimeSpan.FromMinutes(30));

        (await Repository(tenant).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("failed")]
    [InlineData("expired")]
    public async Task A_chat_delivery_that_already_settled_is_not_found(string status)
    {
        var tenant = await SeedTenantAsync();
        await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, status, TimeSpan.FromMinutes(30));

        (await Repository(tenant).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Another_tenants_pending_chat_delivery_is_not_found()
    {
        var mine = await SeedTenantAsync();
        var theirs = await SeedTenantAsync();
        await SeedDeliveryAsync(theirs, ChannelType.DiscordDm, "pending", TimeSpan.FromMinutes(30));

        (await Repository(mine).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_delivery_sent_again_inside_the_bound_is_not_found_however_old_its_row_is()
    {
        var tenant = await SeedTenantAsync();
        await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, "pending", TimeSpan.FromHours(1),
            shape: d => d.DispatchedAt = Now.AddMinutes(-1));
        var silent = await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, "pending", TimeSpan.FromHours(1),
            shape: d => d.DispatchedAt = Now.AddMinutes(-6));

        (await Repository(tenant).GetUnreportedDeliveriesAsync(Chat, Cutoff, CancellationToken.None)).Should().Equal(silent);
    }

    [Fact]
    public async Task Only_a_failed_delivery_whose_next_try_is_due_is_sent_again_and_not_while_its_alert_recovers()
    {
        var tenant = await SeedTenantAsync();
        Task<Guid> RetryAsync(string status, DateTime? at, DateTime? recovering = null) => SeedDeliveryAsync(
            tenant, ChannelType.DiscordDm, status, TimeSpan.FromMinutes(10), shape: d => d.RetryAt = at, hysteresisSince: recovering);
        var later = await RetryAsync("failed", Now);
        var first = await RetryAsync("failed", Now.AddSeconds(-1));
        await RetryAsync("failed", Now.AddSeconds(1));
        await RetryAsync("failed", null);
        await RetryAsync("delivered", Now.AddMinutes(-1));
        await RetryAsync("failed", Now.AddMinutes(-1), recovering: Now.AddMinutes(-2));

        var due = await Repository(tenant).GetDueChatRetriesAsync(Now, CancellationToken.None);

        due.Should().Equal(
            new DueChatRetry(first, AlertRuleSeverity.Warning, false, RuleScopeClass.Low),
            new DueChatRetry(later, AlertRuleSeverity.Warning, false, RuleScopeClass.Low));
    }
}
