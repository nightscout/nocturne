using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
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
}
