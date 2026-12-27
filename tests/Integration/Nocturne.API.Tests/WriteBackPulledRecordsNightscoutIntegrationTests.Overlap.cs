using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration;

public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    /// <summary>The kinds a delete of a created record removes upstream, one of each path a document takes.</summary>
    public static TheoryData<string> Overlapped =>
        typeof(TNightscout) == typeof(OldestWriteBackNightscout)
            // Up to 15.0.6 no PUT or DELETE reaches an activity created there.
            ? ["sgv", "mbg", "device status", "food", "profile"]
            : ["sgv", "mbg", "cal", "activity", "heart rate", "sleep", "device status", "food", "profile"];

    /// <summary>The later edit is answered while the earlier one's document is still on its way to Nightscout.</summary>
    [Theory]
    [MemberData(nameof(Overlapped))]
    public async Task AnEditThatALaterEditOvertakes_LeavesTheLaterOneInNightscout(string name)
    {
        var kind = Kinds[name];
        await CreateHereAsync(kind);
        WhileFirstWriting(() => EditAsync(kind, 50));

        await EditAsync(kind, 45);

        (await OneStoredAsync(kind)).Should().Be(50);
        (await OneUpstreamAsync(kind)).Should().Be(50);
    }

    /// <summary>The delete has removed the copy when the edit's document reaches Nightscout.</summary>
    [Theory]
    [MemberData(nameof(Overlapped))]
    public async Task AnEditThatADeleteOvertakes_LeavesNothingInNightscout(string name)
    {
        var kind = Kinds[name];
        await CreateHereAsync(kind);
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;
        WhileFirstWriting(() => DeleteAsync($"/api/v1/{kind.Collection}/{id}"));

        await EditAsync(kind, 45);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>The document the edit wrote may be all that is left there of a record another app stored.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("activity")]
    [InlineData("heart rate")]
    [InlineData("sleep")]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task AnEditOfAPulledRecordThatADeleteOvertakes_LeavesADocumentInNightscout(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;
        WhileFirstWriting(() => DeleteAsync($"/api/v1/{kind.Collection}/{id}"));

        await EditAsync(kind, 45);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle();
    }

    private async Task CreateHereAsync(Kind kind)
    {
        await SendAsync(
            AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}",
            kind.Collection is "food" or "profile"
                ? kind.Document(_at, 40)
                : new JsonArray(kind.Document(_at, 40)));
        (await OneUpstreamAsync(kind)).Should().Be(40);
    }

    private void WhileFirstWriting(Func<Task> act) => _upstream.WhileWriting = _ =>
    {
        _upstream.WhileWriting = null;
        return act();
    };
}
