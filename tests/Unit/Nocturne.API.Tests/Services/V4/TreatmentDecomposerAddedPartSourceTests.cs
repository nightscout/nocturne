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

    private Task SendAsync(Treatment treatment) => _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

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

    [Fact]
    public async Task APartAnotherUploaderAdds_TakesTheStoredSourceAndEveryPartKeepsIt()
    {
        await SendAsync(Bolus(Stored));

        await SendAsync(Bolus(Sender, carbs: 30, notes: "lunch"));

        (await SourcesAsync()).Should().Equal(Stored, Stored, Stored);
    }

    [Fact]
    public async Task APartAddedByTheSameUploader_TakesItsSource()
    {
        await SendAsync(Bolus(Stored));

        await SendAsync(Bolus(Stored, carbs: 30));

        (await SourcesAsync()).Should().Equal(Stored, Stored);
    }

    [Fact]
    public async Task ANewTreatment_TakesItsUploadersSource()
    {
        await SendAsync(Bolus(Stored));
        var other = Bolus(Sender, carbs: 30);
        other.Id = "t-2";

        await SendAsync(other);

        (await SourcesAsync()).Should().BeEquivalentTo(Stored, Sender, Sender);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nightscout-api-import")]
    [InlineData("mongodb-import")]
    public async Task AStoredTreatmentNoOneUploaderNames_IsClaimedWithItsNewPart(string? stored)
    {
        await SeedBolusAsync(stored);

        await SendAsync(Bolus(Sender, carbs: 30));

        (await SourcesAsync()).Should().Equal(Sender, Sender);
    }

    [Fact]
    public async Task AnUploadThatNamesNoSource_LeavesTheNewPartUnderTheStoredOne()
    {
        await SendAsync(Bolus(Stored));

        var resend = Bolus(Stored, carbs: 30);
        resend.DataSource = null;
        await SendAsync(resend);

        (await SourcesAsync()).Should().Equal(Stored, Stored);
    }

    [Fact]
    public async Task ADoseTheUploaderAddsToItsOverride_TakesTheWholeOfALongSource()
    {
        var source = new string('s', 80);
        var sent = new Treatment { Id = "o-1", EventType = "Temporary Override", Mills = At, Duration = 60, DataSource = source };
        await SendAsync(sent);

        sent.Insulin = 2;
        sent.Carbs = 30;
        await SendAsync(sent);

        (await SourcesAsync()).Should().Equal(source, source);
        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync())
            .Should().Equal(StateSpan.StoredSource(source));
    }

    [Fact]
    public async Task ADoseAnotherUploaderAddsToAnOverride_TakesTheSourceOfTheOverride()
    {
        Treatment Override(string source) => new()
        {
            Id = "o-1", EventType = "Temporary Override", Mills = At, Duration = 60, DataSource = source,
        };
        await SendAsync(Override(Stored));

        var resend = Override(Sender);
        (resend.Insulin, resend.Carbs) = (2, 30);
        await SendAsync(resend);

        (await SourcesAsync()).Should().Equal(Stored, Stored);
    }

    [Fact]
    public async Task ADeleteBySourceAfterTheResend_RemovesEveryPartOfTheTreatment()
    {
        await SendAsync(Bolus(Stored));
        await SendAsync(Bolus(Sender, carbs: 30, notes: "lunch"));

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
        await SendAsync(suspend);
        await _context.StateSpans.IgnoreQueryFilters().ExecuteDeleteAsync();

        suspend.DataSource = Sender;
        await SendAsync(suspend);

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

        await SendAsync(Bolus(Sender, notes: "n"));

        (await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync()).Should().Equal(Sender);
        (await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AStoredCarbIntakeNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: Stored, carbs: "");

        await SendAsync(Bolus(Sender, carbs: 30));

        (await _context.CarbIntakes.AsNoTracking().Select(c => c.DataSource).ToListAsync()).Should().Equal(Sender);
        (await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AStoredNoteNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: Stored, note: "");

        await SendAsync(Bolus(Sender, notes: "n"));

        (await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync()).Should().Equal(Sender);
    }

    [Fact]
    public async Task ASpanTheResendAdds_TakesTheSourceOfTheStoredBolus()
    {
        await SeedAsync(bolus: Stored, id: "x-1");

        await SendAsync(new Treatment { Id = "x-1", EventType = "Exercise", Mills = At, Duration = 30, DataSource = Sender });

        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AStoredSpanNoOneNames_IsClaimedWhileASiblingKeepsItsSource()
    {
        await SeedAsync(bolus: Stored, span: "", id: "x-1");

        await SendAsync(new Treatment { Id = "x-1", EventType = "Exercise", Mills = At, Duration = 30, DataSource = Sender });

        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal(Sender);
    }

    [Fact]
    public async Task APartAnotherUploaderAdds_TakesTheStoredSiblingsWholeSyncKey()
    {
        var stored = Bolus("xdrip");
        stored.SyncIdentifier = "xdrip-id";
        await SendAsync(stored);
        var resend = Bolus(Sender, carbs: 30);
        resend.SyncIdentifier = "loop-id";

        await SendAsync(resend);

        var carbs = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (carbs.DataSource, carbs.SyncIdentifier).Should().Be(("xdrip", "xdrip-id"));
    }

    [Fact]
    public async Task APartAddedToAStoredTreatmentTheUploadClaims_TakesTheUploadsWholeSyncKey()
    {
        await SeedBolusAsync(null);
        var resend = Bolus(Sender, carbs: 30);
        resend.SyncIdentifier = "loop-id";

        await SendAsync(resend);

        var carbs = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (carbs.DataSource, carbs.SyncIdentifier).Should().Be((Sender, "loop-id"));
    }

    [Fact]
    public async Task ABatchOfTreatments_GivesEachItsOwnSource()
    {
        await SendAsync(Bolus(Stored));
        var fresh = Bolus(Sender, carbs: 30);
        fresh.Id = "t-2";
        var suspend = new Treatment { Id = "ps-1", EventType = "Pump Suspend", Mills = At, DataSource = Sender };

        (await _decomposer.DecomposeBatchAsync([Bolus(Sender, carbs: 30), fresh, suspend], WriteOrigin.Live)).ThrowIfRejected(0);

        (await _context.CarbIntakes.AsNoTracking().OrderBy(c => c.LegacyId).Select(c => new { c.LegacyId, c.DataSource }).ToListAsync())
            .Should().BeEquivalentTo([new { LegacyId = "t-1", DataSource = Stored }, new { LegacyId = "t-2", DataSource = Sender }]);
        (await _context.DeviceEvents.AsNoTracking().Select(e => e.DataSource).ToListAsync()).Should().Equal(Sender);
        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal(Sender);
    }

    [Fact]
    public async Task StoredPartsThatDisagree_LeaveTheTablesInCorrelationOrderToDecideTheNewPart()
    {
        await SeedAsync(bolus: Stored, note: "xdrip");

        await SendAsync(Bolus(Sender, carbs: 30, notes: "n"));

        (await _context.CarbIntakes.AsNoTracking().Select(c => c.DataSource).ToListAsync()).Should().Equal(Stored);
        (await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync()).Should().Equal("xdrip");
    }

    [Fact]
    public async Task StoredPartsThatDisagree_PutTheTablesBeforeTheSpans()
    {
        await SeedAsync(bolus: Stored, span: "xdrip");

        await SendAsync(Bolus(Sender, notes: "n"));

        (await _context.Notes.AsNoTracking().Select(n => n.DataSource).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task ASpanTheUploadAddsWithNoSource_TakesTheStoredSourceAndSoDoesThePumpSpan()
    {
        await SeedAsync(bolus: "mongodb-import", id: "x-1");
        await SendAsync(new Treatment { Id = "x-1", EventType = "Exercise", Mills = At, Duration = 30, EnteredBy = "AAPS" });
        var suspend = new Treatment { Id = "ps-1", EventType = "Pump Suspend", Mills = At, DataSource = "mongodb-import" };
        await SendAsync(suspend);
        await _context.StateSpans.IgnoreQueryFilters().Where(s => s.LegacyId == null).ExecuteDeleteAsync();

        suspend.DataSource = null;
        suspend.EnteredBy = "AAPS";
        await SendAsync(suspend);

        (await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync()).Should().Equal("mongodb-import", "mongodb-import");
    }

    [Fact]
    public async Task ABolusTheResendAdds_TakesTheSourceOfTheStoredCarbs()
    {
        await SeedAsync(carbs: Stored);

        await SendAsync(Bolus(Sender));

        (await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync()).Should().Equal(Stored);
    }

    [Fact]
    public async Task AResendThatDropsAStoredSpan_DeletesIt()
    {
        await SeedAsync(span: Stored);

        await SendAsync(Bolus(Stored));

        (await _context.StateSpans.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ANewTempBasalAndProfileSwitch_LeaveTheSyncIdentifierColumnNull()
    {
        await SendAsync(new Treatment
        {
            Id = "tb-1",
            EventType = "Temp Basal",
            Mills = At,
            Duration = 30,
            Absolute = 0.5,
            DataSource = Sender,
            SyncIdentifier = "tb-id",
        });
        await SendAsync(new Treatment
        {
            Id = "ps-1",
            EventType = "Profile Switch",
            Mills = At,
            Profile = "P",
            EnteredBy = "careportal",
            DataSource = Sender,
            SyncIdentifier = "ps-id",
        });

        (await _context.TempBasals.AsNoTracking().Select(t => new { t.DataSource, t.SyncIdentifier }).ToListAsync())
            .Should().BeEquivalentTo([new { DataSource = (string?)Sender, SyncIdentifier = (string?)null }]);
        (await _context.ProfileActivations.AsNoTracking().Select(a => new { a.DataSource, a.SyncIdentifier }).ToListAsync())
            .Should().BeEquivalentTo([new { DataSource = (string?)Sender, SyncIdentifier = (string?)null }]);
    }

    [Fact]
    public async Task ATempBasalAddedToAStoredTreatment_TakesTheStoredSiblingsWholeSyncKey()
    {
        var stored = Bolus("xdrip");
        stored.SyncIdentifier = "xdrip-id";
        await SendAsync(stored);

        await SendAsync(new Treatment
        {
            Id = "t-1",
            EventType = "Temp Basal",
            Mills = At,
            Duration = 30,
            Absolute = 0.5,
            DataSource = Sender,
            SyncIdentifier = "loop-id",
        });

        var tempBasal = await _context.TempBasals.AsNoTracking().SingleAsync();
        (tempBasal.DataSource, tempBasal.SyncIdentifier).Should().Be(("xdrip", "xdrip-id"));
    }

    [Fact]
    public async Task ACarbsPartWhoseInheritedKeyNamesAnotherRowOfItsTable_UpdatesThatRow()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "t-1",
            DataSource = "xdrip",
            SyncIdentifier = "xdrip-id",
            Insulin = 2,
            Timestamp = at,
        });
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "t-1-carbs",
            DataSource = "xdrip",
            SyncIdentifier = "xdrip-id",
            Carbs = 20,
            Timestamp = at,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var resend = Bolus(Sender, carbs: 30);
        resend.SyncIdentifier = "loop-id";

        await SendAsync(resend);

        (await _context.CarbIntakes.AsNoTracking().Select(c => new { c.LegacyId, c.DataSource, c.SyncIdentifier, c.Carbs }).ToListAsync())
            .Should().BeEquivalentTo([new { LegacyId = (string?)"t-1-carbs", DataSource = (string?)"xdrip", SyncIdentifier = (string?)"xdrip-id", Carbs = (double?)30 }]);
    }
}
