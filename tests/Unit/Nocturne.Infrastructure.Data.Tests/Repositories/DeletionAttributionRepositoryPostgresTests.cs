using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="DeletionAttributionRepository"/> on PostgreSQL under the runtime role: each person clause
/// of the audit log alone, an audit row that misses its clause, and the horizon.
/// </summary>
[Trait("Category", "Integration")]
public class DeletionAttributionRepositoryPostgresTests(DeletionAttributionRepositoryPostgresTests.Database database)
    : IClassFixture<DeletionAttributionRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("deletion_attribution");

    private static readonly DateTime Horizon = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private DeletionAttributionRepository Attribution(Guid tenant) =>
        new(new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant)));

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"attribution-{tenant:N}", "deletion-attribution-test");
        return tenant;
    }

    private async Task ExecuteAsync(Guid tenant, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT set_config('app.current_tenant_id', @tenant, false); {sql}", conn);
        command.Parameters.AddWithValue("tenant", tenant.ToString());
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> BasalAsync(Guid tenant, DateTime? deletedAt, bool byUser = false, string? source = null)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(tenant,
            """
            INSERT INTO temp_basals (id, tenant_id, origin, start_timestamp, deleted_at, deleted_by_user, data_source)
            VALUES (@id, @tenant::uuid, 'Backfill', @start, @deletedAt, @byUser, @source)
            """,
            ("id", id), ("start", Horizon.AddHours(-6)), ("deletedAt", (object?)deletedAt ?? DBNull.Value), ("byUser", byUser),
            ("source", (object?)source ?? DBNull.Value));
        return id;
    }

    private Task AuditAsync(Guid tenant, string entityType, string action, Guid? entityId, DateTime at) =>
        ExecuteAsync(tenant,
            """
            INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, actor_name, created_at)
            VALUES (gen_random_uuid(), @tenant::uuid, @type, @entityId, @action, 'Person', @at)
            """,
            ("type", entityType), ("action", action), ("entityId", (object?)entityId ?? DBNull.Value), ("at", at));

    [Fact]
    public async Task Each_person_clause_alone_marks_a_delete_and_an_audit_row_that_misses_its_clause_does_not()
    {
        var tenant = await SeedTenantAsync();
        var day = Horizon.AddDays(1);
        var released = await BasalAsync(tenant, day);
        var flagged = await BasalAsync(tenant, day.AddDays(1), byUser: true);
        var named = await BasalAsync(tenant, day.AddDays(1));
        var namedForAnotherType = await BasalAsync(tenant, day.AddDays(1));
        var bulkMissed = await BasalAsync(tenant, day.AddDays(2));
        var bulk = await BasalAsync(tenant, day.AddDays(3), source: "a-connector");
        var live = await BasalAsync(tenant, deletedAt: null);
        await AuditAsync(tenant, "TempBasal", "allow_reimport", null, day.AddHours(1));
        await AuditAsync(tenant, "TempBasal", "delete", named, day.AddDays(1));
        await AuditAsync(tenant, "Bolus", "delete", namedForAnotherType, day.AddDays(1));
        await AuditAsync(tenant, "TempBasal", "bulk_delete", null, day.AddDays(2).AddMinutes(-2));
        await AuditAsync(tenant, "TempBasal", "bulk_delete", null, day.AddDays(3).AddSeconds(30));

        var found = await Attribution(tenant).AttributeAsync(
            "temp_basals", "start_timestamp",
            [released, flagged, named, namedForAnotherType, bulkMissed, bulk, live], Horizon, CancellationToken.None);

        found.Should().NotContainKey(live);
        found.ToDictionary(pair => pair.Key, pair => pair.Value.Actor).Should().Equal(new Dictionary<Guid, DeletionActor>
        {
            [released] = DeletionActor.Person,
            [flagged] = DeletionActor.Person,
            [named] = DeletionActor.Person,
            [namedForAnotherType] = DeletionActor.System,
            [bulkMissed] = DeletionActor.System,
            [bulk] = DeletionActor.Person,
        });
        found[bulk].Should().Be(new DeletedRow(DeletionActor.Person, Horizon.AddHours(-6), day.AddDays(3), "a-connector"));
        found[named].Source.Should().BeNull();
    }

    [Theory]
    [InlineData("Timestamp", true)]
    [InlineData("Carbs,Timestamp", true)]
    [InlineData("Carbs", false)]
    [InlineData(null, false)]
    public async Task A_time_a_person_set_is_told_apart(string? editedFields, bool byPerson)
    {
        var tenant = await SeedTenantAsync();
        var id = Guid.CreateVersion7();
        await ExecuteAsync(tenant,
            """
            INSERT INTO carb_intakes (id, tenant_id, carbs, "timestamp", deleted_at, edited_fields)
            VALUES (@id, @tenant::uuid, 1, @at, @at, @edited)
            """,
            ("id", id), ("at", Horizon.AddDays(1)), ("edited", (object?)editedFields ?? DBNull.Value));

        var found = await Attribution(tenant).AttributeAsync("carb_intakes", "timestamp", [id], Horizon, CancellationToken.None);

        found[id].TimeByPerson.Should().Be(byPerson);
    }

    /// <summary>Each deletes through the helper, whose summary row is written beside the delete it describes.</summary>
    [Fact]
    public async Task A_bulk_delete_is_a_persons_or_the_systems_by_the_actor_its_summary_names()
    {
        IAuditContext?[] systems = [null, new TestAuditActor { IsSystem = true }, SystemAuditContext.ForService("test")];
        foreach (var system in systems)
            (await DeletedByAsync(system)).Should().Be(DeletionActor.System);

        (await DeletedByAsync(new TestAuditActor { SubjectName = "tester", AuthType = "SessionCookie" })).Should().Be(DeletionActor.Person);

        async Task<DeletionActor> DeletedByAsync(IAuditContext? actor)
        {
            var tenant = await SeedTenantAsync();
            var id = await BasalAsync(tenant, deletedAt: null);
            await using (var context = TestContexts.Context(database.AppConnectionString, tenant))
                (await context.AuditedSoftDeleteAsync(context.TempBasals.Where(t => t.Id == id), actor, "test")).Should().Be(1);
            await ExecuteAsync(tenant, "UPDATE temp_basals SET deleted_by_user = false WHERE id = @id", ("id", id));

            var found = await Attribution(tenant).AttributeAsync("temp_basals", "start_timestamp", [id], null, CancellationToken.None);
            return found[id].Actor;
        }
    }

    [Fact]
    public async Task An_allow_reimport_recorded_before_a_delete_does_not_cover_it()
    {
        var tenant = await SeedTenantAsync();
        var deleted = await BasalAsync(tenant, Horizon.AddDays(1));
        await AuditAsync(tenant, "TempBasal", "allow_reimport", null, Horizon.AddDays(1).AddMinutes(-2));

        var found = await Attribution(tenant).AttributeAsync(
            "temp_basals", "start_timestamp", [deleted], Horizon, CancellationToken.None);

        found[deleted].Actor.Should().Be(DeletionActor.System);
    }

    [Fact]
    public async Task A_delete_without_a_person_row_is_unknown_before_the_horizon_and_a_minute_after_it()
    {
        var tenant = await SeedTenantAsync();
        var before = await BasalAsync(tenant, Horizon.AddDays(-1));
        var atTheEdge = await BasalAsync(tenant, Horizon.AddSeconds(30));
        var after = await BasalAsync(tenant, Horizon.AddMinutes(2));
        var attribution = Attribution(tenant);

        var withHorizon = await attribution.AttributeAsync(
            "temp_basals", "start_timestamp", [before, atTheEdge, after], Horizon, CancellationToken.None);
        var withoutHorizon = await attribution.AttributeAsync(
            "temp_basals", "start_timestamp", [before, atTheEdge, after], null, CancellationToken.None);

        withHorizon.ToDictionary(pair => pair.Key, pair => pair.Value.Actor).Should().Equal(new Dictionary<Guid, DeletionActor>
        {
            [before] = DeletionActor.Unknown,
            [atTheEdge] = DeletionActor.Unknown,
            [after] = DeletionActor.System,
        });
        withoutHorizon.Values.Should().OnlyContain(row => row.Actor == DeletionActor.System);
    }

    [Fact]
    public async Task Another_tenants_rows_and_no_rows_give_nothing()
    {
        var tenant = await SeedTenantAsync();
        var other = await SeedTenantAsync();
        var theirs = await BasalAsync(other, Horizon.AddDays(1));

        (await Attribution(tenant).AttributeAsync("temp_basals", "start_timestamp", [theirs], null, CancellationToken.None))
            .Should().BeEmpty("row level security hides another tenant's rows");
        (await Attribution(tenant).AttributeAsync("temp_basals", "start_timestamp", [], null, CancellationToken.None))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("tenants", "id", "table", "'tenants' is not a soft-deletable table.")]
    [InlineData("no_such_table", "id", "table", "'no_such_table' is not a soft-deletable table.")]
    [InlineData("temp_basals", "no_such_column", "timeColumn", "'no_such_column' is not a column of 'temp_basals'.")]
    public async Task A_table_that_is_not_soft_deletable_or_a_column_it_lacks_is_refused(
        string table, string column, string parameter, string message)
    {
        var tenant = await SeedTenantAsync();

        var attribute = () => Attribution(tenant).AttributeAsync(table, column, [Guid.NewGuid()], null, CancellationToken.None);

        (await attribute.Should().ThrowAsync<ArgumentException>())
            .Which.Should().Match<ArgumentException>(e => e.ParamName == parameter && e.Message.StartsWith(message));
    }
}
