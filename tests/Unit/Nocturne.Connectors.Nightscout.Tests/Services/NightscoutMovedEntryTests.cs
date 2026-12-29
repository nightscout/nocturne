using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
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
    private static bool ListsIds(string query) =>
        query.Contains("[$in]", StringComparison.Ordinal) || query.Contains("[$regex]", StringComparison.Ordinal);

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

    /// <summary>
    /// An <c>_id</c> kept as a string, among records of both forms: a plain find casts it on every release here, and a list
    /// of ids on 15.0.8 too. The record the source deleted beside the moved ones is still told from them.
    /// </summary>
    [Theory]
    [InlineData("sgv", "15.0.6", 1)]
    [InlineData("sgv", "15.0.8", 1)]
    [InlineData("sgv", "15.0.8", 9)]
    [InlineData("exercise", "15.0.6", 1)]
    [InlineData("exercise", "15.0.8", 1)]
    [InlineData("exercise", "15.0.8", 9)]
    public async Task Moved_records_under_string_ids_are_found_and_a_deleted_one_beside_them_goes(
        string kind, string version, int moved)
    {
        const string gone = "eeeeeeeeeeeeeeeeeeeeeeee";
        var harness = new Harness(kind, version);
        for (var i = 0; i < 50; i++)
            harness.AddBoth($"cccccccccccccccccccc{i:x4}", asObjectId: i % 5 != 0);
        string[] ids = [.. Enumerable.Range(0, moved).Select(i => $"dddddddddddddddddddd{i:x4}")];
        foreach (var id in ids)
        {
            harness.AddBoth(id, asObjectId: false);
            harness.Move(id, StoredAt.AddDays(-10));
        }

        harness.Store[gone] = StoredAt.UtcDateTime;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        ids.Should().OnlyContain(id => harness.Store[id] == StoredAt.UtcDateTime.AddDays(-10));
        harness.Deleted.Should().Equal(gone);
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

    [Fact]
    public async Task A_moved_entry_under_a_string_id_takes_the_time_of_its_own_document_and_not_of_a_copy_that_names_it()
    {
        var harness = new Harness("sgv");
        harness.AddBoth(Subject, asObjectId: false);
        harness.Move(Subject, StoredAt.AddDays(-10));
        harness.Upstream.Add("bbbbbbbbbbbbbbbbbbbbbbb1", StoredAt.AddDays(-9), d =>
        {
            harness.Fill(d);
            d["identifier"] = Subject;
        });

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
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

    /// <summary>The searches of every date are shared, so their number follows the groups of five and not the records.</summary>
    [Theory]
    [InlineData("sgv", 1, 2)]
    [InlineData("sgv", 5, 2)]
    [InlineData("sgv", 6, 4)]
    [InlineData("sgv", 10, 4)]
    [InlineData("exercise", 1, 1)]
    [InlineData("exercise", 5, 1)]
    [InlineData("exercise", 6, 2)]
    [InlineData("exercise", 10, 2)]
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

    private static string[] Ids(char digit, int count) =>
        [.. Enumerable.Range(0, count).Select(i => $"{new string(digit, 20)}{i:x4}")];

    private static DateTimeOffset MovedAt(int i) => StoredAt.AddDays(-10).AddMinutes(i);

    /// <summary>A harness of 40 records that the source and the store hold, each moved ten days back at the source.</summary>
    private static (Harness Harness, string[] Moved) WithManyMoved(string kind, string version = "15.0.8")
    {
        var harness = new Harness(kind, version);
        var moved = Ids('d', 40);
        for (var i = 0; i < moved.Length; i++)
        {
            harness.AddBoth(moved[i]);
            harness.Move(moved[i], MovedAt(i));
        }

        return (harness, moved);
    }

    /// <summary>
    /// A corrected clock. A list finds an ObjectId from 15.0.7 on. Before, a list and a pattern find none and each record
    /// costs a request, so a sync takes ten and the next goes on. No list is longer than the source's query parser keeps.
    /// </summary>
    [Theory]
    [InlineData("sgv", "15.0.8", new[] { 2, 0 })]
    [InlineData("sgv", "15.0.6", new[] { 14, 10, 10, 10, 0 })]
    [InlineData("exercise", "15.0.8", new[] { 2, 0 })]
    [InlineData("exercise", "15.0.6", new[] { 14, 10, 10, 10, 0 })]
    [InlineData("devicestatus", "15.0.8", new[] { 2, 0 })]
    [InlineData("devicestatus", "15.0.6", new[] { 14, 10, 10, 10, 0 })]
    public async Task Forty_moved_records_take_their_new_time_for_a_limited_number_of_requests(
        string kind, string version, int[] requests)
    {
        var (harness, moved) = WithManyMoved(kind, version);

        var sent = new List<int>();
        foreach (var _ in requests)
        {
            var before = harness.Upstream.IdReads.Count();
            (await harness.SyncAsync()).Success.Should().BeTrue();
            sent.Add(harness.Upstream.IdReads.Count() - before);
        }

        sent.Should().Equal(requests);
        moved.Select(id => harness.Store[id]).Should().Equal(moved.Select((_, i) => MovedAt(i).UtcDateTime));
        harness.Republished.Should().BeEquivalentTo(moved, "each is written once");
        harness.Deleted.Should().BeEmpty();
        harness.Upstream.IdReads.Should().OnlyContain(q => q.Split("[$in]", StringSplitOptions.None).Length - 1 <= 20);
    }

    /// <summary>15.0.8 takes an id of 24 hex characters for an ObjectId, so the text ones are found by a pattern alone.</summary>
    [Theory]
    [InlineData("sgv", "15.0.8", 5)]
    [InlineData("sgv", "15.0.6", 14)]
    [InlineData("exercise", "15.0.8", 5)]
    [InlineData("devicestatus", "15.0.8", 5)]
    public async Task Moved_records_under_a_text_id_and_an_ObjectId_move_in_one_sync(string kind, string version, int requests)
    {
        var harness = new Harness(kind, version);
        string[] moved = [.. Ids('d', 40), .. Ids('e', 10)];
        for (var i = 0; i < moved.Length; i++)
        {
            harness.AddBoth(moved[i], asObjectId: i >= 40);
            harness.Move(moved[i], MovedAt(i));
        }

        await harness.SyncAsync();

        moved.Select(id => harness.Store[id]).Should().Equal(moved.Select((_, i) => MovedAt(i).UtcDateTime));
        harness.Deleted.Should().BeEmpty();
        harness.Upstream.IdReads.Should().HaveCount(requests);
    }

    /// <summary>A sync asks in at most five lists, and asks for no record alone that no list has asked for.</summary>
    [Fact]
    public async Task More_moved_records_than_one_sync_asks_for_move_over_the_next_ones()
    {
        var harness = new Harness("sgv");
        var moved = Ids('d', 130);
        foreach (var id in moved)
        {
            harness.AddBoth(id);
            harness.Move(id, StoredAt.AddDays(-10));
        }

        await harness.SyncAsync();
        harness.Republished.Should().BeEquivalentTo(moved[..100]);
        harness.Upstream.IdReads.Should().HaveCount(5);

        await harness.SyncAsync();
        harness.Republished.Should().BeEquivalentTo(moved);
        harness.Upstream.IdReads.Should().HaveCount(7);
    }

    /// <summary>
    /// The older rows are really gone, and an hour passes between two syncs, so the first ones may be asked for again
    /// before the moved ones had their turn.
    /// </summary>
    [Fact]
    public async Task Seventy_lost_records_do_not_keep_ten_moved_ones_behind_them_waiting()
    {
        var harness = new Harness("sgv", "15.0.6");
        foreach (var id in Ids('c', 70))
            harness.Store[id] = StoredAt.UtcDateTime.AddMinutes(-1);
        var moved = Ids('d', 10);
        foreach (var id in moved)
        {
            harness.AddBoth(id);
            harness.Move(id, StoredAt.AddDays(-10));
        }

        for (var sync = 0; sync < 8; sync++)
        {
            await harness.SyncAsync();
            harness.Clock.Advance(TimeSpan.FromMinutes(61));
        }

        harness.Republished.Should().BeEquivalentTo(moved);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The source holds only the newest record. Each missing one is asked for in a list, by a pattern and alone, then not
    /// again for six hours, and still counts as missing, so the search never brings the rows under the limit of the deletes.
    /// </summary>
    [Theory]
    [InlineData("sgv", "15.0.6")]
    [InlineData("sgv", "15.0.8")]
    [InlineData("exercise", "15.0.6")]
    [InlineData("exercise", "15.0.8")]
    public async Task Forty_records_the_source_lost_stay_however_many_syncs_search_for_them(string kind, string version)
    {
        var harness = new Harness(kind, version);
        var lost = Ids('d', 40);
        foreach (var id in lost)
            harness.Store[id] = StoredAt.UtcDateTime;

        for (var sync = 0; sync < 7; sync++)
            (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        lost.Should().OnlyContain(id => harness.Store[id] == StoredAt.UtcDateTime);
        harness.Upstream.IdReads.Should().HaveCount(
            52, "two lists, two patterns, each record alone and each group of five by its identifier");
    }

    private static bool AsksByIdentifier(string query) => query.Contains("find[identifier]", StringComparison.Ordinal);

    /// <summary>A harness of twelve moved records whose row has the key that the source holds as <c>identifier</c> alone.</summary>
    private static (Harness Harness, string[] Moved) WithManyMovedUnderIdentifier(string kind, string version = "15.0.8")
    {
        var harness = new Harness(kind, version);
        var moved = Ids('d', 12);
        var upstreamIds = Ids('e', 12);
        for (var i = 0; i < moved.Length; i++)
        {
            var key = moved[i];
            harness.Store[key] = StoredAt.UtcDateTime.AddMinutes(i);
            harness.Upstream.Add(upstreamIds[i], MovedAt(i), d =>
            {
                harness.Fill(d);
                d["identifier"] = key;
            });
        }

        return (harness, moved);
    }

    [Theory]
    [InlineData("sgv", "15.0.6")]
    [InlineData("sgv", "15.0.8")]
    [InlineData("exercise", "15.0.6")]
    [InlineData("exercise", "15.0.8")]
    public async Task Many_moved_records_the_source_holds_under_their_identifier_are_followed(string kind, string version)
    {
        var (harness, moved) = WithManyMovedUnderIdentifier(kind, version);
        var bound = kind == "sgv" ? "find[date][$gte]=0" : "find[created_at][$gte]=1970-01-01";

        for (var sync = 0; sync < 3; sync++)
        {
            var before = harness.Upstream.IdReads.Count(AsksByIdentifier);
            (await harness.SyncAsync()).Success.Should().BeTrue();
            (harness.Upstream.IdReads.Count(AsksByIdentifier) - before).Should().BeLessThanOrEqualTo(4);
        }

        harness.Upstream.IdReads.Where(q => AsksByIdentifier(q) && ListsIds(q)).Should().NotBeEmpty()
            .And.OnlyContain(q => q.Contains(bound), "the source searches a few days without a bound");
        harness.Republished.Should().BeEquivalentTo(moved);
        harness.Store.Keys.Should().NotContain(Ids('e', 12));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The find reads the whole collection, and the one of device statuses is the largest.</summary>
    [Fact]
    public async Task Many_missing_device_statuses_are_not_searched_for_by_identifier()
    {
        var (harness, _) = WithManyMovedUnderIdentifier("devicestatus");

        for (var sync = 0; sync < 3; sync++)
            (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().NotBeEmpty().And.NotContain(q => AsksByIdentifier(q));
        harness.Republished.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>An entries collection too slow for a field without an index still answers the finds by <c>_id</c>.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_search_by_identifier_that_is_cut_off_is_sent_again_after_six_hours_and_stops_no_search_by_id(string kind)
    {
        var (harness, _) = WithManyMovedUnderIdentifier(kind);
        var slow = 0;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!AsksByIdentifier(query))
                return;
            slow++;
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };
        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.AddBoth(Subject);
        harness.Move(Subject, StoredAt.AddDays(-10));
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Republished.Should().Equal(Subject);
        slow.Should().Be(1);
        harness.Clock.Advance(TimeSpan.FromHours(6));
        await harness.SyncAsync();
        slow.Should().Be(2);
    }

    /// <summary>
    /// Once the moved ones are gone from the window, the few left are under the limit of the deletes. No answer of the
    /// search deletes them: the later sync looks each up by id, and keeps all while that lookup fails.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task Records_the_search_did_not_find_are_deleted_only_after_a_later_sync_looks_each_up(string kind)
    {
        var harness = new Harness(kind);
        foreach (var id in Ids('c', 50))
            harness.AddBoth(id);
        foreach (var id in Ids('d', 33))
        {
            harness.AddBoth(id);
            harness.Move(id, StoredAt.AddDays(-10));
        }

        var gone = Ids('e', 7);
        foreach (var id in gone)
            harness.Store[id] = StoredAt.UtcDateTime;

        await harness.SyncAsync();
        harness.Republished.Should().BeEquivalentTo(Ids('d', 33));
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.IdReadAnswer = HttpStatusCode.BadGateway;
        await harness.SyncAsync();
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.IdReadAnswer = null;
        var before = harness.Upstream.IdReads.Count();
        await harness.SyncAsync();
        harness.Deleted.Should().BeEquivalentTo(gone);
        var asked = harness.Upstream.IdReads.Skip(before).ToList();
        gone.Should().OnlyContain(id => asked.Any(q => q.EndsWith($"find[_id]={id}", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task What_a_search_found_before_it_failed_moves_and_the_next_sync_goes_on_with_the_rest(string kind)
    {
        var (harness, moved) = WithManyMoved(kind);
        harness.Upstream.FailsWithBadGateway = q => q.Contains(moved[^1], StringComparison.Ordinal);

        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().HaveCount(12, "each find is tried once, and ten of the failed list are asked for alone");
        harness.Republished.Should().BeEquivalentTo(moved[..30]);

        harness.Upstream.FailsWithBadGateway = null;
        await harness.SyncAsync();
        harness.Republished.Should().BeEquivalentTo(moved);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A source that always refuses one list, or every pattern, still has its other moved records followed.</summary>
    [Theory]
    [InlineData("15.0.8", "[$in]", 1)]
    [InlineData("15.0.6", "[$regex]", 4)]
    public async Task A_find_that_always_fails_does_not_block_the_records_behind_it(string version, string refused, int syncs)
    {
        var (harness, moved) = WithManyMoved("sgv", version);
        harness.Upstream.FailsWithBadGateway = q => q.Contains(refused, StringComparison.Ordinal)
            && (version == "15.0.6" || q.Contains(moved[0], StringComparison.Ordinal));

        for (var sync = 0; sync < syncs; sync++)
            await harness.SyncAsync();
        if (version == "15.0.8")
        {
            harness.Republished.Should().BeEquivalentTo(moved[..10], "the refused list is asked for one by one");
            await harness.SyncAsync();
        }

        harness.Republished.Should().BeEquivalentTo(moved);
        harness.Deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task A_search_for_many_moved_records_that_does_not_end_is_cut_off_and_sent_again_after_an_hour(string kind)
    {
        var (harness, moved) = WithManyMoved(kind);
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!ListsIds(query))
                return;
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        (await harness.SyncAsync(alsoTreatments: kind == "sgv")).Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().ContainSingle();
        harness.Republished.Should().BeEmpty();
        if (kind == "sgv")
            harness.Upstream.OtherReads.Should().Contain(path => path.EndsWith("/treatments.json", StringComparison.Ordinal));

        harness.Upstream.BeforeAnswer = null;
        harness.Clock.Advance(TimeSpan.FromMinutes(50));
        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().ContainSingle();

        harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await harness.SyncAsync();
        harness.Republished.Should().BeEquivalentTo(moved);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A source that ignores the ids serves records nobody asked for, which move nothing and prove nothing.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("exercise")]
    public async Task Many_missing_records_stay_when_the_source_ignores_the_ids_it_is_asked_for(string kind)
    {
        var harness = new Harness(kind);
        foreach (var id in Ids('d', 40))
            harness.Store[id] = StoredAt.UtcDateTime;
        harness.Upstream.IgnoresIds = _ => true;

        for (var sync = 0; sync < 7; sync++)
            (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().NotBeEmpty();
        harness.Republished.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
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
    /// 15.0.8 finds a 24-hex string <c>_id</c> by no find, and the ids beside this one are all ObjectIds, so only the
    /// full page shows that the read may have left it out.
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
        private readonly RecordLookups _lookups = new();
        private readonly NightscoutConnectorConfiguration _config = new()
        {
            Url = $"https://{Guid.NewGuid():N}.ns.example",
            ApiSecret = "secret",
        };

        /// <param name="kind">The type of the entries, <c>exercise</c> for activities, or <c>devicestatus</c>.</param>
        /// <param name="version">The release the source runs.</param>
        public Harness(string kind, string version = "15.0.8")
        {
            _kind = kind;
            Upstream = new FakeNightscoutTreatments(version, IsEntry ? "entries" : IsActivity ? "activity" : kind) { Now = Now };
            foreach (var key in new[] { "EntriesFullReconcile", "ActivityFullReconcile" })
                State.Resume[key] = Now.UtcDateTime.AddMinutes(-20);
            Upstream.Add(Canary, Now.AddMinutes(-10), Fill);
            Store[Canary] = Now.UtcDateTime.AddMinutes(-10);
        }

        private bool IsActivity => _kind == "exercise";

        private bool IsEntry => !IsActivity && _kind != "devicestatus";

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
                case "devicestatus":
                    document["device"] = "pump";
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
                        IsActivity ? SyncDataType.Activity : IsEntry ? SyncDataType.Glucose : SyncDataType.DeviceStatus,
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

        private bool TryWrite(IEnumerable<DeviceStatus> batch) =>
            TryWrite(batch, d => DateTimeOffset.Parse(d.CreatedAt!, CultureInfo.InvariantCulture).UtcDateTime, _ => null);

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

            var device = new Mock<IDevicePublisher>();
            device
                .Setup(p => p.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now.UtcDateTime.AddMinutes(-10));
            device
                .Setup(p => p.PublishDeviceStatusAsync(
                    It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<DeviceStatus> batch, string _, WriteOrigin _, CancellationToken _) => TryWrite(batch));
            device
                .Setup(p => p.PublishRecentDeviceStatusAsync(
                    It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<DeviceStatus> batch, string _, WriteOrigin _, CancellationToken _) =>
                    TryWrite(batch) ? batch.Count() : (int?)null);
            device
                .Setup(p => p.GetStoredDeviceStatusIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) => StoredIn(from, to));
            device
                .Setup(p => p.DeleteDeviceStatusesAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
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
            publisher.Setup(p => p.Device).Returns(device.Object);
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
