using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A span uploaded with no data source is stored with no source, so the Nightscout connector
/// claims it when it sends the span and its later edits and deletes upstream reach it. An <c>enteredBy</c> or an
/// app is not a source. A span sent under a data source keeps it.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerUnsourcedSpanTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;
    private const string ObjectId = "5f1a2b3c4d5e6f7a8b9c0d1e";
    private const string Connector = DataSources.NightscoutConnector;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentDecomposer _decomposer;

    public TreatmentDecomposerUnsourcedSpanTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        var factory = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext { IsSystem = true };
        var dedup = Mock.Of<IDuplicateLinker>();
        _decomposer = TreatmentDecomposerDoubles.Stored(
            factory, dedup, audit,
            stateSpans: new StateSpanService(
                new StateSpanRepository(factory, dedup, audit, NullLogger<StateSpanRepository>.Instance),
                NullLogger<StateSpanService>.Instance));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> SpanEventTypes => ["Temporary Target", "Exercise", "Temporary Override"];

    private static Treatment Span(string eventType, double duration = 30, string? source = null, string? enteredBy = null) => new()
    {
        Id = ObjectId,
        EventType = eventType,
        Mills = At,
        DurationOnWire = duration,
        TargetTop = eventType == "Temporary Target" ? 120 : null,
        TargetBottom = eventType == "Temporary Target" ? 100 : null,
        DataSource = source,
        EnteredBy = enteredBy,
    };

    private Task SendAsync(Treatment treatment, WriteOrigin origin = WriteOrigin.Live) =>
        _decomposer.DecomposeOneAsync(treatment, origin);

    /// <summary>A Nightscout import stores what it reads as a backfill, never written live.</summary>
    private Task ImportAsync(Treatment treatment) => SendAsync(treatment, WriteOrigin.Backfill);

    private async Task SendFromTheConnectorAsync(Treatment treatment)
    {
        using (NightscoutPull.Begin())
            await SendAsync(treatment);
    }

    private async Task<StateSpanEntity> SpanAsync()
    {
        _context.ChangeTracker.Clear();
        return await _context.StateSpans.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.LegacyId == ObjectId);
    }

    [Theory]
    [MemberData(nameof(SpanEventTypes))]
    public async Task ASpanSentWithNoDataSource_IsStoredWithNoSource(string eventType)
    {
        await SendAsync(Span(eventType));

        (await SpanAsync()).Source.Should().BeNull();
    }

    [Fact]
    public async Task ASpanSentWithAnAppButNoSource_IsStoredWithNoSource()
    {
        var treatment = Span("Temporary Target");
        treatment.AdditionalProperties = new Dictionary<string, object> { ["app"] = "AAPS" };

        await SendAsync(treatment);

        (await SpanAsync()).Source.Should().BeNull();
    }

    public static TheoryData<string, bool> SpanEventTypesByUploaderField()
    {
        var data = new TheoryData<string, bool>();
        foreach (var eventType in SpanEventTypes)
        {
            data.Add(eventType, false);
            data.Add(eventType, true);
        }
        return data;
    }

    /// <summary>
    /// A resend in the category already stored keeps the span its builder makes, so the builder alone decides
    /// whether an <c>enteredBy</c> or an app claims it.
    /// </summary>
    [Theory]
    [MemberData(nameof(SpanEventTypesByUploaderField))]
    public async Task AnImportedSpanSentAgainWithAnUploaderButNoSource_KeepsNoSource(string eventType, bool viaApp)
    {
        Treatment FromTheUploader()
        {
            var treatment = Span(eventType, enteredBy: viaApp ? null : "xDrip");
            if (viaApp)
                treatment.AdditionalProperties = new Dictionary<string, object> { ["app"] = "AAPS" };
            return treatment;
        }

        await ImportAsync(FromTheUploader());
        await SendAsync(FromTheUploader());

        (await SpanAsync()).Source.Should().BeNull();
    }

    /// <summary>
    /// An <c>enteredBy</c> names who entered the span, not who sent it, so the span is stored with no source, as
    /// the parts of its treatment are, and v1 reads still serve the <c>enteredBy</c>. The connector claims an
    /// imported one; one written live, which write-back may have sent, keeps no source.
    /// </summary>
    [Theory]
    [InlineData(WriteOrigin.Live, null, 0)]
    [InlineData(WriteOrigin.Backfill, Connector, 1)]
    public async Task ASpanSentWithAnEnteredByButNoSource_IsStoredWithNoSource_AsItsPartsAre(
        WriteOrigin origin, string? sourceAfterThePull, int deletedByTheConnector)
    {
        await SendAsync(Span("Temporary Target", enteredBy: "xDrip"), origin);
        var stored = await SpanAsync();
        stored.Source.Should().BeNull();
        var table = LegacyTreatmentTables.StateSpanTables.Single(t => t.Category.ToString() == stored.Category);
        table.Project(stored, CarbFoodIndex.Empty).EnteredBy.Should().Be("xDrip");

        await SendFromTheConnectorAsync(Span("Temporary Target", source: Connector, enteredBy: "xDrip"));
        (await SpanAsync()).Source.Should().Be(sourceAfterThePull);

        int deleted;
        using (NightscoutPull.Begin())
            deleted = await _decomposer.DeleteFromSourceAsync(Connector, new HashSet<string> { ObjectId });
        deleted.Should().Be(deletedByTheConnector);
    }

    [Theory]
    [MemberData(nameof(SpanEventTypes))]
    public async Task ASpanStoredWithNoSource_IsClaimedByTheConnector_FollowsAnUpstreamEdit_AndGoesWithAnUpstreamDelete(
        string eventType)
    {
        await ImportAsync(Span(eventType));
        (await SpanAsync()).Source.Should().BeNull();

        await SendFromTheConnectorAsync(Span(eventType, source: Connector));
        (await SpanAsync()).Source.Should().Be(Connector);

        IReadOnlyList<Treatment> rewritten;
        using (NightscoutPull.Begin())
            rewritten = await _decomposer.RepublishSpansAsync(Connector, [Span(eventType, duration: 45, source: Connector)], WriteOrigin.Live);
        rewritten.Should().ContainSingle(t => t.Id == ObjectId);
        var edited = await SpanAsync();
        (edited.EndTimestamp - edited.StartTimestamp).Should().Be(TimeSpan.FromMinutes(45));

        int deleted;
        using (NightscoutPull.Begin())
            deleted = await _decomposer.DeleteFromSourceAsync(Connector, new HashSet<string> { ObjectId });
        deleted.Should().Be(1);
        (await SpanAsync()).DeletedAt.Should().NotBeNull();
    }

    /// <summary>
    /// Write-back sent the span, so Nightscout serves it under the <c>enteredBy</c> a client wrote there, which
    /// names no one who sent it to Nocturne.
    /// </summary>
    [Theory]
    [MemberData(nameof(SpanEventTypes))]
    public async Task ASpanWithNoSourceThatWriteBackSent_TakesAnUpstreamEdit_AndKeepsNoSource(string eventType)
    {
        await SendAsync(Span(eventType));
        var sent = await _context.StateSpans.IgnoreQueryFilters().SingleAsync(s => s.LegacyId == ObjectId);
        sent.WriteBackSentFingerprint = "what-write-back-sent";
        await _context.SaveChangesAsync();

        await SendFromTheConnectorAsync(Span(eventType, duration: 45, source: Connector, enteredBy: "Careportal"));

        var edited = await SpanAsync();
        (edited.EndTimestamp - edited.StartTimestamp).Should().Be(TimeSpan.FromMinutes(45));
        edited.Source.Should().BeNull();
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task ASpanSentWithADataSource_KeepsIt_AndTheConnectorsEditAndDeleteDoNotReachIt(WriteOrigin origin)
    {
        await SendAsync(Span("Temporary Target", source: "xDrip"), origin);

        await SendFromTheConnectorAsync(Span("Temporary Target", source: Connector));
        (await SpanAsync()).Source.Should().Be("xDrip");

        IReadOnlyList<Treatment> rewritten;
        using (NightscoutPull.Begin())
            rewritten = await _decomposer.RepublishSpansAsync(Connector, [Span("Temporary Target", duration: 45, source: Connector)], WriteOrigin.Live);
        rewritten.Should().BeEmpty();

        int deleted;
        using (NightscoutPull.Begin())
            deleted = await _decomposer.DeleteFromSourceAsync(Connector, new HashSet<string> { ObjectId });
        deleted.Should().Be(0);
        var span = await SpanAsync();
        span.Source.Should().Be("xDrip");
        span.DeletedAt.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(SpanEventTypes))]
    public async Task AV1ReadOfASpanWithNoSource_ServesTheEnteredByItServedUnderNightscout(string eventType)
    {
        await SendAsync(Span(eventType));
        var unsourced = await SpanAsync();
        var underNightscout = await SpanAsync();
        underNightscout.Source = "nightscout";
        var table = LegacyTreatmentTables.StateSpanTables.Single(t => t.Category.ToString() == unsourced.Category);

        var served = table.Project(unsourced, CarbFoodIndex.Empty);

        served.EnteredBy.Should().BeNull();
        JsonSerializer.Serialize(served).Should().Be(JsonSerializer.Serialize(table.Project(underNightscout, CarbFoodIndex.Empty)));
    }

    [Fact]
    public async Task DeletingASpanWithNoSource_DeletesTheNoteWithNoSourceBesideIt()
    {
        await SendAsync(Span("Temporary Target"));
        var span = await SpanAsync();
        _context.Notes.Add(new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = ObjectId,
            Text = "beside",
            Timestamp = span.StartTimestamp,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var deleted = await _decomposer.DeleteNotesServedWithSpansAsync([StateSpanMapper.ToDomainModel(span)]);

        deleted.Should().Be(1);
        _context.ChangeTracker.Clear();
        (await _context.Notes.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().NotBeNull();
    }
}
