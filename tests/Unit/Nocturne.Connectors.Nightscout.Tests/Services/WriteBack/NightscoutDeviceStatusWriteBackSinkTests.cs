using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>Nightscout has no update of a device status: an edit is inserted, and then the copies it replaces are deleted.</summary>
[Trait("Category", "Unit")]
public class NightscoutDeviceStatusWriteBackSinkTests
{
    private const string Id = "65a1b2c3d4e5f60718293a4b";
    private const string OtherId = "65a1b2c3d4e5f60718293a4c";

    private static NightscoutDeviceStatusWriteBackSink Sink(HeldUpstream upstream) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(),
        Mock.Of<IWriteBackSentIds<DeviceStatus>>(),
        NullLogger<NightscoutDeviceStatusWriteBackSink>.Instance);

    private static DeviceStatus Edited(string? id) => new() { Id = id, Device = "loop", CreatedAt = "2026-12-01T08:00:00.000Z" };

    [Fact]
    public async Task An_edit_is_inserted_without_the_held_id_and_then_every_copy_is_deleted_once()
    {
        var upstream = new HeldUpstream
        {
            ById = $$"""[{"_id":"{{Id}}"}]""",
            ByIdentifier = $$"""[{"_id":"{{OtherId}}"},{"_id":"{{Id}}"}]""",
        };

        await Sink(upstream).OnUpdatedAsync(Edited(Id));

        upstream.Writes.Should().Equal(
            "POST /api/v1/devicestatus", $"DELETE /api/v1/devicestatus/{Id}", $"DELETE /api/v1/devicestatus/{OtherId}");
        upstream.Lookups.Should().Be(3);
        var posted = upstream.Bodies.Single().AsArray().Should().ContainSingle().Subject!.AsObject();
        posted.ContainsKey("_id").Should().BeFalse();
        ((string?)posted["identifier"]).Should().Be(Id);
        ((string?)posted["device"]).Should().Be("loop");
    }

    /// <summary>A create went under the ObjectId its key comes to, and a copy of it may be held under either.</summary>
    [Fact]
    public async Task An_edit_of_a_status_under_another_key_is_looked_for_under_the_id_its_create_took_and_under_the_key()
    {
        var wire = MongoObjectId.Coerce("loop-1")!;
        var upstream = new HeldUpstream { ById = $$"""[{"_id":"{{wire}}"}]""" };

        await Sink(upstream).OnUpdatedAsync(Edited("loop-1"));

        upstream.Requests.Should().Contain($"GET /api/v1/devicestatus.json?find[_id]={wire}&count=1")
            .And.Contain("GET /api/v1/devicestatus.json?find[_id][$in][0]=loop-1&count=1");
        upstream.Writes.Should().Equal("POST /api/v1/devicestatus", $"DELETE /api/v1/devicestatus/{wire}");
        ((string?)upstream.Bodies.Single().AsArray()[0]!["identifier"]).Should().Be("loop-1");
    }

    [Fact]
    public async Task An_edit_upstream_refuses_deletes_nothing()
    {
        var upstream = new HeldUpstream
        {
            ById = $$"""[{"_id":"{{Id}}"}]""",
            Refuses = uri => uri.AbsolutePath == "/api/v1/devicestatus",
        };

        await Sink(upstream).OnUpdatedAsync(Edited(Id));

        upstream.Writes.Should().Equal("POST /api/v1/devicestatus");
    }

    [Fact]
    public async Task An_edit_whose_copies_cannot_be_looked_up_is_not_sent()
    {
        var upstream = new HeldUpstream { Refuses = uri => uri.Query.Contains("find[", StringComparison.Ordinal) };

        await Sink(upstream).OnUpdatedAsync(Edited(Id));

        upstream.Writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task An_edit_of_a_status_without_an_id_is_inserted(string? id)
    {
        var upstream = new HeldUpstream();

        await Sink(upstream).OnUpdatedAsync(Edited(id));

        upstream.Requests.Should().Equal("POST /api/v1/devicestatus");
        upstream.Bodies.Single().AsArray().Should().ContainSingle();
    }
}
