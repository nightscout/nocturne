using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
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
/// As <see cref="NightscoutMovedTreatmentTests"/>, for entries and activities: a stored one the catch-up's window did not
/// serve moves to the time the source holds it at, and is deleted only once the source is shown to have lost it.
/// </summary>
public class NightscoutMovedEntryTests
{
    private const string Canary = "aaaaaaaaaaaaaaaaaaaaaaa1";
    private const string Subject = "aaaaaaaaaaaaaaaaaaaaaaa2";

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset StoredAt = Now.AddHours(-2);

    /// <summary>The searches of every date, the only finds here that list ids.</summary>
    private static bool ListsIds(string query) => query.Contains("[$in]", StringComparison.Ordinal);

    [Theory]
    [InlineData("sgv", "15.0.6", -12)]
    [InlineData("sgv", "15.0.8", -12)]
    [InlineData("sgv", "15.0.6", -4000)]
    [InlineData("sgv", "15.0.8", -4000)]
    [InlineData("mbg", "15.0.8", -12)]
    [InlineData("mbg", "15.0.8", -4000)]
    [InlineData("cal", "15.0.8", -12)]
    [InlineData("cal", "15.0.8", -4000)]
    [InlineData("exercise", "15.0.6", -12)]
    [InlineData("exercise", "15.0.8", -12)]
    [InlineData("exercise", "15.0.6", -4000)]
    [InlineData("exercise", "15.0.8", -4000)]
    public async Task A_record_moved_out_of_the_window_is_stored_at_its_new_time(string kind, string version, int hours)
    {
        var harness = new Harness(kind, version);
        harness.AddBoth(Subject);
        harness.Move(Subject, StoredAt.AddHours(hours));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store[Subject].Should().Be(StoredAt.AddHours(hours).UtcDateTime);
        harness.Republished.Should().Equal(Subject);
        harness.Sources.Should().OnlyContain(s => s == "nightscout-connector");
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A control: the catch-up reads the new time itself, so nothing is looked up.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_record_moved_to_now_is_stored_without_a_lookup(string kind)
    {
        var harness = new Harness(kind);
        harness.AddBoth(Subject);
        harness.Move(Subject, Now.AddMinutes(-1));

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(Now.UtcDateTime.AddMinutes(-1));
        harness.Upstream.IdReads.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>An <c>_id</c> an older release kept as a string, which a plain find casts and does not match.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_moved_record_under_a_string_id_is_found(string kind)
    {
        var harness = new Harness(kind, "15.0.6");
        harness.AddBoth(Subject, asObjectId: false);
        harness.Move(Subject, StoredAt.AddDays(-10));

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// 15.0.8 serves a record it holds under a string <c>_id</c>, as it still stores an activity a client sent with one,
    /// and finds it by no <c>_id</c>. So it cannot say that one is gone while it holds others like it.
    /// </summary>
    [Theory]
    [InlineData("sgv", 1)]
    [InlineData("sgv", 10)]
    [InlineData("exercise", 1)]
    [InlineData("exercise", 10)]
    public async Task Missing_records_stay_while_the_source_holds_ids_it_cannot_find(string kind, int missing)
    {
        var harness = new Harness(kind);
        for (var i = 0; i < 50; i++)
            harness.AddBoth($"cccccccccccccccccccc{i:x4}", asObjectId: i % 5 != 0);
        for (var i = 0; i < missing; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.AddBoth(id, asObjectId: false);
            harness.Move(id, StoredAt.AddDays(-10));
        }

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store.Should().HaveCount(51 + missing);
        harness.Deleted.Should().BeEmpty();
        harness.State.Resume.Should().ContainKey(harness.FullReconcileKey);
    }

    /// <summary>Each missing record is compared with those beside it, however many others are missing.</summary>
    [Fact]
    public async Task One_id_the_source_cannot_find_beside_the_last_of_ten_missing_records_keeps_them()
    {
        var harness = new Harness("sgv");
        for (var i = 0; i < 300; i++)
        {
            var id = $"cccccccccccccccccccc{i:x4}";
            harness.AddBoth(id, asObjectId: i != 275);
            harness.Move(id, Now.AddMinutes(-20 - i));
            harness.Store[id] = Now.UtcDateTime.AddMinutes(-20 - i);
        }

        for (var i = 0; i < 10; i++)
            harness.Store[$"dddddddddddddddddddd{i:x4}"] = Now.UtcDateTime.AddMinutes(-20 - (30 * i) - 1);

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The source keeps a record Nocturne sent under an <c>_id</c> of its own, with the stored key as <c>identifier</c>. It
    /// is offered to the store, which decides whether the document differs from what was sent.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_moved_record_the_source_holds_under_its_identifier_is_offered_to_the_store(string kind)
    {
        const string upstreamId = "bbbbbbbbbbbbbbbbbbbbbbb1";
        var harness = new Harness(kind);
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.Add(upstreamId, StoredAt.AddDays(-10), d =>
        {
            harness.Fill(d);
            d["identifier"] = Subject;
        });

        await harness.SyncAsync();

        harness.Republished.Should().Equal(Subject);
        harness.Store.Should().NotContainKey(upstreamId);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A script that corrects <c>date</c> alone leaves <c>dateString</c> at the old time.</summary>
    [Fact]
    public async Task An_entry_whose_date_moved_and_whose_dateString_did_not_takes_the_date()
    {
        var harness = new Harness("sgv");
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, e => e["date"] = StoredAt.AddDays(-10).ToUnixTimeMilliseconds());

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A find by <c>_id</c> also serves a document with no time to read, which a publish would date now.</summary>
    [Theory]
    [InlineData("sgv", "(unknown)")]
    [InlineData("sgv", null)]
    [InlineData("exercise", "(unknown)")]
    [InlineData("exercise", null)]
    public async Task A_record_whose_time_cannot_be_read_keeps_its_row_and_its_time(string kind, string? time)
    {
        var harness = new Harness(kind);
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, d =>
        {
            foreach (var field in kind == "sgv" ? new[] { "date", "dateString" } : ["created_at"])
                d[field] = time;
        });

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => q.EndsWith($"find[_id]={Subject}", StringComparison.Ordinal));
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Republished.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sgv", "created_at")]
    [InlineData("exercise", "type")]
    public async Task A_moved_record_that_cannot_be_read_keeps_its_row(string kind, string unreadableField)
    {
        var harness = new Harness(kind);
        harness.AddBoth(Subject);
        harness.Move(Subject, StoredAt.AddDays(-10));
        harness.Upstream.Edit(Subject, d => d[unreadableField] = new JsonArray());

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().NotBeEmpty();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The searches of every date are shared, so their number follows the groups of five and not the records. One more compares ids.</summary>
    [Theory]
    [InlineData("sgv", 1, 3)]
    [InlineData("sgv", 5, 3)]
    [InlineData("sgv", 6, 5)]
    [InlineData("sgv", 10, 5)]
    [InlineData("exercise", 1, 2)]
    [InlineData("exercise", 5, 2)]
    [InlineData("exercise", 6, 3)]
    [InlineData("exercise", 10, 3)]
    public async Task Records_the_source_deleted_are_deleted_in_one_sync_for_a_limited_number_of_searches(
        string kind, int missing, int searches)
    {
        var harness = new Harness(kind);
        for (var i = 0; i < 50; i++)
            harness.AddBoth($"cccccccccccccccccccc{i:x4}");
        string[] gone = [.. Enumerable.Range(0, missing).Select(i => $"dddddddddddddddddddd{i:x4}")];
        foreach (var id in gone)
            harness.Store[id] = StoredAt.UtcDateTime;

        await harness.SyncAsync();

        harness.Deleted.Should().BeEquivalentTo(gone);
        harness.Upstream.IdReads.Count(ListsIds).Should().Be(searches);
    }

    /// <summary>More missing than a sync looks up: none is asked for, none is deleted, and the moved ones stay where they were.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task More_moved_records_than_a_sync_looks_up_stay_at_their_old_time(string kind)
    {
        var harness = new Harness(kind);
        string[] moved = [.. Enumerable.Range(0, 11).Select(i => $"dddddddddddddddddddd{i:x4}")];
        foreach (var id in moved)
        {
            harness.AddBoth(id);
            harness.Move(id, StoredAt.AddDays(-10));
        }

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
        moved.Should().OnlyContain(id => harness.Store[id] == StoredAt.UtcDateTime);
    }

    /// <summary>A control: the lookups cost nothing while no row is missing.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_sync_with_nothing_missing_looks_nothing_up(string kind)
    {
        var harness = new Harness(kind);
        harness.AddBoth(Subject);

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sgv", HttpStatusCode.Unauthorized)]
    [InlineData("sgv", HttpStatusCode.NotFound)]
    [InlineData("sgv", HttpStatusCode.BadGateway)]
    [InlineData("exercise", HttpStatusCode.Unauthorized)]
    [InlineData("exercise", HttpStatusCode.NotFound)]
    [InlineData("exercise", HttpStatusCode.BadGateway)]
    public async Task A_record_stays_while_its_lookup_is_refused_and_goes_once_it_is_answered(string kind, HttpStatusCode status)
    {
        var harness = new Harness(kind);
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.IdReadAnswer = status;

        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().NotBeEmpty();
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.IdReadAnswer = null;
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    [Theory]
    [InlineData("sgv", false)]
    [InlineData("sgv", true)]
    [InlineData("exercise", false)]
    [InlineData("exercise", true)]
    public async Task A_record_stays_while_only_the_search_of_every_date_fails(string kind, bool timesOut)
    {
        var harness = new Harness(kind);
        harness.Store[Subject] = StoredAt.UtcDateTime;
        if (timesOut)
            harness.Upstream.TimesOut = ListsIds;
        else
            harness.Upstream.FailsWithBadGateway = ListsIds;

        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => ListsIds(q));
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.TimesOut = harness.Upstream.FailsWithBadGateway = null;
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    /// <summary>
    /// The search runs until its request is cancelled, as on a source that reads its whole collection for it. It is cut off
    /// after ten seconds, so what follows in the sync still has its time.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_search_of_every_date_that_does_not_end_is_cut_off_and_sent_again_only_after_six_hours(string kind)
    {
        var harness = new Harness(kind);
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.State.Resume.Remove(harness.FullReconcileKey);
        bool? cutOffEarly = null;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!ListsIds(query))
                return;
            harness.Clock.Advance(TimeSpan.FromSeconds(9));
            cutOffEarly = ct.IsCancellationRequested;
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        (await harness.SyncAsync(alsoTreatments: kind == "sgv")).Success.Should().BeTrue();

        cutOffEarly.Should().BeFalse();
        harness.Upstream.IdReads.Count(ListsIds).Should().Be(1, "it is tried once, and the first cut off ends them");
        harness.Deleted.Should().BeEmpty();
        harness.State.Resume.Should().ContainKey(harness.FullReconcileKey, "a held row does not make every sync a full one");
        if (kind == "sgv")
            harness.Upstream.OtherReads.Should().Contain(path => path.EndsWith("/treatments.json", StringComparison.Ordinal));

        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Count(ListsIds).Should().Be(1);
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.BeforeAnswer = null;
        harness.Clock.Advance(TimeSpan.FromHours(5));
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    /// <summary>The source answers the search with records that were not asked for, which proves nothing.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_record_stays_when_the_source_ignores_the_ids_in_a_search_of_every_date(string kind)
    {
        var harness = new Harness(kind);
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.IgnoresIds = ListsIds;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => ListsIds(q));
        harness.Deleted.Should().BeEmpty();
        harness.Republished.Should().BeEmpty();
    }

    /// <summary>
    /// 15.0.8 finds a 24-hex string <c>_id</c> by no id, so the read around the stored time decides alone, and a source
    /// that has more readings there than a page holds may have left the one asked for out.
    /// </summary>
    [Fact]
    public async Task A_reading_stays_while_a_full_page_around_its_time_can_have_left_it_out()
    {
        var harness = new Harness("sgv") { PageSize = 100 };
        harness.AddBoth(Subject, asObjectId: false);
        harness.Move(Subject, StoredAt.AddDays(-10));
        for (var minute = -55; minute <= 55; minute++)
        {
            var id = $"cccccccccccccccccccc{minute + 100:x4}";
            harness.Upstream.Add(id, StoredAt.AddMinutes(minute), harness.Fill);
            harness.Store[id] = StoredAt.UtcDateTime.AddMinutes(minute);
        }

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => q.EndsWith($"find[_id]={Subject}", StringComparison.Ordinal));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The row stays at its old time until the store takes the new one, which the next sync offers again.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_moved_record_the_store_refuses_is_offered_again_by_the_next_sync(string kind)
    {
        var harness = new Harness(kind) { Refuses = Subject };
        harness.AddBoth(Subject);
        harness.Move(Subject, StoredAt.AddDays(-10));

        (await harness.SyncAsync()).Success.Should().BeFalse();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Deleted.Should().BeEmpty();

        harness.Refuses = null;
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
    }

    /// <summary>
    /// A source and a store that hold a record of ten minutes ago, which the crawl serves. The last full check was
    /// 20 minutes ago, so a catch-up reads back a little over 12 hours.
    /// </summary>
    private sealed class Harness
    {
        private readonly string _kind;
        private readonly NightscoutLookups _lookups = new();
        private readonly NightscoutConnectorConfiguration _config = new()
        {
            Url = $"https://{Guid.NewGuid():N}.ns.example",
            ApiSecret = "secret",
        };

        /// <param name="kind">The type of the entries, or <c>exercise</c> for activities.</param>
        /// <param name="version">The release the source runs.</param>
        public Harness(string kind, string version = "15.0.8")
        {
            _kind = kind;
            Upstream = new FakeNightscoutTreatments(version, IsActivity ? "activity" : "entries") { Now = Now };
            foreach (var key in new[] { "EntriesFullReconcile", "ActivityFullReconcile" })
                State.Resume[key] = Now.UtcDateTime.AddMinutes(-20);
            Upstream.Add(Canary, Now.AddMinutes(-10), Fill);
            Store[Canary] = Now.UtcDateTime.AddMinutes(-10);
        }

        private bool IsActivity => _kind == "exercise";

        public FakeNightscoutTreatments Upstream { get; }

        public FakeTimeProvider Clock { get; } = new(Now);

        public InMemoryConnectorStateStore State { get; } = new();

        public string FullReconcileKey => IsActivity ? "ActivityFullReconcile" : "EntriesFullReconcile";

        /// <summary>The time of each stored record, by the id it is stored under.</summary>
        public Dictionary<string, DateTime> Store { get; } = new(StringComparer.Ordinal);

        public List<string> Deleted { get; } = [];

        /// <summary>The ids whose stored time a publish changed.</summary>
        public List<string> Republished { get; } = [];

        /// <summary>The source each record that changed a stored time was published with.</summary>
        public List<string?> Sources { get; } = [];

        public int PageSize { init => _config.MaxCount = value; }

        /// <summary>The id of the record the store refuses.</summary>
        public string? Refuses { get; set; }

        public void Fill(JsonObject document)
        {
            document["type"] = _kind;
            switch (_kind)
            {
                case "exercise":
                    document["duration"] = 30;
                    break;
                case "cal":
                    document["slope"] = 850;
                    document["intercept"] = 32000;
                    document["scale"] = 1;
                    break;
                default:
                    document[_kind] = 120;
                    break;
            }
        }

        /// <summary>A record of two hours ago that the source and the store both hold.</summary>
        public void AddBoth(string id, bool asObjectId = true)
        {
            Upstream.Add(id, StoredAt, Fill, asObjectId);
            Store[id] = StoredAt.UtcDateTime;
        }

        public void Move(string id, DateTimeOffset to) => Upstream.Edit(id, d => Upstream.MoveTo(d, to));

        public Task<SyncResult> SyncAsync(bool alsoTreatments = false) =>
            NewService().SyncDataAsync(
                new SyncRequest
                {
                    From = Now.UtcDateTime.AddMinutes(-5),
                    DataTypes =
                    [
                        IsActivity ? SyncDataType.Activity : SyncDataType.Glucose,
                        .. alsoTreatments ? new[] { SyncDataType.CarbIntake } : [],
                    ],
                },
                _config, CancellationToken.None);

        private bool TryWrite<T>(IEnumerable<T> batch, Func<T, DateTime> timeOf, Func<T, string?> sourceOf)
            where T : ProcessableDocumentBase
        {
            var records = batch.ToList();
            if (records.Any(r => r.Id == Refuses))
                return false;

            foreach (var record in records)
            {
                var id = record.UpstreamIdentifier is { } key && Store.ContainsKey(key) ? key : record.Id!;
                var at = timeOf(record);
                if (Store.TryGetValue(id, out var stored) && stored == at)
                    continue;
                Store[id] = at;
                Republished.Add(id);
                Sources.Add(sourceOf(record));
            }

            return true;
        }

        private bool TryWrite(IEnumerable<Entry> batch) =>
            TryWrite(batch, e => DateTimeOffset.FromUnixTimeMilliseconds(e.Mills).UtcDateTime, e => e.DataSource);

        private bool TryWrite(IEnumerable<Activity> batch) =>
            TryWrite(batch, a => DateTimeOffset.Parse(a.CreatedAt!, CultureInfo.InvariantCulture).UtcDateTime, a => a.DataSource);

        private IReadOnlyDictionary<string, DateTime> StoredIn(DateTime from, DateTime to) =>
            Store.Where(s => s.Value >= from && s.Value <= to).ToDictionary(s => s.Key, s => s.Value);

        private int Delete(IReadOnlySet<string> ids)
        {
            foreach (var id in ids)
                Store.Remove(id);
            Deleted.AddRange(ids);
            return ids.Count;
        }

        private NightscoutConnectorService NewService()
        {
            var glucose = new Mock<IGlucosePublisher>();
            glucose
                .Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now.UtcDateTime.AddMinutes(-10));
            glucose
                .Setup(p => p.PublishEntriesAsync(
                    It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Entry> batch, string _, WriteOrigin _, CancellationToken _) => TryWrite(batch));
            glucose
                .Setup(p => p.PublishRecentEntriesAsync(
                    It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Entry> batch, string _, WriteOrigin _, CancellationToken _) =>
                    TryWrite(batch) ? batch.Count() : (int?)null);
            glucose
                .Setup(p => p.GetStoredEntryIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) => StoredIn(from, to));
            glucose
                .Setup(p => p.DeleteEntriesAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) => Delete(ids));

            var metadata = new Mock<IMetadataPublisher>();
            metadata
                .Setup(p => p.GetLatestActivityTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now.UtcDateTime.AddMinutes(-10));
            metadata
                .Setup(p => p.PublishActivityAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Activity> batch, string _, WriteOrigin _, CancellationToken _) => TryWrite(batch));
            metadata
                .Setup(p => p.PublishRecentActivityAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Activity> batch, string _, WriteOrigin _, CancellationToken _) =>
                    TryWrite(batch) ? batch.Count() : (int?)null);
            metadata
                .Setup(p => p.GetStoredActivityIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) => StoredIn(from, to));
            metadata
                .Setup(p => p.DeleteActivityAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) => Delete(ids));

            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            treatments
                .Setup(p => p.GetClosedSpanTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.State).Returns(State);

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            return new NightscoutConnectorService(
                new HttpClient(Upstream, disposeHandler: false),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                _lookups,
                SettableTenantAccessor.Resolved(),
                Clock,
                publisher.Object);
        }
    }
}
