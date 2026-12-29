using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// An edit of an entry is a POST that replaces the copy upstream holds, or, where it moved the time or
/// changed the type, one beside that copy and a delete of it afterwards.
/// </summary>
[Trait("Category", "Unit")]
public class NightscoutEntryWriteBackSinkTests
{
    private const string Id = "65a1b2c3d4e5f60718293a4b";
    private const string OtherId = "65a1b2c3d4e5f60718293a4c";
    private const string Time = "2026-12-01T08:00:00.250Z";
    private static readonly long At = DateTimeOffset.Parse(Time).ToUnixTimeMilliseconds();

    private readonly HashSet<string> _retyped = [];
    private int _retypedLookups;

    private NightscoutEntryWriteBackSink Sink(HeldUpstream upstream) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(),
        upstream.Record<IDecomposedEntryKeys>(keys => keys
            .Setup(k => k.GetRetypedAsync(It.IsAny<IReadOnlyCollection<Entry>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _retypedLookups++)
            .ReturnsAsync(_retyped)),
        NullLogger<NightscoutEntryWriteBackSink>.Instance);

    private static string Held(
        string id = Id, string type = "sgv", long? date = null, string? sysTime = Time, int? utcOffset = null, string? identifier = null)
    {
        var copy = new JsonObject { ["_id"] = id, ["type"] = type, ["date"] = date ?? At, ["sgv"] = 100 };
        if (sysTime is not null) copy["sysTime"] = sysTime;
        if (utcOffset is not null) copy["utcOffset"] = utcOffset;
        if (identifier is not null) copy["identifier"] = identifier;
        return $"[{copy.ToJsonString()}]";
    }

    private static Entry Edited(string? id = Id, string type = "sgv", long? mills = null, int? utcOffset = null) => new()
    {
        Id = id,
        Type = type,
        Mills = mills ?? At,
        Sgv = type == "sgv" ? 120 : null,
        Mbg = type == "mbg" ? 120 : null,
        UtcOffset = utcOffset,
    };

    private static JsonObject Posted(HeldUpstream upstream) =>
        upstream.Bodies.Should().ContainSingle().Subject.AsArray().Should().ContainSingle().Subject!.AsObject();

    [Theory]
    [InlineData("https://nightscout.example.com")]
    [InlineData]
    public async Task Each_request_has_the_permit_for_the_approved_origins(params string[] approved)
    {
        var upstream = new HeldUpstream { ById = Held(), ApprovedOrigins = approved };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Permits.Should().HaveCount(2).And.OnlyContain(origins => origins.SequenceEqual(approved));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("another-key")]
    public async Task An_edit_in_place_is_one_POST_that_names_the_copy_by_its_time_and_not_by_an_id(string? identifier)
    {
        var upstream = new HeldUpstream { ById = Held(identifier: identifier) };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Requests.Should().Equal(
            $"GET /api/v1/entries.json?find[_id]={Id}&count=1", "POST /api/v1/entries");
        var posted = Posted(upstream);
        posted.ContainsKey("_id").Should().BeFalse();
        ((string?)posted["identifier"]).Should().Be(identifier);
        ((double)posted["sgv"]!).Should().Be(120);
        ((string?)posted["dateString"]).Should().Be("2026-12-01T08:00:00.250+00:00");
    }

    /// <summary>An uploader's <c>dateString</c> may be seconds off its <c>date</c>, and the upsert goes by the former.</summary>
    [Theory]
    [InlineData(null, 120, "2026-12-01T10:00:03.000+02:00")]
    [InlineData(60, 120, "2026-12-01T09:00:03.000+01:00")]
    [InlineData(null, null, "2026-12-01T08:00:03.000+00:00")]
    public async Task An_edit_in_place_is_dated_by_the_sysTime_the_copy_holds(int? edited, int? held, string dateString)
    {
        var upstream = new HeldUpstream { ById = Held(sysTime: "2026-12-01T08:00:03.000Z", utcOffset: held) };

        await Sink(upstream).OnUpdatedAsync(Edited(utcOffset: edited));

        upstream.Writes.Should().Equal("POST /api/v1/entries");
        ((string?)Posted(upstream)["dateString"]).Should().Be(dateString);
    }

    public static TheoryData<string, string> MovedCopies => new()
    {
        { "another time", Held(date: At - 60_000, sysTime: "2026-12-01T07:59:00.250Z") },
        { "another type", Held(type: "mbg") },
        { "no sysTime", Held(sysTime: null) },
        { "a sysTime no POST matches", Held(sysTime: "2026-12-01T08:00:00.250+00:00") },
        { "an unreadable sysTime", Held(sysTime: "yesterday") },
    };

