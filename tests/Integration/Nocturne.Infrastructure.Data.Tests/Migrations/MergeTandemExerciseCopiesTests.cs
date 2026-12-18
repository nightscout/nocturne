using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>MergeTandemExerciseCopies</c> on a real PostgreSQL as the migrator over two tenants holding Tandem
/// exercises stored open and finished under two names, copies a person or a sweep deleted, recreation blocks,
/// a duplicate group, a pointer to a copy that goes away, names it cannot split and rows of other sources, then
/// down and up again.
/// </summary>
public class MergeTandemExerciseCopiesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261217135858_AddRelaySignInBindings";

    internal const string Tandem = "tconnectsync-connector";
    internal const string Glooko = "glooko-connector";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116050");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226050");

    internal static readonly DateTime Written = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Deleted = new(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime FinishedStart = new(2026, 6, 10, 10, 0, 30, DateTimeKind.Utc);
    internal static readonly DateTime End = new(2026, 6, 10, 11, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime LaterEnd = new(2026, 6, 10, 11, 30, 0, DateTimeKind.Utc);

    internal static readonly Guid Group = Guid.Parse("d0000000-0000-7000-8000-000000006050");

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("PairOpen", TenantA, Tandem, "tandem_usermode_100", Start, null, "Exercise"),
        new Seed("PairFinished", TenantA, Tandem, "tandem_usermode_100_110", FinishedStart, End, "Exercise (Stopped by timer)"),
        new Seed("Lone", TenantA, Tandem, "tandem_usermode_200_210", Start, End, "Exercise"),
        new Seed("TwoEarlier", TenantA, Tandem, "tandem_usermode_300_310", Start, End, "Exercise"),
        new Seed("TwoLater", TenantA, Tandem, "tandem_usermode_300_320", Start, LaterEnd, "Exercise (Timed)"),
        new Seed("ThreeOpen", TenantA, Tandem, "tandem_usermode_400", Start, null, "Exercise"),
        new Seed("ThreeEarlier", TenantA, Tandem, "tandem_usermode_400_410", Start, End, "Exercise"),
        new Seed("ThreeLater", TenantA, Tandem, "tandem_usermode_400_420", Start, LaterEnd, "Exercise"),
        new Seed("PersonDeletedFinished", TenantA, Tandem, "tandem_usermode_500_510", Start, End, "Exercise", Deleted, ByPerson: true),
        new Seed("PersonDeletedOpen", TenantA, Tandem, "tandem_usermode_600", Start, null, "Exercise", Deleted, ByPerson: true),
        new Seed("FinishedBesidePersonDeletedOpen", TenantA, Tandem, "tandem_usermode_600_610", Start, End, "Exercise"),
        new Seed("OpenBesidePersonDeletedFinished", TenantA, Tandem, "tandem_usermode_700", Start, null, "Exercise"),
        new Seed("PersonDeletedFinishedBesideOpen", TenantA, Tandem, "tandem_usermode_700_710", Start, End, "Exercise", Deleted, ByPerson: true),
        new Seed("SystemDeleted", TenantA, Tandem, "tandem_usermode_900_910", Start, End, "Exercise", Deleted, ByPerson: false),
        new Seed("QualifiedOpen", TenantA, Tandem, "tandem_usermode_2222222.100", Start, null, "Exercise"),
        new Seed("QualifiedFinished", TenantA, Tandem, "tandem_usermode_2222222.100_2222222.110", Start, End, "Exercise"),
        new Seed("GroupedFinished", TenantA, Tandem, "tandem_usermode_3-100_3-110", Start, End, "Exercise"),
        new Seed("UnsplittableOpen", TenantA, Tandem, "tandem_usermode_X.5_X.7", Start, null, "Exercise"),
        new Seed("TwoPumps", TenantA, Tandem, "tandem_usermode_A.100_B.110", Start, End, "Exercise"),
        new Seed("OtherSourceHoldsName", TenantA, Glooko, "tandem_usermode_1000", Start, End, "Exercise"),
        new Seed("FinishedUnderTakenName", TenantA, Tandem, "tandem_usermode_1000_1010", Start, End, "Exercise"),
        new Seed("OtherSourceFinishedShape", TenantA, Glooko, "tandem_usermode_1100_1110", Start, End, "Exercise"),
        new Seed("OtherCategory", TenantA, Tandem, "tandem_usermode_1200_1210", Start, End, "Exercise", Category: "PumpMode"),
        new Seed("SupersededByFinished", TenantA, Glooko, "glooko_exercise_1", Start, End, "Exercise"),
        new Seed("PairOpenInB", TenantB, Tandem, "tandem_usermode_100", Start, null, "Exercise"),
        new Seed("PairFinishedInB", TenantB, Tandem, "tandem_usermode_100_110", FinishedStart, End, "Exercise"),
    }.ToDictionary(seed => seed.Name);

    /// <summary>
    /// Recreation blocks, by key: a purged person's delete of a finished copy, of the open copy whose finished copy is
    /// live, and of both copies of one exercise.
    /// </summary>
    internal static readonly string[] Blocks =
    [
        "tandem_usermode_800_810",
        "tandem_usermode_100_105",
        "tandem_usermode_600",
        "tandem_usermode_850",
        "tandem_usermode_850_860",
    ];

    private string _migrator = string.Empty;

    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];
    internal Dictionary<Guid, (Guid Canonical, bool IsPrimary)> LinksAfterUp { get; } = [];
    internal Dictionary<Guid, (Guid Canonical, bool IsPrimary)> LinksAfterSecondUp { get; } = [];
    internal HashSet<string> BlocksAfterUp { get; } = [];
    internal HashSet<string> BlocksAfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, Guid Tenant, string Source, string OriginalId, DateTime StartAt, DateTime? EndAt, string State,
        DateTime? DeletedAt = null, bool ByPerson = false, string Category = "Exercise")
    {
        public Guid Id { get; } = Guid.CreateVersion7();
    }

    internal sealed record Row(
        string? OriginalId, DateTime Start, DateTime? End, string State, DateTime? DeletedAt, bool DeletedByUser,
        Guid? SupersededById, bool IsDuplicate, DateTime UpdatedAt, DateTime SysUpdatedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "merge_tandem_exercise_copies");
        _migrator = database.MigratorConnectionString;

        await SeedAsync();
        await ReadAsync(Before, [], []);
        await MigrateToAsync(null);
        await ReadAsync(AfterUp, LinksAfterUp, BlocksAfterUp);
        await MigrateToAsync(PriorMigration);
        await MigrateToAsync(null);
        await ReadAsync(AfterSecondUp, LinksAfterSecondUp, BlocksAfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string? target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6050", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6050", "Tenant B");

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
                    VALUES (@id, @tenant, @category, @state, @source, @originalId, @start, @end,
                            @deletedAt, @byPerson, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("state", seed.State);
                cmd.Parameters.AddWithValue("source", seed.Source);
                cmd.Parameters.AddWithValue("originalId", seed.OriginalId);
                cmd.Parameters.AddWithValue("start", seed.StartAt);
                cmd.Parameters.AddWithValue("end", (object?)seed.EndAt ?? DBNull.Value);
                cmd.Parameters.AddWithValue("deletedAt", (object?)seed.DeletedAt ?? DBNull.Value);
                cmd.Parameters.AddWithValue("byPerson", seed.ByPerson);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await conn.PinTenantAsync(TenantA);
        await conn.ExecuteAsync($$"""
            UPDATE state_spans SET superseded_by_id = '{{Seeds["PairFinished"].Id}}' WHERE id = '{{Seeds["SupersededByFinished"].Id}}';
            UPDATE state_spans SET is_duplicate = true WHERE id = '{{Seeds["PairOpen"].Id}}';
            INSERT INTO linked_records
              (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary)
            VALUES
              ('{{Guid.CreateVersion7()}}', '{{TenantA}}', '{{Group}}', 'statespan', '{{Seeds["PairFinished"].Id}}',
               1781085630000, '{{Tandem}}', true),
              ('{{Guid.CreateVersion7()}}', '{{TenantA}}', '{{Group}}', 'statespan', '{{Seeds["PairOpen"].Id}}',
               1781085600000, '{{Tandem}}', false);
            """);
        foreach (var key in Blocks)
            await conn.ExecuteAsync($$"""
                INSERT INTO recreation_blocks (tenant_id, record_table, key_kind, key, data_source, deleted_at)
                VALUES ('{{TenantA}}', 'state_spans', 'legacy_id', '{{key}}', '{{Tandem}}', '{{Deleted:O}}');
                """);
    }

    private async Task ReadAsync(
        Dictionary<string, Row> rows, Dictionary<Guid, (Guid, bool)> links, HashSet<string> blocks)
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT id, original_id, start_timestamp, end_timestamp, state, deleted_at, deleted_by_user,
                           superseded_by_id, is_duplicate, updated_at, sys_updated_at
                    FROM state_spans;
                    """;
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var name = Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name;
                    rows[name] = new Row(
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.GetDateTime(2),
                        reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                        reader.GetBoolean(6),
                        reader.IsDBNull(7) ? null : reader.GetGuid(7),
                        reader.GetBoolean(8),
                        reader.GetDateTime(9),
                        reader.GetDateTime(10));
                }
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT record_id, canonical_id, is_primary FROM linked_records WHERE record_type = 'statespan';";
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    links[reader.GetGuid(0)] = (reader.GetGuid(1), reader.GetBoolean(2));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT key FROM recreation_blocks WHERE record_table = 'state_spans';";
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    blocks.Add($"{tenant}:{reader.GetString(0)}");
            }
        }
    }
}

/// <inheritdoc cref="MergeTandemExerciseCopiesFixture"/>
[Trait("Category", "Integration")]
public class MergeTandemExerciseCopiesTests(MergeTandemExerciseCopiesFixture fixture)
    : IClassFixture<MergeTandemExerciseCopiesFixture>
{
    private static Guid Id(string name) => MergeTandemExerciseCopiesFixture.Seeds[name].Id;

    [Theory]
    [InlineData("PairOpen", "PairFinished")]
    [InlineData("QualifiedOpen", "QualifiedFinished")]
    [InlineData("PairOpenInB", "PairFinishedInB")]
    public void A_live_pair_becomes_the_open_row_with_the_finished_copys_times_and_state(string open, string finished)
    {
        var kept = fixture.AfterUp[open];
        var copy = fixture.Before[finished];

        kept.OriginalId.Should().Be(fixture.Before[open].OriginalId);
        kept.DeletedAt.Should().BeNull();
        kept.Start.Should().Be(copy.Start);
        kept.End.Should().Be(copy.End);
        kept.State.Should().Be(copy.State);
        kept.UpdatedAt.Should().BeAfter(MergeTandemExerciseCopiesFixture.Written);
        kept.SysUpdatedAt.Should().BeAfter(MergeTandemExerciseCopiesFixture.Written);
        SoftDeletedBySystem(finished, fixture.Before[finished].OriginalId);
    }

    [Theory]
    [InlineData("Lone", "tandem_usermode_200")]
    [InlineData("GroupedFinished", "tandem_usermode_3-100")]
    [InlineData("FinishedBesidePersonDeletedOpen", "tandem_usermode_600")]
    public void A_live_finished_copy_without_a_live_open_row_takes_the_start_name(string finished, string startName)
    {
        var row = fixture.AfterUp[finished];

        row.OriginalId.Should().Be(startName);
        row.DeletedAt.Should().BeNull();
        row.End.Should().Be(fixture.Before[finished].End);
        row.SysUpdatedAt.Should().BeAfter(MergeTandemExerciseCopiesFixture.Written);
    }

    [Fact]
    public void Of_two_finished_copies_the_one_that_ends_last_is_kept()
    {
        fixture.AfterUp["TwoLater"].OriginalId.Should().Be("tandem_usermode_300");
        fixture.AfterUp["TwoLater"].DeletedAt.Should().BeNull();
        SoftDeletedBySystem("TwoEarlier", "tandem_usermode_300_310");

        var kept = fixture.AfterUp["ThreeOpen"];
        kept.End.Should().Be(MergeTandemExerciseCopiesFixture.LaterEnd);
        kept.DeletedAt.Should().BeNull();
        SoftDeletedBySystem("ThreeEarlier", "tandem_usermode_400_410");
        SoftDeletedBySystem("ThreeLater", "tandem_usermode_400_420");
    }

    [Fact]
    public void A_finished_copy_a_person_deleted_with_no_other_copy_takes_the_start_name_and_stays_deleted()
    {
        var row = fixture.AfterUp["PersonDeletedFinished"];

        row.OriginalId.Should().Be("tandem_usermode_500");
        row.DeletedByUser.Should().BeTrue();
        row.DeletedAt.Should().Be(fixture.Before["PersonDeletedFinished"].DeletedAt);
    }

    [Fact]
    public void An_open_copy_a_person_deleted_no_longer_blocks_the_live_copy_that_took_its_name()
    {
        var deleted = fixture.AfterUp["PersonDeletedOpen"];

        deleted.OriginalId.Should().Be("tandem_usermode_600");
        deleted.DeletedAt.Should().Be(fixture.Before["PersonDeletedOpen"].DeletedAt);
        deleted.DeletedByUser.Should().BeFalse();
        fixture.BlocksAfterUp.Should().NotContain($"{MergeTandemExerciseCopiesFixture.TenantA}:tandem_usermode_600");
    }

    [Theory]
    [InlineData("OpenBesidePersonDeletedFinished")]
    [InlineData("PersonDeletedFinishedBesideOpen")]
    [InlineData("SystemDeleted")]
    [InlineData("UnsplittableOpen")]
    [InlineData("TwoPumps")]
    [InlineData("OtherSourceHoldsName")]
    [InlineData("FinishedUnderTakenName")]
    [InlineData("OtherSourceFinishedShape")]
    [InlineData("OtherCategory")]
    public void A_row_the_merge_does_not_cover_is_left_as_it_was(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void A_block_on_a_finished_name_is_copied_to_the_start_name_only_when_no_live_row_holds_it()
    {
        var tenant = MergeTandemExerciseCopiesFixture.TenantA;

        fixture.BlocksAfterUp.Should().Contain($"{tenant}:tandem_usermode_800")
            .And.Contain($"{tenant}:tandem_usermode_800_810")
            .And.Contain($"{tenant}:tandem_usermode_100_105")
            .And.NotContain($"{tenant}:tandem_usermode_100")
            .And.Contain($"{tenant}:tandem_usermode_850")
            .And.Contain($"{tenant}:tandem_usermode_850_860");
    }

    [Fact]
    public void A_span_superseded_by_a_removed_copy_is_superseded_by_the_row_kept()
    {
        fixture.AfterUp["SupersededByFinished"].SupersededById.Should().Be(Id("PairOpen"));
    }

    [Fact]
    public void A_group_a_removed_copy_headed_is_headed_by_the_row_kept()
    {
        fixture.LinksAfterUp[Id("PairOpen")].Should().Be((MergeTandemExerciseCopiesFixture.Group, true));
        fixture.LinksAfterUp[Id("PairFinished")].Should().Be((MergeTandemExerciseCopiesFixture.Group, false));
        fixture.AfterUp["PairOpen"].IsDuplicate.Should().BeFalse();
    }

    [Fact]
    public void A_second_run_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
        fixture.LinksAfterSecondUp.Should().BeEquivalentTo(fixture.LinksAfterUp);
        fixture.BlocksAfterSecondUp.Should().BeEquivalentTo(fixture.BlocksAfterUp);
    }

    private void SoftDeletedBySystem(string name, string? originalId)
    {
        var row = fixture.AfterUp[name];
        row.OriginalId.Should().Be(originalId);
        row.DeletedAt.Should().NotBeNull();
        row.DeletedByUser.Should().BeFalse();
        row.SysUpdatedAt.Should().BeAfter(MergeTandemExerciseCopiesFixture.Written);
    }
}
