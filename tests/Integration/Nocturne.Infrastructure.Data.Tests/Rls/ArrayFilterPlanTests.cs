using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// Statements that filter by an id list, run past their tenth execution on one connection of the
/// runtime pool, which auto-prepares, on tables the planner has no statistics for. Planned for its
/// array (<see cref="ArrayFilterPlans"/>), each is given the array as a value, which PostgreSQL hashes;
/// generic-planned, it is given a parameter, which a filter searches end to end for every row it tests.
/// The plan read is the one each execution ran, sent back by <c>auto_explain</c>.
/// </summary>
/// <remarks>
/// It pins the plan, not the time: the cost of a search by row is the tenant's rows times the ids, which
/// these few thousand rows do not make slow.
/// </remarks>
[Trait("Category", "Integration")]
public class ArrayFilterPlanTests(SourceDeletePlanTests.NeverAnalysedDatabase db)
    : IClassFixture<SourceDeletePlanTests.NeverAnalysedDatabase>, IAsyncLifetime
{
    private const int Groups = 2 * NocturneDbContext.SystemTimestampGroupSize + 1;

    /// <summary>A delete of <see cref="Groups"/> readings stamps three chunks, so four deletes run the stamp twelve times.</summary>
    private const int Deletes = 4;

    private const int Runs = 12;

    public Task InitializeAsync() => db.SendPlansAsNoticesAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ADeleteRepeatedOnOneConnection_PlansEveryArrayFilterForItsArray()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, Groups);
        await using var source = RuntimePool();
        await using var conn = await OpenAsync(source, tenant);
        var plans = Plans(conn);

        for (var run = 0; run < Deletes; run++)
        {
            await using var ctx = Context(conn, tenant);
            await using var transaction = await ctx.Database.BeginTransactionAsync();
            (await ctx.AuditedSoftDeleteAsync(
                ctx.SensorGlucose.Selected(RecordSelector.ForSource("source-a")),
                SystemAuditContext.ForService("test"), "data_source=source-a")).Should().Be(Groups);
            await transaction.RollbackAsync();
        }

        var prepared = await PreparedAsync(conn);
        prepared.Should().Contain(
            p => p.Statement.Contains("SET deleted_at") && p.Custom + p.Generic > 5,
            "the stamp ran twelve times, so it was prepared and planned past PostgreSQL's five custom plans");
        prepared.Where(p => p.Statement.Contains("= ANY (") || p.Statement.Contains("unnest("))
            .Should().OnlyContain(p => p.Generic == 0, "every statement that filters by an array is planned for it");
        var stamp = plans.Last(p => p.Contains("SET deleted_at", StringComparison.Ordinal));
        PlanOf(stamp).Should().Contain("id = ANY ('{", "the last stamp was given its ids as a value: " + stamp)
            .And.NotMatchRegex(@"= ANY \(\$\d", "no array is a parameter: " + stamp);
    }

    [Fact]
    public async Task AFullDeduplicationRun_PlansItsTransactionBeforeItsFirstArrayFilter()
    {
        var statements = await FullRunStatementsAsync(ArrayFilterPlans.HashedArrayLength + 3, RecordType.SensorGlucose);

        var firstArrayFilter = statements.FindIndex(IsArrayFilter);
        firstArrayFilter.Should().BeGreaterThan(-1, "the run filters by the groups it read");
        var firstPlan = statements.FindIndex(IsPlanSetting);
        firstPlan.Should().BeGreaterThan(-1).And.BeLessThan(firstArrayFilter);
    }

    [Fact]
    public async Task AFullDeduplicationRun_OverFewerGroupsThanAHashedArray_SetsNoPlan()
    {
        var statements = await FullRunStatementsAsync(ArrayFilterPlans.HashedArrayLength - 1, RecordType.SensorGlucose);

        statements.Should().NotContain(s => IsPlanSetting(s));
    }

    [Fact]
    public async Task AFullDeduplicationRun_OverFewerGroupsThanAHashedArrayButMoreMembers_PlansBeforeReadingTheirInfo()
    {
        var groups = ArrayFilterPlans.HashedArrayLength - 4;
        (2 * groups).Should().BeGreaterThanOrEqualTo(ArrayFilterPlans.HashedArrayLength);

        var statements = await FullRunStatementsAsync(groups, RecordType.CarbIntake);

        var plan = statements.FindIndex(IsPlanSetting);
        plan.Should().BeGreaterThan(-1, "the record ids of the primaries and their members reach a hashed array");
        statements.FindLastIndex(IsArrayFilter).Should().BeGreaterThan(plan, "the member info read follows the setting");
    }

    [Fact]
    public async Task ALinkerChunkOfAHashedArrayOfRecords_PlansBeforeItsFirstArrayFilter()
    {
        var statements = await LinkerStatementsAsync(ArrayFilterPlans.HashedArrayLength + 3);

        var firstArrayFilter = statements.FindIndex(IsArrayFilter);
        firstArrayFilter.Should().BeGreaterThan(-1, "the chunk asks which of its records are already linked");
        var plan = statements.FindIndex(IsPlanSetting);
        plan.Should().BeGreaterThan(-1).And.BeLessThan(firstArrayFilter);
    }

    [Fact]
    public async Task ALinkerChunkOfFewerRecordsThanAHashedArray_SetsNoPlan()
    {
        var statements = await LinkerStatementsAsync(ArrayFilterPlans.HashedArrayLength - 1);

        statements.Should().Contain(s => IsArrayFilter(s));
        statements.Should().NotContain(s => IsPlanSetting(s));
    }

    [Fact]
    public async Task AnUploadEndingAHashedArrayOfLinkedSpans_PlansBeforeReadingTheirGroups()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = RuntimePool();
        await using var conn = await OpenAsync(source, tenant);
        var start = DateTime.UtcNow.Date;
        var ending = new List<StateSpan>();
        await using (var seed = Context(conn, tenant))
        {
            for (var i = 0; i < ArrayFilterPlans.HashedArrayLength; i++)
            {
                var shown = Illness($"shown-{i}", "source-a", start.AddHours(-i));
                var copy = Illness($"copy-{i}", "source-b", start.AddHours(-i));
                var canonical = Guid.CreateVersion7();
                seed.StateSpans.AddRange(shown, copy);
                seed.LinkedRecords.AddRange(SpanLink(canonical, shown, true), SpanLink(canonical, copy, false));
                var ended = StateSpanMapper.ToDomainModel(shown);
                ended.EndTimestamp = start.AddHours(-i).AddMinutes(30);
                ending.Add(ended);
            }

            await seed.SaveChangesAsync();
        }

        var recorder = new StatementRecorder();
        var options = new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(conn).AddInterceptors(recorder).Options;
        await using var ctx = new NocturneDbContext(options) { TenantId = tenant };
        var repository = new StateSpanRepository(
            ctx.AsFactory(), DeduplicationModules.Linker(ctx.AsFactory()), SystemAuditContext.ForService("test"),
            NullLogger<StateSpanRepository>.Instance);

        await repository.UpdateStateSpansAsync(ending);

        var statements = recorder.All.ToList();
        var plan = statements.FindIndex(IsPlanSetting);
        plan.Should().BeGreaterThan(-1, "the upload ends a hashed array of spans");
        statements.FindIndex(s => IsArrayFilter(s) && s.Contains("linked_records", StringComparison.Ordinal))
            .Should().BeGreaterThan(plan);
        (await ctx.StateSpans.AsNoTracking().CountAsync(s => s.EndTimestamp == null)).Should().Be(0);
    }

    private static StateSpanEntity Illness(string originalId, string source, DateTime start) =>
        StateSpanMapper.ToEntity(new StateSpan
        {
            Category = StateSpanCategory.Illness,
            State = "Active",
            StartTimestamp = start,
            Source = source,
            OriginalId = originalId,
        });

    private static LinkedRecordEntity SpanLink(Guid canonicalId, StateSpanEntity span, bool isPrimary) => new()
    {
        Id = Guid.CreateVersion7(),
        CanonicalId = canonicalId,
        RecordType = RecordTypeKeys.Key(RecordType.StateSpan),
        RecordId = span.Id,
        SourceTimestamp = span.StartTimestamp.ToMills(),
        DataSource = span.Source!,
        IsPrimary = isPrimary,
    };

    private async Task<List<string>> LinkerStatementsAsync(int records)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, records);
        await using var source = RuntimePool();
        await using var conn = await OpenAsync(source, tenant);
        var recorder = new StatementRecorder();
        var options = new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(conn).AddInterceptors(recorder).Options;
        await using var ctx = new NocturneDbContext(options) { TenantId = tenant };
        var stored = await ctx.SensorGlucose.AsNoTracking().Where(g => g.DataSource == "source-a").ToListAsync();
        var inputs = stored
            .Select(g => new DeduplicationInput(g.Id, g.Timestamp.ToMills(), g.DataSource!, MatchCriteriaMapper.From(g)))
            .ToList();
        inputs.Should().HaveCount(records);
        recorder.Clear();

        await DeduplicationModules.Linker(ctx.AsFactory()).DeduplicateBatchAsync(RecordType.SensorGlucose, inputs);
        return recorder.All.ToList();
    }

    private async Task<List<string>> FullRunStatementsAsync(int groups, RecordType recordType)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, groups, recordType);
        await using var source = RuntimePool();
        await using var conn = await OpenAsync(source, tenant);
        var recorder = new StatementRecorder();
        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(recorder)
            .Options) { TenantId = tenant };

        await DeduplicationModules.Reconciler(ctx.AsFactory()).MergeAllAsync(recordType, default);
        return recorder.All.ToList();
    }

    private static bool IsPlanSetting(string statement) =>
        statement.Contains("SET LOCAL plan_cache_mode", StringComparison.Ordinal);

    private static bool IsArrayFilter(string statement) =>
        statement.Contains("= ANY (", StringComparison.Ordinal) || statement.Contains("unnest(", StringComparison.Ordinal);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheGroupLock_RunTwelveTimes_SearchesItsArrayByRowOnlyGenericPlanned(bool planned)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, Groups);
        await using var source = RuntimePool();
        await using var conn = await OpenAsync(source, tenant);
        Guid[] canonicals;
        await using (var read = new NpgsqlCommand("SELECT DISTINCT canonical_id FROM linked_records", conn))
        await using (var reader = await read.ExecuteReaderAsync())
        {
            var list = new List<Guid>();
            while (await reader.ReadAsync())
                list.Add(reader.GetGuid(0));
            canonicals = [.. list];
        }

        var plans = Plans(conn);
        for (var run = 0; run < Runs; run++)
        {
            await using var ctx = Context(conn, tenant);
            await using var transaction = await ctx.Database.BeginTransactionAsync();
            if (planned)
                await ctx.PlanForEachArrayAsync(canonicals.Length, default);
            await DuplicateGroupPrimaries.LockGroupsAsync(ctx, RecordType.SensorGlucose, canonicals, default);
            await transaction.RollbackAsync();
        }

        var lockPlan = PlanOf(plans.Last(p => p.Contains("canonical_id = ANY", StringComparison.Ordinal)));
        var prepared = (await PreparedAsync(conn)).Single(p => p.Statement.Contains("canonical_id = ANY"));
        if (planned)
        {
            prepared.Generic.Should().Be(0);
            lockPlan.Should().Contain("canonical_id = ANY ('{", "the twelfth lock was given its canonicals as a value: " + lockPlan);
        }
        else
        {
            prepared.Generic.Should().BePositive("PostgreSQL keeps a generic plan once its five custom plans cost no less");
            lockPlan.Should().MatchRegex(@"Filter: .*canonical_id = ANY \(\$\d",
                "a scan of the tenant tests each link against the parameter array: " + lockPlan);
        }
    }

    /// <summary>The runtime pool as the API builds it, held to one connection so every run shares a backend.</summary>
    private NpgsqlDataSource RuntimePool() => PostgresRuntimeOptions.BuildRuntimeDataSource(
        new PostgreSqlConfiguration { ConnectionString = db.AppConnectionString, MaxPoolSize = 1 });

    private static async Task<NpgsqlConnection> OpenAsync(NpgsqlDataSource source, Guid tenant)
    {
        var conn = await source.OpenConnectionAsync();
        await conn.PinTenantAsync(tenant);
        return conn;
    }

    private static NocturneDbContext Context(NpgsqlConnection conn, Guid tenant) =>
        new(new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(conn).Options) { TenantId = tenant };

    /// <summary>The plans <c>auto_explain</c> sends back on <paramref name="conn"/> from now on, in order.</summary>
    private static List<string> Plans(NpgsqlConnection conn)
    {
        var plans = new List<string>();
        conn.Notice += (_, e) =>
        {
            if (e.Notice.MessageText.Contains("plan:", StringComparison.Ordinal))
                plans.Add(e.Notice.MessageText);
        };
        return plans;
    }

    /// <summary>The plan's nodes, without the statement text and parameter values logged ahead of them.</summary>
    private static string PlanOf(string notice)
    {
        var lines = notice.Split('\n');
        return string.Join('\n', lines.SkipWhile(l => !l.Contains("(cost=", StringComparison.Ordinal)));
    }

    private static async Task<List<(string Statement, long Generic, long Custom)>> PreparedAsync(NpgsqlConnection conn)
    {
        await using var cmd = new NpgsqlCommand("SELECT statement, generic_plans, custom_plans FROM pg_prepared_statements", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var prepared = new List<(string, long, long)>();
        while (await reader.ReadAsync())
            prepared.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        return prepared;
    }
}
