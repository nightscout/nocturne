using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// What treatment write-back keeps of each treatment it sends: the fingerprint of each document it went as, which
/// the pull of that document will compare, and for an edit the upstream copy it replaces, kept before the request
/// and not marked accepted until upstream accepts it.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentWriteBackSentRecordTests
{
    private const string At = "2026-09-30T10:00:00.000Z";
    private const string Key = "6a1f00000000000000000001";
    private static readonly Guid RecordId = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");

    private readonly List<WriteBackSentRecord> _recorded = [];

    /// <summary>Each record added as being sent, and how many requests upstream had been sent before it.</summary>
    private readonly List<(WriteBackSentRecord Record, int RequestsBefore)> _sending = [];

    private int _requests;

    private NightscoutTreatmentWriteBackSink Sink(
        HttpMessageHandler upstream, string? pulledCopy = null, Action<Mock<IWriteBackSentRecords>>? configure = null)
    {
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new NightscoutConnectorConfiguration
        {
            Url = "https://nightscout.example.com",
            ApiSecret = "test-secret-12345",
            WriteBackEnabled = true,
            WriteBackBatchSize = 50,
        });
        var records = SentRecords.Of<IWriteBackSentRecords>();
        records.Setup(r => r.RecordSentAsync(It.IsAny<IReadOnlyList<WriteBackSentRecord>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<WriteBackSentRecord> sent, CancellationToken _) => _recorded.AddRange(sent))
            .Returns(Task.CompletedTask);
        records.Setup(r => r.RecordSendingAsync(It.IsAny<IReadOnlyList<WriteBackSentRecord>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<WriteBackSentRecord> sending, CancellationToken _) =>
                _sending.AddRange(sending.Select(r => (r, _requests))))
            .Returns(Task.CompletedTask);
        records.Setup(r => r.GetHeldCopyKeyAsync(RecordId, It.IsAny<CancellationToken>())).ReturnsAsync(pulledCopy);
        configure?.Invoke(records);
        return new NightscoutTreatmentWriteBackSink(
            new HttpClient(new Counting(this) { InnerHandler = upstream }), loader.Object, new NightscoutCircuitBreaker(TimeProvider.System), Mock.Of<ITenantAccessor>(), records.Object,
            NullLogger<NightscoutTreatmentWriteBackSink>.Instance);
    }

    private static Treatment Meal(double? preBolus) => new()
    {
        Id = RecordId.ToString(),
        LegacyId = Key,
        RecordId = RecordId,
        EventType = "Meal Bolus",
        CreatedAt = At,
        Insulin = 2,
        Carbs = 30,
        PreBolus = preBolus,
        Notes = "lunch",
        DataSource = "careportal",
    };

    private static string FingerprintOf(JsonObject served) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Treatment>(served.ToJsonString(), UpstreamIdentityJson.ReadOptions)!);

    [Fact]
    public async Task ATreatmentUpstreamAccepted_KeepsTheFingerprintOfTheDocumentItHolds()
    {
        var upstream = new PreBolusSplittingNightscout();

        await Sink(upstream).OnCreatedAsync([Meal(preBolus: null)]);

        _recorded.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new WriteBackSentRecord(Key, RecordId, [FingerprintOf(upstream.Documents.Single())]));
    }

    /// <summary>
    /// Another app's document of the carbs keeps them. One that only stayed after its app took it back is removed by this
    /// write, so its carbs go with the meal.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarbsAnotherDocumentHolds_CountOnce(bool stayed)
    {
        const string held = "6a1f00000000000000000002";
        var upstream = new PreBolusSplittingNightscout();
        upstream.Post(JsonNode.Parse($$"""[{"_id":"{{held}}","eventType":"Carb Correction","created_at":"2026-09-30T10:00:07.000Z","carbs":30}]""")!.AsArray());
        var meal = Meal(preBolus: null);
        var carbs = Guid.NewGuid();
        meal.CarbsRecordId = carbs;

        await Sink(upstream, configure: records =>
        {
            records.Setup(r => r.GetHeldCopyKeyAsync(carbs, It.IsAny<CancellationToken>())).ReturnsAsync(held);
            if (stayed)
                records.Setup(r => r.GetStayedDocumentsAsync(It.Is<IReadOnlyCollection<Guid>>(rows => rows.Contains(carbs)), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<SentDocument>> { [carbs] = [new SentDocument(held, IsNocturnes: false)] });
        }).OnUpdatedAsync(meal);

        upstream.Documents.Should().HaveCount(stayed ? 1 : 2);
        upstream.Documents.Sum(d => (double?)d["carbs"] ?? 0).Should().Be(30);
        upstream.Documents.Sum(d => (double?)d["insulin"] ?? 0).Should().Be(2);
    }

    private const string OthersKey = "6a1f00000000000000000002";

    private static PreBolusSplittingNightscout HoldingOthers(string fields)
    {
        var upstream = new PreBolusSplittingNightscout();
        upstream.Post(JsonNode.Parse($$"""[{"_id":"{{OthersKey}}","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:07.000Z",{{fields}}}]""")!.AsArray());
        return upstream;
    }

    private static void HasACopy(Mock<IWriteBackSentRecords> records) =>
        records.Setup(r => r.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { RecordId });

    /// <summary>What the document holds of a new meal of 2 U, 30 g and a note, and what goes with it.</summary>
    [Theory]
    [InlineData("\"insulin\":2,\"carbs\":30,\"notes\":\"theirs\"", 0, 2, 30)]
    [InlineData("\"insulin\":2.05,\"carbs\":31,\"notes\":\"theirs\"", 0, 2.05, 31)]
    [InlineData("\"insulin\":2,\"carbs\":30", 1, 2, 30)]
    [InlineData("\"insulin\":2", 1, 2, 30)]
    [InlineData("\"insulin\":1,\"notes\":\"theirs\"", 1, 3, 30)]
    public async Task ANewMealBesideAPulledCopy_BringsWhatItsDocumentLacks(string there, int sends, double insulin, double carbs)
    {
        var upstream = HoldingOthers(there);

        await Sink(upstream, pulledCopy: OthersKey, configure: HasACopy).OnCreatedAsync([Meal(preBolus: null)]);

        _recorded.Should().HaveCount(sends);
        upstream.Documents.Sum(d => (double?)d["insulin"] ?? 0).Should().Be(insulin);
        upstream.Documents.Sum(d => (double?)d["carbs"] ?? 0).Should().Be(carbs);
    }

    /// <summary>The bolus is a copy of the document's, and the carbs are others of the same amount, unless the row is the document's own.</summary>
    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 30)]
    public async Task EqualCarbsThatAreNoCopy_GoBesideTheDocumentOfTheBolus(bool isTheDocumentsOwn, double carbs)
    {
        var upstream = HoldingOthers("\"insulin\":2,\"carbs\":30,\"notes\":\"theirs\"");
        var meal = Meal(preBolus: null);
        var row = Guid.NewGuid();
        meal.CarbsRecordId = row;

        await Sink(upstream, pulledCopy: OthersKey, configure: records =>
        {
            HasACopy(records);
            if (isTheDocumentsOwn)
                records.Setup(r => r.GetLiveRowsUnderAsync(OthersKey, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Dictionary<Guid, Type> { [row] = typeof(Nocturne.Core.Models.V4.CarbIntake) });
        }).OnCreatedAsync([meal]);

        upstream.Documents.Sum(d => (double?)d["carbs"] ?? 0).Should().Be(carbs);
        upstream.Documents.Sum(d => (double?)d["insulin"] ?? 0).Should().Be(2);
    }

    /// <summary>
    /// The meal has a document of its own beside the other app's, which takes the edit. Its own goes, unless it can hold
    /// carbs of the meal that the edit does not have.
    /// </summary>
    [Theory]
    [InlineData(true, "none", false)]
    [InlineData(true, "without a document", true)]
    [InlineData(true, "in a document of their own", false)]
    [InlineData(true, "under the id of the meal", true)]
    [InlineData(false, "none", true)]
    public async Task AnEditOntoAnothersDocument_TakesThePlaceOfTheMealsOwn(bool isInItsDocument, string otherCarbs, bool stays)
    {
        var upstream = HoldingOthers("\"insulin\":2");
        upstream.Post(JsonNode.Parse($$"""[{"_id":"{{Key}}","identifier":"{{Key}}","eventType":"Correction Bolus","created_at":"{{At}}","insulin":2}]""")!.AsArray());
        var bolus = Meal(preBolus: null);
        (bolus.Carbs, bolus.Insulin, bolus.EventType) = (null, 3, "Correction Bolus");
        var others = Guid.NewGuid();
        HashSet<Guid> inTheirDocument = [.. isInItsDocument ? [RecordId] : Array.Empty<Guid>(), .. otherCarbs is "in a document of their own" or "under the id of the meal" ? [others] : Array.Empty<Guid>()];

        await Sink(upstream, pulledCopy: OthersKey, configure: records =>
        {
            records.Setup(r => r.GetLiveRowsUnderAsync(OthersKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, Type> { [Guid.NewGuid()] = typeof(Nocturne.Core.Models.V4.Bolus) });
            records.Setup(r => r.GetRowsInTheirDocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<Guid> rows, CancellationToken _) => rows.Where(inTheirDocument.Contains).ToHashSet());
            if (otherCarbs != "none")
                records.Setup(r => r.GetCarbsOfMealAsync(RecordId, It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid> { others });
            records.Setup(r => r.GetLegacyIdAsync(others, It.IsAny<CancellationToken>()))
                .ReturnsAsync(otherCarbs == "under the id of the meal" ? Key : null);
        }).OnUpdatedAsync(bolus);

        upstream.Documents.Select(d => (double?)d["insulin"]).Should().BeEquivalentTo(stays ? new double?[] { 3, 2 } : [3]);
    }

    /// <summary>The bolus of the upload is in no document of its id, so the carbs are no meal there.</summary>
    [Theory]
    [InlineData(false, false, "Carb Correction")]
    [InlineData(true, false, "Temp Basal")]
    [InlineData(false, true, "Snack Bolus")]
    public async Task CarbsWithoutTheirBolus_GoAsWhatTheirDocumentIs(bool withTempBasal, bool isAnothers, string eventType)
    {
        var upstream = new PreBolusSplittingNightscout();
        if (isAnothers)
            upstream.Post(JsonNode.Parse($$"""[{"_id":"{{OthersKey}}","eventType":"Snack Bolus","created_at":"{{At}}","carbs":24}]""")!.AsArray());
        var carbs = Meal(preBolus: null);
        (carbs.Insulin, carbs.IsHalfOfItsId, carbs.CarriedRows, carbs.HasDoseBeside) = (null, true, [RecordId], withTempBasal);
        if (withTempBasal)
            carbs.EventType = "Temp Basal";

        await Sink(upstream, pulledCopy: isAnothers ? OthersKey : null, configure: records =>
            records.Setup(r => r.GetLiveRowsUnderAsync(OthersKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, Type> { [Guid.NewGuid()] = typeof(Nocturne.Core.Models.V4.CarbIntake) })).OnUpdatedAsync(carbs);

        ((string?)upstream.Documents.Should().ContainSingle().Subject["eventType"]).Should().Be(eventType);
    }

    /// <summary>The carbs go onto another app's document, and a bolus under their id can be in their own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditOfCarbsOntoAnothersDocument_LeavesTheirOwnToABolusUnderTheirId(bool hasABolus)
    {
        var upstream = HoldingOthers("\"carbs\":24");
        upstream.Post(JsonNode.Parse($$"""[{"_id":"{{Key}}","identifier":"{{Key}}","eventType":"Snack Bolus","created_at":"{{At}}","insulin":2,"carbs":24}]""")!.AsArray());
        var carbs = Meal(preBolus: null);
        (carbs.Insulin, carbs.Carbs, carbs.EventType) = (null, 40, "Carb Correction");

        await Sink(upstream, pulledCopy: OthersKey, configure: records =>
        {
            records.Setup(r => r.GetLiveRowsUnderAsync(OthersKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, Type> { [Guid.NewGuid()] = typeof(Nocturne.Core.Models.V4.CarbIntake) });
            records.Setup(r => r.GetLiveRowsUnderAsync(Key, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, Type> { [RecordId] = typeof(Nocturne.Core.Models.V4.CarbIntake), [Guid.NewGuid()] = hasABolus ? typeof(Nocturne.Core.Models.V4.Bolus) : typeof(Nocturne.Core.Models.V4.Note) });
            records.Setup(r => r.GetRowsInTheirDocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<Guid> { RecordId });
        }).OnUpdatedAsync(carbs);

        upstream.Documents.Should().HaveCount(hasABolus ? 2 : 1);
    }

    /// <summary>
    /// A third document holds the carbs of a meal that has a document of its own, which goes only when what it held of
    /// them is known to be elsewhere.
    /// </summary>
    [Theory]
    [InlineData(true, 3, 24)]
    [InlineData(false, 5, 48)]
    public async Task AMealWhoseCarbsAThirdDocumentHolds_LosesNoneOfThemWithItsOwn(bool canBeRead, double insulin, double carbsThere)
    {
        const string carbsKey = "6a1f00000000000000000003";
        var upstream = HoldingOthers("\"insulin\":2");
        upstream.Post(JsonNode.Parse($$"""
            [{"_id":"{{carbsKey}}","eventType":"Carb Correction","created_at":"2026-09-30T10:00:03.000Z","carbs":24},
             {"_id":"{{Key}}","identifier":"{{Key}}","eventType":"Meal Bolus","created_at":"{{At}}","insulin":2,"carbs":24,"fat":10}]
            """)!.AsArray());
        var meal = Meal(preBolus: null);
        var row = Guid.NewGuid();
        (meal.Insulin, meal.Carbs, meal.Fat, meal.CarbsRecordId) = (3, 24, 10, row);

        await Sink(canBeRead ? upstream : new FailingReadsOf(carbsKey) { InnerHandler = upstream }, pulledCopy: OthersKey, configure: records =>
        {
            records.Setup(r => r.GetHeldCopyKeyAsync(row, It.IsAny<CancellationToken>())).ReturnsAsync(carbsKey);
            records.Setup(r => r.GetLiveRowsUnderAsync(OthersKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, Type> { [Guid.NewGuid()] = typeof(Nocturne.Core.Models.V4.Bolus) });
            records.Setup(r => r.GetRowsInTheirDocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<Guid> { RecordId });
            records.Setup(r => r.GetCarbsOfMealAsync(RecordId, It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid> { row });
        }).OnUpdatedAsync(meal);

        upstream.Documents.Sum(d => (double?)d["insulin"] ?? 0).Should().Be(insulin);
        upstream.Documents.Sum(d => (double?)d["carbs"] ?? 0).Should().Be(carbsThere);
        upstream.Documents.Sum(d => (double?)d["fat"] ?? 0).Should().Be(10);
    }

    /// <summary>Nightscout answers no read of that document, so nothing says that it holds the meal.</summary>
    [Fact]
    public async Task ANewMealWhoseDocumentCannotBeRead_IsSent()
    {
        var upstream = HoldingOthers("\"insulin\":2,\"carbs\":30");

        await Sink(new FailingReadsOf(OthersKey) { InnerHandler = upstream }, pulledCopy: OthersKey, configure: HasACopy)
            .OnCreatedAsync([Meal(preBolus: null)]);

        upstream.Documents.Should().HaveCount(2);
        _recorded.Should().ContainSingle().Which.LegacyId.Should().Be(Key);
    }

    /// <summary>The carbs have a copy that upstream does not hold, or not as many.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(OthersKey)]
    public async Task NewCarbsNoDocumentHolds_AreSent(string? pulledCopy)
    {
        var upstream = HoldingOthers("\"carbs\":12");
        var carbs = Meal(preBolus: null);
        (carbs.Insulin, carbs.EventType) = (null, "Carb Correction");

        await Sink(upstream, pulledCopy, HasACopy).OnCreatedAsync([carbs]);

        upstream.Documents.Sum(d => (double?)d["carbs"] ?? 0).Should().Be(42);
    }

    /// <summary>A dose without a copy beside one whose document cannot be read, often enough to open the breaker.</summary>
    [Fact]
    public async Task DosesWithoutACopy_AreSentBeforeTheLookups()
    {
        var upstream = HoldingOthers("\"insulin\":2,\"carbs\":30");
        var other = Meal(preBolus: null);
        (other.RecordId, other.LegacyId, other.CreatedAt) = (Guid.NewGuid(), "6a1f00000000000000000003", "2026-09-30T12:00:00.000Z");

        await Sink(new FailingReadsOf(OthersKey) { InnerHandler = upstream }, OthersKey, HasACopy)
            .OnCreatedAsync([.. Enumerable.Repeat(0, 6).Select(_ => Meal(preBolus: null)), other]);

        upstream.Documents.Should().Contain(d => (string?)d["_id"] == other.LegacyId || (string?)d["identifier"] == other.LegacyId);
    }

    private sealed class FailingReadsOf(string key) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains(key)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))
                : base.SendAsync(request, cancellationToken);
    }

    [Fact]
    public async Task AMealSentAsItsBolusAndItsCarbs_KeepsBothDocumentsFingerprints()
    {
        var upstream = new PreBolusSplittingNightscout();

        await Sink(upstream).OnUpdatedAsync(Meal(preBolus: 15));

        var bolus = upstream.Documents.Single(d => d["insulin"] is not null);
        var carbs = upstream.Documents.Single(d => d["carbs"] is not null);
        _recorded.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new WriteBackSentRecord(Key, RecordId,
                [KeptFieldsFingerprint.Without(FingerprintOf(bolus)), KeptFieldsFingerprint.Without(FingerprintOf(carbs))]),
            o => o.WithStrictOrdering());
        FingerprintOf(bolus).Should().NotBe(FingerprintOf(carbs));
    }

    /// <summary>One half of a meal is told apart from the other by its row, not by the id they share.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASend_IsKeptOnTheRowsItCarried(bool half)
    {
        var upstream = new PreBolusSplittingNightscout();
        var sent = Meal(preBolus: null);
        sent.CarriedRows = [RecordId];
        sent.IsHalfOfItsId = half;

        await Sink(upstream).OnCreatedAsync([sent]);

        var held = FingerprintOf(upstream.Documents.Single());
        _recorded.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new WriteBackSentRecord(half ? null : Key, RecordId, half ? [held, WriteBackFingerprint.UnsentHalf] : [held]) { Rows = [RecordId] });
    }

    /// <summary>An edit of a record that keeps no fields takes those of the document it replaces, which its stamp cannot name.</summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task AStampNamesTheKeptFields_WhereTheDocumentIsSentAsItIs(bool edit, bool keeps, bool named)
    {
        var upstream = new PreBolusSplittingNightscout();
        var meal = Meal(preBolus: null);
        meal.KeepsUploadedRest = keeps;
        meal.AdditionalProperties = new() { ["madeUp"] = 1 };

        await (edit ? Sink(upstream).OnUpdatedAsync(meal) : Sink(upstream).OnCreatedAsync([meal]));

        var held = FingerprintOf(upstream.Documents.Single());
        _recorded.Should().ContainSingle().Which.Documents.Should().Equal(named ? held : KeptFieldsFingerprint.Without(held));
    }

    [Fact]
    public async Task ASendUpstreamRefused_KeepsNothing()
    {
        await Sink(new Refusing()).OnCreatedAsync([Meal(preBolus: null)]);

        _recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEdit_IsAddedAsBeingSentBeforeAnythingGoesUpstream_AsTheDocumentsItIsSentAs()
    {
        var upstream = new PreBolusSplittingNightscout();

        await Sink(upstream).OnUpdatedAsync(Meal(preBolus: 15));

        _sending.Should().ContainSingle().Which.RequestsBefore.Should().Be(0);
        _sending.Single().Record.Should().BeEquivalentTo(_recorded.Single(), o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task ACreate_IsAddedAsBeingSentBeforeItGoesUpstream_AlsoWhenUpstreamRefusesIt()
    {
        await Sink(new Refusing()).OnCreatedAsync([Meal(preBolus: 15)]);

        _sending.Should().ContainSingle().Which.RequestsBefore.Should().Be(0);
        _sending.Single().Record.Documents.Should().HaveCount(2);
        _recorded.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfARecordWhoseGroupHoldsAPulledCopy_IsKeptUnderThatCopysLegacyId_WhileUpstreamHoldsIt(bool isThere)
    {
        var upstream = isThere ? HoldingOthers("\"insulin\":2") : new PreBolusSplittingNightscout();
        var edited = Meal(preBolus: null);

        await Sink(upstream, OthersKey).OnUpdatedAsync(edited);

        var key = isThere ? OthersKey : Key;
        _sending.Should().AllSatisfy(sending => sending.Record.LegacyId.Should().Be(key));
        _recorded.Should().ContainSingle().Which.LegacyId.Should().Be(key);
        _recorded.Single().RecordId.Should().Be(RecordId);
        edited.LegacyId.Should().Be(Key, "the announced treatment is not changed");
        upstream.Documents.Should().ContainSingle();
    }

    private static string FingerprintOfServed(PreBolusSplittingNightscout upstream) =>
        FingerprintOf(JsonNode.Parse(upstream.Served())!.AsArray().Single()!.AsObject());

    [Fact]
    public async Task AFirstEditOfATreatmentSentBefore_KeepsTheDocumentItReplaced()
    {
        var upstream = new PreBolusSplittingNightscout();
        var sink = Sink(upstream);
        await sink.OnCreatedAsync([Meal(preBolus: null)]);
        var held = FingerprintOfServed(upstream);
        _recorded.Clear();
        var edited = Meal(preBolus: null);
        edited.Notes = "dinner";

        await sink.OnUpdatedAsync(edited);

        _recorded.Should().ContainSingle().Which.Replaced.Should().Be(held);
    }

    [Fact]
    public async Task AFirstEditOfATreatmentUpstreamHoldsUnderItsId_KeepsTheDocumentItReplaced()
    {
        var upstream = new PreBolusSplittingNightscout();
        upstream.Post(new JsonArray(new JsonObject
        {
            ["_id"] = Key,
            ["eventType"] = "Meal Bolus",
            ["created_at"] = At,
            ["insulin"] = 2.0,
            ["carbs"] = 30.0,
            ["notes"] = "from the phone",
        }));
        var held = FingerprintOfServed(upstream);

        await Sink(upstream).OnUpdatedAsync(Meal(preBolus: null));

        _recorded.Should().ContainSingle().Which.Replaced.Should().Be(held);
    }

    [Fact]
    public async Task AFirstEditOfAMealUpstreamHoldsAsItsBolusAndItsCarbs_KeepsBothDocumentsItReplaced()
    {
        var upstream = new PreBolusSplittingNightscout();
        var sink = Sink(upstream);
        await sink.OnCreatedAsync([Meal(preBolus: 15)]);
        var held = JsonNode.Parse(upstream.Served())!.AsArray().Select(d => FingerprintOf(d!.AsObject())).ToList();
        _recorded.Clear();
        _sending.Clear();
        var edited = Meal(preBolus: 15);
        edited.Notes = "dinner";

        await sink.OnUpdatedAsync(edited);

        held.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        WriteBackFingerprint.Sends(_recorded.Single().Replaced!).Single().Should().BeEquivalentTo(held);
        WriteBackFingerprint.Sends(_sending.Last().Record.Replaced!).Single().Should().BeEquivalentTo(held);
    }

    /// <summary>Both halves of a split edit can resolve to the one document upstream holds, which it replaces once.</summary>
    [Fact]
    public async Task ASplitEditWhoseHalvesResolveToOneDocument_KeepsThatDocumentOnce()
    {
        var held = new JsonObject
        {
            ["_id"] = Key,
            ["identifier"] = Key,
            ["eventType"] = "Meal Bolus",
            ["created_at"] = At,
            ["insulin"] = 2.0,
            ["carbs"] = 30.0,
        };

        await Sink(new HoldingOne(held)).OnUpdatedAsync(Meal(preBolus: 15));

        WriteBackFingerprint.Sends(_recorded.Single().Replaced!).Should().ContainSingle()
            .Which.Should().Equal(FingerprintOf(held));
    }

    [Fact]
    public async Task AnEditWithWriteBackOff_LooksUpNothing()
    {
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NightscoutConnectorConfiguration { WriteBackEnabled = false });
        var records = new Mock<IWriteBackSentRecords>(MockBehavior.Strict);
        var sink = new NightscoutTreatmentWriteBackSink(
            new HttpClient(new Refusing()), loader.Object, new NightscoutCircuitBreaker(TimeProvider.System), Mock.Of<ITenantAccessor>(), records.Object,
            NullLogger<NightscoutTreatmentWriteBackSink>.Instance);

        await sink.OnUpdatedAsync(Meal(preBolus: null));

        records.VerifyNoOtherCalls();
    }

    private sealed class Counting(TreatmentWriteBackSentRecordTests test) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test._requests++;
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Answers every read with the one document it holds, and accepts every write.</summary>
    private sealed class HoldingOne(JsonObject held) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.Method == HttpMethod.Get ? new JsonArray(held.DeepClone()).ToJsonString() : "[]"),
            });
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("refused") });
    }
}
