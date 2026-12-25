using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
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
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var plans = Plans(conn);

        for (var run = 0; run < Deletes; run++)
        {
            await using var ctx = TestContexts.ContextOver(conn, tenant);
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
    public async Task ARestoreRepeatedOnOneConnection_PlansEveryArrayFilterForItsArray()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, Groups);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        Guid[] deleted;
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            await seed.SensorGlucose.Where(g => g.DataSource == "source-a")
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.DeletedAt, DateTime.UtcNow));
            deleted = await seed.SensorGlucose.IncludingDeleted().Where(g => g.DeletedAt != null).Select(g => g.Id).ToArrayAsync();
        }

        await EveryArrayIsPlannedForAsync(conn, tenant, async ctx =>
            (await ctx.RestoreDeletedGroupAsync<SensorGlucoseEntity>(deleted, "SensorGlucose")).Restored.Should().HaveCount(Groups));
    }

    [Fact]
    public async Task AFlagRepairRepeatedOnOneConnection_PlansEveryArrayFilterForItsArray()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, Groups);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        Guid[] copies;
        await using (var seed = TestContexts.ContextOver(conn, tenant))
            copies = await seed.SensorGlucose.Where(g => g.DataSource == "source-b").Select(g => g.Id).ToArrayAsync();

        await EveryArrayIsPlannedForAsync(conn, tenant, async ctx =>
            (await DuplicateGroupPrimaries.RepairFlagsAsync(ctx, RecordType.SensorGlucose, copies, default)).Should().Be(Groups));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStreamHistoryWalkPastItsTenthPage_PlansEveryArrayFilterForItsArray(bool stamp)
    {
        const int pageSize = 100;
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, Runs * pageSize);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await using var ctx = TestContexts.ContextOver(conn, tenant);
        await ctx.SensorGlucose.Where(g => g.DataSource == "source-b").ExecuteDeleteAsync();
        await ctx.SensorGlucose.ExecuteUpdateAsync(s => s.SetProperty(g => g.IsSecondaryStream, true));

        (await GlucoseStreamFlags.RecomputeHistoryAsync(ctx, pageSize, stamp, default)).Should().Be(Runs * pageSize);

        await EveryArrayWasPlannedForAsync(conn);
    }

    [Fact]
    public async Task AHardDeletePastItsTenthPage_PlansEveryArrayFilterForItsArray()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, ArrayFilterPlans.HashedArrayLength);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);

        await EveryArrayIsPlannedForAsync(conn, tenant, async ctx =>
            (await ctx.AuditedExecuteDeleteAsync(ctx.SensorGlucose.Where(g => g.DataSource == "source-a"), new TestAuditActor()))
                .Should().Be(ArrayFilterPlans.HashedArrayLength));
    }

    [Fact]
    public async Task AReconcileBatchRepeatedOnOneConnection_PlansEveryArrayFilterForItsArray()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, ArrayFilterPlans.HashedArrayLength);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        HashSet<Guid> candidates;
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            await seed.SensorGlucose.ExecuteUpdateAsync(s => s.SetProperty(g => g.Mgdl, 100));
            await seed.LinkedRecords.Where(l => l.DataSource == "source-b").ExecuteUpdateAsync(s => s
                .SetProperty(l => l.CanonicalId, l => l.RecordId)
                .SetProperty(l => l.IsPrimary, true));
            candidates = [.. await seed.LinkedRecords.Select(l => l.CanonicalId).ToListAsync()];
        }

        await EveryArrayIsPlannedForAsync(conn, tenant, async ctx =>
            (await DeduplicationModules.Reconciler(ctx.AsFactory()).MergeDuplicateGroupsAsync(
                RecordType.SensorGlucose, candidates, default)).Should().Be(ArrayFilterPlans.HashedArrayLength));
    }

    /// <summary>Runs <paramref name="work"/> <see cref="Runs"/> times on <paramref name="conn"/>, each rolled back.</summary>
    private static async Task EveryArrayIsPlannedForAsync(NpgsqlConnection conn, Guid tenant, Func<NocturneDbContext, Task> work)
    {
        for (var run = 0; run < Runs; run++)
        {
            await using var ctx = TestContexts.ContextOver(conn, tenant);
            await using var transaction = await ctx.Database.BeginTransactionAsync();
            await work(ctx);
            await transaction.RollbackAsync();
        }

        await EveryArrayWasPlannedForAsync(conn);
    }

    private static async Task EveryArrayWasPlannedForAsync(NpgsqlConnection conn)
    {
        var filters = (await PreparedAsync(conn)).Where(p => IsArrayFilter(p.Statement)).ToList();
        filters.Should().Contain(p => p.Custom + p.Generic > 5, "a statement was planned past PostgreSQL's five custom plans")
            .And.OnlyContain(p => p.Generic == 0, "every statement that filters by an array is planned for it");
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
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var start = DateTime.UtcNow.Date;
        var ending = new List<StateSpan>();
        await using (var seed = TestContexts.ContextOver(conn, tenant))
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
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
        var repository = new StateSpanRepository(
            ctx.AsFactory(), DeduplicationModules.Linker(ctx.AsFactory()), SystemAuditContext.ForService("test"),
            NullLogger<StateSpanRepository>.Instance);

        await repository.UpdateStateSpansAsync(ending, WriteOrigin.Live);

        var statements = recorder.All.ToList();
        var plan = statements.FindIndex(IsPlanSetting);
        plan.Should().BeGreaterThan(-1, "the upload ends a hashed array of spans");
        statements.FindIndex(s => IsArrayFilter(s) && s.Contains("linked_records", StringComparison.Ordinal))
            .Should().BeGreaterThan(plan);
        (await ctx.StateSpans.AsNoTracking().CountAsync(s => s.EndTimestamp == null)).Should().Be(0);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength + 1, 1)]
    [InlineData(ArrayFilterPlans.HashedArrayLength, 1)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, 0)]
    public async Task ReadingTheSurvivorsOfAHashedArrayOfEvents_PlansBeforeReadingTheirGroups(int events, int planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            seed.DeviceEvents.AddRange(Enumerable.Range(0, events).Select(i => new DeviceEventEntity
            {
                Id = Guid.CreateVersion7(),
                Timestamp = DateTime.UtcNow.AddMinutes(-i),
                EventType = nameof(DeviceEventType.SiteChange),
                LegacyId = $"event-{i}",
            }));
            await seed.SaveChangesAsync();
        }

        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);

        (await DuplicateGroupPrimaries.ReadSurvivorsAsync(
                ctx, RecordType.DeviceEvent, ctx.DeviceEvents.AsNoTracking(), (survivors, token) => survivors.CountAsync(token), default))
            .Should().Be(events);

        PlannedBeforeTheGroupRead(recorder.All.ToList(), planned);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength + 1, 1)]
    [InlineData(ArrayFilterPlans.HashedArrayLength, 1)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, 0)]
    public async Task ShowingAHashedArrayOfCopiesOnce_PlansBeforeReadingTheirGroups(int groups, int planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await SeedSpanGroupsAsync(conn, tenant, groups);
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            await seed.Database.ExecuteSqlAsync($"UPDATE state_spans SET is_duplicate = true WHERE original_id LIKE 'copy-%'");
        }

        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
        var spans = ctx.StateSpans.AsNoTracking();

        (await DuplicateGroupServing.ReadShownOnceAsync(
                ctx, spans, spans, keepDeleted: false, (shown, token) => shown.CountAsync(token), default))
            .Should().Be(groups);

        PlannedBeforeTheGroupRead(recorder.All.ToList(), planned);
    }

    [Fact]
    public async Task ServingALongPageRepeatedOnOneConnection_PlansEveryLookupForItsArray()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, ArrayFilterPlans.PlannedLookupLength);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var page = await PrimariesAsync(conn, tenant);
        var plans = Plans(conn);

        for (var run = 0; run < Runs; run++)
        {
            await using var ctx = TestContexts.ContextOver(conn, tenant);
            await ServeAsync(ctx, page);
        }

        var lookups = (await PreparedAsync(conn)).Where(p => p.Statement.Contains("= ANY (")).ToList();
        lookups.Should().HaveCount(3, "the groups, their links and their members are each read by an array")
            .And.OnlyContain(p => p.Custom > 5 && p.Generic == 0, "each ran past PostgreSQL's five custom plans and was planned for its array");
        foreach (var column in new[] { "record_id", "canonical_id" })
        {
            var plan = PlanOf(plans.Last(p => p.Contains($"l.{column} = ANY", StringComparison.Ordinal)));
            plan.Should().Contain($"{column} = ANY ('{{", "the last lookup was given its ids as a value: " + plan)
                .And.NotMatchRegex(@"= ANY \(\$\d", "no array is a parameter: " + plan);
        }
    }

    [Theory]
    [InlineData(ArrayFilterPlans.PlannedLookupLength, 1)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength / 2, 1)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength / 2 - 1, 0)]
    public async Task ServingAPage_PlansOnceWhenItsIdsOrTheirMembersAreALongList(int groups, int planned)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, groups);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var page = await PrimariesAsync(conn, tenant);
        var recorder = new StatementRecorder();
        var transactions = new TransactionCounter();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder, transactions);

        await ServeAsync(ctx, page);

        var statements = recorder.All.ToList();
        statements.Count(IsPlanSetting).Should().Be(planned, $"the page has {groups} ids and their groups {2 * groups} members");
        transactions.Started.Should().Be(planned);
        if (planned > 0)
            statements.FindIndex(IsPlanSetting).Should().BeLessThan(
                statements.FindIndex(s => IsArrayFilter(s) && s.Contains("FROM sensor_glucose", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(ArrayFilterPlans.PlannedLookupLength, 1)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength - 1, 0)]
    public async Task ReadingTheLinksOfALongList_PlansBeforeReadingTheirGroups(int groups, int planned)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, groups);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        Guid[] ids = [.. (await PrimariesAsync(conn, tenant)).Select(r => r.Id)];
        var recorder = new StatementRecorder();
        var transactions = new TransactionCounter();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder, transactions);

        (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.SensorGlucose, ids, default)).Should().HaveCount(2 * groups);

        PlannedBeforeTheGroupRead(recorder.All.ToList(), planned);
        transactions.Started.Should().Be(planned);
    }

    [Fact]
    public async Task ServingALongPageInAnOpenTransaction_LeavesItsPlanSettingAlone()
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, ArrayFilterPlans.PlannedLookupLength);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var page = await PrimariesAsync(conn, tenant);
        var recorder = new StatementRecorder();
        var transactions = new TransactionCounter();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder, transactions);
        await using var transaction = await ctx.Database.BeginTransactionAsync();

        await ServeAsync(ctx, page);

        recorder.All.Should().NotContain(s => IsPlanSetting(s));
        transactions.Started.Should().Be(1, "the lookups join the transaction that is open");
        ctx.Database.CurrentTransaction.Should().BeSameAs(transaction);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, true, false)]
    [InlineData(ArrayFilterPlans.HashedArrayLength, true, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength / 2 + 1, true, false)]
    [InlineData(ArrayFilterPlans.HashedArrayLength / 2 + 1, true, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength / 2, false, false)]
    [InlineData(ArrayFilterPlans.HashedArrayLength / 2, false, true)]
    public async Task DeletingEveryCopyOfAHashedArray_PlansBeforeReadingTheirGroups(int groups, bool planned, bool withIds)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, groups);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var transactions = new TransactionCounter();
        var plans = new PlanWatch(transactions);
        await using var ctx = TestContexts.ContextOver(conn, tenant, transactions, plans);
        var rows = ctx.SensorGlucose.Where(g => g.DataSource == "source-a");
        var audit = SystemAuditContext.ForService("test");

        var deleted = withIds
            ? (await ctx.AuditedSoftDeleteWithIdsAsync(rows, audit, "test", DuplicateDelete.EveryCopy)).Count
            : await ctx.AuditedSoftDeleteAsync(rows, audit, "test", DuplicateDelete.EveryCopy);

        deleted.Should().Be(2 * groups);
        PlannedFrom(plans, groups, planned, ArrayFilterPlans.HashedArrayLength);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, 1, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength / 2 + 1, 2, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, 1, false)]
    public async Task APersonsDeleteOfAHashedArrayOfChanges_PlansItsOpenTransactionOnceBeforeReadingTheirGroups(
        int changes, int copiesOfEach, bool planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            for (var i = 0; i < changes; i++)
            {
                var canonical = Guid.CreateVersion7();
                for (var member = 0; member <= copiesOfEach; member++)
                {
                    var change = new DeviceEventEntity
                    {
                        Id = Guid.CreateVersion7(),
                        Timestamp = DateTime.UtcNow.AddDays(-i),
                        EventType = nameof(DeviceEventType.ReservoirChange),
                        LegacyId = $"change-{i}-{member}",
                        DataSource = $"source-{member}",
                    };
                    seed.DeviceEvents.Add(change);
                    seed.LinkedRecords.Add(new LinkedRecordEntity
                    {
                        Id = Guid.CreateVersion7(),
                        CanonicalId = canonical,
                        RecordType = RecordTypeKeys.Key(RecordType.DeviceEvent),
                        RecordId = change.Id,
                        SourceTimestamp = change.Timestamp.ToMills(),
                        DataSource = change.DataSource!,
                        IsPrimary = member == 0,
                    });
                }
            }

            await seed.SaveChangesAsync();
        }

        var transactions = new TransactionCounter();
        var plans = new PlanWatch(transactions);
        await using var ctx = TestContexts.ContextOver(conn, tenant, transactions, plans);
        await using var transaction = await ctx.Database.BeginTransactionAsync();

        (await DeviceEventRepository.PersonsDeletesOfAsync(ctx, ctx.DeviceEvents.Where(e => e.DataSource == "source-0"), default))
            .Should().ContainSingle().Which.Duplicates.Should().Be(DuplicateDelete.EveryCopy);

        plans.Settings.Should().Be(planned ? 1 : 0);
        transactions.Started.Should().Be(1, "the read joins the transaction of the delete");
        PlannedFrom(plans, changes, planned, ArrayFilterPlans.HashedArrayLength);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.PlannedLookupLength, true)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength / 2, true)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength / 2 - 1, false)]
    public async Task ServingAPageOfDeletedSpans_PlansTheReadOfTheGroupsTheyWereIn(int groups, bool planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await SeedSpanGroupsAsync(conn, tenant, groups);
        List<StateSpanEntity> page;
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            await seed.Database.ExecuteSqlAsync($"UPDATE state_spans SET deleted_at = now()");
            page = await seed.StateSpans.IncludingDeleted().AsNoTracking().Where(s => s.Source == "source-a").ToListAsync();
        }

        page.Should().HaveCount(groups);
        var transactions = new TransactionCounter();
        var plans = new PlanWatch(transactions);
        await using var ctx = TestContexts.ContextOver(conn, tenant, transactions, plans);

        (await DuplicateGroupServing.ServeRowsAsync(ctx, page, default)).Should().HaveCount(groups).And.NotContainNulls();

        PlannedFrom(plans, groups, planned, ArrayFilterPlans.PlannedLookupLength);
        transactions.Started.Should().Be(planned ? 2 : 0, "the live members and the deleted ones are each looked up");
    }

    [Theory]
    [InlineData(ArrayFilterPlans.PlannedLookupLength, 0, 1)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength / 2, 0, 2)]
    [InlineData(ArrayFilterPlans.PlannedLookupLength / 2 - 1, 0, 0)]
    [InlineData(0, ArrayFilterPlans.PlannedLookupLength, 1)]
    [InlineData(0, ArrayFilterPlans.PlannedLookupLength - 1, 0)]
    public async Task ReachingALongListOfSpans_PlansEveryReadOfThem(int groups, int unlinked, int lookups)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await SeedSpanGroupsAsync(conn, tenant, groups);
        Guid[] named;
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            seed.StateSpans.AddRange(Enumerable.Range(0, unlinked)
                .Select(i => Illness($"unlinked-{i}", "source-a", DateTime.UtcNow.Date.AddHours(-i))));
            await seed.SaveChangesAsync();
            named = await seed.StateSpans.Where(s => s.Source == "source-a").Select(s => s.Id).ToArrayAsync();
        }

        named.Should().HaveCount(groups + unlinked);
        var transactions = new TransactionCounter();
        var plans = new PlanWatch(transactions);
        await using var ctx = TestContexts.ContextOver(conn, tenant, transactions, plans);

        (await DuplicateGroupServing.ReachedSpansAsync(ctx, named, ctx.StateSpans.AsNoTracking(), default))
            .Keys.Should().BeEquivalentTo(named);

        PlannedFrom(plans, named.Length, lookups > 0, ArrayFilterPlans.PlannedLookupLength);
        transactions.Started.Should().Be(lookups);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, 1)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, 0)]
    public async Task AuditingAPageOfFlags_PlansTheReadOfItsIds(int spans, int planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            seed.StateSpans.AddRange(Enumerable.Range(0, spans)
                .Select(i => Illness($"flagged-{i}", "source-a", DateTime.UtcNow.Date.AddHours(-i))));
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlAsync($"UPDATE state_spans SET is_duplicate = true");
        }

        var transactions = new TransactionCounter();
        var plans = new PlanWatch(transactions);
        await using var ctx = TestContexts.ContextOver(conn, tenant, transactions, plans);
        var disagreeing = 0;
        await foreach (var page in DuplicateGroupPrimaries.DisagreeingPagesAsync(
            ctx, RecordType.StateSpan, DuplicateGroupPrimaries.AuditPageSize, default))
        {
            disagreeing += page.Length;
            ctx.Database.CurrentTransaction.Should().BeNull("the caller repairs the page on this context");
        }

        disagreeing.Should().Be(spans, "a flagged span with no link disagrees");
        PlannedFrom(plans, spans, planned > 0, ArrayFilterPlans.HashedArrayLength);
        transactions.Started.Should().Be(planned);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength / 2, false)]
    public async Task AReconcileBatch_PlansBeforeReadingThePrimariesOfItsCandidates(int groups, bool planned)
    {
        var statements = await StatementsOverAgedLinksAsync(
            groups, reconciled: false, reconciler => reconciler.ReconcileNewLinksAsync(1000, 1, null));

        PlannedFirst(statements, planned);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, false)]
    public async Task APrunedPageOfLinks_PlansBeforeDeletingByItsIds(int groups, bool planned)
    {
        var statements = await StatementsOverAgedLinksAsync(
            groups, reconciled: true, reconciler => reconciler.PruneSingletonLinksAsync(1000, 1));

        PlannedFirst(statements, planned);
    }

    private static void PlannedFirst(List<string> statements, bool planned)
    {
        var firstArrayFilter = statements.FindIndex(IsArrayFilter);
        firstArrayFilter.Should().BeGreaterThan(-1, "the job filters by the ids it read");
        if (planned)
            statements.FindIndex(IsPlanSetting).Should().BeGreaterThan(-1).And.BeLessThan(firstArrayFilter);
        else
            statements.Should().NotContain(s => IsPlanSetting(s));
    }

    /// <summary>
    /// What <paramref name="run"/> sends over groups whose links are two days old, which the reconcile cursor has
    /// passed when <paramref name="reconciled"/>, as the prune needs.
    /// </summary>
    private async Task<List<string>> StatementsOverAgedLinksAsync(
        int groups, bool reconciled, Func<DuplicateReconciler, Task> run)
    {
        var tenant = Guid.NewGuid();
        await db.SeedAsync(tenant, groups);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            var old = DateTime.UtcNow.AddDays(-2);
            await seed.LinkedRecords.ExecuteUpdateAsync(s => s.SetProperty(l => l.SysCreatedAt, old));
            if (reconciled)
                await DuplicateReconciler.SetCursorAsync(seed, new ReconcileCursor(old.AddMinutes(1), Guid.Empty), default);
        }

        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
        await run(DeduplicationModules.Reconciler(ctx.AsFactory()));
        return recorder.All.ToList();
    }

    /// <summary>
    /// That every read by an array was planned for it from the first list of <paramref name="longList"/>: the
    /// <paramref name="ids"/> themselves, or the members of their groups, read once the links are.
    /// </summary>
    private static void PlannedFrom(PlanWatch plans, int ids, bool planned, int longList)
    {
        if (!planned)
        {
            plans.Settings.Should().Be(0);
            return;
        }

        plans.Unplanned.Where(s => ids >= longList || !s.Contains("FROM linked_records", StringComparison.Ordinal))
            .Should().BeEmpty();
        plans.Settings.Should().BePositive();
    }

    /// <summary>The plan settings sent, and the reads by an array that ran outside a transaction holding one.</summary>
    private sealed class PlanWatch(TransactionCounter transactions) : DbCommandInterceptor
    {
        private int _plannedTransaction;

        public int Settings { get; private set; }

        public List<string> Unplanned { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (IsPlanSetting(command.CommandText))
            {
                Settings++;
                _plannedTransaction = transactions.Started;
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (IsArrayFilter(command.CommandText)
                && (command.Transaction is null || _plannedTransaction != transactions.Started))
                Unplanned.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>The primaries of the seeded groups, as a page of readings holds them.</summary>
    private static async Task<List<SensorGlucose>> PrimariesAsync(NpgsqlConnection conn, Guid tenant)
    {
        await using var ctx = TestContexts.ContextOver(conn, tenant);
        var rows = await ctx.SensorGlucose.AsNoTracking().Where(g => g.DataSource == "source-a").ToListAsync();
        return [.. rows.Select(SensorGlucoseMapper.ToDomainModel)];
    }

    private static async Task ServeAsync(NocturneDbContext ctx, List<SensorGlucose> page) =>
        (await DuplicateGroupServing.ServeAsync<SensorGlucoseEntity, SensorGlucose>(
            ctx, page, SensorGlucoseMapper.ToDomainModel, default, fresh: true))
        .Should().HaveCount(page.Count).And.NotContainNulls();

    private sealed class TransactionCounter : DbTransactionInterceptor
    {
        public int Started { get; private set; }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(0, ArrayFilterPlans.HashedArrayLength - 1, 1)]
    [InlineData(0, ArrayFilterPlans.HashedArrayLength - 2, 0)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, 0, 1)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 2, 0, 0)]
    public async Task ReadingTheNewestSurvivor_PlansOnceForTheLongestListItSends(int later, int copies, int planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var newest = DateTime.UtcNow.AddHours(-1);
        DeviceEventEntity Event(DeviceEventType kind, DateTime at, string legacyId) => new()
        {
            Id = Guid.CreateVersion7(),
            Timestamp = at,
            EventType = kind.ToString(),
            LegacyId = legacyId,
            DataSource = "source-a",
        };
        var change = Event(DeviceEventType.SiteChange, newest, "change");
        await using (var seed = TestContexts.ContextOver(conn, tenant))
        {
            seed.DeviceEvents.Add(change);
            seed.DeviceEvents.AddRange(Enumerable.Range(0, 2 * ArrayFilterPlans.HashedArrayLength)
                .Select(i => Event(DeviceEventType.SiteChange, newest.AddDays(-1 - i), $"old-{i}")));
            seed.DeviceEvents.AddRange(Enumerable.Range(0, later)
                .Select(i => Event(DeviceEventType.PumpSuspend, newest.AddMinutes(1 + i), $"later-{i}")));
            var copyEvents = Enumerable.Range(0, copies)
                .Select(i => Event(DeviceEventType.SiteChange, newest.AddMinutes(-1 - i), $"copy-{i}")).ToList();
            seed.DeviceEvents.AddRange(copyEvents);
            var canonical = Guid.CreateVersion7();
            seed.LinkedRecords.AddRange(copyEvents.Prepend(change).Select((e, i) => new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                CanonicalId = canonical,
                RecordType = RecordTypeKeys.Key(RecordType.DeviceEvent),
                RecordId = e.Id,
                SourceTimestamp = e.Timestamp.ToMills(),
                DataSource = e.DataSource!,
                IsPrimary = i == 0,
            }));
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlAsync($"UPDATE device_events SET is_duplicate = true WHERE legacy_id LIKE 'copy-%'");
        }

        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
        var kinds = new[] { nameof(DeviceEventType.SiteChange) };

        (await DuplicateGroupPrimaries.ReadNewestSurvivorAsync(
                ctx, RecordType.DeviceEvent, ctx.DeviceEvents.AsNoTracking().Where(e => kinds.Contains(e.EventType)),
                survivors => survivors, default))!
            .Id.Should().Be(change.Id);

        var statements = recorder.All.ToList();
        statements.Count(IsPlanSetting).Should().Be(planned,
            $"the records from the change on are {1 + later}, and with the change's copies {1 + later + copies}");
        var rowCheck = statements.FindLastIndex(s => IsArrayFilter(s) && s.Contains("device_events", StringComparison.Ordinal)
            && !s.Contains("ORDER BY", StringComparison.Ordinal));
        if (planned > 0)
            statements.FindIndex(IsPlanSetting).Should().BeLessThan(rowCheck);
    }

    [Fact]
    public async Task ReadingTheNewestSurvivorOfARareKind_CountsWhatFollowsItUnderALimitOnTheVisibleIndex()
    {
        const string columns = "(id, tenant_id, timestamp, legacy_id, data_source, event_type, sys_created_at, sys_updated_at)";
        const int changes = 40;
        for (var i = 0; i < 2; i++)
            await PlanTestSupport.SeedAsync(db, Guid.NewGuid(), "device_events", columns,
                "gen_random_uuid(), @tid, now() - make_interval(mins => g), 'l-' || g, 'source-a', 'PumpSuspend', now(), now()",
                5_000, analysed: false);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(db, tenant, "device_events", columns,
            $"""
            gen_random_uuid(), @tid,
            now() - make_interval(mins => g) - CASE WHEN g <= {changes} THEN interval '365 days' ELSE interval '0' END,
            'l-' || g, 'source-a', CASE WHEN g <= {changes} THEN 'SiteChange' ELSE 'PumpSuspend' END, now(), now()
            """,
            changes + 5_000, analysed: false);

        await using var conn = await db.OpenAppConnectionAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);

        (await DuplicateGroupPrimaries.ReadNewestSurvivorAsync(
                ctx, RecordType.DeviceEvent,
                ctx.DeviceEvents.AsNoTracking().Where(e => e.EventType == nameof(DeviceEventType.SiteChange)),
                survivors => survivors, default))
            .Should().NotBeNull();

        var count = capture.Commands[1];
        count.CommandText.Should().Contain("count(*)").And.Contain("LIMIT", "the records from the change on are counted only as far as its kind's rows");
        foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, count), await QueryPlans.ExplainGenericAsync(conn, count) })
        {
            PlanNodes(plan).Where(n => n.GetProperty("Node Type").GetString() == "Limit")
                .SelectMany(n => n.Descendants("Index Name"))
                .Should().Contain("ix_device_events_tenant_visible_timestamp_id", $"the count stops at the kind's {changes} rows; plan: {plan}");
            plan.Descendants("Node Type").Should().NotContain(["Seq Scan", "Sort"], plan.ToString());
        }
    }

    private static IEnumerable<JsonElement> PlanNodes(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => (element.TryGetProperty("Node Type", out _) ? [element] : Enumerable.Empty<JsonElement>())
                .Concat(element.EnumerateObject().SelectMany(p => PlanNodes(p.Value))),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(PlanNodes),
            _ => [],
        };

    private static void PlannedBeforeTheGroupRead(List<string> statements, int planned)
    {
        var groupRead = statements.FindIndex(s => IsArrayFilter(s) && s.Contains("linked_records", StringComparison.Ordinal));
        groupRead.Should().BeGreaterThan(-1, "the groups are read by id");
        statements.Count(IsPlanSetting).Should().Be(planned);
        if (planned > 0)
            statements.FindIndex(IsPlanSetting).Should().BeLessThan(groupRead);
    }

    /// <summary>Duplicate groups of two spans, <c>primary-</c> from <c>source-a</c> and <c>copy-</c> from <c>source-b</c>.</summary>
    private static async Task SeedSpanGroupsAsync(NpgsqlConnection conn, Guid tenant, int groups)
    {
        var start = DateTime.UtcNow.Date;
        await using var seed = TestContexts.ContextOver(conn, tenant);
        for (var i = 0; i < groups; i++)
        {
            var primary = Illness($"primary-{i}", "source-a", start.AddHours(-i));
            var copy = Illness($"copy-{i}", "source-b", start.AddHours(-i));
            var canonical = Guid.CreateVersion7();
            seed.StateSpans.AddRange(primary, copy);
            seed.LinkedRecords.AddRange(SpanLink(canonical, primary, true), SpanLink(canonical, copy, false));
        }

        await seed.SaveChangesAsync();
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
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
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
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);

        await DeduplicationModules.Reconciler(ctx.AsFactory()).MergeAllAsync(recordType, default);
        return recorder.All.ToList();
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, false)]
    public async Task ReadingTheAbsentSpansOfASource_PlansForAHashedArrayOfKeptIds(int kept, bool planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var start = DateTime.UtcNow.Date;
        await SeedTempBasalsAsync(conn, tenant, start, kept + 1);

        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
        var repository = new TempBasalRepository(
            ctx.AsFactory(), DeduplicationModules.Linker(ctx.AsFactory()), SystemAuditContext.ForService("test"),
            NullLogger<TempBasalRepository>.Instance);

        var absent = await repository.GetAbsentLegacyIdsAsync(
            "source-a", start, start.AddDays(1), Enumerable.Range(0, kept).Select(i => $"span-{i}").ToHashSet());

        absent.Should().Equal($"span-{kept}");
        var statements = recorder.All.ToList();
        var read = statements.FindIndex(IsArrayFilter);
        read.Should().BeGreaterThan(-1);
        statements.FindIndex(IsPlanSetting).Should().Match(plan => planned ? plan >= 0 && plan < read : plan == -1);
    }

    [Theory]
    [InlineData(ArrayFilterPlans.HashedArrayLength, true)]
    [InlineData(ArrayFilterPlans.HashedArrayLength - 1, false)]
    public async Task DeletingTheAbsentSpansOfASource_PlansForAHashedArrayOfKeptIds(int kept, bool planned)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(db.MigratorConnectionString, tenant);
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
        var start = DateTime.UtcNow.Date;
        await SeedTempBasalsAsync(conn, tenant, start, kept + 1);

        var recorder = new StatementRecorder();
        await using var ctx = TestContexts.ContextOver(conn, tenant, recorder);
        var repository = new TempBasalRepository(
            ctx.AsFactory(), DeduplicationModules.Linker(ctx.AsFactory()), SystemAuditContext.ForService("test"),
            NullLogger<TempBasalRepository>.Instance);

        (await repository.SoftDeleteAbsentBySourceAndDateRangeAsync(
            "source-a", start, start.AddDays(1), Enumerable.Range(0, kept).Select(i => $"span-{i}").ToHashSet())).Should().Be(1);

        (await ctx.TempBasals.AsNoTracking().Select(t => t.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(Enumerable.Range(0, kept).Select(i => $"span-{i}"));
        PlannedFirst([.. recorder.All], planned);
    }

    private static async Task SeedTempBasalsAsync(NpgsqlConnection conn, Guid tenant, DateTime start, int spans)
    {
        await using var seed = TestContexts.ContextOver(conn, tenant);
        seed.TempBasals.AddRange(Enumerable.Range(0, spans).Select(i => new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = start.AddMinutes(i),
            Origin = nameof(TempBasalOrigin.Manual),
            DataSource = "source-a",
            LegacyId = $"span-{i}",
        }));
        await seed.SaveChangesAsync();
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
        await using var source = TestContexts.RuntimePool(db.AppConnectionString);
        await using var conn = await source.OpenPinnedAsync(tenant);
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
            await using var ctx = TestContexts.ContextOver(conn, tenant);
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
