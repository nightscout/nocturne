using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

[Trait("Category", "Unit")]
public class TreatmentFoodServiceTests
{
    private static readonly Guid CarbId = Guid.NewGuid();
    private static readonly Guid FoodId = Guid.NewGuid();

    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly Mock<ITreatmentFoodRepository> _lines = new();
    private readonly Mock<IFoodRepository> _foods = new();
    private readonly TreatmentFoodService _service;

    public TreatmentFoodServiceTests() =>
        _service = new TreatmentFoodService(
            _carbs.Object, _lines.Object, _foods.Object, NullLogger<TreatmentFoodService>.Instance);

    [Fact]
    public async Task ABreakdown_SaysHowManyCarbsHaveNoFood()
    {
        _carbs.Setup(c => c.GetByIdAsync(CarbId, It.IsAny<CancellationToken>())).ReturnsAsync(new CarbIntake { Id = CarbId, Carbs = 40.2 });
        _lines.Setup(l => l.GetByCarbIntakeIdAsync(CarbId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TreatmentFood { Carbs = 12.1m }, new TreatmentFood { Carbs = 8m }]);

        var breakdown = await _service.GetByCarbIntakeIdAsync(CarbId);

        (breakdown!.CarbIntakeId, breakdown.Foods.Count, breakdown.IsAttributed, breakdown.AttributedCarbs, breakdown.UnspecifiedCarbs)
            .Should().Be((CarbId, 2, true, 20.1m, 20.1m));
    }

    [Fact]
    public async Task ACarbIntakeThatIsNotStored_HasNoBreakdown()
    {
        (await _service.GetByCarbIntakeIdAsync(CarbId)).Should().BeNull();
    }

    [Theory]
    [InlineData(CarbIntakeFoodInputMode.Portions, 0.5, null, 0.5, 6.3)]
    [InlineData(CarbIntakeFoodInputMode.Portions, 0.1, 99.0, 0.1, 1.3)]
    [InlineData(CarbIntakeFoodInputMode.Carbs, null, 0.0625, 0.01, 0.0625)]
    [InlineData(CarbIntakeFoodInputMode.Carbs, 9.0, 1.5625, 0.13, 1.5625)]
    [InlineData(null, 2.0, 99.0, 2.0, 25.0)]
    [InlineData(null, 2.0, null, 2.0, 25.0)]
    [InlineData(null, null, 25.0, 2.0, 25.0)]
    public async Task ACatalogFood_HasItsPortionsAndCarbsWorkedOut_HalvesAwayFromZero(
        CarbIntakeFoodInputMode? mode, double? givenPortions, double? givenCarbs, double portions, double carbs)
    {
        HoldFood(12.5);

        var entry = await _service.BuildEntryAsync(
            CarbId,
            new CarbIntakeFoodValues(FoodId.ToString(), givenPortions?.ToDecimal(), givenCarbs?.ToDecimal(), 15, "soup", mode),
            existing: null);

        (entry!.CarbIntakeId, entry.FoodId, entry.Portions, entry.Carbs, entry.TimeOffsetMinutes, entry.Note)
            .Should().Be((CarbId, (Guid?)FoodId, portions.ToDecimal(), carbs.ToDecimal(), 15, "soup"));
    }

