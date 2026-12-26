using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// An import writes foods and the entries that reference them together, and a legacy treatment is
/// served with the name of its food, so a change to an existing food is reported once the commit
/// holds.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorFoodEntryRepositoryUpsertTests : IDisposable
{
    private const string Source = "myfitnesspal-connector";
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly RecordingRecordChanges _changes = new();
    private readonly FailingSaveInterceptor _failingSave = new();
    private readonly ConnectorFoodEntryRepository _repository;

    public ConnectorFoodEntryRepositoryUpsertTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", _failingSave);
        _context = _db.CreateContext();
        _repository = new ConnectorFoodEntryRepository(
            _context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, TimeProvider.System, _changes);
    }

    private IEnumerable<Type> WrittenTypes => _changes.Changes.Select(change => change.RecordType);

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static ConnectorFoodEntryImport Import(string foodName = "apple", string entryId = "entry-1") => new()
    {
        ConnectorSource = Source,
        ExternalEntryId = entryId,
        ExternalFoodId = "food-1",
        ConsumedAt = new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero),
        Carbs = 10,
        Food = new ConnectorFoodImport { ExternalId = "food-1", Name = foodName, Carbs = 10 },
    };

    [Fact]
    public async Task OnlyTheEntriesTheSourceNamesAsDeletedAreMarked_AndOneWithLiveCarbsStays()
    {
        await _repository.UpsertAsync([Import(entryId: "gone"), Import(entryId: "matched"), Import(entryId: "left"), Import(entryId: "kept")]);
        var intake = new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = DateTime.UtcNow, Carbs = 10 };
        _context.CarbIntakes.Add(intake);
        await _context.SaveChangesAsync();
        await _repository.SetResolutionAsync(
            [(await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "matched")).Id],
            ConnectorFoodEntryStatus.Matched, intake.Id);
        await _repository.SetResolutionAsync(
            [(await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "left")).Id],
            ConnectorFoodEntryStatus.Matched, Guid.NewGuid());
        var at = new DateTimeOffset(2026, 7, 21, 8, 0, 0, TimeSpan.Zero);

        (await _repository.MarkDeletedAsync("another-connector", ["gone"], at)).Should().BeEmpty();
        var marked = await _repository.MarkDeletedAsync(Source, ["gone", "matched", "left", "unknown"], at);

        var entries = await _context.ConnectorFoodEntries.AsNoTracking().ToDictionaryAsync(e => e.ExternalEntryId);
        marked.Should().BeEquivalentTo([entries["gone"].Id, entries["left"].Id]);
        entries["left"].MatchedCarbIntakeId.Should().BeNull();
        entries.ToDictionary(e => e.Key, e => e.Value.Status).Should().BeEquivalentTo(new Dictionary<string, ConnectorFoodEntryStatus>
        {
            ["gone"] = ConnectorFoodEntryStatus.Deleted,
            ["matched"] = ConnectorFoodEntryStatus.Matched,
            ["left"] = ConnectorFoodEntryStatus.Deleted,
            ["kept"] = ConnectorFoodEntryStatus.Pending,
        });
    }

    private async Task SoftDeleteFoodAsync(bool byUser)
    {
        var food = await _context.Foods.SingleAsync();
        food.DeletedAt = DateTime.UtcNow;
        _context.Entry(food).Property("DeletedByUser").CurrentValue = byUser;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AFoodUnitIsGramsWhenBlankAndKeptWhenAnImportLeavesItBlank()
    {
        await _repository.UpsertAsync([Import(entryId: "entry-1")]);
        (await _context.Foods.AsNoTracking().SingleAsync()).Unit.Should().Be("g");

        await _repository.UpsertAsync([ImportWithUnit("entry-2", "ml")]);
        await _repository.UpsertAsync([ImportWithUnit("entry-3", "  ")]);

        (await _context.Foods.AsNoTracking().SingleAsync()).Unit.Should().Be("ml");
    }

    [Fact]
    public async Task AFoodUnitCutToTheColumnNeverEndsOnHalfASurrogatePair()
    {
        var kept = new string('a', ColumnLengths.Food.Unit - 1);
        var cut = kept + "\U0001F600";
        await _repository.UpsertAsync([ImportWithUnit("entry-1", cut)]);
        (await _context.Foods.AsNoTracking().SingleAsync()).Unit.Should().Be(kept);

        await _repository.UpsertAsync([ImportWithUnit("entry-2", "g")]);
        await _repository.UpsertAsync([ImportWithUnit("entry-3", cut)]);

        (await _context.Foods.AsNoTracking().SingleAsync()).Unit.Should().Be(kept);
    }

    private static ConnectorFoodEntryImport ImportWithUnit(string entryId, string unit)
    {
        var import = Import(entryId: entryId);
        import.Food!.Unit = unit;
        return import;
    }

    [Fact]
    public async Task AnImport_WritesTheFoodAndTheEntryLinkedToIt()
    {
        var upsert = await _repository.UpsertAsync([Import()]);

        var food = await _context.Foods.AsNoTracking().SingleAsync();
        var entry = await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();
        entry.FoodId.Should().Be(food.Id);
        upsert.Entries.Should().ContainSingle().Which.Id.Should().Be(entry.Id);
        upsert.EntriesToMatch.Should().Equal(entry.Id);
    }

    [Fact]
    public async Task AFoodRepeatedInOneBatch_IsWrittenOnce()
    {
        await _repository.UpsertAsync([Import(entryId: "entry-1"), Import(entryId: "entry-2")]);

        (await _context.Foods.AsNoTracking().CountAsync()).Should().Be(1);
        (await _context.ConnectorFoodEntries.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task AnEntryThatCannotBeSaved_LeavesNoFoodBehind()
    {
        _failingSave.Armed = true;

        var import = () => _repository.UpsertAsync([Import()]);

        await import.Should().ThrowAsync<InvalidOperationException>();
        _failingSave.Armed = false;
        (await _context.Foods.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await _context.ConnectorFoodEntries.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        WrittenTypes.Should().BeEmpty();
    }

    [Fact]
    public async Task ARenameThatCannotBeSaved_ReportsNothingAndKeepsTheName()
    {
        await _repository.UpsertAsync([Import("apple")]);
        _failingSave.Armed = true;

        var import = () => _repository.UpsertAsync([Import("pear", entryId: "entry-2")]);

        await import.Should().ThrowAsync<InvalidOperationException>();
        _failingSave.Armed = false;
        (await _context.Foods.AsNoTracking().SingleAsync()).Name.Should().Be("apple");
        WrittenTypes.Should().BeEmpty("the rename never committed");
    }

    [Fact]
    public async Task ANewFood_ReportsNothing()
    {
        await _repository.UpsertAsync([Import()]);

        WrittenTypes.Should().BeEmpty("no treatment points at a food that did not exist");
    }

    [Fact]
    public async Task ARenamedFood_RenamesTheRowAndReportsFoodsAfterTheCommit()
    {
        await _repository.UpsertAsync([Import("apple")]);

        await _repository.UpsertAsync([Import("pear")]);

        (await _context.Foods.AsNoTracking().SingleAsync()).Name.Should().Be("pear");
        WrittenTypes.Should().Equal(typeof(Food));
    }

    [Fact]
    public async Task AFoodASystemSweepDeleted_IsRestoredOnItsOwnRowAndReportsFoods()
    {
        await _repository.UpsertAsync([Import()]);
        var id = (await _context.Foods.AsNoTracking().SingleAsync()).Id;
        await SoftDeleteFoodAsync(byUser: false);

        await _repository.UpsertAsync([Import()]);

        var food = await _context.Foods.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        food.Id.Should().Be(id);
        food.DeletedAt.Should().BeNull();
        WrittenTypes.Should().Equal(typeof(Food));
    }

    private async Task BlockFoodAsync(string externalKey)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = _context.Model.FindEntityType(typeof(FoodEntity))!.GetTableName()!,
            KeyKind = RecreationBlockKind.ExternalKey,
            Key = externalKey,
            DeletedAt = DateTime.UtcNow,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AFoodWhoseRowWasErased_IsNotWrittenAgainAndTheEntryIsNotLinkedToIt()
    {
        await BlockFoodAsync($"{Source}|food-1");

        await _repository.UpsertAsync([Import()]);

        (await _context.Foods.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync()).FoodId.Should().BeNull();
    }

    [Fact]
    public async Task ABlockOfAnotherSourcesFood_HoldsNothing()
    {
        await BlockFoodAsync("cronometer-connector|food-1");

        await _repository.UpsertAsync([Import()]);

        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync()).FoodId
            .Should().Be((await _context.Foods.AsNoTracking().SingleAsync()).Id);
    }

    [Fact]
    public async Task ASweptFoodThatABlockHolds_StaysDeletedAndTheEntryIsNotLinkedToIt()
    {
        await _repository.UpsertAsync([Import()]);
        await SoftDeleteFoodAsync(byUser: false);
        await BlockFoodAsync($"{Source}|food-1");

        await _repository.UpsertAsync([Import("pear", entryId: "entry-2")]);

        (await _context.Foods.IgnoreQueryFilters().AsNoTracking().SingleAsync()).DeletedAt.Should().NotBeNull();
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "entry-2"))
            .FoodId.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImportThatOnlyNamesItsFood_IsLinkedToItOnlyWhileTheFoodIsLive(bool? deletedByUser)
    {
        await _repository.UpsertAsync([Import()]);
        var food = await _context.Foods.AsNoTracking().SingleAsync();
        if (deletedByUser is { } byUser)
            await SoftDeleteFoodAsync(byUser);
        var named = Import(entryId: "entry-2");
        named.Food = null;

        await _repository.UpsertAsync([named]);

        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "entry-2"))
            .FoodId.Should().Be(deletedByUser is null ? food.Id : null);
        (await _context.Foods.IgnoreQueryFilters().AsNoTracking().SingleAsync()).DeletedAt.HasValue
            .Should().Be(deletedByUser is not null);
    }

    [Fact]
    public async Task AFoodTheUserDeleted_StaysDeletedAndTheEntryIsNotLinkedToIt()
    {
        await _repository.UpsertAsync([Import()]);
        await SoftDeleteFoodAsync(byUser: true);
        (await _context.ConnectorFoodEntries.SingleAsync()).FoodId = null;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await _repository.UpsertAsync([Import("pear")]);

        var food = await _context.Foods.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        food.DeletedAt.Should().NotBeNull();
        food.Name.Should().Be("apple");
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync()).FoodId.Should().BeNull();
        WrittenTypes.Should().BeEmpty();
    }

    [Fact]
    public async Task AReimportThatChangesNoFood_ReportsNothing()
    {
        await _repository.UpsertAsync([Import()]);

        var upsert = await _repository.UpsertAsync([Import()]);

        WrittenTypes.Should().BeEmpty();
        upsert.EntriesToMatch.Should().BeEmpty("the entry is already pending and its time did not move");
    }

    [Fact]
    public async Task LongTexts_AreStoredCutAndTheNextSyncReportsNothing()
    {
        ConnectorFoodEntryImport Long()
        {
            var import = Import(new string('n', 600));
            import.MealName = new string('m', 80);
            import.ServingDescription = new string('s', 150);
            import.Food!.BrandName = new string('b', 300);
            return import;
        }

        var upsert = await _repository.UpsertAsync([Long()]);
        _context.ChangeTracker.Clear();
        await _repository.UpsertAsync([Long()]);

        var food = await _context.Foods.AsNoTracking().SingleAsync();
        (food.Name, food.Category).Should().Be((new string('n', 500), new string('b', 200)));
        var entry = await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();
        (entry.MealName, entry.ServingDescription).Should().Be((new string('m', 50), new string('s', 100)));
        upsert.Entries.Single().MealName.Should().Be(entry.MealName, "an import is answered with what it stored");
        WrittenTypes.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportsNamingNoSourceOrNoEntryId_AreSkipped()
    {
        var noSource = Import();
        noSource.ConnectorSource = " ";
        var noEntryId = Import();
        noEntryId.ExternalEntryId = "";

        var upsert = await _repository.UpsertAsync([noSource, noEntryId]);

        upsert.Entries.Should().BeEmpty();
        (await _context.Foods.AsNoTracking().CountAsync()).Should().Be(0);
        (await _context.ConnectorFoodEntries.CountAsync()).Should().Be(0);
    }

    private static ConnectorFoodEntryImport Unmeasured(string entryId = "entry-1")
    {
        var import = Import("soup", entryId);
        (import.Carbs, import.Protein, import.Fat, import.Energy) = (null, null, null, null);
        import.Food!.Carbs = null;
        return import;
    }

    [Fact]
    public async Task AFoodWithNoCarbsValue_IsStoredByNameWithNothingKnown_AndIsNotInTheFoodList()
    {
        var upsert = await _repository.UpsertAsync([Unmeasured()]);

        (await _context.Foods.IgnoreQueryFilters().AnyAsync()).Should().BeFalse("the food list serves carbs as a number");
        var stored = await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();
        (stored.FoodName, stored.FoodId, stored.ExternalFoodId).Should().Be(("soup", null, "food-1"));
        (stored.Carbs, stored.Protein, stored.Fat, stored.Energy).Should().Be((null, null, null, null));
        var entry = upsert.Entries.Should().ContainSingle().Subject;
        (entry.FoodName, entry.Carbs, entry.Protein, entry.Fat, entry.Energy).Should().Be(("soup", null, null, null, null));
    }

    [Fact]
    public async Task AZeroIsStoredAsZero()
    {
        var import = Import();
        (import.Carbs, import.Protein, import.Fat, import.Energy) = (0, 0, 0, 0);
        import.Food!.Carbs = 0;

        var entry = (await _repository.UpsertAsync([import])).Entries.Single();

        (entry.Carbs, entry.Protein, entry.Fat, entry.Energy).Should().Be((0m, 0m, 0m, 0m));
        (await _context.Foods.AsNoTracking().SingleAsync()).Carbs.Should().Be(0);
    }

    [Fact]
    public async Task AFoodWithNoCarbsValue_KeepsWhatTheFoodListHoldsAndIsLinkedToIt()
    {
        await _repository.UpsertAsync([Import("apple")]);

        await _repository.UpsertAsync([Unmeasured("entry-2")]);

        var food = await _context.Foods.AsNoTracking().SingleAsync();
        (food.Name, food.Carbs).Should().Be(("apple", 10));
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "entry-2"))
            .FoodId.Should().Be(food.Id);
    }

    [Fact]
    public async Task ANutrientTheSourceLeavesOut_KeepsTheOneTheFoodListHolds()
    {
        var first = Import();
        (first.Food!.Protein, first.Food.Fat, first.Food.Energy) = (3, 4, 5);
        await _repository.UpsertAsync([first]);

        await _repository.UpsertAsync([Import()]);

        var food = await _context.Foods.AsNoTracking().SingleAsync();
        (food.Protein, food.Fat, food.Energy).Should().Be((3, 4, 5));
    }

    [Fact]
    public async Task CarbsThatBecomeKnown_UpdateTheEntryAndAreMatchedAgain()
    {
        var id = (await _repository.UpsertAsync([Unmeasured()])).Entries.Single().Id;
        (await _repository.UpsertAsync([Unmeasured()])).EntriesToMatch.Should().BeEmpty("nothing changed");

        var upsert = await _repository.UpsertAsync([Import("soup")]);

        var stored = await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();
        (stored.Id, stored.Carbs).Should().Be((id, 10m));
        stored.FoodId.Should().Be((await _context.Foods.AsNoTracking().SingleAsync()).Id);
        upsert.EntriesToMatch.Should().Equal(id);
    }

    [Fact]
    public async Task CarbsThatBecomeKnownOnAnEntrySomebodyResolved_AreNotMatchedAgain()
    {
        await _repository.UpsertAsync([Unmeasured()]);
        (await _context.ConnectorFoodEntries.SingleAsync()).Status = ConnectorFoodEntryStatus.Standalone;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await _repository.UpsertAsync([Import("soup")])).EntriesToMatch.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, null)]
    public async Task AnAmountTheSourceNoLongerSends_IsUnknownButAStored0Stays(int stored, int? kept)
    {
        var first = Import();
        (first.Carbs, first.Protein, first.Fat, first.Energy) = (stored, stored, stored, stored);
        await _repository.UpsertAsync([first]);

        var upsert = await _repository.UpsertAsync([Unmeasured()]);

        var entry = upsert.Entries.Single();
        (entry.Carbs, entry.Protein, entry.Fat, entry.Energy)
            .Should().Be(((decimal?)kept, (decimal?)kept, (decimal?)kept, (decimal?)kept));
        upsert.EntriesToMatch.Count.Should().Be(kept is null ? 1 : 0);
    }

    [Fact]
    public async Task AnEntryStoredUnderItsUnmeasuredId_TakesItsIdOnceTheCarbsAreKnown()
    {
        var id = (await _repository.UpsertAsync([Unmeasured("unmeasured")])).Entries.Single().Id;
        var known = Import("soup", "with-carbs");
        known.UnmeasuredEntryIds = ["never-stored", "unmeasured"];

        await _repository.UpsertAsync([known]);
        await _repository.UpsertAsync([known]);

        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync())
            .Should().Match<ConnectorFoodEntryEntity>(e => e.Id == id && e.ExternalEntryId == "with-carbs" && e.Carbs == 10);
    }

    [Fact]
    public async Task AnImportThatLeavesOutTheFood_KeepsTheStoredName()
    {
        await _repository.UpsertAsync([Unmeasured()]);
        var unnamed = Unmeasured();
        unnamed.Food = null;

        (await _repository.UpsertAsync([unnamed])).Entries.Single().FoodName.Should().Be("soup");
    }

    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        /// <summary>Refuses a save that inserts an entry, so a food saved before it would survive.</summary>
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Armed && eventData.Context!.ChangeTracker.Entries<ConnectorFoodEntryEntity>().Any(e => e.State == EntityState.Added)
                ? throw new InvalidOperationException("save refused")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static readonly DateTimeOffset Breakfast = new(2026, 7, 20, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Dinner = Breakfast.AddHours(11);

    private static ConnectorFoodEntryImport Toast(string entryId, DateTimeOffset at, decimal carbs = 20) => new()
    {
        ConnectorSource = Source,
        ExternalEntryId = entryId,
        FormerExternalEntryId = "shared",
        ConsumedAt = at,
        MealName = "Meal",
        Carbs = carbs,
    };

    private async Task<ConnectorFoodEntryEntity> StoreSharedAsync(DateTimeOffset at, decimal carbs = 20)
    {
        var import = Toast("shared", at, carbs);
        import.FormerExternalEntryId = null;
        await _repository.UpsertAsync([import]);
        _context.ChangeTracker.Clear();
        return await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();
    }

    private async Task<Dictionary<string, Guid>> IdsAsync() =>
        await _context.ConnectorFoodEntries.AsNoTracking().ToDictionaryAsync(entry => entry.ExternalEntryId, entry => entry.Id);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEntryWhoseCarbsBecomeKnown_IsMatchedOnlyWhenItsCarbsAreNotStoredWithIt(bool bringsItsCarbs)
    {
        ConnectorFoodEntryImport WithCarbs(decimal? carbs)
        {
            var import = Import();
            import.Carbs = carbs;
            import.BringsItsCarbs = bringsItsCarbs;
            return import;
        }
        await _repository.UpsertAsync([WithCarbs(null)]);

        var upsert = await _repository.UpsertAsync([WithCarbs(20)]);

        upsert.EntriesToMatch.Should().HaveCount(bringsItsCarbs ? 0 : 1);
        upsert.Recorrected.Should().HaveCount(bringsItsCarbs ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APurgedMatchThatWaitsAgain_IsMatchedOnlyWhenItsCarbsAreNotStoredWithIt(bool bringsItsCarbs)
    {
        _context.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
        {
            Id = Guid.CreateVersion7(),
            ConnectorSource = Source,
            ExternalEntryId = "entry-1",
            Carbs = 10,
            Status = ConnectorFoodEntryStatus.Deleted,
            MatchedCarbIntakeId = Guid.CreateVersion7(),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var import = Import();
        import.BringsItsCarbs = bringsItsCarbs;

        var upsert = await _repository.UpsertAsync([import]);

        upsert.Entries.Should().ContainSingle().Which.Status.Should().Be(ConnectorFoodEntryStatus.Pending);
        upsert.EntriesToMatch.Should().HaveCount(bringsItsCarbs ? 0 : 1);
    }

    [Fact]
    public async Task ARowUnderASharedId_TakesTheIdOfTheMealAtItsTime()
    {
        var shared = await StoreSharedAsync(Dinner);

        await _repository.UpsertAsync([Toast("breakfast", Breakfast), Toast("dinner", Dinner)]);

        var ids = await IdsAsync();
        ids.Keys.Should().BeEquivalentTo("breakfast", "dinner");
        ids["dinner"].Should().Be(shared.Id);
    }

    [Fact]
    public async Task ARowUnderASharedId_GoesToTheMealWithItsCarbs_WhenTwoAreAtItsTime()
    {
        var shared = await StoreSharedAsync(Dinner, carbs: 25);

        await _repository.UpsertAsync([Toast("first", Dinner, 20), Toast("second", Dinner, 25)]);

        (await IdsAsync())["second"].Should().Be(shared.Id);
    }

    [Fact]
    public async Task ARowUnderASharedId_GoesToTheFirstMealAtItsTime_WhenNoneHasItsCarbs()
    {
        var shared = await StoreSharedAsync(Dinner, carbs: 1);

        await _repository.UpsertAsync([Toast("first", Dinner, 20), Toast("second", Dinner, 25)]);

        (await IdsAsync())["first"].Should().Be(shared.Id);
    }

    [Fact]
    public async Task ARowUnderASharedId_StaysAsItIs_WhenNoMealIsAtItsTime()
    {
        var shared = await StoreSharedAsync(Dinner.AddDays(-1));

        await _repository.UpsertAsync([Toast("dinner", Dinner, 25)]);

        var ids = await IdsAsync();
        ids["shared"].Should().Be(shared.Id);
        ids.Should().ContainKey("dinner");
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(entry => entry.Id == shared.Id)).Carbs.Should().Be(20);
    }

    [Fact]
    public async Task ARowUnderASharedId_StaysAsItIs_WhenTheOwnIdIsStored()
    {
        await _repository.UpsertAsync([Toast("dinner", Dinner)]);
        var own = await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();
        var shared = Toast("shared", Dinner);
        shared.FormerExternalEntryId = null;
        await _repository.UpsertAsync([shared]);
        _context.ChangeTracker.Clear();

        await _repository.UpsertAsync([Toast("dinner", Dinner, 25)]);

        var ids = await IdsAsync();
        ids.Keys.Should().BeEquivalentTo("dinner", "shared");
        ids["dinner"].Should().Be(own.Id);
    }

    [Fact]
    public async Task ABlockUnderASharedId_KeepsOutOnlyWhatWasEatenBeforeThePurge()
    {
        await StoreSharedAsync(Dinner);
        await _repository.PurgeSourceAsync(Source, keepOut: true);
        _context.ChangeTracker.Clear();

        await _repository.UpsertAsync([Toast("before", Dinner), Toast("after", DateTimeOffset.UtcNow.AddDays(1))]);

        (await IdsAsync()).Keys.Should().Equal("after");
    }

    [Fact]
    public async Task ARowUnderASharedIdThatAPurgeKeepsOut_IsNotTakenOver()
    {
        await StoreSharedAsync(Dinner);
        await _repository.PurgeSourceAsync(Source, keepOut: true);
        _context.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
        {
            Id = Guid.CreateVersion7(),
            ConnectorSource = Source,
            ExternalEntryId = "shared",
            ConsumedAt = Dinner,
            Status = ConnectorFoodEntryStatus.Deleted,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await _repository.UpsertAsync([Toast("dinner", Dinner)]);

        (await IdsAsync()).Keys.Should().Equal("shared");
    }

    [Fact]
    public async Task TheTakenIds_HaveTheirNames_AndNoneForAPurgedOne()
    {
        await _repository.UpsertAsync([Import(entryId: "purged")]);
        await _repository.PurgeSourceAsync(Source, keepOut: true);
        var named = Import(entryId: "named");
        named.MealName = "Rice";
        await _repository.UpsertAsync([named, Import(entryId: "nameless"), Import(entryId: "withdrawn")]);
        await _context.ConnectorFoodEntries.Where(entry => entry.ExternalEntryId == "withdrawn")
            .ExecuteUpdateAsync(s => s.SetProperty(entry => entry.Status, ConnectorFoodEntryStatus.Deleted));

        (await _repository.GetTakenIdsAsync(Source, ["purged", "named", "nameless", "withdrawn", "free"]))
            .Should().BeEquivalentTo(new Dictionary<string, string?> { ["purged"] = null, ["named"] = "Rice", ["nameless"] = "" });
        (await _repository.GetTakenIdsAsync("glooko-connector", ["purged", "named"])).Should().BeEmpty();
    }
}
