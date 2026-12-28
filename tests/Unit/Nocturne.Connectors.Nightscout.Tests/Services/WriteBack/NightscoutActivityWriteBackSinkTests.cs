using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>An edit of an activity is a PUT under the id of the copy upstream holds, and creates it where there is none.</summary>
[Trait("Category", "Unit")]
public class NightscoutActivityWriteBackSinkTests
{
    private const string Id = "65a1b2c3d4e5f60718293a4b";
    private const string OtherId = "65a1b2c3d4e5f60718293a4c";

    private readonly ListLogger<NightscoutActivityWriteBackSink> _logger = new();

    private NightscoutActivityWriteBackSink Sink(HeldUpstream upstream) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(),
        upstream.Record<IDecomposedActivityKeys>(), _logger);

    private static string Held(string id, string? identifier = null) =>
        $$"""[{"_id":"{{id}}","type":"running","duration":30,"created_at":"2026-12-01T08:00:00.000Z"{{(identifier is null ? "" : $",\"identifier\":\"{identifier}\"")}}}]""";

    private static Activity Edited(string? id = Id) => new()
    {
        Id = id,
        Type = "running",
        Duration = 45,
        CreatedAt = "2026-12-01T08:00:00.000Z",
    };

    [Theory]
    [InlineData(null)]
    [InlineData("another-key")]
    public async Task An_edit_is_put_under_the_id_the_copy_is_held_under(string? identifier)
    {
        var upstream = new HeldUpstream { ById = Held(Id, identifier) };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Requests.Should().Equal($"GET /api/v1/activity.json?find[_id]={Id}&count=1", "PUT /api/v1/activity");
        var put = upstream.Bodies.Should().ContainSingle().Subject.AsObject();
        ((string?)put["_id"]).Should().Be(Id);
        ((string?)put["identifier"]).Should().Be(identifier);
        ((double)put["duration"]!).Should().Be(45);
    }

    [Fact]
    public async Task An_edit_finds_a_copy_held_under_an_ObjectId_of_its_own_by_the_identifier()
    {
        var upstream = new HeldUpstream { ByIdentifier = Held(OtherId, "health-1") };

        await Sink(upstream).OnUpdatedAsync(Edited("health-1"));

        upstream.Writes.Should().Equal("PUT /api/v1/activity");
        ((string?)upstream.Bodies.Single()["_id"]).Should().Be(OtherId);
        ((string?)upstream.Bodies.Single()["identifier"]).Should().Be("health-1");
    }

    /// <summary>A sleep session is served by its own id and keeps the id it was uploaded under beside it.</summary>
    [Fact]
    public async Task An_edit_goes_by_the_id_the_activity_was_uploaded_under()
    {
        var upstream = new HeldUpstream { ById = Held(Id) };
        var sleep = Edited("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");
        sleep.UpstreamIdentifier = Id;

        await Sink(upstream).OnUpdatedAsync(sleep);

        upstream.Writes.Should().Equal("PUT /api/v1/activity");
        ((string?)upstream.Bodies.Single()["_id"]).Should().Be(Id);
    }

    [Theory]
    [InlineData(Id, 3)]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    public async Task An_edit_of_an_activity_upstream_does_not_hold_is_created_there(string? id, int lookups)
    {
        var upstream = new HeldUpstream();

        await Sink(upstream).OnUpdatedAsync(Edited(id));

        upstream.Writes.Should().Equal("POST /api/v1/activity");
        upstream.Lookups.Should().Be(lookups);
        ((double)upstream.Bodies.Single().AsArray().Should().ContainSingle().Subject!["duration"]!).Should().Be(45);
    }

    /// <summary>Its PUT would save a second document under the ObjectId of that string.</summary>
    [Fact]
    public async Task An_edit_of_a_copy_no_PUT_reaches_is_not_sent_and_is_logged()
    {
        var upstream = new HeldUpstream { ByStringId = Held(Id) };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().BeEmpty();
        upstream.Sent.Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain(Id);
    }

    [Fact]
    public async Task An_edit_whose_copy_cannot_be_looked_up_is_not_sent()
    {
        var upstream = new HeldUpstream { Refuses = uri => uri.Query.Contains("find[", StringComparison.Ordinal) };

        await Sink(upstream).OnUpdatedAsync(Edited());

        upstream.Writes.Should().BeEmpty();
        upstream.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_accepted_edit_records_its_document_and_the_one_it_replaced()
    {
        var upstream = new HeldUpstream { ById = Held(Id) };
        var edited = Edited();

        await Sink(upstream).OnUpdatedAsync(edited);

        var sent = new WriteBackSentRecord(
            Id, null, [NightscoutActivityWriteBackSink.AsPulled(edited)],
            WriteBackFingerprint.Of(JsonSerializer.Deserialize<Activity[]>(upstream.ById, UpstreamIdentityJson.ReadOptions)![0]));
        upstream.Sending.Should().BeEquivalentTo(
            [(sent with { Replaced = null }, 0), (sent, upstream.Requests.Count - 1)], o => o.WithStrictOrdering());
        upstream.Sent.Should().ContainSingle().Which.Should().BeEquivalentTo(sent);
    }

    [Fact]
    public async Task An_activity_under_a_uuid_is_recorded_under_it_as_a_legacy_id_and_as_the_rows_own()
    {
        var upstream = new HeldUpstream();
        var row = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");

        await Sink(upstream).OnCreatedAsync(Edited(row.ToString()));

        upstream.Sent.Select(s => (s.LegacyId, s.RecordId)).Should().Equal((row.ToString(), null), (null, row));
    }
}
