using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="StateSpanRepository.RestoreCutTreatmentOverridesAsync"/> marks the spans it writes live by
/// its origin and announces a hidden one as hidden, over a migrated PostgreSQL database, where the jsonb containment it reads treatment
/// overrides by runs.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StateSpanRepositoryWriteScopePostgresTests(StateSpanRepositoryWriteScopePostgresTests.Database database)
    : IClassFixture<StateSpanRepositoryWriteScopePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("state_span_write_scope");

    private static readonly DateTime Start = new(2026, 11, 20, 21, 3, 53, DateTimeKind.Utc);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private StateSpanRepository Repository(Guid tenant, IRecordChangePublisher? changes = null) => new(
        new SuppliedContextFactory(() => Context(tenant)),
        Mock.Of<IDuplicateLinker>(),
        new TestAuditActor(),
        NullLogger<StateSpanRepository>.Instance,
        changes);

    private async Task<(Guid Tenant, Guid Span)> SeedCutOverrideAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"write-scope-{tenant:N}", "write-scope-test");
        }

        var cutAt = Start.AddSeconds(1);
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = Start,
            EndTimestamp = cutAt,
            Source = "connector",
            LegacyId = "jogging",
            MetadataJson = """{"collection":"treatments","duration":90}""",
            CreatedAt = Start,
            UpdatedAt = Start,
        };
        await using var seed = Context(tenant);
        seed.StateSpans.Add(span);
        seed.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Timestamp = cutAt,
            SysUpdatedAt = cutAt,
            AidAlgorithm = "Loop",
        });
        await seed.SaveChangesAsync();
        return (tenant, span.Id);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task Restoring_a_cut_override_marks_it_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        var (tenant, id) = await SeedCutOverrideAsync();

        var page = await Repository(tenant).RestoreCutTreatmentOverridesAsync(Guid.Empty, 10, origin);

        page.Restored.Should().Be(1);
        await using var db = Context(tenant);
        var row = await db.StateSpans.AsNoTracking().SingleAsync(s => s.Id == id);
        row.EndTimestamp.Should().Be(Start.AddMinutes(90));
        row.WrittenLive.Should().Be(marked);
    }

    [Fact]
    public async Task Restoring_a_hidden_cut_override_is_announced_as_hidden()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        await using (var db = Context(tenant))
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, primary: null, id);
        var changes = new RecordingRecordChanges();

        await Repository(tenant, changes).RestoreCutTreatmentOverridesAsync(Guid.Empty, 10, WriteOrigin.Live);

        var change = changes.Changes.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(id);
        change.Hidden.Should().Equal(id);
    }

    /// <summary>
    /// Moves the span on another connection once, when the write has read it and opens its transaction.
    /// </summary>
    private sealed class MoveBeforeTransaction(Func<Task> move) : DbTransactionInterceptor
    {
        private bool _moved;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_moved)
            {
                _moved = true;
                await move();
            }

            return result;
        }
    }

    /// <param name="moves">Whether the write moves the span, so that it settles its neighbours.</param>
    /// <param name="claims">Whether the span names no source, so that the write takes its category too.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_span_moved_to_a_category_its_writer_may_not_write_while_the_write_ran_is_left_alone(bool moves, bool claims)
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        if (claims)
        {
            await using var seed = Context(tenant);
            await seed.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Source, (string?)null));
        }

        await using var moving = Context(tenant);
        var move = new MoveBeforeTransaction(() => moving.StateSpans.Where(s => s.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Category, nameof(StateSpanCategory.DataExclusion))));
        var repository = new StateSpanRepository(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [move])),
            Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
        var start = moves ? Start.AddMinutes(-5) : Start;

        var write = () => repository.UpsertStateSpanAsync(
            new StateSpan
            {
                OriginalId = "jogging",
                Source = "connector",
                Category = StateSpanCategory.Exercise,
                State = "Other",
                StartTimestamp = start,
                EndTimestamp = Start.AddSeconds(1),
            },
            new HashSet<StateSpanCategory> { StateSpanCategory.Override, StateSpanCategory.Exercise }, WriteOrigin.Live);

        (await write.Should().ThrowAsync<StateSpanCategoryRefusedException>())
            .Which.Category.Should().Be(StateSpanCategory.DataExclusion);
        await using var db = Context(tenant);
        var row = await db.StateSpans.AsNoTracking().SingleAsync(s => s.Id == id);
        (row.Category, row.State, row.StartTimestamp).Should().Be((nameof(StateSpanCategory.DataExclusion), "Custom", Start));
    }

    /// <summary>A repository whose first transaction starts once the seeded span has become one of <paramref name="category"/>.</summary>
    private StateSpanRepository MovingFirst(
        Guid tenant, Guid id, IRecordChangePublisher? changes = null, StateSpanCategory category = StateSpanCategory.DataExclusion)
    {
        var move = new MoveBeforeTransaction(async () =>
        {
            await using var moving = Context(tenant);
            await moving.StateSpans.Where(s => s.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Category, category.ToString()));
        });
        return new StateSpanRepository(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [move])),
            Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<StateSpanRepository>.Instance, changes);
    }

    private static StateSpan Exercise(string id, int startMinutes = 0) => new()
    {
        OriginalId = id,
        Category = StateSpanCategory.Exercise,
        State = "Other",
        StartTimestamp = Start.AddMinutes(startMinutes),
        EndTimestamp = Start.AddMinutes(startMinutes + 30),
    };

    private async Task<StateSpanEntity> RowAsync(Guid tenant, string legacyId)
    {
        await using var db = Context(tenant);
        return await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == legacyId);
    }

    private async Task ShouldBeLeftAloneAsync(Guid tenant)
    {
        var row = await RowAsync(tenant, "jogging");
        (row.Category, row.State, row.StartTimestamp, row.EndTimestamp)
            .Should().Be((nameof(StateSpanCategory.DataExclusion), "Custom", Start, Start.AddSeconds(1)));
    }

    private async Task AsActivityAsync(Guid tenant, Guid id)
    {
        await using var db = Context(tenant);
        await db.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set
            .SetProperty(s => s.Category, nameof(StateSpanCategory.Exercise)).SetProperty(s => s.MetadataJson, (string?)null));
    }

    private static readonly IReadOnlySet<StateSpanCategory> Treatments =
        new HashSet<StateSpanCategory> { StateSpanCategory.Override, StateSpanCategory.Exercise };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_withdrawn_override_that_a_person_moved_stays(bool whileItRuns)
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        if (!whileItRuns)
        {
            await using var db = Context(tenant);
            await db.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Category, nameof(StateSpanCategory.DataExclusion)));
        }

        (await (whileItRuns ? MovingFirst(tenant, id) : Repository(tenant)).WithdrawStateSpanAsync("jogging", StateSpanCategory.Override, WriteOrigin.Live))
            .Should().BeEmpty();

        await ShouldBeLeftAloneAsync(tenant);
    }

    [Fact]
    public async Task A_withdrawn_override_goes_with_its_copies_and_leaves_the_one_a_person_moved()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        StateSpanEntity Copy(string legacyId, StateSpanCategory category) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Category = category.ToString(),
            State = "Custom",
            Source = legacyId,
            LegacyId = legacyId,
            StartTimestamp = Start,
            EndTimestamp = Start.AddHours(1),
            CreatedAt = Start,
            UpdatedAt = Start,
        };
        var same = Copy("same", StateSpanCategory.Override);
        var moved = Copy("moved", StateSpanCategory.DataExclusion);
        await using (var db = Context(tenant))
        {
            db.StateSpans.AddRange(same, moved);
            await db.SaveChangesAsync();
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, id, same.Id, moved.Id);
        }

        (await Repository(tenant).WithdrawStateSpanAsync("jogging", StateSpanCategory.Override, WriteOrigin.Live))
            .Select(s => s.OriginalId).Should().Equal("jogging", "same");

        await using var after = Context(tenant);
        (await after.StateSpans.AsNoTracking().Select(s => new { s.LegacyId, s.IsDuplicate }).ToListAsync())
            .Should().Equal(new { LegacyId = (string?)"moved", IsDuplicate = false });
    }

    [Fact]
    public async Task A_rebuild_of_the_pump_modes_leaves_a_span_a_person_made_a_data_exclusion()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await using (var db = Context(tenant))
            await db.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Category, nameof(StateSpanCategory.DataExclusion)).SetProperty(s => s.LegacyId, key));
        StateSpan Suspension(string originalId, int startMinutes) => new()
        {
            OriginalId = originalId,
            Category = StateSpanCategory.PumpMode,
            State = nameof(PumpModeState.Suspended),
            StartTimestamp = Start.AddMinutes(startMinutes),
        };
        var other = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());

        await Repository(tenant).WriteRefoldedPumpModeSpansAsync([], [Suspension(key, 0), Suspension(other, 60)], WriteOrigin.Backfill);

        var row = await RowAsync(tenant, key);
        (row.Category, row.State, row.EndTimestamp).Should().Be((nameof(StateSpanCategory.DataExclusion), "Custom", Start.AddSeconds(1)));
        (await RowAsync(tenant, other)).Category.Should().Be(nameof(StateSpanCategory.PumpMode));
    }

    /// <summary>One permission writes both categories, so only what made the span says that a person moved it.</summary>
    [Theory]
    [InlineData(StateSpanCategory.Override, StateSpanCategory.Exercise, false)]
    [InlineData(StateSpanCategory.Override, StateSpanCategory.Exercise, true)]
    [InlineData(StateSpanCategory.PumpMode, StateSpanCategory.PumpConnectivity, false)]
    [InlineData(StateSpanCategory.PumpMode, StateSpanCategory.PumpConnectivity, true)]
    [InlineData(StateSpanCategory.LoopSuspension, StateSpanCategory.Override, false)]
    [InlineData(StateSpanCategory.LoopSuspension, StateSpanCategory.Override, true)]
    public async Task A_span_moved_to_a_category_of_the_same_permission_stays_too(StateSpanCategory made, StateSpanCategory movedTo, bool whileItRuns)
    {
        StateSpanCategoryScopes.ShareAWriteScope(made, movedTo).Should().BeTrue();
        var (tenant, id) = await SeedCutOverrideAsync();
        var key = made switch
        {
            StateSpanCategory.PumpMode => PumpModeSpanKeys.Of(Guid.NewGuid()),
            StateSpanCategory.LoopSuspension => PumpModeSpanKeys.LoopStoppedPrefix + Guid.NewGuid(),
            _ => "jogging",
        };
        await using (var db = Context(tenant))
            await db.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Category, (whileItRuns ? made : movedTo).ToString())
                .SetProperty(s => s.LegacyId, key).SetProperty(s => s.MetadataJson, (string?)null));
        var repository = whileItRuns ? MovingFirst(tenant, id, category: movedTo) : Repository(tenant);
        var sent = Exercise(key, 5);
        (sent.Category, sent.Source) = (made, "connector");
        if (made == StateSpanCategory.Override)
            sent.Metadata = new Dictionary<string, object>
            {
                [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.DeviceStatusCollection,
            };

        (await repository.BulkUpsertAsync([sent], WriteOrigin.Live)).Should().ContainSingle().Which.Kept.Should().Be(movedTo);

        var row = await RowAsync(tenant, key);
        (row.Category, row.State, row.StartTimestamp, row.EndTimestamp).Should().Be((movedTo.ToString(), "Custom", Start, Start.AddSeconds(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fold_writes_its_own_category_unless_a_person_moves_the_span(bool moved)
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        var repository = moved ? MovingFirst(tenant, id) : Repository(tenant);
        var sent = Exercise("jogging", 5);
        sent.Category = StateSpanCategory.Override;

        var written = await repository.BulkUpsertAsync([sent], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Kept.Should().Be(moved ? StateSpanCategory.DataExclusion : null);
        if (moved)
            await ShouldBeLeftAloneAsync(tenant);
        else
            (await RowAsync(tenant, "jogging")).StartTimestamp.Should().Be(Start.AddMinutes(5));
    }

    /// <summary>The audit log alone names the move, as of an edit that marks nothing on the row and so refuses no write.</summary>
    /// <param name="pull">Whether a Nightscout pull folds the status again, or a connector sends the span itself.</param>
    /// <param name="moved">Whether a person moves the span while the sync runs.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_sync_leaves_a_span_that_a_person_moves_while_it_runs(bool pull, bool moved)
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        var move = new MoveBeforeTransaction(async () =>
        {
            await using var moving = Context(tenant);
            await moving.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Category, nameof(StateSpanCategory.DataExclusion)));
            moving.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                EntityType = "StateSpan",
                EntityId = id,
                Action = "update",
                CreatedAt = Start,
                ChangesJson = """{"Category":{"old":"Override","new":"DataExclusion"}}""",
            });
            await moving.SaveChangesAsync();
        });
        var repository = new StateSpanRepository(
            new SuppliedContextFactory(() => moved ? TestContexts.Context(database.AppConnectionString, tenant, [move]) : Context(tenant)),
            Mock.Of<IDuplicateLinker>(), new SystemAuditContext(), NullLogger<StateSpanRepository>.Instance);
        var sent = Exercise("jogging", 5);
        (sent.Category, sent.Source) = (StateSpanCategory.Override, "connector");
        sent.Metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.DeviceStatusCollection,
        };

        if (pull)
        {
            using (NightscoutPull.Begin())
                (await repository.BulkUpsertAsync([sent], WriteOrigin.Live)).Should().ContainSingle()
                    .Which.Should().Match<StateSpanUpsert>(w => !w.HeldByAnotherSource && w.Kept == null);
        }
        else
        {
            await repository.UpsertStateSpanAsync(sent, WriteOrigin.Live);
        }

        if (moved)
            await ShouldBeLeftAloneAsync(tenant);
        else
            (await RowAsync(tenant, "jogging")).StartTimestamp.Should().Be(Start.AddMinutes(5));
    }

    /// <param name="activities">Whether the spans are uploaded as activities.</param>
    /// <param name="ofConnector">Whether the span is a connector's, moved by an app, whose edit marks nothing on it.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_upload_leaves_a_span_that_was_moved_while_it_ran_and_stores_the_others(bool activities, bool ofConnector)
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        if (ofConnector)
        {
            await using var seed = Context(tenant);
            await seed.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Source, DataSources.GlookoConnector));
        }

        var changes = new RecordingRecordChanges();
        var repository = MovingFirst(tenant, id, changes);
        List<StateSpan> sent = [Exercise("before", -120), Exercise("jogging", 5), Exercise("after", 120)];

        if (activities)
        {
            var written = await repository.CreateActivitiesAsStateSpansAsync(sent, WriteOrigin.Live);
            written.Select(s => s.OriginalId).Should().Equal("before", "after");
            written.SkippedDeleted.Should().Be(0);
            written.SpansKept.Should().ContainSingle().Which.Should().Be(new KeptSpan<StateSpan>(1, sent[1], StateSpanCategory.DataExclusion));
        }
        else
        {
            var written = await repository.BulkUpsertAsync(sent, WriteOrigin.Live);
            written.Select(w => w.Kept).Should().Equal(null, StateSpanCategory.DataExclusion, null);
            written.Select(w => w.Outcome).Should().Equal(UpsertOutcome.Created, null, UpsertOutcome.Created);
            written.Select(w => w.HeldByAnotherSource).Should().Equal(false, true, false);
        }

        await ShouldBeLeftAloneAsync(tenant);
        (await RowAsync(tenant, "before")).Category.Should().Be(nameof(StateSpanCategory.Exercise));
        (await RowAsync(tenant, "after")).Category.Should().Be(nameof(StateSpanCategory.Exercise));
        var change = changes.Changes.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Select(s => s.OriginalId).Should().Equal("before", "after");
        change.Updated.Should().BeEmpty();
        change.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_and_a_delete_are_refused_for_a_span_that_was_moved_while_they_ran()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        var edit = () => MovingFirst(tenant, id).UpdateStateSpanAsync("jogging", Exercise("jogging", 5), Treatments, WriteOrigin.Live);
        (await edit.Should().ThrowAsync<StateSpanCategoryRefusedException>()).Which.Category.Should().Be(StateSpanCategory.DataExclusion);
        await ShouldBeLeftAloneAsync(tenant);

        (tenant, id) = await SeedCutOverrideAsync();
        var delete = () => MovingFirst(tenant, id).DeleteStateSpanAsync("jogging", Treatments, WriteOrigin.Live);
        (await delete.Should().ThrowAsync<StateSpanCategoryRefusedException>()).Which.Category.Should().Be(StateSpanCategory.DataExclusion);
        await ShouldBeLeftAloneAsync(tenant);
    }

    [Fact]
    public async Task An_edit_and_a_delete_of_an_activity_find_none_once_the_span_was_moved()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        await AsActivityAsync(tenant, id);
        (await MovingFirst(tenant, id).UpdateActivityStateSpanAsync("jogging", Exercise("jogging", 5), WriteOrigin.Live)).Should().BeNull();
        await ShouldBeLeftAloneAsync(tenant);

        (tenant, id) = await SeedCutOverrideAsync();
        await AsActivityAsync(tenant, id);
        (await MovingFirst(tenant, id).DeleteActivityStateSpanAsync("jogging", WriteOrigin.Live)).Should().BeEmpty();
        await ShouldBeLeftAloneAsync(tenant);
    }

    [Fact]
    public async Task A_delete_leaves_a_copy_that_is_another_kind_of_span_by_now()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        var copy = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.StateSpans.Add(new StateSpanEntity
            {
                Id = copy,
                TenantId = tenant,
                Category = nameof(StateSpanCategory.DataExclusion),
                State = "Moved",
                StartTimestamp = Start,
                EndTimestamp = Start.AddMinutes(30),
                LegacyId = "copy",
                Source = "other",
            });
            await db.SaveChangesAsync();
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, primary: copy, id);
        }

        (await Repository(tenant).DeleteStateSpanAsync("jogging", Treatments, WriteOrigin.Live))
            .Should().ContainSingle().Which.OriginalId.Should().Be("jogging");

        (await RowAsync(tenant, "copy")).DeletedAt.Should().BeNull();
    }

    private NocturneDbContext Clamped(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, tenant, interceptors)
            .ReadingFrom(reader: Mock.Of<ICategoryReadContext>(r => r.IsHistoryClamped == true));

    /// <summary>Whether another writer has to wait for the row <paramref name="id"/>.</summary>
    private async Task<bool> IsLockedAsync(Guid tenant, Guid id)
    {
        await using var db = Context(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '100ms'");
        try
        {
            (await db.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.State, "Probe"))).Should().Be(1);
            return false;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            return true;
        }
    }

    /// <summary>The seeded span, moved into the clamp's window, and a copy of it that ended before the window.</summary>
    private async Task<(Guid Tenant, Guid Span, Guid HiddenCopy)> SeedHiddenCopyAsync()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        var copy = Guid.CreateVersion7();
        await using var db = Context(tenant);
        await db.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.EndTimestamp, DateTime.UtcNow.AddMinutes(-5)));
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = copy,
            TenantId = tenant,
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = Start,
            EndTimestamp = Start.AddSeconds(1),
            LegacyId = "copy",
            Source = "other",
        });
        await db.SaveChangesAsync();
        await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, primary: id, copy);
        return (tenant, id, copy);
    }

    [Fact]
    public async Task A_drop_of_treatment_spans_holds_them_and_the_copies_the_clamp_hides()
    {
        var (tenant, id, copy) = await SeedHiddenCopyAsync();
        await using var db = Clamped(tenant);
        (await db.StateSpans.CountAsync()).Should().Be(1, "the clamp hides the copy");
        await using var transaction = await db.Database.BeginTransactionAsync();

        (await DecomposedTreatmentTables.LockSpansAsync(db, ["jogging"], CancellationToken.None)).Should().BeEmpty();

        (await IsLockedAsync(tenant, id)).Should().BeTrue();
        (await IsLockedAsync(tenant, copy)).Should().BeTrue();
    }

    [Fact]
    public async Task A_delete_holds_a_copy_that_the_clamp_hides_before_it_writes()
    {
        var (tenant, _, copy) = await SeedHiddenCopyAsync();
        bool? held = null;
        var probe = new BeforeSpanUpdate(async () => held = await IsLockedAsync(tenant, copy));
        var repository = new StateSpanRepository(
            new SuppliedContextFactory(() => Clamped(tenant, probe)),
            Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);

        (await repository.DeleteStateSpanAsync("jogging", Treatments, WriteOrigin.Live)).Should().NotBeEmpty();

        held.Should().BeTrue();
    }

    /// <summary>Runs an action once, before the first statement that changes a span.</summary>
    private sealed class BeforeSpanUpdate(Func<Task> run) : DbCommandInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!_ran && command.CommandText.Contains("UPDATE state_spans", StringComparison.Ordinal))
            {
                _ran = true;
                await run();
            }

            return result;
        }
    }
}
