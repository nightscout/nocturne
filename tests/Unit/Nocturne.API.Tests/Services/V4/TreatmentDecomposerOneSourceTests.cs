using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The parts of one treatment, table rows and spans, read back under one source: a span takes the upload's data
/// source as a table part does, and an edit of a stored treatment never claims it.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerOneSourceTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;
    private const string Sender = "loop";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentDecomposer _decomposer;

    public TreatmentDecomposerOneSourceTests()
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

    private static Treatment Exercise(string? source, string? enteredBy = null) => new()
    {
        Id = "x-1",
        EventType = "Exercise",
        Mills = At,
        Duration = 30,
        EnteredBy = enteredBy,
        DataSource = source,
    };

    private static Treatment Suspend(string? source, string? enteredBy = null) => new()
    {
        Id = "ps-1",
        EventType = "Pump Suspend",
        Mills = At,
        EnteredBy = enteredBy,
        DataSource = source,
    };

    private async Task SendSuspendStoredUnderAsync(string? source, string? enteredBy = null)
    {
        await _decomposer.DecomposeOneAsync(Suspend(source, enteredBy), WriteOrigin.Live);
        await _context.StateSpans.IgnoreQueryFilters().ExecuteDeleteAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<List<string?>> SourcesAsync()
    {
        _context.ChangeTracker.Clear();
        return
        [
            .. await _context.DeviceEvents.AsNoTracking().Select(e => e.DataSource).ToListAsync(),
            .. await _context.StateSpans.AsNoTracking().Select(s => s.Source).ToListAsync(),
        ];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnUploadWithNoSourceThatAddsASpan_LeavesTheTreatmentUnderOneSource(string? stored)
    {
        await SendSuspendStoredUnderAsync(stored);

        await _decomposer.DecomposeOneAsync(Suspend(null, enteredBy: "AAPS"), WriteOrigin.Live);

        (await SourcesAsync()).Should().Equal(stored, stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnUploadWithASourceThatAddsASpan_ClaimsEveryPartOfAStoredTreatmentNoOneNames(string? stored)
    {
        await SendSuspendStoredUnderAsync(stored);

        await _decomposer.DecomposeOneAsync(Suspend(Sender), WriteOrigin.Live);

        (await SourcesAsync()).Should().Equal(Sender, Sender);
    }

    [Fact]
    public async Task AnUploadWithASourceThatAddsASpan_LeavesTheSpanUnderTheStoredSource()
    {
        await SendSuspendStoredUnderAsync("aaps");

        await _decomposer.DecomposeOneAsync(Suspend(Sender), WriteOrigin.Live);

        (await SourcesAsync()).Should().Equal("aaps", "aaps");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnUploadThatClaimsAStoredTreatment_ClaimsItsPartsAndItsSpan(string? stored)
    {
        await _decomposer.DecomposeOneAsync(Suspend(stored), WriteOrigin.Live);

        await _decomposer.DecomposeOneAsync(Suspend(Sender), WriteOrigin.Live);

        (await SourcesAsync()).Should().Equal(Sender, Sender);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    [InlineData("aaps")]
    public async Task AnEditOfAStoredTreatment_NeverClaimsItsPartsOrItsSpan(string? stored)
    {
        await _decomposer.DecomposeOneAsync(Suspend(stored), WriteOrigin.Live);

        (await _decomposer.EditBatchAsync([Suspend(Sender)], WriteOrigin.Live)).ThrowIfRejected(0);

        (await SourcesAsync()).Should().Equal(stored, stored);
    }

    [Fact]
    public async Task AnEditUnderTheStoredSource_ChangesNoSource()
    {
        await _decomposer.DecomposeOneAsync(Suspend(Sender), WriteOrigin.Live);

        (await _decomposer.EditBatchAsync([Suspend(Sender)], WriteOrigin.Live)).ThrowIfRejected(0);

        (await SourcesAsync()).Should().Equal(Sender, Sender);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnEditThatAddsASpan_GivesItTheSourceOfTheStoredParts(string? stored)
    {
        await SendSuspendStoredUnderAsync(stored);

        (await _decomposer.EditBatchAsync([Suspend(Sender)], WriteOrigin.Live)).ThrowIfRejected(0);

        (await SourcesAsync()).Should().Equal(stored, stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnEditOfAStoredSpan_NeverClaimsIt(string? stored)
    {
        await _decomposer.DecomposeOneAsync(Exercise(stored), WriteOrigin.Live);

        (await _decomposer.EditBatchAsync([Exercise(Sender)], WriteOrigin.Live)).ThrowIfRejected(0);

        (await SourcesAsync()).Should().Equal(stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnEditThatChangesAStoredSpansCategory_NeverClaimsItForASiblingsSource(string? stored)
    {
        await _decomposer.DecomposeOneAsync(
            new Treatment { Id = "tt-1", EventType = "Temporary Target", Mills = At, Duration = 30, DataSource = stored },
            WriteOrigin.Live);
        _context.Notes.Add(new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "tt-1",
            Text = "n",
            DataSource = "aaps",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var exercise = new Treatment { Id = "tt-1", EventType = "Exercise", Mills = At, Duration = 30, DataSource = Sender };
        (await _decomposer.EditBatchAsync([exercise], WriteOrigin.Live)).ThrowIfRejected(0);

        var spans = await _context.StateSpans.AsNoTracking().Select(s => new { s.Category, s.Source }).ToListAsync();
        spans.Should().ContainSingle().Which.Source.Should().Be(stored);
    }

    [Fact]
    public async Task AnUploadOfASpanWithNoSource_StoresItWithNone()
    {
        await _decomposer.DecomposeOneAsync(Exercise(null, enteredBy: "AAPS"), WriteOrigin.Live);

        (await SourcesAsync()).Should().Equal((string?)null);
    }

    [Fact]
    public async Task ADeletedSpanStoredWithNoSource_TakesTheNoteBesideItWithIt()
    {
        await _decomposer.DecomposeOneAsync(Exercise(null), WriteOrigin.Live);
        _context.Notes.Add(new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "x-1",
            Text = "run",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var deleted = await _decomposer.DeleteNotesServedWithSpansAsync(
            [new StateSpan { Source = null, OriginalId = "x-1" }]);

        deleted.Should().Be(1);
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    private static Treatment Meal(string? source) => new()
    {
        Id = "t-1",
        EventType = "Meal Bolus",
        Mills = At,
        Insulin = 2,
        Carbs = 30,
        Notes = "lunch",
        DataSource = source,
    };

    private async Task<List<string?>> MealSourcesAsync()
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
    [InlineData(null)]
    [InlineData("mongodb-import")]
    [InlineData("aaps")]
    public async Task AnEditOfAStoredMeal_NeverClaimsAnyOfItsTableParts(string? stored)
    {
        await _decomposer.DecomposeOneAsync(Meal(stored), WriteOrigin.Live);

        (await _decomposer.EditBatchAsync([Meal(Sender)], WriteOrigin.Live)).ThrowIfRejected(0);

        (await MealSourcesAsync()).Should().Equal(stored, stored, stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnUploadOfAStoredMeal_ClaimsEveryTablePart(string? stored)
    {
        await _decomposer.DecomposeOneAsync(Meal(stored), WriteOrigin.Live);

        await _decomposer.DecomposeOneAsync(Meal(Sender), WriteOrigin.Live);

        (await MealSourcesAsync()).Should().Equal(Sender, Sender, Sender);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task AnEditOfAMealWhoseCarbsAreKeyedApart_NeverClaimsThem(string? stored)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        var meal = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "t-1", CorrelationId = meal, DataSource = stored, Insulin = 2, Timestamp = at });
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "t-1-carbs", CorrelationId = meal, DataSource = stored, Carbs = 20, Timestamp = at });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await _decomposer.EditBatchAsync([Meal(Sender)], WriteOrigin.Live)).ThrowIfRejected(0);

        (await _context.CarbIntakes.AsNoTracking().Select(c => c.DataSource).ToListAsync()).Should().Equal(stored);
        (await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync()).Should().Equal(stored);
    }

    private const string Connector = "nightscout-connector";

    /// <summary>A meal whose carbs a connector keyed apart from its bolus, each half under its own sync key.</summary>
    private async Task StoreMealKeyedApartAsync(string? carbsSource = Connector)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        var meal = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "t-1", CorrelationId = meal, DataSource = Connector, SyncIdentifier = "s-bolus", Insulin = 2, Timestamp = at });
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "t-1-carbs", CorrelationId = meal, DataSource = carbsSource, SyncIdentifier = "s-carbs", Carbs = 30, Timestamp = at });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static IReadOnlyList<Treatment> SplitMeal(string? source)
    {
        var meal = Meal(source);
        meal.PreBolus = 15;
        return PreBolusSplit.Split(meal, _ => { });
    }

    [Fact]
    public async Task AnEditThatSplitsAMealWhoseCarbsAreKeyedApart_KeysTheHalfAsTheCarbsItReplaces()
    {
        await StoreMealKeyedApartAsync();

        var result = await _decomposer.EditBatchAsync(SplitMeal(Sender), WriteOrigin.Live);

        result.ThrowIfRejected(0);
        result.ThrowIfRejected(1);
        _context.ChangeTracker.Clear();
        var half = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        half.LegacyId.Should().Be(PreBolusSplit.CarbsId("t-1"));
        (half.DataSource, half.SyncIdentifier).Should().Be((Connector, "s-carbs"), "the connector sends the carbs again under their own key");
        var note = await _context.Notes.AsNoTracking().SingleAsync();
        (note.DataSource, note.SyncIdentifier).Should().Be((Connector, "s-bolus"), "the note replaces none of the meal's carbs");
    }

    [Fact]
    public async Task AnEditThatSplitsAMealWhoseCarbsNameNoSource_KeysTheHalfAsTheMeal()
    {
        await StoreMealKeyedApartAsync(carbsSource: null);

        (await _decomposer.EditBatchAsync(SplitMeal(Sender), WriteOrigin.Live)).ThrowIfRejected(1);

        (await MealSourcesAsync()).Should().Equal(Connector, Connector, Connector);
    }

    [Fact]
    public async Task ASplitHalfStoredInItsMealsGroup_IsWrittenInAGroupOfItsOwn()
    {
        await StoreMealKeyedApartAsync();
        await _decomposer.EditBatchAsync(SplitMeal(Sender), WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        var bolus = await _context.Boluses.AsNoTracking().SingleAsync();
        await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.CorrelationId, bolus.CorrelationId));

        (await _decomposer.EditBatchAsync(SplitMeal(Sender), WriteOrigin.Live)).ThrowIfRejected(1);

        _context.ChangeTracker.Clear();
        var half = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (await _context.Boluses.AsNoTracking().SingleAsync()).CorrelationId.Should().Be(bolus.CorrelationId);
        half.CorrelationId.Should().NotBeNull().And.NotBe(bolus.CorrelationId, "a read would serve the two halves as one meal");
        half.Timestamp.Should().Be(bolus.Timestamp.AddMinutes(15));
    }

    [Fact]
    public async Task AnUploadThatSplitsAMealWhoseCarbsAreKeyedApart_KeysTheHalfAsItsOwn()
    {
        await StoreMealKeyedApartAsync();

        var result = await _decomposer.DecomposeBatchAsync(SplitMeal(Sender), WriteOrigin.Live);

        result.ThrowIfRejected(1);
        _context.ChangeTracker.Clear();
        var half = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (half.DataSource, half.SyncIdentifier).Should().Be((Sender, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("aaps")]
    public async Task AReplayedPumpSuspension_GivesItsSpanTheSourceOfItsStoredEvent(string? stored)
    {
        await SendSuspendStoredUnderAsync(stored, enteredBy: "AAPS");
        var eventId = await _context.DeviceEvents.AsNoTracking().Select(e => e.Id).SingleAsync();

        await _decomposer.ReplayPumpSuspensionsAsync([eventId], WriteOrigin.Backfill);

        (await SourcesAsync()).Should().Equal(stored, stored);
    }
}
