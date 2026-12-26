using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ClearUploaderNameSourceOnImportedStateSpans</c> on a real PostgreSQL as the migrator over two tenants
/// holding spans stored under the <c>enteredBy</c> or <c>app</c> their metadata keeps, and spans that differ from
/// those in one way each, then runs it again.
/// </summary>
public class ClearUploaderNameSourceOnImportedStateSpansFixture : IAsyncLifetime
{
    internal const string Previous = "20261223163533_AddMuteOrigin";
    private const string Migration = "20261223191059_ClearUploaderNameSourceOnImportedStateSpans";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116294");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226294");

    internal static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);

    private const string ByXDrip = """{"enteredBy": "xDrip"}""";

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("Override", "xDrip", ByXDrip),
        new Seed("TemporaryTarget", "xDrip", ByXDrip, Category: "TemporaryTarget"),
        new Seed("Exercise", "xDrip", ByXDrip, Category: "Exercise"),
        new Seed("Illness", "xDrip", ByXDrip, Category: "Illness"),
        new Seed("Travel", "xDrip", ByXDrip, Category: "Travel"),
        new Seed("Motion", "xDrip", ByXDrip, Category: "Motion"),
        new Seed("App", "AAPS", """{"app": "AAPS"}"""),
        new Seed("EnteredByBesideAnApp", "Careportal", """{"enteredBy": "Careportal", "app": "AAPS"}"""),
        new Seed("DeletedBySweep", "xDrip", ByXDrip, Deleted: true),
        new Seed("DeletedByAPerson", "xDrip", ByXDrip, Deleted: true, ByUser: true),
        new Seed("InB", "xDrip", ByXDrip, InB: true),

        new Seed("WrittenLive", "xDrip", ByXDrip, WrittenLive: true),
        new Seed("SentByWriteBack", "xDrip", ByXDrip, Sent: "what-write-back-sent"),
        new Seed("DataSource", "glooko", ByXDrip),
        new Seed("OtherCase", "xdrip", ByXDrip),
        new Seed("Connector", "glooko-connector", """{"enteredBy": "glooko-connector"}"""),
        new Seed("NightscoutConnector", "nightscout-connector", """{"enteredBy": "nightscout-connector"}"""),
        new Seed("NoMetadata", "xDrip", null),
        new Seed("NoUploaderKept", "xDrip", """{"notes": "xDrip"}"""),
        new Seed("Synthetic", "xDrip", ByXDrip, OriginalId: "syn-5f1a2b3c4d5e6f7a8b9c0d23"),
        new Seed("Uuid", "xDrip", ByXDrip, OriginalId: "0196a0b2-7c3d-7e4f-8a9b-0c1d2e3f6294"),
        new Seed("ObjectIdWithASuffix", "xDrip", ByXDrip, OriginalId: "5f1a2b3c4d5e6f7a8b9c0d26_1"),
        new Seed("NoLegacyId", "xDrip", ByXDrip, OriginalId: ""),
        new Seed("PumpMode", "xDrip", ByXDrip, Category: "PumpMode"),
        new Seed("DataExclusion", "xDrip", ByXDrip, Category: "DataExclusion"),
        new Seed("NoSource", null, ByXDrip),
    }.ToDictionary(seed => seed.Name);

    internal string Migrator { get; private set; } = string.Empty;
    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, string? Source, string? Metadata, string Category = "Override", string? OriginalId = null,
        bool Deleted = false, bool ByUser = false, bool WrittenLive = false, string? Sent = null, bool InB = false)
    {
        public Guid Id { get; } = Guid.CreateVersion7();

        public Guid Tenant => InB ? TenantB : TenantA;

        /// <summary>The id given, none when it is empty, else a Nightscout ObjectId of its own.</summary>
        public object StoredOriginalId => OriginalId switch
        {
            null => Id.ToString("N")[8..],
            "" => DBNull.Value,
            _ => OriginalId,
        };
    }

    /// <summary>A stored row, its source apart from every other column.</summary>
    internal sealed record Row(string? Source, string Rest);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "clear_uploader_span_source");
        Migrator = database.MigratorConnectionString;

        await SeedAsync();
        await ReadAsync(Before);
        await MigrateToAsync(Migration);
        await ReadAsync(AfterUp);
        await MigrateToAsync(Previous);
        await MigrateToAsync(Migration);
        await ReadAsync(AfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6294", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6294", "Tenant B");

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            foreach (var seed in Seeds.Values.Where(seed => seed.Tenant == tenant))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO state_spans
                      (id, tenant_id, category, state, source, metadata, original_id, start_timestamp, end_timestamp,
                       deleted_at, deleted_by_user, written_live, write_back_sent_fingerprint, is_duplicate,
                       created_at, updated_at, sys_updated_at)
                    VALUES (@id, @tenant, @category, 'Custom', @source, @metadata::jsonb, @originalId, @start, @end,
                            @deletedAt, @byUser, @live, @sent, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("source", (object?)seed.Source ?? DBNull.Value);
                cmd.Parameters.AddWithValue("metadata", (object?)seed.Metadata ?? DBNull.Value);
                cmd.Parameters.AddWithValue("originalId", seed.StoredOriginalId);
                cmd.Parameters.AddWithValue("start", Start);
                cmd.Parameters.AddWithValue("end", Start.AddHours(1));
                cmd.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("byUser", seed.ByUser);
                cmd.Parameters.AddWithValue("live", seed.WrittenLive);
                cmd.Parameters.AddWithValue("sent", (object?)seed.Sent ?? DBNull.Value);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, source, (to_jsonb(s) - 'source')::text FROM state_spans s;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name] =
                    new Row(reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2));
        }
    }
}

