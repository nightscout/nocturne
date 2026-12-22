using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A write to a stored row keeps the sync key (data source and sync identifier) the row was stored with, so the
/// reconcile that finds a connector's rows by it still finds a row another uploader sent again or a person edited. A
/// row whose stored source names no one uploader is claimed by the upsert that matches it: one with no source by any
/// upload, one with an import's label by an upload that names an uploader.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StoredDataSourceEditTests : IDisposable
{
    private const string Stored = "connector";
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000a5");
    private static readonly DateTime At = new(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;

    public StoredDataSourceEditTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private HeartRateRepository HeartRates() => new(_factory, TimeProvider.System);

    private StepCountRepository StepCounts() => new(_factory, TimeProvider.System);

    private MeterGlucoseRepository Meters() =>
        new(_factory, new TestAuditActor(), NullLogger<MeterGlucoseRepository>.Instance);

    private BolusRepository Boluses() =>
        new(_factory, new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
            NullLogger<BolusRepository>.Instance);

    private StateSpanRepository StateSpans() =>
        new(_factory, new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
            new Mock<ILogger<StateSpanRepository>>().Object);

    private static StateSpan Span(string? source) => new()
    {
        Category = StateSpanCategory.Exercise,
        State = "Running",
        StartTimestamp = At,
        EndTimestamp = At.AddHours(1),
        Source = source,
        OriginalId = "span-1",
    };

    [Theory]
    [InlineData("someone-else")]
    [InlineData(null)]
    public async Task EditingAHeartRate_KeepsItsStoredSource(string? sent)
    {
        await HeartRates().UpsertAsync(
            [new HeartRate { Mills = At.ToMills(), Bpm = 60, DataSource = Stored, SyncIdentifier = "hr-1" }]);
        var id = _context.HeartRates.Single().Id.ToString();

        var updated = await HeartRates().UpdateAsync(id, new HeartRate { Mills = At.ToMills(), Bpm = 90, DataSource = sent });

        updated!.Bpm.Should().Be(90);
        updated.DataSource.Should().Be(Stored);
        _context.HeartRates.AsNoTracking().Single().DataSource.Should().Be(Stored);
    }

    [Theory]
    [InlineData("someone-else")]
    [InlineData(null)]
    public async Task EditingAStepCount_KeepsItsStoredSource(string? sent)
    {
        await StepCounts().UpsertAsync(
            [new StepCount { Mills = At.ToMills(), Metric = 100, DataSource = Stored, SyncIdentifier = "st-1" }]);
        var id = _context.StepCounts.Single().Id.ToString();

        var updated = await StepCounts().UpdateAsync(id, new StepCount { Mills = At.ToMills(), Metric = 200, DataSource = sent });

        updated!.Metric.Should().Be(200);
        updated.DataSource.Should().Be(Stored);
        _context.StepCounts.AsNoTracking().Single().DataSource.Should().Be(Stored);
    }

    [Theory]
    [InlineData("someone-else")]
    [InlineData(null)]
    public async Task EditingAStateSpan_KeepsItsStoredSource(string? sent)
    {
        await StateSpans().UpsertStateSpanAsync(Span(Stored), WriteOrigin.Live);
        var rowId = _context.StateSpans.Single().Id.ToString();

        var edited = Span(sent);
        edited.State = "Cycling";
        var updated = await StateSpans().UpdateStateSpanAsync(rowId, edited, WriteOrigin.Live);

        updated!.State.Should().Be("Cycling");
        updated.Source.Should().Be(Stored);
        _context.StateSpans.AsNoTracking().Single().Source.Should().Be(Stored);
    }

    [Theory]
    [InlineData("someone-else")]
    [InlineData(null)]
    public async Task EditingAHeaderMappedV4Record_KeepsItsStoredSource(string? sent)
    {
        var created = await Meters().CreateAsync(
            new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = Stored, LegacyId = "meter-1" }, WriteOrigin.Live);

        var updated = await Meters().UpdateAsync(
            created.Id, new MeterGlucose { Mgdl = 130, Timestamp = At, DataSource = sent, LegacyId = "meter-1" }, WriteOrigin.Live);

        updated.Mgdl.Should().Be(130);
        updated.DataSource.Should().Be(Stored);
        _context.MeterGlucose.AsNoTracking().Single().DataSource.Should().Be(Stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("another-id")]
    public async Task EditingAHeartRate_KeepsItsStoredSyncIdentifier_SoTheSyncKeyReconcileStillFindsIt(string? sent)
    {
        await HeartRates().UpsertAsync(
            [new HeartRate { Mills = At.ToMills(), Bpm = 60, DataSource = Stored, SyncIdentifier = "hr-1" }]);
        var id = _context.HeartRates.Single().Id.ToString();

        await HeartRates().UpdateAsync(
            id, new HeartRate { Mills = At.ToMills(), Bpm = 90, DataSource = Stored, SyncIdentifier = sent });

        var keys = await HeartRates().GetSyncKeysAsync(Stored, At.AddHours(-1), At.AddHours(1), 10);
        keys.Should().ContainSingle().Which.Key.Should().Be("hr-1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("another-id")]
    public async Task EditingAHeaderMappedV4Record_KeepsItsStoredSyncIdentifier(string? sent)
    {
        var created = await Boluses().CreateAsync(
            new Bolus { Insulin = 2, Timestamp = At, DataSource = Stored, SyncIdentifier = "b-1" }, WriteOrigin.Live);

        var updated = await Boluses().UpdateAsync(
            created.Id, new Bolus { Insulin = 3, Timestamp = At, DataSource = "someone-else", SyncIdentifier = sent }, WriteOrigin.Live);

        updated.SyncIdentifier.Should().Be("b-1");
        updated.DataSource.Should().Be(Stored);
        var stored = _context.Boluses.AsNoTracking().Single();
        (stored.DataSource, stored.SyncIdentifier).Should().Be((Stored, "b-1"));
    }

    [Fact]
    public async Task ALegacyIdUpsert_KeepsTheStoredSourceOfTheRowItMatches()
    {
        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = Stored, LegacyId = "meter-1" }], WriteOrigin.Live);

        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 130, Timestamp = At, DataSource = "adopter", LegacyId = "meter-1" }], WriteOrigin.Live);

        var row = _context.MeterGlucose.AsNoTracking().Single();
        (row.Mgdl, row.DataSource).Should().Be((130, Stored));
    }

    [Fact]
    public async Task ALegacyIdUpsert_ClaimsARowStoredWithNoSource()
    {
        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, LegacyId = "meter-1" }], WriteOrigin.Live);

        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = "adopter", LegacyId = "meter-1" }], WriteOrigin.Live);

        _context.MeterGlucose.AsNoTracking().Single().DataSource.Should().Be("adopter");
    }

    [Fact]
    public async Task ALegacyIdResend_ThatChangesOnlyTheSource_IsUnchanged()
    {
        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = Stored, LegacyId = "meter-1" }], WriteOrigin.Live);

        var changes = new Mock<IRecordChangePublisher>();
        var entries = new Mock<IDataEventSink<Entry>>();
        var resent = new MeterGlucoseRepository(
            _factory, new TestAuditActor(), NullLogger<MeterGlucoseRepository>.Instance, changes.Object, entries.Object);

        var batch = await resent.BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = "adopter", LegacyId = "meter-1" }], WriteOrigin.Live);

        batch.Outcomes["meter-1"].Outcome.Should().Be(UpsertOutcome.Unchanged);
        changes.VerifyNoOtherCalls();
        entries.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ABulkUpsertOfABolus_KeepsTheStoredSyncKeyOfTheRowItMatches()
    {
        await Boluses().BulkUpsertAsync(
            [new Bolus { Insulin = 2, Timestamp = At, DataSource = Stored, SyncIdentifier = "b-1", LegacyId = "bolus-1" }],
            WriteOrigin.Live);

        await Boluses().BulkUpsertAsync(
            [new Bolus { Insulin = 3, Timestamp = At, DataSource = "adopter", SyncIdentifier = "b-2", LegacyId = "bolus-1" }],
            WriteOrigin.Live);

        var row = _context.Boluses.AsNoTracking().Single();
        (row.Insulin, row.DataSource, row.SyncIdentifier).Should().Be((3, Stored, "b-1"));
    }

    [Fact]
    public async Task ABulkUpsertOfABolus_ClaimsARowStoredWithNoSource_AsAPair()
    {
        await Boluses().BulkUpsertAsync(
            [new Bolus { Insulin = 2, Timestamp = At, LegacyId = "bolus-1" }], WriteOrigin.Live);

        await Boluses().BulkUpsertAsync(
            [new Bolus { Insulin = 2, Timestamp = At, DataSource = "adopter", SyncIdentifier = "b-2", LegacyId = "bolus-1" }],
            WriteOrigin.Live);

        var row = _context.Boluses.AsNoTracking().Single();
        (row.DataSource, row.SyncIdentifier).Should().Be(("adopter", "b-2"));
    }

    /// <summary>The sync key a bolus stored with the first source holds after an upsert sent with the second.</summary>
    public static TheoryData<string?, string?, string, string> Claims => new()
    {
        { DataSources.NightscoutApiImport, "adopter", "adopter", "sent" },
        { DataSources.MongoDbImport, "adopter", "adopter", "sent" },
        { DataSources.NightscoutApiImport, DataSources.NightscoutConnector, DataSources.NightscoutConnector, "sent" },
        { DataSources.NightscoutApiImport, null, DataSources.NightscoutApiImport, "stored" },
        { DataSources.NightscoutApiImport, "", DataSources.NightscoutApiImport, "stored" },
        { DataSources.NightscoutApiImport, DataSources.MongoDbImport, DataSources.NightscoutApiImport, "stored" },
        { DataSources.MongoDbImport, DataSources.NightscoutApiImport, DataSources.MongoDbImport, "stored" },
        { null, DataSources.NightscoutApiImport, DataSources.NightscoutApiImport, "sent" },
        { "", "adopter", "adopter", "sent" },
        { Stored, DataSources.NightscoutApiImport, Stored, "stored" },
    };

    [Theory]
    [MemberData(nameof(Claims))]
    public async Task AnUpsertClaimsARowNoOneUploaderStored_AsAPair(
        string? stored, string? uploaded, string source, string syncIdentifier)
    {
        await Boluses().CreateAsync(
            new Bolus { Insulin = 2, Timestamp = At, DataSource = stored, SyncIdentifier = "stored", LegacyId = "bolus-1" },
            WriteOrigin.Live);

        await Boluses().BulkUpsertAsync(
            [new Bolus { Insulin = 3, Timestamp = At, DataSource = uploaded, SyncIdentifier = "sent", LegacyId = "bolus-1" }],
            WriteOrigin.Live);

        var row = _context.Boluses.AsNoTracking().Single();
        (row.Insulin, row.DataSource, row.SyncIdentifier).Should().Be((3, source, syncIdentifier));
    }

    [Fact]
    public async Task EditingAnImportedRecord_DoesNotClaimIt()
    {
        var created = await Boluses().CreateAsync(
            new Bolus { Insulin = 2, Timestamp = At, DataSource = DataSources.NightscoutApiImport, SyncIdentifier = "b-1" },
            WriteOrigin.Live);

        await Boluses().UpdateAsync(
            created.Id, new Bolus { Insulin = 3, Timestamp = At, DataSource = "someone-else", SyncIdentifier = "b-2" }, WriteOrigin.Live);

        var row = _context.Boluses.AsNoTracking().Single();
        (row.Insulin, row.DataSource, row.SyncIdentifier).Should().Be((3, DataSources.NightscoutApiImport, "b-1"));
    }

    [Fact]
    public async Task AnImportedRecordWhoseClaimedSyncKeyAnotherRowHolds_KeepsItsLabelAndSyncIdentifier()
    {
        await Boluses().CreateAsync(
            new Bolus { Insulin = 2, Timestamp = At, DataSource = DataSources.NightscoutApiImport, SyncIdentifier = "b-1", LegacyId = "bolus-1" },
            WriteOrigin.Live);
        await Boluses().CreateAsync(
            new Bolus { Insulin = 5, Timestamp = At.AddHours(1), DataSource = "adopter", SyncIdentifier = "b-2", LegacyId = "bolus-2" },
            WriteOrigin.Live);

        await Boluses().BulkUpsertAsync(
            [new Bolus { Insulin = 3, Timestamp = At, DataSource = "adopter", SyncIdentifier = "b-2", LegacyId = "bolus-1" }],
            WriteOrigin.Live);

        var rows = _context.Boluses.AsNoTracking().OrderBy(b => b.LegacyId).ToList();
        rows.Select(b => (b.Insulin, b.DataSource, b.SyncIdentifier))
            .Should().Equal((3, DataSources.NightscoutApiImport, "b-1"), (5, "adopter", "b-2"));
    }

    /// <summary>
    /// Write-back sends no document the Nightscout connector pulled, so a live pull is no sign that the row
    /// was sent, and does not take back the sign another live write left.
    /// </summary>
    [Theory]
    [InlineData(WriteOrigin.Backfill, DataSources.NightscoutConnector, true, false)]
    [InlineData(WriteOrigin.Backfill, DataSources.NightscoutConnector, false, true)]
    [InlineData(WriteOrigin.Backfill, "adopter", false, true)]
    [InlineData(WriteOrigin.Live, DataSources.NightscoutConnector, true, true)]
    public async Task ALiveUpsertMarksTheStoredRowWrittenLive_UnlessItIsAPull(
        WriteOrigin storedBy, string uploaded, bool isPull, bool marked)
    {
        await Boluses().CreateAsync(
            new Bolus { Insulin = 2, Timestamp = At, DataSource = Stored, LegacyId = "bolus-1" }, storedBy);

        using (isPull ? NightscoutPull.Begin() : null)
            await Boluses().BulkUpsertAsync(
                [new Bolus { Insulin = 3, Timestamp = At, DataSource = uploaded, LegacyId = "bolus-1" }], WriteOrigin.Live);

        var row = _context.Boluses.AsNoTracking().Single();
        (row.Insulin, row.DataSource, row.WrittenLive).Should().Be((3, Stored, marked));
    }

    [Fact]
    public async Task APullOfAStateSpanAnotherUploaderStored_DoesNotMarkItWrittenLive()
    {
        await StateSpans().UpsertStateSpanAsync(Span(Stored), WriteOrigin.Backfill);
        var pulled = Span(DataSources.NightscoutConnector);
        pulled.State = "Cycling";

        using (NightscoutPull.Begin())
            await StateSpans().BulkUpsertAsync([pulled], WriteOrigin.Live);

        var row = _context.StateSpans.AsNoTracking().Single();
        (row.State, row.Source, row.WrittenLive).Should().Be(("Cycling", Stored, false));
    }

    [Fact]
    public async Task AHeartRateUpsertMatchedByItsRecordId_KeepsTheStoredSyncKey()
    {
        const string recordId = "5f0000000000000000000001";
        await HeartRates().UpsertAsync(
            [new HeartRate { Id = recordId, Mills = At.ToMills(), Bpm = 60, DataSource = Stored, SyncIdentifier = "hr-1" }]);

        await HeartRates().UpsertAsync(
            [new HeartRate { Id = recordId, Mills = At.ToMills(), Bpm = 70, DataSource = "adopter", SyncIdentifier = "hr-2" }]);

        var row = _context.HeartRates.AsNoTracking().Single();
        (row.Bpm, row.DataSource, row.SyncIdentifier).Should().Be((70, Stored, "hr-1"));
    }

    [Fact]
    public async Task AStateSpanFoldMatchedByItsOriginalId_KeepsTheStoredSource()
    {
        await StateSpans().UpsertStateSpanAsync(Span(Stored), WriteOrigin.Live);

        var resent = Span("adopter");
        resent.State = "Cycling";
        await StateSpans().BulkUpsertAsync([resent], WriteOrigin.Live);

        var row = _context.StateSpans.AsNoTracking().Single();
        (row.State, row.Source).Should().Be(("Cycling", Stored));
    }

    [Fact]
    public async Task AStateSpanUpsert_ClaimsASpanStoredWithNoSource()
    {
        await StateSpans().UpsertStateSpanAsync(Span(null), WriteOrigin.Live);

        await StateSpans().UpsertStateSpanAsync(Span("adopter"), WriteOrigin.Live);

        _context.StateSpans.AsNoTracking().Single().Source.Should().Be("adopter");
    }

    /// <summary>
    /// A Nightscout pull reaches a span write-back may have sent only with an edit made upstream, which keeps the
    /// span's own source. Any other span stored with no source is claimed, by a pull as by any upsert.
    /// </summary>
    [Theory]
    [InlineData(WriteOrigin.Live, "sent", true, null)]
    [InlineData(WriteOrigin.Live, null, true, null)]
    [InlineData(WriteOrigin.Backfill, "sent", true, null)]
    [InlineData(WriteOrigin.Backfill, null, true, "adopter")]
    [InlineData(WriteOrigin.Live, "sent", false, "adopter")]
    public async Task AStateSpanUpsert_ClaimsASpanStoredWithNoSource_UnlessAPullEditsOneWriteBackMayHaveSent(
        WriteOrigin storedBy, string? sentFingerprint, bool isPull, string? source)
    {
        await StateSpans().UpsertStateSpanAsync(Span(null), storedBy);
        var stored = _context.StateSpans.Single();
        stored.WriteBackSentFingerprint = sentFingerprint;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var resent = Span("adopter");
        resent.State = "Cycling";

        using (isPull ? NightscoutPull.Begin() : null)
            await StateSpans().BulkUpsertAsync([resent], WriteOrigin.Live);

        var row = _context.StateSpans.AsNoTracking().Single();
        (row.State, row.Source).Should().Be(("Cycling", source));
    }

    [Theory]
    [InlineData("someone-else")]
    [InlineData(null)]
    public async Task ABatchEditOfStateSpans_KeepsTheStoredSource(string? sent)
    {
        await StateSpans().UpsertStateSpanAsync(Span(Stored), WriteOrigin.Live);
        var edited = Span(sent);
        edited.State = "Cycling";
        edited.Id = "span-1";

        await StateSpans().UpdateStateSpansAsync([edited], WriteOrigin.Live);

        var row = _context.StateSpans.AsNoTracking().Single();
        (row.State, row.Source).Should().Be(("Cycling", Stored));
    }

    [Fact]
    public async Task ABatchEditOfStateSpans_DoesNotClaimASpanStoredWithNoSource()
    {
        await StateSpans().UpsertStateSpanAsync(Span(null), WriteOrigin.Live);
        var edited = Span("someone-else");
        edited.Id = "span-1";

        await StateSpans().UpdateStateSpansAsync([edited], WriteOrigin.Live);

        _context.StateSpans.AsNoTracking().Single().Source.Should().BeNull();
    }

    [Fact]
    public async Task ASystemEventUpsertMatchedByItsOriginalId_KeepsTheStoredSource()
    {
        var events = new SystemEventRepository(_factory);
        await events.UpsertSystemEventAsync(
            new SystemEvent { Mills = At.ToMills(), Source = Stored, OriginalId = "event-1", Description = "first" });

        await events.UpsertSystemEventAsync(
            new SystemEvent { Mills = At.ToMills(), Source = "adopter", OriginalId = "event-1", Description = "second" });

        var row = _context.SystemEvents.AsNoTracking().Single();
        (row.Description, row.Source).Should().Be(("second", Stored));
    }

    [Fact]
    public async Task ASystemEventUpsert_ClaimsAnEventStoredWithNoSource()
    {
        var events = new SystemEventRepository(_factory);
        await events.UpsertSystemEventAsync(new SystemEvent { Mills = At.ToMills(), OriginalId = "event-1" });

        await events.UpsertSystemEventAsync(
            new SystemEvent { Mills = At.ToMills(), Source = "adopter", OriginalId = "event-1" });

        _context.SystemEvents.AsNoTracking().Single().Source.Should().Be("adopter");
    }

    [Fact]
    public async Task ASourceKeyedRead_StillFindsARowAnotherUploaderSentAgain()
    {
        const string recordId = "5f0000000000000000000001";
        await HeartRates().UpsertAsync(
            [new HeartRate { Id = recordId, Mills = At.ToMills(), Bpm = 60, DataSource = Stored }]);
        await HeartRates().UpsertAsync(
            [new HeartRate { Id = recordId, Mills = At.ToMills(), Bpm = 70, DataSource = "adopter" }]);

        var found = await new DecomposedActivityKeys(_factory, TimeProvider.System).GetFingerprintsFromSourceAsync(Stored, [recordId]);

        found.Keys.Should().ContainSingle().Which.Should().Be(recordId);
    }

    [Fact]
    public async Task EditingAHeartRateStoredWithNoSource_DoesNotClaimIt()
    {
        await HeartRates().UpsertAsync([new HeartRate { Mills = At.ToMills(), Bpm = 60 }]);
        var id = _context.HeartRates.Single().Id.ToString();

        await HeartRates().UpdateAsync(id, new HeartRate { Mills = At.ToMills(), Bpm = 90, DataSource = "someone-else" });

        _context.HeartRates.AsNoTracking().Single().DataSource.Should().BeNull();
    }

    [Fact]
    public async Task AHeartRateUpsertMatchedBySyncKey_UpdatesTheStoredRow()
    {
        await HeartRates().UpsertAsync(
            [new HeartRate { Mills = At.ToMills(), Bpm = 60, DataSource = Stored, SyncIdentifier = "hr-1" }]);

        await HeartRates().UpsertAsync(
            [new HeartRate { Mills = At.ToMills(), Bpm = 80, DataSource = Stored, SyncIdentifier = "hr-1" }]);

        var row = _context.HeartRates.AsNoTracking().Single();
        (row.Bpm, row.DataSource, row.SyncIdentifier).Should().Be((80, Stored, "hr-1"));
    }

    [Fact]
    public async Task AHeartRateEditedByAPerson_IsStillPurgedWithItsSource()
    {
        await HeartRates().UpsertAsync(
            [new HeartRate { Mills = At.ToMills(), Bpm = 60, DataSource = Stored, SyncIdentifier = "hr-1" }]);
        var id = _context.HeartRates.Single().Id.ToString();
        await HeartRates().UpdateAsync(id, new HeartRate { Mills = At.ToMills(), Bpm = 90, DataSource = "manual" });

        var purged = await HeartRates().PurgeSourceAsync(Stored);

        purged.Should().Be(1);
    }

    [Fact]
    public async Task AStateSpanEditedByAPerson_IsStillDeletedWithItsSource()
    {
        await StateSpans().UpsertStateSpanAsync(Span(Stored), WriteOrigin.Live);
        var rowId = _context.StateSpans.Single().Id.ToString();
        await StateSpans().UpdateStateSpanAsync(rowId, Span("manual"), WriteOrigin.Live);

        var deleted = await _context.AuditedSoftDeleteAsync(
            _context.StateSpans.Where(s => s.Source == Stored), auditContext: null, $"data_source={Stored}");

        deleted.Should().Be(1);
    }
}
