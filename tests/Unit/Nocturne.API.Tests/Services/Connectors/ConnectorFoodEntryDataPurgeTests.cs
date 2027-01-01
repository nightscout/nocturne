using Nocturne.API.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Demo;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A delete of the data of MyFitnessPal or Glooko takes their food entries. The carb entries a person logged keep
/// their food lines, and an entry that comes back is matched to its line again.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConnectorFoodEntryDataPurgeTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Lunch = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    private const string MyFitnessPal = DataSources.MyFitnessPalConnector;

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly ConnectorFoodEntryRepository _entries;
    private readonly ConnectorConfigurationRepository _configurations;
    private readonly Mock<IMealMatchingService> _matching = new();

    public ConnectorFoodEntryDataPurgeTests()
    {
        _ = typeof(MyFitnessPalConnectorConfiguration);
        _ = typeof(GlookoConnectorConfiguration);
        _context = _db.CreateContext(TenantId);
        _entries = new(_context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, _clock);
        _configurations = new(_context.AsFactory(), time: _clock);
        foreach (var connector in new[] { "MyFitnessPal", "Glooko" })
            _context.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                ConnectorName = connector,
                ConfigurationJson = "{}",
            });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private DataSourceService Service()
    {
        var foodEntries = new ConnectorFoodEntryService(_entries, _matching.Object, _clock, NullLogger<ConnectorFoodEntryService>.Instance);
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync("owner");
        var tenant = SettableTenantAccessor.Resolved(TenantId);
        var audit = new AuditContext { SubjectId = Guid.NewGuid(), SubjectName = "admin", AuthType = "OAuthAccessToken" };
        var data = new SourceOwnedDataRepository(_context.AsFactory(), audit, Mock.Of<IStatusOverrideKeeper>());
        return new DataSourceService(
            data, data,
            new DemoDataPurgeRepository(_context.AsFactory(), _clock, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()),
            PurgingTreatments.Service, _configurations,
            Mock.Of<ISensorGlucoseRepository>(), Mock.Of<IMeterGlucoseRepository>(), Mock.Of<ICalibrationRepository>(),
            Mock.Of<ITherapySettingsRepository>(),
            Mock.Of<IRemoteControlRegistrationPurge>(), audit, Mock.Of<IConnectorConfigurationService>(),
            ProfileActivationTestDeps.Writer(_context), [],
            [
                new MyFitnessPalFoodEntryDataPurge(_entries, foodEntries, _configurations, owners.Object, tenant),
                new ConnectorFoodEntryDataPurge<GlookoConnectorConfiguration>(_entries, foodEntries, owners.Object, tenant),
            ],
            new TenantRunGuard(), tenant, _clock, NullLogger<DataSourceService>.Instance);
    }

    private static ConnectorFoodEntryImport Rice(
        string id, string source = MyFitnessPal, DateTimeOffset? at = null, decimal carbs = 40, decimal servings = 2,
        string food = "rice") => new()
        {
            ConnectorSource = source,
            ExternalEntryId = id,
            ExternalFoodId = food,
            ConsumedAt = at ?? Lunch,
            MealName = "Lunch",
            Carbs = carbs,
            Fat = 4,
            Servings = servings,
            Food = new ConnectorFoodImport { ExternalId = food, Name = "Rice", Portion = 100, Unit = "g", Carbs = 20, Fat = 2 },
        };

    private async Task<ConnectorFoodEntry> ImportAsync(ConnectorFoodEntryImport import)
    {
        var entry = (await _entries.UpsertAsync([import])).Entries.SingleOrDefault();
        _context.ChangeTracker.Clear();
        return entry!;
    }

    /// <summary>A person's own carb entry, which the entry is accepted for as the review dialog does it.</summary>
    private async Task<Guid> MatchedMealAsync(ConnectorFoodEntry entry, decimal? carbs, string dataSource = "xdrip")
    {
        var intake = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = entry.ConsumedAt.UtcDateTime,
            Carbs = 45,
            DataSource = dataSource,
        };
        _context.CarbIntakes.Add(intake);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        (await _entries.AcceptMatchAsync(entry.Id, new TreatmentFood
        {
            Id = entry.Id,
            CarbIntakeId = intake.Id,
            FoodId = entry.FoodId,
            Portions = FoodPortions.Scale(entry.Servings, entry.Carbs, carbs),
            Carbs = carbs ?? 0,
            CarbsUnknown = carbs is null,
        })).Should().Be(AcceptMatchOutcome.Linked);
        _context.ChangeTracker.Clear();
        return intake.Id;
    }

    private async Task DeleteAsync(string connector, bool allowReimport, long expected)
    {
        var result = await Service().DeleteConnectorDataAsync(connector, allowReimport);
        _context.ChangeTracker.Clear();
        result.Success.Should().BeTrue();
        result.DeletedCounts.GetValueOrDefault("Food").Should().Be(expected);
    }

    private async Task<DateTime?> ReimportFromAsync(string connector) =>
        (await _configurations.GetResumeStateAsync(connector, default)).TryGetValue(ConnectorReimport.FromStamp, out var from) ? from : null;

    [Theory]
    [InlineData("MyFitnessPal", MyFitnessPal, true)]
    [InlineData("MyFitnessPal", MyFitnessPal, false)]
    [InlineData("Glooko", DataSources.GlookoConnector, true)]
    [InlineData("Glooko", DataSources.GlookoConnector, false)]
    public async Task A_delete_takes_the_food_entries_the_summary_names_and_only_an_allowed_one_lets_them_back(
        string connector, string source, bool allowReimport)
    {
        await ImportAsync(Rice("a", source));
        await ImportAsync(Rice("b", source));
        var others = source == MyFitnessPal ? DataSources.GlookoConnector : MyFitnessPal;
        await ImportAsync(Rice("other", others));

        (await Service().GetConnectorDataSummaryAsync(connector)).RecordCounts
            .Should().BeEquivalentTo(new Dictionary<string, long> { ["Food"] = 2 });

        await DeleteAsync(connector, allowReimport, expected: 2);

        (await _context.ConnectorFoodEntries.Select(e => e.ExternalEntryId).ToListAsync()).Should().Equal("other");
        (await _context.Foods.CountAsync()).Should().Be(2, "the food list keeps its foods");
        (await Service().ConnectorHoldsDataAsync(connector)).Should().BeFalse();

        (await ImportAsync(Rice("a", source)) is not null).Should().Be(allowReimport);
        (await _context.Foods.CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_persons_own_carb_entry_keeps_its_carbs_and_its_food_line(bool allowReimport)
    {
        var intakeId = await MatchedMealAsync(await ImportAsync(Rice("a")), carbs: 40);

        await DeleteAsync("MyFitnessPal", allowReimport, expected: 1);

        (await _context.CarbIntakes.SingleAsync()).Carbs.Should().Be(45);
        var line = await _context.TreatmentFoods.Include(l => l.Food).SingleAsync();
        (line.CarbIntakeId, line.Carbs, line.Portions, line.Food!.Name).Should().Be((intakeId, 40m, 2m, "Rice"));
        (await Service().ConnectorHoldsDataAsync("MyFitnessPal")).Should().BeFalse();
    }

    /// <summary>A person can restore the meal, and no import brings its food then.</summary>
    [Theory]
    [InlineData("xdrip", false)]
    [InlineData("xdrip", true)]
    [InlineData(MyFitnessPal, true)]
    public async Task A_deleted_carb_entry_keeps_its_food_line(string dataSource, bool byPerson)
    {
        await MatchedMealAsync(await ImportAsync(Rice("a")), carbs: 40, dataSource);
        await _context.CarbIntakes.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.DeletedAt, Now.UtcDateTime)
            .SetProperty(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty), byPerson));

        await DeleteAsync("MyFitnessPal", allowReimport: false, expected: 1);

        (await _context.TreatmentFoods.CountAsync()).Should().Be(1);
    }

    /// <summary>The line of an older match has an id of its own, and another log or a person can have added the same food.</summary>
    [Theory]
    [InlineData("00000000-0000-7000-8000-000000000001")]
    [InlineData("ffffffff-0000-7000-8000-000000000001")] // after the line of the other log
    public async Task A_meal_of_the_source_that_comes_back_loses_only_the_line_of_the_source(string line)
    {
        const string glooko = DataSources.GlookoConnector;
        var entry = await ImportAsync(Rice("a", glooko));
        var meal = await MatchedMealAsync(entry, carbs: 40, glooko);
        await _context.TreatmentFoods.ExecuteUpdateAsync(s => s.SetProperty(own => own.Id, Guid.Parse(line)));
        var other = await ImportAsync(Rice("b"));
        (await _entries.AcceptMatchAsync(other.Id, new TreatmentFood
        { Id = other.Id, CarbIntakeId = meal, FoodId = entry.FoodId, Portions = 2, Carbs = 40 })).Should().Be(AcceptMatchOutcome.Linked);
        var byHand = Guid.Parse("ffffffff-0000-7000-8000-000000000002");
        _context.TreatmentFoods.Add(new TreatmentFoodEntity
        { Id = byHand, TenantId = TenantId, CarbIntakeId = meal, FoodId = entry.FoodId, Portions = 2, Carbs = 40 });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, Now.UtcDateTime));

        await DeleteAsync("Glooko", allowReimport: true, expected: 1);

        (await _context.TreatmentFoods.Select(line => line.Id).ToListAsync()).Should().BeEquivalentTo([other.Id, byHand]);
    }

    [Fact]
    public async Task What_is_left_of_a_matched_entry_is_no_more_than_what_finds_its_line()
    {
        await MatchedMealAsync(await ImportAsync(Rice("a")), carbs: 40);

        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);

        var row = await _context.ConnectorFoodEntries.SingleAsync();
        row.Status.Should().Be(ConnectorFoodEntryStatus.Deleted);
        (row.Carbs, row.Fat, row.Servings, row.MealName, row.ExternalFoodId, row.FoodId, row.ConsumedAt)
            .Should().Be((40m, null, 0m, "", "", null, Lunch));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(20)] // a part of the entry was accepted
    public async Task An_entry_that_comes_back_as_it_was_is_matched_to_its_line_and_not_asked_for(double accepted)
    {
        var intakeId = await MatchedMealAsync(await ImportAsync(Rice("a")), accepted.ToDecimal());
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);

        // Past the days that get a meal name an entry comes back at another hour.
        var again = await _entries.UpsertAsync([Rice("a", at: Lunch.AddHours(6))]);

        again.EntriesToMatch.Should().BeEmpty();
        var entry = again.Entries.Should().ContainSingle().Which;
        (entry.Status, entry.MatchedCarbIntakeId, entry.Carbs).Should().Be((ConnectorFoodEntryStatus.Matched, intakeId, 40m));
        (await _context.TreatmentFoods.CountAsync()).Should().Be(1);
    }

    private static ConnectorFoodEntryImport Soup()
    {
        var soup = Rice("soup", food: "soup");
        soup.Carbs = null;
        soup.Food!.Carbs = null;
        return soup;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a person gave the food carbs
    public async Task An_entry_with_unknown_carbs_that_comes_back_is_matched_to_its_line(bool given)
    {
        var intakeId = await MatchedMealAsync(await ImportAsync(Soup()), given ? 30 : null);
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);

        var entry = await ImportAsync(Soup());

        (entry.Status, entry.MatchedCarbIntakeId).Should().Be((ConnectorFoodEntryStatus.Matched, intakeId));
        var line = await _context.TreatmentFoods.SingleAsync();
        (line.Carbs, line.CarbsUnknown).Should().Be((given ? 30m : 0m, !given));
    }

    [Fact]
    public async Task An_entry_whose_carbs_are_known_when_it_comes_back_waits_for_a_match()
    {
        await MatchedMealAsync(await ImportAsync(Soup()), carbs: null);
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);

        (await ImportAsync(Rice("soup", food: "soup"))).Status.Should().Be(ConnectorFoodEntryStatus.Pending);
    }

    [Fact]
    public async Task The_line_is_found_again_also_after_a_first_delete_that_kept_the_entries_out()
    {
        var intakeId = await MatchedMealAsync(await ImportAsync(Rice("a")), carbs: 40);
        await DeleteAsync("MyFitnessPal", allowReimport: false, expected: 1);
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 0);

        (await ImportAsync(Rice("a"))).MatchedCarbIntakeId.Should().Be(intakeId);
        (await ReimportFromAsync("MyFitnessPal")).Should().Be(Lunch.UtcDateTime);
    }

    public static TheoryData<string> Changes() => ["carbs", "amount", "food", "line gone", "line edited", "meal gone"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task An_entry_that_changed_or_lost_its_line_waits_for_a_match(string change)
    {
        await MatchedMealAsync(await ImportAsync(Rice("a")), carbs: 40);
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);
        if (change == "line gone")
            await _context.TreatmentFoods.ExecuteDeleteAsync();
        if (change == "line edited")
            await _context.TreatmentFoods.ExecuteUpdateAsync(s => s.SetProperty(l => l.Carbs, 30m));
        if (change == "meal gone")
            await _context.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, Now.UtcDateTime));

        var again = await _entries.UpsertAsync([change switch
        {
            "carbs" => Rice("a", carbs: 50),
            "amount" => Rice("a", carbs: 60, servings: 3),
            "food" => Rice("a", food: "bread"),
            _ => Rice("a"),
        }]);

        var entry = again.Entries.Should().ContainSingle().Which;
        (entry.Status, entry.MatchedCarbIntakeId).Should().Be((ConnectorFoodEntryStatus.Pending, null));
        again.EntriesToMatch.Should().Equal(entry.Id);
    }

    [Fact]
    public async Task A_match_to_a_meal_the_connector_imported_itself_goes_with_the_meal()
    {
        await MatchedMealAsync(await ImportAsync(Rice("a", DataSources.GlookoConnector)), carbs: 40, DataSources.GlookoConnector);

        await DeleteAsync("Glooko", allowReimport: true, expected: 1);

        (await _context.ConnectorFoodEntries.CountAsync()).Should().Be(0);
        (await ImportAsync(Rice("a", DataSources.GlookoConnector))).Status.Should().Be(ConnectorFoodEntryStatus.Pending);
    }

    [Fact]
    public async Task The_next_sync_of_MyFitnessPal_has_to_read_back_to_the_oldest_deleted_entry()
    {
        await ImportAsync(Rice("new"));
        await ImportAsync(Rice("old", at: Lunch.AddYears(-1)));

        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 2);
        (await ReimportFromAsync("MyFitnessPal")).Should().Be(Lunch.AddYears(-1).UtcDateTime);

        // A sync brought a part back, and the rest is still owed.
        await ImportAsync(Rice("new"));
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);
        (await ReimportFromAsync("MyFitnessPal")).Should().Be(Lunch.AddYears(-1).UtcDateTime);

        await ImportAsync(Rice("new"));
        await DeleteAsync("MyFitnessPal", allowReimport: false, expected: 1);
        (await ReimportFromAsync("MyFitnessPal")).Should().BeNull("nothing comes back");

        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 0);
        (await ReimportFromAsync("MyFitnessPal")).Should().Be(Lunch.AddYears(-1).UtcDateTime);
    }

    [Fact]
    public async Task One_line_is_not_the_line_of_two_entries()
    {
        var first = await ImportAsync(Rice("a"));
        var second = await ImportAsync(Rice("b"));
        var intakeId = await MatchedMealAsync(first, carbs: 40);
        await _context.ConnectorFoodEntries.Where(e => e.Id == second.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Matched).SetProperty(e => e.MatchedCarbIntakeId, intakeId));
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 2);

        var again = await _entries.UpsertAsync([Rice("a"), Rice("b")]);

        again.Entries.Select(e => e.Status).Should().Equal(ConnectorFoodEntryStatus.Matched, ConnectorFoodEntryStatus.Pending);
    }

    [Fact]
    public async Task A_line_with_the_carbs_of_the_entry_goes_before_one_with_a_part_of_them()
    {
        var small = await ImportAsync(Rice("small"));
        var large = await ImportAsync(Rice("large", carbs: 60, servings: 3));
        var intakeId = await MatchedMealAsync(small, carbs: 40);
        (await _entries.AcceptMatchAsync(large.Id, new TreatmentFood
        {
            Id = Guid.CreateVersion7(),
            CarbIntakeId = intakeId,
            FoodId = large.FoodId,
            Portions = 100,
            Carbs = 60,
        })).Should().Be(AcceptMatchOutcome.Linked);
        _context.ChangeTracker.Clear();
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 2);

        var again = await _entries.UpsertAsync([Rice("large", carbs: 60, servings: 3), Rice("small")]);

        again.Entries.Should().OnlyContain(e => e.Status == ConnectorFoodEntryStatus.Matched);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // its carbs changed, so it is not matched again
    public async Task Old_history_that_comes_back_waits_for_a_match_and_raises_no_suggestion(bool wasMatched)
    {
        var entry = await ImportAsync(Rice("a"));
        if (wasMatched)
            await MatchedMealAsync(entry, carbs: 40);
        await DeleteAsync("MyFitnessPal", allowReimport: true, expected: 1);
        var import = Rice("a", carbs: 50);
        import.IsHistory = true;

        var again = await _entries.UpsertAsync([import]);

        again.Entries.Should().ContainSingle().Which.Status.Should().Be(ConnectorFoodEntryStatus.Pending);
        again.EntriesToMatch.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_with_only_planned_meals_was_not_seen_yet()
    {
        await ImportAsync(Rice("planned", at: Now.AddHours(8)));

        (await Service().GetActiveDataSourcesAsync()).Should().ContainSingle().Which.LastSeen.Should().BeNull();
    }

    [Fact]
    public async Task The_suggestions_of_the_entries_that_waited_for_a_match_are_withdrawn()
    {
        var pending = await ImportAsync(Rice("a"));
        await MatchedMealAsync(await ImportAsync(Rice("b")), carbs: 40);

        await DeleteAsync("MyFitnessPal", allowReimport: false, expected: 2);

        _matching.Verify(m => m.WithdrawSuggestionsAsync(
            "owner", It.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == pending.Id), It.IsAny<CancellationToken>()), Times.Once);
        _matching.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_meal_planned_for_later_is_neither_the_latest_record_nor_from_the_last_day()
    {
        await ImportAsync(Rice("eaten", at: Now.AddHours(-3)));
        await ImportAsync(Rice("planned", at: Now.AddHours(8)));

        var source = (await Service().GetActiveDataSourcesAsync()).Should().ContainSingle().Which;

        source.DeviceId.Should().Be(MyFitnessPal);
        (source.TotalEntries, source.EntriesLast24Hours, source.LastSeen).Should().Be((2, 1, Now.AddHours(-3)));
    }
}
