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
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// Each catch-up reads again, by id, the overrides and temporary targets the connector holds as open
/// or indefinite, and publishes those the source has since given a duration as the crawl publishes. It reads
/// the closed ones of the last days again too, and offers them to the recent publish, which writes a changed one.
/// </summary>
public class NightscoutOpenSpanRecheckTests
{
    private const string PositionKey = "OpenSpansRecheckedThrough";
    private const string MissingKey = "OpenSpansMissing";
    private const int PerSync = NightscoutConnectorServiceBase<NightscoutConnectorConfiguration>.OpenSpansPerSync;

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DaysAgo = Now.AddDays(-6);

    private const string Override1 = "aaaaaaaaaaaaaaaaaaaaaaa1";
    private const string Override2 = "aaaaaaaaaaaaaaaaaaaaaaa2";

    private const string StoredHidden = "bbbbbbbbbbbbbbbbbbbbbbb1";
    private const string StoredGone = "bbbbbbbbbbbbbbbbbbbbbbb2";

    private static readonly DateTime StoredAt = Now.UtcDateTime.AddMinutes(-30);

    private static void Carbs(JsonObject t)
    {
        t["eventType"] = "Carb Correction";
        t["carbs"] = 20;
    }

    private static void Indefinite(JsonObject t)
    {
        t["eventType"] = "Temporary Override";
        t["enteredBy"] = "Loop";
        t["durationType"] = "indefinite";
    }

    private static void Unreadable(JsonObject t) => t["boluscalc"] = "synthetic text";

    private static void Ended(JsonObject t)
    {
        t.Remove("durationType");
        t["duration"] = 4320;
    }

