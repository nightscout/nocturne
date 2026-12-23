using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The worker against the relay's socket: the heartbeat and what the relay reports in it, tokens
/// pushed down the socket, each close code and what the relay does to send it, a key swapped by a
/// reconnect, the lease, refused or stuck handshakes, and an unreadable key.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayWorkerTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly RelayRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await StopAsync();
        await _rig.DisposeAsync();
    }

    [Fact]
    public async Task TheSocketOpensWithTheTokenAndHeartbeatsAtTheRelaysInterval()
    {
        var instanceId = await _rig.ConnectAsync();
        _rig.Relay.Transports = """{"discord":{"status":"error","reason":"gateway_down"},"telegram":{"status":"ok"}}""";

        var peer = await _rig.OpenAsync();
        peer.InstanceId.Should().Be(instanceId);

        var (first, firstAfter) = await NextFrameAsync(peer);
        first["type"]!.GetValue<string>().Should().Be("ping");
        firstAfter.Should().BeCloseTo(TimeSpan.FromSeconds(FakeRelay.HeartbeatSeconds), FrameLag);

        await peer.SendAsync($$"""{"type":"hello","instance_id":"{{instanceId}}","heartbeat_seconds":15}""");
        await NextFrameAsync(peer);
        var (ping, after) = await NextFrameAsync(peer);
        ping["type"]!.GetValue<string>().Should().Be("ping");
        after.Should().BeCloseTo(TimeSpan.FromSeconds(15), FrameLag);
        ping["id"]!.GetValue<string>().Should().NotBe(first["id"]!.GetValue<string>());
        await RelayRig.Until(() => _rig.State.Snapshot().LastHeartbeatAt is not null);

        var socket = (await _rig.Status.GetAsync(CancellationToken.None)).Socket!;
        socket.Connected.Should().BeTrue();
        socket.HeldHere.Should().BeTrue();
        socket.Transports.Should().BeEquivalentTo(
            [
                new RelayTransportStatus { Name = "discord", Ok = false, Reason = "gateway_down" },
                new RelayTransportStatus { Name = "telegram", Ok = true },
            ],
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task TheHeartbeatKeepsTheSocketOpenPastTheRelaysIdleLimit()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();

        for (var second = 0; second < 150; second++)
        {
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        peer.ClosedByRelay.Should().BeNull();
        _rig.Worker.SessionTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task AHeartbeatTheRelayAsksForPastHalfItsIdleLimitIsCut()
    {
        var instanceId = await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();
        await NextFrameAsync(peer);

        await peer.SendAsync($$"""{"type":"hello","instance_id":"{{instanceId}}","heartbeat_seconds":60}""");
        await NextFrameAsync(peer);

        (await NextFrameAsync(peer)).After.Should().BeCloseTo(
            TimeSpan.FromSeconds(RelaySocketSession.MaxHeartbeatSeconds), FrameLag);
    }

    [Fact]
    public async Task AHelloForAnotherInstanceIsLogged()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();

        await peer.SendAsync($$"""{"type":"hello","instance_id":"{{Guid.NewGuid()}}","heartbeat_seconds":20}""");
        await NextFrameAsync(peer);

        _rig.WorkerLog.Warnings.Should().ContainSingle(w => w.Contains("greeted the socket as instance"));
    }

    [Fact]
    public async Task APongForNoPingIsIgnored()
    {
        _rig.Relay.AnswerPings = false;
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();

        await peer.SendAsync("""{"type":"pong","id":"99","transports":{"discord":{"status":"ok"}}}""");
        await peer.SendAsync("not json");
        (await NextFrameAsync(peer)).Frame["type"]!.GetValue<string>().Should().Be("ping");

        _rig.State.Snapshot().LastHeartbeatAt.Should().BeNull();
        _rig.Worker.SessionTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task ATokenPushedDownTheSocketIsStored()
    {
        var instanceId = await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();
        _rig.Time.Advance(TimeSpan.FromSeconds(2));
        var graceUntil = _rig.Time.GetUtcNow().AddDays(14);
        var pushed = _rig.Relay.Mint(instanceId, _rig.Store.Current.Key!.Thumbprint,
            new FakeRelay.TokenShape(RelayEntitlementState.Grace, GraceUntil: graceUntil));

        await peer.SendAsync($$"""{"type":"entitlement","entitlement":"{{pushed}}"}""");
        await RelayRig.Until(() => _rig.Store.Current.EntitlementToken == pushed);

        (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!.State.Should().Be(RelayEntitlementState.Grace);
    }

    [Fact]
    public async Task ATokenIssuedEarlierNeverReplacesOneIssuedLaterWhicheverArrivesLast()
    {
        var instanceId = await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();
        var thumbprint = _rig.Store.Current.Key!.Thumbprint;
        var beforeThePush = _rig.Store.Current;
        var start = _rig.Time.GetUtcNow();
        var fetched = _rig.Relay.Mint(instanceId, thumbprint, issuedAt: start.AddSeconds(5));
        var ended = _rig.Relay.Mint(
            instanceId, thumbprint, new FakeRelay.TokenShape(RelayEntitlementState.Ended), issuedAt: start.AddSeconds(10));
        _rig.Time.Advance(TimeSpan.FromSeconds(10));

        await peer.SendAsync($$"""{"type":"entitlement","entitlement":"{{ended}}"}""");
        await RelayRig.Until(() => _rig.Store.Current.EntitlementToken == ended);
        await _rig.Entitlements.AcceptPushedAsync(beforeThePush, fetched, CancellationToken.None);

        _rig.Store.Current.EntitlementToken.Should().Be(ended, "the fetch was answered before the plan ended");
    }

    [Fact]
    public async Task APushedTokenThatDoesNotVerifyIsNotStored()
    {
        var instanceId = await _rig.ConnectAsync();
        var stored = _rig.Store.Current.EntitlementToken;
        var peer = await _rig.OpenAsync();
        _rig.Time.Advance(TimeSpan.FromSeconds(2));
        using var stranger = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var forged = _rig.Relay.Mint(instanceId, _rig.Store.Current.Key!.Thumbprint, signWith: stranger);

        await peer.SendAsync($$"""{"type":"entitlement","entitlement":"{{forged}}"}""");
        await HeartbeatAsync(peer);

        _rig.Store.Current.EntitlementToken.Should().Be(stored);
    }

    [Fact]
    public async Task AnInstanceRemovedAtTheRelayStopsTheWorkerUntilAnAdminConnectsAgain()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();

        await _rig.Relay.RemoveInstanceAsync(instanceId);
        await ClosedAsync(RelayProtocol.CloseCodes.KeyRefused);

        _rig.Store.Current.Problem.Should().Be(RelayProblem.KeyRefused);
        _rig.Time.Advance(TimeSpan.FromMinutes(5));
        await _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        (await _rig.Status.GetAsync(CancellationToken.None)).Phase.Should().Be(RelayConnectionPhase.KeyRefused);
    }

    [Fact]
    public async Task ARefusedKeyCloseForAKeyTheRelayStillHoldsIsCheckedAndReconnects()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();
        var fetches = EntitlementFetches();

        await CloseAsync(peer, RelayProtocol.CloseCodes.KeyRefused);

        EntitlementFetches().Should().Be(fetches + 1);
        _rig.Store.Current.Problem.Should().BeNull("the relay still answers for the key");
        await TimeUntilReconnectAsync();
    }

    [Fact]
    public async Task AnEndedPlanClosesTheSocketUntilATokenSaysOtherwise()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();

        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Ended);
        await _rig.Relay.PushPlanAsync(instanceId);
        await ClosedAsync(RelayProtocol.CloseCodes.EntitlementEnded);

        for (var i = 0; i < 3; i++)
        {
            _rig.Time.Advance(TimeSpan.FromMinutes(30));
            await _rig.Worker.TickAsync(CancellationToken.None);
            _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        }

        (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!.State.Should().Be(RelayEntitlementState.Ended);

        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Active);
        _rig.Time.Advance(RelayProtocol.EntitlementRefresh);
        await _rig.OpenAsync();
    }

    [Fact]
    public async Task AnEndedCloseIsNotUndoneByTheTokenItWasClosedUnder()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();

        // The relay closes even when the ended token it pushed first did not arrive.
        var fetches = EntitlementFetches();
        await CloseAsync(peer, RelayProtocol.CloseCodes.EntitlementEnded);
        EntitlementFetches().Should().Be(fetches + 1, "the close is checked against a fresh token at once");
        await _rig.Worker.TickAsync(CancellationToken.None);

        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse(
            "a token issued no later than the close does not say the plan is live again");
    }

    [Fact]
    public async Task APlanPaidAgainAfterItLapsedRelaysAgainWithinAboutAMinute()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        await LapseAsync(instanceId);

        // The renewal lands 10 seconds after the close, as it did when this was found.
        await TickEveryAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Active);

        var delay = await TimeUntilOpenAsync(TimeSpan.FromSeconds(5), RelayProtocol.EntitlementRefresh);
        delay.Should().BeLessThanOrEqualTo(
            RelayWorker.StoppedRecheckFast * 1.25,
            "a lapsed plan is fetched about every minute, not at the hourly fetch");
    }

    [Fact]
    public async Task APlanEndedWithNoGraceDateIsFetchedEveryMinuteFromTheClose()
    {
        // A token with no grace_until (no subscription the relay knows of) dates the lapse by the 4403.
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Ended);
        await _rig.Relay.PushPlanAsync(instanceId);
        await ClosedAsync(RelayProtocol.CloseCodes.EntitlementEnded);
        var fetches = EntitlementFetches();

        await TickEveryAsync(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));

        EntitlementFetches().Should().BeInRange(fetches + 4, fetches + 6);
    }

    [Fact]
    public async Task ALapsedPlanIsFetchedEveryMinuteForHalfAnHourThenEveryFewMinutesThenHourly()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        await LapseAsync(instanceId);
        var fetches = EntitlementFetches();

        await TickEveryAsync(TimeSpan.FromSeconds(30), RelayWorker.StoppedFastWindow);
        EntitlementFetches().Should().BeInRange(fetches + 29, fetches + 31, "one fetch a minute for the first half hour");

        fetches = EntitlementFetches();
        await TickEveryAsync(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        EntitlementFetches().Should().BeInRange(fetches + 7, fetches + 9, "7.5 minutes apart at the middle of the jitter");

        _rig.Time.Advance(RelayWorker.StoppedSlowWindow);
        await _rig.Worker.TickAsync(CancellationToken.None);
        fetches = EntitlementFetches();
        await TickEveryAsync(TimeSpan.FromMinutes(1), TimeSpan.FromHours(3));
        EntitlementFetches().Should().Be(fetches + 3, "a day after the lapse the fetch is hourly again");
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task APlanAnOperatorEndedIsFetchedHourly()
    {
        // Ended with grace_until ahead: the relay issues that only for an operator's end (abuse, or a refund).
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();

        // Tokens issued in the second of the close would be fetched again until one is issued later.
        _rig.Time.Advance(TimeSpan.FromSeconds(5));
        var now = _rig.Time.GetUtcNow();
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(
            RelayEntitlementState.Ended, PaidThrough: now.AddDays(10), GraceUntil: now.AddDays(24));
        await _rig.Relay.PushPlanAsync(instanceId);
        await ClosedAsync(RelayProtocol.CloseCodes.EntitlementEnded);
        var fetches = EntitlementFetches();

        await TickEveryAsync(TimeSpan.FromSeconds(30), RelayProtocol.EntitlementRefresh - TimeSpan.FromMinutes(1));
        EntitlementFetches().Should().Be(fetches);

        await TickEveryAsync(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
        EntitlementFetches().Should().Be(fetches + 1);
    }

    [Fact]
    public async Task AProcessThatStartsOnALapsedPlanKeepsTheScheduleOfTheLapseRatherThanStartingItAgain()
    {
        // Lapsed two hours ago: a restart, or another process taking the lease, reads the same grace_until.
        var now = _rig.Time.GetUtcNow();
        await _rig.ConnectAsync(new FakeRelay.TokenShape(
            RelayEntitlementState.Ended, PaidThrough: now.AddDays(-14).AddHours(-2), GraceUntil: now.AddHours(-2)));
        var fetches = EntitlementFetches();

        await _rig.Worker.TickAsync(CancellationToken.None);
        EntitlementFetches().Should().Be(fetches, "the token was fetched at the connect, less than an interval ago");

        await TickEveryAsync(TimeSpan.FromSeconds(30), RelayWorker.StoppedFastWindow);
        EntitlementFetches().Should().BeInRange(fetches + 3, fetches + 5, "7.5 minutes apart, two hours after the lapse");
    }

    [Fact]
    public async Task GraceRunningOutOnThisServersClockStopsTheSocketAndARenewalRelaysAgainWithinAboutAMinute()
    {
        // The relay's own close may come later; the instance acts on grace_until by its own clock.
        _rig.Relay.IdleTimeout = null;
        var now = _rig.Time.GetUtcNow();
        var graceUntil = now.AddMinutes(10);
        var instanceId = await _rig.ConnectAsync(new FakeRelay.TokenShape(
            RelayEntitlementState.Grace, PaidThrough: graceUntil.AddDays(-14), GraceUntil: graceUntil));
        await _rig.OpenAsync();

        _rig.Time.Advance(graceUntil - now + TimeSpan.FromSeconds(1));
        await _rig.Worker.TickAsync(CancellationToken.None).WaitAsync(Wait);
        _rig.Worker.SessionTask.Should().BeNull();

        await TickEveryAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Active);

        var delay = await TimeUntilOpenAsync(TimeSpan.FromSeconds(5), RelayProtocol.EntitlementRefresh);
        delay.Should().BeLessThanOrEqualTo(RelayWorker.StoppedRecheckFast * 1.25);
    }

    [Fact]
    public async Task FetchesThatFailAfterALapseBackOffTowardTheHourlyFetch()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        await LapseAsync(instanceId);
        _rig.Relay.Unreachable = true;
        var fetches = EntitlementFetches();

        await TickEveryAsync(TimeSpan.FromSeconds(30), TimeSpan.FromHours(2));

        // 1, 2, 4, 8, 16, 32 and 60 minutes apart.
        EntitlementFetches().Should().BeInRange(fetches + 7, fetches + 8);
    }

    [Fact]
    public async Task OnceThePlanRunsAgainTheTokenIsFetchedHourly()
    {
        // The clock runs for an hour with the socket open, past every heartbeat the relay would see.
        _rig.Relay.IdleTimeout = null;
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        await LapseAsync(instanceId);
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Active);
        await TimeUntilOpenAsync(TimeSpan.FromSeconds(5), RelayProtocol.EntitlementRefresh);
        var fetches = EntitlementFetches();

        await TickEveryWithTheSocketOpenAsync(TimeSpan.FromMinutes(1), RelayProtocol.EntitlementRefresh - TimeSpan.FromMinutes(1));
        EntitlementFetches().Should().Be(fetches, "an active plan goes back to the hourly fetch");

        await TickEveryWithTheSocketOpenAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        EntitlementFetches().Should().Be(fetches + 1);
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse("the socket stayed open for the hour");
    }

    [Fact]
    public async Task CheckNowOnAPlanPaidAgainFetchesAtOnceAndOpensTheSocket()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        await LapseAsync(instanceId);
        _rig.Time.Advance(RelayPlanCheck.MinInterval);
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Active);
        var fetches = EntitlementFetches();

        var check = _rig.PlanCheck.CheckAsync(CancellationToken.None);
        await RelayRig.Until(() => _rig.Entitlements.Stored(_rig.Store.Current)?.State == RelayEntitlementState.Active);
        EntitlementFetches().Should().Be(fetches + 1);
        await _rig.OpenAsync();

        (await check.WaitAsync(Wait)).Should().Be(RelayPlanCheckOutcome.Relaying);
        _rig.State.Snapshot().Connected.Should().BeTrue();
    }

    [Fact]
    public async Task CheckNowFetchesAtMostOnceAMinuteCountingTheWorkersFetches()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();
        await LapseAsync(instanceId);
        var fetches = EntitlementFetches();

        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Stopped);
        EntitlementFetches().Should().Be(fetches, "the worker stored a token at the close, under a minute ago");

        // One a minute at most: 15 of the 60 signed requests the relay allows an address in 15 minutes.
        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Stopped);
        EntitlementFetches().Should().Be(fetches + 1);

        _rig.Time.Advance(TimeSpan.FromSeconds(59));
        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Stopped);
        EntitlementFetches().Should().Be(fetches + 1);

        await _rig.Worker.TickAsync(CancellationToken.None);
        EntitlementFetches().Should().Be(fetches + 1, "the check's fetch moves the worker's next one");
        _rig.Worker.SessionTask.Should().BeNull();
    }

    [Fact]
    public async Task CheckNowOnAnExpiredTokenSaysTheRelayDidNotAnswerNotThatThePlanStopped()
    {
        await _rig.ConnectAsync();
        _rig.Relay.Unreachable = true;
        _rig.Time.Advance(TimeSpan.FromHours(7));

        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Unreachable);
        _rig.Time.Advance(TimeSpan.FromSeconds(12));
        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Unreachable);

        _rig.Relay.Unreachable = false;
        _rig.Time.Advance(RelayPlanCheck.MinInterval);
        var check = _rig.PlanCheck.CheckAsync(CancellationToken.None);
        await RelayRig.Until(() => _rig.Entitlements.Stored(_rig.Store.Current)?.IsCurrent(_rig.Time.GetUtcNow()) == true);
        await _rig.OpenAsync();
        (await check.WaitAsync(Wait)).Should().Be(RelayPlanCheckOutcome.Relaying);
    }

    [Fact]
    public async Task CheckNowThatReadsAnExpiredTokenSaysTheRelayDidNotAnswer()
    {
        // A token stored under a minute ago is read rather than fetched again, and it may expire meanwhile.
        var instanceId = await _rig.ConnectAsync();
        var shortLived = _rig.Relay.Mint(
            instanceId, _rig.Store.Current.Key!.Thumbprint, new FakeRelay.TokenShape(RelayEntitlementState.Ended),
            lifetime: TimeSpan.FromSeconds(30));
        (await _rig.Entitlements.AcceptPushedAsync(_rig.Store.Current, shortLived, CancellationToken.None)).Should().NotBeNull();
        _rig.Time.Advance(TimeSpan.FromSeconds(40));
        var fetches = EntitlementFetches();

        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Unreachable);
        EntitlementFetches().Should().Be(fetches);
    }

    [Fact]
    public async Task CheckNowWaitsOutTheRelaysRetryAfter()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended));
        _rig.Time.Advance(RelayPlanCheck.MinInterval);
        _rig.Relay.Refusals.Enqueue((HttpStatusCode.TooManyRequests, RelayProtocol.Errors.RateLimited, TimeSpan.FromMinutes(5)));
        var fetches = EntitlementFetches();

        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Unreachable);
        _rig.Time.Advance(TimeSpan.FromMinutes(4));
        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Unreachable);
        EntitlementFetches().Should().Be(fetches + 1);

        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.Stopped);
        EntitlementFetches().Should().Be(fetches + 2);
    }

    [Fact]
    public async Task CheckNowSaysWhenTheServerIsNotConnected()
    {
        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.NotConnected);
        EntitlementFetches().Should().Be(0);
    }

    [Fact]
    public async Task CheckNowFetchesNothingForAKeyTheRelayRefused()
    {
        await _rig.ConnectAsync(new FakeRelay.TokenShape(RelayEntitlementState.Ended));
        await _rig.Store.MarkKeyRefusedAsync(_rig.Store.Current.Key!.Thumbprint, CancellationToken.None);
        _rig.Time.Advance(RelayPlanCheck.MinInterval);
        var fetches = EntitlementFetches();

        (await CheckNowAsync()).Should().Be(RelayPlanCheckOutcome.NotConnected);
        EntitlementFetches().Should().Be(fetches);
    }

    [Fact]
    public async Task CheckNowWakesTheWorkerSoTheSocketOpensWithoutWaitingForItsNextTick()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.OpenAsync();

        // The worker's own next fetch is 75 seconds after the last at the top of the jitter, so it is
        // not due when the check fetches, a minute after.
        _rig.Worker.Jitter = () => 1.0;
        await LapseAsync(instanceId);
        _rig.Time.Advance(RelayPlanCheck.MinInterval);
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(RelayEntitlementState.Active);

        // The worker's loop waits on this fake clock, which nothing advances: only a wake makes it tick.
        using var stopping = new CancellationTokenSource();
        await _rig.Worker.StartAsync(stopping.Token);
        try
        {
            // Lets the loop's first tick, which runs at start, finish before the check.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            _rig.Worker.SessionTask.Should().BeNull();
            (await _rig.PlanCheck.CheckAsync(CancellationToken.None).WaitAsync(Wait))
                .Should().Be(RelayPlanCheckOutcome.Relaying);
            _rig.State.Snapshot().Connected.Should().BeTrue();
        }
        finally
        {
            await _rig.Worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARelayRestartReconnectsWithinSeconds()
    {
        await _rig.ConnectAsync();
        await _rig.OpenAsync();

        await _rig.Relay.RestartAsync();
        await ClosedAsync(RelayProtocol.CloseCodes.Restarting);

        _rig.Time.Advance(TimeSpan.FromSeconds(2));
        await _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse("the wait is 1 to 5 seconds, 3 at the middle of the jitter");

        _rig.Time.Advance(TimeSpan.FromSeconds(1));
        await _rig.OpenAsync();
    }

    [Fact]
    public async Task AnIdleCloseReconnectsWithGrowingBackoff()
    {
        await _rig.ConnectAsync();
        var waits = new List<TimeSpan>();

        for (var i = 0; i < 4; i++)
        {
            var peer = await _rig.OpenAsync();
            await CloseAsync(peer, RelayProtocol.CloseCodes.Idle);
            waits.Add(await TimeUntilReconnectAsync());
        }

        waits.Should().BeInAscendingOrder().And.OnlyContain(w => w <= RelayWorker.MaxBackoff);
        waits[^1].Should().BeGreaterThan(waits[0]);
    }

    [Fact]
    public async Task ASocketQuietPastTheRelaysIdleLimitIsClosedAndReopened()
    {
        _rig.Relay.IdleTimeout = TimeSpan.FromSeconds(10);
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();

        while (!_rig.Worker.SessionTask!.IsCompleted)
        {
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        peer.ClosedByRelay.Should().Be(RelayProtocol.CloseCodes.Idle);
        await ClosedAsync(RelayProtocol.CloseCodes.Idle);
        await TimeUntilReconnectAsync();
    }

    [Fact]
    public async Task ASocketReplacedOverAndOverIsLoggedAsAnotherServerHoldingTheKey()
    {
        var instanceId = await _rig.ConnectAsync();

        for (var i = 0; i < RelayWorker.ReplacedAlarm; i++)
        {
            _rig.WorkerLog.Errors.Should().BeEmpty();
            await _rig.OpenAsync();
            await _rig.Relay.ReplaceSocketAsync(instanceId);
            await ClosedAsync(RelayProtocol.CloseCodes.Replaced);
            await TimeUntilReconnectAsync();
        }

        _rig.WorkerLog.Errors.Should().ContainSingle().Which.Should().Contain("Another server may hold");
    }

    [Fact]
    public async Task AnApprovedReconnectMovesTheSocketToTheNewKey()
    {
        var instanceId = await _rig.ConnectAsync();
        var oldKey = _rig.Store.Current.Key!.Thumbprint;
        var oldPeer = await _rig.OpenAsync();

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);
        await oldPeer.Closed.Task.WaitAsync(Wait);
        oldPeer.ClosedByRelay.Should().Be(RelayProtocol.CloseCodes.Replaced);

        var newPeer = await _rig.OpenAsync();
        newPeer.InstanceId.Should().Be(instanceId);
        _rig.Store.Current.Key!.Thumbprint.Should().NotBe(oldKey);
        _rig.Store.Current.Problem.Should().BeNull("the close was for the old key's socket, not the key in use");
        _rig.Relay.Instances[instanceId].Should().Be(_rig.Store.Current.Key!.Thumbprint);
        _rig.WorkerLog.Errors.Should().BeEmpty("a key swap is not another server taking over");
    }

    [Fact]
    public async Task AReconnectOfAnInstanceTheRelayDroppedStoresTheNewId()
    {
        var oldId = await _rig.ConnectAsync();
        _rig.Relay.Instances.Remove(oldId);

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var newId = _rig.Store.Current.InstanceId;
        newId.Should().NotBe(oldId);
        _rig.Relay.Instances[newId!].Should().Be(_rig.Store.Current.Key!.Thumbprint);
        (await _rig.OpenAsync()).InstanceId.Should().Be(newId);
    }

    [Fact]
    public async Task AfterARelayRestartARefusedProofIsRetriedWithBackoffNotReadAsARefusedKey()
    {
        await _rig.ConnectAsync();
        await _rig.OpenAsync();
        var fetches = EntitlementFetches();

        await _rig.Relay.RestartAsync(clockAhead: TimeSpan.FromSeconds(20));
        await ClosedAsync(RelayProtocol.CloseCodes.Restarting);

        var waited = await TimeUntilReconnectAsync();

        waited.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(20)).And.BeLessThan(RelayWorker.RestartProofGrace);
        EntitlementFetches().Should().Be(fetches, "inside the grace a refused proof is the relay's fresh start");
        _rig.Store.Current.Problem.Should().BeNull();
    }

    [Fact]
    public async Task AFloodCloseReconnectsWithBackoff()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();

        await CloseAsync(peer, RelayProtocol.CloseCodes.PolicyViolation);

        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        (await TimeUntilReconnectAsync()).Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task ATokenFromARotatedSigningKeyIsAcceptedAfterOneKeySetFetch()
    {
        var instanceId = await _rig.ConnectAsync();
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(RelayProtocol.EntitlementRefresh);
        var keySetFetches = KeySetFetches();

        (await _rig.Entitlements.RefreshAsync(_rig.Store.Current, CancellationToken.None)).Outcome
            .Should().Be(RelayRefreshOutcome.Refreshed);
        KeySetFetches().Should().Be(keySetFetches + 1);

        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        var fromPrevious = _rig.Relay.MintWithPreviousKey(instanceId, _rig.Store.Current.Key!.Thumbprint);
        (await _rig.Entitlements.AcceptPushedAsync(_rig.Store.Current, fromPrevious, CancellationToken.None))
            .Should().NotBeNull("the key set holds the previous key beside the current one");
    }

    [Fact]
    public async Task TwoTokensFromTheSameNewSigningKeyAreBothAcceptedOnOneKeySetFetch()
    {
        var instanceId = await _rig.ConnectAsync();
        var key = _rig.Store.Current.Key!;
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(2));
        var keySetFetches = KeySetFetches();
        _rig.Relay.KeySetGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = _rig.Entitlements.AcceptAsync(_rig.Relay.MintFor(instanceId), instanceId, key, CancellationToken.None);
        var second = _rig.Entitlements.AcceptAsync(_rig.Relay.MintFor(instanceId), instanceId, key, CancellationToken.None);
        await Task.Delay(50);
        _rig.Relay.KeySetGate.SetResult();

        (await first.WaitAsync(Wait)).Should().NotBeNull();
        (await second.WaitAsync(Wait)).Should().NotBeNull("the second caller finds the key the first one fetched");
        KeySetFetches().Should().Be(keySetFetches + 1);
    }

    [Fact]
    public async Task OnlyTheProcessHoldingTheLeaseOpensTheSocket()
    {
        await _rig.ConnectAsync();
        _rig.Store.HeldElsewhere(_rig.Time.GetUtcNow() + RelayWorker.LeaseDuration);

        await _rig.Worker.TickAsync(CancellationToken.None);

        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        _rig.State.Snapshot().HeldHere.Should().BeFalse();

        _rig.Time.Advance(RelayWorker.LeaseDuration + TimeSpan.FromSeconds(1));
        await _rig.OpenAsync();
        _rig.State.Snapshot().HeldHere.Should().BeTrue();
    }

    [Fact]
    public async Task AfterTheLeaseCameBackTheRelayRowIsWrittenAgainSinceAnotherProcessMayHaveChangedIt()
    {
        var clientId = Guid.Parse(await _rig.ConnectAsync()).ToString("D");
        await _rig.OpenAsync();
        _rig.Store.HeldElsewhere(_rig.Time.GetUtcNow() + RelayWorker.LeaseDuration);
        await _rig.Worker.TickAsync(CancellationToken.None).WaitAsync(Wait);

        _rig.Time.Advance(RelayWorker.LeaseDuration + TimeSpan.FromSeconds(1));
        await _rig.OpenAsync();

        _rig.Providers.Verify(
            p => p.SaveNocturneRelayAsync(_rig.SignIn.Issuer, clientId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ALostLeaseEndsTheSocketWithACloseFrame()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();
        _rig.Store.HeldElsewhere(_rig.Time.GetUtcNow() + RelayWorker.LeaseDuration);

        // Without the close frame the stop waits on the fake clock, which nothing advances.
        await _rig.Worker.TickAsync(CancellationToken.None).WaitAsync(Wait);

        _rig.Worker.SessionTask.Should().BeNull();
        await peer.Closed.Task.WaitAsync(Wait);
        peer.ClosedByInstance.Should().Be(WebSocketCloseStatus.NormalClosure, "the relay sees this side let go, not a dropped connection");
    }

    [Fact]
    public async Task ALostLeaseBehindAHungSendWaitsOnlyForTheCloseThatCannotGoOut()
    {
        await _rig.ConnectAsync();
        await _rig.OpenAsync();
        _rig.Relay.HangSends = true;
        using var caller = new CancellationTokenSource();
        var sending = _rig.Chat.RequestAsync(
            RelayProtocol.Frames.Send, "alert-1", _ => { }, control: false, RelayDiscordSender.Deadline, caller.Token);
        _rig.Store.HeldElsewhere(_rig.Time.GetUtcNow() + RelayWorker.LeaseDuration);

        var tick = _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Worker.SessionTask.Should().BeNull("the tick runs to the close before it first waits");
        tick.IsCompleted.Should().BeFalse();
        _rig.Time.Advance(RelaySocketSession.CloseWithin);

        await tick.WaitAsync(Wait);
        _rig.WorkerLog.Warnings.Should().BeEmpty();
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ALeaseRenewalTheDatabaseFailsLeavesTheHeartbeatRunning()
    {
        await _rig.ConnectAsync();
        var peer = await _rig.OpenAsync();
        _rig.Store.FailLeaseRenewals(int.MaxValue);

        await FluentActions.Awaiting(() => _rig.Worker.TickAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        (await NextFrameAsync(peer)).Frame["type"]!.GetValue<string>().Should().Be("ping");
        (await NextFrameAsync(peer)).Frame["type"]!.GetValue<string>().Should().Be("ping");
        _rig.Worker.SessionTask!.IsCompleted.Should().BeFalse();
        peer.ClosedByRelay.Should().BeNull();
    }

    [Fact]
    public async Task AHandshakeTheRelayNeverAnswersTimesOutAndBacksOff()
    {
        await _rig.ConnectAsync();
        _rig.Relay.HangHandshake = true;

        var tick = _rig.Worker.TickAsync(CancellationToken.None);
        for (var waited = TimeSpan.Zero; waited < RelayWorker.ConnectTimeout && !tick.IsCompleted; waited += TimeSpan.FromSeconds(1))
        {
            await Task.Delay(5);
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
        }

        await tick.WaitAsync(Wait);
        _rig.Worker.SessionTask.Should().BeNull();
        _rig.WorkerLog.Warnings.Should().Contain(w => w.Contains("did not open within"));

        _rig.Relay.HangHandshake = false;
        (await TimeUntilReconnectAsync()).Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task AHandshakeForATokenTheRelayNoLongerVerifiesFetchesAFreshOneAndRetries()
    {
        await _rig.ConnectAsync();
        _rig.Relay.RotateSigningKey();
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(2));
        var fetches = EntitlementFetches();

        await _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        EntitlementFetches().Should().Be(fetches + 1);

        await _rig.OpenAsync();
    }

    [Fact]
    public async Task AFailedFetchAfterARefusedHandshakeDoesNotStopTheNextRefusalFetchingAgain()
    {
        await _rig.ConnectAsync();
        _rig.Relay.RotateSigningKey();
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(2));
        _rig.Relay.Refusals.Enqueue((HttpStatusCode.ServiceUnavailable, "unavailable", null));
        var fetches = EntitlementFetches();

        await _rig.Worker.TickAsync(CancellationToken.None);
        EntitlementFetches().Should().Be(fetches + 1);

        (await TimeUntilReconnectAsync()).Should().BeLessThan(RelayWorker.MaxBackoff);
        EntitlementFetches().Should().Be(fetches + 2);
    }

    [Fact]
    public async Task AHandshakeForAKeyTheRelayDroppedMarksTheKeyRefused()
    {
        var instanceId = await _rig.ConnectAsync();
        await _rig.Relay.RemoveInstanceAsync(instanceId);

        await _rig.Worker.TickAsync(CancellationToken.None);

        _rig.Store.Current.Problem.Should().Be(RelayProblem.KeyRefused);
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task AHandshakeTheRelayRateLimitsWaitsWithBackoff()
    {
        await _rig.ConnectAsync();
        _rig.Relay.HandshakeRefusals.Enqueue(HttpStatusCode.TooManyRequests);

        await _rig.Worker.TickAsync(CancellationToken.None);

        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        (await TimeUntilReconnectAsync()).Should().BeGreaterThan(TimeSpan.Zero);
        _rig.Store.Current.Problem.Should().BeNull();
    }

    [Fact]
    public async Task AnUnreachableRelayKeepsTheLastTokenUntilItExpiresThenClosesTheSocket()
    {
        // The clock jumps hours, past every heartbeat the relay would otherwise have seen.
        _rig.Relay.IdleTimeout = null;
        await _rig.ConnectAsync();
        await _rig.OpenAsync();
        _rig.Relay.Unreachable = true;

        _rig.Time.Advance(TimeSpan.FromHours(2));
        await _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Worker.SessionTask.Should().NotBeNull("a token six hours long is still in force");
        (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!.RelayDelivers.Should().BeTrue();

        _rig.Time.Advance(TimeSpan.FromHours(5));
        await _rig.Worker.TickAsync(CancellationToken.None).WaitAsync(Wait);
        _rig.Worker.SessionTask.Should().BeNull();
        var entitlement = (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!;
        entitlement.RelayDelivers.Should().BeFalse();
        entitlement.State.Should().NotBe(RelayEntitlementState.Ended);
    }

    [Fact]
    public async Task ARefreshTheRelayRateLimitsWaitsForItsRetryAfter()
    {
        // The clock jumps an hour, past every heartbeat the relay would otherwise have seen.
        _rig.Relay.IdleTimeout = null;
        await _rig.ConnectAsync();
        await _rig.OpenAsync();
        _rig.Time.Advance(RelayProtocol.EntitlementRefresh);
        _rig.Relay.Refusals.Enqueue((HttpStatusCode.TooManyRequests, RelayProtocol.Errors.RateLimited, TimeSpan.FromMinutes(20)));
        var fetches = EntitlementFetches();

        await _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Time.Advance(TimeSpan.FromMinutes(10));
        await _rig.Worker.TickAsync(CancellationToken.None);
        EntitlementFetches().Should().Be(fetches + 1);

        _rig.Time.Advance(TimeSpan.FromMinutes(11));
        await _rig.Worker.TickAsync(CancellationToken.None);
        EntitlementFetches().Should().Be(fetches + 2);
    }

    [Fact]
    public async Task DisconnectingClosesTheSocket()
    {
        await _rig.ConnectAsync();
        await _rig.OpenAsync();

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.Confirmed);
        await _rig.Worker.TickAsync(CancellationToken.None);

        _rig.Worker.SessionTask.Should().BeNull();
        _rig.State.Snapshot().Connected.Should().BeFalse();
        _rig.Relay.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task AKeyTheKeyRingCannotReadStopsTheSocketAndIsLoggedOnce()
    {
        await _rig.ConnectAsync();
        await _rig.OpenAsync();
        _rig.Store.LoseKeyRing();

        for (var i = 0; i < 3; i++)
        {
            await _rig.Worker.TickAsync(CancellationToken.None);
            _rig.Time.Advance(RelayWorker.TickInterval);
        }

        _rig.Worker.SessionTask.Should().BeNull();
        _rig.Relay.Sockets.Reader.TryRead(out _).Should().BeFalse();
        _rig.WorkerLog.Warnings.Should().ContainSingle(w => w.Contains("cannot read this server's relay key"));
        _rig.WorkerLog.Errors.Should().BeEmpty();
    }

    /// <summary>
    /// How far <see cref="NextFrameAsync"/> can misread the time between two frames: the clock may
    /// advance while either one is still on its way through the socket.
    /// </summary>
    private static readonly TimeSpan FrameLag = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Advances the clock a second at a time until the instance sends a frame, and returns it with
    /// how far the clock moved, give or take <see cref="FrameLag"/>.
    /// </summary>
    private async Task<(JsonObject Frame, TimeSpan After)> NextFrameAsync(RelaySocketPeer peer)
    {
        var receive = peer.ReceiveAsync(TimeSpan.FromMinutes(1));
        var after = TimeSpan.Zero;
        while (!receive.IsCompleted)
        {
            after.Should().BeLessThan(TimeSpan.FromSeconds(61), "the instance sends a ping at least every minute");
            await Task.WhenAny(receive, Task.Delay(20));
            if (receive.IsCompleted)
                break;
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
            after += TimeSpan.FromSeconds(1);
        }

        return (await receive, after);
    }

    /// <summary>Waits for the next ping and the relay's pong, so every frame the relay sent before it has been read.</summary>
    private async Task HeartbeatAsync(RelaySocketPeer peer)
    {
        var before = _rig.State.Snapshot().LastHeartbeatAt;
        await NextFrameAsync(peer);
        await RelayRig.Until(() => _rig.State.Snapshot().LastHeartbeatAt != before);
    }

    private int EntitlementFetches() =>
        _rig.Relay.Requests.Count(r => r.Method == "GET" && r.Path == RelayProtocol.EntitlementPath);

    private int KeySetFetches() => _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.JwksPath);

    /// <summary>Closes the socket from the relay with <paramref name="code"/> and lets the worker act on it.</summary>
    private async Task CloseAsync(RelaySocketPeer peer, int code)
    {
        await peer.CloseAsync(code);
        await ClosedAsync(code);
    }

    /// <summary>Waits for the session to end with <paramref name="code"/> and lets the worker act on it.</summary>
    private async Task ClosedAsync(int code)
    {
        (await _rig.Worker.SessionTask!.WaitAsync(Wait)).Should().Be(code);
        await _rig.Worker.TickAsync(CancellationToken.None);
    }

    /// <summary>
    /// Lapses the plan as the relay does once grace runs out unpaid: an ended token with
    /// <c>grace_until</c> just passed, pushed down the socket, then the 4403.
    /// </summary>
    private async Task LapseAsync(string instanceId)
    {
        // Later than the token the socket opened with, as a lapse always is: a token issued in the
        // second of the close is fetched again until one is issued later.
        _rig.Time.Advance(TimeSpan.FromSeconds(5));
        var now = _rig.Time.GetUtcNow();
        _rig.Relay.Plans[instanceId] = new FakeRelay.TokenShape(
            RelayEntitlementState.Ended, PaidThrough: now.AddDays(-14), GraceUntil: now);
        await _rig.Relay.PushPlanAsync(instanceId);
        await ClosedAsync(RelayProtocol.CloseCodes.EntitlementEnded);
    }

    /// <summary>A "Check now" whose plan is not expected to run, so it does not wait for a socket no tick opens.</summary>
    private Task<RelayPlanCheckOutcome> CheckNowAsync() => _rig.PlanCheck.CheckAsync(CancellationToken.None).WaitAsync(Wait);

    /// <summary>Ticks the worker every <paramref name="step"/> for <paramref name="span"/>.</summary>
    private async Task TickEveryAsync(TimeSpan step, TimeSpan span)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += step)
        {
            _rig.Time.Advance(step);
            await _rig.Worker.TickAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Ticks the worker every <paramref name="step"/> for <paramref name="span"/> with the socket open,
    /// reading the relay's pong to each heartbeat before the clock moves on, as a live relay's arrives
    /// well within the heartbeat. A clock that ran ahead of the pongs would have the worker close the
    /// socket for heartbeats the relay never answered. Each step is at least the heartbeat, so each
    /// sends one.
    /// </summary>
    private async Task TickEveryWithTheSocketOpenAsync(TimeSpan step, TimeSpan span)
    {
        step.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(FakeRelay.HeartbeatSeconds));
        for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += step)
        {
            _rig.Time.Advance(step);
            var now = _rig.Time.GetUtcNow();
            await Eventually.UntilAsync(
                $"the relay's pong to the heartbeat at {now:O}",
                () => _rig.State.Snapshot().LastHeartbeatAt == now,
                lastSeen: () => string.Join(" | ", _rig.WorkerLog.Described));
            await _rig.Worker.TickAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Ticks the worker every <paramref name="step"/> until it opens the socket, as its loop does, and
    /// returns how long that took.
    /// </summary>
    private async Task<TimeSpan> TimeUntilOpenAsync(TimeSpan step, TimeSpan limit)
    {
        for (var waited = TimeSpan.Zero; waited <= limit; waited += step)
        {
            if (_rig.Worker.SessionTask is not null)
            {
                await _rig.Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Wait);
                return waited;
            }

            _rig.Time.Advance(step);
            await _rig.Worker.TickAsync(CancellationToken.None);
        }

        throw new TimeoutException("The worker did not open the socket.");
    }

    /// <summary>Advances the clock a quarter second at a time until the worker opens a socket again.</summary>
    private async Task<TimeSpan> TimeUntilReconnectAsync()
    {
        var waited = TimeSpan.Zero;
        while (waited <= RelayWorker.RestartProofGrace)
        {
            if (_rig.Relay.Sockets.Reader.TryPeek(out _))
                return waited;
            var step = TimeSpan.FromMilliseconds(250);
            _rig.Time.Advance(step);
            waited += step;
            await _rig.Worker.TickAsync(CancellationToken.None);
            await Task.Yield();
            if (_rig.Worker.SessionTask is not null)
            {
                await _rig.Relay.Sockets.Reader.WaitToReadAsync().AsTask().WaitAsync(Wait);
                return waited;
            }
        }

        throw new TimeoutException("The worker did not reconnect.");
    }

    private async Task StopAsync()
    {
        if (_rig.Worker.SessionTask is not { } session)
            return;
        foreach (var peer in _rig.Relay.OpenSockets)
            await peer.CloseAsync(1000);
        await session.WaitAsync(Wait).ContinueWith(_ => { }, TaskScheduler.Default);
    }
}
