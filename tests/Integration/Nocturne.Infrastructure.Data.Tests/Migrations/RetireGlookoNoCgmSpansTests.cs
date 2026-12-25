using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RetireGlookoNoCgmSpans</c> on a real PostgreSQL as the migrator: one tenant holds false lost pumps beside
/// spans the migration must keep, alone and in duplicate groups, another holds more false ones than one millisecond of
/// history stamps holds, and a third holds none. Then it runs it again.
/// </summary>
public class RetireGlookoNoCgmSpansFixture : IAsyncLifetime
{
    internal const string Previous = "20261223141102_AddAlertInstanceMetBy";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116742");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226742");
    internal static readonly Guid TenantWithNone = Guid.Parse("c3333333-3333-7333-8333-333333336742");

    internal const int ManyInB = NocturneDbContext.SystemTimestampGroupSize + 1;

    private const string NoCgm = "camaps_no_cgm";
    private const string NoPump = "camaps_no_pump";

    private static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("FalseOpen", NoCgm, Ended: false),
        new Seed("FalseEnded", NoCgm),
        new Seed("FalseMirrored", NoCgm, Source: "nocturne-remote-connector"),
        new Seed("RealLostPump", NoPump, Ended: false),
        new Seed("Bluetooth", "camaps_bt_off", State: "BluetoothOff"),
        new Seed("WithoutMetadata", null, Source: "uploader"),
        new Seed("StateCorrected", NoCgm, State: "Connected"),
        new Seed("CategoryCorrected", NoCgm, Category: "Illness"),
        new Seed("DeletedByAPerson", NoCgm, Deleted: true),
        new Seed("LostPumpInTheOther", NoPump, Tenant: TenantWithNone),

        new Seed("LedByFalse_False", NoCgm, Group: 1, Primary: true),
        new Seed("LedByFalse_Later", NoPump, Group: 1, At: 3),
        new Seed("LedByFalse_Shown", NoPump, Group: 1, At: 2),

        new Seed("OpenCopy_False", NoCgm, Group: 2, Primary: true),
        new Seed("OpenCopy_Ended", NoPump, Group: 2, At: 1),
        new Seed("OpenCopy_Shown", NoPump, Group: 2, At: 2, Ended: false),

        new Seed("LedByReal_Shown", NoPump, Group: 3, At: 3, Primary: true),
        new Seed("LedByReal_False", NoCgm, Group: 3, At: 1),
        new Seed("LedByReal_Hidden", NoPump, Group: 3, At: 2),

        new Seed("DeletedCopy_False", NoCgm, Group: 4, Primary: true),
        new Seed("DeletedCopy_Deleted", NoPump, Group: 4, At: 1, Deleted: true),

        new Seed("Unrelated_Shown", NoPump, Group: 5, Primary: true),
        new Seed("Unrelated_Hidden", NoPump, Group: 5, At: 1),
    }.ToDictionary(seed => seed.Name);

    internal string Migrator { get; private set; } = string.Empty;
    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];
    internal List<DateTime> ManyStampsAfterUp { get; private set; } = [];
    internal List<AuditRow> AuditAfterUp { get; } = [];
    internal List<AuditRow> AuditAfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, string? GlookoType, string Category = "PumpConnectivity", string State = "Disconnected",
        string Source = "glooko-connector", bool Ended = true, bool Deleted = false, int Group = 0, int At = 0,
        bool Primary = false, Guid? Tenant = null)
    {
        public Guid Id { get; } = Guid.CreateVersion7();
        public Guid TenantId => Tenant ?? TenantA;
        public DateTime StartsAt => Start.AddSeconds(At);
    }

    internal sealed record Row(
        DateTime? DeletedAt, bool DeletedByUser, bool IsDuplicate, bool? Leads, DateTime? End, DateTime SysUpdatedAt,
        DateTime UpdatedAt);

    internal sealed record AuditRow(
        Guid Tenant, string EntityType, Guid? EntityId, string Action, string Changes, string? AuthType, string? Endpoint,
        DateTime CreatedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "retire_glooko_no_cgm_spans");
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
        await conn.SeedTenantAsync(TenantA, "tenant-a-6742", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6742", "Tenant B");
        await conn.SeedTenantAsync(TenantWithNone, "tenant-c-6742", "Tenant C");

        var groups = Seeds.Values.Select(seed => seed.Group).Distinct().ToDictionary(group => group, _ => Guid.CreateVersion7());
        foreach (var seed in Seeds.Values)
        {
            await conn.PinTenantAsync(seed.TenantId);
            await using var span = conn.CreateCommand();
            span.CommandText = """
                INSERT INTO state_spans
                  (id, tenant_id, category, state, source, original_id, metadata, start_timestamp, end_timestamp,
                   deleted_at, deleted_by_user, is_duplicate, created_at, updated_at, sys_updated_at)
                VALUES (@id, @tenant, @category, @state, @source, @name, @metadata::jsonb, @start, @end,
                        @deletedAt, @deleted, @duplicate, @written, @written, @written);
                """;
            span.Parameters.AddWithValue("id", seed.Id);
            span.Parameters.AddWithValue("tenant", seed.TenantId);
            span.Parameters.AddWithValue("category", seed.Category);
            span.Parameters.AddWithValue("state", seed.State);
            span.Parameters.AddWithValue("source", seed.Source);
            span.Parameters.AddWithValue("name", seed.Name);
            span.Parameters.AddWithValue(
                "metadata", seed.GlookoType is { } type ? JsonSerializer.Serialize(new { glookoType = type }) : DBNull.Value);
            span.Parameters.AddWithValue("start", seed.StartsAt);
            span.Parameters.AddWithValue("end", seed.Ended ? seed.StartsAt.AddHours(1) : DBNull.Value);
            span.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : DBNull.Value);
            span.Parameters.AddWithValue("deleted", seed.Deleted);
            span.Parameters.AddWithValue("duplicate", seed is { Group: > 0, Primary: false });
            span.Parameters.AddWithValue("written", Written);
            await span.ExecuteNonQueryAsync();

            if (seed.Group == 0)
                continue;

            await using var link = conn.CreateCommand();
            link.CommandText = """
                INSERT INTO linked_records
                  (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
                VALUES (gen_random_uuid(), @tenant, @group, 'statespan', @id, @at, @source, @primary, @written);
                """;
            link.Parameters.AddWithValue("tenant", seed.TenantId);
            link.Parameters.AddWithValue("group", groups[seed.Group]);
            link.Parameters.AddWithValue("id", seed.Id);
            link.Parameters.AddWithValue("at", new DateTimeOffset(seed.StartsAt).ToUnixTimeMilliseconds());
            link.Parameters.AddWithValue("source", seed.Source);
            link.Parameters.AddWithValue("primary", seed.Primary);
            link.Parameters.AddWithValue("written", Written);
            await link.ExecuteNonQueryAsync();
        }

        await conn.PinTenantAsync(TenantB);
        await using var many = conn.CreateCommand();
        many.CommandText = """
            INSERT INTO state_spans
              (id, tenant_id, category, state, source, metadata, start_timestamp, deleted_by_user, is_duplicate,
               created_at, updated_at, sys_updated_at)
            SELECT gen_random_uuid(), @tenant, 'PumpConnectivity', 'Disconnected', 'glooko-connector',
                   '{"glookoType": "camaps_no_cgm"}'::jsonb, @start + n * interval '1 hour', false, false,
                   @written, @written, @written
            FROM generate_series(1, @count) n;
            """;
        many.Parameters.AddWithValue("tenant", TenantB);
        many.Parameters.AddWithValue("start", Start);
        many.Parameters.AddWithValue("written", Written);
        many.Parameters.AddWithValue("count", ManyInB);
        await many.ExecuteNonQueryAsync();
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantWithNone })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT s.original_id, s.deleted_at, s.deleted_by_user, s.is_duplicate, lr.is_primary, s.end_timestamp,
                       s.sys_updated_at, s.updated_at
                FROM state_spans s
                LEFT JOIN linked_records lr ON lr.record_id = s.id;
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[reader.GetString(0)] = new Row(
                    reader.IsDBNull(1) ? null : reader.GetDateTime(1),
                    reader.GetBoolean(2),
                    reader.GetBoolean(3),
                    reader.IsDBNull(4) ? null : reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                    reader.GetDateTime(6),
                    reader.GetDateTime(7));
        }
    }

    private async Task<List<DateTime>> ReadManyStampsAsync()
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        await conn.PinTenantAsync(TenantB);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sys_updated_at FROM state_spans WHERE deleted_at IS NOT NULL;";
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
        foreach (var tenant in new[] { TenantA, TenantB, TenantWithNone })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT tenant_id, entity_type, entity_id, action, changes::text, auth_type, endpoint, created_at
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
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetDateTime(7)));
        }
    }
}