    [Theory]
    [InlineData("15.0.8", 1, 4320)]
    [InlineData("15.0.6", 2, 4320)]
    [InlineData("15.0.8", 1, 1)]
    public async Task An_override_ended_upstream_is_read_again_by_id_and_published(string version, int idReads, int minutes)
    {
        var harness = new Harness(version);
        harness.Upstream.Add(Override1, DaysAgo, Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Upstream.Edit(Override1, t =>
        {
            Ended(t);
            t["duration"] = minutes;
        });

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().HaveCount(idReads,
            "15.0.6 matches an ObjectId only through a plain find[_id], so the batch read is followed by one");
        var published = harness.Published.SelectMany(b => b).Should().ContainSingle().Subject;
        published.Id.Should().Be(Override1);
        published.Duration.Should().Be(minutes);
        published.DataSource.Should().Be(Harness.Source);
        harness.Republished.Should().BeEmpty("a span has no fingerprint for the recent rule to compare");
    }

    /// <summary>
    /// The source holds the unreadable overrides, at a time far from their spans', so those are neither ended nor deleted
    /// and do not count as missing. Of the others one is ended and one is deleted.
    /// </summary>
    [Fact]
    public async Task Overrides_whose_documents_cannot_be_read_stay_and_do_not_keep_a_deleted_one()
    {
        var harness = new Harness("15.0.8");
        string[] unreadable = [.. Enumerable.Range(0, 4).Select(i => $"dddddddddddddddddddd{i:x4}")];
        foreach (var id in unreadable)
            harness.Upstream.Add(id, DaysAgo.AddDays(-2), Unreadable);
        harness.Upstream.Add(Override2, DaysAgo, t => { Indefinite(t); Ended(t); });
        foreach (var id in (string[])[Override2, StoredGone, .. unreadable])
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.UtcDateTime));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Published.SelectMany(b => b).Select(t => t.Id).Should().Equal(Override2);
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([StoredGone]);
    }

    /// <summary>Loop's own id, kept as a string <c>_id</c> by releases before 15.0.8.</summary>
    [Fact]
    public async Task An_override_under_a_string_id_is_found_by_the_batch_read()
    {
        const string loopId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.6");
        harness.Upstream.Add(loopId, DaysAgo, t => { Indefinite(t); Ended(t); }, asObjectId: false);
        harness.Open.Add(new StoredTreatmentKey(loopId, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().ContainSingle().Which.Should().Contain($"find[_id][$in][0]={loopId}");
        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Duration.Should().Be(4320);
    }

    /// <summary>
    /// A uuid is stored in lower case and the source keeps the case its uploader sent, so the batch read asks
    /// for each case of it, and the copy it returns names the span.
    /// </summary>
    [Fact]
    public async Task An_override_stored_in_lower_case_is_found_under_the_upper_case_string_id_its_uploader_sent()
    {
        const string loopId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.6");
        harness.Upstream.Add(loopId.ToUpperInvariant(), DaysAgo, t => { Indefinite(t); Ended(t); }, asObjectId: false);
        harness.Open.Add(new StoredTreatmentKey(loopId, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().ContainSingle().Which.Should().Contain($"find[_id][$in][1]={loopId.ToUpperInvariant()}");
        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Duration.Should().Be(4320);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>Trio's own <c>id</c> is an upper-case uuid, which the span holds in lower case.</summary>
    [Fact]
    public async Task An_override_stored_in_lower_case_is_kept_while_the_source_holds_it_under_its_uploaders_upper_case_id()
    {
        const string servedClientId = "11111111-1111-4111-8111-111111111111";
        const string spanId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddHours(-1), t => { Carbs(t); t["id"] = servedClientId; });
        harness.Upstream.Add("ccccccccccccccccccccccc2", DaysAgo, t => { Indefinite(t); t["id"] = spanId.ToUpperInvariant(); });
        harness.Open.Add(new StoredTreatmentKey(spanId, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[id][$in][1]={spanId.ToUpperInvariant()}"));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The source serves Trio's upper-case <c>id</c>, and the treatment is stored under it in lower case, so the
    /// delete pass finds it among what the read returned and asks the source for nothing.
    /// </summary>
    [Fact]
    public async Task A_stored_treatment_under_a_lower_case_uuid_is_matched_to_the_upper_case_id_the_source_serves()
    {
        const string trioId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, Now.AddMinutes(-10), t => { Carbs(t); t["id"] = trioId.ToUpperInvariant(); });
        harness.Stored = [Override1, trioId];

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().BeEmpty("every stored key is among those the read served");
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task An_override_still_open_upstream_is_not_written_again()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().ContainSingle();
        harness.Published.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>AAPS gives a target it has not ended a duration no date can hold.</summary>
    [Fact]
    public async Task A_target_with_a_duration_past_every_date_is_still_open()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, Now.AddHours(-2), t =>
        {
            t["eventType"] = "Temporary Target";
            t["duration"] = 153722867280912;
        });
        harness.Open.Add(new StoredTreatmentKey(Override1, Now.AddHours(-2).UtcDateTime, Running: true));

        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().HaveCount(2, "a target that runs now is read again after an hour");
        harness.Published.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task An_override_the_source_marked_invalid_is_deleted_not_published()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); t["isValid"] = false; });
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task An_override_gone_from_the_source_is_deleted_once_one_it_holds_is_found()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);
    }

    /// <summary>A span that a person moved to another category stays, so it is as gone in the next sync.</summary>
    [Fact]
    public async Task An_open_override_that_stays_when_it_is_gone_is_not_looked_up_at_every_sync()
    {
        var harness = new Harness("15.0.8") { DeletesNothing = true };
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));

        await harness.SyncAsync();
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.SyncAsync();
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);

        harness.Clock.Advance(TimeSpan.FromHours(6));
        await harness.SyncAsync();
        harness.Deleted.Should().HaveCount(2, "the person can have moved it back");
    }

    /// <summary>The search of every date reads the whole collection. The recheck reads by <c>_id</c> and near the time.</summary>
    [Fact]
    public async Task An_open_override_gone_from_the_source_is_deleted_although_the_search_of_every_date_is_cut_off()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, StoredAt, Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, StoredAt));
        harness.Open.Add(new StoredTreatmentKey(StoredGone, StoredAt));
        harness.Stored = [Override1, StoredGone];
        var cutOff = 0;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!query.Contains("find[created_at][$gte]=1970-01-01", StringComparison.Ordinal))
                return;
            cutOff++;
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();

        cutOff.Should().Be(1);
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([StoredGone]);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(-60d, 1)]
    [InlineData(-5d, 2)]
    [InlineData(5d, 2)]
    [InlineData(0.06, 2)]
    public async Task Trio_lookup_frequency_depends_on_the_planned_end(double? minutesUntilEnd, int reads)
    {
        var harness = new Harness("15.0.8");
        var end = minutesUntilEnd is { } minutes ? Now.AddMinutes(minutes) : (DateTimeOffset?)null;
        harness.Upstream.Add(Override1, DaysAgo, t =>
        {
            t["enteredBy"] = "Trio";
            t["eventType"] = "Exercise";
            t["duration"] = (end - DaysAgo)?.TotalMinutes ?? 0;
        });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime,
            Running: end is null, Trio: true, End: end?.UtcDateTime));

        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().ContainSingle();
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().HaveCount(reads);
        harness.Published.Should().BeEmpty();
    }

    private static Action<JsonObject> Trio(int minutes) => t =>
    {
        t["enteredBy"] = "Trio";
        t["eventType"] = "Exercise";
        t["duration"] = minutes;
    };

    /// <summary>The crawl stores the override, and the recheck has no read of an earlier window to compare it with.</summary>
    [Fact]
    public async Task The_first_sync_of_a_site_with_a_running_Trio_override_succeeds()
    {
        var at = Now.AddHours(-1);
        var harness = new Harness("15.0.8") { NoneStored = true };
        harness.Upstream.Add(Override1, at, Trio(120));
        harness.Open.Add(new StoredTreatmentKey(Override1, at.UtcDateTime, Trio: true, End: at.AddHours(2).UtcDateTime));

        var result = await harness.SyncAsync(new SyncRequest { DataTypes = [SyncDataType.CarbIntake] });

        result.Success.Should().BeTrue(result.Message);
    }

    /// <summary>The start is asked for until the final override is there, and not once it is stored.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_invalid_Trio_override_is_replaced_once_at_its_original_start(bool postedAfterTheSync)
    {
        var harness = new Harness("15.0.8");
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime, Trio: true, End: Now.AddDays(1).UtcDateTime));
        harness.Upstream.Add(Override1, DaysAgo, t =>
        {
            Trio(8640)(t);
            t["isValid"] = false;
        });
        if (!postedAfterTheSync)
            harness.Upstream.Add(Override2, DaysAgo, Trio(4320));

        await harness.SyncAsync();
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);
        harness.Open.Clear();
        if (postedAfterTheSync)
        {
            harness.Published.Should().BeEmpty();
            harness.Upstream.Add(Override2, DaysAgo, Trio(4320));
            await harness.SyncAsync();
        }

        await harness.SyncAsync();

        harness.Published.SelectMany(batch => batch).Should().ContainSingle().Which.Id.Should().Be(Override2);
    }

    /// <summary>A Trio repost is the override, so a copy the recheck finds beside it that names it is not published.</summary>
    [Fact]
    public async Task A_copy_beside_the_trio_repost_it_names_is_not_published()
    {
        const string copy = "eeeeeeeeeeeeeeeeeeeeeee5";
        var harness = new Harness("15.0.8");
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime, Trio: true, End: Now.AddDays(1).UtcDateTime));
        harness.Upstream.Add(Override1, DaysAgo, t => t["isValid"] = false);
        foreach (var (id, names) in new[] { (Override2, (string?)null), (copy, Override2) })
        {
            harness.Upstream.Add(id, DaysAgo, t =>
            {
                t["enteredBy"] = "Trio";
                t["eventType"] = "Exercise";
                t["duration"] = 4320;
                if (names is not null)
                    t["identifier"] = names;
            });
        }

        await harness.SyncAsync();

        harness.Published.SelectMany(batch => batch).Should().ContainSingle().Which.Id.Should().Be(Override2);
    }

    [Fact]
    public async Task A_failed_final_repost_lookup_does_not_block_other_spans_or_retry_forever()
    {
        var harness = OneMissingBesideAFoundOverride();
        harness.Open[0] = harness.Open[0] with { Trio = true, End = Now.AddDays(1).UtcDateTime };
        await harness.SyncAsync();
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);
        harness.Open.Clear();
        var at = DaysAgo.AddDays(1);
        harness.Upstream.Add(StoredGone, at, t => { Indefinite(t); Ended(t); });
        harness.Open.Add(new StoredTreatmentKey(StoredGone, at.UtcDateTime));
        harness.Upstream.FailsWithBadGateway = RangeReadAroundOverride1;

        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        harness.Upstream.Reads.Clear();
        await harness.SyncAsync();
        harness.Upstream.Reads.Should().Contain(uri => RangeReadAroundOverride1(Uri.UnescapeDataString(uri.Query)));
        harness.Published.SelectMany(batch => batch).Should().ContainSingle().Which.Id.Should().Be(StoredGone);

        harness.Upstream.Reads.Clear();
        await harness.SyncAsync();
        harness.Upstream.Reads.Should().NotContain(uri => RangeReadAroundOverride1(Uri.UnescapeDataString(uri.Query)));
    }

    [Fact]
    public async Task A_missing_override_is_kept_while_nothing_vouches_for_the_lookup()
    {
        var harness = new Harness("15.0.8");
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The crawl's own read names a treatment the source holds, which the lookup must find first.</summary>
    [Fact]
    public async Task A_missing_override_is_deleted_once_a_treatment_the_crawl_read_is_found()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddHours(-1), t =>
        {
            t["eventType"] = "Carb Correction";
            t["carbs"] = 10;
        });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);
    }

    /// <summary>
    /// A span stored under an uploader's own <c>id</c> is not an ObjectId, so the canary that vouches
    /// for the lookup must be a served key of that kind: the <c>id</c> of a treatment the crawl read.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_missing_override_under_a_client_id_is_confirmed_gone_by_a_served_client_id_canary(
        bool copyStillUpstream, bool deleted)
    {
        const string servedClientId = "11111111-1111-4111-8111-111111111111";
        const string spanId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddHours(-1), t =>
        {
            t["eventType"] = "Carb Correction";
            t["carbs"] = 10;
            t["id"] = servedClientId;
        });
        if (copyStillUpstream)
            harness.Upstream.Add(spanId.ToUpperInvariant(), DaysAgo, Indefinite, asObjectId: false);
        harness.Open.Add(new StoredTreatmentKey(spanId, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        if (copyStillUpstream)
            harness.Upstream.IdReads.Should().NotContain(q => q.Contains($"find[id]={servedClientId}"),
                "the batch read finds the copy under the other case of its id, so no lookup needs a canary");
        else
            harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[id]={servedClientId}"), "the canary is looked up by its id");
        harness.Deleted.Should().HaveCount(deleted ? 1 : 0);
        if (deleted)
            harness.Deleted.Single().Should().BeEquivalentTo([spanId]);
    }

    private static readonly string[] FourGone = [.. Enumerable.Range(0, 4).Select(i => $"bbbbbbbbbbbbbbbbbbbbbbb{i}")];

    /// <summary>One override the source holds, and four it does not.</summary>
    private static Harness FourMissingBesideOne()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        for (var i = 0; i < FourGone.Length; i++)
            harness.Open.Add(new StoredTreatmentKey(FourGone[i], DaysAgo.AddHours(i + 1).UtcDateTime));
        return harness;
    }

    private static async Task SyncAfterAsync(Harness harness, TimeSpan wait)
    {
        harness.Clock.Advance(wait);
        (await harness.SyncAsync()).Success.Should().BeTrue();
    }

    [Fact]
    public async Task More_than_a_few_missing_overrides_go_once_they_were_missing_three_times()
    {
        var harness = FourMissingBesideOne();

        await harness.SyncAsync();
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        for (var i = 0; i < 10; i++)
            await SyncAfterAsync(harness, TimeSpan.FromMinutes(5));
        harness.Deleted.Should().BeEmpty("a source can answer short for some hours, and the syncs in between do not count");

        await SyncAfterAsync(harness, TimeSpan.FromHours(7));

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo(FourGone);
        harness.State.Vendor.Should().NotContainKey(MissingKey);
    }

    /// <summary>A Trio override that is running is read at every sync, which must not count as another time.</summary>
    [Fact]
    public async Task A_running_Trio_override_among_many_missing_is_not_counted_at_every_sync()
    {
        var harness = FourMissingBesideOne();
        for (var i = 1; i < harness.Open.Count; i++)
            harness.Open[i] = harness.Open[i] with { Trio = true, End = Now.AddDays(3).UtcDateTime };

        for (var i = 0; i < 10; i++)
            await SyncAfterAsync(harness, TimeSpan.FromMinutes(5));

        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_restart_does_not_count_missing_overrides_sooner()
    {
        var harness = FourMissingBesideOne();

        for (var i = 0; i < 4; i++)
        {
            await SyncAfterAsync(harness, TimeSpan.FromMinutes(5));
            harness.Restart();
        }

        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Overrides_a_source_that_answered_short_serves_again_start_over()
    {
        var harness = FourMissingBesideOne();
        await harness.SyncAsync();
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        for (var i = 0; i < FourGone.Length; i++)
            harness.Upstream.Add(FourGone[i], DaysAgo.AddHours(i + 1), Indefinite);

        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.State.Vendor.Should().NotContainKey(MissingKey);
        foreach (var id in FourGone)
            harness.Upstream.Remove(id);
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));

        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The source is on its way back, so the two it does not serve yet are not few missing ones.</summary>
    [Fact]
    public async Task Overrides_that_wait_are_found_gone_three_times_also_when_the_others_are_back()
    {
        var harness = FourMissingBesideOne();
        await harness.SyncAsync();
        for (var i = 0; i < 2; i++)
            harness.Upstream.Add(FourGone[i], DaysAgo.AddHours(i + 1), Indefinite);

        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Deleted.Should().BeEmpty();

        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo(FourGone[2..]);
    }

    /// <summary>A sync reads one page of the open spans, so a waiting one that is not on it can still be open.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overrides_that_wait_are_counted_on_while_other_pages_are_read(bool missingFirst)
    {
        var harness = new Harness("15.0.8");
        void Missing(double hours) => harness.Open.AddRange(
            FourGone.Select((id, i) => new StoredTreatmentKey(id, DaysAgo.AddHours(hours).AddMinutes(i).UtcDateTime)));
        if (missingFirst)
            Missing(0);
        for (var i = 0; i < PerSync; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.Upstream.Add(id, DaysAgo.AddHours(1).AddMinutes(i), Indefinite);
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.AddHours(1).AddMinutes(i).UtcDateTime));
        }
        if (!missingFirst)
            Missing(2);

        for (var round = 0; round < 3; round++)
        {
            harness.Deleted.Should().BeEmpty();
            harness.Upstream.Add($"ccccccccccccccccccccccc{round}", harness.Clock.GetUtcNow().AddHours(6), Carbs);
            await SyncAfterAsync(harness, TimeSpan.FromHours(7));
            await harness.SyncAsync();
        }

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo(FourGone);
    }

    /// <summary>The ones that wait count, or the one left over would go at once as the only one missing.</summary>
    [Fact]
    public async Task One_of_many_missing_that_is_looked_up_later_than_the_others_waits_as_they_do()
    {
        var harness = FourMissingBesideOne();
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddHours(-1), Carbs);
        harness.Upstream.FailsWithBadGateway = query => query.Contains("[$gte]=2026-02-23T00:30", StringComparison.Ordinal)
            && !query.Contains("find[i", StringComparison.Ordinal);
        await harness.SyncAsync();
        harness.State.Vendor[MissingKey]!.AsArray().Should().HaveCount(3, "the lookup of the last one fails");
        harness.Upstream.FailsWithBadGateway = null;

        await SyncAfterAsync(harness, TimeSpan.FromMinutes(61));

        harness.State.Vendor[MissingKey]!.AsArray().Should().HaveCount(4);
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Trio_override_with_a_repost_at_its_start_goes_at_once_however_many_are_missing()
    {
        var harness = FourMissingBesideOne();
        harness.Open[1] = harness.Open[1] with { Trio = true, End = Now.AddDays(1).UtcDateTime };
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Trio(4320));

        await harness.SyncAsync();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([FourGone[0]]);
        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(Override2);
    }

    [Fact]
    public async Task Overrides_closed_here_while_they_waited_do_not_hold_back_another()
    {
        var harness = FourMissingBesideOne();
        await harness.SyncAsync();
        harness.Open.RemoveAll(o => FourGone.Contains(o.LegacyId));
        await SyncAfterAsync(harness, TimeSpan.FromHours(24));
        harness.Open.Add(new StoredTreatmentKey("ccccccccccccccccccccccc9", DaysAgo.AddHours(30).UtcDateTime));
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Deleted.SelectMany(d => d).Should().Equal("ccccccccccccccccccccccc9");
    }

    [Fact]
    public async Task A_last_search_that_fails_once_does_not_start_the_count_over()
    {
        var harness = FourMissingBesideOne();
        await harness.SyncAsync();
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Upstream.FailsWithBadGateway = q => q.Contains("find[_id][$regex]", StringComparison.Ordinal);
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Upstream.FailsWithBadGateway = null;
        harness.State.Vendor.Should().ContainKey(MissingKey);
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Deleted.SelectMany(d => d).Should().BeEquivalentTo(FourGone);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overrides_that_wait_with_nothing_to_vouch_for_the_lookup_are_not_asked_for_at_every_sync(bool trio)
    {
        var harness = FourMissingBesideOne();
        for (var i = 1; trio && i < harness.Open.Count; i++)
            harness.Open[i] = harness.Open[i] with { Trio = true, End = Now.AddDays(3).UtcDateTime };
        await harness.SyncAsync();
        harness.Upstream.Remove(Override1);
        harness.Open.RemoveAt(0);
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        var before = harness.Upstream.IdReads.Count();
        for (var i = 0; i < 10; i++)
            await SyncAfterAsync(harness, TimeSpan.FromMinutes(5));
        (harness.Upstream.IdReads.Count() - before).Should().Be(0);
    }

    [Fact]
    public async Task A_missing_override_does_not_vouch_for_itself()
    {
        const string uuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddHours(-1), Carbs);
        harness.Upstream.Add(Override1, DaysAgo, Indefinite);
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), t => { Indefinite(t); t["id"] = uuid; });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(uuid, DaysAgo.AddHours(1).UtcDateTime));
        await harness.SyncAsync();
        harness.Deleted.Should().BeEmpty();
        harness.Upstream.Remove(Override1);
        harness.Upstream.Remove(Override2);
        await SyncAfterAsync(harness, TimeSpan.FromHours(7));
        harness.Deleted.SelectMany(d => d).Should().Equal(Override1);
    }

    private static Action<JsonObject> Trio(double minutes) => t =>
    {
        t["enteredBy"] = "Trio";
        t["eventType"] = "Exercise";
        t["duration"] = minutes;
    };

    private static bool AroundOverride1(string query) => RangeReadAroundOverride1(query);
    private static bool ByIdOfOverride1(string query) => query.Contains($"find[_id]={Override1}", StringComparison.Ordinal);
    private static bool ByClientKeyOfOverride1(string query) => query.Contains($"find[id]={Override1}", StringComparison.Ordinal);

    public static TheoryData<string, Func<string, bool>> LookupsOfOneOverride() => new()
    {
        { "15.0.8", AroundOverride1 },
        { "15.0.8", ByClientKeyOfOverride1 },
        { "15.0.6", ByIdOfOverride1 },
    };

    /// <summary>The source answers each lookup of one override with an error, sync after sync.</summary>
    [Theory]
    [MemberData(nameof(LookupsOfOneOverride))]
    public async Task A_lookup_that_fails_each_time_holds_back_no_other_override(string version, Func<string, bool> fails)
    {
        const string gone = "aaaaaaaaaaaaaaaaaaaaaab1";
        var harness = new Harness(version);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddDays(1).UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(gone, DaysAgo.AddDays(2).UtcDateTime));
        for (var i = harness.Open.Count; i < PerSync + 1; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.Upstream.Add(id, DaysAgo.AddDays(3).AddMinutes(i), Indefinite);
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.AddDays(3).AddMinutes(i).UtcDateTime));
        }
        harness.Upstream.Add(Override2, DaysAgo.AddDays(1), t => { Indefinite(t); Ended(t); });
        harness.Upstream.FailsWithBadGateway = fails;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(Override2);
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([gone]);
        harness.State.Vendor.Should().ContainKey(PositionKey, "the next sync goes on with the spans after these");

        harness.Upstream.FailsWithBadGateway = null;
        harness.Open.RemoveAll(span => span.LegacyId == Override2 || span.LegacyId == gone);
        await SyncAfterAsync(harness, TimeSpan.FromMinutes(61));
        await harness.SyncAsync();
        harness.Deleted.SelectMany(ids => ids).Should().Equal([gone, Override1], "an override found before vouches for the lookup");
    }

    /// <summary>
    /// Each lookup has ten seconds and all of a sync thirty, retries included, so the types read after the treatments
    /// keep their time. What was not sent has its turn in the next sync, and what failed an hour later.
    /// </summary>
    [Fact]
    public async Task Lookups_of_single_overrides_that_do_not_end_are_cut_off()
    {
        var harness = new Harness("15.0.8");
        string[] ids = [.. Enumerable.Range(0, 5).Select(i => $"0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e6{i}")];
        for (var i = 0; i < ids.Length; i++)
            harness.Open.Add(new StoredTreatmentKey(ids[i], DaysAgo.AddMinutes(i).UtcDateTime));
        var asked = new List<string>();
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!query.Contains("find[id]", StringComparison.Ordinal))
                return;
            asked.Add(ids.Single(query.Contains));
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();
        asked.Should().Equal(ids[..3]);
        await SyncAfterAsync(harness, TimeSpan.FromMinutes(5));
        asked.Should().Equal(ids);
    }

    [Fact]
    public async Task Lookups_of_single_overrides_end_when_answers_have_used_up_their_time()
    {
        var harness = new Harness("15.0.8");
        for (var i = 0; i < 5; i++)
            harness.Open.Add(new StoredTreatmentKey($"0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e6{i}", DaysAgo.AddMinutes(i).UtcDateTime));
        var asked = 0;
        harness.Upstream.BeforeAnswer = (query, _) =>
        {
            if (query.Contains("find[i", StringComparison.Ordinal))
            {
                asked++;
                harness.Clock.Advance(TimeSpan.FromSeconds(4.9));
            }
            return Task.CompletedTask;
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();

        asked.Should().BeInRange(6, 8, "four overrides have two finds each, and the fifth has no time left");
    }

    /// <summary>The canary that vouches for the lookup cannot be asked for, which says nothing of the override read already.</summary>
    [Fact]
    public async Task An_ended_override_is_published_when_the_lookup_that_vouches_for_the_others_fails()
    {
        var harness = OneMissingBesideAFoundOverride();
        harness.Upstream.Edit(Override2, Ended);
        harness.Upstream.FailsWithBadGateway = query => query.Contains($"find[_id]={Override2}", StringComparison.Ordinal);

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(Override2);
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.FailsWithBadGateway = null;
        await SyncAfterAsync(harness, TimeSpan.FromMinutes(61));
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([Override1]);
    }

    /// <summary>
    /// Three failures end the lookups of a sync, so a source that is down is not asked for each span. The spans that
    /// failed go last in the next, so they do not keep the one behind them from its turn.
    /// </summary>
    [Fact]
    public async Task Many_lookups_that_fail_each_time_do_not_hold_back_the_one_behind_them()
    {
        const string clientId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        var failing = Enumerable.Range(0, 4).Select(i => $"0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e6{i}").ToList();
        for (var i = 0; i < failing.Count; i++)
            harness.Open.Add(new StoredTreatmentKey(failing[i], DaysAgo.AddMinutes(i).UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(clientId, DaysAgo.AddHours(1).UtcDateTime));
        harness.Upstream.Add(Override1, DaysAgo.AddHours(1), t => { Indefinite(t); Ended(t); t["id"] = clientId; });
        harness.Upstream.FailsWithBadGateway = query =>
            query.Contains("find[id]", StringComparison.Ordinal) && !query.Contains(clientId, StringComparison.Ordinal);

        await harness.SyncAsync();
        harness.Published.Should().BeEmpty();
        harness.Upstream.IdReads.Where(q => q.Contains("find[id]")).Distinct().Should().HaveCount(3);

        await SyncAfterAsync(harness, TimeSpan.FromMinutes(61));
        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(Override1);
    }

    /// <summary>
    /// A person ended the override in Nocturne, so its stored length differs from that of the source. The recent
    /// publish tells by the fingerprint that the source changed nothing; the crawl's publish would run it again.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task An_override_that_has_an_end_here_is_offered_to_the_recent_publish(bool trio, bool fingerprinted)
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, Trio(43200));
        harness.Open.Add(new StoredTreatmentKey(
            Override1, DaysAgo.UtcDateTime, Trio: trio, End: Now.UtcDateTime, Fingerprinted: fingerprinted));

        await harness.SyncAsync();

        harness.Published.Should().BeEmpty();
        var offered = harness.Republished.Should().ContainSingle().Subject;
        offered.Id.Should().Be(Override1);
        offered.DataSource.Should().Be(Harness.Source);
    }

    /// <summary>
    /// The recent publish writes nothing over a span without a fingerprint. One with no end is written whatever it
    /// has: the source gave it an end, and a person cannot take one away.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_override_the_recent_publish_would_leave_open_is_published_as_the_crawl_does(bool running, bool fingerprinted)
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); });
        harness.Open.Add(new StoredTreatmentKey(
            Override1, DaysAgo.UtcDateTime, Running: running, End: running ? null : Now.UtcDateTime, Fingerprinted: fingerprinted));

        await harness.SyncAsync();

        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(Override1);
        harness.Republished.Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_override_the_store_refuses_fails_the_sync()
    {
        var harness = new Harness("15.0.8") { RefuseRecent = true };
        harness.Upstream.Add(Override1, DaysAgo, Trio(43200));
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime, Trio: true, End: Now.UtcDateTime));

        (await harness.SyncAsync()).Success.Should().BeFalse();
    }

    [Fact]
    public async Task A_backlog_is_read_a_few_at_a_time_oldest_first_and_then_again_from_the_start()
    {
        var harness = new Harness("15.0.8");
        for (var i = 0; i < PerSync * 2 + 5; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.Upstream.Add(id, DaysAgo.AddMinutes(i), Indefinite);
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.AddMinutes(i).UtcDateTime));
        }

        await harness.SyncAsync();
        harness.State.Vendor[PositionKey].Should().NotBeNull();
        await harness.SyncAsync();
        await harness.SyncAsync();
        harness.State.Vendor.Should().NotContainKey(PositionKey, "the newest were read, so the next sync starts over");
        harness.Clock.Advance(TimeSpan.FromHours(7));
        await harness.SyncAsync();

        harness.Asked.Select(a => a?.LegacyId).Should().Equal(
            null, harness.Open[PerSync - 1].LegacyId, harness.Open[PerSync * 2 - 1].LegacyId, null);
        harness.Upstream.IdReads.Should().HaveCount(4);
        harness.Upstream.IdReads.Last().Should().Contain($"find[_id][$in][0]={harness.Open[0].LegacyId}");
    }

    /// <summary>The first page is full, so the next sync asks for what follows its last override.</summary>
    [Fact]
    public async Task The_overrides_are_read_again_from_the_first_when_none_follows_a_full_page()
    {
        var harness = new Harness("15.0.8");
        for (var i = 0; i < PerSync; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.Upstream.Add(id, DaysAgo.AddMinutes(i), Indefinite);
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.AddMinutes(i).UtcDateTime));
        }

        await harness.SyncAsync();
        harness.Upstream.Edit(harness.Open[0].LegacyId, Ended);
        harness.Clock.Advance(TimeSpan.FromHours(7));
        await harness.SyncAsync();

        harness.Asked.Select(a => a?.LegacyId).Should().Equal(null, harness.Open[^1].LegacyId, null);
        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(harness.Open[0].LegacyId);
    }

    [Fact]
    public async Task A_failed_publish_fails_the_sync_and_reads_the_same_spans_again()
    {
        var harness = new Harness("15.0.8") { FailPublish = true };
        for (var i = 0; i < PerSync + 1; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            harness.Upstream.Add(id, DaysAgo.AddMinutes(i), t => { Indefinite(t); Ended(t); });
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.AddMinutes(i).UtcDateTime));
        }

        var failed = await harness.SyncAsync();
        harness.FailPublish = false;
        var retried = await harness.SyncAsync();

        failed.Success.Should().BeFalse();
        retried.Success.Should().BeTrue();
        harness.Asked.Should().Equal([null, null], "the position does not move past spans that were not stored");
    }

    [Fact]
    public async Task A_failed_read_keeps_the_position_and_does_not_fail_the_sync()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.IdReadAnswer = HttpStatusCode.BadGateway;
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.State.Vendor[PositionKey] = System.Text.Json.JsonSerializer.SerializeToNode(new StoredTreatmentKey("x", DaysAgo.UtcDateTime.AddDays(-1)))!;

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Published.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
        harness.State.Vendor[PositionKey]!["LegacyId"]!.GetValue<string>().Should().Be("x");
    }

    /// <summary>
    /// A copy write-back left upstream under a <c>_id</c> the source minted, with the record's key as
    /// <c>identifier</c>, is published with that identifier, by which the store recognises its echo.
    /// </summary>
    [Fact]
    public async Task A_written_back_copy_is_published_with_its_identifier()
    {
        const string ownKey = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("eeeeeeeeeeeeeeeeeeeeeee1", DaysAgo, t => { Indefinite(t); Ended(t); t["identifier"] = ownKey; });
        harness.Open.Add(new StoredTreatmentKey(ownKey, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        var published = harness.Published.SelectMany(b => b).Should().ContainSingle().Subject;
        published.UpstreamIdentifier.Should().Be(ownKey);
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_ranged_re_import_does_not_read_open_spans()
    {
        var harness = new Harness("15.0.8");
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        await harness.SyncAsync(new SyncRequest
        {
            From = Now.UtcDateTime.AddDays(-2),
            To = Now.UtcDateTime.AddDays(-1),
            DataTypes = [SyncDataType.CarbIntake],
        });

        harness.Asked.Should().BeEmpty();
        harness.Upstream.IdReads.Should().BeEmpty();
    }

    /// <summary>
    /// A page of spans the source no longer has costs the batch read, and one <c>find[_id]</c>, <c>find[id]</c> and
    /// <c>find[identifier]</c> each. No served treatment vouches for the lookup, so nothing more. One the source still holds open
    /// costs the batch read where <c>$in</c> casts an ObjectId, and a <c>find[_id]</c> where it does not.
    /// Either way the page is not read again inside the period.
    /// </summary>
    [Theory]
    [InlineData("15.0.6", false, 1 + 3 * PerSync)]
    [InlineData("15.0.8", false, 1 + 3 * PerSync)]
    [InlineData("15.0.6", true, 1 + PerSync)]
    [InlineData("15.0.8", true, 1)]
    public async Task A_page_of_open_spans_costs_a_bounded_number_of_reads_and_none_again_inside_the_period(
        string version, bool stillOpen, int idReads)
    {
        var crawlOnly = new Harness(version);
        await crawlOnly.SyncAsync();
        var crawlReads = crawlOnly.Upstream.Reads.Count;

        var harness = new Harness(version);
        for (var i = 0; i < PerSync; i++)
        {
            var id = $"dddddddddddddddddddd{i:x4}";
            if (stillOpen)
                harness.Upstream.Add(id, DaysAgo.AddMinutes(i), Indefinite);
            harness.Open.Add(new StoredTreatmentKey(id, DaysAgo.AddMinutes(i).UtcDateTime));
        }

        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().HaveCount(idReads);
        harness.Upstream.Reads.Should().HaveCount(crawlReads + idReads, "no range read confirms a span gone");

        harness.Upstream.Reads.Clear();
        harness.Clock.Advance(TimeSpan.FromMinutes(30));
        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().BeEmpty();
        harness.Upstream.Reads.Should().HaveCount(crawlReads);
        harness.Deleted.Should().BeEmpty();
        harness.Published.Should().BeEmpty();
    }

    /// <summary>
    /// The batch read finds one override, but the source answers no find by a single id, so the
    /// lookup that found the other missing proves nothing.
    /// </summary>
    [Fact]
    public async Task A_missing_override_is_kept_when_the_lookup_cannot_find_one_the_source_holds()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));
        harness.Upstream.FindsNothing = query =>
            query.Contains("find[_id]=", StringComparison.Ordinal)
            || query.Contains("find[id]", StringComparison.Ordinal)
            || query.Contains("find[identifier]", StringComparison.Ordinal);

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[_id]={Override2}"), "the canary is looked up");
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// 15.0.6 kept a 24-hex <c>_id</c> a client sent as a string. 15.0.8 casts it in every find by
    /// <c>_id</c>, so only a read of its <c>created_at</c> range finds it.
    /// </summary>
    [Fact]
    public async Task An_override_under_a_string_24_hex_id_is_not_deleted_on_a_release_that_casts_it()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); }, asObjectId: false);
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[_id]={Override1}"), "a find by _id is tried first");
        harness.Deleted.Should().BeEmpty();
        harness.Published.SelectMany(b => b).Should().ContainSingle().Which.Id.Should().Be(Override1);
    }

    /// <summary>
    /// The crawl serves an override under a string 24-hex <c>_id</c> that no find by <c>_id</c> reaches on 15.0.8, so
    /// the recheck finds only a copy that names it by <c>identifier</c>. That copy is left out, as the crawl leaves
    /// it out, and the override is kept as the crawl served it, or as stored when its document cannot be read.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_identifier_copy_of_an_override_the_crawl_served_under_its_id_is_not_published_as_ended(bool canBeRead)
    {
        const string copy = "eeeeeeeeeeeeeeeeeeeeeee2";
        var at = Now.AddHours(-2);
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, at, canBeRead ? Indefinite : Unreadable, asObjectId: false);
        harness.Upstream.Add(copy, at, t => { Indefinite(t); Ended(t); t["identifier"] = Override1; });
        harness.Open.Add(new StoredTreatmentKey(Override1, at.UtcDateTime));

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[identifier]", StringComparison.Ordinal),
            "the recheck looks the override up by its client keys");
        harness.Published.SelectMany(b => b).Concat(harness.Republished).Should().NotContain(t => t.Id == copy);
        harness.Republished.Count(t => t.Id == Override1).Should().Be(canBeRead ? 1 : 0);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// A sync with no crawl start has no read for the recheck to test against, and the copies of an override older than
    /// any read reach it only by the recheck's own find by <c>identifier</c>: the <c>_id</c> copy, which names itself as
    /// write-back sends it, and a copy that names it. That copy is left out against the <c>_id</c> copy beside it.
    /// </summary>
    [Fact]
    public async Task An_identifier_copy_the_recheck_finds_beside_its_id_copy_is_not_published_as_ended()
    {
        const string copy = "eeeeeeeeeeeeeeeeeeeeeee3";
        var harness = new Harness("15.0.8") { NoneStored = true };
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); t["identifier"] = Override1; }, asObjectId: false);
        harness.Upstream.Add(copy, DaysAgo, t => { Indefinite(t); Ended(t); t["identifier"] = Override1; });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        var result = await harness.SyncAsync(new SyncRequest { DataTypes = [SyncDataType.CarbIntake] });

        result.Success.Should().BeTrue();
        var offered = harness.Published.SelectMany(b => b).Concat(harness.Republished).ToList();
        offered.Should().Contain(t => t.Id == Override1).And.NotContain(t => t.Id == copy);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The recheck finds the <c>_id</c> copy of an override still running beside a copy that names it and has ended.
    /// The <c>_id</c> copy is the override, also when it cannot be read, so the end is not published and the override stays
    /// open.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ended_identifier_copy_the_recheck_finds_beside_its_running_id_copy_is_not_published(bool canBeRead)
    {
        const string copy = "eeeeeeeeeeeeeeeeeeeeeee4";
        var harness = new Harness("15.0.8") { NoneStored = true };
        harness.Upstream.Add(Override1, DaysAgo, t =>
        {
            (canBeRead ? (Action<JsonObject>)Indefinite : Unreadable)(t);
            t["identifier"] = Override1;
        }, asObjectId: false);
        harness.Upstream.Add(copy, DaysAgo, t => { Indefinite(t); Ended(t); t["identifier"] = Override1; });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        var result = await harness.SyncAsync(new SyncRequest { DataTypes = [SyncDataType.CarbIntake] });

        result.Success.Should().BeTrue();
        harness.Published.SelectMany(b => b).Concat(harness.Republished).Should().NotContain(t => t.Id == copy);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The delete pass reads a stored treatment's own time range too. The upstream serves the treatment
    /// under its string <c>_id</c> in upper case, so it does not match the stored key, and 15.0.8 casts
    /// the stored key to an ObjectId that no string <c>_id</c> equals.
    /// </summary>
    [Fact]
    public async Task A_stored_treatment_under_a_string_24_hex_id_is_kept_when_the_read_around_its_time_returns_it()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, Now.AddMinutes(-10), Carbs);
        harness.Upstream.Add(StoredHidden.ToUpperInvariant(), StoredAt, Carbs, asObjectId: false);
        harness.Stored = [Override1, StoredHidden, StoredGone];

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[_id]={StoredHidden}"),
            "the find by id is tried first, and a release that casts the id does not return it");
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([StoredGone]);
    }

    /// <summary>It shows that the source holds the override, but published under that id it would be stored beside the span.</summary>
    [Fact]
    public async Task An_open_override_the_source_holds_under_its_id_in_upper_case_is_not_deleted_nor_published_under_that_id()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddMinutes(-5), Carbs);
        var upper = Override1.ToUpperInvariant();
        harness.Upstream.Add(upper, DaysAgo, t => { Indefinite(t); Ended(t); }, asObjectId: false);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        harness.Published.SelectMany(b => b).Concat(harness.Republished).Should().NotContain(t => t.Id == upper);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_moved_open_override_under_a_string_id_stays_and_a_deleted_one_beside_it_goes(bool ended)
    {
        const string gone = "aaaaaaaaaaaaaaaaaaaaaab1";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("bbbbbbbbbbbbbbbbbbbbbbb1", Now.AddMinutes(-5), Carbs);
        harness.Upstream.Add(Override1, DaysAgo.AddDays(-5), t =>
        {
            Indefinite(t);
            if (ended)
                Ended(t);
        }, asObjectId: false);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(gone, DaysAgo.UtcDateTime));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([gone]);
        harness.Published.SelectMany(b => b).Any(t => t.Id == Override1).Should().Be(ended);
    }

    /// <summary>The missing one is kept.</summary>
    [Fact]
    public async Task An_ended_override_is_published_when_the_find_of_a_missing_one_at_any_date_is_cut_off()
    {
        const string missing = "aaaaaaaaaaaaaaaaaaaaaab1";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("bbbbbbbbbbbbbbbbbbbbbbb1", Now.AddMinutes(-5), Carbs);
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(missing, DaysAgo.UtcDateTime));
        Func<string, bool> atAnyDate = query => query.Contains($"find[_id][$regex]=^({missing})$", StringComparison.Ordinal);
        harness.Upstream.TimesOut = atAnyDate;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => atAnyDate(q));
        harness.Published.SelectMany(b => b).Should().Contain(t => t.Id == Override1 && t.Duration > 0);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>A sync that does not send the search has no answer either, so the moved override it would find stays.</summary>
    [Fact]
    public async Task A_running_Trio_override_whose_search_was_cut_off_is_not_deleted_by_the_next_sync()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add("ccccccccccccccccccccccc1", Now.AddMinutes(-5), Carbs);
        harness.Upstream.Add(Override1, DaysAgo.AddDays(-5), Trio(30 * 24 * 60), asObjectId: false);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime, Trio: true, End: Now.AddDays(1).UtcDateTime));
        var searches = 0;
        harness.Upstream.BeforeAnswer = async (query, ct) =>
        {
            if (!query.Contains("find[_id][$regex]", StringComparison.Ordinal))
                return;
            searches++;
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        (await harness.SyncAsync()).Success.Should().BeTrue();
        (await harness.SyncAsync()).Success.Should().BeTrue();

        searches.Should().Be(1);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// An ObjectId stored in upper case is still an ObjectId, so the lookup asks for it and finds the source's copy. That
    /// one names no row as it is stored, so it is not published either, although it moved.
    /// </summary>
    [Fact]
    public async Task A_stored_treatment_under_an_upper_case_object_id_is_looked_up_by_id_and_kept()
    {
        var upper = StoredHidden.ToUpperInvariant();
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, Now.AddMinutes(-10), Carbs);
        harness.Upstream.Add(StoredHidden, StoredAt.AddDays(-10), Carbs);
        harness.Stored = [Override1, upper, StoredGone];

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[_id]={upper}"));
        harness.Deleted.Should().ContainSingle().Which.Should().BeEquivalentTo([StoredGone]);
        harness.Republished.Should().NotContain(t => t.Id == StoredHidden);
    }

    /// <summary>An open span whose id is an upper-case ObjectId is read again by id when the batch read misses it.</summary>
    [Fact]
    public async Task An_override_under_an_upper_case_object_id_is_read_again_by_id()
    {
        var upper = Override1.ToUpperInvariant();
        var harness = new Harness("15.0.6");
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); });
        harness.Open.Add(new StoredTreatmentKey(upper, DaysAgo.UtcDateTime));

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[_id]={upper}"));
    }

    [Fact]
    public async Task A_stored_treatment_the_range_read_cannot_confirm_gone_is_not_deleted()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, Now.AddMinutes(-10), Carbs);
        harness.Upstream.Add(StoredHidden.ToUpperInvariant(), StoredAt, Carbs, asObjectId: false);
        harness.Stored = [Override1, StoredHidden, StoredGone];
        Func<string, bool> aroundRead = query =>
            !query.Contains("find[_id]", StringComparison.Ordinal)
            && !query.Contains("find[id]", StringComparison.Ordinal)
            && !query.Contains("find[identifier]", StringComparison.Ordinal)
            && Regex.Match(query, @"find\[created_at\]\[\$gte\]=([^&]+)") is { Success: true } gte
            && DateTimeOffset.Parse(gte.Groups[1].Value) < Now.AddHours(-15);
        harness.Upstream.FailsWithBadGateway = aroundRead;

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.Reads.Should().Contain(uri => aroundRead(Uri.UnescapeDataString(uri.Query)), "the range read is made");
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The override running now is read again after an hour, so its end reaches the store that soon.
    /// One that started days ago, or a span already closed, waits out the longer period.
    /// </summary>
    [Fact]
    public async Task A_recent_running_override_is_read_again_after_an_hour_and_an_older_or_closed_one_is_not()
    {
        const string running = "aaaaaaaaaaaaaaaaaaaaaab1";
        const string olderRunning = "aaaaaaaaaaaaaaaaaaaaaab2";
        const string closed = "aaaaaaaaaaaaaaaaaaaaaab3";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(olderRunning, DaysAgo, Indefinite);
        harness.Upstream.Add(closed, Now.AddHours(-3), Indefinite);
        harness.Upstream.Add(running, Now.AddHours(-2), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(olderRunning, DaysAgo.UtcDateTime, Running: true));
        harness.Open.Add(new StoredTreatmentKey(closed, Now.AddHours(-3).UtcDateTime, Running: false));
        harness.Open.Add(new StoredTreatmentKey(running, Now.AddHours(-2).UtcDateTime, Running: true));

        await harness.SyncAsync();
        harness.Published.Should().BeEmpty();
        var firstSync = harness.Upstream.IdReads.Count();

        harness.Upstream.Edit(running, Ended);
        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        await harness.SyncAsync();

        harness.Upstream.IdReads.Skip(firstSync).Should().ContainSingle()
            .Which.Should().Contain(running).And.NotContain(olderRunning).And.NotContain(closed);
        var published = harness.Published.SelectMany(b => b).Should().ContainSingle().Subject;
        published.Id.Should().Be(running);
        published.Duration.Should().Be(4320);
    }

    /// <summary>
    /// A publish that leaves the span open, as one the store applies to another record would, does not
    /// make the span cost reads every sync.
    /// </summary>
    [Fact]
    public async Task An_override_published_as_ended_is_not_read_again_inside_the_period_while_its_span_stays_open()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, DaysAgo, t => { Indefinite(t); Ended(t); });
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        await harness.SyncAsync();
        harness.Published.Should().ContainSingle();
        var firstSync = harness.Upstream.IdReads.Count();

        harness.Clock.Advance(TimeSpan.FromMinutes(30));
        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().HaveCount(firstSync);
        harness.Published.Should().ContainSingle();
    }

    /// <summary>
    /// The canary is found, but the read of the missing override's <c>created_at</c> range fails, so
    /// nothing confirms it gone. That span alone is read again an hour later.
    /// </summary>
    [Fact]
    public async Task A_failed_range_read_deletes_nothing_marks_only_the_other_and_does_not_fail_the_sync()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));
        harness.Upstream.FailsWithBadGateway = RangeReadAroundOverride1;

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => q.Contains($"find[_id]={Override2}"), "the canary is found first");
        harness.Upstream.Reads.Should().Contain(uri => RangeReadAroundOverride1(Uri.UnescapeDataString(uri.Query)),
            "the range read is made");
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.FailsWithBadGateway = null;
        var firstSync = harness.Upstream.IdReads.Count();
        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        await harness.SyncAsync();

        harness.Upstream.IdReads.Skip(firstSync).First().Should()
            .Contain($"={Override1}").And.NotContain($"={Override2}", "that one was read");
    }

    private static bool RangeReadAroundOverride1(string query) =>
        query.Contains("[$gte]=2026-02-22T21:30", StringComparison.Ordinal)
        && !query.Contains("find[_id]", StringComparison.Ordinal)
        && !query.Contains("find[id]", StringComparison.Ordinal)
        && !query.Contains("find[identifier]", StringComparison.Ordinal);

    private static bool BatchReadByIds(string query) =>
        query.Contains("find[_id][$in]", StringComparison.Ordinal);

    private static Harness OneMissingBesideAFoundOverride()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override2, DaysAgo.AddHours(1), Indefinite);
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.Open.Add(new StoredTreatmentKey(Override2, DaysAgo.AddHours(1).UtcDateTime));
        return harness;
    }

    private static Harness OpenOverrideWithAFailingBatchRead(Exception faultBetweenAttempts)
    {
        var harness = new Harness("15.0.8") { FaultBetweenAttempts = faultBetweenAttempts };
        harness.Upstream.FailsWithBadGateway = BatchReadByIds;
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));
        harness.State.Vendor[PositionKey] = System.Text.Json.JsonSerializer.SerializeToNode(new StoredTreatmentKey("x", DaysAgo.UtcDateTime.AddDays(-1)))!;
        return harness;
    }

    private static Harness OneMissingWithAFailingRangeRead(Exception faultBetweenAttempts)
    {
        var harness = OneMissingBesideAFoundOverride();
        harness.FaultBetweenAttempts = faultBetweenAttempts;
        harness.Upstream.FailsWithBadGateway = RangeReadAroundOverride1;
        return harness;
    }

    public static TheoryData<Exception> SourceFaultsOtherThanHttp() =>
        [new InvalidDataException("The payload will not read."), new System.Text.Json.JsonException("Bad JSON.")];

    [Theory]
    [MemberData(nameof(SourceFaultsOtherThanHttp))]
    public async Task A_source_failure_in_the_first_read_is_skipped_until_next_sync(Exception fault)
    {
        var harness = OpenOverrideWithAFailingBatchRead(fault);

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Published.Should().BeEmpty();
        harness.Deleted.Should().BeEmpty();
        harness.State.Vendor[PositionKey]!["LegacyId"]!.GetValue<string>().Should().Be("x");
    }

    [Fact]
    public async Task A_defect_in_the_first_read_fails_the_treatments_type()
    {
        var harness = OpenOverrideWithAFailingBatchRead(new NullReferenceException("A defect."));

        var result = await harness.SyncAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("Failed to sync Treatments");
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_timeout_in_the_first_read_is_skipped_until_next_sync()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.TimesOut = BatchReadByIds;
        harness.Open.Add(new StoredTreatmentKey(Override1, DaysAgo.UtcDateTime));

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().NotBeEmpty("the read was made and ran out of time");
        harness.Deleted.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(SourceFaultsOtherThanHttp))]
    public async Task A_source_failure_in_the_confirm_step_deletes_nothing_and_does_not_fail_the_sync(Exception fault)
    {
        var harness = OneMissingWithAFailingRangeRead(fault);

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.Reads.Should().Contain(uri => RangeReadAroundOverride1(Uri.UnescapeDataString(uri.Query)));
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_defect_in_the_confirm_step_fails_the_treatments_type()
    {
        var harness = OneMissingWithAFailingRangeRead(new NullReferenceException("A defect."));

        var result = await harness.SyncAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("Failed to sync Treatments");
        harness.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_timeout_in_the_confirm_step_deletes_nothing_and_does_not_fail_the_sync()
    {
        var harness = OneMissingBesideAFoundOverride();
        harness.Upstream.TimesOut = RangeReadAroundOverride1;

        var result = await harness.SyncAsync();

        result.Success.Should().BeTrue();
        harness.Upstream.Reads.Should().Contain(uri => RangeReadAroundOverride1(Uri.UnescapeDataString(uri.Query)));
        harness.Deleted.Should().BeEmpty();
    }

    private const string ClosedPositionKey = "ClosedSpansRecheckedThrough";
    private const int ClosedPerSync = NightscoutConnectorServiceBase<NightscoutConnectorConfiguration>.ClosedSpansPerSync;
    private static readonly DateTimeOffset TwoDaysAgo = Now.AddDays(-2);

    private static void Finite(JsonObject t)
    {
        t["eventType"] = "Temporary Override";
        t["enteredBy"] = "Loop";
        t["duration"] = 120;
    }

    private static StoredTreatmentKey ClosedSpan(string id, DateTimeOffset at) =>
        new(id, at.UtcDateTime, End: at.AddHours(2).UtcDateTime);

    private static List<string> SeedClosed(Harness harness, int count)
    {
        var ids = Enumerable.Range(0, count).Select(i => $"cccccccccccccccccccc{i:x4}").ToList();
        for (var i = 0; i < count; i++)
        {
            harness.Upstream.Add(ids[i], TwoDaysAgo.AddMinutes(i), Finite);
            harness.Closed.Add(ClosedSpan(ids[i], TwoDaysAgo.AddMinutes(i)));
        }

        return ids;
    }

    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task A_closed_override_shortened_upstream_is_offered_to_the_recent_publish(string version)
    {
        var harness = new Harness(version);
        harness.Upstream.Add(Override1, TwoDaysAgo, Finite);
        harness.Closed.Add(ClosedSpan(Override1, TwoDaysAgo));
        harness.Upstream.Edit(Override1, t => t["duration"] = 30);

        (await harness.SyncAsync()).Success.Should().BeTrue();

        var offered = harness.Republished.Should().ContainSingle().Subject;
        offered.Id.Should().Be(Override1);
        offered.Duration.Should().Be(30);
        offered.DataSource.Should().Be(Harness.Source);
        harness.Published.Should().BeEmpty("the crawl's publish would write it over an edit made in Nocturne");
    }

    /// <summary>
    /// A row still stored under the uploader's own id, which no find by _id reaches and 15.0.6 answers with an error. One
    /// on its page whose document cannot be read takes nothing from it.
    /// </summary>
    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task A_closed_override_is_found_by_the_id_its_uploader_gave_it(string version)
    {
        const string clientId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness(version);
        harness.Upstream.Add(Override2, TwoDaysAgo, Unreadable);
        harness.Closed.Add(ClosedSpan(Override2, TwoDaysAgo));
        harness.Upstream.Add(Override1, TwoDaysAgo, t => { Finite(t); t["id"] = clientId; });
        harness.Closed.Add(ClosedSpan(clientId, TwoDaysAgo));

        await harness.SyncAsync();

        harness.Republished.Should().ContainSingle().Which.Id.Should().Be(Override1);
    }

    /// <summary>A find by <c>_id</c> also serves a document with no time to read, which a publish would date now.</summary>
    [Fact]
    public async Task A_closed_override_whose_time_cannot_be_read_is_left_as_stored()
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, TwoDaysAgo, t => { Finite(t); t["created_at"] = "(unknown)"; });
        harness.Closed.Add(ClosedSpan(Override1, TwoDaysAgo));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Upstream.IdReads.Should().Contain(q => q.Contains(Override1, StringComparison.Ordinal));
        harness.Republished.Should().BeEmpty();
    }

    /// <summary>A sync asks for only a few by their client keys. The rest are asked for by the syncs after it.</summary>
    [Fact]
    public async Task Closed_overrides_stored_under_their_uploaders_ids_are_all_found_over_a_few_syncs()
    {
        var harness = new Harness("15.0.8");
        for (var i = 0; i < 7; i++)
        {
            var clientId = $"0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5{i}";
            harness.Upstream.Add($"cccccccccccccccccccc{i:x4}", TwoDaysAgo.AddMinutes(i), t => { Finite(t); t["id"] = clientId; });
            harness.Closed.Add(ClosedSpan(clientId, TwoDaysAgo.AddMinutes(i)));
        }

        int[] found = [3, 6, 7, 7];
        foreach (var total in found)
        {
            await harness.SyncAsync();
            harness.Republished.Should().HaveCount(total);
        }
    }

    [Fact]
    public async Task Closed_spans_past_one_sync_are_read_by_the_next_and_none_again_inside_the_period()
    {
        var harness = new Harness("15.0.8");
        var ids = SeedClosed(harness, ClosedPerSync + 2);

        await harness.SyncAsync();
        harness.Republished.Select(t => t.Id).Should().BeEquivalentTo(ids.Take(ClosedPerSync));
        harness.State.Vendor.Should().ContainKey(ClosedPositionKey);

        await harness.SyncAsync();
        harness.Republished.Select(t => t.Id).Should().BeEquivalentTo(ids);
        harness.State.Vendor.Should().NotContainKey(ClosedPositionKey, "the newest were read, so the next sync starts over");

        harness.Upstream.Reads.Clear();
        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().BeEmpty();

        harness.Clock.Advance(TimeSpan.FromHours(7));
        harness.Republished.Clear();
        await harness.SyncAsync();
        await harness.SyncAsync();
        harness.Republished.Select(t => t.Id).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task A_failed_read_of_closed_spans_keeps_the_position_and_does_not_fail_the_sync()
    {
        var harness = new Harness("15.0.8");
        var ids = SeedClosed(harness, ClosedPerSync + 1);
        harness.State.Vendor[ClosedPositionKey] = System.Text.Json.JsonSerializer.SerializeToNode(harness.Closed[0])!;
        harness.Upstream.IdReadAnswer = HttpStatusCode.BadGateway;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Republished.Should().BeEmpty();
        harness.State.Vendor[ClosedPositionKey]!["LegacyId"]!.GetValue<string>().Should().Be(ids[0]);

        harness.Upstream.IdReadAnswer = null;
        await harness.SyncAsync();
        harness.Republished.Select(t => t.Id).Should().BeEquivalentTo(ids.Skip(1), "a failed read is not remembered as one");
    }

    [Fact]
    public async Task A_lookup_that_fails_each_time_holds_back_no_other_closed_span()
    {
        const string failing = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        harness.Closed.Add(ClosedSpan(failing, TwoDaysAgo.AddHours(-1)));
        var ids = SeedClosed(harness, ClosedPerSync);
        harness.Upstream.FailsWithBadGateway = query => query.Contains("find[id]", StringComparison.Ordinal);

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Republished.Select(t => t.Id).Should().BeEquivalentTo(ids.Take(ClosedPerSync - 1));
        harness.State.Vendor.Should().ContainKey(ClosedPositionKey);

        harness.Upstream.FailsWithBadGateway = null;
        harness.Upstream.Add(Override1, TwoDaysAgo.AddHours(-1), t => { Finite(t); t["id"] = failing; });
        await SyncAfterAsync(harness, TimeSpan.FromMinutes(61));
        await harness.SyncAsync();
        harness.Republished.Select(t => t.Id).Should().Contain(Override1, "a failed lookup is not remembered as one");
    }

    [Fact]
    public async Task Many_lookups_that_fail_each_time_do_not_hold_back_the_closed_span_behind_them()
    {
        const string clientId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var harness = new Harness("15.0.8");
        for (var i = 0; i < 3; i++)
            harness.Closed.Add(ClosedSpan($"0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e6{i}", TwoDaysAgo.AddMinutes(i)));
        harness.Closed.Add(ClosedSpan(clientId, TwoDaysAgo.AddHours(1)));
        harness.Upstream.Add(Override1, TwoDaysAgo.AddHours(1), t => { Finite(t); t["id"] = clientId; });
        harness.Upstream.FailsWithBadGateway = query =>
            query.Contains("find[id]", StringComparison.Ordinal) && !query.Contains(clientId, StringComparison.Ordinal);

        await harness.SyncAsync();
        await SyncAfterAsync(harness, TimeSpan.FromMinutes(61));

        harness.Republished.Should().ContainSingle().Which.Id.Should().Be(Override1);
    }

    [Fact]
    public async Task A_closed_span_the_store_refuses_fails_the_sync_and_is_read_again()
    {
        var harness = new Harness("15.0.8") { RefuseRecent = true };
        SeedClosed(harness, ClosedPerSync + 1);

        (await harness.SyncAsync()).Success.Should().BeFalse();
        harness.RefuseRecent = false;
        harness.Republished.Clear();
        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.ClosedAsked.Should().Equal([null, null], "the position does not move past spans that were not stored");
        harness.Republished.Should().HaveCount(ClosedPerSync);
    }

    [Fact]
    public async Task A_closed_span_the_source_lost_is_kept()
    {
        var harness = new Harness("15.0.8");
        harness.Closed.Add(ClosedSpan(Override1, TwoDaysAgo));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        harness.Republished.Should().BeEmpty();
    }

    /// <summary>The full reconcile reads the last 24 hours itself, and what is older than a week is left as stored.</summary>
    [Theory]
    [InlineData(-23, false)]
    [InlineData(-25, true)]
    [InlineData(-24 * 7 + 1, true)]
    [InlineData(-24 * 7 - 1, false)]
    public async Task Only_a_closed_span_past_the_reconcile_window_and_within_a_week_is_read(int hours, bool read)
    {
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, Now.AddHours(hours), Finite);
        harness.Closed.Add(ClosedSpan(Override1, Now.AddHours(hours)));

        await harness.SyncAsync();

        harness.Upstream.IdReads.Any(q => q.Contains(Override1)).Should().Be(read);
    }

    /// <summary>The copy that names the span by its identifier is not the span while the source also holds the span's own _id, readable or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_identifier_copy_of_a_closed_override_is_not_offered_beside_it(bool canBeRead)
    {
        const string copy = "eeeeeeeeeeeeeeeeeeeeeee5";
        var harness = new Harness("15.0.8");
        harness.Upstream.Add(Override1, TwoDaysAgo, t =>
        {
            (canBeRead ? (Action<JsonObject>)Finite : Unreadable)(t);
            t["identifier"] = Override1;
        }, asObjectId: false);
        harness.Upstream.Add(copy, TwoDaysAgo, t => { Finite(t); t["identifier"] = Override1; });
        harness.Closed.Add(ClosedSpan(Override1, TwoDaysAgo));

        await harness.SyncAsync();

        harness.Republished.Select(t => t.Id).Should().Equal(canBeRead ? [Override1] : []);
    }

    private sealed class Harness(string version)
    {
        public const string Source = "nightscout-connector";

        /// <summary>Its own, as what was looked up is remembered per source URL for every service.</summary>
        private string Url { get; } = $"https://{Guid.NewGuid():N}.ns.example";

        public FakeNightscoutTreatments Upstream { get; } = new(version) { Now = Now };
        public FakeTimeProvider Clock { get; } = new(Now);

        private RecordLookups _lookups = new();

        /// <summary>Forgets what is held in memory alone.</summary>
        public void Restart() => _lookups = new RecordLookups();

        public InMemoryConnectorStateStore State { get; } = NewState();

        /// <summary>The spans the store holds as open, oldest first.</summary>
        public List<StoredTreatmentKey> Open { get; } = [];

        /// <summary>The spans the store holds with an end, oldest first.</summary>
        public List<StoredTreatmentKey> Closed { get; } = [];

        /// <summary>The position each query for closed spans started after.</summary>
        public List<StoredTreatmentKey?> ClosedAsked { get; } = [];

        public bool RefuseRecent { get; set; }

        /// <summary>The ids the store holds for this connector, each stored at <see cref="StoredAt"/>.</summary>
        public HashSet<string> Stored { get; set; } = [];

        public bool FailPublish { get; set; }

        public bool DeletesNothing { get; set; }

        /// <summary>Whether the store holds no treatment to resume after, so a sync with no start has no crawl start.</summary>
        public bool NoneStored { get; set; }

        /// <summary>
        /// Raised by the delay between attempts of a failing read. A fault raised inside a request is
        /// turned into a failed fetch by the retry loop, so this is how one reaches the recheck unchanged.
        /// </summary>
        public Exception? FaultBetweenAttempts { get; set; }

        /// <summary>The position each query for open spans started after.</summary>
        public List<StoredTreatmentKey?> Asked { get; } = [];
        public List<List<Treatment>> Published { get; } = [];
        public List<Treatment> Republished { get; } = [];
        public List<IReadOnlySet<string>> Deleted { get; } = [];

        private static InMemoryConnectorStateStore NewState()
        {
            var state = new InMemoryConnectorStateStore();
            state.Resume["TreatmentsFullReconcile"] = Now.UtcDateTime.AddMinutes(-20);
            return state;
        }

        public Task<SyncResult> SyncAsync(SyncRequest? request = null) =>
            NewService().SyncDataAsync(
                request ?? new SyncRequest { From = Clock.GetUtcNow().UtcDateTime.AddMinutes(-5), DataTypes = [SyncDataType.CarbIntake] },
                new NightscoutConnectorConfiguration { Url = Url, ApiSecret = "secret" },
                CancellationToken.None);

        private IReadOnlyList<StoredTreatmentKey> OpenAfter(StoredTreatmentKey? after, int limit)
        {
            Asked.Add(after);
            return After(Open, after, limit);
        }

        private IReadOnlyList<StoredTreatmentKey> ClosedAfter(DateTime from, DateTime before, StoredTreatmentKey? after, int limit)
        {
            ClosedAsked.Add(after);
            return After(Closed.Where(c => c.At >= from && c.At < before), after, limit);
        }

        private static List<StoredTreatmentKey> After(IEnumerable<StoredTreatmentKey> spans, StoredTreatmentKey? after, int limit) =>
            spans
                .Where(o => after is null || o.At > after.At
                            || (o.At == after.At && string.CompareOrdinal(o.LegacyId, after.LegacyId) > 0))
                .Take(limit)
                .ToList();

        private NightscoutConnectorService NewService()
        {
            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => NoneStored ? null : Clock.GetUtcNow().UtcDateTime.AddMinutes(-5));
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(
                    Source, It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, StoredTreatmentKey? after, int limit, CancellationToken _) => OpenAfter(after, limit));
            treatments
                .Setup(p => p.GetClosedSpanTreatmentsAsync(
                    Source, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime before, StoredTreatmentKey? after, int limit, CancellationToken _) =>
                    ClosedAfter(from, before, after, limit));
            treatments
                .Setup(p => p.PublishTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) =>
                {
                    if (FailPublish)
                        return false;
                    Published.Add(batch.ToList());
                    return true;
                });
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Treatment>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Republished.AddRange(batch))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => RefuseRecent ? null : batch.Count());
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Stored.ToDictionary(id => id, _ => StoredAt));
            treatments
                .Setup(p => p.DeleteTreatmentsAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, IReadOnlySet<string>, CancellationToken>((_, ids, _) => Deleted.Add(ids))
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) => DeletesNothing ? 0 : ids.Count);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
            publisher.Setup(p => p.State).Returns(State);

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            var retryDelay = new Mock<IRetryDelayStrategy>();
            retryDelay
                .Setup(d => d.ApplyRetryDelayAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(() => FaultBetweenAttempts is { } fault ? Task.FromException(fault) : Task.CompletedTask);

            return new NightscoutConnectorService(
                new HttpClient(Upstream),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                retryDelay.Object,
                registration.Object,
                _lookups,
                SettableTenantAccessor.Resolved(),
                Clock,
                publisher.Object);
        }
    }
}
