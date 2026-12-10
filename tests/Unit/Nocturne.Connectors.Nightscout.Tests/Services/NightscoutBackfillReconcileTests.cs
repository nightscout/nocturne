using System.Globalization;
using System.Net;
using System.Text;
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
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// Glucose, device status and activity resume from the newest stored time, so a record the source
/// receives after a newer one (CGM readings backfilled once the signal returns, activity a health app
/// syncs hours late) sits below the cursor. The catch-up hands what its read returned below the
/// cursor to the publisher's recent path, which writes only what is not already stored. Once an hour
/// the entries and activity reads reach 72 hours back, and stored rows they lack are deleted once the
/// source confirms them gone.
/// </summary>
public class NightscoutBackfillReconcileTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = Now.AddMinutes(-30);

    private const string NewId = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string GoneId = "65f1a2b3c4d5e6f7a8b9c0d2";

    [Fact]
    public async Task A_cgm_reading_backfilled_below_the_cursor_goes_to_the_recent_path()
    {
        var harness = new Harness { Entries = [Sgv("sgv-new", Now.AddMinutes(-2)), Sgv("sgv-backfilled", Now.AddHours(-3))] };

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeTrue();
        harness.Crawled.Select(e => e.Id).Should().Equal("sgv-new");
        harness.RecentEntries.Select(e => e.Id).Should().Equal("sgv-backfilled");
        harness.RecentEntries.Should().OnlyContain(e => e.DataSource == "nightscout-connector");
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(2);
    }

    [Fact]
    public async Task The_entries_read_reaches_the_reconcile_window_below_the_cursor()
    {
        var harness = new Harness { Entries = [Sgv("sgv-new", Now.AddMinutes(-2))] };

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.LowerBounds("entries").Should().Contain(
            new DateTimeOffset(From.AddHours(-13)).ToUnixTimeMilliseconds().ToString(),
            "entries are read on their own time, so the read has to reach 12 h plus the margin below the cursor itself");
    }

    [Fact]
    public async Task A_reading_below_the_reconcile_window_is_left_alone()
    {
        var harness = new Harness { Entries = [Sgv("sgv-new", Now.AddMinutes(-2)), Sgv("sgv-old", From.AddHours(-14))] };

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.Crawled.Select(e => e.Id).Should().Equal("sgv-new");
        harness.RecentEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_recent_write_fails_the_glucose_sync()
    {
        var harness = new Harness
        {
            Entries = [Sgv("sgv-new", Now.AddMinutes(-2)), Sgv("sgv-backfilled", Now.AddHours(-3))],
            RecentWriteFails = true,
        };

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task An_hourly_full_reconcile_reads_entries_72_hours_back_and_records_it()
    {
        var harness = new Harness
        {
            LastFullReconcile = Now.AddHours(-2),
            Entries = [Sgv("sgv-new", Now.AddMinutes(-2)), Sgv("sgv-edited", Now.AddDays(-2))],
        };

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeTrue();
        harness.LowerBounds("entries").Should().Contain(
            new DateTimeOffset(Now.AddHours(-73)).ToUnixTimeMilliseconds().ToString(),
            "the full reconcile reaches 72 h plus the margin below now");
        harness.RecentEntries.Select(e => e.Id).Should().Equal("sgv-edited");
        harness.FullReconcileRecorded.Should().Equal(Now);
    }

    [Fact]
    public async Task Within_the_hour_the_entries_read_stays_12_hours_below_the_cursor()
    {
        var harness = new Harness { Entries = [Sgv("sgv-new", Now.AddMinutes(-2)), Sgv("sgv-edited", Now.AddDays(-2))] };

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.RecentEntries.Should().BeEmpty();
        harness.FullReconcileRecorded.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_recent_write_records_no_full_reconcile()
    {
        var harness = new Harness
        {
            LastFullReconcile = null,
            Entries = [Sgv("sgv-new", Now.AddMinutes(-2)), Sgv("sgv-edited", Now.AddDays(-2))],
            RecentWriteFails = true,
        };

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeFalse();
        harness.FullReconcileRecorded.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_the_source_no_longer_has_is_deleted_once_a_lookup_confirms_it()
    {
        var harness = FullReconcileWithAGoneEntry();

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeTrue();
        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([GoneId]);
        harness.DeletedFrom.Should().Equal("nightscout-connector");
    }

    [Fact]
    public async Task An_entry_the_lookup_finds_is_not_deleted()
    {
        var harness = FullReconcileWithAGoneEntry(alsoUpstream: [GoneId]);

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.Lookups.Should().Contain(GoneId);
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_that_cannot_find_what_it_just_returned_deletes_nothing()
    {
        var harness = FullReconcileWithAGoneEntry(lookupFindsNothing: true);

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.Lookups.Should().Equal(NewId);
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_lookup_deletes_nothing_and_leaves_the_sync_succeeding()
    {
        var harness = FullReconcileWithAGoneEntry(lookupFails: true);

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeTrue();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_id_that_is_not_an_object_id_is_never_looked_up()
    {
        var harness = new Harness
        {
            LastFullReconcile = null,
            Entries = [Sgv(NewId, Now.AddMinutes(-2))],
            Stored = new() { [NewId] = Now.AddMinutes(-2), ["sgv-legacy"] = Now.AddDays(-2) },
        };

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.Lookups.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task More_missing_entries_than_a_sync_may_look_up_deletes_nothing()
    {
        var stored = Enumerable.Range(0, 11)
            .ToDictionary(i => $"65f1a2b3c4d5e6f7a8b9c1{i:x2}", i => Now.AddHours(-10 - i));
        stored[NewId] = Now.AddMinutes(-2);
        var harness = new Harness { LastFullReconcile = null, Entries = [Sgv(NewId, Now.AddMinutes(-2))], Stored = stored };

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.Lookups.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_no_find_by_id_reaches_is_kept_when_the_read_around_it_finds_it()
    {
        var harness = FullReconcileWithAGoneEntry();
        harness.RangeOnly[GoneId] = Now.AddDays(-2);

        await harness.SyncAsync(SyncDataType.Glucose);

        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_entries_read_deletes_nothing()
    {
        var harness = new Harness
        {
            LastFullReconcile = null,
            Entries = [Sgv(NewId, Now.AddMinutes(-2))],
            Stored = new() { [NewId] = Now.AddMinutes(-2), [GoneId] = Now.AddDays(-2) },
            ReadFails = true,
        };

        var result = await harness.SyncAsync(SyncDataType.Glucose);

        result.Success.Should().BeFalse();
        harness.Lookups.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
        harness.FullReconcileRecorded.Should().BeEmpty();
    }

    private static Harness FullReconcileWithAGoneEntry(
        string[]? alsoUpstream = null, bool lookupFindsNothing = false, bool lookupFails = false) => new()
    {
        LastFullReconcile = null,
        Entries = [Sgv(NewId, Now.AddMinutes(-2))],
        Stored = new() { [NewId] = Now.AddMinutes(-2), [GoneId] = Now.AddDays(-2) },
        AlsoUpstream = alsoUpstream ?? [],
        LookupFindsNothing = lookupFindsNothing,
        LookupFails = lookupFails,
    };

    [Fact]
    public async Task A_ranged_sync_reads_only_its_range_and_reconciles_nothing()
    {
        var harness = new Harness { Entries = [Sgv("sgv-new", Now.AddMinutes(-2))] };

        await harness.SyncAsync(SyncDataType.Glucose, to: Now);

        harness.LowerBounds("entries").Should().Equal(new DateTimeOffset(From).ToUnixTimeMilliseconds().ToString());
        harness.RecentEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_status_uploaded_late_below_the_cursor_goes_to_the_recent_path()
    {
        var harness = new Harness
        {
            DeviceStatuses = [Status("ds-new", Now.AddMinutes(-2)), Status("ds-late", Now.AddHours(-3))],
        };

        var result = await harness.SyncAsync(SyncDataType.DeviceStatus);

        result.Success.Should().BeTrue();
        harness.CrawledStatuses.Select(d => d.Id).Should().Equal("ds-new");
        harness.RecentStatuses.Select(d => d.Id).Should().Equal("ds-late");
        harness.LowerBounds("devicestatus").Should().ContainSingle().Which.Should().Be($"{From.AddHours(-14):o}",
            "the created_at read already reaches past the reconcile window, so it is not extended");
    }

    [Fact]
    public async Task Activity_uploaded_late_below_the_cursor_goes_to_the_recent_path()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-late", Now.AddHours(-3))],
        };

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeTrue();
        harness.CrawledActivities.Select(a => a.Id).Should().Equal("act-new");
        harness.RecentActivities.Select(a => a.Id).Should().Equal("act-late");
        harness.RecentSource.Should().Be("nightscout-connector");
        harness.CrawledActivities.Concat(harness.RecentActivities).Should().OnlyContain(a => a.DataSource == "nightscout-connector");
        result.ItemsSynced[SyncDataType.Activity].Should().Be(2);
        harness.LowerBounds("activity").Should().ContainSingle().Which.Should().Be($"{From.AddHours(-14):o}",
            "the created_at read already reaches past the reconcile window, so it is not extended");
    }

    [Fact]
    public async Task Activity_below_the_reconcile_window_is_left_alone()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-old", From.AddHours(-14))],
        };

        await harness.SyncAsync(SyncDataType.Activity);

        harness.CrawledActivities.Select(a => a.Id).Should().Equal("act-new");
        harness.RecentActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task Activity_without_an_id_is_not_reconciled()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout(null, Now.AddHours(-3))],
        };

        await harness.SyncAsync(SyncDataType.Activity);

        harness.RecentActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_recent_activity_write_fails_the_activity_sync()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-late", Now.AddHours(-3))],
            RecentWriteFails = true,
        };

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_activity_crawl_reconciles_nothing()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-late", Now.AddHours(-3))],
            CrawlWriteFails = true,
        };

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeFalse();
        harness.RecentActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task A_ranged_activity_sync_reconciles_nothing()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-late", Now.AddHours(-3))],
        };

        await harness.SyncAsync(SyncDataType.Activity, to: Now);

        harness.RecentActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task An_hourly_full_reconcile_reads_activity_72_hours_back_and_records_it()
    {
        var harness = new Harness
        {
            LastFullReconcile = Now.AddHours(-2),
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-edited", Now.AddDays(-2))],
        };

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeTrue();
        harness.LowerBounds("activity").Should().Contain($"{Now.AddHours(-73) - BackwardTimePager.CreatedAtOffsetEnvelope:o}",
            "the full reconcile reaches 72 h plus the margin below now, and the created_at read its envelope below that");
        harness.CrawledActivities.Select(a => a.Id).Should().Equal("act-new");
        harness.RecentActivities.Select(a => a.Id).Should().Equal("act-edited");
        harness.ActivityFullReconcileRecorded.Should().Equal(Now);
        harness.FullReconcileRecorded.Should().BeEmpty("each family records its own full reconcile");
    }

    [Fact]
    public async Task Within_the_hour_activity_edited_days_ago_is_left_alone()
    {
        var harness = new Harness
        {
            Activities = [Workout("act-new", Now.AddMinutes(-2)), Workout("act-edited", Now.AddDays(-2))],
            StoredActivities = new() { [GoneId] = Now.AddDays(-2) },
        };

        await harness.SyncAsync(SyncDataType.Activity);

        harness.RecentActivities.Should().BeEmpty();
        harness.Lookups.Should().BeEmpty();
        harness.ActivityFullReconcileRecorded.Should().BeEmpty();
    }

    [Fact]
    public async Task An_activity_the_source_no_longer_has_is_deleted_once_a_lookup_confirms_it()
    {
        var harness = FullReconcileWithAGoneActivity();

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeTrue();
        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.LookupUrls.Should().OnlyContain(u => !u.Contains("find[created_at]", StringComparison.Ordinal),
            "an activity's stored time can come from its timestamp, so the lookup by id is not bounded by created_at");
        harness.DeletedActivities.Should().ContainSingle().Which.Should().BeEquivalentTo([GoneId]);
        harness.Deleted.Should().BeEmpty();
        harness.DeletedFrom.Should().Equal("nightscout-connector");
        harness.ActivityFullReconcileRecorded.Should().Equal(Now);
    }

    [Fact]
    public async Task An_activity_the_lookup_finds_is_not_deleted()
    {
        var harness = FullReconcileWithAGoneActivity(alsoUpstream: [GoneId]);

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().Contain(GoneId);
        harness.DeletedActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_that_cannot_find_an_activity_it_just_returned_deletes_none()
    {
        var harness = FullReconcileWithAGoneActivity(lookupFindsNothing: true);

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().Equal(NewId);
        harness.DeletedActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_activity_lookup_deletes_nothing_and_leaves_the_sync_succeeding()
    {
        var harness = FullReconcileWithAGoneActivity(lookupFails: true);

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeTrue();
        harness.DeletedActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task An_activity_no_find_by_id_reaches_is_kept_when_the_read_around_it_finds_it()
    {
        var harness = FullReconcileWithAGoneActivity();
        harness.RangeOnlyActivities[GoneId] = (Now.AddDays(-2), null);
        harness.RangeOnlyActivities["65f1a2b3c4d5e6f7a8b9c0d3"] = (Now.AddDays(-2).AddMinutes(5), null);

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.DeletedActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task An_activity_no_find_by_id_reaches_is_kept_when_its_created_at_is_hours_after_its_timestamp()
    {
        var harness = FullReconcileWithAGoneActivity();
        var stored = harness.StoredActivities[GoneId];
        harness.RangeOnlyActivities[GoneId] = (stored.AddHours(3), stored);

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.DeletedActivities.Should().BeEmpty("the stored time is the activity's timestamp, not its created_at");
    }

    [Fact]
    public async Task An_activity_no_find_by_id_reaches_is_kept_when_its_created_at_is_the_upload_time()
    {
        var harness = FullReconcileWithAGoneActivity();
        harness.RangeOnlyActivities[GoneId] = (Now.AddMinutes(-40), harness.StoredActivities[GoneId]);

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.DeletedActivities.Should().BeEmpty("an upload's created_at after its timestamp is inside the read");
    }

    [Fact]
    public async Task An_activity_no_find_by_id_reaches_is_kept_when_its_created_at_is_within_the_margin_before_its_timestamp()
    {
        var harness = FullReconcileWithAGoneActivity();
        var stored = harness.StoredActivities[GoneId];
        harness.RangeOnlyActivities[GoneId] = (stored.AddMinutes(-30), stored);

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().Equal(NewId, GoneId);
        harness.DeletedActivities.Should().BeEmpty("the read starts one margin before the stored time");
    }

    [Fact]
    public async Task A_stored_activity_id_that_is_not_an_object_id_is_never_looked_up()
    {
        var harness = new Harness
        {
            LastFullReconcile = null,
            Activities = [Workout(NewId, Now.AddMinutes(-2))],
            StoredActivities = new() { [NewId] = Now.AddMinutes(-2), ["act-legacy"] = Now.AddDays(-2) },
        };

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().BeEmpty();
        harness.DeletedActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_activity_older_than_the_reconcile_window_is_left_alone()
    {
        var harness = new Harness
        {
            LastFullReconcile = null,
            Activities = [Workout(NewId, Now.AddMinutes(-2))],
            StoredActivities = new() { [NewId] = Now.AddMinutes(-2), [GoneId] = Now.AddHours(-80) },
        };

        await harness.SyncAsync(SyncDataType.Activity);

        harness.Lookups.Should().BeEmpty();
        harness.DeletedActivities.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_activity_read_deletes_nothing()
    {
        var harness = new Harness
        {
            LastFullReconcile = null,
            Activities = [Workout(NewId, Now.AddMinutes(-2))],
            StoredActivities = new() { [NewId] = Now.AddMinutes(-2), [GoneId] = Now.AddDays(-2) },
            ReadFails = true,
        };

        var result = await harness.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeFalse();
        harness.Lookups.Should().BeEmpty();
        harness.DeletedActivities.Should().BeEmpty();
        harness.ActivityFullReconcileRecorded.Should().BeEmpty();
    }

    private static Harness FullReconcileWithAGoneActivity(
        string[]? alsoUpstream = null, bool lookupFindsNothing = false, bool lookupFails = false) => new()
        {
            LastFullReconcile = null,
            Activities = [Workout(NewId, Now.AddMinutes(-2))],
            StoredActivities = new() { [NewId] = Now.AddMinutes(-2), [GoneId] = Now.AddDays(-2) },
            AlsoUpstream = alsoUpstream ?? [],
            LookupFindsNothing = lookupFindsNothing,
            LookupFails = lookupFails,
        };

    private static string Workout(string? id, DateTime at, DateTime? timestamp = null)
    {
        var idField = id is null ? "" : $"\"_id\":\"{id}\",";
        var timestampField = timestamp is { } t ? $"\"timestamp\":{new DateTimeOffset(t).ToUnixTimeMilliseconds()}," : "";
        return $$"""{{{idField}}{{timestampField}}"type":"exercise","duration":30,"created_at":"{{at:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}}"}""";
    }

    private static string Sgv(string id, DateTime at) =>
        $$"""{"_id":"{{id}}","type":"sgv","sgv":120,"date":{{new DateTimeOffset(at).ToUnixTimeMilliseconds()}},"mills":{{new DateTimeOffset(at).ToUnixTimeMilliseconds()}}}""";

    private static string Status(string id, DateTime at) =>
        $$"""{"_id":"{{id}}","device":"loop://iPhone","created_at":"{{at:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}}"}""";

    private sealed class Harness : HttpMessageHandler
    {
        private const string Url = "https://nightscout.example.com";

        private readonly NightscoutLookups _lookups = new();
        private int _activityReads;

        public string[] Entries { get; init; } = [];
        public string[] DeviceStatuses { get; init; } = [];
        public string[] Activities { get; init; } = [];
        public bool RecentWriteFails { get; init; }
        public bool CrawlWriteFails { get; init; }

        /// <summary>
        /// When the last full entries and activity reconciles ran; by default within the hour, so the read stays
        /// 12 h below the cursor.
        /// </summary>
        public DateTime? LastFullReconcile { get; init; } = Now.AddMinutes(-10);

        /// <summary>The entry ids this connector holds, each with its stored time.</summary>
        public Dictionary<string, DateTime> Stored { get; init; } = [];

        /// <summary>The activity ids this connector holds, each with its stored time.</summary>
        public Dictionary<string, DateTime> StoredActivities { get; init; } = [];

        /// <summary>Ids a lookup finds although the read did not return them.</summary>
        public string[] AlsoUpstream { get; init; } = [];
        public bool LookupFindsNothing { get; init; }
        public bool LookupFails { get; init; }
        public bool ReadFails { get; init; }

        /// <summary>
        /// Entries no find by id reaches and the paged read stepped past, each with its time: only a read
        /// of the two hours around one returns it.
        /// </summary>
        public Dictionary<string, DateTime> RangeOnly { get; } = [];

        /// <summary>
        /// Activities no find by id reaches and the crawl's read stepped past, each with its created_at and,
        /// when it has one, its timestamp: only a later read of a range holding its created_at returns it.
        /// </summary>
        public Dictionary<string, (DateTime CreatedAt, DateTime? Timestamp)> RangeOnlyActivities { get; } = [];

        public List<string> Lookups { get; } = [];
        public List<string> LookupUrls { get; } = [];
        public List<IReadOnlySet<string>> Deleted { get; } = [];
        public List<IReadOnlySet<string>> DeletedActivities { get; } = [];
        public List<string> DeletedFrom { get; } = [];
        public List<DateTime?> FullReconcileRecorded { get; } = [];
        public List<DateTime?> ActivityFullReconcileRecorded { get; } = [];

        public List<Entry> Crawled { get; } = [];
        public List<Entry> RecentEntries { get; } = [];
        public List<DeviceStatus> CrawledStatuses { get; } = [];
        public List<DeviceStatus> RecentStatuses { get; } = [];
        public List<Activity> CrawledActivities { get; } = [];
        public List<Activity> RecentActivities { get; } = [];
        public string? RecentSource { get; private set; }
        private List<string> Urls { get; } = [];

        public IEnumerable<string> LowerBounds(string collection) => Urls
            .Where(u => u.Contains($"/api/v1/{collection}.json?count=1000", StringComparison.Ordinal))
            .Select(u => Regex.Match(u, @"find\[(?:date|created_at)\]\[\$gte\]=([^&]+)"))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value);

        public Task<SyncResult> SyncAsync(SyncDataType type, DateTime? to = null) =>
            NewService().SyncDataAsync(
                new SyncRequest { From = From, To = to, DataTypes = [type] },
                new NightscoutConnectorConfiguration { Url = Url, ApiSecret = "secret" },
                CancellationToken.None);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            Urls.Add(url);
            var lookup = Regex.Match(url, @"/api/v1/(entries|activity)\.json\?.*find\[_id\]=(.+)$");
            if (lookup.Success)
            {
                var (isActivity, id) = (lookup.Groups[1].Value == "activity", lookup.Groups[2].Value);
                Lookups.Add(id);
                LookupUrls.Add(url);
                if (LookupFails)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                var found = !LookupFindsNothing
                            && (AlsoUpstream.Contains(id)
                                || (isActivity ? Activities : Entries).Any(doc => doc.Contains($"\"_id\":\"{id}\"", StringComparison.Ordinal)));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        found ? $"[{(isActivity ? Workout(id, Now) : Sgv(id, Now))}]" : "[]", Encoding.UTF8, "application/json"),
                });
            }

            if (ReadFails && Regex.IsMatch(url, @"/api/v1/(entries|activity)\.json\?count=1000"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            var docs = url.Contains("/api/v1/entries.json?count=1000", StringComparison.Ordinal) ? [.. Entries, .. AroundOnly(url)]
                : url.Contains("/api/v1/devicestatus.json", StringComparison.Ordinal) ? DeviceStatuses
                : url.Contains("/api/v1/activity.json", StringComparison.Ordinal) ? [.. Activities, .. ActivitiesAroundOnly(url)]
                : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"[{string.Join(",", docs)}]", Encoding.UTF8, "application/json"),
            });
        }

        private IEnumerable<string> AroundOnly(string url)
        {
            var gte = Regex.Match(url, @"find\[date\]\[\$gte\]=(\d+)");
            var lte = Regex.Match(url, @"find\[date\]\[\$lte\]=(\d+)");
            if (!gte.Success || !lte.Success)
                return [];

            var (from, to) = (long.Parse(gte.Groups[1].Value), long.Parse(lte.Groups[1].Value));
            if (to - from > (long)TimeSpan.FromHours(2).TotalMilliseconds)
                return [];

            return RangeOnly
                .Where(r => new DateTimeOffset(r.Value).ToUnixTimeMilliseconds() is var at && at >= from && at <= to)
                .Select(r => Sgv(r.Key, r.Value));
        }

        /// <summary>
        /// <see cref="RangeOnlyActivities"/> within the read's created_at range, for every activity read but
        /// the first, which is the crawl's.
        /// </summary>
        private IEnumerable<string> ActivitiesAroundOnly(string url)
        {
            if (_activityReads++ == 0)
                return [];

            var gte = Regex.Match(url, @"find\[created_at\]\[\$gte\]=([^&]+)");
            var lte = Regex.Match(url, @"find\[created_at\]\[\$lte\]=([^&]+)");
            if (!gte.Success)
                return [];

            var from = DateTimeOffset.Parse(gte.Groups[1].Value, CultureInfo.InvariantCulture).UtcDateTime;
            var to = lte.Success ? DateTimeOffset.Parse(lte.Groups[1].Value, CultureInfo.InvariantCulture).UtcDateTime : DateTime.MaxValue;
            return RangeOnlyActivities
                .Where(r => r.Value.CreatedAt >= from && r.Value.CreatedAt <= to)
                .Select(r => Workout(r.Key, r.Value.CreatedAt, r.Value.Timestamp));
        }

        private NightscoutConnectorService NewService()
        {
            var glucose = new Mock<IGlucosePublisher>();
            glucose
                .Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(From);
            glucose
                .Setup(p => p.PublishEntriesAsync(
                    It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Entry>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Crawled.AddRange(batch))
                .ReturnsAsync(true);
            glucose
                .Setup(p => p.PublishRecentEntriesAsync(
                    It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Entry>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => RecentEntries.AddRange(batch))
                .ReturnsAsync((IEnumerable<Entry> batch, string _, WriteOrigin _, CancellationToken _) =>
                    RecentWriteFails ? (int?)null : batch.Count());
            glucose
                .Setup(p => p.GetStoredEntryIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) =>
                    Stored.Where(s => s.Value >= from && s.Value <= to).ToDictionary(s => s.Key, s => s.Value));
            glucose
                .Setup(p => p.DeleteEntriesAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, IReadOnlySet<string>, CancellationToken>((source, ids, _) =>
                {
                    DeletedFrom.Add(source);
                    Deleted.Add(ids);
                })
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) => ids.Count);

            var device = new Mock<IDevicePublisher>();
            device
                .Setup(p => p.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now);
            device
                .Setup(p => p.PublishDeviceStatusAsync(
                    It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<DeviceStatus>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => CrawledStatuses.AddRange(batch))
                .ReturnsAsync(true);
            device
                .Setup(p => p.PublishRecentDeviceStatusAsync(
                    It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<DeviceStatus>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => RecentStatuses.AddRange(batch))
                .ReturnsAsync((IEnumerable<DeviceStatus> batch, string _, WriteOrigin _, CancellationToken _) =>
                    RecentWriteFails ? (int?)null : batch.Count());

            var metadata = new Mock<IMetadataPublisher>();
            metadata
                .Setup(p => p.GetLatestActivityTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now);
            metadata
                .Setup(p => p.PublishActivityAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Activity>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => CrawledActivities.AddRange(batch))
                .ReturnsAsync(!CrawlWriteFails);
            metadata
                .Setup(p => p.PublishRecentActivityAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Activity>, string, WriteOrigin, CancellationToken>((batch, source, _, _) =>
                {
                    RecentActivities.AddRange(batch);
                    RecentSource = source;
                })
                .ReturnsAsync((IEnumerable<Activity> batch, string _, WriteOrigin _, CancellationToken _) =>
                    RecentWriteFails ? (int?)null : batch.Count());
            metadata
                .Setup(p => p.GetStoredActivityIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) =>
                    StoredActivities.Where(s => s.Value >= from && s.Value <= to).ToDictionary(s => s.Key, s => s.Value));
            metadata
                .Setup(p => p.DeleteActivityAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, IReadOnlySet<string>, CancellationToken>((source, ids, _) =>
                {
                    DeletedFrom.Add(source);
                    DeletedActivities.Add(ids);
                })
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) => ids.Count);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Device).Returns(device.Object);
            publisher.Setup(p => p.Treatments).Returns(Mock.Of<ITreatmentPublisher>());
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.State).Returns(NewState());

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            return new NightscoutConnectorService(
                new HttpClient(this),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                _lookups,
                SettableTenantAccessor.Resolved(),
                publisher.Object,
                new FakeTimeProvider(Now));
        }

        private InMemoryConnectorStateStore NewState()
        {
            InMemoryConnectorStateStore state = null!;
            state = new InMemoryConnectorStateStore
            {
                OnWrite = key =>
                {
                    var recorded = key switch
                    {
                        "EntriesFullReconcile" => FullReconcileRecorded,
                        "ActivityFullReconcile" => ActivityFullReconcileRecorded,
                        _ => null,
                    };
                    recorded?.Add(state.Resume.TryGetValue(key, out var at) ? at : null);
                },
            };
            if (LastFullReconcile is { } last)
            {
                state.Resume["EntriesFullReconcile"] = last;
                state.Resume["ActivityFullReconcile"] = last;
            }
            return state;
        }
    }
}
