using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// An edit of a stored row keeps the sync key (data source and sync identifier) the row was stored with, so the
/// reconcile that finds a connector's rows by it still finds an edited one. An upsert that matches a row by its record id
/// re-attributes it.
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
    public async Task ALegacyIdUpsert_StillReattributesTheRowItMatches()
    {
        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = Stored, LegacyId = "meter-1" }], WriteOrigin.Live);

        await Meters().BulkUpsertByLegacyIdAsync(
            [new MeterGlucose { Mgdl = 110, Timestamp = At, DataSource = "adopter", LegacyId = "meter-1" }], WriteOrigin.Live);

        _context.MeterGlucose.AsNoTracking().Single().DataSource.Should().Be("adopter");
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
