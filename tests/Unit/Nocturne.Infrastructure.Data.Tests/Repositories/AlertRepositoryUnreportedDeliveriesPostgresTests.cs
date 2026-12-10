using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="AlertRepository.FailUnreportedDeliveriesAsync"/> fails only the pending deliveries of
/// the named channel types that are older than the cutoff, in one set-based update. On PostgreSQL
/// under the runtime role and Row Level Security, since it rests on <c>ExecuteUpdate</c>.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRepositoryUnreportedDeliveriesPostgresTests(AlertRepositoryUnreportedDeliveriesPostgresTests.Database database)
    : IClassFixture<AlertRepositoryUnreportedDeliveriesPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 12, 8, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = Now.AddMinutes(-5);
    private static readonly ChannelType[] Chat = [ChannelType.DiscordDm, ChannelType.WhatsAppDm];
    private const string Error = "The chat bot did not report back within 5 minutes; the alert may not have been posted.";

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
        Guid tenant, ChannelType type, string status, TimeSpan age, Guid? instance = null)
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
        db.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = id,
            TenantId = tenant,
            AlertInstanceId = instance.Value,
            ChannelType = type,
            Destination = "dest",
            Payload = "{}",
            Status = status,
            CreatedAt = Now - age,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<AlertDeliveryEntity> ReadAsync(Guid tenant, Guid id)
    {
        await using var db = Context(tenant);
        return await db.AlertDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    [Fact]
    public async Task A_chat_delivery_pending_past_the_bound_fails_with_the_error()
    {
        var tenant = await SeedTenantAsync();
        var old = await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, "pending", TimeSpan.FromMinutes(6));

        (await Repository(tenant).FailUnreportedDeliveriesAsync(Chat, Cutoff, Error, CancellationToken.None)).Should().Be(1);

        var row = await ReadAsync(tenant, old);
        (row.Status, row.LastError, row.RetryCount).Should().Be(("failed", Error, 1));
    }

    [Fact]
    public async Task A_chat_delivery_pending_inside_the_bound_stays_pending()
    {
        var tenant = await SeedTenantAsync();
        var recent = await SeedDeliveryAsync(tenant, ChannelType.WhatsAppDm, "pending", TimeSpan.FromMinutes(4));

        (await Repository(tenant).FailUnreportedDeliveriesAsync(Chat, Cutoff, Error, CancellationToken.None)).Should().Be(0);

        var row = await ReadAsync(tenant, recent);
        (row.Status, row.LastError).Should().Be(("pending", null));
    }

    [Fact]
    public async Task A_chat_delivery_created_exactly_at_the_cutoff_stays_pending()
    {
        var tenant = await SeedTenantAsync();
        var edge = await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, "pending", TimeSpan.FromMinutes(5));

        (await Repository(tenant).FailUnreportedDeliveriesAsync(Chat, Cutoff, Error, CancellationToken.None)).Should().Be(0);

        (await ReadAsync(tenant, edge)).Status.Should().Be("pending");
    }

    [Fact]
    public async Task A_pending_delivery_of_another_channel_type_is_untouched()
    {
        var tenant = await SeedTenantAsync();
        var webhook = await SeedDeliveryAsync(tenant, ChannelType.Webhook, "pending", TimeSpan.FromMinutes(30));

        (await Repository(tenant).FailUnreportedDeliveriesAsync(Chat, Cutoff, Error, CancellationToken.None)).Should().Be(0);

        (await ReadAsync(tenant, webhook)).Status.Should().Be("pending");
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("failed")]
    [InlineData("expired")]
    public async Task A_chat_delivery_that_already_settled_is_untouched(string status)
    {
        var tenant = await SeedTenantAsync();
        var settled = await SeedDeliveryAsync(tenant, ChannelType.DiscordDm, status, TimeSpan.FromMinutes(30));

        (await Repository(tenant).FailUnreportedDeliveriesAsync(Chat, Cutoff, Error, CancellationToken.None)).Should().Be(0);

        var row = await ReadAsync(tenant, settled);
        (row.Status, row.LastError, row.RetryCount).Should().Be((status, null, 0));
    }

    [Fact]
    public async Task Another_tenants_pending_chat_delivery_is_untouched()
    {
        var mine = await SeedTenantAsync();
        var theirs = await SeedTenantAsync();
        var other = await SeedDeliveryAsync(theirs, ChannelType.DiscordDm, "pending", TimeSpan.FromMinutes(30));

        (await Repository(mine).FailUnreportedDeliveriesAsync(Chat, Cutoff, Error, CancellationToken.None)).Should().Be(0);

        (await ReadAsync(theirs, other)).Status.Should().Be("pending");
    }
}
