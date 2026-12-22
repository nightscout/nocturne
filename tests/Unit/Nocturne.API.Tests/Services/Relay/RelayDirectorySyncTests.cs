using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Services.Relay;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The link directory (wire protocol v1.4 section 5): what the relay routes here is kept to the
/// Discord users linked here, adding a link only with the relay's proof.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayDirectorySyncTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private const string Stale = "111111111111111111";
    private const string Linked = "222222222222222222";
    private const string Unlinked = "333333333333333333";

    private readonly RelayRig _rig = new();
    private readonly ConcurrentQueue<JsonObject> _frames = new();

    public async Task InitializeAsync()
    {
        _rig.Relay.DiscordHello = $$"""{"application_id":"1100000000000000001","connect_code":"K7Q2.M9XD","links":["{{Stale}}"],"guilds":[]}""";
        _rig.Relay.Answer = frame =>
        {
            _frames.Enqueue(frame);
            return $$"""{"type":"link_result","id":"{{frame["id"]}}","ok":true}""";
        };
        await _rig.ConnectAsync();
        await _rig.Worker.TickAsync(CancellationToken.None);
        await _rig.Worker.TickAsync(CancellationToken.None);
        await Until(() => _rig.Chat.Discord is not null);
    }

    public async Task DisposeAsync()
    {
        if (_rig.Worker.SessionTask is { } session)
        {
            foreach (var peer in _rig.Relay.OpenSockets)
                await peer.CloseAsync(1000);
            await session.WaitAsync(Wait).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        await _rig.DisposeAsync();
    }

    [Fact]
    public async Task TheHelloIsRecordedForEveryReplicaOncePerHello()
    {
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        _rig.DiscordStore.Record.Should().Be(new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD"));
        _rig.DiscordStore.HellosSaved.Should().Be(1);
    }

    [Fact]
    public async Task AUserTheRelayRoutesHereWhoIsLinkedToNoSiteIsRemoved()
    {
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        var frame = _frames.Should().ContainSingle().Subject;
        frame.Select(p => p.Key).Should().BeEquivalentTo(["type", "id", "platform", "user_id"]);
        frame["type"]!.GetValue<string>().Should().Be(RelayProtocol.Frames.LinkRemove);
        frame["platform"]!.GetValue<string>().Should().Be("discord");
        frame["user_id"]!.GetValue<string>().Should().Be(Stale);
        _rig.Chat.Discord!.Links.Should().BeEmpty();
    }

    [Fact]
    public async Task AUserLinkedHereIsAddedWithTheRelaysProofAndTheProofIsDropped()
    {
        _rig.DiscordStore.Linked.UnionWith([Stale, Linked]);
        await _rig.DiscordStore.SaveProofAsync(Proof(Linked), CancellationToken.None);
        await _rig.DiscordStore.SaveProofAsync(Proof(Unlinked), CancellationToken.None);

        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        var frame = _frames.Should().ContainSingle().Subject;
        frame.Select(p => p.Key).Should().BeEquivalentTo(["type", "id", "platform", "proof"]);
        frame["type"]!.GetValue<string>().Should().Be(RelayProtocol.Frames.LinkAdd);
        frame["proof"]!.GetValue<string>().Should().Be("proof-" + Linked);
        _rig.Chat.Discord!.Links.Should().BeEquivalentTo([Stale, Linked]);
        _rig.DiscordStore.Proofs.Select(p => p.UserId).Should().Equal(
            [Unlinked], "a person who has not finished linking here may still finish within the proof's life");
        _rig.LinkNotices.Cleared.Should().Equal([Linked], "the relay links the account now, so its notice goes");
    }

    [Fact]
    public async Task AProofForAUserTheRelayAlreadyRoutesHereIsDroppedWithoutAFrame()
    {
        _rig.DiscordStore.Linked.Add(Stale);
        await _rig.DiscordStore.SaveProofAsync(Proof(Stale), CancellationToken.None);

        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        _frames.Should().BeEmpty();
        _rig.DiscordStore.Proofs.Should().BeEmpty();
        _rig.LinkNotices.Cleared.Should().Equal([Stale]);
    }

    [Theory]
    [InlineData("invalid_proof", false)]
    [InlineData("limit_reached", false)]
    [InlineData("timeout", true)]
    [InlineData("rate_limited", true)]
    [InlineData("entitlement_ended", true)]
    public async Task AProofTheRelayRefusesIsDroppedOnlyWhenItCanNeverBeTaken(string error, bool kept)
    {
        _rig.Relay.Answer = frame => $$"""{"type":"link_result","id":"{{frame["id"]}}","ok":false,"error":"{{error}}"}""";
        _rig.DiscordStore.Linked.UnionWith([Stale, Linked]);
        await _rig.DiscordStore.SaveProofAsync(Proof(Linked), CancellationToken.None);

        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        _rig.DiscordStore.Proofs.Should().HaveCount(kept ? 1 : 0);
        _rig.Chat.Discord!.Links.Should().Equal(Stale);
        _rig.LinkNotices.Cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task AnExpiredProofIsNeverSent()
    {
        _rig.DiscordStore.Linked.UnionWith([Stale, Linked]);
        // Expired as saved: moving the clock 14 minutes would also run the socket's heartbeat, which
        // can end the session before the sync reads the proofs.
        await _rig.DiscordStore.SaveProofAsync(Proof(Linked) with { ExpiresAt = _rig.Time.GetUtcNow() }, CancellationToken.None);

        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        _frames.Should().BeEmpty();
        _rig.DiscordStore.Proofs.Should().BeEmpty();
    }

    [Fact]
    public async Task AProcessWithNoSocketSendsNothingAndKeepsTheRecordedHello()
    {
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);
        await DropAsync();
        while (_frames.TryDequeue(out _))
        {
        }

        _rig.DiscordStore.Linked.Add(Linked);
        await _rig.DiscordStore.SaveProofAsync(Proof(Linked), CancellationToken.None);
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        _frames.Should().BeEmpty();
        _rig.DiscordStore.Record.ApplicationId.Should().NotBeNull(
            "a reconnect brings a new hello; until then the relay still offers Discord");
    }

    [Fact]
    public async Task AHelloWhoseSocketDroppedBeforeItWasRecordedSavesNothingAndIsSavedAfterTheNext()
    {
        await DropAsync();

        await _rig.DirectorySync.SyncAsync(CancellationToken.None);
        _rig.DiscordStore.HellosSaved.Should().Be(0);

        await ReconnectAsync();
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);
        _rig.DiscordStore.HellosSaved.Should().Be(1);
        _rig.DiscordStore.Record.Withdrawn.Should().BeFalse();
    }

    [Fact]
    public async Task AHelloWithNoDiscordWithdrawsTheRecordedOne()
    {
        await _rig.DirectorySync.SyncAsync(CancellationToken.None);
        _rig.Relay.DiscordHello = null;
        await DropAsync();
        await ReconnectAsync();

        await _rig.DirectorySync.SyncAsync(CancellationToken.None);

        _rig.DiscordStore.HellosSaved.Should().Be(2);
        _rig.DiscordStore.Record.Withdrawn.Should().BeTrue();
    }

    private async Task DropAsync()
    {
        foreach (var peer in _rig.Relay.OpenSockets)
            await peer.CloseAsync(1000);
        await _rig.Worker.SessionTask!.WaitAsync(Wait);
    }

    private async Task ReconnectAsync()
    {
        for (var waited = TimeSpan.Zero; !_rig.Chat.Greeted && waited <= RelayWorker.MaxBackoff; waited += TimeSpan.FromMilliseconds(250))
        {
            _rig.Time.Advance(TimeSpan.FromMilliseconds(250));
            await _rig.Worker.TickAsync(CancellationToken.None);
            await Task.Delay(20);
        }

        _rig.Chat.Greeted.Should().BeTrue();
    }

    [Fact]
    public async Task ALinkFrameTheSocketFailsUnderGoesAgainOnTheNextSocketAndNeverEscapes()
    {
        _rig.Relay.FailSends = true;
        var sync = _rig.DirectorySync.SyncAsync(CancellationToken.None);
        (await _rig.Worker.SessionTask!.WaitAsync(Wait)).Should().BeNull();

        _rig.Relay.FailSends = false;
        for (var waited = TimeSpan.Zero; !sync.IsCompleted && waited <= RelayWorker.MaxBackoff; waited += TimeSpan.FromMilliseconds(250))
        {
            _rig.Time.Advance(TimeSpan.FromMilliseconds(250));
            await _rig.Worker.TickAsync(CancellationToken.None);
            await Task.WhenAny(sync, Task.Delay(20));
        }

        await sync.WaitAsync(Wait);
        _frames.Should().ContainSingle(f => f["type"]!.GetValue<string>() == RelayProtocol.Frames.LinkRemove);
    }

    [Fact]
    public async Task AFailureOfAnyKindLeavesTheSyncRunning()
    {
        _rig.DiscordStore.FailNextSave = new InvalidOperationException("not a store failure");
        await _rig.DirectorySync.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => _rig.DirectorySync.ExecuteTask is { IsCompleted: true } || _rig.DiscordStore.FailNextSave is null);
            _rig.Chat.WakeDirectory();
            await Until(() => _rig.DirectorySync.ExecuteTask is { IsCompleted: true } || _rig.DiscordStore.HellosSaved == 1);

            _rig.DirectorySync.ExecuteTask!.IsCompleted.Should().BeFalse();
            _rig.DiscordStore.HellosSaved.Should().Be(1);
            _rig.DirectoryLog.Errors.Should().Contain(e => e.Contains("failed"));
        }
        finally
        {
            await _rig.DirectorySync.StopAsync(CancellationToken.None);
        }
    }

    private RelayLinkProof Proof(string userId) =>
        new(userId, "proof-" + userId, _rig.Time.GetUtcNow() + RelayInboundForwarder.ProofKeptFor);

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
