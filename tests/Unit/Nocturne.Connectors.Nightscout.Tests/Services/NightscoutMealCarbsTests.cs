using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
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
using Nocturne.Tests.Shared.Logging;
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
    private const string UpperCaseKey = "65F1A2B3C4D5E6F7A8B9C0D2";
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

    [Fact]
    public async Task A_find_of_every_document_of_a_meal_that_fails_does_not_make_the_carbs_gone()
    {
        const string sentAs = "0198c2a4-9999-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness { OtherIds = [sentAs] };
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt.AddDays(-5), d => { Carbs(d); d["identifier"] = sentAs; });
        for (var i = 0; i < 14; i++)
            harness.Upstream.Add($"65f1a2b3c4d5e6f7a8b9{i:x4}", MealAt.AddDays(-5).AddSeconds(i + 1), d =>
            {
                d["eventType"] = "Correction Bolus";
                d["insulin"] = 1;
                d["identifier"] = sentAs;
            });
        harness.Upstream.FailsWithBadGateway = q => q.Contains("find[identifier]") && !q.Contains("count=10&");
        await harness.SyncAsync();
        harness.Answers.Should().Equal(true);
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

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Carbs_that_moved_are_found_by_the_identifier_their_document_was_sent_with(bool inAnotherDocument, bool coerced)
    {
        const string otherId = "0198c2a4-9999-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness { CarbsKey = UuidKey, OtherIds = inAnotherDocument ? [otherId] : [] };
        var sentAs = inAnotherDocument ? otherId : UuidKey;
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt.AddDays(-5), d =>
        {
            Carbs(d);
            d["identifier"] = coerced ? MongoObjectId.Coerce(sentAs) : sentAs;
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    /// <summary>
    /// The older copy itself is no answer, so it does not end the search for the current one, which may have moved.
    /// One marked deleted is current too: applying the older one would bring its dose back.
    /// </summary>
    [Theory]
    [InlineData(null, false, false)]
    [InlineData(0, false, true)]
    [InlineData(0, true, true)]
    [InlineData(-5, false, true)]
    public async Task A_more_current_copy_of_a_record_is_found_beside_the_older_one(int? currentAfterDays, bool deleted, bool found)
    {
        var harness = new Harness { CarbsKey = UuidKey, AsksForNewerThan = UuidKey };
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt, d =>
        {
            Carbs(d);
            d["identifier"] = UuidKey;
        });
        if (currentAfterDays is { } days)
            harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ef", MealAt.AddDays(days), d =>
            {
                Carbs(d);
                d["identifier"] = MongoObjectId.Coerce(UuidKey);
                if (deleted)
                    d["isValid"] = false;
            });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(found);
    }

    /// <summary>With the search for a more current copy cut off, the stored dose stays: the older one must not replace it on a guess.</summary>
    [Fact]
    public async Task A_search_that_was_not_made_leaves_the_stored_dose()
    {
        var harness = new Harness { CarbsKey = UuidKey, AsksForNewerThan = UuidKey };
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt, d =>
        {
            Carbs(d);
            d["identifier"] = UuidKey;
        });
        harness.FindsTake(TimeSpan.FromMinutes(1));

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    /// <summary>
    /// A meal of many boluses has more ids than one list may hold. The bolus the first list finds holds no carbs, which
    /// does not show that no other document has them.
    /// </summary>
    [Fact]
    public async Task Carbs_that_can_be_in_many_documents_are_found_by_the_last_of_their_ids()
    {
        string[] sentAs = [.. Enumerable.Range(0, 12).Select(i => $"0198c2a4-9999-7c2d-9e55-6a1b2c3d4e{i:x2}")];
        var harness = new Harness { OtherIds = sentAs };
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt.AddDays(-5), d =>
        {
            Carbs(d);
            d["identifier"] = sentAs[^1];
        });
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ef", MealAt.AddDays(-5).AddMinutes(1), d =>
        {
            d["eventType"] = "Correction Bolus";
            d["insulin"] = 1;
            d["identifier"] = sentAs[0];
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    /// <summary>
    /// The newest documents come first, so the one with the carbs is served last. Of a thousand and more, which one
    /// answer can leave out, the carbs are not taken as gone.
    /// </summary>
    [Theory]
    [InlineData(9, true, 1)]
    [InlineData(14, true, 2)]
    [InlineData(1000, true, 2)]
    [InlineData(9, false, 1)]
    [InlineData(14, false, 2)]
    public async Task Carbs_of_a_meal_in_more_documents_than_a_find_asks_for_are_not_taken_as_gone(int boluses, bool held, int finds)
    {
        const string sentAs = "0198c2a4-9999-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness { OtherIds = [sentAs] };
        if (held)
            harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt.AddDays(-5), d =>
            {
                Carbs(d);
                d["identifier"] = sentAs;
            });
        for (var i = 0; i < boluses; i++)
            harness.Upstream.Add($"65f1a2b3c4d5e6f7a8b9{i:x4}", MealAt.AddDays(-5).AddSeconds(i + 1), d =>
            {
                d["eventType"] = "Correction Bolus";
                d["insulin"] = 1;
                d["identifier"] = sentAs;
            });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(held);
        harness.Upstream.IdReads.Count(q => q.Contains("find[identifier]")).Should().Be(finds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_sent_in_another_document_are_held_only_under_an_id_the_question_names(bool named)
    {
        const string sentAs = "65f1a2b3c4d5e6f7a8b9c0ee";
        var harness = new Harness { OtherIds = named ? [sentAs] : [] };
        harness.Upstream.Add(sentAs, MealAt, Carbs);

        await harness.SyncAsync();

        harness.Answers.Should().Equal(named);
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
    [InlineData("15.0.8", ObjectIdKey, true)]
    [InlineData("15.0.6", ObjectIdKey, true)]
    [InlineData("15.0.8", UuidKey, true)]
    [InlineData("15.0.8", ObjectIdKey, false)]
    [InlineData("15.0.6", ObjectIdKey, false)]
    [InlineData("15.0.6", UuidKey, false)]
    [InlineData("15.0.8", UpperCaseKey, true)]
    public async Task Carbs_that_moved_further_than_the_read_by_time_reaches_are_found_by_id(
        string version, string key, bool asObjectId)
    {
        var harness = new Harness(version) { CarbsKey = key };
        harness.Upstream.Add(
            key == UpperCaseKey ? ObjectIdKey : MongoObjectId.Coerce(key)!, MealAt.AddDays(-5), Carbs, asObjectId);

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    [Theory]
    [InlineData(null, 4)]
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

    /// <summary>
    /// Finds that never end are cut off after ten seconds for a meal; finds that are slow and succeed use up the same
    /// time without one that fails.
    /// </summary>
    [Theory]
    [InlineData(10.0, 3, 2)]
    [InlineData(2.5, 12, 2)]
    public async Task All_finds_by_id_of_a_sync_share_thirty_seconds(double secondsEach, int finds, int mealsNotSearchedFor)
    {
        var harness = new Harness { OtherMeals = 4 };
        harness.FindsTake(TimeSpan.FromSeconds(secondsEach));

        await harness.SyncAsync();

        harness.Answers.Should().Equal(new bool?[] { false, false, false, false, false });
        harness.Upstream.IdReads.Should().HaveCount(finds);
        harness.Log.Warnings.Where(w => w.Contains("not searched for", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Contain($"{mealsNotSearchedFor} stored records");
    }

    [Fact]
    public async Task The_next_sync_of_the_same_connector_has_its_own_time_for_finds()
    {
        var harness = new Harness { OtherMeals = 4 };
        harness.FindsTake(TimeSpan.FromSeconds(10));

        await harness.SyncAsync();
        await harness.SyncAsync();

        harness.Answers.Should().HaveCount(10).And.OnlyContain(answer => answer == false);
        harness.Upstream.IdReads.Should().HaveCount(6);
    }

    [Theory]
    [InlineData("fat", false)]
    [InlineData("protein", false)]
    [InlineData("fat", true)]
    [InlineData("protein", true)]
    public async Task A_document_with_only_fat_or_protein_is_held_only_for_a_record_without_carbs(string field, bool hasCarbs)
    {
        var harness = new Harness { HasCarbs = hasCarbs };
        harness.Upstream.Add(ObjectIdKey, MealAt, d =>
        {
            d["eventType"] = "Carb Correction";
            d[field] = 12;
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(!hasCarbs);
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

    /// <summary>An older copy of the carbs that was marked invalid does not stand for them.</summary>
    [Fact]
    public async Task Carbs_stay_while_one_of_two_documents_that_name_them_is_valid()
    {
        var harness = new Harness();
        harness.Upstream.Add(ObjectIdKey, MealAt, Carbs);
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0ee", MealAt.AddMinutes(-10), d =>
        {
            Carbs(d);
            d["identifier"] = ObjectIdKey;
            d["isValid"] = false;
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    [Theory]
    [InlineData(ObjectIdKey, "_id", ObjectIdKey)]
    [InlineData(UpperCaseKey, "_id", ObjectIdKey)]
    [InlineData(UuidKey, "id", UuidKey)]
    [InlineData(UuidKey, "identifier", UuidKey)]
    [InlineData(UuidKey, "identifier", "0198c2a41f3b7c2d9e556a1b")]
    public async Task A_document_that_cannot_be_read_and_may_be_the_carbs_is_held(string key, string field, string value)
    {
        var harness = new Harness { CarbsKey = key };
        harness.Upstream.Add(field == "_id" ? value : "65f1a2b3c4d5e6f7a8b9c0ee", MealAt, d =>
        {
            d["boluscalc"] = "synthetic text";
            d[field] = value;
        });

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    /// <summary>The read ends at such a page, so the carbs may lie below it, whatever other id the page names.</summary>
    [Fact]
    public async Task A_page_of_which_nothing_can_be_read_does_not_show_that_the_carbs_are_gone()
    {
        var harness = new Harness { CarbsAt = MealAt.AddDays(-3) };
        harness.Upstream.Add("65f1a2b3c4d5e6f7a8b9c0fe", harness.CarbsAt, d => d["boluscalc"] = "synthetic text");

        await harness.SyncAsync();

        harness.Answers.Should().Equal(true);
    }

    /// <summary>
    /// Nothing around the carbs' own time is an answer, since the source serves the meal at the meal's. The source reads
    /// a meal on its <c>created_at</c>, which an edit can change and leave its <c>mills</c> behind.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task An_empty_read_at_the_carbs_own_time_is_an_answer_when_the_meals_time_serves_the_meal(int millsDaysOff)
    {
        var harness = new Harness { CarbsAt = MealAt.AddDays(-3), MealMills = MealAt.AddDays(millsDaysOff) };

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
        var harness = new Harness { MealTime = Now.AddHours(-3), CarbsAt = Now.AddHours(-3), SyncFrom = Now.AddHours(-1), StoredLatest = Now.AddHours(-1), RefusesRecentBatches = true };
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
        public string[] OtherIds { get; init; } = [];
        public DateTime MealTime { get; init; } = MealAt;

        /// <summary>The time in the meal's <c>mills</c>; none when null.</summary>
        public DateTime? MealMills { get; init; }
        public DateTime CarbsAt { get; init; } = MealAt;
        public DateTime SyncFrom { get; init; } = MealAt.AddDays(-1);

        /// <summary>The newest treatment stored; with none the sync crawls the whole history and reconciles nothing below it.</summary>
        public DateTime? StoredLatest { get; init; }

        /// <summary>Whether the stored record has carbs, and not only fat or protein.</summary>
        public bool HasCarbs { get; init; } = true;

        /// <summary>How many other meals the store asks about after the first, each with a stored record of its own.</summary>
        public int OtherMeals { get; init; }

        /// <summary>The name of an older copy of the record the store read, when it asks for a more current one instead.</summary>
        public string? AsksForNewerThan { get; init; }

        /// <summary>Whether the store asks about the carbs twice, then about those of another record.</summary>
        public bool AsksAgainAndForOthers { get; init; }

        public bool RefusesRecentBatches { get; init; }

        public FakeTimeProvider Clock { get; } = new(Now);
        public Mock<IRetryDelayStrategy> Delays { get; } = new();
        public ListLogger<NightscoutConnectorService> Log { get; } = new();
        private NightscoutConnectorService? _service;

        /// <summary>Each answer the store got; null when the source did not answer.</summary>
        public List<bool?> Answers { get; } = [];

        /// <summary>How many reads of the source each of <see cref="Answers"/> took.</summary>
        public List<int> ReadsOfEachAnswer { get; } = [];

        /// <summary>Makes each find by id take <paramref name="time"/>, unless its request is cancelled by then.</summary>
        public void FindsTake(TimeSpan time) => Upstream.BeforeAnswer = (query, ct) =>
        {
            if (query.Contains("find[_id]", StringComparison.Ordinal) || query.Contains("find[id]", StringComparison.Ordinal)
                || query.Contains("find[identifier]", StringComparison.Ordinal))
            {
                Clock.Advance(time);
                ct.ThrowIfCancellationRequested();
            }

            return Task.CompletedTask;
        };

        public async Task SyncAsync(bool succeeds = true)
        {
            if (_service is null)
            {
                var meal = Upstream.Add(MealId, MealTime, Meal);
                if (MealMills is { } mills)
                    meal["mills"] = new DateTimeOffset(mills).ToUnixTimeMilliseconds();
            }
            _service ??= NewService();
            var result = await _service.SyncDataAsync(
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
            Guid[] records = AsksAgainAndForOthers
                ? [RecordId, RecordId, Guid.CreateVersion7()]
                : [RecordId, .. Enumerable.Range(0, OtherMeals).Select(_ => Guid.CreateVersion7())];
            foreach (var record in records)
            {
                var before = Upstream.Reads.Count;
                try
                {
                    Answers.Add(await ServedRecords.StillServedAsync(
                        AsksForNewerThan is { } older
                            ? new OutdatedCopy(CarbsKey, record, CarbsAt, older, t => t.UpstreamIdentifier != older, meal)
                            : new StoredMealCarbs(CarbsKey, record, CarbsAt, HasCarbs, meal) { OtherIds = OtherIds }, ct));
                }
                catch (RecordUnansweredException)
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
                .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(StoredLatest);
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
            treatments
                .Setup(p => p.GetClosedSpanTreatmentsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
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
                Log,
                Delays.Object,
                registration.Object,
                new RecordLookups(),
                SettableTenantAccessor.Resolved(),
                Clock,
                publisher.Object);
        }
    }
}
