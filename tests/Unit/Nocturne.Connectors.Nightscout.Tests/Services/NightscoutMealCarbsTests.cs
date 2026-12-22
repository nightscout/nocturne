using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// What the connector answers when the store asks whether Nightscout still holds the carbs of a meal it served
/// without them. The read around the carbs' stored time decides, finds by id only add carbs that moved, and a source
/// that does not answer the read by time refuses the meal.
/// </summary>
public class NightscoutMealCarbsTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MealAt = Now.AddDays(-20);

    private const string MealId = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string ObjectIdKey = "65f1a2b3c4d5e6f7a8b9c0d2";
    private const string UuidKey = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
    private const string OtherKey = "synthetic-carbs-1";

    private static readonly Guid RecordId = Guid.Parse("0198c2a4-2222-7c2d-9e55-6a1b2c3d4e5f");

    private static void Meal(JsonObject document)
    {
        document["eventType"] = "Meal Bolus";
        document["insulin"] = 3.5;
    }

    private static void Carbs(JsonObject document)
    {
        document["eventType"] = "Carb Correction";
        document["carbs"] = 30;
    }

    [Theory]
    [InlineData(ObjectIdKey, "_id")]
    [InlineData(UuidKey, "_id")]
    [InlineData(OtherKey, "_id")]
    [InlineData(UuidKey, "identifier")]
    [InlineData(UuidKey, "id")]
    [InlineData(OtherKey, "record")]
    public async Task Carbs_around_their_stored_time_are_held_under_each_id_they_can_have(string key, string field)
    {
        var harness = new Harness { CarbsKey = key };
        var id = field switch
        {
            "_id" => MongoObjectId.Coerce(key)!,
            "record" => MongoObjectId.FromGuid(RecordId),
            _ => "65f1a2b3c4d5e6f7a8b9c0ff",
        };
        harness.Upstream.Add(id, MealAt, d =>
        {
            Carbs(d);
            if (field is "identifier" or "id")
                d[field] = key.ToUpperInvariant();
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
        harness.Upstream.IdReads.Should().BeEmpty("the read by time has them");
    }

    [Fact]
    public async Task Carbs_with_a_time_of_their_own_are_read_at_that_time()
    {
        var harness = new Harness { CarbsAt = MealAt.AddDays(-3) };
        harness.Upstream.Add(ObjectIdKey, harness.CarbsAt, Carbs);

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
        harness.Upstream.IdReads.Should().BeEmpty();
    }

    [Theory]
    [InlineData("15.0.8", ObjectIdKey)]
    [InlineData("15.0.6", ObjectIdKey)]
    [InlineData("15.0.8", UuidKey)]
    public async Task Carbs_that_moved_further_than_the_read_by_time_reaches_are_found_by_id(string version, string key)
    {
        var harness = new Harness(version) { CarbsKey = key };
        harness.Upstream.Add(MongoObjectId.Coerce(key)!, MealAt.AddDays(-5), Carbs);

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(HttpStatusCode.BadGateway, 1)]
    public async Task Carbs_the_read_by_time_does_not_have_are_gone_even_when_the_finds_by_id_fail(
        HttpStatusCode? idReads, int finds)
    {
        var harness = new Harness();
        harness.Upstream.IdReadAnswer = idReads;

        await harness.SyncAsync();

        harness.Answers.Should().Equal(false);
        harness.Upstream.IdReads.Should().HaveCount(finds, "the first find that fails ends them");
        harness.Delays.Verify(
            d => d.ApplyRetryDelayAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "the waits between attempts would use up the sync");
    }

    [Fact]
    public async Task Finds_by_id_that_do_not_end_are_cut_off_after_ten_seconds()
    {
        var harness = new Harness();
        bool? cutOffEarly = null;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!query.Contains("find[_id]", StringComparison.Ordinal))
                return;
            harness.Clock.Advance(TimeSpan.FromSeconds(9));
            cutOffEarly = ct.IsCancellationRequested;
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        await harness.SyncAsync();

        harness.Answers.Should().Equal(false);
        harness.Upstream.IdReads.Should().ContainSingle();
        cutOffEarly.Should().BeFalse();
    }

    /// <summary>The carbs' document was edited into one without carbs, at a time the sync does not read.</summary>
    [Fact]
    public async Task A_document_under_the_carbs_id_that_has_no_carbs_is_not_the_carbs()
    {
        var harness = new Harness { CarbsAt = MealAt.AddDays(-3) };
        harness.Upstream.Add(ObjectIdKey, harness.CarbsAt, d =>
        {
            d["eventType"] = "Note";
            d["notes"] = "synthetic text";
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(false);
    }

    [Fact]
    public async Task A_document_whose_carbs_cannot_be_read_is_held()
    {
        var harness = new Harness();
        harness.Upstream.Add(ObjectIdKey, MealAt, d =>
        {
            Carbs(d);
            d["carbs"] = "synthetic text";
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Carbs_marked_invalid_are_gone(int daysMoved)
    {
        var harness = new Harness();
        harness.Upstream.Add(ObjectIdKey, MealAt.AddDays(daysMoved), d =>
        {
            Carbs(d);
            d["isValid"] = false;
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(false);
    }

    [Fact]
    public async Task A_document_that_cannot_be_read_and_may_be_the_carbs_is_held()
    {
        var harness = new Harness();
        harness.Upstream.Add(ObjectIdKey, MealAt, d => d["boluscalc"] = "synthetic text");

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    /// <summary>Nothing around the carbs' own time is an answer, since the source serves the meal at the meal's.</summary>
    [Fact]
    public async Task An_empty_read_at_the_carbs_own_time_is_an_answer_when_the_meals_time_serves_the_meal()
    {
        var harness = new Harness { CarbsAt = MealAt.AddDays(-3) };

        await harness.SyncAsync();

        harness.Answers.Should().Equal(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_by_time_that_fails_or_does_not_serve_the_meal_refuses_the_page_and_is_not_repeated(bool fails)
    {
        var harness = new Harness { AsksAgainAndForOthers = true };
        harness.Upstream.Add(ObjectIdKey, MealAt, Carbs);
        if (fails)
            harness.Upstream.FailsWithBadGateway = IsReadAroundTheMeal;
        else
            harness.Upstream.FindsNothing = IsReadAroundTheMeal;

        await harness.SyncAsync(succeeds: false);

        harness.Answers.Should().Equal(new bool?[] { null, null, null });
        harness.ReadsOfEachAnswer[0].Should().BePositive();
        harness.ReadsOfEachAnswer[1].Should().Be(0);
        (harness.ReadsOfEachAnswer[2] > 0).Should().Be(!fails, "a source that did not respond is not asked about other carbs");
    }

    /// <summary>The store refuses the recent page, and the connector sends each of its records alone.</summary>
    [Fact]
    public async Task The_retry_one_record_at_a_time_asks_the_source_nothing_again()
    {
        var harness = new Harness { MealTime = Now.AddHours(-3), CarbsAt = Now.AddHours(-3), SyncFrom = Now.AddHours(-1), RefusesRecentBatches = true };
        harness.Upstream.Add(ObjectIdKey, harness.CarbsAt, Carbs);

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true, true);
        harness.ReadsOfEachAnswer[0].Should().BePositive();
        harness.ReadsOfEachAnswer[1].Should().Be(0);
    }

    /// <summary>Whether a query is a read of a range that ends near the meal, as no read of the crawl does.</summary>
    private static bool IsReadAroundTheMeal(string query) =>
        Regex.Match(query, @"find\[created_at\]\[\$lte\]=([^&]+)") is { Success: true } lte
        && DateTimeOffset.Parse(lte.Groups[1].Value, CultureInfo.InvariantCulture) < MealAt.AddDays(2);

    /// <summary>A sync whose store asks about the carbs whenever it is sent the meal, and refuses it with no answer.</summary>
    private sealed class Harness(string version = "15.0.8")
    {
        public FakeNightscoutTreatments Upstream { get; } = new(version);
        public string CarbsKey { get; init; } = ObjectIdKey;
        public DateTime MealTime { get; init; } = MealAt;
        public DateTime CarbsAt { get; init; } = MealAt;
        public DateTime SyncFrom { get; init; } = MealAt.AddDays(-1);

        /// <summary>Whether the store asks about the carbs twice, then about those of another record.</summary>
        public bool AsksAgainAndForOthers { get; init; }

        public bool RefusesRecentBatches { get; init; }

        public FakeTimeProvider Clock { get; } = new(Now);
        public Mock<IRetryDelayStrategy> Delays { get; } = new();

        /// <summary>Each answer the store got; null when the source did not answer.</summary>
        public List<bool?> Answers { get; } = [];

        /// <summary>How many reads of the source each of <see cref="Answers"/> took.</summary>
        public List<int> ReadsOfEachAnswer { get; } = [];

        public async Task SyncAsync(bool succeeds = true)
        {
            Upstream.Add(MealId, MealTime, Meal);
            var result = await NewService().SyncDataAsync(
                new SyncRequest { From = SyncFrom, DataTypes = [SyncDataType.Boluses] },
                new NightscoutConnectorConfiguration { Url = "https://nightscout.example.com", ApiSecret = "test-secret" },
                CancellationToken.None);
            result.Success.Should().Be(succeeds);
        }

        private async Task<bool> TakesAsync(IReadOnlyList<Treatment> batch, CancellationToken ct)
        {
            if (batch.FirstOrDefault(t => t.Id == MealId) is not { } meal)
                return true;

            var answered = true;
            Guid[] records = AsksAgainAndForOthers ? [RecordId, RecordId, Guid.CreateVersion7()] : [RecordId];
            foreach (var record in records)
            {
                var before = Upstream.Reads.Count;
                try
                {
                    Answers.Add(await ServedMealCarbs.StillServedAsync(new StoredMealCarbs(CarbsKey, record, CarbsAt, meal), ct));
                }
                catch (MealCarbsUnansweredException)
                {
                    Answers.Add(null);
                    answered = false;
                }

                ReadsOfEachAnswer.Add(Upstream.Reads.Count - before);
            }

            return answered;
        }

        private NightscoutConnectorService NewService()
        {
            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.PublishTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken ct) => TakesAsync([.. batch], ct));
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns(async (IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken ct) =>
                {
                    var page = batch.ToList();
                    var taken = await TakesAsync(page, ct);
                    return taken && !(RefusesRecentBatches && page.Count > 1) ? page.Count : (int?)null;
                });
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, DateTime>());
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
            publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            return new NightscoutConnectorService(
                new HttpClient(Upstream),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Delays.Object,
                registration.Object,
                new NightscoutLookups(),
                SettableTenantAccessor.Resolved(),
                Clock,
                publisher.Object);
        }
    }
}