/// <inheritdoc cref="ClearUploaderNameSourceOnImportedStateSpansFixture"/>
[Trait("Category", "Integration")]
public class ClearUploaderNameSourceOnImportedStateSpansTests(ClearUploaderNameSourceOnImportedStateSpansFixture fixture)
    : IClassFixture<ClearUploaderNameSourceOnImportedStateSpansFixture>
{
    [Theory]
    [InlineData("Override")]
    [InlineData("TemporaryTarget")]
    [InlineData("Exercise")]
    [InlineData("Illness")]
    [InlineData("Travel")]
    [InlineData("Motion")]
    [InlineData("App")]
    [InlineData("EnteredByBesideAnApp")]
    [InlineData("DeletedBySweep")]
    [InlineData("DeletedByAPerson")]
    [InlineData("InB")]
    public void An_imported_span_under_its_uploaders_name_is_left_with_no_source_and_nothing_else_changes(string name)
    {
        fixture.Before[name].Source.Should().Be(ClearUploaderNameSourceOnImportedStateSpansFixture.Seeds[name].Source).And.NotBeNull();
        fixture.AfterUp[name].Should().Be(fixture.Before[name] with { Source = null });
    }

    [Theory]
    [InlineData("WrittenLive")]
    [InlineData("SentByWriteBack")]
    [InlineData("DataSource")]
    [InlineData("OtherCase")]
    [InlineData("Connector")]
    [InlineData("NightscoutConnector")]
    [InlineData("NoMetadata")]
    [InlineData("NoUploaderKept")]
    [InlineData("Synthetic")]
    [InlineData("Uuid")]
    [InlineData("ObjectIdWithASuffix")]
    [InlineData("NoLegacyId")]
    [InlineData("PumpMode")]
    [InlineData("DataExclusion")]
    [InlineData("NoSource")]
    public void Any_other_span_is_untouched(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void Every_seeded_span_is_read_back()
    {
        fixture.AfterUp.Keys.Should().BeEquivalentTo(ClearUploaderNameSourceOnImportedStateSpansFixture.Seeds.Keys);
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
