using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>Records their source deleted, removed by the key they are stored under, on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public class WithdrawUneditedPostgresTests(WithdrawUneditedPostgresTests.Database database)
    : IClassFixture<WithdrawUneditedPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("withdraw_unedited");

    private const string Source = DataSources.GlookoConnector;
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private async Task<Guid> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"withdraw-{tenant:N}", "withdraw-unedited-test");
        return tenant;
    }

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant, [], _ => { });

    private BolusRepository Boluses(Guid tenant) => new(
        new SuppliedContextFactory(() => Context(tenant)), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
        NullLogger<BolusRepository>.Instance);

    private CarbIntakeRepository Carbs(Guid tenant) => new(
        new SuppliedContextFactory(() => Context(tenant)), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
        NullLogger<CarbIntakeRepository>.Instance);

    private BasalInjectionRepository Injections(Guid tenant) => new(
        new SuppliedContextFactory(() => Context(tenant)), new SystemAuditContext(), NullLogger<BasalInjectionRepository>.Instance);

    private static Bolus Bolus(string key, string? legacyId = null, string source = Source) => new()
    {
        Timestamp = Noon,
        DataSource = source,
        SyncIdentifier = key,
        LegacyId = legacyId ?? key,
        Insulin = 10,
    };

    private async Task<List<string?>> LiveAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        return await ctx.Boluses.OrderBy(row => row.LegacyId).Select(row => row.LegacyId).ToListAsync();
    }

    [Fact]
    public async Task Only_the_named_rows_of_the_source_and_the_tenant_go_and_can_be_stored_again()
    {
        var (tenant, other) = (await SeedAsync(), await SeedAsync());
        await Boluses(tenant).BulkCreateAsync([Bolus("a"), Bolus("b"), Bolus("c", source: DataSources.TwiistConnector)], WriteOrigin.Backfill);
        await Boluses(other).BulkCreateAsync([Bolus("a")], WriteOrigin.Backfill);

        var gone = await Boluses(tenant).WithdrawUneditedAsync(Source, ["a", "c", "unknown"], auditedSince: null, WriteOrigin.Live);

        gone.Should().ContainSingle().Which.LegacyId.Should().Be("a");
        (await LiveAsync(tenant)).Should().Equal("b", "c");
        (await LiveAsync(other)).Should().Equal("a");

        await Boluses(tenant).BulkCreateAsync([Bolus("a")], WriteOrigin.Live);
        (await LiveAsync(tenant)).Should().Equal("a", "b", "c");
    }

    [Fact]
    public async Task A_row_that_a_person_changed_stays()
    {
        var tenant = await SeedAsync();
        await Boluses(tenant).BulkCreateAsync([Bolus("a"), Bolus("b")], WriteOrigin.Backfill);
        await using (var ctx = Context(tenant))
        {
            (await ctx.Boluses.SingleAsync(row => row.LegacyId == "a")).EditedFields = [nameof(Core.Models.V4.Bolus.Timestamp)];
            await ctx.SaveChangesAsync();
        }

        (await Boluses(tenant).WithdrawUneditedAsync(Source, ["a", "b"], auditedSince: null, WriteOrigin.Live)).Should().ContainSingle();

        (await LiveAsync(tenant)).Should().Equal("a");
    }

    /// <summary>A bolus whose amount changed keeps its first legacy id beside its new key.</summary>
    [Fact]
    public async Task A_row_is_named_by_its_sync_key_and_by_its_legacy_id_only_without_one()
    {
        var tenant = await SeedAsync();
        await Boluses(tenant).BulkCreateAsync([Bolus("changed", legacyId: "first")], WriteOrigin.Backfill);
        await Carbs(tenant).BulkCreateAsync(
            [new CarbIntake { Timestamp = Noon, DataSource = Source, LegacyId = "food", Carbs = 30 }], WriteOrigin.Backfill);

        (await Boluses(tenant).WithdrawUneditedAsync(Source, ["first"], auditedSince: null, WriteOrigin.Live)).Should().BeEmpty();
        (await Boluses(tenant).WithdrawUneditedAsync(Source, ["changed"], auditedSince: null, WriteOrigin.Live)).Should().ContainSingle();
        (await Carbs(tenant).WithdrawUneditedAsync(Source, ["food"], auditedSince: null, WriteOrigin.Live)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_basal_injection_goes_by_its_key()
    {
        var tenant = await SeedAsync();
        await Injections(tenant).BulkCreateAsync(
            [new BasalInjection { Timestamp = Noon, DataSource = Source, SyncIdentifier = "pen", LegacyId = "pen", Units = 20 }],
            WriteOrigin.Backfill);

        (await Injections(tenant).WithdrawUneditedAsync(Source, ["pen"], auditedSince: null, WriteOrigin.Live)).Should().ContainSingle();
        (await Injections(tenant).WithdrawUneditedAsync(Source, ["pen"], auditedSince: null, WriteOrigin.Live)).Should().BeEmpty();
        (await Injections(tenant).WithdrawUneditedAsync(Source, [], auditedSince: null, WriteOrigin.Live)).Should().BeEmpty();

        await Injections(tenant).BulkCreateAsync(
            [
                new BasalInjection
                {
                    Timestamp = Noon, DataSource = Source, SyncIdentifier = "edited", LegacyId = "edited", Units = 24,
                    EditedFields = [nameof(BasalInjection.Units)],
                },
            ],
            WriteOrigin.Backfill);
        (await Injections(tenant).WithdrawUneditedAsync(Source, ["edited"], auditedSince: null, WriteOrigin.Live)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_whose_commit_landed_without_an_answer_still_names_its_rows()
    {
        var tenant = await SeedAsync();
        await Boluses(tenant).BulkCreateAsync([Bolus("a")], WriteOrigin.Backfill);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, () => Task.CompletedTask);
        var retrying = new BolusRepository(
            new SuppliedContextFactory(() => TestContexts.Context(
                database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))),
            Mock.Of<IDuplicateLinker>(), new SystemAuditContext(), NullLogger<BolusRepository>.Instance);

        var gone = await retrying.WithdrawUneditedAsync(Source, ["a"], auditedSince: null, WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        gone.Should().ContainSingle();
    }

    /// <summary>The line of the source's own food entry goes with its carbs. Food from anywhere else keeps them.</summary>
    /// <param name="entryOf">The source of the entry matched to the carbs, or null for a line without one.</param>
    /// <param name="lineHasItsId">Whether the line has the id of the entry. An older one does not.</param>
    /// <param name="lineCarbs">The carbs of the line, where the entry has 30.</param>
    /// <param name="twice">Whether a person added the same food once more.</param>
    [Theory]
    [InlineData(null, false, 30, false, 0)]
    [InlineData(Source, true, 30, false, 1)]
    [InlineData(Source, true, 20, false, 1)]
    [InlineData(Source, true, 30, true, 0)]
    [InlineData(Source, false, 30, false, 1)]
    [InlineData(Source, false, 20, false, 0)]
    [InlineData(Source, false, 30, true, 0)]
    [InlineData(DataSources.MyFitnessPalConnector, true, 30, false, 0)]
    [InlineData(DataSources.MyFitnessPalConnector, false, 30, false, 0)]
    public async Task Carbs_stay_when_food_was_added_that_is_not_the_source_s_own(
        string? entryOf, bool lineHasItsId, int lineCarbs, bool twice, int gone)
    {
        var tenant = await SeedAsync();
        await Carbs(tenant).BulkCreateAsync(
            [new CarbIntake { Timestamp = Noon, DataSource = Source, LegacyId = "food", Carbs = 30 }], WriteOrigin.Backfill);
        await using (var ctx = Context(tenant))
        {
            var intake = (await ctx.CarbIntakes.SingleAsync()).Id;
            var entry = Guid.CreateVersion7();
            foreach (var id in new[] { lineHasItsId ? entry : Guid.CreateVersion7(), Guid.CreateVersion7() }.Take(twice ? 2 : 1))
                ctx.Add(new TreatmentFoodEntity { Id = id, TenantId = tenant, CarbIntakeId = intake, Carbs = lineCarbs, Portions = 1 });
            if (entryOf is not null)
                ctx.Add(new ConnectorFoodEntryEntity
                {
                    Id = entry,
                    TenantId = tenant,
                    ConnectorSource = entryOf,
                    ExternalEntryId = "entry",
                    ConsumedAt = Noon,
                    Carbs = 30,
                    Status = ConnectorFoodEntryStatus.Matched,
                    MatchedCarbIntakeId = intake,
                });
            await ctx.SaveChangesAsync();
        }

        (await Carbs(tenant).WithdrawUneditedAsync(Source, ["food"], auditedSince: null, WriteOrigin.Live)).Should().HaveCount(gone);
    }
}
