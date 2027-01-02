using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A span sent by a legacy id another row already holds, through the keyed write (a connector's publish
/// or the v4 create) and through a v1/v3 fold.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public sealed class StateSpanKeyedWriteTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const string Key = "tandem_usermode_1300";
    private const string Tandem = "tconnectsync-connector";
    private const string Glooko = "glooko-connector";
    private static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 6, 10, 11, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Tally _held = new();
    private readonly Changes _changes = new();
    private readonly Warnings _warnings = new();
    private readonly StateSpanRepository _repository;

    public StateSpanKeyedWriteTests()
    {
        var audit = new TestAuditActor { SubjectId = Guid.NewGuid(), SubjectName = "tester", AuthType = "SessionCookie" };
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor());
        _context = _db.CreateContext();
        _context.AttributedTo(audit);
        _repository = new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), audit,
            _warnings, _changes, _held);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task A_keyed_write_over_a_span_its_source_moved_to_another_category_keeps_the_category()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row =>
        {
            row.Category = nameof(StateSpanCategory.Override);
            row.MetadataJson = """{"chosen":"by a person"}""";
        });

        _changes.Announced.Clear();

        var answer = await _repository.UpsertStateSpanAsync(
            Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End.AddMinutes(30)), WriteOrigin.Live);

        answer.Category.Should().Be(StateSpanCategory.Override);
        _changes.Announced.SelectMany(change => change.Deleted.Cast<object>()).Should().BeEmpty("the span stays in its category");
        var row = await RowAsync();
        row.Category.Should().Be(nameof(StateSpanCategory.Override));
        row.MetadataJson.Should().Be("""{"chosen":"by a person"}""");
        row.Source.Should().Be(Tandem);
        (row.State, row.StartTimestamp, row.EndTimestamp)
            .Should().Be(("Exercise (Timed)", Start.AddMinutes(5), (DateTime?)End.AddMinutes(30)));
        _held.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_keyed_write_with_no_end_over_a_span_a_person_made_a_data_exclusion_is_refused()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = nameof(StateSpanCategory.DataExclusion));

        var write = () => _repository.UpsertStateSpanAsync(
            Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), end: null), WriteOrigin.Live);

        await write.Should().ThrowAsync<DataExclusionWithoutEndException>();
        await TheExclusionIsUntouchedAsync();
    }

    [Fact]
    public async Task A_connector_bulk_write_with_no_end_over_a_span_a_person_made_a_data_exclusion_leaves_it_and_writes_the_rest()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = nameof(StateSpanCategory.DataExclusion));
        _changes.Announced.Clear();
        var other = Span(Tandem, "Exercise", Start.AddHours(5), end: null);
        other.OriginalId = "tandem_usermode_1800";

        BulkWrite<StateSpan> written;
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()))
            written = await _repository.CreateActivitiesAsStateSpansAsync(
                [Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), end: null), other], WriteOrigin.Live);

        await TheExclusionIsUntouchedAsync();
        written.Unchanged.Should().ContainSingle().Which.EndTimestamp.Should().Be(End);
        written.SkippedDeleted.Should().Be(0);
        _changes.Announced.SelectMany(change => change.Updated.Cast<object>()).Should().BeEmpty();
        await using var db = _db.CreateContext();
        (await db.StateSpans.SingleAsync(row => row.LegacyId == other.OriginalId)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task A_keyed_write_with_an_end_over_a_span_a_person_made_a_data_exclusion_moves_it()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = nameof(StateSpanCategory.DataExclusion));

        await _repository.UpsertStateSpanAsync(Span(Tandem, "Exercise", Start, End.AddMinutes(30)), WriteOrigin.Live);

        var row = await RowAsync();
        (row.Category, row.EndTimestamp).Should().Be((nameof(StateSpanCategory.DataExclusion), (DateTime?)End.AddMinutes(30)));
    }

    [Fact]
    public async Task A_new_data_exclusion_with_no_end_is_refused_and_not_stored()
    {
        var sent = Span(Tandem, nameof(DataExclusionState.SensorError), Start, end: null);
        sent.Category = StateSpanCategory.DataExclusion;

        var write = () => _repository.UpsertStateSpanAsync(sent, WriteOrigin.Backfill);

        await write.Should().ThrowAsync<DataExclusionWithoutEndException>();
        await using var db = _db.CreateContext();
        (await db.StateSpans.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_keyed_write_over_a_span_of_another_source_is_refused_and_counted()
    {
        await SeedAsync(Glooko);

        var write = () => _repository.UpsertStateSpanAsync(
            Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End), WriteOrigin.Live);

        await write.Should().ThrowAsync<RecreationBlockedException>();
        await TheGlookoRowIsUntouchedAsync();
        _held.Count.Should().Be(1);
        _warnings.Messages.Should().ContainSingle().Which.Should()
            .Contain(Key).And.Contain(Tandem).And.Contain(Glooko).And.Contain("was not written");
    }

    [Fact]
    public async Task A_keyed_write_with_no_state_over_a_span_its_source_moved_to_another_category_stores_an_empty_state()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = nameof(StateSpanCategory.Override));

        var sent = Span(Tandem, "ignored", Start, End);
        sent.State = null;
        await _repository.UpsertStateSpanAsync(sent, WriteOrigin.Live);

        (await RowAsync()).State.Should().BeEmpty();
    }

    [Fact]
    public async Task A_keyed_write_over_a_span_of_its_source_and_category_writes_it_whole()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.MetadataJson = """{"sent":"before"}""");

        await _repository.UpsertStateSpanAsync(Span(Tandem, "Exercise (Timed)", Start, End), WriteOrigin.Live);

        (await RowAsync()).MetadataJson.Should().Contain("by the uploader");
    }

    [Fact]
    public async Task An_activity_fold_over_a_span_of_another_source_writes_it()
    {
        await SeedAsync(Glooko);

        await _repository.CreateActivitiesAsStateSpansAsync(
            [Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End)], WriteOrigin.Live);

        (await RowAsync()).State.Should().Be("Exercise (Timed)");
        _held.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_span_an_erasure_blocks_is_counted_as_deleted_not_as_held()
    {
        await using (var db = _db.CreateContext())
        {
            db.RecreationBlocks.Add(new RecreationBlockEntity
            {
                TenantId = TenantId,
                RecordTable = "state_spans",
                KeyKind = RecreationBlockKind.LegacyId,
                Key = Key,
                DataSource = Tandem,
                DeletedAt = Start,
            });
            await db.SaveChangesAsync();
        }

        BulkWrite<StateSpan> written;
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()))
            written = await _repository.CreateActivitiesAsStateSpansAsync(
                [Span(Tandem, "Exercise", Start, End)], WriteOrigin.Live);

        written.SkippedDeleted.Should().Be(1);
        _held.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_connector_bulk_write_over_a_span_of_another_source_writes_nothing_and_counts_it()
    {
        await SeedAsync(Glooko);

        IReadOnlyList<StateSpanUpsert> written;
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()))
            written = await _repository.BulkUpsertAsync(
                [Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End)], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Should().Match<StateSpanUpsert>(
            upsert => upsert.HeldByAnotherSource && upsert.Outcome == null);
        await TheGlookoRowIsUntouchedAsync();
        _held.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_connector_activity_write_held_by_another_source_is_not_counted_as_deleted()
    {
        await SeedAsync(Glooko);

        BulkWrite<StateSpan> written;
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()))
            written = await _repository.CreateActivitiesAsStateSpansAsync(
                [Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End)], WriteOrigin.Live);

        written.Should().BeEmpty();
        written.SkippedDeleted.Should().Be(0);
        _held.Count.Should().Be(1);
    }

    /// <summary>
    /// A fold's span that a person moved stays for a connector, which is told of no other source, and for a Nightscout
    /// pull. A v4 client still writes its times.
    /// </summary>
    [Theory]
    [InlineData("connector")]
    [InlineData("pull")]
    [InlineData("client")]
    public async Task A_moved_span_under_the_key_of_a_fold_stays_for_a_connector_and_a_pull_and_takes_the_times_of_a_v4_client(string writer)
    {
        await SeedAsync(Tandem);
        var key = PumpModeSpanKeys.Of(Guid.NewGuid());
        await StoredAsync(row => (row.LegacyId, row.Category) = (key, nameof(StateSpanCategory.DataExclusion)));
        var span = Span(Tandem, "Sent", Start.AddMinutes(5), End.AddMinutes(5));
        (span.OriginalId, span.Category) = (key, StateSpanCategory.PumpMode);

        if (writer == "client")
            await _repository.UpsertStateSpanAsync(span, WriteOrigin.Live);
        else
            using (writer == "pull" ? NightscoutPull.Begin() : UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()))
                (await _repository.BulkUpsertAsync([span], WriteOrigin.Live)).Should().ContainSingle().Which.Kept.Should().BeNull();

        await using var db = _db.CreateContext();
        var row = await db.StateSpans.SingleAsync(s => s.LegacyId == key);
        (row.Category, row.StartTimestamp).Should().Be((nameof(StateSpanCategory.DataExclusion), writer == "client" ? Start.AddMinutes(5) : Start));
        _held.Count.Should().Be(0);
    }

    public static TheoryData<bool> Folds => [false, true];

    [Theory]
    [MemberData(nameof(Folds))]
    public async Task A_fold_overwrites_a_span_of_another_source(bool restated)
    {
        await SeedAsync(Glooko);

        using (restated ? UpstreamFingerprintScope.OpenRestated(new HashSet<string> { Key }) : null)
            await _repository.BulkUpsertAsync(
                [Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End)], WriteOrigin.Live);

        var row = await RowAsync();
        (row.State, row.StartTimestamp).Should().Be(("Exercise (Timed)", Start.AddMinutes(5)));
        _held.Count.Should().Be(0);
    }

    /// <summary>A record's id does not carry the right to write the span that holds it.</summary>
    [Theory]
    [InlineData(StateSpanCategory.PumpMode, StateSpanCategory.Exercise)]
    [InlineData(StateSpanCategory.PumpConnectivity, StateSpanCategory.Override)]
    [InlineData(StateSpanCategory.DataExclusion, StateSpanCategory.Exercise)]
    [InlineData(StateSpanCategory.DataExclusion, StateSpanCategory.PumpMode)]
    [InlineData(StateSpanCategory.TemporaryTarget, StateSpanCategory.PumpMode)]
    public async Task A_fold_over_a_span_written_with_another_scope_writes_nothing(
        StateSpanCategory stored, StateSpanCategory sent)
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = stored.ToString());
        var span = Span(Tandem, "Sent", Start.AddMinutes(5), End.AddMinutes(5));
        span.Category = sent;

        var written = await _repository.BulkUpsertAsync([span], WriteOrigin.Live);

        written.Should().ContainSingle().Which.HeldByAnotherSource.Should().BeTrue();
        var row = await RowAsync();
        (row.Category, row.State, row.StartTimestamp, row.EndTimestamp)
            .Should().Be((stored.ToString(), "Exercise", Start, (DateTime?)End));
    }

    /// <summary>The override of a device status may write over its own span, and over no other override.</summary>
    [Theory]
    [InlineData("devicestatus", Tandem, true)]
    [InlineData(null, Tandem, true)]
    [InlineData(null, "manual", false)]
    [InlineData("treatments", Tandem, false)]
    public async Task An_override_of_a_device_status_writes_only_over_one_of_a_device_status(
        string? storedCollection, string storedSource, bool writes)
    {
        await SeedAsync(storedSource);
        await StoredAsync(row =>
        {
            row.Category = nameof(StateSpanCategory.Override);
            row.MetadataJson = storedCollection is null ? "{}" : $$"""{"collection":"{{storedCollection}}"}""";
        });
        var span = Span(Tandem, "Sent", Start, End);
        span.Category = StateSpanCategory.Override;
        span.Metadata = new Dictionary<string, object> { ["collection"] = "devicestatus" };

        await _repository.BulkUpsertAsync([span], WriteOrigin.Live);

        (await RowAsync()).State.Should().Be(writes ? "Sent" : "Exercise");
    }

    [Fact]
    public async Task A_nightscout_pull_over_a_span_of_another_source_writes_as_a_fold_and_keeps_the_source()
    {
        await SeedAsync(Glooko);

        using (NightscoutPull.Begin())
        {
            await _repository.UpsertStateSpanAsync(
                Span(DataSources.NightscoutConnector, "Exercise (Timed)", Start.AddMinutes(5), End), WriteOrigin.Live);
            using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()))
                await _repository.BulkUpsertAsync(
                    [Span(DataSources.NightscoutConnector, "Exercise (Stopped)", Start.AddMinutes(10), End)], WriteOrigin.Live);
        }

        var row = await RowAsync();
        (row.Source, row.State, row.StartTimestamp).Should().Be((Glooko, "Exercise (Stopped)", Start.AddMinutes(10)));
        _held.Count.Should().Be(0);
    }

    /// <summary>
    /// An activity the history clamp refuses is left out, named and logged under its source, or under the API when it
    /// has none, and the rest of its batch is stored.
    /// </summary>
    [Theory]
    [InlineData(Tandem, Tandem)]
    [InlineData(null, "api")]
    public async Task An_activity_the_history_clamp_refuses_is_left_out_and_the_rest_are_stored(string? source, string loggedAs)
    {
        using var db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new RefusingKey());
        var repository = new StateSpanRepository(
            new SuppliedContextFactory(db.CreateContext), Mock.Of<IDuplicateLinker>(), new TestAuditActor { IsSystem = true }, _warnings);
        var stored = Span(Tandem, "Exercise", Start, End);
        stored.OriginalId = "stored";
        var refused = Span(source, "Exercise", Start, End);

        var written = await repository.CreateActivitiesAsStateSpansAsync([stored, refused], WriteOrigin.Live);

        written.Select(s => s.OriginalId).Should().Equal("stored");
        var rejection = written.Rejected.Should().ContainSingle().Subject;
        (rejection.Index, rejection.Reason).Should().Be((1, new HistoryClampRefusalException().Message));
        rejection.Record.Should().BeSameAs(refused);
        _warnings.Messages.Should().ContainSingle().Which.Should()
            .Contain(nameof(StateSpan)).And.Contain($"from {loggedAs}:").And.Contain(rejection.Reason);
    }

    /// <summary>Refuses a save of the span stored under <see cref="Key"/>, as the clamp refuses one it hides.</summary>
    private sealed class RefusingKey : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<StateSpanEntity>().Any(e => e.Entity.LegacyId == Key)
                ? throw new HistoryClampRefusalException()
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>The history clamp shows a live span still open, or ended at or after the start of its window.</summary>
    [Theory]
    [InlineData(null, false, true)]
    [InlineData(0, false, true)]
    [InlineData(1, false, true)]
    [InlineData(-1, false, false)]
    [InlineData(null, true, false)]
    public void A_span_is_in_the_window_when_live_and_open_or_ended_no_earlier_than_its_start(
        int? endedMinutesAfterStart, bool deleted, bool expected)
    {
        var row = new StateSpanEntity
        {
            EndTimestamp = endedMinutesAfterStart is { } minutes ? Start.AddMinutes(minutes) : null,
            DeletedAt = deleted ? Start : null,
        };

        StateSpanRepository.AnyInWindow([row], Start + Nocturne.Core.Models.Authorization.HistoryClamp.Window).Should().Be(expected);
    }

    public static TheoryData<string?> Claimable => [null, DataSources.MongoDbImport, DataSources.NightscoutApiImport];

    [Theory]
    [MemberData(nameof(Claimable))]
    public async Task A_keyed_write_claims_a_span_no_uploader_holds(string? stored)
    {
        await SeedAsync(stored);

        await _repository.UpsertStateSpanAsync(
            Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End), WriteOrigin.Live);

        var row = await RowAsync();
        (row.Source, row.State).Should().Be((Tandem, "Exercise (Timed)"));
        _held.Count.Should().Be(0);
    }

    private static readonly IReadOnlySet<StateSpanCategory> Activities =
        new HashSet<StateSpanCategory> { StateSpanCategory.Exercise, StateSpanCategory.Illness };

    /// <summary>A null source is one the write would claim, and so write whole, category included.</summary>
    [Theory]
    [InlineData(Tandem, false)]
    [InlineData(null, false)]
    [InlineData(Glooko, false)]
    [InlineData(Tandem, true)]
    public async Task A_keyed_write_over_a_span_of_a_category_its_writer_may_not_write_is_refused(string? stored, bool deleted)
    {
        await SeedAsync(stored);
        await StoredAsync(row => row.Category = nameof(StateSpanCategory.DataExclusion));
        if (deleted)
            await _repository.DeleteStateSpanAsync(Key, WriteOrigin.Live);
        _changes.Announced.Clear();

        var write = () => _repository.UpsertStateSpanAsync(
            Span(Tandem, "Exercise (Timed)", Start.AddMinutes(5), End.AddMinutes(30)), Activities, WriteOrigin.Live);

        (await write.Should().ThrowAsync<StateSpanCategoryRefusedException>())
            .Which.Category.Should().Be(StateSpanCategory.DataExclusion);
        _changes.Announced.Should().BeEmpty();
        if (!deleted)
            await TheExclusionIsUntouchedAsync();
    }

    [Fact]
    public async Task A_keyed_write_over_a_span_of_another_category_its_writer_may_write_is_written()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = nameof(StateSpanCategory.Illness));

        await _repository.UpsertStateSpanAsync(Span(Tandem, "Exercise (Timed)", Start, End), Activities, WriteOrigin.Live);

        var row = await RowAsync();
        (row.Category, row.State).Should().Be((nameof(StateSpanCategory.Illness), "Exercise (Timed)"));
    }

    [Fact]
    public async Task A_keyed_write_over_a_span_of_a_category_this_build_lacks_needs_full_access()
    {
        await SeedAsync(Tandem);
        await StoredAsync(row => row.Category = "Retired");

        var write = () => _repository.UpsertStateSpanAsync(Span(Tandem, "Exercise", Start, End), Activities, WriteOrigin.Live);

        (await write.Should().ThrowAsync<StateSpanCategoryRefusedException>())
            .Which.Category.Should().Be(StateSpanCategory.Profile);
    }

    [Fact]
    public async Task A_new_span_is_written_whatever_its_writer_may_not_write()
    {
        await _repository.UpsertStateSpanAsync(Span(Tandem, "Exercise", Start, End), Activities, WriteOrigin.Live);

        (await RowAsync()).Category.Should().Be(nameof(StateSpanCategory.Exercise));
    }

    private async Task SeedAsync(string? source) =>
        await _repository.BulkUpsertAsync([Span(source, "Exercise", Start, End)], WriteOrigin.Live);

    private async Task TheExclusionIsUntouchedAsync()
    {
        var row = await RowAsync();
        (row.Category, row.State, row.StartTimestamp, row.EndTimestamp)
            .Should().Be((nameof(StateSpanCategory.DataExclusion), "Exercise", Start, (DateTime?)End));
    }

    private async Task TheGlookoRowIsUntouchedAsync()
    {
        var row = await RowAsync();
        (row.Source, row.State, row.StartTimestamp, row.EndTimestamp)
            .Should().Be((Glooko, "Exercise", Start, (DateTime?)End));
    }

    private async Task StoredAsync(Action<StateSpanEntity> change)
    {
        await using var db = _db.CreateContext();
        change(await db.StateSpans.SingleAsync(row => row.LegacyId == Key));
        await db.SaveChangesAsync();
    }

    private async Task<StateSpanEntity> RowAsync()
    {
        await using var db = _db.CreateContext();
        return await db.StateSpans.AsNoTracking().SingleAsync(row => row.LegacyId == Key);
    }

    private static StateSpan Span(string? source, string state, DateTime start, DateTime? end) => new()
    {
        OriginalId = Key,
        Source = source,
        Category = StateSpanCategory.Exercise,
        State = state,
        StartTimestamp = start,
        EndTimestamp = end,
        Metadata = new Dictionary<string, object> { ["sent"] = "by the uploader" },
    };

    private sealed class Changes : IRecordChangePublisher
    {
        public List<RecordTypeChange> Announced { get; } = [];

        public Task PublishAsync(RecordsChanged batch, CancellationToken ct)
        {
            Announced.AddRange(batch.Changes.Where(c => c.HasRecords));
            return Task.CompletedTask;
        }
    }

    private sealed class Warnings : ILogger<StateSpanRepository>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Messages.Add(formatter(state, exception));
        }
    }

    private sealed class Tally : IHeldByAnotherSourceTally
    {
        public int Count { get; private set; }

        public void AddHeldByAnotherSource(int count) => Count += count;
    }
}