    [Theory]
    [MemberData(nameof(MovedCopies))]
    public async Task An_edit_the_held_copy_cannot_take_is_posted_first_and_then_that_copy_is_deleted(string reason, string held)
    {
        var upstream = new HeldUpstream { ById = held };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().Equal(["POST /api/v1/entries", $"DELETE /api/v1/entries/{Id}"], reason);
        upstream.Lookups.Should().Be(3, "a copy in place may still be held under another form");
        var posted = Posted(upstream);
        posted.ContainsKey("_id").Should().BeFalse();
        ((string?)posted["identifier"]).Should().Be(Id, "the new copy is found again only by the reading's own key");
        ((string?)posted["dateString"]).Should().Be("2026-12-01T08:00:00.250+00:00");
    }

    [Fact]
    public async Task A_copy_an_earlier_move_left_behind_goes_with_the_next_edit()
    {
        var upstream = new HeldUpstream
        {
            ById = Held(date: At - 60_000, sysTime: "2026-12-01T07:59:00.250Z"),
            ByIdentifier = Held(OtherId, identifier: Id),
        };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().Equal("POST /api/v1/entries", $"DELETE /api/v1/entries/{Id}");
        upstream.Lookups.Should().Be(2, "the copy in place settles the search");
        ((string?)Posted(upstream)["identifier"]).Should().Be(Id);
    }

    /// <summary>
    /// Each copy the edit writes onto or deletes may come back in a pull that read it before the edit. The copies
    /// are of one record held twice, not the halves of a split meal, so each is kept as a send of its own, and two
    /// that read alike as one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_keeps_every_copy_it_replaces_with_what_it_sends(bool copiesReadAlike)
    {
        var upstream = new HeldUpstream
        {
            ById = Held(date: At - 60_000, sysTime: "2026-12-01T07:59:00.250Z"),
            ByIdentifier = Held(OtherId, date: copiesReadAlike ? At - 60_000 : null, identifier: Id),
        };

        await Sink(upstream).OnUpdatedAsync(Edited());

        var replaced = copiesReadAlike
            ? WriteBackFingerprint.Replaced([[Fingerprint(upstream.ById)]])
            : WriteBackFingerprint.Replaced([[Fingerprint(upstream.ById)], [Fingerprint(upstream.ByIdentifier)]]);
        upstream.Sending.Select(s => s.Record.Replaced).Should().Equal(null, replaced);
        upstream.Sent.Should().ContainSingle().Which.Replaced.Should().Be(replaced);
    }

    /// <summary>
    /// A copy left upstream by a delete that failed stays a send upstream may hold once the edit is accepted, so
    /// no pull of it, however late, undoes the edit. One the delete removed is let go as any replaced copy is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_whose_delete_fails_stays_among_the_sends_upstream_may_hold(bool deleteFails)
    {
        var upstream = new HeldUpstream
        {
            ById = Held(date: At - 60_000, sysTime: "2026-12-01T07:59:00.250Z"),
            Refuses = uri => deleteFails && uri.AbsolutePath == $"/api/v1/entries/{Id}",
        };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().Equal("POST /api/v1/entries", $"DELETE /api/v1/entries/{Id}");
        upstream.Sent.Should().ContainSingle();
        var stillHeld = upstream.Sending.Skip(2).ToList();
        if (deleteFails)
            stillHeld.Should().BeEquivalentTo([(new WriteBackSentRecord(Id, null, [Fingerprint(upstream.ById)]), upstream.Requests.Count)]);
        else
            stillHeld.Should().BeEmpty();
    }