    [Theory]
    [InlineData(12.5, CarbIntakeFoodInputMode.Portions, 0.0, 10.0)]
    [InlineData(12.5, CarbIntakeFoodInputMode.Carbs, 1.0, -1.0)]
    [InlineData(0.0, CarbIntakeFoodInputMode.Carbs, 1.0, 10.0)]
    [InlineData(12.5, CarbIntakeFoodInputMode.Carbs, 1.0, 0.06)]
    [InlineData(12.5, null, null, null)]
    public async Task ACatalogFoodWithNoPortionToStore_GivesNoEntry(
        double carbsPerPortion, CarbIntakeFoodInputMode? mode, double? portions, double? carbs)
    {
        HoldFood(carbsPerPortion);

        (await _service.BuildEntryAsync(
                CarbId, new CarbIntakeFoodValues(FoodId.ToString(), portions?.ToDecimal(), carbs?.ToDecimal(), InputMode: mode), existing: null))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public async Task CarbsOfNoFood_AreAnEntryOnlyAboveZero(double? carbs)
    {
        (await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Carbs: carbs?.ToDecimal()), existing: null)).Should().BeNull();
    }

    [Fact]
    public async Task AnUnknownCatalogFood_GivesNoEntry()
    {
        (await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues("missing", 1m, 10m), existing: null)).Should().BeNull();
    }

    [Fact]
    public async Task CarbsWithoutAFood_NeedNoCatalogLookup()
    {
        var entry = await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Carbs: 15m), existing: null);

        (entry!.FoodId, entry.Carbs, entry.Portions).Should().Be((null, 15m, 0m));
        _foods.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(25, 2.5)]
    [InlineData(2.5, 0.25)]
    [InlineData(0.4, 0.04)]
    public async Task ChangedCarbsOfACatalogFood_GiveItsPortionsAgain(double carbs, double portions)
    {
        var existing = new TreatmentFood { Id = Guid.NewGuid(), FoodId = FoodId, Portions = 1m, Carbs = 10m, TimeOffsetMinutes = 30 };
        _foods.Setup(f => f.GetCatalogFoodAsync(FoodId, It.IsAny<CancellationToken>())).ReturnsAsync(new CatalogFoodPortion(FoodId, 10.0));

        var entry = await _service.BuildEntryAsync(
            CarbId, new CarbIntakeFoodValues(Carbs: carbs.ToDecimal(), InputMode: CarbIntakeFoodInputMode.Carbs), existing);

        (entry!.Portions, entry.Carbs, entry.TimeOffsetMinutes).Should().Be((portions.ToDecimal(), carbs.ToDecimal(), 30));
    }

    [Theory]
    [InlineData(null, 0, true)]
    [InlineData(12, 12, false)]
    [InlineData(0, 0, false)]
    public async Task UnknownCarbs_StayUnknownUntilSomebodyGivesThem(int? given, int carbs, bool unknown)
    {
        var existing = new TreatmentFood { Id = Guid.NewGuid(), Portions = 1, CarbsUnknown = true, Note = "soup" };

        var entry = await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Carbs: given, TimeOffsetMinutes: 5), existing);

        (entry!.Carbs, entry.CarbsUnknown, entry.TimeOffsetMinutes, entry.Note).Should().Be((carbs, unknown, 5, "soup"));
    }

    [Fact]
    public async Task AFoodThatIsNoLongerInTheCatalog_GivesNoEntryForNewCarbs()
    {
        var existing = new TreatmentFood { Id = Guid.NewGuid(), FoodId = FoodId, Portions = 1m, Carbs = 10m };

        (await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Carbs: 20m), existing)).Should().BeNull();
    }

    [Fact]
    public async Task ANoteAlone_LeavesTheAmountsAndTheFoodAsTheyAre()
    {
        var existing = new TreatmentFood
        {
            Id = Guid.NewGuid(), FoodId = FoodId, Portions = 3m, Carbs = 7.77m, TimeOffsetMinutes = 30, Note = "old",
        };

        var entry = await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Note: "new"), existing);

        (entry!.Id, entry.FoodId, entry.Portions, entry.Carbs, entry.TimeOffsetMinutes, entry.Note)
            .Should().Be((existing.Id, (Guid?)FoodId, 3m, 7.77m, 30, "new"));
        _foods.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, "Stored")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(" New ", "New")]
    public async Task ANoteLeftOutStays_AndAnEmptyOneIsRemoved(string? sent, string? expected)
    {
        var existing = new TreatmentFood { Id = Guid.NewGuid(), Carbs = 10m, Note = "Stored" };

        var noteAlone = await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Note: sent), existing);
        var withCarbs = await _service.BuildEntryAsync(CarbId, new CarbIntakeFoodValues(Note: sent, Carbs: 12m), existing);

        new[] { noteAlone!.Note, withCarbs!.Note }.Should().Equal(expected, expected);
    }

    private void HoldFood(double carbsPerPortion) =>
        _foods.Setup(f => f.GetCatalogFoodAsync(FoodId.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogFoodPortion(FoodId, carbsPerPortion));
}
