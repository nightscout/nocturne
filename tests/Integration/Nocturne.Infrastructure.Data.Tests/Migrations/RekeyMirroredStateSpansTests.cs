using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RekeyMirroredStateSpans</c> on a real PostgreSQL as the migrator over two tenants holding the Nocturne
/// Remote connector's spans live, deleted by a sweep and by a person, under a uuid in upper case, under one uuid in
/// two cases and under no key, its recreation blocks, one of them under one uuid in two cases, and rows and blocks
/// it must leave alone, then runs it again.
/// </summary>
public class RekeyMirroredStateSpansFixture : IAsyncLifetime
{
    internal const string Previous = "20261218164016_AddWriteBackSentFingerprintToEntriesAndActivities";

    internal const string Tandem = "tconnectsync-connector";
    internal const string Remote = "nocturne-remote-connector";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116100");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226100");

    internal static readonly DateTime Written = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);

    internal const string Uuid = "0196A0B2-7C3D-7E4F-8A9B-0C1D2E3F4A5B";
    internal const string PairUuid = "0196A0B2-7C3D-7E4F-8A9B-0C1D2E3F6100";
    internal const string BlockPairUuid = "0196A0B2-7C3D-7E4F-8A9B-0C1D2E3F6101";

    /// <summary>An id whose prefixed key is exactly as long as <c>original_id</c> holds (255).</summary>
    internal const string LongestThatFits =
        "tandem_long_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    /// <summary>An id one character too long to take the prefix within <c>original_id</c>.</summary>
    internal const string TooLongToPrefix =
        "tandem_long_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        + "b";

    internal static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("Live", TenantA, Remote, "tandem_usermode_1300"),
        new Seed("SweptBesideALocalRow", TenantA, Remote, "tandem_usermode_1400", Deleted: true),
        new Seed("LocalRow", TenantA, Tandem, "tandem_usermode_1400"),
        new Seed("DeletedByAPerson", TenantA, Remote, "tandem_usermode_1450", Deleted: true, ByUser: true),
        new Seed("DeletedByAPersonUnblocked", TenantA, Remote, "tandem_usermode_1460", Deleted: true, ByUser: true),
        new Seed("UpperCaseUuid", TenantA, Remote, Uuid),
        new Seed("PairUpperCase", TenantA, Remote, PairUuid),
        new Seed("PairLowerCase", TenantA, Remote, PairUuid.ToLowerInvariant()),
        new Seed("MotionFromTheActivityCrawl", TenantA, Remote, "tandem_motion_1900", Category: "Motion"),
        new Seed("LongestThatFits", TenantA, Remote, LongestThatFits),
        new Seed("TooLongToPrefix", TenantA, Remote, TooLongToPrefix),
        new Seed("NoKey", TenantA, Remote, null),
        new Seed("Profile", TenantA, Remote, "aaps_profile_1", Category: "Profile"),
        new Seed("SentUpstream", TenantA, Remote, "tandem_usermode_1475", SentFingerprint: "sent"),
        new Seed("HolderOfTheNewKey", TenantA, Remote, "nocturneremote_tandem_usermode_1500"),
        new Seed("NewKeyHeld", TenantA, Remote, "tandem_usermode_1500"),
        new Seed("LiveInB", TenantB, Remote, "tandem_usermode_1300"),
    }.ToDictionary(seed => seed.Name);

    internal static readonly BlockSeed[] BlockSeeds =
    [
        new(TenantA, Remote, "tandem_usermode_1450"),
        new(TenantA, Remote, Uuid),
        new(TenantA, Tandem, "tandem_usermode_1600"),
        new(TenantA, Remote, "tandem_usermode_1700"),
        new(TenantA, Remote, "nocturneremote_tandem_usermode_1700"),
        new(TenantA, Remote, "tandem_usermode_1800"),
        new(TenantA, Remote, BlockPairUuid),
        new(TenantA, Remote, BlockPairUuid.ToLowerInvariant()),
        new(TenantB, Remote, "tandem_usermode_1450"),
    ];

    internal string Migrator { get; private set; } = string.Empty;
    internal string App { get; private set; } = string.Empty;
    internal Dictionary<string, Row> Before { get; } = [];
    internal Dictionary<string, Row> AfterUp { get; } = [];
    internal Dictionary<string, Row> AfterSecondUp { get; } = [];
    internal HashSet<(Guid Tenant, string Source, string Key)> BlocksAfterUp { get; } = [];
    internal HashSet<(Guid Tenant, string Source, string Key)> BlocksAfterSecondUp { get; } = [];

    internal sealed record Seed(
        string Name, Guid Tenant, string Source, string? OriginalId, bool Deleted = false, bool ByUser = false,
        string Category = "Exercise", string? SentFingerprint = null)
    {
        public Guid Id { get; } = Guid.CreateVersion7();
    }

    internal sealed record BlockSeed(Guid Tenant, string Source, string Key);

    internal sealed record Row(string? OriginalId, string? Source, DateTime? DeletedAt, DateTime SysUpdatedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "rekey_mirrored_spans");
        Migrator = database.MigratorConnectionString;
        App = database.AppConnectionString;

        await SeedAsync();
        await ReadAsync(Before, []);
        await MigrateToAsync(null);
        await ReadAsync(AfterUp, BlocksAfterUp);
        await MigrateToAsync(Previous);
        await MigrateToAsync(null);
        await ReadAsync(AfterSecondUp, BlocksAfterSecondUp);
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
        await conn.SeedTenantAsync(TenantA, "tenant-a-6100", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6100", "Tenant B");

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            foreach (var seed in Seeds.Values.Where(seed => seed.Tenant == tenant))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO state_spans
                      (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp,
                       deleted_at, deleted_by_user, write_back_sent_fingerprint, is_duplicate,
                       created_at, updated_at, sys_updated_at)
                    VALUES (@id, @tenant, @category, 'Exercise', @source, @originalId, @start, @end,
                            @deletedAt, @byUser, @sent, false, @written, @written, @written);
                    """;
                cmd.Parameters.AddWithValue("id", seed.Id);
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("category", seed.Category);
                cmd.Parameters.AddWithValue("source", seed.Source);
                cmd.Parameters.AddWithValue("originalId", (object?)seed.OriginalId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("start", Start);
                cmd.Parameters.AddWithValue("end", Start.AddHours(1));
                cmd.Parameters.AddWithValue("deletedAt", seed.Deleted ? Written : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("byUser", seed.ByUser);
                cmd.Parameters.AddWithValue("sent", (object?)seed.SentFingerprint ?? DBNull.Value);
                cmd.Parameters.AddWithValue("written", Written);
                await cmd.ExecuteNonQueryAsync();
            }

            foreach (var block in BlockSeeds.Where(block => block.Tenant == tenant))
                await conn.ExecuteAsync(
                    """
                    INSERT INTO recreation_blocks (tenant_id, record_table, key_kind, key, data_source, deleted_at)
                    VALUES (@tenant, 'state_spans', 'legacy_id', @key, @source, @written)
                    """,
                    ("tenant", tenant), ("key", block.Key), ("source", block.Source), ("written", Written));
        }
    }

    private async Task ReadAsync(Dictionary<string, Row> rows, HashSet<(Guid, string, string)> blocks)
    {
        await using var conn = new NpgsqlConnection(Migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, original_id, source, deleted_at, sys_updated_at FROM state_spans;";
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    rows[Seeds.Values.Single(seed => seed.Id == reader.GetGuid(0)).Name] = new Row(
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                        reader.GetDateTime(4));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT data_source, key FROM recreation_blocks
                    WHERE record_table = 'state_spans' AND key_kind = 'legacy_id';
                    """;
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    blocks.Add((tenant, reader.GetString(0), reader.GetString(1)));
            }
        }
    }
}

