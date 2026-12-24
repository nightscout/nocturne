using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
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

    private static string Bolus(string amounts) => $$"""{ "id": "b1", "type": "bolus", "time": "{{Noon}}", {{amounts}} }""";

    private static string Food(double grams, string time = Noon, string id = "f1") =>
        $$"""{ "id": "{{id}}", "type": "food", "time": "{{time}}", "nutrition": { "carbohydrate": { "net": {{grams}}, "units": "grams" } } }""";

    private static string Wizard(string members, string time = Noon, string id = "w1") =>
        $$"""{ "id": "{{id}}", "type": "wizard", "time": "{{time}}", {{members}} }""";

    private async Task SyncAsync(string[] boluses, string[] carbs, params SyncDataType[] types)
    {
        var handler = new Handler(_queries, $"[{string.Join(',', boluses)}]", $"[{string.Join(',', carbs)}]");
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var service = new TidepoolConnectorService(
            new HttpClient(handler), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(handler), new ConnectorTokenCache(TimeProvider.System), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System),
            TimeProvider.System, _store);

        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = types.Length > 0 ? [.. types] : [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            new TidepoolConnectorConfiguration { Username = "user@example.com", Password = "secret" }, CancellationToken.None);
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    private IEnumerable<Bolus> Boluses => _store.Stored.Values.OfType<Bolus>();

    private IEnumerable<(string Id, double Carbs)> Carbs =>
        _store.Stored.Values.OfType<CarbIntake>().Select(c => (c.LegacyId!, c.Carbs)).OrderBy(c => c.Item1, StringComparer.Ordinal);

    [Theory]
    [InlineData("\"normal\": 2, \"expectedNormal\": 5", 2)]
    [InlineData("\"normal\": 0, \"expectedNormal\": 5", 0)]
    [InlineData("\"expectedNormal\": 5", 5)]
    public async Task ABolusStoppedAfterItWasRead_HasTheAmountThatWasGiven(string later, double insulin)
    {
        await SyncAsync([Bolus("\"normal\": 5")], []);
        await SyncAsync([Bolus(later)], []);

        Boluses.Should().ContainSingle().Which.Insulin.Should().Be(insulin);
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
    [InlineData("food", "2026-03-01T12:01:50Z", "tidepool_f1")]
    [InlineData("wizard", Noon, "tidepool_w1")]
    [InlineData("wizard", "2026-03-01T11:58:10Z", "tidepool_w1")]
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
    [InlineData(45, "2026-03-01T12:02:01Z")]
    [InlineData(10, "2026-03-01T12:01:00Z")]
    public async Task AFoodAtAnotherTimeOrOfAnotherAmount_IsAnotherOne(double grams, string time)
    {
        await SyncAsync([Bolus("\"normal\": 5")], [Food(grams, time), Wizard("\"bolus\": \"b1\", \"carbInput\": 45")]);

        Carbs.Should().Equal(("tidepool_f1", grams), ("tidepool_w1", 45));
    }

    [Fact]
    public async Task OneFoodRepeatsOneWizardOnly()
    {
        await SyncAsync(
            [],
            [
                Food(20, "2026-03-01T12:01:00Z"),
                Wizard("\"carbInput\": 20"),
                Wizard("\"carbInput\": 20", "2026-03-01T12:01:30Z", "w2"),
                Food(20, "2026-03-01T12:01:30Z", "f2"),
            ]);

        Carbs.Should().Equal(("tidepool_w1", 20), ("tidepool_w2", 20));
    }

    [Fact]
    public async Task OneFoodBetweenTwoWizards_RepeatsOneOfThem()
    {
        await SyncAsync(
            [],
            [
                Food(20, "2026-03-01T12:01:00Z"),
                Wizard("\"carbInput\": 20"),
                Wizard("\"carbInput\": 20", "2026-03-01T12:02:00Z", "w2"),
            ]);

        Carbs.Should().Equal(("tidepool_w1", 20), ("tidepool_w2", 20));
    }

    [Fact]
    public async Task EveryCarbOfABolus_IsInItsGroup()
    {
        await SyncAsync(
            [Bolus("\"normal\": 5")],
            [Food(10), Wizard("\"bolus\": \"b1\", \"carbInput\": 45", "2026-03-01T12:00:01Z")]);

        _store.Stored.Values.OfType<CarbIntake>().Select(c => c.CorrelationId)
            .Should().HaveCount(2).And.AllBeEquivalentTo(Boluses.Single().CorrelationId!.Value);
    }

    [Fact]
    public async Task ABolusOfWhichNothingWasGiven_GroupsNoCarbs()
    {
        await SyncAsync([Bolus("\"normal\": 0, \"expectedNormal\": 5")], [Food(40)]);

        _store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Which.CorrelationId.Should().BeNull();
    }

    private sealed class Handler(List<string> queries, string boluses, string carbs) : HttpMessageHandler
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
            return Task.FromResult(Json(query.Contains("type=bolus", StringComparison.Ordinal) ? boluses : carbs));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
