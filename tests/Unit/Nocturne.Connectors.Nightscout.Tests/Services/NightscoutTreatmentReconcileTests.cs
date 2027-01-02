using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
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
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// The catch-up's reconcile of its recent treatments: it publishes again what the event-time
/// cursor cannot see, and deletes this connector's rows the source no longer has, but only on a
/// lookup the source has shown it can answer.
/// </summary>
public class NightscoutTreatmentReconcileTests
{
    private const string Source = "nightscout-connector";

    // Synthetic ids in the shapes uploaders write: Trio sends its own UUID `id` alongside Mongo's `_id`.
    private const string TrioKept = "11111111-1111-4111-8111-111111111111";
    private const string TrioGone = "22222222-2222-4222-8222-222222222222";
    private const string LoopKept = "aaaaaaaaaaaaaaaaaaaaaaa1";
    private const string LoopGone = "aaaaaaaaaaaaaaaaaaaaaaa2";
    private const string MongoIdA = "bbbbbbbbbbbbbbbbbbbbbbb1";
    private const string MongoIdB = "bbbbbbbbbbbbbbbbbbbbbbb2";

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTime StoredAt = Now.UtcDateTime.AddMinutes(-30);

    [Fact]
    public async Task A_trio_treatment_the_source_deleted_is_looked_up_by_its_uuid_and_deleted()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
        };

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([TrioGone]);
        harness.Lookups.Should().Contain($"find[id]={TrioGone}");
        harness.Lookups.Should().NotContain(l => l.StartsWith("find[_id]="),
            "a UUID is not an ObjectId, and asking for one by a plain find of _id fails on older Nightscout");
        harness.LookupUrls.Should().Contain(u => u.EndsWith($"find[id]={TrioGone}")
            && u.Contains($"find[created_at][$gte]={StoredAt.AddHours(-15):o}")
            && u.Contains($"find[created_at][$lte]={StoredAt.AddHours(15):yyyy-MM-dd'T'HH:mm:ss'Z'}"),
            "the field is not indexed, so the first lookup is bounded to where the treatment can sit");
    }

    [Fact]
    public async Task A_loop_treatment_the_source_deleted_is_looked_up_by_its_object_id()
    {
        var harness = new Harness
        {
            Upstream = [Loop(LoopKept, Now.AddMinutes(-30))],
            Stored = [LoopKept, LoopGone],
        };

        await harness.SyncAsync();

        harness.Lookups.Should().Contain([$"find[_id]={LoopKept}", $"find[_id]={LoopGone}", $"find[id]={LoopGone}"]);
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([LoopGone]);
    }

    /// <summary>An API v3 client gives each treatment an <c>identifier</c> of its own, which is not the row's key.</summary>
    [Fact]
    public async Task A_deleted_treatment_goes_although_one_beside_it_has_an_identifier()
    {
        var harness = new Harness
        {
            Upstream =
            [
                Loop(LoopKept, Now.AddMinutes(-30)),
                WrittenBack(MongoIdA, "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f", Now.AddMinutes(-30)),
            ],
            Stored = [LoopKept, LoopGone],
        };

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([LoopGone]);
    }

    /// <summary>The source serves no treatment with a uuid, so nothing shows that its lookup of one can be trusted.</summary>
    [Fact]
    public async Task A_deleted_treatment_goes_although_one_whose_lookup_cannot_be_trusted_is_missing_before_it()
    {
        var harness = new Harness
        {
            Upstream = [Loop(LoopKept, Now.AddMinutes(-30))],
            Stored = [TrioGone, LoopKept, LoopGone],
        };

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([LoopGone]);
    }

    /// <summary>The older document of the dose is offered again after the delete, when the first publish is over.</summary>
    [Fact]
    public async Task A_refusal_of_what_is_published_again_after_a_delete_fails_the_sync()
    {
        var harness = new Harness
        {
            Upstream = [Loop(LoopKept, Now.AddMinutes(-30))],
            Stored = [LoopKept, LoopGone],
            RefusesAfterADelete = true,
        };

        (await harness.SyncAsync()).Success.Should().BeFalse();

        harness.Deleted.Should().ContainSingle();
    }

    private const string UnreadableText = "synthetic text of a document";

    /// <summary>A treatment whose <c>eventType</c> is a list, which no treatment can be read with.</summary>
    private static string Unreadable(string? mongoId, DateTimeOffset at) =>
        $$"""{{{(mongoId is null ? "" : $"\"_id\":\"{mongoId}\",")}}"boluscalc":"{{UnreadableText}}","created_at":"{{at.UtcDateTime:o}}"}""";

    /// <summary>
    /// The rest of the page is published, the run counts what it left out and still succeeds, and the document's
    /// stored row stays: the source holds it.
    /// </summary>
    [Fact]
    public async Task An_unreadable_document_is_left_out_and_counted_and_its_stored_row_is_not_deleted()
    {
        var harness = new Harness
        {
            Upstream = [Loop(LoopKept, Now.AddMinutes(-2)), Unreadable(LoopGone, Now.AddMinutes(-3))],
            Stored = [LoopKept, LoopGone],
        };

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        result.ItemsUnreadable.Should().Be(1, "every page that served it holds the one document");
        harness.CrawledIds.Should().Contain(LoopKept);
        harness.Deleted.Should().BeEmpty();
        var warnings = harness.Log.Warnings.Where(w => w.Contains("could not be read", StringComparison.Ordinal)).ToList();
        warnings.Should().HaveCount(harness.TreatmentReads, "each page is logged once")
            .And.OnlyContain(w => w.Contains("1 at $.boluscalc"));
        harness.Log.Text.Should().NotContain(t => t.Contains(UnreadableText));
    }

    /// <summary>The rest of the document is published, and the log names the document and the dose, never what it held.</summary>
    [Fact]
    public async Task Each_treatment_with_a_dose_that_cannot_be_read_is_published_and_counted_once()
    {
        const string amount = "synthetic amount";
        var harness = new Harness
        {
            Upstream =
            [
                Loop(LoopKept, Now.AddMinutes(-2)),
                Loop(LoopGone, Now.AddMinutes(-3)).Replace("\"carbs\":20", $"\"carbs\":\"{amount}\""),
                Loop(MongoIdA, Now.AddMinutes(-4)).Replace("\"carbs\":20", $"\"carbs\":\"{amount}\""),
            ],
        };

        var result = await harness.SyncAsync();
        result.Success.Should().BeTrue();
        (result.DosesUnreadable, result.ItemsUnreadable).Should().Be((2, 0));
        harness.CrawledIds.Concat(harness.RepublishedIds).Should().Contain([LoopGone, MongoIdA]);
        harness.Log.Warnings.Should().Contain(w => w.Contains($"{LoopGone} {nameof(UnreadDoses.Carbs)}"));
        harness.Log.Text.Should().NotContain(t => t.Contains(amount));
    }

    [Fact]
    public async Task What_could_not_be_read_stands_with_its_time_and_kind_until_a_sync_reads_it()
    {
        var unread = new InMemoryUnreadRecordKeeper();
        Task SyncAsync(params string[] upstream) => new Harness { Upstream = [.. upstream], Unread = unread }.SyncAsync();
        string Dosed(string amounts) => Loop(LoopKept, Now.AddMinutes(-2)).Replace("\"carbs\":20", amounts);

        await SyncAsync(Dosed("\"carbs\":\"some\""), Unreadable(LoopGone, Now.AddMinutes(-3)));
        unread.Standing.Values.Select(r => (r.Kind, r.At)).Should().BeEquivalentTo(
        [
            (UnreadRecordKind.Carbs, (DateTime?)Now.AddMinutes(-2).UtcDateTime),
            (UnreadRecordKind.Record, Now.AddMinutes(-3).UtcDateTime),
        ]);

        await SyncAsync(Dosed("\"insulin\":\"some\""), Unreadable(LoopGone, Now.AddMinutes(-3)));
        unread.Standing.Values.Select(r => r.Kind).Should().BeEquivalentTo([UnreadRecordKind.Insulin, UnreadRecordKind.Record]);

        await SyncAsync(Dosed("\"carbs\":20"), Loop(LoopGone, Now.AddMinutes(-3)));
        unread.Standing.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"insulin\":5", UnreadRecordKind.Insulin)]
    [InlineData("\"insulin\":0,\"carbs\":20", UnreadRecordKind.Carbs)]
    [InlineData("\"eventType\":\"Temp Basal\",\"absolute\":1.2", UnreadRecordKind.Insulin)]
    [InlineData("\"eventType\":\"Temp Basal\",\"absolute\":0,\"duration\":30", UnreadRecordKind.Insulin)]
    [InlineData("\"eventType\":\"Temp Basal\",\"absolute\":0,\"duration\":0", UnreadRecordKind.Record)]
    [InlineData("\"notes\":\"x\"", UnreadRecordKind.Record)]
    public async Task A_treatment_that_cannot_be_read_at_all_is_reported_by_the_dose_it_holds(string fields, UnreadRecordKind kind)
    {
        var harness = new Harness
        {
            Upstream = [Loop(LoopKept, Now.AddMinutes(-2)), Unreadable(LoopGone, Now.AddMinutes(-3)).Replace("\"boluscalc\"", fields + ",\"boluscalc\"")],
        };

        await harness.SyncAsync();

        harness.Unread.Standing.Values.Should().ContainSingle().Which.Kind.Should().Be(kind);
    }

    [Fact]
    public async Task The_key_of_a_document_without_an_id_holds_nothing_of_it()
    {
        var harness = new Harness { Upstream = [Loop(LoopKept, Now.AddMinutes(-2)), Unreadable(null, Now.AddMinutes(-3))] };

        await harness.SyncAsync();

        harness.Unread.Standing.Keys.Should().ContainSingle().Which.Should().MatchRegex("^Treatment:[0-9a-f]{64}$");
    }

    /// <summary>The nth of a set of ids in the shape Mongo mints.</summary>
    private static string KeptId(int n) => $"ccccccccccccccccccccccc{n}";

    /// <summary>Doses kept on rows stored before the window, whose documents were last read in it.</summary>
    private static Harness WithKeptDoses(int count, bool lookupFails = false, bool ignoresFilter = false) => new()
    {
        Upstream = [Loop(LoopKept, Now.AddMinutes(-30))],
        Stored = [LoopKept],
        KnownKept = [.. Enumerable.Range(1, count).Select(KeptId)],
        LookupFails = lookupFails,
        LookupIgnoresFilter = ignoresFilter,
    };

    [Fact]
    public async Task Past_the_limit_the_kept_doses_stay_until_a_later_sync_and_the_log_gives_the_counts()
    {
        var harness = WithKeptDoses(5);

        await harness.SyncAsync();
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([KeptId(1), KeptId(2), KeptId(3)]);
        var warning = harness.Log.Warnings.Should().ContainSingle(w => w.Contains("kept for an unread one")).Subject;
        warning.Should().Contain("5 stored treatments").And.Contain("looking 3 up").And.Contain("keeping 2")
            .And.NotContain(KeptId(4));

        await harness.SyncAsync();
        harness.Deleted.Should().HaveCount(2);
        harness.Deleted[1].Should().BeEquivalentTo([KeptId(4), KeptId(5)]);
        harness.State.Resume.Should().NotContainKey("KeptDosesRecorded");
        harness.State.Vendor.Should().NotContainKey("KeptDoses").And.NotContainKey("KeptDosesLookedUpThrough");
    }

    /// <summary>The row is older than any window reaches, so forgotten it would keep its dose for good.</summary>
    [Fact]
    public async Task A_kept_dose_is_remembered_while_its_document_is_recent_however_old_its_row_is()
    {
        var harness = WithKeptDoses(1);
        harness.KnownKeptStoredAt = Now.AddDays(-8);

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([KeptId(1)]);
    }

    /// <summary>
    /// Forgotten sooner, a row would keep its dose for good once the source deletes the document. No later sync looks at
    /// one whose row and document are both older.
    /// </summary>
    [Fact]
    public async Task A_kept_dose_is_remembered_until_its_document_is_a_week_old()
    {
        var harness = new Harness
        {
            LastFullReconcile = Now.UtcDateTime.AddMinutes(-20),
            Upstream = [Loop(LoopKept, Now.AddMinutes(-30))],
            Stored = [LoopKept],
            KnownKept = [KeptId(1), KeptId(2)],
            KnownKeptStoredAt = Now.AddDays(-9),
            KnownKeptDocumentAge = i => i == 0 ? TimeSpan.FromDays(6) : TimeSpan.FromDays(8),
        };

        await harness.SyncAsync();

        harness.State.Vendor.Should().ContainKey("KeptDoses").WhoseValue!.AsArray()
            .Should().ContainSingle().Which!.ToJsonString().Should().Contain(KeptId(1));
    }

    /// <summary>The write renames the treatment as the store does, so its kept dose is known only by the id it is stored under.</summary>
    [Fact]
    public async Task The_sync_that_writes_a_document_records_the_dose_it_keeps_and_so_does_the_next()
    {
        var harness = new Harness
        {
            Upstream =
            [
                Loop(LoopKept, Now.AddMinutes(-2)),
                Loop(LoopGone, Now.AddMinutes(-3)).Replace("\"carbs\":20", "\"carbs\":\"2,5\""),
            ],
            KeepsDose = [LoopGone],
        };
        // The sync reads this gap after the catch-up, so it reads the document twice.
        harness.State.Resume["Treatments.Through"] = Now.UtcDateTime.AddMinutes(-5);
        harness.State.Resume["Treatments.GapFrom"] = Now.UtcDateTime.AddHours(-2);
        harness.State.Resume["Treatments.GapTo"] = Now.UtcDateTime.AddHours(-1);

        for (var sync = 0; sync < 2; sync++)
        {
            harness.CrawledIds.Clear();
            harness.RepublishedIds.Clear();
            await harness.SyncAsync();
            harness.CrawledIds.Concat(harness.RepublishedIds).Should().Contain(LoopGone);
            harness.State.Vendor.Should().ContainKey("KeptDoses").WhoseValue!.AsArray()
                .Should().ContainSingle().Which!.ToJsonString().Should().Contain(LoopGone);
        }
    }

    /// <summary>The read has no treatment with a UUID, so no lookup of one can be trusted.</summary>
    [Fact]
    public async Task Kept_doses_that_no_lookup_can_decide_take_no_place()
    {
        var harness = WithKeptDoses(1);
        harness.KnownKept = [TrioKept, TrioGone, "33333333-3333-4333-8333-333333333333", .. harness.KnownKept];

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([KeptId(1)]);
        harness.State.Vendor.Should().ContainKey("KeptDoses").WhoseValue!.ToJsonString().Should().Contain(TrioKept);
    }

    [Fact]
    public async Task Kept_doses_whose_lookup_fails_each_time_do_not_hold_the_places()
    {
        var harness = WithKeptDoses(6);
        harness.LookupFailsFor = [KeptId(1)];

        await harness.SyncAsync();
        await harness.SyncAsync();

        harness.Deleted.Should().HaveCount(2);
        harness.Deleted[0].Should().BeEquivalentTo([KeptId(2), KeptId(3)]);
        harness.Deleted[1].Should().BeEquivalentTo([KeptId(4), KeptId(5), KeptId(6)]);
        harness.State.Vendor.Should().ContainKey("KeptDoses").WhoseValue!.ToJsonString().Should().Contain(KeptId(1));
    }

    /// <summary>The kept doses go round from the oldest document, here that of the last id.</summary>
    [Fact]
    public async Task The_turn_starts_again_from_the_first_kept_dose_after_the_last()
    {
        var harness = WithKeptDoses(5);
        harness.KnownKeptDocumentAge = i => TimeSpan.FromMinutes(40 + i);
        harness.LookupFailsFor = [.. harness.KnownKept];

        await harness.SyncAsync();
        AskedFor().Should().BeEquivalentTo([KeptId(5), KeptId(4), KeptId(3)]);

        harness.LookupUrls.Clear();
        await harness.SyncAsync();
        AskedFor().Should().BeEquivalentTo([KeptId(2), KeptId(1), KeptId(5)]);
        harness.Deleted.Should().BeEmpty();

        IEnumerable<string> AskedFor() => harness.KnownKept.Where(id => harness.LookupUrls.Any(u => u.Contains(id)));
    }

    /// <summary>
    /// The missing rows that keep a dose are on neither side of the share, so four missing of the five others stop
    /// every delete, however many kept doses are stored beside them.
    /// </summary>
    [Fact]
    public async Task Missing_rows_with_a_kept_dose_do_not_hide_that_most_other_rows_are_missing()
    {
        var harness = WithKeptDoses(0);
        harness.KnownKept = [.. Enumerable.Range(10, 15).Select(n => $"cccccccccccccccccccccc{n}")];
        harness.Stored.UnionWith(harness.KnownKept);
        harness.Stored.UnionWith(Enumerable.Range(1, 4).Select(n => $"ddddddddddddddddddddddd{n}"));

        await harness.SyncAsync();

        harness.Deleted.Should().BeEmpty();
        harness.Lookups.Should().NotBeEmpty().And.NotContain(l => l.Contains("cccccccccc"), "only the other rows are searched for as moved");
    }

    /// <summary>Four of the five rows in the window are missing, which would delete none if they kept no dose.</summary>
    [Fact]
    public async Task Missing_rows_in_the_window_that_keep_a_dose_are_looked_up_however_large_their_share()
    {
        var harness = WithKeptDoses(4);
        harness.Stored.UnionWith(harness.KnownKept);

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([KeptId(1), KeptId(2), KeptId(3)]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_kept_dose_stays_when_the_lookup_fails_or_the_source_ignores_the_id(bool fails, bool ignoresFilter)
    {
        var harness = WithKeptDoses(1, fails, ignoresFilter);

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        harness.State.Vendor.Should().ContainKey("KeptDoses");
        if (ignoresFilter)
            harness.LookupUrls.Should().Contain(u => !u.Contains("created_at") && u.Contains(KeptId(1)));
    }

    /// <summary>The list is there without its stamp, so a sync that read it would look the dose up.</summary>
    [Fact]
    public async Task A_sync_with_no_unread_dose_reads_no_list_asks_the_store_nothing_and_looks_nothing_up()
    {
        var harness = WithKeptDoses(1);
        harness.State.Resume.Remove("KeptDosesRecorded");

        await harness.SyncAsync();

        harness.KeptDosesAskedFor.Should().Be(0);
        harness.Lookups.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>With no id to read, the document could be any stored row the read did not return.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(MongoIdB, true)]
    public async Task A_missing_row_near_a_document_that_cannot_be_read_is_deleted_only_when_that_has_an_id_of_its_own(
        string? unreadableId, bool deleted)
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30)), Unreadable(unreadableId, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.SelectMany(ids => ids).Should().Equal(deleted ? [TrioGone] : []);
    }

    [Fact]
    public async Task A_page_of_which_nothing_can_be_read_fails_the_sync_and_deletes_nothing()
    {
        var harness = new Harness
        {
            Upstream = [Unreadable(LoopKept, Now.AddMinutes(-2)), Unreadable(LoopGone, Now.AddMinutes(-3))],
            Stored = [LoopKept, LoopGone],
        };

        (await harness.SyncAsync()).Success.Should().BeFalse();

        harness.CrawledIds.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_lookup_deletes_nothing_and_does_not_fail_the_sync()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
            LookupFails = true,
        };

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_that_cannot_find_what_it_just_returned_deletes_nothing()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
            LookupFindsNothing = true,
        };

        await harness.SyncAsync();

        harness.Lookups.Should().Equal($"find[id]={TrioKept}", $"find[identifier][$in]={TrioKept},{MongoObjectId.Coerce(TrioKept)}");
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_the_lookup_still_finds_is_kept_and_not_looked_up_again()
    {
        // Missing from the read, as a record with a created_at outside the window would be, but the
        // source still has it.
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
            AlsoUpstream = [TrioGone],
        };

        await harness.SyncAsync();
        var firstLookups = harness.Lookups.Count;
        await harness.SyncAsync();

        harness.Deleted.Should().BeEmpty();
        harness.Lookups.Skip(firstLookups).Should().NotContain($"find[id]={TrioGone}");
    }

    [Fact]
    public async Task Another_source_with_a_later_clock_does_not_forget_this_sources_lookups()
    {
        var memory = new RecordLookups();
        var harness = new Harness
        {
            LookupMemory = memory,
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
            AlsoUpstream = [TrioGone],
        };
        var later = Now.AddDays(7);
        var elsewhere = new Harness
        {
            LookupMemory = memory,
            At = later,
            LatestStored = later.AddMinutes(-10),
            Upstream = [Trio(MongoIdB, TrioKept, later.AddMinutes(-30))],
            Stored = [TrioKept, LoopGone],
            AlsoUpstream = [LoopGone],
        };

        await harness.SyncAsync();
        var firstLookups = harness.Lookups.Count;
        await elsewhere.SyncAsync();
        await harness.SyncAsync();

        elsewhere.Lookups.Should().Contain(l => l.EndsWith(LoopGone), "the later source looked its own treatment up");
        harness.Lookups.Skip(firstLookups).Should().NotContain($"find[id]={TrioGone}");
    }

    [Fact]
    public async Task Another_tenants_lookup_on_the_same_site_does_not_stand_for_this_tenants()
    {
        var memory = new RecordLookups();
        const string site = "https://shared.ns.example";
        var first = new Harness
        {
            LookupMemory = memory,
            Url = site,
            Tenant = Guid.NewGuid(),
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
            AlsoUpstream = [TrioGone],
        };
        var second = new Harness
        {
            LookupMemory = memory,
            Url = site,
            Tenant = Guid.NewGuid(),
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
        };

        await first.SyncAsync();
        await second.SyncAsync();

        first.Deleted.Should().BeEmpty();
        second.Lookups.Should().Contain($"find[id]={TrioGone}", "the first tenant's lookup was of its own copy");
        second.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([TrioGone]);
    }

    /// <summary>Five missing are most of a small window, and eleven are too many however large it is.</summary>
    [Theory]
    [InlineData(5, 1)]
    [InlineData(11, 60)]
    public async Task A_source_missing_much_of_the_window_deletes_nothing(int missing, int held)
    {
        var kept = Enumerable.Range(0, held).Select(i => $"11111111-1111-4111-8111-{i:x12}").ToList();
        var harness = new Harness
        {
            Upstream = [.. kept.Select((id, i) => Trio($"bbbbbbbbbbbbbbbbbbbb{i:x4}", id, Now.AddMinutes(-30)))],
            Stored = [.. kept, .. Enumerable.Range(0, missing).Select(i => $"cccccccc-cccc-4ccc-8ccc-{i:x12}")],
        };

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Lookups.Select(l => l[..l.IndexOf('=')]).Distinct().Should().Equal(
            ["find[_id][$in]", "find[id][$in]", "find[identifier][$in]"], "they are searched for as moved, in lists, and none is looked up to delete it");
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sparse_window_can_still_lose_its_one_deleted_treatment()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioGone, TrioKept],
        };

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle();
    }

    [Fact]
    public async Task Treatments_the_crawl_did_not_publish_are_published_again()
    {
        // Both sit below the crawl's resume point: one a late upload, one an in-place edit of a
        // stored treatment. Which of them the store takes is its decision.
        var harness = new Harness
        {
            LatestStored = Now.AddMinutes(-5),
            Upstream =
            [
                Loop(LoopKept, Now.AddMinutes(-3)),
                Trio(MongoIdA, TrioKept, Now.AddMinutes(-40)),
                Loop(LoopGone, Now.AddMinutes(-50)),
            ],
            Stored = [TrioKept, LoopKept],
        };

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.CrawledIds.Should().Equal(LoopKept);
        harness.RepublishedIds.Should().BeEquivalentTo([MongoIdA, LoopGone]);
        harness.Republished.Should().OnlyContain(t => t.DataSource == Source);
    }

    [Fact]
    public async Task Carb_equivalents_sharing_trios_id_are_each_published_under_their_own_object_id()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-40)), Trio(MongoIdB, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept],
        };

        await harness.SyncAsync();

        harness.RepublishedIds.Should().BeEquivalentTo([MongoIdA, MongoIdB]);
        harness.Republished.Should().OnlyContain(t => TreatmentClientId.Of(t) == TrioKept);
        harness.Lookups.Should().BeEmpty("a row stored under the id the read carries is not missing");
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A future date comes from a server clock that ran ahead, which must not stop the reconciles after it.</summary>
    [Theory]
    [InlineData(-61)]
    [InlineData(30 * 24 * 60)]
    public async Task A_full_reconcile_runs_and_is_recorded_when_the_last_was_over_an_hour_ago_or_is_dated_in_the_future(int lastMinutesFromNow)
    {
        var harness = new Harness
        {
            LastFullReconcile = Now.UtcDateTime.AddMinutes(lastMinutesFromNow),
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
        };

        await harness.SyncAsync();

        harness.CrawlLowerBound.Should().Be(Now.UtcDateTime.AddHours(-25));
        harness.FullReconcileRecorded.Should().Equal(Now.UtcDateTime);
    }

    private static readonly List<SyncDataType> EveryTreatmentType =
    [
        SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.ManualBG,
        SyncDataType.BolusCalculations, SyncDataType.Notes, SyncDataType.DeviceEvents,
    ];

    public static TheoryData<SyncDataType> TreatmentTypes => [.. EveryTreatmentType];

    [Theory]
    [MemberData(nameof(TreatmentTypes))]
    public async Task Each_treatment_type_alone_reads_the_treatments_and_reports_what_was_synced(SyncDataType type)
    {
        var harness = new Harness { Upstream = [Loop(LoopKept, Now.AddMinutes(-2))] };

        var result = await harness.SyncAsync(new SyncRequest { From = Now.UtcDateTime.AddMinutes(-5), DataTypes = [type] });

        harness.CrawledIds.Concat(harness.RepublishedIds).Should().Equal(LoopKept);
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [type] = 1 });
    }

    /// <summary>
    /// A reset of every treatment type forgets the last full reconcile, so the catch-up after it
    /// reconciles in full however recent the last one was. The reset run itself is bounded and
    /// reconciles nothing.
    /// </summary>
    [Fact]
    public async Task The_catch_up_after_a_reset_reconciles_in_full_whenever_the_last_reconcile_was()
    {
        var harness = new Harness
        {
            LastFullReconcile = Now.UtcDateTime.AddMinutes(-20),
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
        };

        await harness.SyncAsync(SyncRequest.Reset(Now.UtcDateTime.AddMinutes(-5), Now.UtcDateTime, EveryTreatmentType));
        harness.FullReconcileRecorded.Should().Equal([(DateTime?)null], "the reset removed the stamp");
        await harness.SyncAsync();

        harness.FullReconcileRecorded.Should().Equal(null, Now.UtcDateTime);
    }

    /// <summary>
    /// The reconcile stamp schedules every treatment type, so a reset of only some of them keeps it
    /// and the catch-up after it reconciles as it would have.
    /// </summary>
    [Fact]
    public async Task A_reset_of_one_treatment_type_keeps_the_last_full_reconcile()
    {
        var harness = new Harness
        {
            LastFullReconcile = Now.UtcDateTime.AddMinutes(-20),
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
        };

        await harness.SyncAsync(SyncRequest.Reset(Now.UtcDateTime.AddMinutes(-5), Now.UtcDateTime, [SyncDataType.CarbIntake]));
        await harness.SyncAsync();

        harness.FullReconcileRecorded.Should().BeEmpty("the reset kept the stamp and the catch-up ran no full reconcile");
        harness.CrawlLowerBound.Should().Be(Now.UtcDateTime.AddMinutes(-5), "a full reconcile reads back 25 hours");
    }

    [Fact]
    public async Task Between_full_reconciles_the_window_comes_from_the_crawls_own_download()
    {
        // Eleven hours below the resume point: inside the created_at envelope the crawl already
        // downloads, and so reconciled without a request of its own.
        var harness = new Harness
        {
            LastFullReconcile = Now.UtcDateTime.AddMinutes(-20),
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddHours(-11))],
            Stored = [TrioKept],
        };

        await harness.SyncAsync();

        harness.TreatmentReads.Should().Be(1);
        harness.CrawlLowerBound.Should().Be(Now.UtcDateTime.AddMinutes(-15));
        harness.RepublishedIds.Should().Equal(MongoIdA);
        harness.FullReconcileRecorded.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_what_the_store_wrote_counts_as_synced()
    {
        var harness = new Harness
        {
            Upstream = [Loop(LoopKept, Now.AddMinutes(-40)), Loop(LoopGone, Now.AddMinutes(-50))],
            Stored = [LoopKept, LoopGone],
            Written = 1,
        };

        var result = await harness.SyncAsync();

        harness.Republished.Should().HaveCount(2);
        result.ItemsSynced[SyncDataType.CarbIntake].Should().Be(1);
    }

    [Fact]
    public async Task A_failed_read_deletes_nothing()
    {
        var harness = new Harness
        {
            ReadFails = true,
            Stored = [TrioKept, TrioGone],
        };

        var result = await harness.SyncAsync();

        result.Success.Should().BeFalse();
        harness.Deleted.Should().BeEmpty();
        harness.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_read_deletes_nothing()
    {
        var harness = new Harness { Stored = [TrioKept, TrioGone] };

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Lookups.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_this_connectors_rows_are_asked_about_or_deleted()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
        };

        await harness.SyncAsync();

        harness.StoredAskedOf.Should().Equal(Source);
        harness.DeletedFrom.Should().Equal(Source);
    }

    [Fact]
    public async Task A_ranged_re_import_does_not_reconcile()
    {
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdA, TrioKept, Now.AddMinutes(-30))],
            Stored = [TrioKept, TrioGone],
        };

        await harness.SyncAsync(new SyncRequest
        {
            From = Now.UtcDateTime.AddDays(-2),
            To = Now.UtcDateTime.AddDays(-1),
            DataTypes = [.. NightscoutTreatmentSwitches.Types],
        });

        harness.StoredAskedOf.Should().BeEmpty();
        harness.Republished.Should().BeEmpty();
        harness.Lookups.Should().BeEmpty();
    }

    /// <summary>
    /// Nocturne stores a treatment it wrote back under its own key, and Nightscout 15.0.7+ returns
    /// the copy under a <c>_id</c> it minted, with that key as <c>identifier</c>. The read therefore
    /// counts the identifier, and the lookup falls back to it, or the treatment would be deleted as
    /// gone from the source.
    /// </summary>
    [Fact]
    public async Task A_treatment_nocturne_wrote_back_is_recognised_by_its_identifier()
    {
        const string ownKey = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        const string missingKey = "0198c2a4-1f3b-7c2d-9e55-000000000000";
        var harness = new Harness
        {
            Upstream =
            [
                Trio(MongoIdB, TrioKept, Now.AddMinutes(-20)),
                WrittenBack(MongoIdA, ownKey, Now.AddMinutes(-30)),
            ],
            Stored = [ownKey, TrioKept, missingKey],
            AlsoUpstreamByIdentifier = [missingKey],
        };

        await harness.SyncAsync();

        harness.Deleted.Should().BeEmpty();
        const string missingUpper = "0198C2A4-1F3B-7C2D-9E55-000000000000";
        harness.Lookups.Should().ContainInOrder(
            $"find[id][$in]={missingKey},{missingUpper}",
            $"find[identifier][$in]={missingKey},{missingUpper},{MongoObjectId.Coerce(missingKey)}");
        harness.Lookups.Should().NotContain(l => l.Contains(ownKey), "the read served it as an identifier, so it is neither missing nor the canary");
    }

    /// <summary>
    /// A row written before write-back coerced its key is relabelled to the connector under that
    /// key, while its copy upstream sits under the key's coerced form as <c>identifier</c>, the uuid
    /// prefix or the hash. Missing from the read, it is looked up under both forms at once, and kept.
    /// </summary>
    [Theory]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-0000000000aa", "0198c2a4-1f3b-7c2d-9e55-0000000000aa,0198C2A4-1F3B-7C2D-9E55-0000000000AA")]
    [InlineData("pump-history-42", "pump-history-42")]
    public async Task A_relabelled_row_whose_copy_sits_under_its_coerced_key_is_kept(string storedKey, string storedForms)
    {
        var coerced = MongoObjectId.Coerce(storedKey)!;
        var harness = new Harness
        {
            Upstream = [Trio(MongoIdB, TrioKept, Now.AddMinutes(-20))],
            Stored = [TrioKept, storedKey],
            AlsoUpstreamByIdentifier = [coerced],
        };

        await harness.SyncAsync();

        harness.Deleted.Should().BeEmpty();
        harness.Lookups.Should().Contain($"find[identifier][$in]={storedForms},{coerced}");
        harness.Lookups.Count(l => l.StartsWith("find[identifier]", StringComparison.Ordinal)).Should().Be(1,
            "the canary was found by id, and the stored key's forms share one query");
    }

    private static string WrittenBack(string mongoId, string identifier, DateTimeOffset at) =>
        $$"""{"_id":"{{mongoId}}","identifier":"{{identifier}}","enteredBy":"nocturne","eventType":"Carb Correction","carbs":20,"created_at":"{{at.UtcDateTime:o}}"}""";

    private static string Trio(string mongoId, string trioId, DateTimeOffset at) =>
        $$"""{"_id":"{{mongoId}}","id":"{{trioId}}","enteredBy":"Trio","eventType":"Carb Correction","carbs":20,"created_at":"{{at.UtcDateTime:o}}"}""";

    private static string Loop(string mongoId, DateTimeOffset at) =>
        $$"""{"_id":"{{mongoId}}","syncIdentifier":"loop-sync-{{mongoId}}","enteredBy":"Loop","eventType":"Carb Correction","carbs":20,"created_at":"{{at.UtcDateTime:o}}"}""";

    private static HttpResponseMessage Json(IEnumerable<string> treatments) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent($"[{string.Join(',', treatments)}]", Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage Failure() =>
        new(HttpStatusCode.InternalServerError) { Content = new StringContent("") };

    private sealed class Harness : HttpMessageHandler
    {
        /// <summary>What the connector remembers of its lookups; give two harnesses one to share it.</summary>
        public RecordLookups LookupMemory { get; init; } = new();

        public ListLogger<NightscoutConnectorService> Log { get; } = new();

        public Guid Tenant { get; init; } = SettableTenantAccessor.DefaultTenantId;

        public string Url { get; init; } = $"https://{Guid.NewGuid():N}.ns.example";

        public DateTimeOffset At { get; init; } = Now;
        public DateTimeOffset LatestStored { get; init; } = Now.AddMinutes(-10);
        public List<string> Upstream { get; init; } = [];
        public HashSet<string> AlsoUpstream { get; init; } = [];
        public HashSet<string> AlsoUpstreamByIdentifier { get; init; } = [];
        public HashSet<string> Stored { get; init; } = [];
        public bool ReadFails { get; init; }
        public bool LookupFails { get; init; }
        public bool LookupFindsNothing { get; init; }

        /// <summary>The ids no lookup of which the source answers.</summary>
        public HashSet<string> LookupFailsFor { get; set; } = [];

        /// <summary>Whether a lookup by id with no time bound serves a treatment, whichever id it names.</summary>
        public bool LookupIgnoresFilter { get; init; }

        /// <summary>The ids of the kept doses an earlier sync recorded.</summary>
        public IReadOnlyList<string> KnownKept { get; set; } = [];

        /// <summary>When the rows of <see cref="KnownKept"/> were stored; 30 hours ago when null.</summary>
        public DateTimeOffset? KnownKeptStoredAt { get; set; }

        /// <summary>How long ago an earlier sync last read the document of each of <see cref="KnownKept"/>, by its index there.</summary>
        public Func<int, TimeSpan> KnownKeptDocumentAge { get; set; } = _ => TimeSpan.FromMinutes(40);

        /// <summary>The ids stored with a kept dose, 30 hours ago.</summary>
        public HashSet<string> KeepsDose { get; init; } = [];

        public int KeptDosesAskedFor { get; private set; }
        private const string FullReconcileKey = "TreatmentsFullReconcile";

        public DateTime? LastFullReconcile { get; init; }
        public int? Written { get; init; }

        /// <summary>Whether the store refuses every recent publish after it deleted a treatment.</summary>
        public bool RefusesAfterADelete { get; init; }

        public List<Treatment> Republished { get; } = [];

        /// <summary>The ids the crawl offered the store, as the source served them.</summary>
        public List<string?> CrawledIds { get; } = [];

        /// <summary>The ids the reconcile offered the store, as the source served them.</summary>
        public List<string?> RepublishedIds { get; } = [];
        public List<IReadOnlySet<string>> Deleted { get; } = [];
        public List<string> DeletedFrom { get; } = [];
        public List<string> StoredAskedOf { get; } = [];
        public List<string> Lookups { get; } = [];
        public List<string> LookupUrls { get; } = [];
        public List<DateTime?> FullReconcileRecorded { get; } = [];

        /// <summary>The connector's state, kept across this harness's runs; seeded on first use.</summary>
        public InMemoryConnectorStateStore State => _state ??= NewState();

        public InMemoryUnreadRecordKeeper Unread { get; init; } = new();

        private InMemoryConnectorStateStore? _state;

        private InMemoryConnectorStateStore NewState()
        {
            InMemoryConnectorStateStore state = null!;
            state = new InMemoryConnectorStateStore
            {
                OnWrite = key =>
                {
                    if (key == FullReconcileKey)
                        FullReconcileRecorded.Add(state.Resume.TryGetValue(key, out var at) ? at : null);
                },
            };
            if (LastFullReconcile is { } last)
                state.Resume[FullReconcileKey] = last;
            if (KnownKept.Count > 0)
            {
                state.Resume["KeptDosesRecorded"] = At.UtcDateTime.AddHours(-1);
                state.Vendor["KeptDoses"] = JsonSerializer.SerializeToNode(KnownKept.Select((id, i) => new
                {
                    Id = id,
                    SourceId = id,
                    StoredAt = (KnownKeptStoredAt ?? At.AddHours(-30)).UtcDateTime,
                    DocumentAt = At.UtcDateTime - KnownKeptDocumentAge(i),
                }))!;
            }

            return state;
        }
        public int TreatmentReads { get; private set; }
        public DateTime? CrawlLowerBound { get; private set; }

        public Task<SyncResult> SyncAsync(SyncRequest? request = null)
        {
            var config = new NightscoutConnectorConfiguration { Url = Url, ApiSecret = "secret" };
            return NewService().SyncDataAsync(
                request ?? new SyncRequest { From = At.UtcDateTime.AddMinutes(-5), To = null, DataTypes = [SyncDataType.CarbIntake] },
                config,
                CancellationToken.None);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            if (url.Contains("/api/v1/entries.json", StringComparison.Ordinal))
                return Task.FromResult(Json([]));
            if (!url.Contains("/api/v1/treatments.json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var lookup = System.Text.RegularExpressions.Regex.Match(url, @"find\[(_id|id)\]=(.+)$");
            var byClientId = System.Text.RegularExpressions.Regex.Matches(url, @"&find\[id\]\[\$in\]\[\d+\]=([^&]+)");
            var byIdentifier = System.Text.RegularExpressions.Regex.Matches(url, @"&find\[identifier\]\[\$in\]\[\d+\]=([^&]+)");
            var byIdIn = System.Text.RegularExpressions.Regex.Matches(url, @"&find\[_id\]\[\$in\]\[\d+\]=([^&]+)");
            var byStringId = System.Text.RegularExpressions.Regex.Match(url, @"&find\[_id\]\[\$regex\]=\^\((.+)\)\$$");
            if (lookup.Success || byStringId.Success || byIdIn.Count > 0 || byClientId.Count > 0 || byIdentifier.Count > 0)
            {
                var (field, ids) = lookup.Success
                    ? (lookup.Groups[1].Value, new[] { lookup.Groups[2].Value })
                    : byStringId.Success
                        ? ("_id", byStringId.Groups[1].Value.Split('|'))
                    : byIdIn.Count > 0
                        ? ("_id", byIdIn.Select(m => m.Groups[1].Value).ToArray())
                    : byClientId.Count > 0
                        ? ("id", byClientId.Select(m => m.Groups[1].Value).ToArray())
                        : ("identifier", byIdentifier.Select(m => m.Groups[1].Value).ToArray());
                Lookups.Add(lookup.Success ? $"find[{field}]={ids[0]}" : $"find[{field}][$in]={string.Join(',', ids)}");
                LookupUrls.Add(url);
                if (LookupFails || LookupFailsFor.Overlaps(ids))
                    return Task.FromResult(Failure());

                var ignoresFilter = LookupIgnoresFilter && !url.Contains("find[created_at]", StringComparison.Ordinal);
                var found = ignoresFilter || !LookupFindsNothing && ids.Any(id =>
                    (field == "identifier" ? AlsoUpstreamByIdentifier : AlsoUpstream).Contains(id)
                    || Upstream.Any(doc => doc.Contains($"\"{field}\":\"{id}\"", StringComparison.Ordinal)));
                return Task.FromResult(Json(found ? [Upstream.FirstOrDefault() ?? "{}"] : []));
            }

            TreatmentReads++;
            var gte = System.Text.RegularExpressions.Regex.Match(url, @"find\[created_at\]\[\$gte\]=([^&]+)");
            if (gte.Success && CrawlLowerBound is null)
                CrawlLowerBound = DateTime.Parse(gte.Groups[1].Value, null,
                    System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime().AddHours(14);

            return Task.FromResult(ReadFails ? Failure() : Json(Upstream));
        }

        /// <summary>The store names each treatment it keeps by an id of its own, which the source does not know.</summary>
        private void RenameAsStored(IEnumerable<Treatment> published)
        {
            foreach (var treatment in published)
            {
                _storedUnder.TryAdd(treatment, treatment.Id);
                treatment.Id = Guid.CreateVersion7().ToString();
            }
        }

        private readonly Dictionary<Treatment, string?> _storedUnder = new(ReferenceEqualityComparer.Instance);

        private IReadOnlyDictionary<Treatment, StoredTreatmentKey> KeptDosesOf(IEnumerable<Treatment> treatments)
        {
            var kept = new Dictionary<Treatment, StoredTreatmentKey>(ReferenceEqualityComparer.Instance);
            foreach (var treatment in treatments)
            {
                if (_storedUnder.GetValueOrDefault(treatment, treatment.Id) is { } id && KeepsDose.Contains(id))
                    kept[treatment] = new StoredTreatmentKey(id, At.UtcDateTime.AddHours(-30));
            }

            return kept;
        }

        private NightscoutConnectorService NewService()
        {
            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(LatestStored.UtcDateTime);
            treatments
                .Setup(p => p.PublishTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Treatment>, string, WriteOrigin, CancellationToken>((batch, _, _, _) =>
                {
                    var list = batch.ToList();
                    CrawledIds.AddRange(list.Select(t => t.Id));
                    RenameAsStored(list);
                })
                .ReturnsAsync(true);
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Treatment>, string, WriteOrigin, CancellationToken>((batch, _, _, _) =>
                {
                    var list = batch.ToList();
                    Republished.AddRange(list);
                    RepublishedIds.AddRange(list.Select(t => t.Id));
                    RenameAsStored(list);
                })
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) =>
                    RefusesAfterADelete && Deleted.Count > 0 ? null : Written ?? batch.Count());
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Callback<string, DateTime, DateTime, CancellationToken>((source, _, _, _) => StoredAskedOf.Add(source))
                .ReturnsAsync(() => Stored.ToDictionary(id => id, _ => StoredAt));
            treatments
                .Setup(p => p.GetKeptDosesAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlyCollection<Treatment>>(), It.IsAny<CancellationToken>()))
                .Callback(() => KeptDosesAskedFor++)
                .ReturnsAsync((string _, IReadOnlyCollection<Treatment> asked, CancellationToken _) => KeptDosesOf(asked));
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
                .Callback<string, IReadOnlySet<string>, CancellationToken>((source, ids, _) =>
                {
                    DeletedFrom.Add(source);
                    Deleted.Add(ids);
                })
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) => ids.Count);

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
                new HttpClient(this),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                Log,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                LookupMemory,
                SettableTenantAccessor.Resolved(Tenant),
                new FakeTimeProvider(At),
                publisher.Object);
        }
    }
}
