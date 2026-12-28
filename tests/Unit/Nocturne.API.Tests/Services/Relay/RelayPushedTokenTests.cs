using FluentAssertions;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The entitlement tokens the relay pushes down the socket while the check of one is slow, fails, or
/// outlives the socket. A token under a signing key this instance has not seen is checked only once the
/// relay's keys are fetched, which <see cref="FakeRelay.KeySetGate"/> holds.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayPushedTokenTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = Eventually.DefaultPatience;

    private readonly RelayRig _rig = new();
    private string _instanceId = null!;
    private RelaySocketPeer _peer = null!;

    public async Task InitializeAsync()
    {
        _instanceId = await _rig.ConnectAsync();
        _rig.Relay.RotateSigningKey();

        // The keys were fetched at the connect; after this a token under a new one fetches them again.
        _rig.Time.Advance(TimeSpan.FromMinutes(2));
    }

    public async Task DisposeAsync()
    {
        _rig.Relay.KeySetGate?.TrySetResult();
        await _rig.Worker.StopAsync(CancellationToken.None).WaitAsync(Wait);
        await _rig.DisposeAsync();
    }

    [Fact]
    public async Task ATokenWhoseKeyFetchHangsDelaysNeitherAPongNorASendResult()
    {
        _rig.Relay.Answer = frame => $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":true,"message_id":"900"}""";
        await OpenAsync();
        await PushHeldAsync(RelayEntitlementState.PastDue);

        await _rig.BeatAsync();
        await RelayRig.Until(() => _rig.State.Snapshot().LastHeartbeatAt is not null);
        var answer = await _rig.Sender.SendAsync(new RelayDiscordSendRequest
        {
            Id = "alert-1",
            Op = RelayProtocol.SendOps.MessageCreate,
            To = new RelayDiscordTarget { User = "123456789012345678" },
            Priority = RelayProtocol.Priorities.Alert,
            Message = System.Text.Json.JsonDocument.Parse("""{"content":"x"}""").RootElement,
        }, CancellationToken.None).WaitAsync(Wait);

        answer.Ok.Should().BeTrue();
        StoredState().Should().Be(RelayEntitlementState.Active, "the token is still being checked");
        await ReleaseAsync();
        StoredState().Should().Be(RelayEntitlementState.PastDue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATokenPushedJustBeforeTheSessionEndedIsStored(bool relayCloses)
    {
        await OpenAsync();
        await PushHeldAsync(RelayEntitlementState.PastDue);

        var session = _rig.Worker.SessionTask!;
        if (relayCloses)
            await _peer.CloseAsync(RelayProtocol.CloseCodes.Idle);
        else
            _rig.Store.HeldElsewhere(_rig.Time.GetUtcNow() + RelayWorker.LeaseDuration);
        if (relayCloses)
            await session.WaitAsync(Wait);
        await _rig.Worker.TickAsync(CancellationToken.None).WaitAsync(Wait);
        session.IsCompleted.Should().BeTrue("the session does not wait for the check");
        _rig.Worker.SessionTask.Should().BeNull();

        await ReleaseAsync();
        StoredState().Should().Be(RelayEntitlementState.PastDue);
    }

    [Fact]
    public async Task ASocketClosedForAnEndedPlanStaysClosedWhileThePushedTokenIsStillChecked()
    {
        await OpenAsync();
        await PushHeldAsync(RelayEntitlementState.Ended);
        (await _rig.Worker.SessionTask!.WaitAsync(Wait)).Should().Be(RelayProtocol.CloseCodes.EntitlementEnded);

        // The tick fetches a token of its own, whose check waits for the same keys.
        var tick = _rig.Worker.TickAsync(CancellationToken.None);
        await ReleaseAsync();
        await tick.WaitAsync(Wait);
        await _rig.Worker.TickAsync(CancellationToken.None).WaitAsync(Wait);

        StoredState().Should().Be(RelayEntitlementState.Ended);
        _rig.Worker.SessionTask.Should().BeNull();
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task ASecondTokenWaitsForTheFirstAndIsStoredAfterIt()
    {
        await OpenAsync();
        var before = _rig.Store.Current.EntitlementToken;
        await PushHeldAsync(RelayEntitlementState.PastDue);

        // Issued in the same second, so the store keeps whichever comes last; under a key already held, so
        // nothing but the first token holds it back.
        var second = _rig.Relay.MintWithPreviousKey(_instanceId, _rig.Relay.Instances[_instanceId]);
        await PushAsync(second);
        await _rig.BeatAsync();
        await RelayRig.Until(() => _rig.State.Snapshot().LastHeartbeatAt is not null);
        _rig.Store.Current.EntitlementToken.Should().Be(before);

        await ReleaseAsync();
        _rig.Store.Current.EntitlementToken.Should().Be(second);
    }

    [Fact]
    public async Task ACheckThatFailsIsLoggedAndLeavesTheSessionAndTheNextTokenAlone()
    {
        await OpenAsync();
        _rig.Store.FailEntitlementSaves(1);

        await PushPlanAsync(RelayEntitlementState.PastDue);
        await RelayRig.Until(() => _rig.WorkerLog.Errors.Count > 0);
        _rig.WorkerLog.Errors.Should().ContainSingle().Which.Should().Contain("entitlement token the relay pushed");
        StoredState().Should().Be(RelayEntitlementState.Active);

        await PushPlanAsync(RelayEntitlementState.PastDue);
        await RelayRig.Until(() => StoredState() == RelayEntitlementState.PastDue);
        _rig.Worker.SessionTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task AStoppingServerStoresATokenItIsStillChecking()
    {
        await StartAsync();
        await PushHeldAsync(RelayEntitlementState.PastDue);

        var stopping = await StopToTheHeldCheckAsync();
        _rig.Relay.KeySetGate!.SetResult();

        await stopping.WaitAsync(Wait);
        StoredState().Should().Be(RelayEntitlementState.PastDue);
    }

    [Fact]
    public async Task AStoppingServerWaitsOnlySoLongForACheckThatHangs()
    {
        await StartAsync();
        await PushHeldAsync(RelayEntitlementState.PastDue);

        var stopping = await StopToTheHeldCheckAsync();

        // The stop may not have begun its wait yet, and one that begins after the clock moved ends later.
        await RelayRig.Until(() =>
        {
            _rig.Time.Advance(RelayWorker.CloseWait);
            return stopping.IsCompleted;
        });
        await stopping;
        StoredState().Should().Be(RelayEntitlementState.Active);
        _rig.WorkerLog.Errors.Should().BeEmpty();
    }

    private async Task OpenAsync() => _peer = await _rig.OpenAsync();

    private async Task StartAsync()
    {
        await _rig.Worker.StartAsync(CancellationToken.None);
        _peer = await _rig.Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Wait);
    }

    /// <summary>Stops the worker and returns the stop once its socket is closed and its lease given back.</summary>
    private async Task<Task> StopToTheHeldCheckAsync()
    {
        var stopping = _rig.Worker.StopAsync(CancellationToken.None);
        await RelayRig.Until(() => _rig.Store.Released);

        // Time for a stop that does not wait for the check to end.
        await Task.Delay(100);
        stopping.IsCompleted.Should().BeFalse();
        return stopping;
    }

    /// <summary>Pushes a token under the new signing key and returns once its check waits for the relay's keys.</summary>
    private async Task PushHeldAsync(RelayEntitlementState state)
    {
        var fetches = KeySetFetches();
        _rig.Relay.KeySetGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await PushPlanAsync(state);
        await RelayRig.Until(() => KeySetFetches() == fetches + 1);
    }

    private async Task PushPlanAsync(RelayEntitlementState state)
    {
        _rig.Relay.Plans[_instanceId] = new FakeRelay.TokenShape(state);
        await _rig.Relay.PushPlanAsync(_instanceId);
    }

    private Task PushAsync(string token) => _peer.SendAsync($$"""{"type":"entitlement","entitlement":"{{token}}"}""");

    private async Task ReleaseAsync()
    {
        _rig.Relay.KeySetGate!.SetResult();
        await _rig.Worker.PushedTokens.WaitAsync(Wait);
    }

    private RelayEntitlementState StoredState() => _rig.Entitlements.Stored(_rig.Store.Current)!.State;

    private int KeySetFetches() => _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.JwksPath);
}
