using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>EndOpenUploadedExercises</c> on a real PostgreSQL as the migrator over two tenants holding exercises an
/// activity upload stored with no end, and spans that differ from those in one way each, then runs it again.
/// </summary>
public class EndOpenUploadedExercisesFixture : IAsyncLifetime
{
    private const string Previous = "20261224080000_StopMappingDiscrepancyTables";
    private const string Migration = "20261224212031_EndOpenUploadedExercises";

    private static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116740");
    private static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226740");

    private static readonly DateTime Written = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);

    private const string Uploaded = """{"createdAt": "2026-06-10T10:00:00Z"}""";

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("CreatedAt", null, Uploaded),
        new Seed("DateString", null, """{"dateString": "2026-06-10"}"""),
        new Seed("Timestamp", null, """{"timestamp": 1781085600000}"""),
        new Seed("UtcOffset", null, """{"utcOffset": 0}"""),
        new Seed("EnteredBy", null, """{"enteredBy": "xDrip"}"""),
        new Seed("SourcedByItsUploader", "xDrip", """{"enteredBy": "xDrip"}"""),
        new Seed("NightscoutConnector", "nightscout-connector", Uploaded),
        new Seed("GlookoConnector", "glooko-connector", """{"enteredBy": "glooko-connector"}"""),
        new Seed("MongoImport", "mongodb-import", Uploaded),
        new Seed("ApiImport", "nightscout-api-import", Uploaded),
        new Seed("SourcedByAnUploaderTheMetadataDoesNotName", "xDrip", Uploaded),
        new Seed("SourcedNightscout", "nightscout", Uploaded, OriginalId: "0196a0b2-7c3d-7e4f-8a9b-0c1d2e3f6740"),
        new Seed("SourcedNightscoutWithANameOnly", "nightscout", """{"enteredBy": "xDrip"}"""),
        new Seed("ImportWithANameOnly", "mongodb-import", """{"enteredBy": "xDrip"}"""),
        new Seed("OwnDataSource", "watch", """{"enteredBy": "someone", "createdAt": "2026-06-10T10:00:00Z"}"""),
        new Seed("Deleted", null, Uploaded, Deleted: true),
        new Seed("InB", null, Uploaded, InB: true),

        new Seed("Pump", "tconnectsync-connector", null, OriginalId: "tandem_usermode_1"),
        new Seed("PumpEdited", null, null, OriginalId: "tandem_usermode_2"),
        new Seed("PumpEditedAsAnActivity", "xDrip", """{"enteredBy": "xDrip", "createdAt": "2026-06-10T10:00:00Z"}""", OriginalId: "tandem_usermode_3"),
        new Seed("PumpWithMetadata", "tconnectsync-connector", Uploaded),
        new Seed("NoSign", null, null),
        new Seed("Manual", "manual", Uploaded),
        new Seed("ManualEdited", null, """{"note": "run"}"""),
        new Seed("V4ClientsOwnSource", "watch", """{"enteredBy": "someone"}"""),
        new Seed("Mirrored", "nocturne-remote-connector", Uploaded, OriginalId: "nocturneremote_1"),
        new Seed("MirroredEdited", null, Uploaded, OriginalId: "nocturneremote_2"),
        new Seed("Illness", null, Uploaded, Category: "Illness"),
        new Seed("Travel", null, Uploaded, Category: "Travel"),
        new Seed("Override", null, Uploaded, Category: "Override"),
        new Seed("Ended", null, Uploaded, End: Start.AddHours(1)),
    }.ToDictionary(seed => seed.Name);

    private string _migrator = string.Empty;

    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, string? Source, string? Metadata, string Category = "Exercise", string? OriginalId = null,
        DateTime? End = null, bool Deleted = false, bool InB = false)
    {
        public Guid Id { get; } = Guid.CreateVersion7();

        public Guid Tenant => InB ? TenantB : TenantA;
    }

    /// <summary>A stored row, its end apart from every other column.</summary>
    internal sealed record Row(DateTime? End, string Rest);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "end_open_uploaded_exercises");
        _migrator = database.MigratorConnectionString;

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
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6740", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6740", "Tenant B");

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            foreach (var seed in Seeds.Values.Where(seed => seed.Tenant == tenant))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO state_spans
                      (id, tenant_id, category, state, source, metadata, original_id, start_timestamp, end_timestamp,
                       deleted_at, deleted_by_user, is_duplicate, created_at, updated_at, sys_updated_at)
                    VALUES (@id, @tenant, @category, 'Running', @source, @metadata::jsonb, @originalId, @start, @end,
                            @deletedAt, false, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("source", (object?)seed.Source ?? DBNull.Value);
                cmd.Parameters.AddWithValue("metadata", (object?)seed.Metadata ?? DBNull.Value);
                cmd.Parameters.AddWithValue("originalId", (object?)seed.OriginalId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("start", Start);
                cmd.Parameters.AddWithValue("end", (object?)seed.End ?? DBNull.Value);
                cmd.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, end_timestamp, (to_jsonb(s) - 'end_timestamp')::text FROM state_spans s;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name] =
                    new Row(reader.IsDBNull(1) ? null : reader.GetDateTime(1), reader.GetString(2));
        }
    }
}

/// <inheritdoc cref="EndOpenUploadedExercisesFixture"/>
[Trait("Category", "Integration")]
public class EndOpenUploadedExercisesTests(EndOpenUploadedExercisesFixture fixture)
    : IClassFixture<EndOpenUploadedExercisesFixture>
{
    private static readonly string[] Ended =
    [
        "CreatedAt", "DateString", "Timestamp", "UtcOffset", "EnteredBy", "SourcedByItsUploader", "NightscoutConnector",
        "GlookoConnector", "MongoImport", "ApiImport", "SourcedByAnUploaderTheMetadataDoesNotName", "SourcedNightscout",
        "SourcedNightscoutWithANameOnly", "ImportWithANameOnly", "OwnDataSource", "Deleted", "InB",
    ];

    public static TheoryData<string> Uploads => [.. Ended];

    public static TheoryData<string> Others => [.. EndOpenUploadedExercisesFixture.Seeds.Keys.Except(Ended)];

    [Theory]
    [MemberData(nameof(Uploads))]
    public void An_uploaded_exercise_with_no_end_ends_at_its_start_and_keeps_every_other_column(string name)
    {
        fixture.Before[name].End.Should().BeNull();
        fixture.AfterUp[name].Should().Be(fixture.Before[name] with { End = EndOpenUploadedExercisesFixture.Start });
    }

    [Theory]
    [MemberData(nameof(Others))]
    public void Any_other_span_is_untouched(string name) =>
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);

    [Fact]
    public void Running_it_again_changes_nothing() =>
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
}
