using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

/// <summary>
/// What is stored after several reads, each of which can answer otherwise. The records are at 12:00 unless a test
/// says when.
/// </summary>
public class TidepoolStoredTreatmentTests
{
    private const string Noon = "2026-03-01T12:00:00Z";

    private readonly StoringConnectorPublisher _store = new();
    private readonly List<string> _queries = [];
    private string? _refused;
    private SyncResult _last = null!;
    private DateTime _from = new(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc);
    private DateTime _to = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

    private static string Bolus(string amounts) => $$"""{ "id": "b1", "type": "bolus", "time": "{{Noon}}", {{amounts}} }""";

    private static string Food(double grams, string time = Noon, string id = "f1") =>
        $$"""{ "id": "{{id}}", "type": "food", "time": "{{time}}", "nutrition": { "carbohydrate": { "net": {{grams}}, "units": "grams" } } }""";

    private static string Wizard(string members, string time = Noon, string id = "w1") =>
        $$"""{ "id": "{{id}}", "type": "wizard", "time": "{{time}}", {{members}} }""";

    private async Task SyncAsync(string[] boluses, string[] carbs, params SyncDataType[] types)
    {
        var handler = new Handler(_queries, $"[{string.Join(',', boluses)}]", $"[{string.Join(',', carbs)}]", _refused);
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var service = new TidepoolConnectorService(
            new HttpClient(handler), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(handler), new ConnectorTokenCache(TimeProvider.System), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System),
            TimeProvider.System, _store);

