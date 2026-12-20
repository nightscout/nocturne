using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A part another uploader adds to a stored treatment takes the source the treatment's stored parts end with,
/// as one source's data is all of one treatment.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerAddedPartSourceTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;
    private const string Stored = "aaps";
    private const string Sender = "loop";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentDecomposer _decomposer;

    public TreatmentDecomposerAddedPartSourceTests()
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

    public static TheoryData<bool> Paths => new() { true, false };

    private async Task SendAsync(Treatment treatment, bool batch)
    {
        if (batch)
            (await _decomposer.DecomposeBatchAsync([treatment], WriteOrigin.Live)).ThrowIfRejected(0);
        else
            await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
    }

    private static Treatment Bolus(string source, double? carbs = null, string? notes = null) => new()
    {
        Id = "t-1",
        EventType = "Meal Bolus",
        Mills = At,
        Insulin = 2,
        Carbs = carbs,
        Notes = notes,
        DataSource = source,
    };

    private async Task SeedBolusAsync(string? source)
    {
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "t-1",
            DataSource = source,
            Insulin = 2,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<List<string?>> SourcesAsync()
    {
        _context.ChangeTracker.Clear();
        return
        [
            .. await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync(),
            .. await _context.CarbIntakes.AsNoTracking().Select(c => c.DataSource).ToListAsync(),
            .. await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync(),
        ];
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task APartAnotherUploaderAdds_TakesTheStoredSourceAndEveryPartKeepsIt(bool batch)
    {
        await SendAsync(Bolus(Stored), batch);

        await SendAsync(Bolus(Sender, carbs: 30, notes: "lunch"), batch);

        (await SourcesAsync()).Should().Equal(Stored, Stored, Stored);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task APartAddedByTheSameUploader_TakesItsSource(bool batch)
    {
        await SendAsync(Bolus(Stored), batch);

        await SendAsync(Bolus(Stored, carbs: 30), batch);

        (await SourcesAsync()).Should().Equal(Stored, Stored);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task ANewTreatment_TakesItsUploadersSource(bool batch)
    {
        await SendAsync(Bolus(Stored), batch);
        var other = Bolus(Sender, carbs: 30);
        other.Id = "t-2";

        await SendAsync(other, batch);

        (await SourcesAsync()).Should().BeEquivalentTo(Stored, Sender, Sender);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("nightscout-api-import", true)]
    [InlineData("mongodb-import", false)]
    public async Task AStoredTreatmentNoOneUploaderNames_IsClaimedWithItsNewPart(string? stored, bool batch)
    {
        await SeedBolusAsync(stored);

        await SendAsync(Bolus(Sender, carbs: 30), batch);

        (await SourcesAsync()).Should().Equal(Sender, Sender);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AnUploadThatNamesNoSource_LeavesTheNewPartUnderTheStoredOne(bool batch)
    {
        await SendAsync(Bolus(Stored), batch);

        var resend = Bolus(Stored, carbs: 30);
        resend.DataSource = null;
        await SendAsync(resend, batch);

        (await SourcesAsync()).Should().Equal(Stored, Stored);
    }

    [Fact]
    public async Task ADeleteBySourceAfterTheResend_RemovesEveryPartOfTheTreatment()
    {
        await SendAsync(Bolus(Stored), batch: true);
        await SendAsync(Bolus(Sender, carbs: 30, notes: "lunch"), batch: true);

        var deleted = await _decomposer.DeleteFromSourceAsync(Stored, new HashSet<string> { "t-1" });

        deleted.Should().Be(3);
        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task APumpSuspensionSpanTheResendAdds_TakesTheStoredSource()
    {
        var suspend = new Treatment { Id = "ps-1", EventType = "Pump Suspend", Mills = At, DataSource = Stored };
        await SendAsync(suspend, batch: true);
        await _context.StateSpans.IgnoreQueryFilters().ExecuteDeleteAsync();

        suspend.DataSource = Sender;
        await SendAsync(suspend, batch: true);

        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal(Stored);
    }

    private async Task SeedAsync(string? bolus = null, string? carbs = null, string? note = null, string? span = null, string id = "t-1")
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        if (bolus is not null)
            _context.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = id, DataSource = bolus, Insulin = 2, Timestamp = at });
        if (carbs is not null)
            _context.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = id, DataSource = carbs.Length == 0 ? null : carbs, Carbs = 30, Timestamp = at });
        if (note is not null)
            _context.Notes.Add(new NoteEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = id, DataSource = note.Length == 0 ? null : note, Text = "n", Timestamp = at });
        if (span is not null)
            _context.StateSpans.Add(new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                LegacyId = id,
                Source = span.Length == 0 ? null : span,
                Category = "Exercise",
                State = "exercise",
                StartTimestamp = at,
                EndTimestamp = at,
                MetadataJson = """{"collection":"treatments","utcOffset":0}""",
            });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AStoredBolusNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: "", note: Stored);
        await _context.Boluses.ExecuteUpdateAsync(b => b.SetProperty(x => x.DataSource, (string?)null));

        await SendAsync(Bolus(Sender, notes: "n"), batch: true);

        (await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync()).Should().Equal(Sender);
        (await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AStoredCarbIntakeNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: Stored, carbs: "");

        await SendAsync(Bolus(Sender, carbs: 30), batch: true);

        (await _context.CarbIntakes.AsNoTracking().Select(c => c.DataSource).ToListAsync()).Should().Equal(Sender);
        (await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AStoredNoteNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: Stored, note: "");

        await SendAsync(Bolus(Sender, notes: "n"), batch: true);

        (await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync()).Should().Equal(Sender);
    }

    [Fact]
    public async Task ASpanTheResendAdds_TakesTheSourceOfTheStoredBolus()
    {
        await SeedAsync(bolus: Stored, id: "x-1");

        await SendAsync(new Treatment { Id = "x-1", EventType = "Exercise", Mills = At, Duration = 30, DataSource = Sender }, batch: true);

        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AStoredSpanNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: Stored, span: "", id: "x-1");

        await SendAsync(new Treatment { Id = "x-1", EventType = "Exercise", Mills = At, Duration = 30, DataSource = Sender }, batch: true);

        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal(Sender);
    }
}
