using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.NotificationActionHandlers;

/// <summary>
/// What each action of <see cref="MealMatchActionHandler"/> links, archives or declines, and for which scope.
/// </summary>
[Trait("Category", "Unit")]
public class MealMatchActionHandlerTests
{
    private static readonly AlertAcknowledgementAuthority Caller =
        new(Guid.NewGuid(), new HashSet<string> { Scope.TreatmentsReadWrite, Scope.FoodReadWrite });

    private readonly Mock<IConnectorFoodEntryRepository> _foodEntries = new();

    private readonly Mock<IMealMatchLinker> _linker = new();

    private static Dictionary<string, object> Suggestion(Guid carbIntakeId) => new()
    {
        ["carbIntakeId"] = JsonDocument.Parse($"\"{carbIntakeId}\"").RootElement.Clone(),
        ["foodEntryCarbs"] = JsonDocument.Parse("12.5").RootElement.Clone(),
    };

    private void FoodEntryHas(Guid id, decimal? carbs) =>
        _foodEntries
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorFoodEntry { Id = id, Carbs = carbs });

    private void AnyFoodEntryExists() =>
        _foodEntries
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => new ConnectorFoodEntry { Id = id, Carbs = 12.5m });

    private Task<NotificationActionResult> Accept(string? sourceId, Dictionary<string, object>? metadata) =>
        Handler().HandleAsync(Guid.NewGuid(), "accept", "user-1", Caller, sourceId, metadata);

    private void VerifyNothingLinked() =>
        _linker.Verify(
            l => l.LinkAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [Theory]
    [InlineData(AcceptMatchOutcome.Linked)]
    [InlineData(AcceptMatchOutcome.AlreadyLinked)]
    public async Task Accept_linksTheCarbsTheFoodEntryHasNowAtTheCarbIntakeTimeAndArchivesAsCompleted(
        AcceptMatchOutcome outcome)
    {
        var foodEntryId = Guid.NewGuid();
        var carbIntakeId = Guid.NewGuid();
        FoodEntryHas(foodEntryId, carbs: 20m);
        _linker
            .Setup(l => l.LinkAsync(foodEntryId, carbIntakeId, 20m, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(outcome);

        var result = await Accept(foodEntryId.ToString(), Suggestion(carbIntakeId));

        result.Should().Be(NotificationActionResult.Completed);
    }

    [Fact]
    public async Task Accept_ofAFoodWithUnknownCarbsLeavesTheAmountToTheLinker()
    {
        var foodEntryId = Guid.NewGuid();
        var carbIntakeId = Guid.NewGuid();
        FoodEntryHas(foodEntryId, carbs: null);
        _linker
            .Setup(l => l.LinkAsync(foodEntryId, carbIntakeId, null, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptMatchOutcome.Linked);

        (await Accept(foodEntryId.ToString(), Suggestion(carbIntakeId))).Should().Be(NotificationActionResult.Completed);
    }

    [Theory]
    [InlineData("not-a-guid", true)]
    [InlineData(null, true)]
    [InlineData("valid", false)]
    public async Task Accept_withoutWhatItNeedsDeclinesAndLinksNothing(string? source, bool withMetadata)
    {
        var sourceId = source == "valid" ? Guid.NewGuid().ToString() : source;
        var metadata = withMetadata ? Suggestion(Guid.NewGuid()) : new Dictionary<string, object>();

        var result = await Accept(sourceId, metadata);

        result.Should().Be(NotificationActionResult.NotHandled);
        VerifyNothingLinked();
    }

    [Fact]
    public async Task Accept_declinesAndLinksNothingWhenTheFoodEntryIsMissing()
    {
        var result = await Accept(Guid.NewGuid().ToString(), Suggestion(Guid.NewGuid()));

        result.Should().Be(NotificationActionResult.NotHandled);
        VerifyNothingLinked();
    }

    [Fact]
    public async Task Accept_declinesWhenTheFoodEntryOrCarbIntakeIsMissing()
    {
        AnyFoodEntryExists();
        _linker
            .Setup(l => l.LinkAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptMatchOutcome.NotFound);

        var result = await Accept(Guid.NewGuid().ToString(), Suggestion(Guid.NewGuid()));

        result.Should().Be(NotificationActionResult.NotHandled);
        result.Archive.Should().BeNull();
    }

    [Fact]
    public async Task Accept_archivesTheStaleSuggestionWhenTheFoodEntryWasResolvedElsewhere()
    {
        AnyFoodEntryExists();
        _linker
            .Setup(l => l.LinkAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptMatchOutcome.AlreadyResolved);

        var result = await Accept(Guid.NewGuid().ToString(), Suggestion(Guid.NewGuid()));

        result.Handled.Should().BeTrue();
        result.Archive.Should().Be(NotificationArchiveReason.ConditionMet);
    }

    private Task<NotificationActionResult> Dismiss(string? sourceId) =>
        Handler().HandleAsync(Guid.NewGuid(), "dismiss", "user-1", Caller, sourceId, null);

    private MealMatchActionHandler Handler() =>
        new(_foodEntries.Object, _linker.Object, NullLogger<MealMatchActionHandler>.Instance);

    [Theory]
    [InlineData("accept", Scope.TreatmentsReadWrite)]
    [InlineData("ACCEPT", Scope.TreatmentsReadWrite)]
    [InlineData("dismiss", Scope.FoodReadWrite)]
    [InlineData("review", null)]
    [InlineData("unknown", null)]
    public void EachWriteDeclaresTheScopeItsMealsPageEndpointRequires(string actionId, string? scope) =>
        Handler().RequiredScope(actionId).Should().Be(scope);

    [Theory]
    [InlineData(DismissMatchOutcome.Dismissed)]
    [InlineData(DismissMatchOutcome.AlreadyDismissed)]
    public async Task Dismiss_archivesTheNotificationWhenTheFoodEntryIsDismissed(DismissMatchOutcome outcome)
    {
        var foodEntryId = Guid.NewGuid();
        _foodEntries.Setup(r => r.DismissAsync(foodEntryId, It.IsAny<CancellationToken>())).ReturnsAsync(outcome);

        var result = await Dismiss(foodEntryId.ToString());

        result.Should().Be(NotificationActionResult.Dismissed);
    }

    [Theory]
    [InlineData(DismissMatchOutcome.NotFound)]
    [InlineData(DismissMatchOutcome.AlreadyResolved)]
    public async Task Dismiss_declinesWhenTheFoodEntryWasNotDismissed(DismissMatchOutcome outcome)
    {
        var foodEntryId = Guid.NewGuid();
        _foodEntries.Setup(r => r.DismissAsync(foodEntryId, It.IsAny<CancellationToken>())).ReturnsAsync(outcome);

        var result = await Dismiss(foodEntryId.ToString());

        result.Should().Be(NotificationActionResult.NotHandled);
        result.Archive.Should().BeNull();
    }

    [Fact]
    public async Task Dismiss_withASourceThatNamesNoFoodEntry_changesNoFoodEntry()
    {
        var result = await Dismiss("not-a-guid");

        result.Should().Be(NotificationActionResult.Dismissed);
        _foodEntries.Verify(
            r => r.DismissAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