/// <inheritdoc cref="RekeyMirroredStateSpansFixture"/>
[Trait("Category", "Integration")]
public class RekeyMirroredStateSpansTests(RekeyMirroredStateSpansFixture fixture)
    : IClassFixture<RekeyMirroredStateSpansFixture>
{
    private const string Remote = RekeyMirroredStateSpansFixture.Remote;
    private const string Tandem = RekeyMirroredStateSpansFixture.Tandem;
    private static readonly Guid TenantA = RekeyMirroredStateSpansFixture.TenantA;
    private static readonly Guid TenantB = RekeyMirroredStateSpansFixture.TenantB;

    [Theory]
    [InlineData("Live", "nocturneremote_tandem_usermode_1300")]
    [InlineData("SweptBesideALocalRow", "nocturneremote_tandem_usermode_1400")]
    [InlineData("DeletedByAPerson", "nocturneremote_tandem_usermode_1450")]
    [InlineData("DeletedByAPersonUnblocked", "nocturneremote_tandem_usermode_1460")]
    [InlineData("UpperCaseUuid", "nocturneremote_0196a0b2-7c3d-7e4f-8a9b-0c1d2e3f4a5b")]
    [InlineData("MotionFromTheActivityCrawl", "nocturneremote_tandem_motion_1900")]
    [InlineData("LiveInB", "nocturneremote_tandem_usermode_1300")]
    [InlineData("LongestThatFits", "nocturneremote_" + RekeyMirroredStateSpansFixture.LongestThatFits)]
    public void A_mirrored_span_takes_the_connectors_key(string name, string key)
    {
        var row = fixture.AfterUp[name];

        row.OriginalId.Should().Be(key);
        row.DeletedAt.Should().Be(fixture.Before[name].DeletedAt);
        row.SysUpdatedAt.Should().Be(RekeyMirroredStateSpansFixture.Written, "a rekey announces no row to v3");
    }

    [Fact]
    public void A_mirrored_span_with_no_key_is_keyed_by_its_row_id()
    {
        fixture.AfterUp["NoKey"].OriginalId.Should().Be($"nocturneremote_{RekeyMirroredStateSpansFixture.Seeds["NoKey"].Id}");
    }

    [Theory]
    [InlineData("LocalRow")]
    [InlineData("Profile")]
    [InlineData("SentUpstream")]
    [InlineData("HolderOfTheNewKey")]
    [InlineData("NewKeyHeld")]
    [InlineData("TooLongToPrefix")]
    public void A_row_the_rekey_does_not_cover_or_whose_new_key_a_live_row_holds_keeps_its_key(string name)
    {
        fixture.AfterUp[name].Should().Be(fixture.Before[name]);
    }

    [Fact]
    public void Of_two_live_rows_whose_ids_are_one_uuid_in_two_cases_one_takes_the_key_and_the_other_keeps_its_own()
    {
        var pair = new[] { "PairUpperCase", "PairLowerCase" };

        pair.Select(name => fixture.AfterUp[name].OriginalId).Should().ContainSingle(
            key => key == $"nocturneremote_{RekeyMirroredStateSpansFixture.PairUuid.ToLowerInvariant()}");
        pair.Should().ContainSingle(name => fixture.AfterUp[name] == fixture.Before[name]);
    }

    [Fact]
    public void Every_block_stays_a_mirrored_block_gains_a_twin_under_its_new_key_and_a_person_delete_blocks_its_old_key()
    {
        var pairLower = RekeyMirroredStateSpansFixture.BlockPairUuid.ToLowerInvariant();
        fixture.BlocksAfterUp.Should().BeEquivalentTo(new[]
        {
            (TenantA, Remote, "tandem_usermode_1450"),
            (TenantA, Remote, "nocturneremote_tandem_usermode_1450"),
            (TenantA, Remote, "tandem_usermode_1460"),
            (TenantA, Remote, "nocturneremote_tandem_usermode_1460"),
            (TenantA, Remote, RekeyMirroredStateSpansFixture.Uuid),
            (TenantA, Remote, "nocturneremote_0196a0b2-7c3d-7e4f-8a9b-0c1d2e3f4a5b"),
            (TenantA, Tandem, "tandem_usermode_1600"),
            (TenantA, Remote, "tandem_usermode_1700"),
            (TenantA, Remote, "nocturneremote_tandem_usermode_1700"),
            (TenantA, Remote, "tandem_usermode_1800"),
            (TenantA, Remote, "nocturneremote_tandem_usermode_1800"),
            (TenantA, Remote, RekeyMirroredStateSpansFixture.BlockPairUuid),
            (TenantA, Remote, pairLower),
            (TenantA, Remote, $"nocturneremote_{pairLower}"),
            (TenantB, Remote, "tandem_usermode_1450"),
            (TenantB, Remote, "nocturneremote_tandem_usermode_1450"),
        });
    }

    [Theory]
    [InlineData("tandem_usermode_1460", 0)]
    [InlineData("tandem_usermode_1800", 0)]
    [InlineData("tandem_usermode_2000", 1)]
    public async Task A_local_connectors_write_after_the_rekey_is_refused_only_under_a_key_a_person_deleted_through_the_mirror(
        string key, long written)
    {
        await using (var provider = TenantReaderData.BuildProvider(fixture.App))
        await using (var scope = provider.CreateAsyncScope())
        {
            TenantReaderData.Resolve(scope.ServiceProvider, TenantA);
            var repository = new StateSpanRepository(
                scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(),
                new Mock<IDuplicateLinker>().Object,
                new TestAuditActor(),
                NullLogger<StateSpanRepository>.Instance);

            await repository.UpsertStateSpanAsync(new StateSpan
            {
                OriginalId = key,
                Source = Tandem,
                Category = StateSpanCategory.Exercise,
                State = "Exercise",
                StartTimestamp = RekeyMirroredStateSpansFixture.Start,
                EndTimestamp = RekeyMirroredStateSpansFixture.Start.AddHours(1),
            }, WriteOrigin.Live);
        }

        await using var conn = new NpgsqlConnection(fixture.Migrator);
        await conn.OpenAsync();
        await conn.PinTenantAsync(TenantA);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM state_spans WHERE original_id = @key AND deleted_at IS NULL;";
        cmd.Parameters.AddWithValue("key", key);
        ((long)(await cmd.ExecuteScalarAsync())!).Should().Be(written, "a key nobody deleted is written");
    }

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
        fixture.BlocksAfterSecondUp.Should().BeEquivalentTo(fixture.BlocksAfterUp);
    }
}
