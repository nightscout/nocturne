using FluentAssertions;
using Moq;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// A food entry is attributed to the carb intake the store holds under its legacy id. The store
/// skips a carb intake it already holds, so the record a sync publishes names a stored row only on
/// the sync that inserted it.
/// </summary>
public class GlookoConnectorServiceFoodAttributionTests
{
    private static readonly SyncDataType[] OtherTypes = [SyncDataType.StateSpans, SyncDataType.TempBasals];

    [Fact]
    public async Task SyncDataAsync_WhenTheSameMealSyncsTwice_AttributesItsFoodsToTheCarbIntakeTheFirstSyncStored()
    {
        var harness = new Harness();
        var service = harness.Service();

        await harness.SyncAsync(service, carbIntakes: true);
        await harness.SyncAsync(service, carbIntakes: true);

        harness.Store.Offered[nameof(CarbIntake)].Should().Be(2, "each sync hands the store its own copy");
        harness.StoredCarbIntake.Id.Should().NotBeEmpty();
        harness.Linker.Verify(
            m => m.LinkAsync(
                harness.FoodEntryId, harness.StoredCarbIntake.Id, 12m, 0, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        harness.Linker.VerifyNoOtherCalls();
    }

    /// <summary>A food whose carbs are not synced is still offered for a match.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_V3FoodsBringTheirCarbs_WhenTheRunStoresTheirMeal(bool carbIntakes)
    {
        var harness = new Harness(useV3Api: true);

        await harness.SyncAsync(harness.Service(), carbIntakes);

        harness.Metadata.Verify(m => m.PublishConnectorFoodEntriesAsync(
            It.Is<IEnumerable<ConnectorFoodEntryImport>>(imports => imports.Single().BringsItsCarbs == carbIntakes),
            It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncDataAsync_WhenCarbIntakesAreOffAndNoneIsStored_AttributesNothing()
    {
        var harness = new Harness();

        var result = await harness.SyncAsync(harness.Service(), carbIntakes: false);

        result.Success.Should().BeTrue();
        harness.Store.Stored.Keys.Should().NotContain(key => key.Type == nameof(CarbIntake));
        harness.Linker.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SyncDataAsync_WhenCarbIntakesAreOffButAnEarlierSyncStoredThem_AttributesToTheStoredCarbIntake()
    {
        var harness = new Harness();
        var service = harness.Service();
        await harness.SyncAsync(service, carbIntakes: true);

        await harness.SyncAsync(service, carbIntakes: false);

        harness.Store.Offered[nameof(CarbIntake)].Should().Be(1, "the second sync publishes no carb intake");
        harness.Linker.Verify(
            m => m.LinkAsync(
                harness.FoodEntryId, harness.StoredCarbIntake.Id, 12m, 0, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        harness.Linker.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SyncDataAsync_AttributesAFoodToItsStoredCarbIntakeWhetherOrNotGlookoGaveItAGuid(
        bool useV3Api, bool guidless)
    {
        var harness = new Harness(useV3Api, guidless);
        var service = harness.Service();

        await harness.SyncAsync(service, carbIntakes: true);

        harness.Store.Stored.Keys.Count(key => key.Type == nameof(CarbIntake)).Should().Be(1);
        harness.Linker.Verify(
            m => m.LinkAsync(
                harness.FoodEntryId, harness.StoredCarbIntake.Id, 12m, 0, It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Linker.VerifyNoOtherCalls();
    }

    /// <summary>The carbs of the bolus stand for the meal, so its foods go to them.</summary>
    [Fact]
    public async Task SyncDataAsync_AttributesAFoodToTheBolusCarbsThatStandForItsMeal()
    {
        var harness = new Harness(useV3Api: true);
        var mealAt = new DateTimeOffset(2026, 1, 10, 8, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var glooko = new FakeHttpHandler(_ => FakeHttpHandler.Json("{}"))
            .On(GlookoConstants.V3GraphDataPath, FakeHttpHandler.Json(
                $$$"""{"series":{"deliveredBolus":[{"x":{{{mealAt}}},"y":3,"data":{"deliveredUnits":3,"carbsInput":30}}]}}"""))
            .On(GlookoConstants.V3HistoriesPath, FakeHttpHandler.Json("""
                {"histories":[{"type":"meals","guid":"m","item":{"guid":"m","timestamp":"2026-01-10T08:00:00Z","carbs":30,
                  "foods":[{"guid":"food-1","name":"Toast","carbs":30}]}}]}
                """));
        var service = new RecordingGlookoConnectorService(
            new HttpClient(glooko), new StaticGlookoTokenProvider(), null, harness.Publisher, mealMatchLinker: harness.Linker.Object);

        await harness.SyncAsync(service, carbIntakes: true);

        harness.StoredCarbIntake.CorrelationId.Should().NotBeNull();
        harness.Linker.Verify(
            m => m.LinkAsync(harness.FoodEntryId, harness.StoredCarbIntake.Id, 12m, 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(AcceptMatchOutcome.Linked, "Attributed 1/1 food entries")]
    [InlineData(AcceptMatchOutcome.AlreadyLinked, "Attributed 0/1 food entries")]
    [InlineData(AcceptMatchOutcome.AlreadyResolved, "Attributed 0/1 food entries")]
    [InlineData(AcceptMatchOutcome.NotFound, "Attributed 0/1 food entries")]
    public async Task SyncDataAsync_CountsAFoodEntryAsAttributedOnlyWhenThisSyncLinkedIt(
        AcceptMatchOutcome outcome, string expectedLine)
    {
        var harness = new Harness();
        harness.AcceptMatchReports(outcome);

        await harness.SyncAsync(harness.Service(), carbIntakes: true);

        harness.Log.Messages.Should().ContainSingle(m => m.Contains("Attributed "))
            .Which.Should().Contain(expectedLine);
    }

    [Theory]
    [InlineData(false, "null", SyncDataType.Food, null, 1)]
    [InlineData(false, "null", SyncDataType.CarbIntake, null, 0)]
    [InlineData(false, "null", SyncDataType.TempBasals, null, 0)]
    [InlineData(false, "0", SyncDataType.Food, 0, 1)]
    [InlineData(true, "null", SyncDataType.Food, null, 1)]
    [InlineData(true, "0", SyncDataType.Food, 0, 1)]
    public async Task SyncDataAsync_SendsAFoodWithTheCarbsGlookoGives(
        bool useV3Api, string foodCarbs, SyncDataType type, int? carbs, int sent)
    {
        var harness = new Harness();
        var service = GlookoSyncHarness.Service(
            new GlookoEndpointHandler(withHistoryMeals: useV3Api, foodCarbs: foodCarbs), publisher: harness.Publisher);

        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = [type], From = DateTime.UtcNow.AddDays(-3) },
            GlookoSyncHarness.Config(useV3Api), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsUnreadable.Should().Be(0);
        harness.Metadata.Verify(m => m.PublishConnectorFoodEntriesAsync(
            It.Is<IEnumerable<ConnectorFoodEntryImport>>(e => e.Single().Carbs == carbs), It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Exactly(sent));
    }

    [Theory]
    [InlineData("null", null)]
    [InlineData("12", 12)]
    public async Task SyncDataAsync_SendsTheFoodsOfAMealWithNoTotal(string foodCarbs, int? carbs)
    {
        var harness = new Harness();
        var service = GlookoSyncHarness.Service(
            new GlookoEndpointHandler(withHistoryMeals: true, foodCarbs: foodCarbs, mealCarbs: "null"), publisher: harness.Publisher);

        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food, SyncDataType.CarbIntake], From = DateTime.UtcNow.AddDays(-3) },
            GlookoSyncHarness.Config(useV3Api: true), CancellationToken.None);

        harness.Metadata.Verify(m => m.PublishConnectorFoodEntriesAsync(
            It.Is<IEnumerable<ConnectorFoodEntryImport>>(e => e.Single().Carbs == carbs), It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, "pump-meal", 0)]
    [InlineData(false, null, 0)]
    [InlineData(false, "own", 1)]
    [InlineData(true, "pump-meal", 0)]
    [InlineData(true, "own", 1)]
    public async Task SyncDataAsync_StoresNoSecondCarbIntakeForAFoodLinkedToAnother(bool useV3Api, string? linkedTo, int stored)
    {
        var harness = new Harness(useV3Api);
        harness.Metadata
            .Setup(m => m.GetLinkedCarbIntakesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, string _, CancellationToken _) => ids.ToDictionary(
                id => id, id => linkedTo != "own" ? linkedTo
                    : useV3Api ? GlookoV4TreatmentMapper.MealCarbIntakeLegacyId("meal-1", default, 0)
                    : GlookoV4TreatmentMapper.FoodCarbIntakeLegacyId(id, default, 0)));

        var result = await harness.SyncAsync(harness.Service(), carbIntakes: true);

        result.Success.Should().BeTrue();
        harness.Store.Stored.Keys.Count(key => key.Type == nameof(CarbIntake)).Should().Be(stored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncDataAsync_LeavesTheCarbsOfFoodsForTheNextSync_WhenTheLinksCannotBeRead(bool v3)
    {
        var harness = new Harness(useV3Api: v3);
        harness.Metadata
            .Setup(m => m.GetLinkedCarbIntakesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store down"));

        var result = await harness.SyncAsync(harness.Service(), carbIntakes: true);

        result.Success.Should().BeFalse();
        harness.Store.Stored.Keys.Should().NotContain(key => key.Type == nameof(CarbIntake));
        harness.Metadata.Verify(m => m.PublishConnectorFoodEntriesAsync(
            It.Is<IEnumerable<ConnectorFoodEntryImport>>(imports => imports.Single().BringsItsCarbs),
            It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class Harness
    {
        private readonly DateTime _from = DateTime.UtcNow.AddDays(-3);
        private readonly bool _useV3Api;
        private readonly bool _guidless;

        public Harness(bool useV3Api = false, bool guidless = false)
        {
            _useV3Api = useV3Api;
            _guidless = guidless;
            Metadata
                .Setup(m => m.PublishConnectorFoodEntriesAsync(
                    It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<ConnectorFoodEntryImport> imports, string _, WriteOrigin _, CancellationToken _) =>
                {
                    var externalEntryId = imports.Single().ExternalEntryId.Trim();
                    return
                    [
                        new ConnectorFoodEntry
                        {
                            Id = FoodEntryId,
                            ExternalEntryId = externalEntryId,
                            Carbs = 12m,
                            Status = ConnectorFoodEntryStatus.Pending,
                        },
                    ];
                });

            Metadata
                .Setup(m => m.GetTakenFoodEntryIdsAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string?>());
            Metadata
                .Setup(m => m.GetMealNamesAsStoredAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> names, CancellationToken _) => names.ToDictionary(name => name));

            var publisher = new Mock<IConnectorPublisher>();
            publisher.SetupGet(p => p.IsAvailable).Returns(true);
            publisher.SetupGet(p => p.Treatments).Returns(Store);
            publisher.SetupGet(p => p.Metadata).Returns(Metadata.Object);
            Publisher = publisher.Object;
        }

        public Guid FoodEntryId { get; } = Guid.CreateVersion7();

        public StoringConnectorPublisher Store { get; } = new();

        public Mock<IMetadataPublisher> Metadata { get; } = GlookoSyncHarness.MetadataWithNoFoodLinks();

        public Mock<IMealMatchLinker> Linker { get; } = new();

        public ListLogger<GlookoConnectorService> Log { get; } = new();

        public void AcceptMatchReports(AcceptMatchOutcome outcome) =>
            Linker
                .Setup(m => m.LinkAsync(
                    It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(outcome);

        public IConnectorPublisher Publisher { get; }

        public CarbIntake StoredCarbIntake =>
            (CarbIntake)Store.Stored.Single(stored => stored.Key.Type == nameof(CarbIntake)).Value;

        public RecordingGlookoConnectorService Service() =>
            GlookoSyncHarness.Service(
                new GlookoEndpointHandler(withHistoryMeals: _useV3Api, withGuidlessFoods: _guidless),
                publisher: Publisher, mealMatchLinker: Linker.Object, logger: Log);

        public Task<SyncResult> SyncAsync(RecordingGlookoConnectorService service, bool carbIntakes)
        {
            var request = new SyncRequest
            {
                DataTypes = [.. OtherTypes, SyncDataType.Food, .. carbIntakes ? [SyncDataType.CarbIntake] : Array.Empty<SyncDataType>()],
                From = _from,
            };
            return service.SyncDataAsync(request, GlookoSyncHarness.Config(_useV3Api), CancellationToken.None);
        }
    }
}
