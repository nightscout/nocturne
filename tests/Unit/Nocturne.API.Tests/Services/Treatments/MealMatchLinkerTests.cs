using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Covers what <see cref="MealMatchLinker.LinkAsync"/> hands the repository, and that an unknown
/// food entry or carb intake leaves nothing written.
/// </summary>
[Trait("Category", "Unit")]
public class MealMatchLinkerTests
{
    private readonly Mock<IConnectorFoodEntryRepository> _foodEntryRepository = new();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepository = new();

    private MealMatchLinker NewLinker() =>
        new(_foodEntryRepository.Object, _carbIntakeRepository.Object, Mock.Of<ITreatmentFoodRepository>(), UnannouncedFoods.Create(), Mock.Of<ILogger<MealMatchLinker>>());

    private static ConnectorFoodEntry Entry(Guid id) => new()
    {
        Id = id,
        ConnectorSource = "myfitnesspal-connector",
        MealName = "Breakfast",
        Carbs = 30,
        ConsumedAt = new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero),
        Status = ConnectorFoodEntryStatus.Pending,
    };

    /// <summary>
    /// <c>treatment_foods.carb_intake_id</c> has no foreign key, so an unknown id would persist
    /// a row nothing can resolve and strand the food entry in Matched.
    /// </summary>
    [Fact]
    public async Task LinkAsync_WritesNothingWhenTheCarbIntakeDoesNotExist()
    {
        var foodEntryId = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdAsync(foodEntryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Entry(foodEntryId));

        _carbIntakeRepository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CarbIntake?)null);

        var outcome = await NewLinker().LinkAsync(foodEntryId, Guid.CreateVersion7(), 30, 0);

        outcome.Should().Be(AcceptMatchOutcome.NotFound);
        VerifyNothingWritten();
    }

    [Fact]
    public async Task LinkAsync_WritesNothingWhenTheFoodEntryDoesNotExist()
    {
        _foodEntryRepository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorFoodEntry?)null);
        _carbIntakeRepository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbIntake { Id = Guid.CreateVersion7(), Carbs = 30 });

        var outcome = await NewLinker().LinkAsync(Guid.NewGuid(), Guid.CreateVersion7(), 30, 0);

        outcome.Should().Be(AcceptMatchOutcome.NotFound);
        VerifyNothingWritten();
    }

    [Fact]
    public async Task LinkAsync_HandsTheRepositoryTheRowToWriteForTheCarbIntake()
    {
        var foodEntryId = Guid.NewGuid();
        var carbIntakeId = Guid.CreateVersion7();
        _foodEntryRepository
            .Setup(r => r.GetByIdAsync(foodEntryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Entry(foodEntryId));
        _carbIntakeRepository
            .Setup(r => r.GetByIdAsync(carbIntakeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbIntake { Id = carbIntakeId, Carbs = 30 });
        _foodEntryRepository
            .Setup(r => r.AcceptMatchAsync(foodEntryId, It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptMatchOutcome.Linked);

        var outcome = await NewLinker().LinkAsync(foodEntryId, carbIntakeId, 30, 15);

        outcome.Should().Be(AcceptMatchOutcome.Linked);
        _foodEntryRepository.Verify(
            r => r.AcceptMatchAsync(
                foodEntryId,
                It.Is<TreatmentFood>(f => f.Id == foodEntryId && f.CarbIntakeId == carbIntakeId && f.Carbs == 30 && f.TimeOffsetMinutes == 15),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(40, 2, 40, 2)]
    [InlineData(40, 2, 20, 1)]
    [InlineData(40, 2, 60, 3)]
    [InlineData(40, 2, 0, 0)]
    [InlineData(30, 1, 10, 0.3333)]
    [InlineData(0, 2, 10, 2)]
    [InlineData(40, 0, 20, 0)]
    public async Task LinkAsync_CountsThePortionsThatHoldTheAcceptedCarbs(
        double entryCarbs, double servings, double accepted, double portions)
    {
        var foodEntryId = Guid.NewGuid();
        var carbIntakeId = Guid.CreateVersion7();
        var entry = Entry(foodEntryId);
        entry.Carbs = entryCarbs.ToDecimal();
        entry.Servings = servings.ToDecimal();
        _foodEntryRepository.Setup(r => r.GetByIdAsync(foodEntryId, It.IsAny<CancellationToken>())).ReturnsAsync(entry);
        _carbIntakeRepository
            .Setup(r => r.GetByIdAsync(carbIntakeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbIntake { Id = carbIntakeId, Carbs = 30 });
        TreatmentFood? written = null;
        _foodEntryRepository
            .Setup(r => r.AcceptMatchAsync(foodEntryId, It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, TreatmentFood line, CancellationToken _) => written = line)
            .ReturnsAsync(AcceptMatchOutcome.Linked);

        await NewLinker().LinkAsync(foodEntryId, carbIntakeId, accepted.ToDecimal(), 0);

        written!.Portions.Should().Be(portions.ToDecimal());
        written.Carbs.Should().Be(accepted.ToDecimal());
    }

    [Theory]
    [InlineData(AcceptMatchOutcome.AlreadyLinked)]
    [InlineData(AcceptMatchOutcome.AlreadyResolved)]
    [InlineData(AcceptMatchOutcome.NotFound)]
    public async Task LinkAsync_ReportsWhateverTheRepositoryDecidedAboutTheClaim(AcceptMatchOutcome decided)
    {
        var foodEntryId = Guid.NewGuid();
        var carbIntakeId = Guid.CreateVersion7();
        _foodEntryRepository
            .Setup(r => r.GetByIdAsync(foodEntryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Entry(foodEntryId));
        _carbIntakeRepository
            .Setup(r => r.GetByIdAsync(carbIntakeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbIntake { Id = carbIntakeId, Carbs = 30 });
        _foodEntryRepository
            .Setup(r => r.AcceptMatchAsync(foodEntryId, It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decided);

        var outcome = await NewLinker().LinkAsync(foodEntryId, carbIntakeId, 30, 0);

        outcome.Should().Be(decided);
    }

    /// <summary>What <see cref="MealMatchLinker.LinkAsync"/> writes for an entry linked to a carb intake of 48 g.</summary>
    private async Task<TreatmentFood> LineOfAsync(ConnectorFoodEntry entry, decimal? carbs)
    {
        var carbIntakeId = Guid.CreateVersion7();
        TreatmentFood? line = null;
        _foodEntryRepository
            .Setup(r => r.GetByIdAsync(entry.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entry);
        _carbIntakeRepository
            .Setup(r => r.GetByIdAsync(carbIntakeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbIntake { Id = carbIntakeId, Carbs = 48 });
        _foodEntryRepository
            .Setup(r => r.AcceptMatchAsync(entry.Id, It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, TreatmentFood, CancellationToken>((_, written, _) => line = written)
            .ReturnsAsync(AcceptMatchOutcome.Linked);
        await NewLinker().LinkAsync(entry.Id, carbIntakeId, carbs, 0);
        return line!;
    }

    [Theory]
    [InlineData(null, null, 0, true)]
    [InlineData(null, 12, 12, false)]
    [InlineData(null, 0, 0, false)]
    [InlineData(30, null, 30, false)]
    [InlineData(0, null, 0, false)]
    public async Task LinkAsync_AssignsNoneOfTheCarbsOnlyWhenNobodyKnowsThem(
        int? logged, int? chosen, int assigned, bool unknown)
    {
        var entry = Entry(Guid.NewGuid());
        (entry.Carbs, entry.Servings) = (logged, 2);

        var line = await LineOfAsync(entry, chosen);

        (line.Carbs, line.CarbsUnknown).Should().Be((assigned, unknown));
        line.CarbsPerPortion.Should().Be(unknown ? null : assigned / 2m);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "soup")]
    public async Task LinkAsync_NamesAFoodTheFoodListDoesNotHoldInTheNote(bool listed, string? note)
    {
        var entry = Entry(Guid.NewGuid());
        (entry.FoodName, entry.FoodId) = ("soup", listed ? Guid.NewGuid() : null);

        (await LineOfAsync(entry, null)).Note.Should().Be(note);
    }

    private void VerifyNothingWritten() =>
        _foodEntryRepository.Verify(
            r => r.AcceptMatchAsync(It.IsAny<Guid>(), It.IsAny<TreatmentFood>(), It.IsAny<CancellationToken>()),
            Times.Never);
}
