using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>SoftDeleteEpochActivitySpans</c> on a real PostgreSQL as the migrator over two tenants: one holding an
/// epoch span of each activity category beside spans the migration must keep, the other more epoch spans than one
/// millisecond of history stamps holds. Then it runs it again.
/// </summary>
public class SoftDeleteEpochActivitySpansFixture : IAsyncLifetime
{
    internal const string Previous = "20261221023255_ClearNightscoutSourceOnImportedStateSpans";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116278");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226278");

    internal const int ManyInB = NocturneDbContext.SystemTimestampGroupSize + 1;

    private static readonly DateTime Epoch = DateTime.UnixEpoch;
    private static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Real = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("Exercise", TenantA, "Exercise", Epoch),
        new Seed("Illness", TenantA, "Illness", Epoch),
        new Seed("Travel", TenantA, "Travel", Epoch),
        new Seed("Motion", TenantA, "Motion", Epoch),
        new Seed("RealExercise", TenantA, "Exercise", Real),
        new Seed("ExerciseOneMillisecondAfterTheEpoch", TenantA, "Exercise", Epoch.AddMilliseconds(1)),
        new Seed("AlreadyDeleted", TenantA, "Exercise", Epoch, Deleted: true),
        new Seed("TemporaryTargetAtTheEpoch", TenantA, "TemporaryTarget", Epoch),
        new Seed("ExerciseInB", TenantB, "Exercise", Epoch),
    }.ToDictionary(seed => seed.Name);

    internal static readonly string[] Cleared = ["Exercise", "Illness", "Travel", "Motion", "ExerciseInB"];

    internal static readonly string[] Kept =
        ["RealExercise", "ExerciseOneMillisecondAfterTheEpoch", "AlreadyDeleted", "TemporaryTargetAtTheEpoch"];

    internal string Migrator { get; private set; } = string.Empty;
    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];
    internal List<DateTime> ManyStampsAfterUp { get; private set; } = [];
    internal List<AuditRow> AuditAfterUp { get; } = [];
    internal List<AuditRow> AuditAfterSecondUp { get; } = [];

    internal sealed record Seed(string Name, Guid Tenant, string Category, DateTime Start, bool Deleted = false)
    {
        public Guid Id { get; } = Guid.CreateVersion7();
    }

    internal sealed record Row(DateTime? DeletedAt, bool DeletedByUser, DateTime SysUpdatedAt, DateTime UpdatedAt);

    internal sealed record AuditRow(
        Guid Tenant, string EntityType, Guid? EntityId, string Action, string Changes, Guid? ActorSubjectId,
        string? ActorName, string? AuthType, string? TraceId, string? Endpoint, DateTime CreatedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "soft_delete_epoch_activity_spans");
        Migrator = database.MigratorConnectionString;

        await SeedAsync();
        await ReadAsync(Before);
        await MigrateToAsync(null);
        await ReadAsync(AfterUp);
        ManyStampsAfterUp = await ReadManyStampsAsync();
        await ReadAuditAsync(AuditAfterUp);
        await MigrateToAsync(Previous);
        await MigrateToAsync(null);
        await ReadAsync(AfterSecondUp);
        await ReadAuditAsync(AuditAfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string? target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6278", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6278", "Tenant B");

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            foreach (var seed in Seeds.Values.Where(seed => seed.Tenant == tenant))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO state_spans
                      (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp,
                       deleted_at, deleted_by_user, is_duplicate, created_at, updated_at, sys_updated_at)
                    VALUES (@id, @tenant, @category, 'steps-total', 'nightscout', NULL, @start, NULL,
                            @deletedAt, false, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("start", seed.Start);
                cmd.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await conn.PinTenantAsync(TenantB);
        await using var many = conn.CreateCommand();
        many.CommandText = """
            INSERT INTO state_spans
              (id, tenant_id, category, state, source, start_timestamp, deleted_by_user, is_duplicate,
               created_at, updated_at, sys_updated_at)
            SELECT gen_random_uuid(), @tenant, 'Exercise', 'many', 'nightscout', @start, false, false,
                   @written, @written, @written
            FROM generate_series(1, @count);
            """;
        many.Parameters.AddWithValue("tenant", TenantB);
        many.Parameters.AddWithValue("start", Epoch);
        many.Parameters.AddWithValue("written", Written);
        many.Parameters.AddWithValue("count", ManyInB - 1);
        await many.ExecuteNonQueryAsync();
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, deleted_at, deleted_by_user, sys_updated_at, updated_at FROM state_spans WHERE state <> 'many';";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name] = new Row(
                    reader.IsDBNull(1) ? null : reader.GetDateTime(1),
                    reader.GetBoolean(2),
                    reader.GetDateTime(3),
                    reader.GetDateTime(4));
        }
    }

    private async Task<List<DateTime>> ReadManyStampsAsync()
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        await conn.PinTenantAsync(TenantB);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT sys_updated_at FROM state_spans
            WHERE start_timestamp = '1970-01-01T00:00:00Z' AND deleted_at IS NOT NULL;
            """;
        var stamps = new List<DateTime>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            stamps.Add(reader.GetDateTime(0));
        return stamps;
    }

    private async Task ReadAuditAsync(List<AuditRow> rows)
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT tenant_id, entity_type, entity_id, action, changes::text, actor_subject_id, actor_name,
                       auth_type, correlation_id, endpoint, created_at
                FROM mutation_audit_log;
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(new AuditRow(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetDateTime(10)));
        }
    }
}

/// <inheritdoc cref="SoftDeleteEpochActivitySpansFixture"/>
[Trait("Category", "Integration")]
public class SoftDeleteEpochActivitySpansTests(SoftDeleteEpochActivitySpansFixture fixture)
    : IClassFixture<SoftDeleteEpochActivitySpansFixture>
{
    [Theory]
    [InlineData("Exercise")]
    [InlineData("Illness")]
    [InlineData("Travel")]
    [InlineData("Motion")]
    [InlineData("ExerciseInB")]
    public void A_live_activity_span_at_the_epoch_is_soft_deleted_by_the_system(string name)
    {
        fixture.Before[name].DeletedAt.Should().BeNull();
        var after = fixture.AfterUp[name];
        after.DeletedAt.Should().NotBeNull();
        after.DeletedByUser.Should().BeFalse("a system delete does not block a later import");
        after.SysUpdatedAt.Should().BeOnOrAfter(after.DeletedAt!.Value, "a history client is told of the delete");
        after.UpdatedAt.Should().Be(fixture.Before[name].UpdatedAt);
    }

    [Theory]
    [InlineData("RealExercise")]
    [InlineData("ExerciseOneMillisecondAfterTheEpoch")]
    [InlineData("AlreadyDeleted")]
    [InlineData("TemporaryTargetAtTheEpoch")]
    public void A_span_that_is_not_a_live_activity_at_the_epoch_is_untouched(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void Every_seeded_span_is_read_back()
    {
        fixture.AfterUp.Keys.Should().BeEquivalentTo(SoftDeleteEpochActivitySpansFixture.Seeds.Keys);
    }

    [Fact]
    public void The_history_stamps_hold_a_millisecond_per_group_of_rows()
    {
        var deletedAt = fixture.AfterUp["ExerciseInB"].DeletedAt!.Value;
        var stamps = fixture.ManyStampsAfterUp;

        stamps.Should().HaveCount(SoftDeleteEpochActivitySpansFixture.ManyInB);
        stamps.Count(s => s == deletedAt).Should().Be(NocturneDbContext.SystemTimestampGroupSize);
        stamps.Count(s => s == deletedAt.AddMilliseconds(1)).Should().Be(1);
    }

    [Fact]
    public void Each_tenant_that_had_epoch_spans_gets_one_system_bulk_delete_row_with_the_reason_and_count()
    {
        fixture.AuditAfterUp.Should().HaveCount(2);
        Summary(SoftDeleteEpochActivitySpansFixture.TenantA).Should().Be((4, SoftDeleteEpochActivitySpans.Scope));
        Summary(SoftDeleteEpochActivitySpansFixture.TenantB)
            .Should().Be((SoftDeleteEpochActivitySpansFixture.ManyInB, SoftDeleteEpochActivitySpans.Scope));

        foreach (var row in fixture.AuditAfterUp)
        {
            row.EntityType.Should().Be("StateSpan");
            row.EntityId.Should().BeNull();
            row.Action.Should().Be("bulk_delete");
            row.ActorSubjectId.Should().BeNull();
            row.ActorName.Should().BeNull();
            row.AuthType.Should().Be("system");
            Guid.TryParse(row.TraceId, out var trace).Should().BeTrue();
            trace.Version.Should().Be(7);
            row.Endpoint.Should().Be(SoftDeleteEpochActivitySpans.Endpoint);
            row.CreatedAt.Should().Be(fixture.AfterUp["ExerciseInB"].DeletedAt);
        }
    }

    [Fact]
    public void Running_it_again_changes_nothing_and_writes_no_second_audit_row()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
        fixture.AuditAfterSecondUp.Should().BeEquivalentTo(fixture.AuditAfterUp);
    }

    private (int Count, string Scope) Summary(Guid tenant)
    {
        using var changes = JsonDocument.Parse(fixture.AuditAfterUp.Single(row => row.Tenant == tenant).Changes);
        return (changes.RootElement.GetProperty("count").GetInt32(), changes.RootElement.GetProperty("scope").GetString()!);
    }
}
