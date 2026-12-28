using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>
/// A record whose insert-time link failed or never ran is linked by the next
/// <see cref="DuplicateReconciler.LinkMissedAsync"/>, and clients are told of the copy it hides.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class MissedLinksTests : IDisposable
{
    private const string Pump = "mylife-connector";
    private const string Other = "glooko-connector";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    // Shared because EF builds an internal service provider per distinct interceptor set. Tests within a class run one at a time.
    private static readonly FailingReads Failing = new();

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", Failing);
    private readonly RecordingRecordChanges _changes = new();
    private readonly Mock<IDeviceEventReactor> _reactor = new();

    public void Dispose()
    {
        Failing.FailWhen = null;
        _db.Dispose();
    }

    private INocturneDbContextFactory Contexts() => _db.CreateContext(TenantId).AsFactory();

    private Task<MissedLinksResult> RunAsync(
        DateTimeOffset? checkedThrough = null, int batchSize = 500, int maxBatches = 4, IDuplicateLinker? linker = null) =>
        DeduplicationModules.Reconciler(Contexts(), changes: _changes, reactor: _reactor.Object, linker: linker)
            .LinkMissedAsync(checkedThrough, batchSize, maxBatches);

    [Fact]
    public async Task A_dose_whose_link_failed_is_linked_and_clients_are_told_which_copy_is_hidden()
    {
        var first = await CreateBolusAsync(At, Pump, DeduplicationModules.Linker(Contexts()));
        var copy = await CreateBolusAsync(At.AddSeconds(5), Other, FailingLinker());
        await AgeAsync(TimeSpan.FromMinutes(10));
        (await ShownBolusesAsync()).Should().BeEquivalentTo([first, copy], "the failed check left the dose counted twice");

        (await RunAsync()).Linked.Should().Be(1);

        (await ShownBolusesAsync()).Should().Equal(first);
        var change = _changes.Changes.Should().ContainSingle().Subject;
        change.RecordType.Should().Be(typeof(Bolus));
        change.Origin.Should().Be(WriteOrigin.Live, "no other origin reaches a client");
        change.Hidden.Should().Equal(copy);
        change.Updated.Should().BeEmpty();
        change.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_copies_stored_before_the_process_stopped_are_linked_to_each_other()
    {
        var (first, copy) = (await AddBolusAsync(At, Pump), await AddBolusAsync(At.AddSeconds(5), Other));
        await AgeAsync(TimeSpan.FromMinutes(10));

        (await RunAsync()).Linked.Should().Be(2);

        (await ShownBolusesAsync()).Should().Equal(first);
        _changes.Changes.Should().ContainSingle().Which.Hidden.Should().Equal(copy);
    }

    [Fact]
    public async Task A_missed_record_that_takes_a_group_over_is_sent_as_an_update_beside_the_one_it_hides()
    {
        var relayed = await CreateBolusAsync(At, DataSources.NightscoutConnector, DeduplicationModules.Linker(Contexts()));
        var own = await AddBolusAsync(At, Pump);
        await AgeAsync(TimeSpan.FromMinutes(10));

        await RunAsync();

        (await ShownBolusesAsync()).Should().Equal(own);
        var change = _changes.Changes.Should().ContainSingle().Subject;
        change.Hidden.Should().Equal(relayed);
        change.Updated.Cast<Bolus>().Select(b => b.Id).Should().Equal([own],
            "a client an import told nothing of holds no copy of the dose once the other is taken away");
    }

    [Fact]
    public async Task A_missed_record_without_a_copy_is_linked_and_announced_to_no_one()
    {
        await AddBolusAsync(At, Pump);
        await AgeAsync(TimeSpan.FromMinutes(10));

        (await RunAsync()).Linked.Should().Be(1);

        _changes.Batches.Should().BeEmpty();
        (await RunAsync()).Linked.Should().Be(0);
    }

    [Theory]
    [InlineData(1, "its own write may not have linked it yet")]
    [InlineData(24 * 60 + 5, "its link may have been pruned")]
    public async Task A_record_outside_the_window_is_left_alone(int minutesOld, string because)
    {
        await AddBolusAsync(At, Pump);
        await AddBolusAsync(At.AddSeconds(5), Other);
        await AgeAsync(TimeSpan.FromMinutes(minutesOld));

        (await RunAsync()).Linked.Should().Be(0, because);

        _changes.Batches.Should().BeEmpty();
    }

    /// <summary>An old record written over today has a new update stamp, and its link may be pruned.</summary>
    [Fact]
    public async Task An_old_record_updated_today_is_left_alone()
    {
        await AddBolusAsync(At, Pump);
        await AgeAsync(created: TimeSpan.FromDays(3), updated: TimeSpan.FromMinutes(10));

        (await RunAsync()).Linked.Should().Be(0);
    }

    [Fact]
    public async Task A_deleted_record_is_left_alone()
    {
        await AddBolusAsync(At, Pump);
        await AgeAsync(TimeSpan.FromMinutes(10));
        await using (var db = _db.CreateContext(TenantId))
            await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, DateTime.UtcNow));

        (await RunAsync()).Linked.Should().Be(0);
    }

    [Fact]
    public async Task A_run_reads_on_from_the_last_one_less_the_overlap()
    {
        await AddBolusAsync(At, Pump);
        await AgeAsync(TimeSpan.FromHours(3));

        var end = DateTimeOffset.UtcNow.AddHours(-1);
        var result = await RunAsync(end);

        result.Linked.Should().Be(0, "the last run read past the record by more than the overlap");
        result.CheckedThrough.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(-2), TimeSpan.FromMinutes(1));

        (await RunAsync(end.AddMinutes(-90))).Linked.Should().Be(1, "a save that took long commits a record behind the last run");
    }

    [Fact]
    public async Task A_run_that_reaches_its_last_page_ends_where_it_began_and_the_next_one_reads_the_rest()
    {
        for (var i = 0; i < 5; i++)
            await AddBolusAsync(At.AddHours(i), Pump);
        await AgeAsync(TimeSpan.FromMinutes(10));
        DateTimeOffset from = DateTimeOffset.UtcNow.AddMinutes(-30);

        var first = await RunAsync(from, batchSize: 2, maxBatches: 2);
        first.Should().Be(new MissedLinksResult(4, from));

        var second = await RunAsync(first.CheckedThrough, batchSize: 2, maxBatches: 2);
        second.Linked.Should().Be(1);
        second.CheckedThrough.Should().BeAfter(from);
    }

    [Fact]
    public async Task A_record_that_always_fails_keeps_no_other_from_its_link_and_the_next_run_starts_there_again()
    {
        var failing = await AddBolusAsync(At, Pump);
        await AddBolusAsync(At.AddHours(1), Pump);
        await AddBolusAsync(At.AddHours(2), Pump);
        await AddNoteAsync(At);
        await AgeAsync(TimeSpan.FromMinutes(10));
        DateTimeOffset from = DateTimeOffset.UtcNow.AddMinutes(-30);

        var result = await RunAsync(from, linker: new Watching(DeduplicationModules.Linker(Contexts()), failing));

        result.Should().Be(new MissedLinksResult(3, from));
        await using var db = _db.CreateContext(TenantId);
        (await db.LinkedRecords.Select(l => l.RecordId).ToListAsync()).Should().HaveCount(3).And.NotContain(failing);
        (await RunAsync(from)).Linked.Should().Be(1);
    }

    [Fact]
    public async Task Records_that_always_fail_apart_from_each_other_keep_no_other_from_its_link()
    {
        var failing = new List<Guid>();
        for (var i = 0; i < 9; i++)
        {
            var id = await AddBolusAsync(At.AddHours(i), Pump);
            if (i % 2 == 0)
                failing.Add(id);
        }
        await AgeAsync(TimeSpan.FromMinutes(10));

        (await RunAsync(linker: new Watching(DeduplicationModules.Linker(Contexts()), [.. failing]))).Linked.Should().Be(4);
    }

    [Fact]
    public async Task A_search_that_fails_leaves_its_type_to_the_next_run_and_the_other_types_go_on()
    {
        await AddBolusAsync(At, Pump);
        await AddNoteAsync(At);
        await AgeAsync(TimeSpan.FromMinutes(10));
        DateTimeOffset from = DateTimeOffset.UtcNow.AddMinutes(-30);
        Failing.FailWhen = sql => sql.Contains("FROM \"boluses\"") && sql.Contains("NOT EXISTS");

        var result = await RunAsync(from);

        Failing.FailWhen = null;
        result.Should().Be(new MissedLinksResult(1, from));
        (await RunAsync(from)).Linked.Should().Be(1);
    }

    [Fact]
    public async Task A_type_whose_links_all_fail_is_left_after_a_few_and_the_other_types_go_on()
    {
        var boluses = new List<Guid>();
        for (var i = 0; i < 20; i++)
            boluses.Add(await AddBolusAsync(At.AddMinutes(i), Pump));
        await AddNoteAsync(At);
        await AgeAsync(TimeSpan.FromMinutes(10));
        var linker = new Watching(DeduplicationModules.Linker(Contexts()), [.. boluses]);

        (await RunAsync(linker: linker)).Linked.Should().Be(1);

        linker.Passes.Count(p => p.Type == RecordType.Bolus).Should().Be(MissedLinks.MaxFailures);
    }

    [Fact]
    public async Task Records_far_apart_in_event_time_are_linked_in_passes_of_their_own()
    {
        await AddBolusAsync(At.AddYears(-6), Pump);
        await AddBolusAsync(At, Pump);
        await AddBolusAsync(At.AddSeconds(5), Other);
        await AgeAsync(TimeSpan.FromMinutes(10));
        var linker = new Watching(DeduplicationModules.Linker(Contexts()));

        (await RunAsync(linker: linker)).Linked.Should().Be(3);

        linker.Passes.Select(p => p.Count).Should().Equal(1, 2);
    }

    /// <summary>A long write whose records the job linked first: it announces them after the job told clients of the copy.</summary>
    [Fact]
    public async Task A_write_that_links_after_the_job_did_is_told_which_of_its_records_is_a_copy()
    {
        await AddBolusAsync(At, Pump);
        var copy = await AddBolusAsync(At.AddSeconds(5), Other);
        await AgeAsync(TimeSpan.FromMinutes(10));
        await RunAsync();
        List<BolusEntity> written;
        await using (var db = _db.CreateContext(TenantId))
            written = await db.Boluses.AsNoTracking().ToListAsync();

        var late = await DeduplicationModules.Linker(Contexts())
            .DeduplicateBatchAsync(RecordType.Bolus, LinkedRecordTypes.InputsOf(RecordType.Bolus, written));

        late.RecordsLinked.Should().Be(0);
        late.Hidden.Should().Equal(copy);
    }

    [Fact]
    public async Task Clients_are_told_of_the_missed_reading_alone()
    {
        await using (var db = _db.CreateContext(TenantId))
        {
            db.SensorGlucose.AddRange(
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 120, DataSource = "dexcom-connector" },
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At.AddSeconds(10), Mgdl = 120, DataSource = Other });
            await db.SaveChangesAsync();
        }
        await AgeAsync(TimeSpan.FromMinutes(10));

        await RunAsync();

        var change = _changes.Changes.Should().ContainSingle().Subject;
        change.RecordType.Should().Be(typeof(SensorGlucose));
        change.Hidden.Should().ContainSingle();
        change.HasRecords.Should().BeFalse("a client follows every stream, so it holds the reading shown");
    }

    [Fact]
    public async Task A_hidden_span_is_announced_as_the_record_replaced()
    {
        await using (var db = _db.CreateContext(TenantId))
        {
            db.StateSpans.AddRange(Span(At, Pump, "first"), Span(At.AddSeconds(5), Other, "copy"));
            await db.SaveChangesAsync();
        }
        await AgeAsync(TimeSpan.FromMinutes(10));

        (await RunAsync()).Linked.Should().Be(2);

        var change = _changes.Changes.Should().ContainSingle().Subject;
        change.RecordType.Should().Be(typeof(StateSpan));
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Replaced.Cast<StateSpan>().Select(s => s.OriginalId).Should().Equal("copy");
        change.HasRecords.Should().BeFalse();
    }

    [Fact]
    public async Task The_trackers_are_asked_about_a_device_event_that_is_now_a_copy()
    {
        _reactor.Setup(r => r.GetReactedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.ToHashSet());
        var first = SiteChange(At, Pump);
        var copy = SiteChange(At.AddSeconds(20), Other);
        await using (var db = _db.CreateContext(TenantId))
        {
            db.DeviceEvents.AddRange(first, copy);
            await db.SaveChangesAsync();
        }
        await AgeAsync(TimeSpan.FromMinutes(10));

        await RunAsync();

        _reactor.Verify(r => r.OnRepickedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(events => events.Single().Id == first.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task<Guid> CreateBolusAsync(DateTime at, string source, IDuplicateLinker linker)
    {
        var repository = new BolusRepository(Contexts(), linker, new SystemAuditContext(), NullLogger<BolusRepository>.Instance);
        return (await repository.CreateAsync(new Bolus { Timestamp = at, Insulin = 2, DataSource = source }, WriteOrigin.Live)).Id;
    }

    private async Task<Guid> AddBolusAsync(DateTime at, string source)
    {
        await using var db = _db.CreateContext(TenantId);
        var bolus = new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = at, Insulin = 2, DataSource = source };
        db.Boluses.Add(bolus);
        await db.SaveChangesAsync();
        return bolus.Id;
    }

    private async Task AddNoteAsync(DateTime at)
    {
        await using var db = _db.CreateContext(TenantId);
        db.Notes.Add(new NoteEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = at, Text = "note", DataSource = Pump });
        await db.SaveChangesAsync();
    }

    private static DeviceEventEntity SiteChange(DateTime at, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        EventType = nameof(DeviceEventType.SiteChange),
        Timestamp = at,
        DataSource = source,
    };

    private static StateSpanEntity Span(DateTime at, string source, string originalId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        Category = nameof(StateSpanCategory.Override),
        State = "Custom",
        StartTimestamp = at,
        EndTimestamp = at.AddHours(1),
        Source = source,
        LegacyId = originalId,
    };

    private Task AgeAsync(TimeSpan age) => AgeAsync(age, age);

    private async Task AgeAsync(TimeSpan created, TimeSpan updated)
    {
        var (stored, changed) = (DateTime.UtcNow - created, DateTime.UtcNow - updated);
        await using var db = _db.CreateContext(TenantId);
        await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(e => e.SysCreatedAt, stored).SetProperty(e => e.SysUpdatedAt, changed));
        await db.Notes.ExecuteUpdateAsync(s => s.SetProperty(e => e.SysCreatedAt, stored).SetProperty(e => e.SysUpdatedAt, changed));
        await db.SensorGlucose.ExecuteUpdateAsync(s => s.SetProperty(e => e.SysCreatedAt, stored).SetProperty(e => e.SysUpdatedAt, changed));
        await db.DeviceEvents.ExecuteUpdateAsync(s => s.SetProperty(e => e.SysCreatedAt, stored).SetProperty(e => e.SysUpdatedAt, changed));
        await db.StateSpans.ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, stored).SetProperty(e => e.SysUpdatedAt, changed));
    }

    private async Task<List<Guid>> ShownBolusesAsync()
    {
        await using var db = _db.CreateContext(TenantId);
        return await db.Boluses.Where(b => !b.IsDuplicate).OrderBy(b => b.Timestamp).Select(b => b.Id).ToListAsync();
    }

    private static IDuplicateLinker FailingLinker()
    {
        var linker = new Mock<IDuplicateLinker>();
        linker.Setup(l => l.DeduplicateBatchAsync(It.IsAny<RecordType>(), It.IsAny<IReadOnlyList<DeduplicationInput>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated link failure"));
        return linker.Object;
    }

    /// <summary>Notes each pass, and fails one that holds a record of <paramref name="failing"/>.</summary>
    private sealed class Watching(IDuplicateLinker inner, params Guid[] failing) : IDuplicateLinker
    {
        public List<(RecordType Type, int Count)> Passes { get; } = [];

        public Task<DeduplicationBatchResult> DeduplicateBatchAsync(
            RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct = default)
        {
            Passes.Add((recordType, records.Count));
            return records.Any(r => failing.Contains(r.RecordId))
                ? throw new InvalidOperationException("Simulated link failure")
                : inner.DeduplicateBatchAsync(recordType, records, ct);
        }

        public Task<DeduplicationBatchResult> RelinkAsync(
            RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct = default) =>
            inner.RelinkAsync(recordType, records, ct);
    }

    private sealed class FailingReads : DbCommandInterceptor
    {
        public Func<string, bool>? FailWhen { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            FailWhen?.Invoke(command.CommandText) == true
                ? throw new InvalidOperationException("Simulated read failure")
                : ValueTask.FromResult(result);
    }
}