    private static string Fingerprint(string held) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Entry[]>(held, UpstreamIdentityJson.ReadOptions)![0]);

    /// <summary>Up to 15.0.6 a delete by path casts the id, and would miss the copy held under the string of it.</summary>
    [Theory]
    [InlineData("identifier", Id)]
    [InlineData("string id", Id)]
    [InlineData("identifier", "3f2504e0-4f89-41d3-9a0c-0305e82c3301")]
    public async Task A_moved_copy_under_a_string_id_is_deleted_as_a_string(string foundBy, string id)
    {
        var held = Held(id, date: At - 60_000, identifier: id);
        var upstream = foundBy == "identifier" ? new HeldUpstream { ByIdentifier = held } : new HeldUpstream { ByStringId = held };

        await Sink(upstream).OnUpdatedAsync(Edited(id));

        upstream.Writes.Should().Equal("POST /api/v1/entries", $"DELETE /api/v1/entries/?find[_id][$in][0]={id}");
    }

    [Fact]
    public async Task A_copy_found_by_its_identifier_under_an_ObjectId_of_its_own_is_deleted_by_that_id()
    {
        var upstream = new HeldUpstream { ByIdentifier = Held(OtherId, date: At - 60_000, identifier: Id) };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().Equal("POST /api/v1/entries", $"DELETE /api/v1/entries/{OtherId}");
    }

    [Fact]
    public async Task An_edit_of_an_entry_upstream_does_not_hold_is_created_there()
    {
        var upstream = new HeldUpstream();

        await Sink(upstream).OnUpdatedAsync(Edited("dexcom-1"));

        upstream.Requests.Should().Equal(
            "GET /api/v1/entries.json?find[identifier][$in][0]=dexcom-1&find[date][$gte]=0&count=10",
            "GET /api/v1/entries.json?find[_id][$in][0]=dexcom-1&count=1",
            "POST /api/v1/entries");
        ((string?)Posted(upstream)["identifier"]).Should().Be("dexcom-1");
        upstream.Sending.Select(s => s.Record.Replaced).Should().Equal([null]);
        upstream.Sent.Should().ContainSingle().Which.Replaced.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task An_edit_of_an_entry_without_an_id_looks_for_nothing(string? id)
    {
        var upstream = new HeldUpstream();

        await Sink(upstream).OnUpdatedAsync(Edited(id));

        upstream.Requests.Should().Equal("POST /api/v1/entries");
        ((double)Posted(upstream)["sgv"]!).Should().Be(120);
    }

    [Fact]
    public async Task An_edit_whose_copy_cannot_be_looked_up_is_not_sent_since_it_could_store_a_second_one()
    {
        var upstream = new HeldUpstream { Refuses = uri => uri.Query.Contains("find[", StringComparison.Ordinal) };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().BeEmpty();
        upstream.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_moved_entry_upstream_refuses_keeps_its_old_copy_and_is_not_recorded_as_sent()
    {
        var upstream = new HeldUpstream
        {
            ById = Held(date: At - 60_000),
            Refuses = uri => uri.AbsolutePath == "/api/v1/entries",
        };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().Equal("POST /api/v1/entries");
        upstream.Sending.Should().HaveCount(2).And.OnlyContain(s => s.After < upstream.Requests.Count);
        upstream.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_records_what_it_sends_before_anything_goes_out_and_the_document_it_replaced_after()
    {
        var upstream = new HeldUpstream { ById = Held() };
        var edited = Edited();

        await Sink(upstream).OnUpdatedAsync(edited);

        var expected = NightscoutEntryWriteBackSink.AsPulled(edited);
        var replaced = WriteBackFingerprint.Of(JsonSerializer.Deserialize<Entry[]>(upstream.ById, UpstreamIdentityJson.ReadOptions)![0]);
        var sent = new WriteBackSentRecord(Id, null, [expected], replaced);
        upstream.Sending.Should().BeEquivalentTo(
            [(sent with { Replaced = null }, 0), (sent, upstream.Requests.ToList().IndexOf("POST /api/v1/entries"))],
            o => o.WithStrictOrdering());
        upstream.Sent.Should().ContainSingle().Which.Should().BeEquivalentTo(sent);
        replaced.Should().NotBe(expected);
    }

    [Fact]
    public async Task An_edit_upstream_refuses_leaves_the_copy_it_was_to_replace_recorded_with_it()
    {
        var upstream = new HeldUpstream { ById = Held(), Refuses = uri => uri.AbsolutePath == "/api/v1/entries" };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Sending.Should().HaveCount(2);
        upstream.Sending[1].Record.Replaced.Should().NotBeNull();
        upstream.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_sent_again_after_a_refusal_names_only_the_copy_it_replaces_now()
    {
        var upstream = new HeldUpstream { ById = Held(), Refuses = uri => uri.AbsolutePath == "/api/v1/entries" };
        var sink = Sink(upstream);
        var edited = Edited();
        await sink.OnUpdatedAsync(edited);
        var changed = JsonNode.Parse(Held())![0]!.AsObject();
        changed["sgv"] = 130;
        upstream.ById = new JsonArray(changed.DeepClone()).ToJsonString();
        upstream.Refuses = _ => false;

        await sink.OnUpdatedAsync(edited);

        upstream.Sent.Should().ContainSingle().Which.Replaced.Should().Be(
            WriteBackFingerprint.Of(JsonSerializer.Deserialize<Entry>(changed.ToJsonString(), UpstreamIdentityJson.ReadOptions)!));
    }

    /// <summary>The fields only the uploader set, which the delete of the copy would lose with it.</summary>
    [Fact]
    public async Task An_edit_moved_off_its_copy_carries_the_fields_only_its_uploader_set()
    {
        var copy = JsonNode.Parse(Held(date: At - 60_000, sysTime: "2026-12-01T07:59:00.250Z", utcOffset: 60, identifier: OtherId))![0]!.AsObject();
        copy["xDrip_raw"] = new JsonObject { ["counts"] = 151234.5 };
        copy["uploaderNote"] = "kept";
        copy["units"] = "mmol";
        copy["direction"] = "DoubleUp";
        copy["mgdl"] = 100;
        copy["dateString"] = "2026-12-01T08:59:00.250+01:00";
        copy["srvModified"] = 1;
        copy["srvCreated"] = 1;
        copy["mills"] = At - 60_000;
        copy["isValid"] = true;
        var upstream = new HeldUpstream { ById = new JsonArray(copy.DeepClone()).ToJsonString() };
        var edited = Edited();
        edited.AdditionalProperties = new() { ["uploaderNote"] = JsonSerializer.SerializeToElement("edited") };

        await Sink(upstream).OnUpdatedAsync(edited);

        var posted = Posted(upstream);
        posted["xDrip_raw"]!.ToJsonString().Should().Be("""{"counts":151234.5}""");
        ((string?)posted["uploaderNote"]).Should().Be("edited");
        ((string?)posted["identifier"]).Should().Be(Id);
        ((double)posted["sgv"]!).Should().Be(120);
        ((string?)posted["dateString"]).Should().Be("2026-12-01T08:00:00.250+00:00");
        ((long)posted["date"]!).Should().Be(At);
        foreach (var stamped in (string[])["_id", "sysTime", "utcOffset", "srvModified", "srvCreated", "mills", "isValid", "direction", "mgdl", "units"])
            posted[stamped]?.ToJsonString().Should().NotBe(copy[stamped]!.ToJsonString(), stamped);
    }

    [Fact]
    public async Task An_edit_in_place_takes_nothing_from_the_copy_it_writes_onto()
    {
        var copy = JsonNode.Parse(Held())![0]!.AsObject();
        copy["uploaderNote"] = "upstream";
        var upstream = new HeldUpstream { ById = new JsonArray(copy.DeepClone()).ToJsonString() };

        await Sink(upstream).OnUpdatedAsync(Edited());

        Posted(upstream).ContainsKey("uploaderNote").Should().BeFalse("the POST of an edit in place is a $set, which keeps it");
    }

    [Fact]
    public async Task An_entry_under_a_uuid_is_recorded_under_it_as_a_legacy_id_and_as_the_rows_own()
    {
        var upstream = new HeldUpstream();
        var row = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");

        await Sink(upstream).OnCreatedAsync(Edited(row.ToString()));

        upstream.Sending.Should().OnlyContain(s => s.After == 0);
        upstream.Sent.Select(s => (s.LegacyId, s.RecordId, s.Replaced)).Should().Equal((row.ToString(), null, null), (null, row, null));
    }

    [Fact]
    public async Task A_created_reading_that_changed_its_type_is_sent_as_an_edit_and_the_rest_in_one_batch()
    {
        _retyped.Add(Id);
        var upstream = new HeldUpstream { ById = Held() };

        await Sink(upstream).OnCreatedAsync([Edited("a"), Edited(type: "mbg"), Edited("b"), Edited(null)]);

        upstream.Writes.Should().Equal("POST /api/v1/entries", "POST /api/v1/entries", $"DELETE /api/v1/entries/{Id}");
        upstream.Bodies[0].AsArray().Select(d => (string?)d!["identifier"]).Should().Equal("a", "b", null);
        ((string?)upstream.Bodies[1].AsArray().Should().ContainSingle().Subject!["type"]).Should().Be("mbg");
        _retypedLookups.Should().Be(1);
    }

    [Fact]
    public async Task Nothing_is_looked_up_for_creates_that_are_not_sent()
    {
        await Sink(new HeldUpstream { WriteBackEnabled = false }).OnCreatedAsync([Edited()]);
        await Sink(new HeldUpstream()).OnCreatedAsync([]);

        _retypedLookups.Should().Be(0);
    }
}