        var result = _last = await service.SyncDataAsync(
            new SyncRequest { From = _from, To = _to, DataTypes = types.Length > 0 ? [.. types] : [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            new TidepoolConnectorConfiguration { Username = "user@example.com", Password = "secret" }, CancellationToken.None);
        result.Success.Should().Be(_refused is null, string.Join("; ", result.Errors));
    }

    private IEnumerable<Bolus> Boluses => _store.Stored.Values.OfType<Bolus>();

    private IEnumerable<(string Id, double Carbs)> Carbs =>
        _store.Stored.Values.OfType<CarbIntake>().Select(c => (c.LegacyId!, c.Carbs)).OrderBy(c => c.Item1, StringComparer.Ordinal);

    [Theory]
    [InlineData("\"normal\": 2, \"expectedNormal\": 5", 2)]
    [InlineData("\"expectedNormal\": 5", 5)]
    public async Task ABolusStoppedAfterItWasRead_HasTheAmountThatWasGiven(string later, double insulin)
    {
        await SyncAsync([Bolus("\"normal\": 5")], []);
        await SyncAsync([Bolus(later)], []);

        Boluses.Should().ContainSingle().Which.Insulin.Should().Be(insulin);
    }

    [Theory]
    [InlineData("\"expectedNormal\": 5")]
    [InlineData("\"normal\": -1")]
    public async Task ABolusWithNoAmountStandsUntilASyncReadsOne(string amounts)
    {
        await SyncAsync([Bolus(amounts)], []);

        _last.DosesUnreadable.Should().Be(1);
        Boluses.Should().BeEmpty();
        var standing = _store.Unread.Standing.Values.Should().ContainSingle().Subject;
        (standing.Kind, standing.Key, standing.At).Should().Be(
            (UnreadRecordKind.Insulin, "bolus:b1", new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc)));

        await SyncAsync([Bolus("\"normal\": 0")], [], SyncDataType.CarbIntake);
        _store.Unread.Standing.Should().ContainSingle("a sync without boluses reads none");

        await SyncAsync([Bolus("\"normal\": 0")], []);
        _last.DosesUnreadable.Should().Be(0);
        _store.Unread.Standing.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"normal\": 2", 1)]
    [InlineData("\"extended\": 2", 1)]
    [InlineData("\"normal\": 0", 0)]
    public async Task ABolusWithNoTimeIsReportedWhenItGaveInsulin(string amounts, int reported)
    {
        await SyncAsync([$$"""{ "id": "b1", "type": "bolus", {{amounts}} }"""], []);

        _last.DosesUnreadable.Should().Be(reported);
        Boluses.Should().BeEmpty();
    }

    [Fact]
    public async Task ABolusWithoutAnIdOfWhichNothingWasGiven_RemovesNoOther()
    {
        await SyncAsync(["""{ "time": "2026-03-01T12:00:00Z", "normal": 5 }"""], []);
        await SyncAsync(["""{ "time": "2026-03-01T13:00:00Z", "normal": 0, "expectedNormal": 2 }"""], []);

        Boluses.Should().ContainSingle().Which.Insulin.Should().Be(5);
    }

    [Theory]
    [InlineData(nameof(CarbIntake.Carbs), 10)]
    [InlineData(nameof(CarbIntake.AbsorptionTime), 55)]
    public async Task AFoodRemovedFromTidepool_CoversAnotherAmountOnlyWhenAPersonChangedItsCarbs(string edited, double total)
    {
        await SyncAsync([], [Food(10)]);
        _store.Stored.Values.OfType<CarbIntake>().Single().EditedFields = [edited];
        await SyncAsync([], [Wizard("\"carbInput\": 45")]);

        Carbs.Sum(row => row.Carbs).Should().Be(total);
    }

    [Theory]
    [InlineData(55)]
    [InlineData(0)]
    public async Task AFoodEditedAfterItWasRead_HasItsNewCarbs(double grams)
    {
        await SyncAsync([], [Food(40)]);
        await SyncAsync([], [Food(grams)]);

        Carbs.Should().Equal(("tidepool_f1", grams));
    }

    [Fact]
    public async Task ARecordOfNothing_IsNotStored()
    {
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], [Food(0), Wizard("\"bolus\": \"b1\", \"carbInput\": 0")]);

        _store.StoredCount.Should().Be(0);
    }

    [Theory]
    [InlineData("\"bolus\": \"b1\"", "2026-03-01T12:00:01Z")]
    [InlineData("\"bolus\": \"b1\", \"carbUnits\": \"grams\"", Noon)]
    [InlineData("\"bolus\": { \"id\": \"b1\", \"normal\": 5 }", Noon)]
    public async Task TheCarbsOfTheBolusCalculator_AreStoredInTheGroupOfItsBolus(string members, string time)
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard($"{members}, \"carbInput\": 45", time)]);

        var bolus = Boluses.Should().ContainSingle().Subject;
        bolus.Insulin.Should().Be(5);
        var carbs = _store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Subject;
        (carbs.LegacyId, carbs.Carbs).Should().Be(("tidepool_w1", 45));
        carbs.CorrelationId.Should().NotBeNull().And.Be(bolus.CorrelationId);
        _queries.Should().Contain(query => query.Contains("type=food,wizard"));
    }

    [Fact]
    public async Task TheBolusAWizardNames_IsItsOwn_AlsoWhenAnotherIsAtItsTime()
    {
        const string other = """{ "id": "b2", "time": "2026-03-01T12:00:01Z", "normal": 9 }""";
        await SyncAsync([Bolus("\"normal\": 5"), other], [Wizard("\"bolus\": \"b1\", \"carbInput\": 45", "2026-03-01T12:00:01Z")]);

        Boluses.Single(b => b.LegacyId == "tidepool_b1").CorrelationId.Should().NotBeNull();
        Boluses.Single(b => b.LegacyId == "tidepool_b2").CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task CarbsInExchanges_AreNotTakenForGrams()
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard("\"bolus\": \"b1\", \"carbInput\": 3, \"carbUnits\": \"exchanges\"")]);

        Carbs.Should().BeEmpty();
        Boluses.Should().ContainSingle();
        _last.CarbsInExchanges.Should().Be(1);
    }

    [Fact]
    public async Task WithCarbsOff_ThoseOfTheCalculatorAreNotStored()
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard("\"bolus\": \"b1\", \"carbInput\": 45")], SyncDataType.Boluses);

        Carbs.Should().BeEmpty();
    }

    /// <summary>The food is stored first, the wizard is, or both are read at once.</summary>
    [Theory]
    [InlineData("food", Noon, "tidepool_f1")]
    [InlineData("food", "2026-03-01T12:04:50Z", "tidepool_f1")]
    [InlineData("wizard", Noon, "tidepool_w1")]
    [InlineData("wizard", "2026-03-01T11:55:10Z", "tidepool_w1")]
    [InlineData(null, Noon, "tidepool_w1")]
    public async Task AMealGivenAsAFoodAndByTheCalculator_CountsOnce(string? first, string foodTime, string stored)
    {
        var food = Food(45, foodTime);
        var wizard = Wizard("\"bolus\": \"b1\", \"carbInput\": 45");
        string[] boluses = [Bolus("\"normal\": 5")];
        if (first is not null)
            await SyncAsync(boluses, [first == "food" ? food : wizard]);
        await SyncAsync(boluses, [food, wizard]);
        await SyncAsync(boluses, [wizard, food]);

        Carbs.Should().Equal((stored, 45));
        _store.Stored.Values.OfType<CarbIntake>().Single().CorrelationId.Should().Be(Boluses.Single().CorrelationId).And.NotBeNull();
    }

    [Theory]
    [InlineData(45, "2026-03-01T12:05:01Z")]
    [InlineData(50, "2026-03-01T12:03:00Z")]
    [InlineData(50, Noon)]
    public async Task AFoodLaterOrOfAnotherAmount_IsAnotherOne(double grams, string time)
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Food(grams, time), Wizard("\"bolus\": \"b1\", \"carbInput\": 45")]);

        Carbs.Should().Equal(("tidepool_f1", grams), ("tidepool_w1", 45));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ABolusStoppedBeforeAnyWasGiven_IsRemoved_UnlessAPersonEditedIt(bool edited, int left)
    {
        await SyncAsync([Bolus("\"normal\": 5")], []);
        if (edited)
            Boluses.Single().EditedFields = [nameof(Nocturne.Core.Models.V4.Bolus.Insulin)];
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], []);

        Boluses.Should().HaveCount(left);
    }

    /// <summary>The bolus is stored under the time of the wizard too, and is no food.</summary>
    [Theory]
    [InlineData("2026-03-01T12:01:00Z", 45)]
    [InlineData("2026-03-01T12:05:01Z", 90)]
    public async Task AFoodRemovedFromTidepoolAfterItWasMatched_StillCountsOnce(string foodTime, double total)
    {
        string[] boluses = [Bolus("\"normal\": 5")];
        var wizard = Wizard("\"bolus\": \"b1\", \"carbInput\": 45");
        await SyncAsync(boluses, [Food(45, foodTime)]);
        await SyncAsync(boluses, [Food(45, foodTime), wizard]);
        await SyncAsync(boluses, [wizard]);

        Carbs.Sum(row => row.Carbs).Should().Be(total);
    }

    [Fact]
    public async Task AFoodRemovedFromTidepoolAndEnteredAgain_CountsOnce()
    {
        var wizard = Wizard("\"carbInput\": 45");
        await SyncAsync([], [Food(45)]);
        await SyncAsync([], [Food(45), wizard]);
        await SyncAsync([], [Food(45, id: "f2"), wizard]);

        Carbs.Should().Equal(("tidepool_w1", 45));
    }

    /// <summary>The first wizard takes the earlier food, so that the other is left for the second.</summary>
    [Fact]
    public async Task EachWizardIsRepeatedByAFoodOfItsOwn()
    {
        await SyncAsync(
            [],
            [
                Food(20, "2026-03-01T12:04:00Z", "f2"),
                Food(20, "2026-03-01T11:56:00Z"),
                Wizard("\"carbInput\": 20", "2026-03-01T12:08:00Z", "w2"),
                Wizard("\"carbInput\": 20"),
            ]);

        Carbs.Sum(row => row.Carbs).Should().Be(40);
    }

    [Fact]
    public async Task RecordsWithoutAnId_AreNotTakenForOneMeal()
    {
        await SyncAsync([], [Food(45, id: ""), Wizard("\"carbInput\": 45", id: "")]);

        Carbs.Should().ContainSingle().Which.Carbs.Should().Be(45);
    }

    /// <summary>One read holds the food alone and the other the wizard, on either side of an end of the range.</summary>
    [Theory]
    [InlineData("2026-03-01T11:59:30Z", Noon, true)]
    [InlineData("2026-03-01T11:59:30Z", Noon, false)]
    [InlineData(Noon, "2026-03-01T11:59:30Z", true)]
    [InlineData(Noon, "2026-03-01T11:59:30Z", false)]
    public async Task AMealOnBothSidesOfAnEndOfTheRange_CountsOnce(string foodTime, string wizardTime, bool start)
    {
        var edge = new DateTime(2026, 3, 1, 11, 59, 45, DateTimeKind.Utc);
        string[] carbs = [Food(45, foodTime), Wizard("\"carbInput\": 45", wizardTime), Food(7, "2026-03-01T11:50:30Z", "f0")];
        await SyncAsync([], [Food(45, foodTime)]);

        _from = start ? edge : edge.AddHours(-1);
        _to = start ? edge.AddHours(1) : edge;
        await SyncAsync([], carbs);

        Carbs.Should().Equal(start ? [("tidepool_f1", 45)] : [("tidepool_f0", 7), ("tidepool_f1", 45)]);
    }

    [Fact]
    public async Task EveryCarbOfABolus_IsInItsGroup()
    {
        await SyncAsync(
            [Bolus("\"normal\": 5")],
            [Food(10), Wizard("\"bolus\": \"b1\", \"carbInput\": 45", "2026-03-01T12:02:01Z")]);

        _store.Stored.Values.OfType<CarbIntake>().Select(c => c.CorrelationId)
            .Should().HaveCount(2).And.AllBeEquivalentTo(Boluses.Single().CorrelationId!.Value);
    }

    [Fact]
    public async Task ABolusOfWhichNothingWasGiven_GroupsNoCarbs()
    {
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], [Food(40)]);

        _store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Which.CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task WhenTheReadPastAnEndFails_NoCarbsAreStored_AndTheRunFails()
    {
        _from = new DateTime(2026, 3, 1, 11, 59, 0, DateTimeKind.Utc);
        _refused = "startDate=2026-03-01T11:44";
        await SyncAsync([Bolus("\"normal\": 5")], [Wizard("\"carbInput\": 45")]);

        Carbs.Should().BeEmpty();
        Boluses.Should().ContainSingle();
    }

    private sealed class Handler(List<string> queries, string boluses, string carbs, string? refused) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/auth/login")
            {
                var login = Json("""{"userid":"user-1"}""");
                login.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
                return Task.FromResult(login);
            }

            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            lock (queries)
                queries.Add(query);
            if (refused is not null && query.Contains(refused, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(Json(Within(query, query.Contains("type=bolus", StringComparison.Ordinal) ? boluses : carbs)));
        }

        private static string Within(string query, string records)
        {
            var bounds = query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => part[1]);
            DateTimeOffset? Bound(string name) => bounds.TryGetValue(name, out var at) ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture) : null;
            return new JsonArray([.. JsonNode.Parse(records)!.AsArray()
                .Where(record => (DateTimeOffset?)record!["time"] is var at && !(at < Bound("startDate")) && !(at > Bound("endDate")))
                .Select(record => record!.DeepClone())]).ToJsonString();
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
