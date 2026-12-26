using System.Globalization;
using System.Net;
using System.Text;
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
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// A source can hold two copies of one record: the document served under the record's key as its <c>_id</c>,
/// and one that names that key by its <c>identifier</c> alone, under an <c>_id</c> and a time of its own. The
/// pull publishes the <c>_id</c> copy and leaves the other out, whichever order the read serves them in and
/// however often it reads them, above and below the crawl's resume point, for entries, treatments and activity,
/// and, in the recent window, on whichever pages of the read they fall; a crawl with no window ends the read on the
/// <c>_id</c> copy. A copy that names its key by <c>identifier</c> alone is published when no copy under that key is read.
/// </summary>
public class NightscoutIdentifierCopiesTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = Now.AddMinutes(-30);

    private const string Key = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string Moved = "65f1a2b3c4d5e6f7a8b9c0d2";
    private const string UuidKey = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";

    public static TheoryData<SyncDataType, bool, bool> Pairs()
    {
        var data = new TheoryData<SyncDataType, bool, bool>();
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.Activity })
        {
            foreach (var belowCursor in new[] { false, true })
            {
                data.Add(type, belowCursor, false);
                data.Add(type, belowCursor, true);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task The_id_copy_is_published_and_the_identifier_copy_left_out_on_every_pull(
        SyncDataType type, bool belowCursor, bool idCopyFirst)
    {
        var at = belowCursor ? Now.AddHours(-3) : Now.AddMinutes(-2);
        string[] pair = [Document(type, Key, null, at, 120), Document(type, Moved, Key, at.AddMinutes(-1), 180)];
        var harness = new Harness { Documents = idCopyFirst ? pair : [pair[1], pair[0]] };

        foreach (var _ in Enumerable.Range(0, 2))
            (await harness.PublishedBySyncAsync(type)).Should().NotBeEmpty().And.OnlyContain(id => id == Key);
    }

    [Theory]
    [InlineData(SyncDataType.Glucose, false)]
    [InlineData(SyncDataType.Glucose, true)]
    [InlineData(SyncDataType.Boluses, false)]
    [InlineData(SyncDataType.Boluses, true)]
    [InlineData(SyncDataType.Activity, false)]
    [InlineData(SyncDataType.Activity, true)]
    public async Task An_identifier_copy_with_no_id_copy_in_the_read_is_published(SyncDataType type, bool belowCursor)
    {
        var at = belowCursor ? Now.AddHours(-3) : Now.AddMinutes(-2);
        var harness = new Harness { Documents = [Document(type, Moved, Key, at, 180)] };

        (await harness.PublishedBySyncAsync(type)).Should().NotBeEmpty().And.OnlyContain(id => id == Moved);
    }

    /// <summary>The copies of one dose share its <c>syncIdentifier</c>, by which its other documents are published again.</summary>
    [Fact]
    public async Task An_identifier_copy_that_shares_the_sync_identifier_of_its_id_copy_is_left_out()
    {
        const string dose = "{\"syncIdentifier\":\"synthetic-dose-1\",";
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Boluses, Key, null, Now.AddHours(-3), 2).Replace("{", dose),
                Document(SyncDataType.Boluses, Moved, Key, Now.AddHours(-3).AddMinutes(-1), 5).Replace("{", dose),
            ],
            Resumed = true,
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().NotBeEmpty().And.OnlyContain(id => id == Key);
    }

    /// <summary>Write-back sends a record under its key as both, so that copy names nothing but itself.</summary>
    [Fact]
    public async Task A_copy_whose_identifier_is_its_own_id_is_published()
    {
        var harness = new Harness { Documents = [Document(SyncDataType.Glucose, Key, Key, Now.AddMinutes(-2), 120)] };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Equal(Key);
    }

    /// <summary>A uuid key is the same key in either case, as the store holds it.</summary>
    [Fact]
    public async Task A_uuid_key_names_the_id_copy_in_either_case()
    {
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Boluses, Moved, UuidKey.ToUpperInvariant(), Now.AddMinutes(-3), 3),
                Document(SyncDataType.Boluses, UuidKey, null, Now.AddMinutes(-2), 1),
            ],
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().Equal(UuidKey);
    }

    /// <summary>An activity's <c>_id</c> is read in the case it was sent in.</summary>
    [Fact]
    public async Task An_activity_under_an_upper_case_uuid_leaves_out_the_copy_that_names_it_in_lower_case()
    {
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Activity, Moved, UuidKey, Now.AddMinutes(-3), 3),
                Document(SyncDataType.Activity, UuidKey.ToUpperInvariant(), null, Now.AddMinutes(-2), 1),
            ],
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Activity)).Should().ContainSingle().Which.Should().BeEquivalentTo(UuidKey);
    }

    /// <summary>
    /// A read of more documents than a page holds, with the pair's copies on two pages of it: the
    /// <c>_id</c> copy is <paramref name="newer"/> or older than the other, with a page of documents between.
    /// </summary>
    private static string[] SplitRead(SyncDataType type, DateTime newer, bool idCopyNewer)
    {
        var older = newer.AddSeconds(-10 * (PageSize + 20));
        var fillers = Enumerable.Range(1, PageSize + 10)
            .Select(i => Document(type, $"65f1a2b3c4d5e6f7a8b9{i:x4}", null, newer.AddSeconds(-10 * i), 100));
        return
        [
            Document(type, Key, null, idCopyNewer ? newer : older, 120),
            Document(type, Moved, Key, idCopyNewer ? older : newer, 180),
            .. fillers,
        ];
    }

    private const int PageSize = 100;

    public static TheoryData<SyncDataType, bool, bool> SplitPairs()
    {
        var data = new TheoryData<SyncDataType, bool, bool>();
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.Activity })
        {
            foreach (var fullReconcile in new[] { false, true })
            {
                data.Add(type, false, fullReconcile);
                data.Add(type, true, fullReconcile);
            }
        }
        return data;
    }

    /// <summary>
    /// A pair above the crawl's start, inside the recent window: the crawl leaves the identifier copy to the recent
    /// path, which holds the whole read, so it is left out whichever page either copy is on.
    /// </summary>
    [Theory]
    [MemberData(nameof(SplitPairs))]
    public async Task An_identifier_copy_a_page_apart_from_its_id_copy_above_the_crawls_start_is_left_out(
        SyncDataType type, bool idCopyNewer, bool fullReconcile)
    {
        var harness = new Harness
        {
            Documents = SplitRead(type, Now.AddMinutes(-1), idCopyNewer),
            MaxCount = PageSize,
            Resumed = true,
            FullFirst = fullReconcile,
        };

        foreach (var _ in Enumerable.Range(0, 2))
            (await harness.PublishedBySyncAsync(type)).Should().Contain(Key).And.NotContain(Moved);
    }

    /// <summary>
    /// The first sync of treatments or activity has no resume point, so no recent window: the crawl tests each page
    /// against the <c>_id</c>s the read has served so far. An identifier copy on a page before its <c>_id</c> copy's
    /// is published, and the <c>_id</c> copy after it, so the read ends on the record.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.Activity)]
    public async Task A_crawl_with_no_recent_window_ends_on_the_id_copy_when_the_pair_falls_on_two_pages(SyncDataType type)
    {
        var harness = new Harness { Documents = SplitRead(type, Now.AddMinutes(-1), idCopyNewer: false), MaxCount = PageSize };

        (await harness.PublishedBySyncAsync(type)).Where(id => id is Key or Moved).Should().Equal(Moved, Key);
    }

    /// <summary>The recent path holds the whole read, so it leaves the identifier copy out whichever page it is on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_recent_path_leaves_out_an_identifier_copy_a_page_apart_from_its_id_copy(bool idCopyNewer)
    {
        var harness = new Harness
        {
            Documents = SplitRead(SyncDataType.Glucose, From.AddHours(-1), idCopyNewer),
            MaxCount = PageSize,
        };

        foreach (var _ in Enumerable.Range(0, 2))
            (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Contain(Key).And.NotContain(Moved);
    }

    /// <summary>
    /// A full reconcile reads below the recent window, which only it reaches, and leaves out the identifier copy
    /// there too. The first sync of entries is one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_full_reconcile_of_entries_leaves_out_an_identifier_copy_a_page_apart_from_its_id_copy(bool idCopyNewer)
    {
        var harness = new Harness
        {
            Documents = SplitRead(SyncDataType.Glucose, Now.AddHours(-20), idCopyNewer),
            MaxCount = PageSize,
            FullFirst = true,
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Contain(Key).And.NotContain(Moved);
    }

    /// <summary>
    /// The first sync of treatments or activity crawls the whole history, and the next resumes after the newest
    /// record as a full reconcile, which reads back below the recent window.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Boluses, false)]
    [InlineData(SyncDataType.Boluses, true)]
    [InlineData(SyncDataType.Activity, false)]
    [InlineData(SyncDataType.Activity, true)]
    public async Task A_full_reconcile_after_the_first_crawl_leaves_out_an_identifier_copy_a_page_apart_from_its_id_copy(
        SyncDataType type, bool idCopyNewer)
    {
        var harness = new Harness
        {
            Documents = [Document(type, "65f1a2b3c4d5e6f7a8b9ffff", null, Now.AddMinutes(-5), 100), .. SplitRead(type, Now.AddHours(-20), idCopyNewer)],
            MaxCount = PageSize,
            FullFirst = true,
        };
        await harness.PublishedBySyncAsync(type);

        (await harness.PublishedBySyncAsync(type)).Should().Contain(Key).And.NotContain(Moved);
    }

    private const string Newest = "65f1a2b3c4d5e6f7a8b9ffff";

    /// <summary>
    /// The crawl leaves to the recent path an identifier copy exactly where the next sync's read starts at the latest:
    /// the recent window and the margin below the newest record read, less the catch-up overlap. Its <c>_id</c> copy is
    /// older and a page later, so the copy is left out.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.Activity)]
    public async Task An_identifier_copy_where_the_next_windows_read_starts_is_left_out(SyncDataType type)
    {
        var newest = Now.AddMinutes(-1);
        var harness = new Harness
        {
            Documents = [Document(type, Newest, null, newest, 100), .. SplitRead(type, newest.AddMinutes(-5).AddHours(-13), idCopyNewer: false)],
            MaxCount = PageSize,
            Resumed = true,
            SyncFrom = Now.AddHours(-20),
        };

        (await harness.PublishedBySyncAsync(type)).Should().Contain(Key).And.NotContain(Moved);
    }

    /// <summary>
    /// A manual glucose run from days back of a family no crawl has reached leaves no reach mark, so the next sync's
    /// window may not read what it holds back. It holds no copy back: the crawl tests each page, so an identifier copy a
    /// page before its <c>_id</c> copy is published, and the <c>_id</c> copy after it.
    /// </summary>
    [Fact]
    public async Task A_manual_glucose_run_of_a_family_no_crawl_has_reached_holds_no_copy_back()
    {
        var harness = new Harness
        {
            Documents = SplitRead(SyncDataType.Glucose, Now.AddHours(-73), idCopyNewer: false),
            MaxCount = PageSize,
            FullFirst = true,
            SyncFrom = Now.AddDays(-5),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Where(id => id is Key or Moved).Should().Equal(Moved, Key);
        harness.RecentPages.Should().BeEmpty();
    }

    /// <summary>
    /// A crawl from below a full reconcile's read, which has no reach mark to reach down by, publishes a record at
    /// its own start, since the read never reaches it.
    /// </summary>
    [Fact]
    public async Task A_crawl_from_below_a_full_reconciles_read_publishes_a_record_at_its_start()
    {
        var harness = new Harness
        {
            Documents = [Document(SyncDataType.Glucose, Key, null, Now.AddDays(-4).AddMinutes(1), 120)],
            FullFirst = true,
            SyncFrom = Now.AddDays(-4),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Equal(Key);
    }

    /// <summary>
    /// Below where the next sync's window reads, the crawl tests each page of entries as it comes, so an identifier
    /// copy on its <c>_id</c> copy's page is left out.
    /// </summary>
    [Fact]
    public async Task Below_the_next_windows_read_the_crawl_leaves_out_an_identifier_copy_on_its_id_copys_page()
    {
        var at = Now.AddDays(-4);
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Glucose, Newest, null, Now.AddMinutes(-1), 100),
                Document(SyncDataType.Glucose, Key, null, at, 120),
                Document(SyncDataType.Glucose, Moved, Key, at.AddMinutes(1), 180),
            ],
            FullFirst = true,
            SyncFrom = Now.AddDays(-5),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Equal(Newest, Key);
    }

    /// <summary>
    /// A full reconcile of a family a crawl has reached reads the recent window below the crawl's start however far
    /// back that is, so it publishes a record at that start, which the crawl leaves to it.
    /// </summary>
    [Fact]
    public async Task A_full_reconcile_from_days_back_publishes_a_record_at_the_crawls_start()
    {
        var harness = new Harness
        {
            Documents = [Document(SyncDataType.Boluses, Key, null, Now.AddDays(-3).AddMinutes(1), 4)],
            FullFirst = true,
            Resumed = true,
            SyncFrom = Now.AddDays(-3),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().Equal(Key);
    }

    /// <summary>The recent path publishes identified records only.</summary>
    [Fact]
    public async Task The_recent_path_leaves_out_a_record_served_with_an_empty_id()
    {
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Glucose, "", null, From.AddHours(-1), 120),
                Document(SyncDataType.Glucose, Key, null, From.AddHours(-2), 130),
            ],
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Equal(Key);
    }

    /// <summary>The <c>_id</c> of upload <paramref name="n"/>.</summary>
    private static string Upload(int n) => $"65f1a2b3c4d5e6f7a8b9{0xa000 + n:x4}";

    /// <summary>
    /// A document an API v3 client uploaded: its uuid <c>identifier</c> beside an ObjectId <c>_id</c> Nightscout
    /// minted, so it names another key that no document of the read is served under.
    /// </summary>
    private static string V3(SyncDataType type, int n, DateTime at) =>
        Document(type, Upload(n), $"0198c2a4-1f3b-7c2d-9e55-{n:x12}", at, 100 + n);

    public static TheoryData<SyncDataType, int, string> Outages => new()
    {
        { SyncDataType.Boluses, 13, "TreatmentsFullReconcile" },
        { SyncDataType.Glucose, 61, "EntriesFullReconcile" },
        { SyncDataType.Activity, 61, "ActivityFullReconcile" },
    };

    /// <summary>
    /// A catch-up of v3 uploads over 19 hours, whose recent publish the store refuses. The crawl stores every upload
    /// below where the next sync's read starts at the latest, 13 hours and 5 minutes below the newest, and holds back
    /// the rest. After an outage longer than the full reconcile reaches past the next resume point (12 hours for
    /// treatments, 60 for entries and activity), the next sync is a full reconcile, which still reads the recent
    /// window below that point, so it stores the rest.
    /// </summary>
    [Theory]
    [MemberData(nameof(Outages))]
    public async Task What_the_crawl_holds_back_is_stored_by_the_next_sync_after_an_outage(
        SyncDataType type, int outageHours, string fullReconcileStamp)
    {
        var hours = Enumerable.Range(1, 19).ToList();
        var harness = new Harness
        {
            Documents = [.. hours.Select(h => V3(type, h, Now.AddHours(-h)))],
            Resumed = true,
            SyncFrom = Now.AddHours(-20),
            RecentRefused = true,
        };

        (await harness.PublishedBySyncAsync(type, succeeds: false))
            .Should().BeEquivalentTo(hours.Where(h => h >= 15).Select(Upload));

        harness.Clock = Now.AddHours(outageHours);
        harness.RecentRefused = false;
        harness.SyncFrom = Now.AddHours(-1).AddMinutes(-5);
        (await harness.PublishedBySyncAsync(type)).Should().Contain(hours.Where(h => h < 15).Select(Upload));
        harness.State.Resume.Should().Contain(fullReconcileStamp, harness.Clock);
    }

    /// <summary>
    /// A catch-up of v3 uploads over 3 hours whose low-water crawl fails on every sync, as a deep query that always
    /// times out does. The crawl holds the uploads back, and its marks pass them, so it stores them in the same sync,
    /// before the failure is reported.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.Activity)]
    public async Task What_a_crawl_that_throws_held_back_is_stored_in_the_same_sync(SyncDataType type)
    {
        var hours = Enumerable.Range(1, 3).ToList();
        var harness = new Harness
        {
            Scheduled = true,
            Documents = [.. hours.Select(h => V3(type, h, Now.AddHours(-h)))],
            Resumed = true,
            SyncFrom = Now.AddHours(-4),
            ReadsFailBelow = Now.AddDays(-29),
        };
        harness.State.Resume[type == SyncDataType.Glucose ? "Glucose" : type == SyncDataType.Boluses ? "Treatments" : "Activity"] =
            Now.AddDays(-30);

        (await harness.PublishedBySyncAsync(type, succeeds: false)).Should().BeEquivalentTo(hours.Select(Upload));
        harness.RecentPages.Should().Equal(3);
    }

    /// <summary>
    /// A device status the crawl holds back, because it lies within the overlap above the crawl's start, is stored in
    /// the same sync when the crawl throws, in one recent page.
    /// </summary>
    [Fact]
    public async Task What_a_device_status_crawl_that_throws_held_back_is_stored_in_the_same_sync()
    {
        var harness = new Harness
        {
            Scheduled = true,
            Documents = [.. Enumerable.Range(1, 3).Select(m => Document(SyncDataType.DeviceStatus, Upload(m), null, From.AddMinutes(m), 0))],
            SyncFrom = From,
            ReadsFailBelow = Now.AddDays(-29),
        };
        harness.State.Resume["DeviceStatus"] = Now.AddDays(-30);

        (await harness.PublishedBySyncAsync(SyncDataType.DeviceStatus, succeeds: false))
            .Should().BeEquivalentTo([Upload(1), Upload(2), Upload(3)]);
        harness.RecentPages.Should().Equal(3);
    }

    /// <summary>
    /// When the store refuses what the crawl held back after the crawl threw, the sync still reports the crawl's own failure.
    /// </summary>
    [Fact]
    public async Task A_publish_of_what_a_crawl_held_back_that_throws_does_not_replace_the_crawls_failure()
    {
        var harness = new Harness
        {
            Scheduled = true,
            Documents = [V3(SyncDataType.Boluses, 1, Now.AddHours(-1))],
            Resumed = true,
            SyncFrom = Now.AddHours(-4),
            ReadsFailBelow = Now.AddDays(-29),
            RecentThrows = true,
        };
        harness.State.Resume["Treatments"] = Now.AddDays(-30);

        await harness.PublishedBySyncAsync(SyncDataType.Boluses, succeeds: false);

        harness.Result!.Errors.Should().ContainSingle().Which.Should().Contain("502").And.NotContain("store is down");
    }

    /// <summary>A sync the caller cancels while its crawl runs publishes nothing the crawl held back.</summary>
    [Fact]
    public async Task A_sync_the_caller_cancels_publishes_nothing_the_crawl_held_back()
    {
        var harness = new Harness
        {
            Scheduled = true,
            Documents = [V3(SyncDataType.Boluses, 1, Now.AddHours(-1))],
            Resumed = true,
            SyncFrom = Now.AddHours(-4),
            ReadsFailBelow = Now.AddDays(-29),
            CancelsOnFailedRead = true,
        };
        harness.State.Resume["Treatments"] = Now.AddDays(-30);

        await harness.Invoking(h => h.PublishedBySyncAsync(SyncDataType.Boluses)).Should().ThrowAsync<OperationCanceledException>();
        harness.RecentPages.Should().BeEmpty();
    }

    /// <summary>
    /// A catch-up whose crawl the store refuses still stores what the crawl held back, in the same sync, and counts
    /// that alone.
    /// </summary>
    [Fact]
    public async Task What_a_crawl_the_store_refuses_held_back_is_stored_in_the_same_sync()
    {
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Boluses, Key, null, Now.AddMinutes(-1), 4),
                .. Enumerable.Range(1, 2).Select(m => V3(SyncDataType.Boluses, m, Now.AddMinutes(-m - 1))),
            ],
            Resumed = true,
            CrawlRefused = true,
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses, succeeds: false)).Should().BeEquivalentTo([Upload(1), Upload(2)]);
        harness.Result!.ItemsSynced[SyncDataType.Boluses].Should().Be(2);
    }

    /// <summary>
    /// A crawl holds an identifier copy back only while the window the next sync reads below its start, 12 hours,
    /// lies within a week of now. From further back the crawl publishes the copy itself.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task A_crawl_holds_a_copy_back_only_from_within_six_and_a_half_days(int minutesFurther, int recentPages)
    {
        var harness = new Harness
        {
            Documents = [V3(SyncDataType.Boluses, 1, Now.AddMinutes(-2))],
            Resumed = true,
            SyncFrom = Now.AddDays(-6.5).AddMinutes(-minutesFurther),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().Equal(Upload(1));
        harness.RecentPages.Should().HaveCount(recentPages);
    }

    /// <summary>
    /// A full reconcile of a family a crawl has reached reads the recent window below the crawl's start, but no
    /// further than a week below now: the delete pass reads stored rows from 12 hours below a start 3 days back, and
    /// from a week back for a start 10 days back.
    /// </summary>
    [Theory]
    [InlineData(3, 84)]
    [InlineData(10, 168)]
    public async Task A_full_reconcile_widens_no_further_than_a_week_below_now(int daysBack, int hoursRead)
    {
        var harness = new Harness
        {
            Documents = [Document(SyncDataType.Boluses, Key, null, Now.AddMinutes(-2), 4)],
            Resumed = true,
            FullFirst = true,
            SyncFrom = Now.AddDays(-daysBack),
        };

        await harness.PublishedBySyncAsync(SyncDataType.Boluses);

        harness.StoredReadFrom.Should().Be(Now.AddHours(-hoursRead));
    }

    /// <summary>
    /// A gap an earlier catch-up owes, inside the recent window, reads again a v3 upload the catch-up's read already
    /// returned. The recent path publishes it once.
    /// </summary>
    [Fact]
    public async Task A_record_read_again_by_a_gap_in_the_recent_window_is_published_once()
    {
        var harness = new Harness
        {
            Documents = [Document(SyncDataType.Boluses, Key, null, Now.AddMinutes(-2), 4), V3(SyncDataType.Boluses, 1, From.AddHours(-1))],
            Resumed = true,
        };
        harness.State.Resume["Treatments.GapFrom"] = From.AddHours(-2);
        harness.State.Resume["Treatments.GapTo"] = From.AddMinutes(-30);

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().ContainSingle(id => id == Upload(1));
    }

    /// <summary>The recent path publishes what it takes in pages of <c>MaxCount</c>, as the crawl does.</summary>
    [Fact]
    public async Task The_recent_path_publishes_in_pages_of_MaxCount()
    {
        var harness = new Harness
        {
            Documents = [.. Enumerable.Range(1, 5).Select(m => V3(SyncDataType.Boluses, m, Now.AddMinutes(-m)))],
            MaxCount = 2,
            Resumed = true,
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().HaveCount(5);
        harness.RecentPages.Should().Equal(2, 2, 1);
        harness.Result!.ItemsSynced[SyncDataType.Boluses].Should().Be(5);
    }

    /// <summary>A recent page of which the store takes no record ends the recent publish, as a refused page ends the crawl.</summary>
    [Fact]
    public async Task A_recent_page_the_store_takes_nothing_of_ends_the_recent_publish()
    {
        var harness = new Harness
        {
            Documents = [.. Enumerable.Range(1, 5).Select(m => V3(SyncDataType.Boluses, m, Now.AddMinutes(-m)))],
            MaxCount = 2,
            Resumed = true,
            RecentRefused = true,
        };

        await harness.PublishedBySyncAsync(SyncDataType.Boluses, succeeds: false);

        harness.RecentPages.Should().Equal(2, 1, 1);
    }

    /// <summary>
    /// A record the store refuses on every publish takes none of the others in its page with it, and the sync still
    /// reports the refusal.
    /// </summary>
    [Fact]
    public async Task A_record_the_store_always_refuses_is_the_only_one_of_its_recent_page_left_out()
    {
        var harness = new Harness
        {
            Documents = [.. Enumerable.Range(1, 5).Select(m => V3(SyncDataType.Boluses, m, Now.AddMinutes(-m)))],
            MaxCount = 2,
            Resumed = true,
            RefusedRecentId = Upload(2),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses, succeeds: false))
            .Should().BeEquivalentTo([Upload(1), Upload(3), Upload(4), Upload(5)]);
        harness.Result!.ItemsSynced[SyncDataType.Boluses].Should().Be(4);
    }

    /// <summary>
    /// A gap inside the recent window reads the gap's own range, since the sync's catch-up already downloaded the window.
    /// </summary>
    [Fact]
    public async Task A_gap_inside_the_recent_window_does_not_read_the_window_again()
    {
        var harness = new Harness
        {
            Scheduled = true,
            Documents = [Document(SyncDataType.Glucose, Key, null, Now.AddMinutes(-2), 120), Document(SyncDataType.Glucose, Moved, null, From.AddHours(-1), 120)],
            Resumed = true,
        };
        harness.State.Resume["Glucose.GapFrom"] = From.AddHours(-2);
        harness.State.Resume["Glucose.GapTo"] = From.AddMinutes(-30);

        await harness.PublishedBySyncAsync(SyncDataType.Glucose);

        harness.RangeReads.Count(bound => bound == harness.LowestRead).Should().Be(1);
        harness.State.Resume.Should().NotContainKey("Glucose.GapFrom").And.NotContainKey("Glucose.GapTo");
    }

    /// <summary>
    /// A read that starts below the window's start reads from where it starts. A document below the window is published.
    /// </summary>
    [Fact]
    public async Task A_full_reconcile_from_below_its_window_reads_from_where_the_crawl_starts()
    {
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Glucose, Key, null, Now.AddMinutes(-2), 120),
                Document(SyncDataType.Glucose, Moved, null, Now.AddHours(-90), 120),
            ],
            FullFirst = true,
            SyncFrom = Now.AddHours(-100),
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().BeEquivalentTo([Key, Moved]);
    }

    /// <summary>
    /// The records of the refused one's page that the store already holds are not a store that took nothing:
    /// the chunks after it are still published, and the outcome is a failure.
    /// </summary>
    [Fact]
    public async Task A_refused_record_among_stored_ones_does_not_end_the_publish_of_later_pages()
    {
        var harness = new Harness
        {
            Documents = [.. Enumerable.Range(1, 4).Select(m => V3(SyncDataType.Boluses, m, Now.AddMinutes(-m)))],
            MaxCount = 3,
            Resumed = true,
            RefusedRecentId = Upload(1),
            StoredIds = [Upload(2), Upload(3)],
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses, succeeds: false)).Should().Equal(Upload(4));
    }

    /// <summary>A page the store refuses once and then takes record by record is a success.</summary>
    [Fact]
    public async Task A_page_stored_record_by_record_after_one_refusal_is_not_a_failure()
    {
        var harness = new Harness
        {
            Documents = [.. Enumerable.Range(1, 3).Select(m => V3(SyncDataType.Boluses, m, Now.AddMinutes(-m)))],
            Resumed = true,
            RefusesBatches = true,
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().BeEquivalentTo([Upload(1), Upload(2), Upload(3)]);
        harness.RecentPages.Should().Equal(3, 1, 1, 1);
        harness.Result!.ItemsSynced[SyncDataType.Boluses].Should().Be(3);
    }

    /// <summary>
    /// A record whose <c>identifier</c> is its own <c>_id</c> is crawled, and the crawl's publish points it at a record
    /// stored under another id, so it then names another key. The recent path takes only what the crawl held back, and
    /// <see cref="IdentifierCopies.Shadows"/> leaves the record out of it too, since the read served its <c>_id</c>, so
    /// the record goes through the crawl alone.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.Activity)]
    public async Task A_record_the_crawl_points_at_another_id_goes_through_the_crawl_alone(SyncDataType type)
    {
        var harness = new Harness
        {
            Documents = [Document(type, Key, Key, Now.AddMinutes(-2), 4)],
            Resumed = true,
            CrawlRepoints = id => id == Key ? Moved : id,
        };

        (await harness.PublishedBySyncAsync(type)).Should().Equal(Key);
    }

    public static TheoryData<SyncDataType, int> FullWindows => new()
    {
        { SyncDataType.Glucose, 72 },
        { SyncDataType.Boluses, 24 },
        { SyncDataType.Activity, 72 },
    };

    /// <summary>
    /// The first sync of a family with a 30-day history limit crawls from the limit with no lower bound, so it
    /// reconciles no window, as before: the delete pass reads no stored rows.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.Activity)]
    public async Task A_first_sync_with_a_history_limit_reconciles_no_window(SyncDataType type)
    {
        var harness = new Harness
        {
            Documents = [Document(type, Key, null, Now.AddMinutes(-2), 4)],
            HistoryDays = 30,
            SyncFrom = null,
            FullFirst = true,
        };

        (await harness.PublishedBySyncAsync(type)).Should().Equal(Key);

        harness.StoredReadFrom.Should().BeNull();
    }

    /// <summary>
    /// A sync from 30 days back of a family that has stored rows but no reach mark, as no crawl of it has published a
    /// page, is a full reconcile whose window stays its own: the delete pass reads stored rows from 24 hours
    /// (treatments) or 72 hours (entries, activity) below now, not from 30 days.
    /// </summary>
    [Theory]
    [MemberData(nameof(FullWindows))]
    public async Task A_sync_from_days_back_of_a_family_no_crawl_has_reached_keeps_the_full_reconciles_window(
        SyncDataType type, int hours)
    {
        var harness = new Harness
        {
            Documents = [Document(type, Key, null, Now.AddMinutes(-2), 4)],
            StoredLatest = Now.AddHours(-1),
            SyncFrom = Now.AddDays(-30),
            FullFirst = true,
        };

        (await harness.PublishedBySyncAsync(type)).Should().Equal(Key);

        harness.StoredReadFrom.Should().Be(Now.AddHours(-hours));
    }

    /// <summary>
    /// A full reconcile whose resume point is recent reads its own window: 72 hours and the margin below now for
    /// entries and activity, 24 hours and the margin for treatments, and a created_at read its envelope below that.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Glucose, 73, false)]
    [InlineData(SyncDataType.Boluses, 25, true)]
    [InlineData(SyncDataType.Activity, 73, true)]
    public async Task A_full_reconcile_from_a_recent_resume_point_reads_its_own_window(
        SyncDataType type, int hours, bool createdAt)
    {
        var harness = new Harness
        {
            Documents = [Document(type, Key, null, Now.AddMinutes(-2), 4)],
            Resumed = true,
            FullFirst = true,
        };

        await harness.PublishedBySyncAsync(type);

        harness.LowestRead.Should().Be(new DateTimeOffset(
            Now.AddHours(-hours) - (createdAt ? BackwardTimePager.CreatedAtOffsetEnvelope : TimeSpan.Zero)));
    }

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string Document(SyncDataType type, string id, string? identifier, DateTime at, double value)
    {
        var named = identifier is null ? "" : $"\"identifier\":\"{identifier}\",";
        var ms = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        return type switch
        {
            SyncDataType.Glucose => $$"""{"_id":"{{id}}",{{named}}"type":"sgv","sgv":{{value}},"date":{{ms}},"mills":{{ms}}}""",
            SyncDataType.Boluses => $$"""{"_id":"{{id}}",{{named}}"eventType":"Correction Bolus","insulin":{{value}},"created_at":"{{Iso(at)}}"}""",
            SyncDataType.DeviceStatus => $$"""{"_id":"{{id}}",{{named}}"device":"openaps://phone","created_at":"{{Iso(at)}}"}""",
            _ => $$"""{"_id":"{{id}}",{{named}}"type":"exercise","duration":{{value}},"created_at":"{{Iso(at)}}"}""",
        };
    }

    private sealed class Harness : HttpMessageHandler
    {
        private readonly string _url = $"https://{Guid.NewGuid():N}.ns.example";
        private readonly InMemoryConnectorStateStore _state = new()
        {
            Resume =
            {
                ["EntriesFullReconcile"] = Now.AddMinutes(-10),
                ["TreatmentsFullReconcile"] = Now.AddMinutes(-10),
                ["ActivityFullReconcile"] = Now.AddMinutes(-10),
            },
        };

        public string[] Documents { get; init; } = [];

        public int MaxCount { get; init; } = 1000;

        /// <summary>The start each sync asks for.</summary>
        public DateTime? SyncFrom { get; set; } = From;

        /// <summary>
        /// Whether each sync is a scheduled one, which alone reads owed history. It resumes from <see cref="SyncFrom"/>,
        /// where the crawls are said to have reached.
        /// </summary>
        public bool Scheduled { get; init; }

        /// <summary>The newest treatment and activity this connector stored, which their resume points read.</summary>
        public DateTime? StoredLatest { get; init; }

        /// <summary>How many days of history the connector imports; 0 for all of it.</summary>
        public int HistoryDays { get; init; }

        /// <summary>The start of the range the last sync's delete pass read stored rows from.</summary>
        public DateTime? StoredReadFrom { get; private set; }

        /// <summary>The time each sync runs at.</summary>
        public DateTime Clock { get; set; } = Now;

        /// <summary>Whether the store refuses every recent publish.</summary>
        public bool RecentRefused { get; set; }

        /// <summary>When set, the store refuses every recent publish of a batch holding this id, and takes any other.</summary>
        public string? RefusedRecentId { get; init; }

        /// <summary>The ids the store already holds: a recent publish writes none of them and answers 0 for a batch of them.</summary>
        public HashSet<string?> StoredIds { get; init; } = [];

        /// <summary>Whether the store refuses a recent publish of more than one record and takes a single one.</summary>
        public bool RefusesBatches { get; init; }

        /// <summary>Whether every recent publish throws, as a store that fails does.</summary>
        public bool RecentThrows { get; init; }

        /// <summary>How many range reads of the last sync asked from at or below each lower bound.</summary>
        public List<DateTimeOffset> RangeReads { get; } = [];

        /// <summary>Whether the store refuses every page the crawl publishes.</summary>
        public bool CrawlRefused { get; init; }

        /// <summary>When set, a range read whose upper bound lies below it answers 502, as a deep query that fails does.</summary>
        public DateTime? ReadsFailBelow { get; init; }

        /// <summary>Whether the caller cancels the sync at the read <see cref="ReadsFailBelow"/> fails, in place of the 502.</summary>
        public bool CancelsOnFailedRead { get; init; }

        private readonly CancellationTokenSource _cancellation = new();

        /// <summary>When set, what the crawl's publish rewrites each record's id to, as pointing it at a stored record does.</summary>
        public Func<string?, string?>? CrawlRepoints { get; init; }

        /// <summary>The size of each recent publish the last sync made, refused or not.</summary>
        public List<int> RecentPages { get; } = [];

        /// <summary>The lowest time any range read of the last sync asked for.</summary>
        public DateTimeOffset? LowestRead { get; private set; }

        /// <summary>The last sync's result.</summary>
        public SyncResult? Result { get; private set; }

        public InMemoryConnectorStateStore State => _state;

        /// <summary>
        /// Whether an earlier crawl of each family reached <see cref="From"/>, so treatments and activity resume from it.
        /// </summary>
        public bool Resumed
        {
            init
            {
                if (value)
                {
                    _state.Resume["Glucose.Through"] = From + TimeSpan.FromMinutes(5);
                    _state.Resume["Treatments.Through"] = From + TimeSpan.FromMinutes(5);
                    _state.Resume["Activity.Through"] = From + TimeSpan.FromMinutes(5);
                }
            }
        }

        /// <summary>Whether the first sync is a full reconcile, as one with none recorded is.</summary>
        public bool FullFirst
        {
            init
            {
                if (value)
                {
                    _state.Resume.Remove("EntriesFullReconcile");
                    _state.Resume.Remove("TreatmentsFullReconcile");
                    _state.Resume.Remove("ActivityFullReconcile");
                }
            }
        }

        private List<string?> Published { get; } = [];

        /// <summary>
        /// The ids as the source served them, of what one sync's crawl and recent path offered the store and it took.
        /// </summary>
        public async Task<List<string?>> PublishedBySyncAsync(SyncDataType type, bool succeeds = true)
        {
            Published.Clear();
            RecentPages.Clear();
            LowestRead = null;
            RangeReads.Clear();
            StoredReadFrom = null;
            if (Scheduled)
                foreach (var family in new[] { "Glucose", "Treatments", "Activity", "DeviceStatus" })
                    _state.Resume[$"{family}.Through"] = SyncFrom!.Value.AddMinutes(5);
            Result = await NewService().SyncDataAsync(
                new SyncRequest { From = Scheduled ? null : SyncFrom, DataTypes = [type] },
                new NightscoutConnectorConfiguration { Url = _url, ApiSecret = "secret", MaxCount = MaxCount, HistoryDays = HistoryDays },
                _cancellation.Token);
            Result.Success.Should().Be(succeeds);
            return [.. Published];
        }

        /// <summary>
        /// A read of a time range serves the documents in it newest first, as many as it asks for. A find by a key
        /// finds nothing.
        /// </summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .Select(p => (Key: Uri.UnescapeDataString(p[0]), Value: Uri.UnescapeDataString(p.ElementAtOrDefault(1) ?? "")))
                .ToList();
            var byKey = query.Any(p => p.Key.StartsWith("find[_id]", StringComparison.Ordinal)
                || p.Key.StartsWith("find[identifier]", StringComparison.Ordinal)
                || p.Key.StartsWith("find[id]", StringComparison.Ordinal));
            var count = query.Where(p => p.Key == "count").Select(p => int.Parse(p.Value, CultureInfo.InvariantCulture)).FirstOrDefault();
            foreach (var (key, value) in query.Where(p => p.Key.EndsWith("[$gte]", StringComparison.Ordinal)))
            {
                var bound = Bound(key, value);
                LowestRead = LowestRead is { } lowest && lowest <= bound ? lowest : bound;
                if (!byKey && count > 0)
                    RangeReads.Add(bound);
            }
            if (ReadsFailBelow is { } failsBelow && query.Any(p =>
                    (p.Key.EndsWith("[$lte]", StringComparison.Ordinal) || p.Key.EndsWith("[$lt]", StringComparison.Ordinal))
                    && Bound(p.Key, p.Value) < failsBelow))
            {
                if (!CancelsOnFailedRead)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                _cancellation.Cancel();
                throw new OperationCanceledException(_cancellation.Token);
            }
            var served = byKey || count == 0
                ? []
                : Documents
                    .Select(d => (Text: d, At: TimeOf(JsonNode.Parse(d)!)))
                    .Where(d => query.All(p => InBound(d.At, p.Key, p.Value)))
                    .OrderByDescending(d => d.At)
                    .Take(count)
                    .Select(d => d.Text);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"[{string.Join(",", served)}]", Encoding.UTF8, "application/json"),
            });
        }

        private static DateTimeOffset TimeOf(JsonNode document) => document["date"] is { } date
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)date)
            : DateTimeOffset.Parse((string)document["created_at"]!, CultureInfo.InvariantCulture);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _cancellation.Dispose();
            base.Dispose(disposing);
        }

        private static DateTimeOffset Bound(string key, string value) => key.StartsWith("find[date]", StringComparison.Ordinal)
            ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(value, CultureInfo.InvariantCulture))
            : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

        private static bool InBound(DateTimeOffset at, string key, string value)
        {
            var field = key.StartsWith("find[date]", StringComparison.Ordinal) ? "find[date]"
                : key.StartsWith("find[created_at]", StringComparison.Ordinal) ? "find[created_at]"
                : null;
            if (field is null)
                return true;

            var bound = Bound(key, value);
            return key[field.Length..] switch
            {
                "[$gte]" => at >= bound,
                "[$gt]" => at > bound,
                "[$lte]" => at <= bound,
                "[$lt]" => at < bound,
                var op => throw new NotSupportedException($"{field}{op}"),
            };
        }

        private bool Record<T>(IEnumerable<T> batch) where T : ProcessableDocumentBase
        {
            if (CrawlRefused)
                return false;
            foreach (var record in batch)
            {
                Published.Add(record.Id);
                if (CrawlRepoints is not null)
                    record.Id = CrawlRepoints(record.Id);
            }
            return true;
        }

        private int? RecordRecent<T>(IEnumerable<T> batch) where T : ProcessableDocumentBase
        {
            var page = batch.ToList();
            RecentPages.Add(page.Count);
            if (RecentThrows)
                throw new InvalidOperationException("store is down");
            if (RecentRefused || (RefusesBatches && page.Count > 1) || (RefusedRecentId is { } refused && page.Any(d => d.Id == refused)))
                return null;
            var written = page.Where(d => !StoredIds.Contains(d.Id)).Select(d => d.Id).ToList();
            Published.AddRange(written);
            return written.Count;
        }

        private NightscoutConnectorService NewService()
        {
            var glucose = new Mock<IGlucosePublisher>();
            glucose
                .Setup(p => p.PublishEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Entry> batch, string _, WriteOrigin _, CancellationToken _) => Record(batch));
            glucose
                .Setup(p => p.PublishRecentEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Entry> batch, string _, WriteOrigin _, CancellationToken _) => RecordRecent(batch));
            glucose
                .Setup(p => p.GetStoredEntryIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Callback<string, DateTime, DateTime, CancellationToken>((_, from, _, _) => StoredReadFrom = from)
                .ReturnsAsync(new Dictionary<string, DateTime>());

            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(StoredLatest);
            treatments
                .Setup(p => p.PublishTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => Record(batch));
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => RecordRecent(batch));
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Callback<string, DateTime, DateTime, CancellationToken>((_, from, _, _) => StoredReadFrom = from)
                .ReturnsAsync(new Dictionary<string, DateTime>());
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            treatments
                .Setup(p => p.GetClosedSpanTreatmentsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var metadata = new Mock<IMetadataPublisher>();
            metadata
                .Setup(p => p.GetLatestActivityTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(StoredLatest);
            metadata
                .Setup(p => p.PublishActivityAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Activity> batch, string _, WriteOrigin _, CancellationToken _) => Record(batch));
            metadata
                .Setup(p => p.PublishRecentActivityAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Activity> batch, string _, WriteOrigin _, CancellationToken _) => RecordRecent(batch));
            metadata
                .Setup(p => p.GetStoredActivityIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Callback<string, DateTime, DateTime, CancellationToken>((_, from, _, _) => StoredReadFrom = from)
                .ReturnsAsync(new Dictionary<string, DateTime>());

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            var device = new Mock<IDevicePublisher>();
            device
                .Setup(p => p.GetStoredDeviceStatusIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, DateTime>());
            device
                .Setup(p => p.PublishDeviceStatusAsync(It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<DeviceStatus> batch, string _, WriteOrigin _, CancellationToken _) => Record(batch));
            device
                .Setup(p => p.PublishRecentDeviceStatusAsync(It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<DeviceStatus> batch, string _, WriteOrigin _, CancellationToken _) => RecordRecent(batch));
            publisher.Setup(p => p.Device).Returns(device.Object);
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.State).Returns(_state);

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            return new NightscoutConnectorService(
                new HttpClient(this),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                new RecordLookups(),
                SettableTenantAccessor.Resolved(),
                new FakeTimeProvider(Clock),
                publisher.Object);
        }
    }
}
