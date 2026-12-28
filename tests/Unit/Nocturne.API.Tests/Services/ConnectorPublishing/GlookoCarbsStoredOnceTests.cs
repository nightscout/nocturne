using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Connectors.Glooko;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// The Glooko V3 route over the real carb table: a meal Glooko gives in the histories and draws in the graph is stored
/// once, whichever a sync could read first, and a pair an earlier release stored is settled once.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GlookoCarbsStoredOnceTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;
    private const string NoMeals = """{"histories":[]}""";
    private const string Lunch =
        """{"histories":[{"type":"meals","guid":"m1","item":{"guid":"m1","timestamp":"2026-07-20T12:00:00.000Z","carbs":60}}]}""";

    private static readonly DateTime Noon = new(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long NoonX = new DateTimeOffset(Noon).ToUnixTimeSeconds();
    private static readonly ConnectorLegacyIds Ids = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly SqliteTreatmentStore _store = new();
    private readonly GlookoConnectorService _service;

    /// <summary>What the histories answer, or null when they fail.</summary>
    private string? _histories = Lunch;

    private double _offset;

    private const string NoBoluses = ""","deliveredBolus":[],"automaticBolus":[],"injectionBolus":[]""";

    /// <summary>Whether the graph answer lacks the series of boluses.</summary>
    private bool _withoutBoluses;

    /// <summary>How many minutes after noon the graph draws the lunch.</summary>
    private int _pointsAt;

    /// <summary>The legacy id of the carbs that each food entry is linked to.</summary>
    private Dictionary<string, string?> _linked = [];

    /// <summary>What the graph draws beside the lunch.</summary>
    private string _otherSeries = "";


    public GlookoCarbsStoredOnceTests()
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Treatments).Returns(_store.Publisher);
        publisher.SetupGet(p => p.State).Returns(new InMemoryConnectorStateStore());
        publisher.Setup(p => p.Metadata.GetLinkedCarbIntakesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _linked);
        var clock = new FakeTimeProvider(new DateTimeOffset(Noon.AddHours(6)));
        _service = new GlookoConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInGlookoTokenProvider(clock),
            clock,
            publisher.Object,
            endpointPause: TimeSpan.Zero);
    }

    public void Dispose() => _store.Dispose();

    private HttpResponseMessage Answer(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        GlookoConstants.V3GraphDataPath => InWindow(request, point => point["x"]!.GetValue<long>(),
            $$$"""{"series":{"carbAll":[{"x":{{{NoonX + (_pointsAt * 60)}}},"y":50,"yOrig":60}{{{_otherSeries}}}]{{{(_otherSeries.Contains("Bolus") || _withoutBoluses ? "" : NoBoluses)}}}}}"""),
        GlookoConstants.V3HistoriesPath => _histories is { } answer
            ? InWindow(request, meal => new DateTimeOffset(meal["item"]!["timestamp"]!.GetValue<DateTime>()).ToUnixTimeSeconds(), answer) : FakeHttpHandler.Status(HttpStatusCode.InternalServerError),
        _ => FakeHttpHandler.Json("{}"),
    };

    /// <summary>The records of <paramref name="json"/> in the window that <paramref name="request"/> asks for.</summary>
    private static HttpResponseMessage InWindow(HttpRequestMessage request, Func<JsonNode, long> at, string json)
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        long Bound(string name) => DateTimeOffset.Parse(query[name]!, CultureInfo.InvariantCulture).ToUnixTimeSeconds();
        var (from, to) = (Bound("startDate"), Bound("endDate"));

        var root = JsonNode.Parse(json)!.AsObject();
        var lists = (root["series"] ?? root).AsObject();
        foreach (var (name, records) in lists.ToList())
            lists[name] = new JsonArray([.. records!.AsArray().Where(r => at(r!) >= from && at(r!) <= to).Select(r => r!.DeepClone())]);
        return FakeHttpHandler.Json(root.ToJsonString());
    }

    private Task<SyncResult> SyncAsync(
        string? histories, bool recorrect = false, DateTime? from = null, params SyncDataType[] types)
    {
        _histories = histories;
        var (start, to) = (from?.AddDays(1) ?? Noon.AddDays(-1), Noon.AddDays(1).AddHours(1));
        return _service.SyncDataAsync(
            recorrect
                ? SyncRequest.Recorrection(start, to)
                : new SyncRequest { DataTypes = [SyncDataType.CarbIntake, .. types], From = start, To = to },
            new GlookoConnectorConfiguration
            {
                Email = "user@example.com",
                Password = "secret",
                Server = GlookoConstants.RegionEU,
                UseV3Api = true,
                TimezoneOffset = _offset,
            },
            CancellationToken.None);
    }

    private static string GraphId(DateTime raw, double carbs = 60) => GlookoV4TreatmentMapper.GraphCarbIntakeLegacyId(raw, carbs);

    private static CarbIntake Row(string legacyId, DateTime at, double carbs = 60) =>
        new() { LegacyId = legacyId, Timestamp = at, Carbs = carbs, DataSource = Source, Device = Source };

    private async Task StoreAsync(params CarbIntake[] rows) =>
        (await _store.Publisher.PublishCarbIntakesAsync(rows, Source, WriteOrigin.Backfill)).Should().BeTrue();

    private async Task<List<(string? Id, DateTime At, double Carbs)>> LiveAsync() =>
        [.. (await _store.Context.CarbIntakes.AsNoTracking().Where(row => row.DeletedAt == null).ToListAsync())
            .Select(row => (row.LegacyId, row.Timestamp, row.Carbs))];

    private async Task EditAsync(string legacyId)
    {
        var row = await _store.Context.CarbIntakes.SingleAsync(r => r.LegacyId == legacyId);
        row.EditedFields = [nameof(CarbIntake.Carbs)];
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_failed_read_of_the_meals_stores_no_carbs_of_the_graph_and_the_next_read_stores_the_meal()
    {
        (await SyncAsync(histories: null)).Errors.Should().Contain("Failed to fetch CarbIntake");
        (await LiveAsync()).Should().BeEmpty();

        (await SyncAsync(Lunch)).Success.Should().BeTrue();

        (await LiveAsync()).Should().Equal(("glooko_v3meal_m1", Noon, 60));
    }

    /// <summary>The meal is then known by its guid, so carbs that change at Glooko are not stored beside it.</summary>
    [Fact]
    public async Task A_meal_takes_the_place_of_its_graph_carbs_with_the_foods_linked_to_them()
    {
        await SyncAsync(NoMeals);
        var graph = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync();
        await LinkFoodAsync(graph);

        await SyncAsync(Lunch);
        await SyncAsync(Lunch.Replace("60", "45").Replace("T12:00", "T12:30"));

        (await LiveAsync()).Should().Equal(("glooko_v3meal_m1", Noon, 60));
        await FoodsShouldBeOnTheMealAsync();
    }

    /// <summary>The graph row is the meal itself. Carbs of another source that a person linked the food to are not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_whose_food_is_linked_to_its_own_graph_carbs_still_takes_their_place(bool ownGraph)
    {
        if (ownGraph)
            await StoreAsync(Row(GraphId(Noon), Noon));
        _linked = new() { ["f1"] = ownGraph ? GraphId(Noon) : "of-the-pump" };

        await SyncAsync(Lunch.Replace("\"carbs\":60", "\"carbs\":60,\"foods\":[{\"guid\":\"f1\",\"name\":\"Rice\",\"carbs\":60}]"));

        (await LiveAsync()).Select(row => row.Id).Should().Equal(ownGraph ? ["glooko_v3meal_m1"] : []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Graph_carbs_a_person_changed_or_deleted_stand_for_the_meal(bool deleted)
    {
        await SyncAsync(NoMeals);
        if (deleted)
            await _store.Context.CarbIntakes.ExecuteUpdateAsync(
                s => s.SetProperty(row => row.DeletedAt, Noon).SetProperty(row => EF.Property<bool>(row, "DeletedByUser"), true));
        else
            await EditAsync(GraphId(Noon));

        await SyncAsync(Lunch);

        (await LiveAsync()).Select(row => row.Id).Should().Equal(deleted ? [] : [GraphId(Noon)]);
    }

    private async Task LinkFoodAsync(CarbIntakeEntity intake)
    {
        _store.Context.TreatmentFoods.Add(new TreatmentFoodEntity { TenantId = intake.TenantId, CarbIntakeId = intake.Id, Carbs = 60 });
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task FoodsShouldBeOnTheMealAsync()
    {
        var meal = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync(row => row.LegacyId == "glooko_v3meal_m1");
        (await _store.Context.TreatmentFoods.AsNoTracking().SingleAsync()).CarbIntakeId.Should().Be(meal.Id);
    }

    [Fact]
    public async Task A_sync_removes_the_graph_copy_of_a_meal_that_is_stored_twice()
    {
        await StoreAsync(Row(GraphId(Noon), Noon), Row("glooko_v3meal_m1", Noon));

        (await SyncAsync(Lunch)).Success.Should().BeTrue();

        (await LiveAsync()).Should().Equal(("glooko_v3meal_m1", Noon, 60));
    }

    [Fact]
    public async Task A_recorrection_moves_the_graph_row_that_stands_for_a_meal()
    {
        await SyncAsync(NoMeals);
        await EditAsync(GraphId(Noon));

        _offset = 2;
        (await SyncAsync(Lunch, recorrect: true)).Success.Should().BeTrue();

        (await LiveAsync()).Should().Equal((GraphId(Noon), Noon.AddHours(-2), 60));
    }

    /// <summary>
    /// The snack and the bolus carbs are only counted beside a meal. In a window without one the snack is stored, and
    /// the carbs of the bolus still are not stored twice.
    /// </summary>
    [Theory]
    [InlineData(true, 2, new[] { 60.0, 45 })]
    [InlineData(false, 1, new[] { 60.0, 45, 15 })]
    public async Task Graph_carbs_that_are_left_out_are_counted(bool withMeal, int leftOut, double[] stored)
    {
        _otherSeries = $$$""",{"x":{{{NoonX + 3600}}},"yOrig":15},{"x":{{{NoonX + 7200}}},"yOrig":45}],"automaticBolus":[],"injectionBolus":[],"deliveredBolus":[{"x":{{{NoonX + 7200}}},"y":4,"data":{"deliveredUnits":4,"carbsInput":45}}""";

        var result = await SyncAsync(withMeal ? Lunch : NoMeals);

        result.CarbsLeftOut.Should().Be(leftOut);
        (await LiveAsync()).Select(row => row.Carbs).Should().BeEquivalentTo(stored);
    }

    /// <summary>The snack is stored by the first run, so the count must not say that it is missing.</summary>
    [Fact]
    public async Task Graph_carbs_an_earlier_run_stored_are_not_counted_as_left_out()
    {
        _otherSeries = $$$""",{"x":{{{NoonX + 3600}}},"yOrig":15}""";
        await SyncAsync(NoMeals);

        (await SyncAsync(Lunch)).CarbsLeftOut.Should().Be(0);

        (await LiveAsync()).Select(row => row.Carbs).Should().BeEquivalentTo([60.0, 15]);
    }

    /// <summary>A sync starts later than the bolus and still reads its point, which is some minutes off.</summary>
    [Fact]
    public async Task A_graph_point_whose_bolus_lies_before_the_window_is_not_stored()
    {
        _pointsAt = 5;

        (await SyncAsync(NoMeals, from: Noon.AddMinutes(35))).CarbsLeftOut.Should().Be(0);
        (await LiveAsync()).Should().BeEmpty("another window decides what is in the margin");

        await SyncAsync(NoMeals, from: Noon.AddMinutes(5));
        (await LiveAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_recorrection_moves_a_graph_row_that_the_run_leaves_out()
    {
        await StoreAsync(Row(GraphId(Noon), Noon));
        _otherSeries = $$$"""],"automaticBolus":[],"injectionBolus":[],"deliveredBolus":[{"x":{{{NoonX}}},"y":5,"data":{"deliveredUnits":5,"carbsInput":60}}""";

        _offset = 2;
        (await SyncAsync(NoMeals, recorrect: true)).Success.Should().BeTrue();

        (await LiveAsync()).Select(row => row.At).Should().Equal(Noon.AddHours(-2), Noon.AddHours(-2));
    }

    /// <remarks>Every bolus series is in the answer, which a change of an amount needs as proof.</remarks>
    private void WithBolusCarbs(int minute, int carbs, double units = 5) =>
        _otherSeries = $$$"""],"automaticBolus":[],"injectionBolus":[],"deliveredBolus":[{"x":{{{NoonX + (minute * 60)}}},"y":{{{units}}},"data":{"deliveredUnits":{{{units}}},"carbsInput":{{{carbs}}}}}""";

    /// <summary>The carbs of a bolus that changed keep their row and its first legacy id.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_and_the_carbs_of_a_bolus_whose_amount_changed_are_one_entry(bool mealStored)
    {
        WithBolusCarbs(10, 60, units: 5);
        await SyncAsync(histories: null, types: SyncDataType.Boluses);
        var first = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync();
        if (mealStored)
        {
            await StoreAsync(Row("glooko_v3meal_m1", Noon));
            await LinkFoodAsync(await _store.Context.CarbIntakes.AsNoTracking().SingleAsync(row => row.LegacyId == "glooko_v3meal_m1"));
        }

        foreach (var units in new[] { 4.0, 3, 5 })
        {
            WithBolusCarbs(10, 60, units);
            (await SyncAsync(Lunch, types: SyncDataType.Boluses)).Success.Should().BeTrue();

            var live = await _store.Context.CarbIntakes.AsNoTracking().Where(row => row.DeletedAt == null).ToListAsync();
            live.Should().ContainSingle().Which.Id.Should().Be(first.Id);
            (await _store.Context.Boluses.AsNoTracking().Where(row => row.DeletedAt == null).ToListAsync())
                .Should().ContainSingle().Which.Insulin.Should().Be(units);
        }

        if (mealStored)
            (await _store.Context.TreatmentFoods.AsNoTracking().SingleAsync()).CarbIntakeId.Should().Be(first.Id);
    }

    /// <summary>The graph point of the bolus carbs has no bolus near it in the incomplete answer.</summary>
    [Fact]
    public async Task A_graph_answer_without_its_boluses_stores_no_carbs_of_the_graph()
    {
        WithBolusCarbs(0, 60);
        await SyncAsync(NoMeals);
        (_otherSeries, _withoutBoluses) = ("", true);

        (await SyncAsync(NoMeals)).CarbsLeftOut.Should().Be(1);

        (await LiveAsync()).Should().ContainSingle();
    }

    /// <summary>A window reads boluses in its margin too, and publishes them.</summary>
    [Fact]
    public async Task A_bolus_in_the_margin_whose_amount_changed_is_stored_once()
    {
        WithBolusCarbs(0, 60, units: 5);
        await SyncAsync(NoMeals, types: SyncDataType.Boluses);

        WithBolusCarbs(0, 60, units: 4);
        await SyncAsync(NoMeals, from: Noon.AddMinutes(20), types: SyncDataType.Boluses);

        (await _store.Context.Boluses.AsNoTracking().Where(row => row.DeletedAt == null).ToListAsync())
            .Should().ContainSingle().Which.Insulin.Should().Be(4);
        (await LiveAsync()).Should().ContainSingle();
    }

    /// <summary>The person entered the lunch in the pump and logged it in the app.</summary>
    [Theory]
    [InlineData(10, 60, 1)]
    [InlineData(10, 55, 2)]
    [InlineData(16, 60, 2)]
    public async Task A_meal_with_the_grams_of_a_bolus_near_it_is_one_entry(int minute, int carbs, int entries)
    {
        WithBolusCarbs(minute, carbs);

        await SyncAsync(Lunch);
        await SyncAsync(Lunch);

        var live = await _store.Context.CarbIntakes.AsNoTracking().Where(row => row.DeletedAt == null).ToListAsync();
        live.Should().HaveCount(entries);
        live.Should().Contain(row => row.CorrelationId != null, "the carbs stay in the group of the bolus");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_bolus_takes_the_place_of_a_meal_or_graph_row_stored_beside_it_with_its_foods(bool graph)
    {
        WithBolusCarbs(10, 60);
        await SyncAsync(histories: null);
        await StoreAsync(Row(graph ? GraphId(Noon) : "glooko_v3meal_m1", Noon));
        await LinkFoodAsync(await _store.Context.CarbIntakes.AsNoTracking().SingleAsync(row => row.CorrelationId == null));

        await SyncAsync(Lunch);

        var bolus = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync(row => row.DeletedAt == null);
        bolus.CorrelationId.Should().NotBeNull();
        (await _store.Context.TreatmentFoods.AsNoTracking().SingleAsync()).CarbIntakeId.Should().Be(bolus.Id);
    }

    /// <summary>The app entry comes before the upload of the pump, and a later sync cannot read the meals.</summary>
    [Fact]
    public async Task A_bolus_that_comes_after_its_meal_takes_its_place_with_its_foods()
    {
        await SyncAsync(Lunch);
        await LinkFoodAsync(await _store.Context.CarbIntakes.AsNoTracking().SingleAsync());
        WithBolusCarbs(10, 60);

        await SyncAsync(Lunch);
        await SyncAsync(histories: null);
        await SyncAsync(Lunch.Replace("\"carbs\":60", "\"carbs\":55"));

        var live = await _store.Context.CarbIntakes.AsNoTracking().Where(row => row.DeletedAt == null).ToListAsync();
        var bolus = live.Should().ContainSingle(row => row.CorrelationId != null).Which;
        (await _store.Context.TreatmentFoods.AsNoTracking().SingleAsync()).CarbIntakeId.Should().Be(bolus.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_a_person_changed_or_deleted_stands_for_the_bolus_that_comes_after_it(bool deleted)
    {
        await SyncAsync(Lunch);
        if (deleted)
            await _store.Context.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(row => row.DeletedAt, Noon)
                .SetProperty(row => EF.Property<bool>(row, "DeletedByUser"), true));
        else
            await EditAsync("glooko_v3meal_m1");
        WithBolusCarbs(10, 60);

        await SyncAsync(Lunch);

        (await LiveAsync()).Select(row => row.Id).Should().Equal(deleted ? [] : ["glooko_v3meal_m1"]);
    }

    /// <summary>A long download is read in windows, and nothing reads the days at their borders again.</summary>
    [Theory]
    [InlineData(-10)]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(0)]
    public async Task Carbs_at_the_border_of_two_windows_of_one_sync_are_stored_once(int borderMinute)
    {
        WithBolusCarbs(5, 60);
        await SyncAsync(Lunch, from: Noon.AddMinutes(borderMinute).AddDays(-14));

        (await LiveAsync()).Should().ContainSingle().Which.At.Should().Be(Noon.AddMinutes(5));
    }

    /// <summary>The first meal is that of the bolus. A later window reads the bolus and only the second one.</summary>
    [Fact]
    public async Task A_second_meal_of_the_same_grams_stays_when_a_later_window_no_longer_reads_the_first()
    {
        WithBolusCarbs(5, 60);
        var meals = """{"histories":[""" + string.Join(',', new[] { "00", "14" }.Select(minute =>
            $$$"""{"type":"meals","guid":"m{{{minute}}}","item":{"guid":"m{{{minute}}}","timestamp":"2026-07-20T12:{{{minute}}}:00.000Z","carbs":60}}""")) + "]}";

        await SyncAsync(meals);
        await SyncAsync(meals, from: Noon.AddMinutes(32));

        (await LiveAsync()).Select(row => row.At).Should().BeEquivalentTo([Noon.AddMinutes(5), Noon.AddMinutes(14)]);
    }

    [Fact]
    public async Task A_meal_in_the_margin_does_not_keep_the_graph_carbs_of_the_window_out()
    {
        _otherSeries = $$$""",{"x":{{{NoonX + 7200}}},"yOrig":15}""";

        (await SyncAsync(Lunch, from: Noon.AddMinutes(20))).CarbsLeftOut.Should().Be(0);

        (await LiveAsync()).Should().ContainSingle().Which.Carbs.Should().Be(15);
    }

    [Fact]
    public async Task A_meal_whose_bolus_lies_before_the_window_is_not_stored_beside_it()
    {
        WithBolusCarbs(-10, 60);
        await SyncAsync(Lunch);
        _otherSeries = "";

        await SyncAsync(Lunch, from: Noon.AddMinutes(25));

        (await LiveAsync()).Should().ContainSingle().Which.At.Should().Be(Noon.AddMinutes(-10));
    }

    private Task<JobOutcome> RunJobAsync()
    {
        var provider = new ServiceCollection()
            .AddSingleton<ICarbIntakeRepository>(_store.CarbIntakes)
            .AddSingleton<ITreatmentPublisher>(_store.Publisher)
            .BuildServiceProvider();
        return new RetireGlookoGraphCarbsJob(NullLogger<RetireGlookoGraphCarbsJob>.Instance).RunAsync(
            new JobRun(new TenantContext(Guid.CreateVersion7(), "t", "T", true, IsDemo: false), null, 0, provider, DateTimeOffset.UnixEpoch),
            CancellationToken.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(5.75)]
    [InlineData(14)]
    [InlineData(-12)]
    public async Task The_job_removes_the_graph_copy_of_a_stored_meal_in_any_zone(double offset)
    {
        var stored = Noon.AddHours(-offset);
        await StoreAsync(Row(GraphId(Noon), stored), Row("glooko_v3meal_m1", stored));
        await LinkFoodAsync(await _store.Context.CarbIntakes.AsNoTracking().SingleAsync(row => row.LegacyId == GraphId(Noon)));

        (await RunJobAsync()).Should().Be(JobOutcome.Done);
        (await RunJobAsync()).Should().Be(JobOutcome.Done);

        (await LiveAsync()).Should().Equal(("glooko_v3meal_m1", stored, 60));
        await FoodsShouldBeOnTheMealAsync();
    }

    [Fact]
    public async Task The_job_knows_a_meal_without_a_guid_by_its_id_too()
    {
        var stored = Noon.AddHours(4);
        var meal = GlookoV4TreatmentMapper.MealCarbIntakeLegacyId(null, Noon, 60);
        await StoreAsync(Row(GraphId(Noon), stored), Row(meal, stored));

        await RunJobAsync();

        (await LiveAsync()).Should().Equal((meal, stored, 60));
    }

    /// <summary>The bolus at the time of a meal can have the same carbs. Its row is no copy of the meal.</summary>
    [Fact]
    public async Task The_job_leaves_carbs_that_are_no_graph_copy_of_a_meal()
    {
        CarbIntake[] rows =
        [
            Row("glooko_v3meal_m1", Noon), Row(Ids.Hashed("v3_carbs", Noon.Ticks, "carbs:60_insulin:5"), Noon),
            Row("glooko_v3meal_m2", Noon.AddHours(1), 30), Row(GraphId(Noon.AddHours(1), 20), Noon.AddHours(1), 20),
            Row(GraphId(Noon.AddHours(2)), Noon.AddHours(2)),
            Row(GraphId(Noon.AddHours(3), 15), Noon.AddHours(3), 15),
            Row(Ids.Hashed("food", Noon.AddHours(3).Ticks, "carbs:15"), Noon.AddHours(3), 15),
        ];
        await StoreAsync(rows);

        await RunJobAsync();

        (await LiveAsync()).Select(row => row.Id).Should().BeEquivalentTo(rows.Select(row => row.LegacyId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_job_leaves_a_pair_of_which_a_person_changed_one_row(bool meal)
    {
        await StoreAsync(Row(GraphId(Noon), Noon), Row("glooko_v3meal_m1", Noon));
        await EditAsync(meal ? "glooko_v3meal_m1" : GraphId(Noon));

        await RunJobAsync();

        (await LiveAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_job_leaves_the_rows_of_another_source()
    {
        CarbIntake[] rows = [Row(GraphId(Noon), Noon), Row("glooko_v3meal_m1", Noon)];
        foreach (var row in rows)
            row.DataSource = DataSources.NightscoutConnector;
        await StoreAsync(rows);

        await RunJobAsync();

        (await LiveAsync()).Should().HaveCount(2);
    }
}