/// <inheritdoc cref="RetireGlookoNoCgmSpansFixture"/>
[Trait("Category", "Integration")]
public class RetireGlookoNoCgmSpansTests(RetireGlookoNoCgmSpansFixture fixture)
    : IClassFixture<RetireGlookoNoCgmSpansFixture>
{
    [Theory]
    [InlineData("FalseOpen")]
    [InlineData("FalseEnded")]
    [InlineData("FalseMirrored")]
    [InlineData("LedByFalse_False")]
    [InlineData("OpenCopy_False")]
    [InlineData("LedByReal_False")]
    [InlineData("DeletedCopy_False")]
    public void A_false_lost_pump_is_soft_deleted_by_the_system(string name)
    {
        var before = fixture.Before[name];
        var after = fixture.AfterUp[name];

        before.DeletedAt.Should().BeNull();
        after.DeletedAt.Should().NotBeNull();
        after.DeletedByUser.Should().BeFalse();
        after.SysUpdatedAt.Should().BeOnOrAfter(after.DeletedAt!.Value, "a history client is told of the delete");
        (after.UpdatedAt, after.End).Should().Be((before.UpdatedAt, before.End));
    }

    [Theory]
    [InlineData("RealLostPump")]
    [InlineData("Bluetooth")]
    [InlineData("WithoutMetadata")]
    [InlineData("StateCorrected")]
    [InlineData("CategoryCorrected")]
    [InlineData("DeletedByAPerson")]
    [InlineData("LostPumpInTheOther")]
    [InlineData("LedByFalse_Later")]
    [InlineData("OpenCopy_Ended")]
    [InlineData("LedByReal_Hidden")]
    [InlineData("DeletedCopy_Deleted")]
    [InlineData("Unrelated_Shown")]
    [InlineData("Unrelated_Hidden")]
    public void Any_other_span_is_untouched(string name) =>
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);

    [Theory]
    [InlineData("LedByFalse_Shown", "LedByFalse_False")]
    [InlineData("OpenCopy_Shown", "OpenCopy_False")]
    public void A_real_lost_pump_that_a_false_one_hid_is_shown(string real, string hiddenBy)
    {
        (fixture.Before[real].IsDuplicate, fixture.Before[real].Leads).Should().Be((true, false));

        var after = fixture.AfterUp[real];
        (after.IsDuplicate, after.Leads, after.DeletedAt).Should().Be((false, true, null));
        after.SysUpdatedAt.Should().BeAfter(fixture.Before[real].SysUpdatedAt, "a history client is sent the span");
        fixture.AfterUp[hiddenBy].Leads.Should().BeFalse();
    }

    [Fact]
    public void Every_duplicate_flag_agrees_with_its_link_deleted_rows_included()
    {
        fixture.Before.Values.Should().OnlyContain(row => row.IsDuplicate == (row.Leads == false));
        fixture.AfterUp.Values.Should().OnlyContain(row => row.IsDuplicate == (row.Leads == false));
    }

    [Fact]
    public void A_shown_span_whose_group_lost_a_false_copy_is_sent_again()
    {
        var before = fixture.Before["LedByReal_Shown"];
        var after = fixture.AfterUp["LedByReal_Shown"];

        after.SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt);
        after.Should().Be(before with { SysUpdatedAt = after.SysUpdatedAt });
    }

    [Fact]
    public void Every_seeded_span_is_read_back() =>
        fixture.AfterUp.Keys.Should().BeEquivalentTo(RetireGlookoNoCgmSpansFixture.Seeds.Keys);

    [Fact]
    public void The_history_stamps_hold_a_millisecond_per_group_of_rows()
    {
        var deletedAt = fixture.AfterUp["FalseOpen"].DeletedAt!.Value;
        var stamps = fixture.ManyStampsAfterUp;

        stamps.Should().HaveCount(RetireGlookoNoCgmSpansFixture.ManyInB);
        stamps.Count(s => s == deletedAt).Should().Be(NocturneDbContext.SystemTimestampGroupSize);
        stamps.Count(s => s == deletedAt.AddMilliseconds(1)).Should().Be(1);
    }

    [Fact]
    public void Each_tenant_that_had_false_spans_gets_one_system_bulk_delete_row_with_the_reason_and_count()
    {
        fixture.AuditAfterUp.Select(row => row.Tenant).Should().BeEquivalentTo(
            [RetireGlookoNoCgmSpansFixture.TenantA, RetireGlookoNoCgmSpansFixture.TenantB]);
        Summary(RetireGlookoNoCgmSpansFixture.TenantA).Should().Be((7, RetireGlookoNoCgmSpans.Scope));
        Summary(RetireGlookoNoCgmSpansFixture.TenantB)
            .Should().Be((RetireGlookoNoCgmSpansFixture.ManyInB, RetireGlookoNoCgmSpans.Scope));
        fixture.AuditAfterUp.Should().OnlyContain(row =>
            row.EntityType == "StateSpan" && row.EntityId == null && row.Action == "bulk_delete"
            && row.AuthType == "system" && row.Endpoint == RetireGlookoNoCgmSpans.Endpoint
            && row.CreatedAt == fixture.AfterUp["FalseOpen"].DeletedAt);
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
