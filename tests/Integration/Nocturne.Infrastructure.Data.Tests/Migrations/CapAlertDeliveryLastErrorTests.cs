using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>CapAlertDeliveryLastError</c> on a real PostgreSQL as the migrator: a stored error longer than the
/// column is cut to it in every tenant, shorter ones are kept whole, and the column then refuses a longer value.
/// </summary>
public class CapAlertDeliveryLastErrorFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261210105018_AddUISettingsSensorDetectionStepPending";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111115569");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222225569");

    private static readonly int Cap = ColumnLengths.AlertDelivery.LastError;

    private string _migrator = string.Empty;

    internal Dictionary<(Guid Tenant, string Name), string?> ErrorsAfterUp { get; private set; } = [];
    internal bool LongerValueRefused { get; private set; }
    internal long ColumnLengthAfterDown { get; private set; }

    internal static string Long(char c) => new(c, Cap + 700);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "cap_alert_delivery_last_error");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"cap-error-{tenant:N}", "cap-error");
            var instance = await SeedInstanceAsync(tenant);
            await InsertDeliveryAsync(tenant, instance, "long", Long('a'));
            await InsertDeliveryAsync(tenant, instance, "exact", new string('b', Cap));
            await InsertDeliveryAsync(tenant, instance, "short", "a short failure");
            await InsertDeliveryAsync(tenant, instance, "none", null);
        }

        await MigrateToAsync(null);

        foreach (var tenant in new[] { TenantA, TenantB })
            foreach (var name in new[] { "long", "exact", "short", "none" })
                ErrorsAfterUp[(tenant, name)] = await ReadErrorAsync(tenant, name);

        var instanceForRefused = await SeedInstanceAsync(TenantA);
        try
        {
            await InsertDeliveryAsync(TenantA, instanceForRefused, "refused", Long('c'));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.StringDataRightTruncation)
        {
            LongerValueRefused = true;
        }

        await MigrateToAsync(PriorMigration);
        ColumnLengthAfterDown = await NpgsqlTestCommands.ScalarAsync<long>(_migrator,
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'alert_deliveries' AND column_name = 'last_error' AND data_type = 'text' AND table_schema = 'public'");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<Guid> SeedInstanceAsync(Guid tenant)
    {
        var rule = Guid.NewGuid();
        var excursion = Guid.NewGuid();
        var instance = Guid.NewGuid();
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $$"""
            INSERT INTO alert_rules (id, tenant_id, name, condition_type, condition_params, sort_order, severity)
            VALUES ('{{rule}}', '{{tenant}}', 'r', 'threshold', '{"direction":"below","value":70}', 0, 'warning');
            INSERT INTO alert_excursions (id, tenant_id, alert_rule_id, started_at)
            VALUES ('{{excursion}}', '{{tenant}}', '{{rule}}', now());
            INSERT INTO alert_instances (id, tenant_id, alert_excursion_id, triggered_at)
            VALUES ('{{instance}}', '{{tenant}}', '{{excursion}}', now());
            """);
        return instance;
    }

    private Task InsertDeliveryAsync(Guid tenant, Guid instance, string destination, string? error) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, """
            INSERT INTO alert_deliveries (id, tenant_id, alert_instance_id, channel_type, destination, status, last_error)
            VALUES (gen_random_uuid(), @tenant, @instance, 'in_app', @destination, 'failed', @error);
            """,
            ("tenant", tenant), ("instance", instance), ("destination", destination), ("error", (object?)error ?? DBNull.Value));

    private async Task<string?> ReadErrorAsync(Guid tenant, string name)
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await conn.PinTenantAsync(tenant, local: true);
        await using var cmd = new NpgsqlCommand("SELECT last_error FROM alert_deliveries WHERE destination = @name", conn);
        cmd.Parameters.AddWithValue("name", name);
        var value = await cmd.ExecuteScalarAsync();
        return value as string;
    }

    private async Task MigrateToAsync(string? target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class CapAlertDeliveryLastErrorTests(CapAlertDeliveryLastErrorFixture fixture)
    : IClassFixture<CapAlertDeliveryLastErrorFixture>
{
    private static readonly int Cap = ColumnLengths.AlertDelivery.LastError;

    [Fact]
    public void A_stored_error_longer_than_the_column_is_cut_to_it_in_every_tenant()
    {
        foreach (var tenant in new[] { CapAlertDeliveryLastErrorFixture.TenantA, CapAlertDeliveryLastErrorFixture.TenantB })
            fixture.ErrorsAfterUp[(tenant, "long")].Should().Be(new string('a', Cap));
    }

    [Fact]
    public void An_error_that_fits_is_kept_whole()
    {
        foreach (var tenant in new[] { CapAlertDeliveryLastErrorFixture.TenantA, CapAlertDeliveryLastErrorFixture.TenantB })
        {
            fixture.ErrorsAfterUp[(tenant, "exact")].Should().Be(new string('b', Cap));
            fixture.ErrorsAfterUp[(tenant, "short")].Should().Be("a short failure");
            fixture.ErrorsAfterUp[(tenant, "none")].Should().BeNull();
        }
    }

    [Fact]
    public void The_column_refuses_a_longer_value() => fixture.LongerValueRefused.Should().BeTrue();

    [Fact]
    public void Down_returns_the_column_to_text() => fixture.ColumnLengthAfterDown.Should().Be(1);
}
