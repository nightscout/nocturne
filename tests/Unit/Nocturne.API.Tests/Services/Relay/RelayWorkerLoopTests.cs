using System.Net;
using FluentAssertions;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// When the worker's own loop ticks, on the fake clock: at the time the next socket is due, and every
/// <see cref="RelayWorker.TickInterval"/> when none is. No test here ticks the worker by hand.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayWorkerLoopTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = Eventually.DefaultPatience;

    /// <summary>The first backoff, 0.5 to 1 second, at the middle of the jitter.</summary>
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(750);

    /// <summary>The wait after a relay restart, 1 to 5 seconds, at the middle of the jitter.</summary>
    private static readonly TimeSpan AfterRestart = TimeSpan.FromSeconds(3);

    private readonly RelayRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _rig.Worker.StopAsync(CancellationToken.None).WaitAsync(Wait);
        await _rig.DisposeAsync();
    }

    public static TheoryData<int, TimeSpan> Closes => new()
    {
        { 1000, FirstBackoff },
        { RelayProtocol.CloseCodes.Idle, FirstBackoff },
        { RelayProtocol.CloseCodes.Restarting, AfterRestart },
        { RelayProtocol.CloseCodes.KeyRefused, FirstBackoff }, // The relay still answers for the key.
    };

    [Theory]
    [MemberData(nameof(Closes))]
    public async Task AfterASessionEndsTheNextSocketOpensWhenItIsDue(int code, TimeSpan due)
    {
        await ConnectAsync();
        var peer = await StartOpenAsync();

        await ParkedForAsync(due, () => _ = peer.CloseAsync(code));

        await OpensAfterAsync(due);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AfterARefusedHandshakeTheNextSocketOpensWhenItIsDue(HttpStatusCode refusal)
    {
        await ConnectAsync();
        _rig.Relay.HandshakeRefusals.Enqueue(refusal);

        await ParkedForAsync(FirstBackoff, Start);

        await OpensAfterAsync(FirstBackoff);
    }

    [Fact]
    public async Task AfterAHandshakeForAStaleTokenTheNextSocketOpensAtOnceWithAFreshOne()
    {
        await ConnectAsync();
        _rig.Relay.RotateSigningKey();
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(2));

        Start();

        await NextSocketAsync();
    }

    [Fact]
    public async Task ATokenRefusedAgainAfterItWasFetchedBacksOff()
    {
        await ConnectAsync();
        _rig.Relay.HandshakeRefusals.Enqueue(HttpStatusCode.Unauthorized);
        _rig.Relay.HandshakeRefusals.Enqueue(HttpStatusCode.Unauthorized);

        await ParkedForAsync(FirstBackoff, Start);

        _rig.Relay.HandshakeRefusals.Should().BeEmpty();
        await OpensAfterAsync(FirstBackoff);
    }

    [Fact]
    public async Task TheBackoffGrowsWithEachFailureAndIsNotCutShortByTheTicksInIt()
    {
        await ConnectAsync();
        _rig.Relay.Unreachable = true;

        await ParkedForAsync(FirstBackoff, Start);
        Attempts().Should().Be(1);
        await ParkedForAsync(FirstBackoff * 2, () => _rig.Time.Advance(FirstBackoff));
        Attempts().Should().Be(2);
        await ParkedForAsync(FirstBackoff * 4, () => _rig.Time.Advance(FirstBackoff * 2));
        Attempts().Should().Be(3);

        // The fourth is due after 6 seconds: one tick comes first, to renew the lease.
        await ParkedForAsync(RelayWorker.TickInterval, () => _rig.Time.Advance(FirstBackoff * 4));
        Attempts().Should().Be(4);
        var rest = FirstBackoff * 8 - RelayWorker.TickInterval;
        await ParkedForAsync(rest, () => _rig.Time.Advance(RelayWorker.TickInterval));
        Attempts().Should().Be(4);

        _rig.Relay.Unreachable = false;
        await OpensAfterAsync(rest);
    }

    [Fact]
    public async Task AWaitThatIsNoWholeMillisecondIsRoundedUpSoItsTickIsNotEarly()
    {
        _rig.Worker.Jitter = () => 0.5001;
        await ConnectAsync();
        _rig.Relay.HandshakeRefusals.Enqueue(HttpStatusCode.TooManyRequests);

        await ParkedForAsync(TimeSpan.FromMilliseconds(751), Start);

        await OpensAfterAsync(TimeSpan.FromMilliseconds(751));
    }

    public enum Hold
    {
        PlanEnded,
        KeyRefused,
        NothingRegistered,
        LeaseElsewhere,
        DatabaseDown,
    }

    [Theory]
    [InlineData(Hold.PlanEnded)]
    [InlineData(Hold.KeyRefused)]
    [InlineData(Hold.NothingRegistered)]
    [InlineData(Hold.LeaseElsewhere)]
    [InlineData(Hold.DatabaseDown)]
    public async Task WithNoReconnectDueTheLoopTicksAtItsOwnInterval(Hold hold)
    {
        var instanceId = await ConnectAsync();
        var peer = await StartOpenAsync();
        await ParkedForAsync(FirstBackoff, () => _ = peer.CloseAsync(1000));
        await peer.Closed.Task.WaitAsync(Wait);
        await HoldAsync(hold, instanceId);

        // The time of the reconnect that was due passes, and stays in the past.
        await ParkedForAsync(RelayWorker.TickInterval, () => _rig.Time.Advance(FirstBackoff));
        await ParkedForAsync(RelayWorker.TickInterval, () => _rig.Time.Advance(RelayWorker.TickInterval));

        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task WithTheSocketOpenAgainTheLoopWaitsForItsOwnInterval()
    {
        await ConnectAsync();
        var peer = await StartOpenAsync();
        await ParkedForAsync(FirstBackoff, () => _ = peer.CloseAsync(1000));
        await peer.Closed.Task.WaitAsync(Wait);
        await OpensAfterAsync(FirstBackoff);

        // Time for a loop that does not wait to tick again: the clock stands still from here.
        await Task.Delay(100);

        _rig.Store.LeaseRenewals.Should().Be(3, "one tick opened the socket, one acted on its close and one opened the next");
    }

    private async Task HoldAsync(Hold hold, string instanceId)
    {
        switch (hold)
        {
            case Hold.PlanEnded:
                _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Ended);
                (await _rig.Entitlements.AcceptPushedAsync(
                    _rig.Store.Current, _rig.Relay.MintFor(instanceId), CancellationToken.None)).Should().NotBeNull();
                break;
            case Hold.KeyRefused:
                await _rig.Store.MarkKeyRefusedAsync(_rig.Store.Current.Key!.Thumbprint, CancellationToken.None);
                break;
            case Hold.NothingRegistered:
                await _rig.Store.DeleteAsync(CancellationToken.None);
                break;
            case Hold.LeaseElsewhere:
                _rig.Store.HeldElsewhere(_rig.Time.GetUtcNow() + RelayWorker.LeaseDuration);
                break;
            case Hold.DatabaseDown:
                _rig.Store.FailLeaseRenewals(int.MaxValue);
                break;
        }
    }

    /// <summary>
    /// Connects, and takes up the wake the connect left behind: it would make the loop tick a second time at once,
    /// whatever it had decided to wait.
    /// </summary>
    private async Task<string> ConnectAsync()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.Wakeup.WaitAsync(TimeSpan.Zero, _rig.Time, CancellationToken.None);
        return instanceId;
    }

    private void Start() => _ = _rig.Worker.StartAsync(CancellationToken.None);

    private async Task<RelaySocketPeer> StartOpenAsync()
    {
        Start();
        return await NextSocketAsync();
    }

    private async Task<RelaySocketPeer> NextSocketAsync() =>
        await _rig.Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Wait);

    /// <summary>Runs <paramref name="step"/> and returns once the loop has ticked and waits <paramref name="wait"/> for its next tick.</summary>
    private Task ParkedForAsync(TimeSpan wait, Action step) => RelayRig.UntilWaitingAsync(_rig.Time, wait, step);

    /// <summary>The next socket opens <paramref name="due"/> from now and not a millisecond sooner.</summary>
    private async Task OpensAfterAsync(TimeSpan due)
    {
        _rig.Time.Advance(due - TimeSpan.FromMilliseconds(1));
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        _rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await NextSocketAsync();
    }

    private int Attempts() => _rig.WorkerLog.Warnings.Count(w => w.Contains("Could not open the relay socket"));
}
