using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>Profiles and foods whose id is no ObjectId, which Nightscout takes under one alone.</summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    private const string UuidId = "0194f6a0-7c1e-7d3a-9b2f-5e4d3c2b1a09";

    [Theory]
    [InlineData("profile", null)]
    [InlineData("profile", UuidId)]
    [InlineData("profile", "0194F6A0-7C1E-7D3A-9B2F-5E4D3C2B1A09")]
    [InlineData("food", null)]
    [InlineData("food", UuidId)]
    public async Task ADocumentStoredUnderAUuid_IsHeldOnceUpstream_AndFollowedBothWays(string name, string? id)
    {
        var kind = Kinds[name];

        await UploadAsync(kind, 40, id);

        MongoObjectId.IsObjectId((string?)(await UpstreamAsync(kind)).Single()["_id"]).Should().BeTrue();
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(40);

        await EditAsync(kind, 45);
        (await OneUpstreamAsync(kind)).Should().Be(45);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        Sent.Should().HaveCount(2);

        var writes = _upstream.Writes.Count;
        await ChangeUpstreamAsync(kind, 50);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(50);
        await SyncAsync(Sync.FromYesterday);
        (await OneStoredAsync(kind)).Should().Be(50);
        _upstream.Writes.Should().HaveCount(writes);
    }

    /// <summary>A copy an older write-back left under the uuid as a string, which no v1 write of Nightscout can change.</summary>
    [Theory]
    [InlineData("profile", false)]
    [InlineData("profile", true)]
    [InlineData("food", false)]
    public async Task AnEditOfADocumentHeldUnderItsUuid_IsWhatBothSidesServe(string name, bool upperCase)
    {
        var kind = Kinds[name];
        var held = kind.Document(_at, 40);
        held["_id"] = upperCase ? UuidId.ToUpperInvariant() : UuidId;
        await Nightscout.InsertAsync(kind.Collection, held);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(40);

        await EditAsync(kind, 45);

        (await UpstreamAsync(kind)).Select(d => kind.Read(d)).Should().BeEquivalentTo([40d, 45d]);
        if (name == "profile")
            kind.Read(JsonNode.Parse(await Nightscout.Client.GetStringAsync("/api/v1/profile/current"))!).Should().Be(45);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        await EditAsync(kind, 46);
        (await UpstreamAsync(kind)).Select(d => kind.Read(d)).Should().BeEquivalentTo([40d, 46d]);
    }
}
