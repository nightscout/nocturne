using System.Globalization;
using System.Net;
using System.Text.Json;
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
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// A stored treatment that the catch-up's window did not serve is asked for at any date before it is deleted: one the
/// source holds at another time moves there, and one it cannot be shown to have lost stays.
/// </summary>
public class NightscoutMovedTreatmentTests
{
    private const string Canary = "aaaaaaaaaaaaaaaaaaaaaaa1";
    private const string Subject = "aaaaaaaaaaaaaaaaaaaaaaa2";
    private const string HashedKey = "pump-history-42";
    private const string HashedUpstreamId = "bbbbbbbbbbbbbbbbbbbbbbb2";

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset StoredAt = Now.AddHours(-2);

    /// <summary>A find by <c>_id</c> as a string, or by a client key from the first date on.</summary>
    private static bool SearchesEveryDate(string query) =>
        query.Contains("find[_id][$regex]", StringComparison.Ordinal)
        || query.Contains("find[created_at][$gte]=1970-01-01", StringComparison.Ordinal);

    /// <summary>The move of 20 hours is a control: the crawl reads a time after now and stores it without any lookup.</summary>
    [Theory]
    [InlineData("15.0.6", -12)]
    [InlineData("15.0.8", -12)]
    [InlineData("15.0.6", -18)]
    [InlineData("15.0.8", -18)]
    [InlineData("15.0.6", -4000)]
    [InlineData("15.0.8", -4000)]
    [InlineData("15.0.8", 20)]
    public async Task A_treatment_moved_out_of_the_window_is_stored_at_its_new_time(string version, int hours)
    {
        var harness = new Harness(version);
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddHours(hours)));

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(0);
        harness.Store[Subject].Should().Be(StoredAt.AddHours(hours).UtcDateTime);
        harness.Deleted.Should().BeEmpty();
        harness.Upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dose_that_could_not_be_read_no_longer_stands_when_the_moved_treatment_can_be()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));
        var key = UnreadRecord.KeyOf(nameof(Treatment), Subject);
        harness.Unread.Standing[key] = new UnreadRecord(UnreadRecordKind.Insulin, key, StoredAt.UtcDateTime);

        await harness.SyncAsync();

        harness.Unread.Standing.Should().BeEmpty();
    }

    /// <summary>
    /// The treatment is outside the window when the crawl reads it, and near its stored time when it is looked up. 15.0.8
    /// finds a 24-hex string <c>_id</c> by no plain find, so the read around that time is the first to serve it, and the
    /// search of every date is not sent.
    /// </summary>
    [Fact]
    public async Task A_treatment_the_read_around_its_stored_time_finds_takes_its_new_time()
    {
        var harness = new Harness();
        harness.AddBoth(Subject, asObjectId: false);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));
        harness.Upstream.BeforeAnswer = (query, _) =>
        {
            if (query.EndsWith($"find[_id]={Subject}", StringComparison.Ordinal))
                harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddMinutes(-50)));
            return Task.CompletedTask;
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().NotContain(q => q.Contains("[$regex]", StringComparison.Ordinal));
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddMinutes(-50));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// A control for the lookups, which it does not reach: a sync with an end date deletes nothing, so the row waits for
    /// the catch-up, whose crawl reads the new time.
    /// </summary>
    [Fact]
    public async Task A_treatment_moved_past_the_end_of_a_ranged_sync_follows_in_the_catch_up_after_it()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, Now.AddMinutes(-1)));

        await harness.SyncAsync(new SyncRequest
        {
            From = Now.UtcDateTime.AddHours(-6),
            To = Now.UtcDateTime.AddHours(-1),
            DataTypes = [SyncDataType.CarbIntake],
        });
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);

        await harness.SyncAsync();
        harness.Store[Subject].Should().Be(Now.UtcDateTime.AddMinutes(-1));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// An <c>_id</c> an older release kept as a string, which a plain find casts and does not match, whether or not the
    /// treatments beside it have such an id. The one the source deleted goes.
    /// </summary>
    [Theory]
    [InlineData("15.0.6", false)]
    [InlineData("15.0.6", true)]
    [InlineData("15.0.8", false)]
    [InlineData("15.0.8", true)]
    public async Task A_moved_treatment_under_a_string_id_is_found_and_a_deleted_one_goes(string version, bool others)
    {
        const string gone = "dddddddddddddddddddddddd";
        var harness = new Harness(version);
        harness.AddBoth(Subject, asObjectId: false);
        harness.AddBoth("bbbbbbbbbbbbbbbbbbbbbbb3", asObjectId: !others);
        harness.Store[gone] = StoredAt.UtcDateTime;
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Deleted.Should().Equal(gone);
    }

    /// <summary>The source keeps a treatment Nocturne sent under an <c>_id</c> of its own, with the stored key as <c>identifier</c>.</summary>
    [Fact]
    public async Task A_moved_treatment_stored_under_the_key_write_back_sent_is_found_by_its_identifier_and_a_deleted_one_goes()
    {
        const string upstreamId = "bbbbbbbbbbbbbbbbbbbbbbb1";
        const string gone = "dddddddddddddddddddddddd";
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Store[gone] = StoredAt.UtcDateTime;
        harness.Upstream.Add(upstreamId, StoredAt.AddDays(-10), t =>
        {
            Carbs(t);
            t["identifier"] = Subject;
        });

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Store.Should().NotContainKey(upstreamId);
        harness.Deleted.Should().Equal(gone);
    }

    /// <summary>
    /// A treatment found under its own <c>_id</c> is no copy of its row, whatever key its <c>identifier</c> names: one its
    /// uploader gave it, the <c>_id</c> itself, or the hash of the <c>_id</c>.
    /// </summary>
    [Theory]
    [InlineData(Subject, "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f")]
    [InlineData(Subject, Subject)]
    [InlineData(HashedKey, null)]
    public async Task A_moved_treatment_under_its_own_id_keeps_its_row_whatever_its_identifier_is(string id, string? identifier)
    {
        var harness = new Harness();
        harness.GiveCanaryAUuid();
        harness.AddBoth(id, asObjectId: id == Subject);
        harness.Upstream.Edit(id, t =>
        {
            t["identifier"] = identifier ?? MongoObjectId.Coerce(id);
            MoveTo(t, StoredAt.AddDays(-10));
        });

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store[id].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The store cannot turn the hash back into the row's key at a time so far from the row. The row moves, and no second
    /// one is stored under the document's own <c>_id</c>. The hash of the second key looks like the start of a uuid.
    /// </summary>
    [Theory]
    [InlineData(HashedKey)]
    [InlineData("pump-history-55")]
    public async Task A_moved_treatment_that_names_its_row_by_a_hash_moves_that_row(string key)
    {
        var harness = new Harness();
        harness.AddHashed(StoredAt.AddHours(-40), key);

        await harness.SyncAsync();
        await harness.SyncAsync();

        harness.Store.Keys.Should().BeEquivalentTo(Canary, key);
        harness.Store[key].Should().Be(StoredAt.UtcDateTime.AddHours(-40));
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_moved_treatment_found_first_does_not_keep_a_hash_from_moving_its_row()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));
        harness.AddHashed(StoredAt.AddHours(-40));

        await harness.SyncAsync();

        harness.Store.Keys.Should().BeEquivalentTo(Canary, Subject, HashedKey);
        harness.Store[HashedKey].Should().Be(StoredAt.UtcDateTime.AddHours(-40));
    }

    /// <summary>
    /// The crawl reads the new time and stores the document under its own <c>_id</c>. The row under the key takes the
    /// new time and the crawl's copy goes, since the store resolves the hash to the key from then on.
    /// </summary>
    [Fact]
    public async Task A_treatment_the_crawl_stored_under_its_own_id_goes_once_the_row_its_hash_names_has_moved()
    {
        var harness = new Harness();
        harness.AddHashed(StoredAt.AddHours(40));

        await harness.SyncAsync();

        harness.Store.Keys.Should().BeEquivalentTo(Canary, HashedKey);
        harness.Store[HashedKey].Should().Be(StoredAt.UtcDateTime.AddHours(40));
        harness.Deleted.Should().Equal(HashedUpstreamId);
    }

    [Fact]
    public async Task The_copy_of_a_row_named_by_a_hash_stays_while_the_store_refuses_the_move()
    {
        var harness = new Harness { Refuses = HashedKey };
        harness.AddHashed(StoredAt.AddHours(40));

        (await harness.SyncAsync()).Success.Should().BeFalse();
        harness.Store.Keys.Should().BeEquivalentTo(Canary, HashedKey, HashedUpstreamId);
        harness.Store[HashedKey].Should().Be(StoredAt.UtcDateTime);
        harness.Deleted.Should().BeEmpty();

        harness.Refuses = null;
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Store.Keys.Should().BeEquivalentTo(Canary, HashedKey);
        harness.Store[HashedKey].Should().Be(StoredAt.UtcDateTime.AddHours(40));
    }

    /// <summary>A publish can succeed and write nothing, as for a row stored without a fingerprint.</summary>
    [Fact]
    public async Task The_copy_of_a_row_named_by_a_hash_stays_when_the_publish_did_not_move_the_row()
    {
        var harness = new Harness { LeavesAsStored = HashedKey };
        harness.AddHashed(StoredAt.AddHours(40));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store[HashedKey].Should().Be(StoredAt.UtcDateTime);
        harness.Store.Should().ContainKey(HashedUpstreamId);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A find by <c>_id</c> also serves a document with no time to read, which a publish would date now.</summary>
    [Theory]
    [InlineData("(unknown)")]
    [InlineData(null)]
    public async Task A_treatment_whose_time_cannot_be_read_keeps_its_row_and_its_time(string? createdAt)
    {
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => t["created_at"] = createdAt);

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => q.EndsWith($"find[_id]={Subject}", StringComparison.Ordinal));
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Republished.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The searches of every date are shared, so their number follows the groups of five and not the treatments.</summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(5, 3)]
    [InlineData(6, 6)]
    [InlineData(10, 6)]
    public async Task Treatments_the_source_deleted_are_deleted_in_one_sync_for_a_limited_number_of_searches(int missing, int searches)
    {
        var harness = new Harness();
        for (var i = 0; i < 50; i++)
            harness.AddBoth($"cccccccccccccccccccc{i:x4}");
        string[] gone = [.. Enumerable.Range(0, missing).Select(i => $"dddddddddddddddddddd{i:x4}")];
        foreach (var id in gone)
            harness.Store[id] = StoredAt.UtcDateTime;

        await harness.SyncAsync();

        harness.Deleted.Should().BeEquivalentTo(gone);
        harness.Upstream.IdReads.Count(SearchesEveryDate).Should().Be(searches);
    }

    /// <summary>As for entries: a list finds an ObjectId from 15.0.7 on, and before, ten move in each sync.</summary>
    [Theory]
    [InlineData("15.0.8", new[] { 2, 0 })]
    [InlineData("15.0.6", new[] { 14, 10, 10, 10, 0 })]
    public async Task Forty_moved_treatments_take_their_new_time_for_a_limited_number_of_requests(string version, int[] requests)
    {
        await MovesAllAsync(
            new Harness(version), [.. Enumerable.Range(0, 40).Select(i => $"dddddddddddddddddddd{i:x4}")], asObjectId: true, requests);
    }

    /// <summary>A uuid is stored as text, so a pattern finds it. No find names one alone, which 15.0.6 refuses.</summary>
    [Fact]
    public async Task Forty_moved_treatments_under_a_uuid_are_asked_for_by_a_pattern_alone()
    {
        await MovesAllAsync(
            new Harness("15.0.6"), [.. Enumerable.Range(0, 40).Select(i => $"aaaaaaaa-bbbb-4ccc-8ddd-{i:x12}")], asObjectId: false, [2, 0]);
    }

    private static async Task MovesAllAsync(Harness harness, string[] moved, bool asObjectId, int[] requests)
    {
        foreach (var id in moved)
        {
            harness.AddBoth(id, asObjectId);
            harness.Upstream.Edit(id, t => MoveTo(t, StoredAt.AddDays(-10)));
        }

        var sent = new List<int>();
        foreach (var _ in requests)
        {
            var before = harness.Upstream.IdReads.Count();
            (await harness.SyncAsync()).Success.Should().BeTrue();
            sent.Add(harness.Upstream.IdReads.Count() - before);
        }

        sent.Should().Equal(requests);
        moved.Should().OnlyContain(id => harness.Store[id] == StoredAt.UtcDateTime.AddDays(-10));
        harness.Republished.Should().BeEquivalentTo(moved, "each is written once");
        harness.Deleted.Should().BeEmpty();
        harness.Upstream.IdReads.Should().OnlyContain(q => q.Split("[$in]", StringSplitOptions.None).Length - 1 <= 20);
    }

    /// <summary>Twelve moved treatments whose row has the key that the source holds in <paramref name="field"/> alone.</summary>
    private static (Harness Harness, string[] Moved) WithManyMovedUnder(string field, string version = "15.0.8", bool objectIds = false)
    {
        var harness = new Harness(version);
        harness.Upstream.Edit(Canary, t => t["id"] = "5b0d6c1e-7a52-4d0e-9c1b-3f6a2e8d4c10");
        string[] keys = [.. Enumerable.Range(0, 12).Select(i => objectIds ? $"dddddddddddddddddddd{i:x4}" : $"aaaaaaaa-bbbb-4ccc-8ddd-{i:x12}")];
        foreach (var (i, key) in keys.Index())
        {
            harness.Store[key] = StoredAt.UtcDateTime.AddMinutes(i);
            harness.Upstream.Add($"eeeeeeeeeeeeeeeeeeee{i:x4}", StoredAt.AddDays(-10), t =>
            {
                Carbs(t);
                t[field] = key;
            });
        }

        return (harness, keys);
    }

    [Theory]
    [InlineData("identifier", "15.0.8", false)]
    [InlineData("identifier", "15.0.6", true)]
    [InlineData("identifier", "15.0.8", true)]
    [InlineData("id", "15.0.8", false)]
    public async Task Many_moved_treatments_the_source_holds_under_another_field_are_followed(string field, string version, bool objectIds)
    {
        var (harness, moved) = WithManyMovedUnder(field, version, objectIds);

        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Where(q => q.Contains("find[id]") || q.Contains("find[identifier]"))
            .Should().NotBeEmpty().And.OnlyContain(q => q.Contains("find[created_at][$gte]=1970-01-01"), "the source searches four days without a bound");
        for (var sync = 0; sync < 2; sync++)
            (await harness.SyncAsync()).Success.Should().BeTrue();

        var offered = field == "id" ? harness.Store.Keys.Where(k => k.StartsWith("eeee", StringComparison.Ordinal)) : harness.Republished;
        offered.Should().HaveCount(moved.Length);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>Neither field is indexed, so ten treatments a sync are asked for by them, and each not again for six hours.</summary>
    [Fact]
    public async Task Treatments_the_source_lost_are_searched_for_by_the_other_fields_ten_a_sync_and_once_a_period()
    {
        var harness = new Harness();
        for (var i = 0; i < 25; i++)
            harness.Store[$"aaaaaaaa-bbbb-4ccc-8ddd-{i:x12}"] = StoredAt.UtcDateTime;

        var sent = new List<int>();
        for (var sync = 0; sync < 5; sync++)
        {
            var before = harness.Upstream.IdReads.Count();
            await harness.SyncAsync();
            sent.Add(harness.Upstream.IdReads.Skip(before).Count(q => !q.Contains("find[_id]")));
        }

        sent.Should().Equal(4, 4, 2, 0, 0);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A source too slow for the fields without an index still answers the finds by <c>_id</c>.</summary>
    [Fact]
    public async Task A_search_by_the_other_fields_that_is_cut_off_stops_no_search_by_id()
    {
        var (harness, _) = WithManyMovedUnder("identifier");
        var slow = 0;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (query.Contains("find[_id]") || !query.Contains("1970-01-01"))
                return;
            slow++;
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };
        (await harness.SyncAsync()).Success.Should().BeTrue();

        const string late = "dddddddddddddddddddd0001";
        harness.AddBoth(late);
        harness.Upstream.Edit(late, t => MoveTo(t, StoredAt.AddDays(-10)));
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.SyncAsync();

        harness.Republished.Should().Equal(late);
        slow.Should().Be(1, "the slow search is not sent again for six hours");
        harness.Clock.Advance(TimeSpan.FromHours(6));
        harness.Upstream.BeforeAnswer = null;
        await harness.SyncAsync();
        harness.Republished.Should().HaveCountGreaterThan(1);
    }

    /// <summary>
    /// Only the hourly full check reads as far back as these treatments, and 15.0.6 finds an ObjectId only alone. A
    /// source that takes long over each is asked for fewer, and its search is not cut off.
    /// </summary>
    [Theory]
    [InlineData(0, 60, 20)]
    [InlineData(400, 13, 13)]
    [InlineData(700, 10, 10)]
    public async Task Treatments_only_the_full_check_sees_are_asked_for_many_at_a_time(int millisecondsEach, int first, int second)
    {
        var harness = new Harness("15.0.6");
        harness.State.Resume.Remove(harness.FullReconcileKey);
        for (var i = 0; i < 70; i++)
            harness.Store[$"cccccccccccccccccccc{i:x4}"] = Now.UtcDateTime.AddHours(-20);
        for (var i = 0; i < 10; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.Store[id] = Now.UtcDateTime.AddHours(-19);
            harness.Upstream.Add(id, Now.AddDays(-10), Carbs);
        }
        harness.Upstream.BeforeAnswer = (query, _) =>
        {
            if (query.Contains("find[_id]="))
                harness.Clock.Advance(TimeSpan.FromMilliseconds(millisecondsEach));
            return Task.CompletedTask;
        };

        var alone = new List<int>();
        for (var hour = 0; hour < 2; hour++)
        {
            var before = harness.Upstream.IdReads.Count();
            (await harness.SyncAsync()).Success.Should().BeTrue();
            alone.Add(harness.Upstream.IdReads.Skip(before).Count(q => q.Contains("find[_id]=")));
            harness.Clock.Advance(TimeSpan.FromMinutes(61));
        }

        alone.Should().Equal(first, second);
        if (millisecondsEach == 0)
            harness.Republished.Should().HaveCount(10);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A control: the lookups cost nothing while no row is missing.</summary>
    [Fact]
    public async Task A_sync_with_nothing_missing_looks_nothing_up()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().BeEmpty();
    }

    /// <summary>
    /// A control for the searches of every date, which are never sent here: the lookup of the canary is refused first.
    /// <see cref="A_treatment_stays_while_only_the_search_of_every_date_fails"/> covers them.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task A_treatment_stays_while_its_lookup_is_refused_and_goes_once_it_is_answered(HttpStatusCode status)
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.IdReadAnswer = status;

        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().NotBeEmpty();
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.IdReadAnswer = null;
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    [Fact]
    public async Task A_treatment_stays_while_only_the_search_of_every_date_fails()
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.FailsWithBadGateway = SearchesEveryDate;

        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => SearchesEveryDate(q));
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.FailsWithBadGateway = null;
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    /// <summary>
    /// The search runs until its request is cancelled, as on a source that reads its whole collection for it. It is cut off
    /// after ten seconds, so what follows in the sync still has its time.
    /// </summary>
    [Fact]
    public async Task A_search_of_every_date_that_does_not_end_is_cut_off_and_sent_again_only_after_six_hours()
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.State.Resume.Remove(harness.FullReconcileKey);
        bool? cutOffEarly = null;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!SearchesEveryDate(query))
                return;
            harness.Clock.Advance(TimeSpan.FromSeconds(9));
            cutOffEarly = ct.IsCancellationRequested;
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();

        cutOffEarly.Should().BeFalse();
        harness.Upstream.IdReads.Count(SearchesEveryDate).Should().Be(1, "it is tried once, and the first cut off ends them");
        harness.Deleted.Should().BeEmpty();
        harness.State.Resume.Should().ContainKey(harness.FullReconcileKey, "a held row does not make every sync a full one");

        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Count(SearchesEveryDate).Should().Be(1);
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.BeforeAnswer = null;
        harness.Clock.Advance(TimeSpan.FromHours(5));
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    /// <summary>The source answers the search with treatments that were not asked for, which proves nothing.</summary>
    [Fact]
    public async Task A_treatment_stays_when_the_source_ignores_the_id_in_a_search_of_every_date()
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.IgnoresIds = SearchesEveryDate;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Republished.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_moved_treatment_that_cannot_be_read_keeps_its_row_and_a_deleted_one_goes(bool asObjectId)
    {
        const string gone = "dddddddddddddddddddddddd";
        var harness = new Harness();
        harness.AddBoth(Subject, asObjectId);
        harness.Store[gone] = StoredAt.UtcDateTime;
        harness.Upstream.Edit(Subject, t =>
        {
            t["boluscalc"] = "synthetic text";
            MoveTo(t, StoredAt.AddDays(-10));
        });

        await harness.SyncAsync();

        harness.Deleted.Should().Equal(gone);
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
    }

    /// <summary>The row stays at its old time until the store takes the new one, which the next sync offers again.</summary>
    [Fact]
    public async Task A_moved_treatment_the_store_refuses_is_offered_again_by_the_next_sync()
    {
        var harness = new Harness { Refuses = Subject };
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));

        (await harness.SyncAsync()).Success.Should().BeFalse();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Deleted.Should().BeEmpty();

        harness.Refuses = null;
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
    }

    /// <summary>
    /// The row keeps the dose of a document that could not be read and is older than the window, so once its note is
    /// forgotten nothing asks for it again.
    /// </summary>
    [Fact]
    public async Task A_kept_dose_is_forgotten_only_once_its_readable_document_was_stored()
    {
        var storedAt = Now.AddHours(-30);
        var movedTo = Now.AddDays(-10);
        var harness = new Harness { Refuses = Subject };
        harness.Store[Subject] = storedAt.UtcDateTime;
        harness.Upstream.Add(Subject, movedTo, Carbs);
        harness.KeepDose(Subject, Subject, storedAt, Now.AddMinutes(-40));

        (await harness.SyncAsync()).Success.Should().BeFalse();
        harness.Store[Subject].Should().Be(storedAt.UtcDateTime);

        harness.Refuses = null;
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Store[Subject].Should().Be(movedTo.UtcDateTime);
        harness.State.Vendor.Should().NotContainKey("KeptDoses");
    }

    /// <summary>
    /// The store finds the row of such a document by its <c>syncIdentifier</c>, so the note is all that names the two
    /// together. It goes only once the document can be read.
    /// </summary>
    [Theory]
    [InlineData(-30, -1, true)]
    [InlineData(-30, -1, false)]
    [InlineData(-2, -120, true)]
    public async Task A_moved_document_of_a_kept_dose_is_offered_under_its_own_id_and_the_row_is_not_deleted(int rowHours, int documentHours, bool canBeRead)
    {
        const string documentId = "bbbbbbbbbbbbbbbbbbbbbbb4";
        var harness = new Harness();
        harness.Store[Subject] = Now.UtcDateTime.AddHours(rowHours);
        harness.KeepDose(Subject, documentId, Now.AddHours(rowHours), Now.AddHours(documentHours));
        harness.Upstream.Add(documentId, Now.AddDays(-10), t =>
        {
            Carbs(t);
            t["syncIdentifier"] = "synthetic-dose-1";
            if (!canBeRead)
                t["carbs"] = "2,5";
        });

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        harness.Republished.Should().Equal(documentId);
        harness.State.Vendor.ContainsKey("KeptDoses").Should().Be(!canBeRead);
    }

    /// <summary>15.0.6 answers a plain find of a uuid with an error, which would keep the row for good.</summary>
    [Fact]
    public async Task A_kept_dose_whose_document_had_an_upper_case_uuid_goes_with_that_document()
    {
        const string key = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.6");
        harness.GiveCanaryAUuid();
        harness.Store[key] = Now.UtcDateTime.AddHours(-30);
        harness.KeepDose(key, key.ToUpperInvariant(), Now.AddHours(-30), Now.AddHours(-1));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().Equal(key);
    }

    /// <summary>Both moved out of the window, but no further than the first finds reach, which serve them together.</summary>
    [Fact]
    public async Task Of_two_moved_copies_of_one_record_found_together_only_the_id_copy_moves_its_row()
    {
        var harness = new Harness();
        harness.AddBoth(Subject, asObjectId: false);
        harness.Upstream.Edit(Subject, t =>
        {
            t["identifier"] = Subject;
            MoveTo(t, Now.AddHours(-14.5));
        });
        harness.Upstream.Add("bbbbbbbbbbbbbbbbbbbbbbb3", Now.AddHours(-15), t =>
        {
            Carbs(t);
            t["identifier"] = Subject;
        });

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Republished.Should().Equal(Subject);
        harness.Store[Subject].Should().Be(Now.UtcDateTime.AddHours(-14.5));
    }

    [Fact]
    public async Task A_moved_treatment_under_a_string_id_takes_the_time_of_its_own_document_and_not_of_one_whose_uploader_id_names_it()
    {
        const string copy = "bbbbbbbbbbbbbbbbbbbbbbb3";
        var harness = new Harness();
        harness.AddBoth(Subject, asObjectId: false);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));
        harness.Upstream.Add(copy, StoredAt.AddDays(-9), t =>
        {
            Carbs(t);
            t["id"] = Subject;
        });

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Store.Should().NotContainKey(copy);
    }

    /// <summary>The window serves the record under its own <c>_id</c>; its copy, stored as a row too, moved out of it.</summary>
    [Fact]
    public async Task A_looked_up_copy_of_a_record_the_window_served_does_not_move_that_record()
    {
        const string copy = "bbbbbbbbbbbbbbbbbbbbbbb3";
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Store[copy] = StoredAt.UtcDateTime;
        harness.Upstream.Add(copy, StoredAt.AddDays(-10), t =>
        {
            Carbs(t);
            t["identifier"] = Subject;
        });

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => q.Contains(copy, StringComparison.Ordinal));
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Republished.Should().NotContain(Subject);
        harness.Deleted.Should().NotContain(Subject);
    }

    private static void Carbs(JsonObject treatment)
    {
        treatment["eventType"] = "Carb Correction";
        treatment["carbs"] = 12;
        treatment["enteredBy"] = "Loop";
    }

    private static void MoveTo(JsonObject treatment, DateTimeOffset at) =>
        treatment["created_at"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// A source and a store that hold a treatment of ten minutes ago, which the crawl serves. The last full check was
    /// 20 minutes ago, so a catch-up reads back a little over 12 hours.
    /// </summary>
    private sealed class Harness
    {
        private readonly RecordLookups _lookups = new();
        private readonly NightscoutConnectorConfiguration _config = new()
        {
            Url = $"https://{Guid.NewGuid():N}.ns.example",
            ApiSecret = "secret",
        };

        public Harness(string version = "15.0.8")
        {
            Upstream = new FakeNightscoutTreatments(version) { Now = Now };
            State.Resume[FullReconcileKey] = Now.UtcDateTime.AddMinutes(-20);
            Upstream.Add(Canary, Now.AddMinutes(-10), Carbs);
            Store[Canary] = Now.UtcDateTime.AddMinutes(-10);
        }

        public FakeNightscoutTreatments Upstream { get; }

        public FakeTimeProvider Clock { get; } = new(Now);

        public InMemoryConnectorStateStore State { get; } = new();

        public InMemoryUnreadRecordKeeper Unread { get; } = new();

        public string FullReconcileKey => "TreatmentsFullReconcile";

        /// <summary>The time of each stored treatment, by the id it is stored under.</summary>
        public Dictionary<string, DateTime> Store { get; } = new(StringComparer.Ordinal);

        public List<string> Deleted { get; } = [];

        /// <summary>The ids whose stored time a recent publish changed.</summary>
        public List<string> Republished { get; } = [];

        /// <summary>The id of the treatment the store refuses.</summary>
        public string? Refuses { get; set; }

        /// <summary>The id of the treatment the store accepts and does not write.</summary>
        public string? LeavesAsStored { get; init; }

        /// <summary>A treatment of two hours ago that the source and the store both hold.</summary>
        public void AddBoth(string id, bool asObjectId = true)
        {
            Upstream.Add(id, StoredAt, Carbs, asObjectId);
            Store[id] = StoredAt.UtcDateTime;
        }

        /// <summary>
        /// A row of two hours ago under <paramref name="key"/>, whose document of <paramref name="at"/> names it by the
        /// hash alone.
        /// </summary>
        public void AddHashed(DateTimeOffset at, string key = HashedKey)
        {
            GiveCanaryAUuid();
            Store[key] = StoredAt.UtcDateTime;
            Upstream.Add(HashedUpstreamId, at, t =>
            {
                Carbs(t);
                t["identifier"] = MongoObjectId.Coerce(key);
            });
        }

        /// <summary>A key that is not an ObjectId is looked up only while the source serves another such key.</summary>
        public void GiveCanaryAUuid() => Upstream.Edit(Canary, t => t["id"] = "5b0d6c1e-7a52-4d0e-9c1b-3f6a2e8d4c10");

        /// <summary>
        /// An earlier sync noted that the row <paramref name="id"/> keeps a dose, whose document it read at
        /// <paramref name="documentAt"/>.
        /// </summary>
        public void KeepDose(string id, string sourceId, DateTimeOffset storedAt, DateTimeOffset documentAt)
        {
            State.Resume["KeptDosesRecorded"] = Now.UtcDateTime.AddHours(-1);
            State.Vendor["KeptDoses"] = JsonSerializer.SerializeToNode(new[]
            {
                new { Id = id, SourceId = sourceId, StoredAt = storedAt.UtcDateTime, DocumentAt = documentAt.UtcDateTime },
            })!;
        }

        public Task<SyncResult> SyncAsync(SyncRequest? request = null) =>
            NewService().SyncDataAsync(
                request ?? new SyncRequest { From = Now.UtcDateTime.AddMinutes(-5), DataTypes = [SyncDataType.CarbIntake] },
                _config, CancellationToken.None);

        private bool TryWrite(IEnumerable<Treatment> batch)
        {
            var treatments = batch.ToList();
            if (treatments.Any(t => t.Id == Refuses))
                return false;

            foreach (var treatment in treatments.Where(t => t.Id != LeavesAsStored))
            {
                var id = treatment.UpstreamIdentifier is { } key && Store.ContainsKey(key) ? key : treatment.Id!;
                var at = DateTimeOffset.Parse(treatment.CreatedAt!, CultureInfo.InvariantCulture).UtcDateTime;
                if (Store.TryGetValue(id, out var stored) && stored == at)
                    continue;
                Store[id] = at;
                Republished.Add(id);
            }

            return true;
        }

        private NightscoutConnectorService NewService()
        {
            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now.UtcDateTime.AddMinutes(-10));
            treatments
                .Setup(p => p.PublishTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => TryWrite(batch));
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) =>
                    TryWrite(batch) ? batch.Count() : (int?)null);
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) =>
                    Store.Where(s => s.Value >= from && s.Value <= to).ToDictionary(s => s.Key, s => s.Value));
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            treatments
                .Setup(p => p.GetClosedSpanTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            treatments
                .Setup(p => p.DeleteTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) =>
                {
                    foreach (var id in ids)
                        Store.Remove(id);
                    Deleted.AddRange(ids);
                    return ids.Count;
                });

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
            publisher.Setup(p => p.State).Returns(State);
            publisher.Setup(p => p.Unread).Returns(Unread);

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
