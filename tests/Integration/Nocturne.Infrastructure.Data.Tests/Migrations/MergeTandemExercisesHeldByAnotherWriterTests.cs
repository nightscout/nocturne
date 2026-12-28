using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>MergeTandemExercisesHeldByAnotherWriter</c> on a real PostgreSQL as the migrator over two tenants holding
/// finished Tandem exercise copies whose start name an open row of the Nocturne Remote connector holds, with a
/// supersession pointer and a duplicate group on a copy, and holders it must leave alone, then down and up again. The
/// rows are seeded in both states a database can be in: after <c>MergeTandemExerciseCopies</c> ran, and before it, so
/// that both migrations run in order.
/// </summary>
public class MergeTandemExercisesHeldByAnotherWriterFixture : IAsyncLifetime
{
    internal const string FirstAlreadyRan = "20261218012241_StampConnectorProfileRows";
    internal const string BothInOrder = "20261217182118_ShowMarkedPeriodsToShares";

    /// <summary>The migration under test; the fixture migrates to it, not past it.</summary>
    internal const string UnderTest = "20261218111722_MergeTandemExercisesHeldByAnotherWriter";

    internal const string Tandem = "tconnectsync-connector";
    internal const string Glooko = "glooko-connector";
    internal const string Remote = "nocturne-remote-connector";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116108");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226108");

    internal static readonly DateTime Written = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime LaterStart = new(2026, 6, 10, 10, 0, 30, DateTimeKind.Utc);
    internal static readonly DateTime End = new(2026, 6, 10, 11, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime LaterEnd = new(2026, 6, 10, 11, 30, 0, DateTimeKind.Utc);

    internal static readonly Guid Group = Guid.Parse("d0000000-0000-7000-8000-000000006108");

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("RemoteOpen", TenantA, Remote, "tandem_usermode_1300", Start, null, "Exercise"),
        new Seed("FinishedBesideRemoteOpen", TenantA, Tandem, "tandem_usermode_1300_1310", Start, End, "Exercise (Timed)"),
        new Seed("SupersededByFinished", TenantA, Glooko, "glooko_exercise_1", Start, End, "Exercise"),
        new Seed("RemoteOpenOfTwo", TenantA, Remote, "tandem_usermode_1350", Start, null, "Exercise"),
        new Seed("EarlierOfTwo", TenantA, Tandem, "tandem_usermode_1350_1360", Start, End, "Exercise"),
        new Seed("LaterOfTwo", TenantA, Tandem, "tandem_usermode_1350_1370", Start, LaterEnd, "Exercise (Stopped by timer)"),
        new Seed("RemoteOpenOtherStart", TenantA, Remote, "tandem_usermode_1400", LaterStart, null, "Exercise"),
        new Seed("FinishedBesideRemoteOpenOtherStart", TenantA, Tandem, "tandem_usermode_1400_1410", Start, End, "Exercise"),
        new Seed("RemoteOpenOtherCategory", TenantA, Remote, "tandem_usermode_1500", Start, null, "Exercise", Category: "PumpMode"),
        new Seed("FinishedBesideRemoteOpenOtherCategory", TenantA, Tandem, "tandem_usermode_1500_1510", Start, End, "Exercise"),
        new Seed("RemoteEnded", TenantA, Remote, "tandem_usermode_1600", Start, End, "Exercise"),
        new Seed("FinishedBesideRemoteEnded", TenantA, Tandem, "tandem_usermode_1600_1610", Start, LaterEnd, "Exercise"),
        new Seed("RemoteOpenInB", TenantB, Remote, "tandem_usermode_1300", Start, null, "Exercise"),
        new Seed("FinishedBesideRemoteOpenInB", TenantB, Tandem, "tandem_usermode_1300_1310", Start, End, "Exercise (Timed)"),
        new Seed("TandemOpen", TenantA, Tandem, "tandem_usermode_1700", Start, null, "Exercise", OnlyAfterFirst: true),
        new Seed("FinishedBesideTandemOpen", TenantA, Tandem, "tandem_usermode_1700_1710", Start, End, "Exercise", OnlyAfterFirst: true),
    }.ToDictionary(seed => seed.Name);

    internal Dictionary<string, Database> Databases { get; } = [];

    internal sealed record Seed(
        string Name, Guid Tenant, string Source, string OriginalId, DateTime StartAt, DateTime? EndAt, string State,
        string Category = "Exercise", bool OnlyAfterFirst = false)
    {
        public Guid Id { get; } = Guid.CreateVersion7();
    }

    internal sealed record Row(
        string? OriginalId, string? Source, DateTime Start, DateTime? End, string State, DateTime? DeletedAt,
        bool DeletedByUser, Guid? SupersededById, bool IsDuplicate, DateTime UpdatedAt, DateTime SysUpdatedAt);

    internal sealed class Database(string migrator)
    {
        public string Migrator { get; } = migrator;
        public Dictionary<string, Row> Before { get; } = [];
        public Dictionary<string, Row> AfterUp { get; } = [];
        public Dictionary<string, Row> AfterSecondUp { get; } = [];
        public Dictionary<Guid, (Guid Canonical, bool IsPrimary)> LinksAfterUp { get; } = [];
        public Dictionary<Guid, (Guid Canonical, bool IsPrimary)> LinksAfterSecondUp { get; } = [];
    }

    public async Task InitializeAsync()
    {
        foreach (var (seededAt, prefix) in new[] { (FirstAlreadyRan, "merge_held_after_first"), (BothInOrder, "merge_held_before_first") })
        {
            var database = new Database(
                (await SharedPostgres.CreateDatabaseAtMigrationAsync(seededAt, prefix)).MigratorConnectionString);
            Databases[seededAt] = database;

            await SeedAsync(database.Migrator, seededAt);
            await ReadAsync(database.Migrator, database.Before, []);
            await MigrateToAsync(database.Migrator, UnderTest);
            await ReadAsync(database.Migrator, database.AfterUp, database.LinksAfterUp);
            await MigrateToAsync(database.Migrator, seededAt);
            await MigrateToAsync(database.Migrator, UnderTest);
            await ReadAsync(database.Migrator, database.AfterSecondUp, database.LinksAfterSecondUp);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task MigrateToAsync(string migrator, string? target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    /// <param name="migrator">The database's migrator connection string.</param>
    /// <param name="seededAt">The migration the database stands at; a seed only a build after the first migration
    /// can leave (<see cref="Seed.OnlyAfterFirst"/>) goes only into the database the first migration already ran on.</param>
    private static async Task SeedAsync(string migrator, string seededAt)
    {
        await using var conn = new NpgsqlConnection(migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6108", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6108", "Tenant B");

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            foreach (var seed in Seeds.Values.Where(seed =>
                         seed.Tenant == tenant && (!seed.OnlyAfterFirst || seededAt == FirstAlreadyRan)))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO state_spans
                      (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp,
                       deleted_by_user, is_duplicate, created_at, updated_at, sys_updated_at)
                    VALUES (@id, @tenant, @category, @state, @source, @originalId, @start, @end,
                            false, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("state", seed.State);
                cmd.Parameters.AddWithValue("source", seed.Source);
                cmd.Parameters.AddWithValue("originalId", seed.OriginalId);
                cmd.Parameters.AddWithValue("start", seed.StartAt);
                cmd.Parameters.AddWithValue("end", (object?)seed.EndAt ?? DBNull.Value);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await conn.PinTenantAsync(TenantA);
        await conn.ExecuteAsync($$"""
            UPDATE state_spans SET superseded_by_id = '{{Seeds["FinishedBesideRemoteOpen"].Id}}' WHERE id = '{{Seeds["SupersededByFinished"].Id}}';
            UPDATE state_spans SET is_duplicate = true WHERE id = '{{Seeds["RemoteOpen"].Id}}';
            INSERT INTO linked_records
              (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary)
            VALUES
              ('{{Guid.CreateVersion7()}}', '{{TenantA}}', '{{Group}}', 'statespan', '{{Seeds["FinishedBesideRemoteOpen"].Id}}',
               1781085600000, '{{Tandem}}', true),
              ('{{Guid.CreateVersion7()}}', '{{TenantA}}', '{{Group}}', 'statespan', '{{Seeds["RemoteOpen"].Id}}',
               1781085600000, '{{Remote}}', false);
            """);
    }

    private static async Task ReadAsync(
        string migrator, Dictionary<string, Row> rows, Dictionary<Guid, (Guid, bool)> links)
    {
        await using var conn = new NpgsqlConnection(migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT id, original_id, source, start_timestamp, end_timestamp, state, deleted_at, deleted_by_user,
                           superseded_by_id, is_duplicate, updated_at, sys_updated_at
                    FROM state_spans;
                    """;
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var name = Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name;
                    rows[name] = new Row(
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.GetDateTime(3),
                        reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                        reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetDateTime(6),
                        reader.GetBoolean(7),
                        reader.IsDBNull(8) ? null : reader.GetGuid(8),
                        reader.GetBoolean(9),
                        reader.GetDateTime(10),
                        reader.GetDateTime(11));
                }
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT record_id, canonical_id, is_primary FROM linked_records WHERE record_type = 'statespan';";
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    links[reader.GetGuid(0)] = (reader.GetGuid(1), reader.GetBoolean(2));
            }
        }
    }
}

/// <inheritdoc cref="MergeTandemExercisesHeldByAnotherWriterFixture"/>
[Trait("Category", "Integration")]
public class MergeTandemExercisesHeldByAnotherWriterTests(MergeTandemExercisesHeldByAnotherWriterFixture fixture)
    : IClassFixture<MergeTandemExercisesHeldByAnotherWriterFixture>
{
    private const string FirstAlreadyRan = MergeTandemExercisesHeldByAnotherWriterFixture.FirstAlreadyRan;
    private const string BothInOrder = MergeTandemExercisesHeldByAnotherWriterFixture.BothInOrder;

    private static Guid Id(string name) => MergeTandemExercisesHeldByAnotherWriterFixture.Seeds[name].Id;

    [Theory]
    [InlineData(FirstAlreadyRan, "RemoteOpen", "FinishedBesideRemoteOpen")]
    [InlineData(BothInOrder, "RemoteOpen", "FinishedBesideRemoteOpen")]
    [InlineData(FirstAlreadyRan, "RemoteOpenInB", "FinishedBesideRemoteOpenInB")]
    [InlineData(BothInOrder, "RemoteOpenInB", "FinishedBesideRemoteOpenInB")]
    public void An_open_exercise_of_another_writer_with_the_copys_start_takes_its_end_and_state_and_keeps_its_source(
        string seededAt, string holder, string finished)
    {
        var database = fixture.Databases[seededAt];
        var kept = database.AfterUp[holder];
        var copy = database.Before[finished];

        kept.OriginalId.Should().Be(database.Before[holder].OriginalId);
        kept.Source.Should().Be(MergeTandemExercisesHeldByAnotherWriterFixture.Remote);
        kept.DeletedAt.Should().BeNull();
        kept.Start.Should().Be(copy.Start);
        kept.End.Should().Be(copy.End);
        kept.State.Should().Be(copy.State);
        kept.UpdatedAt.Should().BeAfter(MergeTandemExercisesHeldByAnotherWriterFixture.Written);
        kept.SysUpdatedAt.Should().BeAfter(MergeTandemExercisesHeldByAnotherWriterFixture.Written);
        SoftDeletedBySystem(database, finished);
    }

    [Theory]
    [InlineData(FirstAlreadyRan)]
    [InlineData(BothInOrder)]
    public void Of_two_copies_the_holder_takes_the_one_that_ends_last_and_both_go(string seededAt)
    {
        var database = fixture.Databases[seededAt];
        var kept = database.AfterUp["RemoteOpenOfTwo"];

        kept.DeletedAt.Should().BeNull();
        kept.End.Should().Be(MergeTandemExercisesHeldByAnotherWriterFixture.LaterEnd);
        kept.State.Should().Be(database.Before["LaterOfTwo"].State);
        SoftDeletedBySystem(database, "EarlierOfTwo");
        SoftDeletedBySystem(database, "LaterOfTwo");
    }

    [Theory]
    [InlineData(FirstAlreadyRan, "RemoteOpenOtherStart")]
    [InlineData(FirstAlreadyRan, "FinishedBesideRemoteOpenOtherStart")]
    [InlineData(FirstAlreadyRan, "RemoteOpenOtherCategory")]
    [InlineData(FirstAlreadyRan, "FinishedBesideRemoteOpenOtherCategory")]
    [InlineData(FirstAlreadyRan, "RemoteEnded")]
    [InlineData(FirstAlreadyRan, "FinishedBesideRemoteEnded")]
    [InlineData(FirstAlreadyRan, "TandemOpen")]
    [InlineData(FirstAlreadyRan, "FinishedBesideTandemOpen")]
    [InlineData(BothInOrder, "RemoteOpenOtherStart")]
    [InlineData(BothInOrder, "FinishedBesideRemoteOpenOtherStart")]
    [InlineData(BothInOrder, "RemoteOpenOtherCategory")]
    [InlineData(BothInOrder, "FinishedBesideRemoteOpenOtherCategory")]
    [InlineData(BothInOrder, "RemoteEnded")]
    [InlineData(BothInOrder, "FinishedBesideRemoteEnded")]
    public void A_holder_that_is_not_the_same_exercise_and_its_copy_are_left_as_they_were(string seededAt, string name)
    {
        var database = fixture.Databases[seededAt];

        database.AfterUp[name].Should().Be(database.Before[name]);
    }

    [Theory]
    [InlineData(FirstAlreadyRan)]
    [InlineData(BothInOrder)]
    public void A_span_superseded_by_a_removed_copy_is_superseded_by_the_holder(string seededAt)
    {
        fixture.Databases[seededAt].AfterUp["SupersededByFinished"].SupersededById.Should().Be(Id("RemoteOpen"));
    }

    [Theory]
    [InlineData(FirstAlreadyRan)]
    [InlineData(BothInOrder)]
    public void A_group_a_removed_copy_headed_is_headed_by_the_holder(string seededAt)
    {
        var database = fixture.Databases[seededAt];
        var group = MergeTandemExercisesHeldByAnotherWriterFixture.Group;

        database.LinksAfterUp[Id("RemoteOpen")].Should().Be((group, true));
        database.LinksAfterUp[Id("FinishedBesideRemoteOpen")].Should().Be((group, false));
        database.AfterUp["RemoteOpen"].IsDuplicate.Should().BeFalse();
    }

    [Theory]
    [InlineData(FirstAlreadyRan)]
    [InlineData(BothInOrder)]
    public void A_second_run_changes_nothing(string seededAt)
    {
        var database = fixture.Databases[seededAt];

        database.AfterSecondUp.Should().BeEquivalentTo(database.AfterUp);
        database.LinksAfterSecondUp.Should().BeEquivalentTo(database.LinksAfterUp);
    }

    [Fact]
    public void Both_orders_leave_the_same_rows()
    {
        WithoutWriteTimes(BothInOrder).Should().BeEquivalentTo(WithoutWriteTimes(FirstAlreadyRan));
        fixture.Databases[BothInOrder].LinksAfterUp.Should().BeEquivalentTo(fixture.Databases[FirstAlreadyRan].LinksAfterUp);
    }

    private Dictionary<string, MergeTandemExercisesHeldByAnotherWriterFixture.Row> WithoutWriteTimes(string seededAt) =>
        fixture.Databases[seededAt].AfterUp
            .Where(entry => !MergeTandemExercisesHeldByAnotherWriterFixture.Seeds[entry.Key].OnlyAfterFirst)
            .ToDictionary(
            entry => entry.Key,
            entry => entry.Value with
            {
                DeletedAt = entry.Value.DeletedAt is null ? null : DateTime.MinValue,
                UpdatedAt = default,
                SysUpdatedAt = default,
            });

    private static void SoftDeletedBySystem(MergeTandemExercisesHeldByAnotherWriterFixture.Database database, string name)
    {
        var row = database.AfterUp[name];
        row.OriginalId.Should().Be(database.Before[name].OriginalId);
        row.DeletedAt.Should().NotBeNull();
        row.DeletedByUser.Should().BeFalse();
        row.SysUpdatedAt.Should().BeAfter(MergeTandemExercisesHeldByAnotherWriterFixture.Written);
    }
}
