using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// A session that ended, from this side while its receive still waits or by its socket closing, takes no
/// more frames, and every frame on it goes to the next socket.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayFailedSendTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AskedHeartbeat = TimeSpan.FromSeconds(8);

    /// <summary>How long before a ping a frame is sent whose own wait must outlast that ping's.</summary>
    private static readonly TimeSpan JustBefore = TimeSpan.FromSeconds(1);

    private readonly TimerObservingClock _time = new(RelayRig.Start);
    private readonly RelayConnectionState _state;
    private readonly RelayChat _chat;
    private readonly ListLogger _log = new();
    private readonly List<(HeldSocket Socket, Task<int?> Running)> _opened = [];

    public RelayFailedSendTests()
    {
        _state = new RelayConnectionState(_time);
        _chat = new RelayChat(_state, _time, NullLogger<RelayChat>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (socket, _) in _opened)
            socket.EndReceive();
        await Task.WhenAll(_opened.Select(o => o.Running)).WaitAsync(Wait);
    }

    [Fact]
    public async Task AFailedSendIsAttemptedOnceOnItsSocketAndGoesAgainOnTheNext()
    {
        var failing = Open();
        failing.FailSends = true;

        var request = RequestAsync("alert-1");
        var next = Open();
        (await next.NextSentIdAsync()).Should().Be("alert-1");
        next.Answer("alert-1");

        (await request.WaitAsync(Wait)).Ok.Should().BeTrue();
        failing.Attempts.Should().Be(1);
        await failing.Aborted.WaitAsync(Wait);
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("frame could not be sent");
    }

    [Fact]
    public async Task AFrameWaitingForItsAnswerGoesAgainOnTheNextSocketWhenAnotherFrameFailsToSend()
    {
        var failing = Open();
        var waiting = RequestAsync("alert-1");
        (await failing.NextSentIdAsync()).Should().Be("alert-1");

        failing.FailSends = true;
        var failed = RequestAsync("alert-2");
        var next = Open();
        string[] again = [await next.NextSentIdAsync(), await next.NextSentIdAsync()];
        next.Answer("alert-1");
        next.Answer("alert-2");

        again.Should().BeEquivalentTo("alert-1", "alert-2");
        (await waiting.WaitAsync(Wait)).Ok.Should().BeTrue();
        (await failed.WaitAsync(Wait)).Ok.Should().BeTrue();
        failing.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task ASocketThatClosedTakesNoMoreFramesAndItsWaitingFrameGoesAgainOnTheNext()
    {
        var closed = Open();
        var waiting = RequestAsync("alert-1");
        closed.EndReceive();
        await _opened[0].Running.WaitAsync(Wait);

        var later = RequestAsync("alert-2");
        closed.Attempts.Should().Be(1);

        var next = Open();
        string[] sent = [await next.NextSentIdAsync(), await next.NextSentIdAsync()];
        next.Answer("alert-1");
        next.Answer("alert-2");

        sent.Should().BeEquivalentTo("alert-1", "alert-2");
        (await waiting.WaitAsync(Wait)).Ok.Should().BeTrue();
        (await later.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task ASessionWhoseSendFailedRefusesTheNextFrameWithoutSendingIt()
    {
        var socket = new HeldSocket { FailSends = true };
        var session = Session(socket, chat: null);

        await SendOn(session, "alert-1").Should().ThrowAsync<RelaySessionEndedException>();
        await SendOn(session, "alert-2").Should().ThrowAsync<RelaySessionEndedException>();

        socket.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task AHeartbeatThatFailsToSendEndsTheSessionAndItsWaitingFrameGoesAgainOnTheNext()
    {
        var failing = Open();
        var waiting = RequestAsync("alert-1");
        (await failing.NextSentIdAsync()).Should().Be("alert-1");

        failing.FailSends = true;
        _time.Advance(RelayProtocol.DefaultHeartbeat);
        var next = Open();
        (await next.NextSentIdAsync()).Should().Be("alert-1");
        next.Answer("alert-1");

        (await waiting.WaitAsync(Wait)).Ok.Should().BeTrue();
        await failing.Aborted.WaitAsync(Wait);
    }

    [Fact]
    public async Task AFrameQueuedBehindAFailingSendIsNotTriedOnThatSocket()
    {
        var failing = Open();
        failing.HoldSends();
        failing.FailSends = true;
        var first = RequestAsync("alert-1");
        var queued = RequestAsync("alert-2");
        failing.Attempts.Should().Be(1);

        failing.ReleaseSends();
        var next = Open();
        string[] again = [await next.NextSentIdAsync(), await next.NextSentIdAsync()];
        next.Answer("alert-1");
        next.Answer("alert-2");

        again.Should().BeEquivalentTo("alert-1", "alert-2");
        (await first.WaitAsync(Wait)).Ok.Should().BeTrue();
        (await queued.WaitAsync(Wait)).Ok.Should().BeTrue();
        failing.Attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeartbeatThatFailsBesideTheRelaysCloseKeepsItsCode(bool cancelsReceives)
    {
        var socket = Open(new HeldSocket { CancelsReceives = cancelsReceives });
        socket.ReceiveClose(RelayProtocol.CloseCodes.Restarting);
        await socket.CloseRead.WaitAsync(Wait);
        socket.FailSends = true;

        _time.Advance(RelayProtocol.DefaultHeartbeat);
        await socket.Aborted.WaitAsync(Wait);
        socket.EndReceive();

        (await _opened[0].Running.WaitAsync(Wait)).Should().Be(RelayProtocol.CloseCodes.Restarting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APingThatHangsEndsTheSessionAfterAHeartbeatAndItsWaitingFrameGoesAgainOnTheNext(bool ignoresToken)
    {
        var hung = await OpenGreetedAsync(ignoresToken);
        var waiting = RequestAsync("alert-1");
        (await hung.NextSentIdAsync()).Should().Be("alert-1");
        hung.HoldSends();
        await BeatAsync(then: AskedHeartbeat);
        hung.State.Should().Be(WebSocketState.Open);

        _time.Advance(AskedHeartbeat);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("heartbeat could not be sent");
        var next = Open();
        await AnswerNextAsync(next, waiting, "alert-1");
        hung.Attempts.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APingBehindAnotherFramesHungSendEndsTheSessionAndThatFrameGoesAgainOnTheNext(bool ignoresToken)
    {
        var hung = await OpenGreetedAsync(ignoresToken);
        hung.HoldSends();
        var first = RequestAsync("alert-1");

        await BeatAsync(then: AskedHeartbeat);
        hung.State.Should().Be(WebSocketState.Open);
        _time.Advance(AskedHeartbeat);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("heartbeat could not be sent");
        var next = Open();
        await AnswerNextAsync(next, first, "alert-1");
        hung.Attempts.Should().Be(1, "the ping never had its turn");
    }

    /// <summary>
    /// The pong to the ping before the frame arrives after the frame, and must not pass for the relay
    /// having read the frame.
    /// </summary>
    [Theory]
    [InlineData(20, true, true)]
    [InlineData(20, true, false)]
    [InlineData(20, false, true)]
    [InlineData(20, false, false)]
    [InlineData(30, true, true)]
    [InlineData(30, true, false)]
    [InlineData(30, false, true)]
    [InlineData(30, false, false)]
    public async Task AFrameOnADeadSocketGoesAgainOnTheNextWhereverInTheHeartbeatItWasSent(
        int heartbeatSeconds, bool justAfterAPing, bool pingsHang)
    {
        var heartbeat = TimeSpan.FromSeconds(heartbeatSeconds);
        var dead = await OpenGreetedAsync(heartbeat: heartbeat);
        await BeatAsync(then: heartbeat);
        (await dead.NextSentIdAsync()).Should().Be("1");
        var untilPing = justAfterAPing ? heartbeat : TimeSpan.FromSeconds(1);
        _time.Advance(heartbeat - untilPing);

        var waiting = RequestAsync("alert-1");
        (await dead.NextSentIdAsync()).Should().Be("alert-1");
        await PongAsync(dead, 1);
        if (pingsHang)
            dead.HoldSends();
        await RelayRig.UntilWaitingAsync(_time, heartbeat, () => _time.Advance(untilPing));
        dead.State.Should().Be(WebSocketState.Open);
        var answerLeft = RelaySocketSession.AnswerWithin - untilPing;
        var endsAtThePing = pingsHang && heartbeat < answerLeft;
        _time.Advance(endsAtThePing ? heartbeat : answerLeft);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        await AnswerNextAsync(Open(), waiting, "alert-1");
        _log.Warnings.Should().ContainSingle().Which.Should().Contain(
            endsAtThePing ? "heartbeat could not be sent" : "neither a frame nor a later heartbeat");
    }

    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    public async Task AFrameTheRelayReadButDidNotAnswerTimesOutOnceAndLeavesTheSessionOpen(int heartbeatSeconds)
    {
        var heartbeat = TimeSpan.FromSeconds(heartbeatSeconds);
        var alive = await OpenGreetedAsync(heartbeat: heartbeat);
        await BeatAsync(then: heartbeat);
        (await alive.NextSentIdAsync()).Should().Be("1");
        var unanswered = RequestAsync("alert-1");
        (await alive.NextSentIdAsync()).Should().Be("alert-1");
        await RelayRig.UntilWaitingAsync(_time, heartbeat, () => _time.Advance(heartbeat));
        (await alive.NextSentIdAsync()).Should().Be("2");
        await PongAsync(alive, 2);

        _time.Advance(RelaySocketSession.AnswerWithin - heartbeat - TimeSpan.FromSeconds(1));
        unanswered.IsCompleted.Should().BeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));

        (await unanswered.WaitAsync(Wait)).Error.Should().Be(RelayProtocol.ChatErrors.Timeout);
        await AnswerNextAsync(alive, RequestAsync("alert-2"), "alert-2");
        alive.Attempts.Should().Be(4, "the unanswered frame was not sent again");
        _log.Warnings.Should().BeEmpty();
    }

    /// <summary>The frame behind never goes out, so the pong to the ping before it must not pass for it either.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFrameStuckBehindAnotherOnADeadSocketGoesAgainOnTheNextToo(bool ignoresToken)
    {
        var dead = await OpenGreetedAsync(ignoresToken, RelayProtocol.DefaultHeartbeat);
        await BeatAsync();
        (await dead.NextSentIdAsync()).Should().Be("1");
        dead.HoldSends();
        var stuck = RequestAsync("alert-1");
        var behind = RequestAsync("alert-2");
        await PongAsync(dead, 1);

        await BeatAsync();
        _time.Advance(RelaySocketSession.AnswerWithin - RelayProtocol.DefaultHeartbeat);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        var next = Open();
        string[] again = [await next.NextSentIdAsync(), await next.NextSentIdAsync()];
        next.Answer("alert-1");
        next.Answer("alert-2");
        again.Should().BeEquivalentTo("alert-1", "alert-2");
        (await stuck.WaitAsync(Wait)).Ok.Should().BeTrue();
        (await behind.WaitAsync(Wait)).Ok.Should().BeTrue();
        dead.Attempts.Should().Be(2);
        _log.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task TwoFramesThatFindTheSocketDeadTogetherLogItOnce()
    {
        var context = new HeldContext();
        var closing = 0;
        var chat = new Mock<IRelayChatSink>();
        chat.Setup(c => c.Closed(It.IsAny<RelaySocketSession>())).Callback(() =>
        {
            if (Interlocked.Increment(ref closing) > 1)
                return;
            var held = context.NextAsync().GetAwaiter().GetResult();
            context.Release();
            held();
        });
        var session = Session(new HeldSocket(), chat.Object);
        var first = context.Start(SendOn(session, "alert-1"));
        _time.Advance(JustBefore);
        var second = SendOn(session, "alert-2")();

        _time.Advance(RelaySocketSession.AnswerWithin - JustBefore);
        _time.Advance(JustBefore);

        await FluentActions.Awaiting(() => first).Should().ThrowAsync<RelaySessionEndedException>();
        await FluentActions.Awaiting(() => second).Should().ThrowAsync<RelaySessionEndedException>();
        closing.Should().Be(2, "the first frame found the socket dead while the second was ending the session");
        _log.Warnings.Should().ContainSingle();
    }

    /// <summary>The ping ahead of the frame in the queue goes out after the frame joined it, and its pong says nothing of the frame.</summary>
    [Fact]
    public async Task AFrameThatNeverHadItsTurnGoesAgainOnTheNextThoughAPingAheadOfItWasAnswered()
    {
        var dead = Open(new HeldSocket { CancelsReceives = true, HangsFromAttempt = 3 });
        dead.HoldSends();
        var ahead = RequestAsync("alert-1");
        await BeatAsync();
        var hung = RequestAsync("alert-2");
        var behind = RequestAsync("alert-3");
        await RelayRig.UntilWaitingAsync(_time, RelayProtocol.DefaultHeartbeat, dead.ReleaseSends);
        await AnswerNextAsync(dead, ahead, "alert-1");
        (await dead.NextSentIdAsync()).Should().Be("1");
        await PongAsync(dead, 1);

        await BeatAsync();
        _time.Advance(RelaySocketSession.AnswerWithin - RelayProtocol.DefaultHeartbeat);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        var next = Open();
        string[] again = [await next.NextSentIdAsync(), await next.NextSentIdAsync()];
        next.Answer("alert-2");
        next.Answer("alert-3");
        again.Should().BeEquivalentTo("alert-2", "alert-3");
        (await hung.WaitAsync(Wait)).Ok.Should().BeTrue();
        (await behind.WaitAsync(Wait)).Ok.Should().BeTrue();
        dead.Attempts.Should().Be(3);
    }

    [Theory]
    [InlineData(RelayProtocol.Frames.LinkAdd)]
    [InlineData(RelayProtocol.Frames.LinkRemove)]
    public async Task ALinkFrameWithNoAnswerTimesOutAndLeavesTheSessionOpen(string type)
    {
        var silent = Open();
        var link = RequestAsync("link-1", control: true, type: type);
        (await silent.NextSentIdAsync()).Should().Be("link-1");

        _time.Advance(RelaySocketSession.AnswerWithin);

        (await link.WaitAsync(Wait)).Error.Should().Be(RelayProtocol.ChatErrors.Timeout);
        silent.State.Should().Be(WebSocketState.Open);
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task AFrameWhoseOwnDeadlineIsShortTimesOutAndLeavesTheSessionOpen()
    {
        var quiet = Open();
        var deadline = TimeSpan.FromSeconds(5);
        var request = RequestAsync("alert-1", deadline: deadline);
        (await quiet.NextSentIdAsync()).Should().Be("alert-1");

        _time.Advance(deadline);

        (await request.WaitAsync(Wait)).Error.Should().Be(RelayProtocol.ChatErrors.Timeout);
        await AnswerNextAsync(quiet, RequestAsync("alert-2"), "alert-2");
    }

    [Fact]
    public async Task AFrameWithNoTimeLeftToGoAgainStillEndsTheDeadSession()
    {
        var dead = Open(new HeldSocket { CancelsReceives = true });
        var request = RequestAsync("alert-1", deadline: RelaySocketSession.AnswerWithin);
        (await dead.NextSentIdAsync()).Should().Be("alert-1");

        _time.Advance(RelaySocketSession.AnswerWithin);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        (await request.WaitAsync(Wait)).Error.Should().Be(RelayProtocol.ChatErrors.NotConnected);
    }

    [Fact]
    public async Task AFrameUnansweredAfterThisSideStartedToCloseEndsTheSessionWithoutAWarning()
    {
        var socket = new HeldSocket { CancelsReceives = true };
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        var sending = SendOn(session, "alert-1")();
        await session.CloseAsync().WaitAsync(Wait);

        _time.Advance(RelaySocketSession.AnswerWithin);

        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<RelaySessionEndedException>();
        (await running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task AHeartbeatThatFailsUnexpectedlyEndsTheSessionAndItsWaitingFrameGoesAgainOnTheNext()
    {
        var failing = Open(new HeldSocket { CancelsReceives = true });
        var waiting = RequestAsync("alert-1");
        (await failing.NextSentIdAsync()).Should().Be("alert-1");

        failing.SendFailure = new InvalidOperationException("not a transport's");
        _time.Advance(RelayProtocol.DefaultHeartbeat);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
        failing.State.Should().Be(WebSocketState.Aborted);
        await AnswerNextAsync(Open(), waiting, "alert-1");
        _log.Messages.Should().ContainSingle();
        _log.Errors.Should().ContainSingle().Which.Should().Contain("heartbeat failed");
    }

    [Fact]
    public async Task AHeartbeatThatFailsUnexpectedlyAfterThisSideStartedToCloseEndsTheSessionWithoutAnError()
    {
        var socket = new HeldSocket { CancelsReceives = true };
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        await session.CloseAsync().WaitAsync(Wait);

        socket.SendFailure = new InvalidOperationException("not a transport's");
        _time.Advance(RelayProtocol.DefaultHeartbeat);

        (await running.WaitAsync(Wait)).Should().BeNull();
        _log.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task AFrameWhoseBudgetDelayEndsWhileTheSessionIsEndingIsNotSent()
    {
        var socket = new HeldSocket();
        var session = Session(socket, chat: null, WhileEnding(() => _time.Advance(TimeSpan.FromSeconds(1))));
        var sending = Enumerable.Range(0, RelayProtocol.ControlBudget.Burst + 1)
            .Select(i => SendOn(session, $"link-{i}", control: true)())
            .ToList();
        socket.Attempts.Should().Be(RelayProtocol.ControlBudget.Burst);

        await EndWhileEndingAsync(socket, session);

        foreach (var sent in sending)
            await FluentActions.Awaiting(() => sent).Should().ThrowAsync<RelaySessionEndedException>();
        socket.Attempts.Should().Be(RelayProtocol.ControlBudget.Burst);
    }

    [Fact]
    public async Task ACloseWhoseTurnComesWhileTheSessionIsEndingDoesNotGoOut()
    {
        Action? resume = null;
        var wentOut = false;
        var socket = new HeldSocket();
        var session = Session(socket, chat: null, WhileEnding(() =>
        {
            resume!();
            wentOut = socket.CloseStarted.IsCompleted;
        }));
        (var closing, resume) = await CloseGivenItsTurnAsync(socket, session);

        await EndWhileEndingAsync(socket, session);

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        wentOut.Should().BeFalse();
    }

    /// <summary>
    /// An entitlement call that has <paramref name="act"/> run as the session ends, before the tokens of the
    /// frames and closes that began before the session ran are cancelled: a token's callbacks run last
    /// registered first.
    /// </summary>
    private static Func<string, CancellationToken, Task> WhileEnding(Action act) =>
        (_, ct) =>
        {
            ct.Register(act);
            return Task.CompletedTask;
        };

    /// <summary>Runs the session until it has made its entitlement call, then ends it.</summary>
    private static async Task EndWhileEndingAsync(HeldSocket socket, RelaySocketSession session)
    {
        var running = session.RunAsync(CancellationToken.None);
        socket.Receive($$"""{"type":"{{RelayProtocol.Frames.Entitlement}}","entitlement":"token"}""");
        socket.EndReceive();
        await running.WaitAsync(Wait);
    }

    [Fact]
    public async Task APingGivenTheSendLockWhileTheSessionIsEndingIsNotSent()
    {
        var context = new HeldContext();
        var socket = new HeldSocket
        {
            CancelsReceives = true,
            FirstSendCancelled = () =>
            {
                context.NextAsync().GetAwaiter().GetResult()();
                context.Release();
            },
        };
        var session = Session(socket, chat: null);
        var running = context.Start(() => session.RunAsync(CancellationToken.None));
        socket.HoldSends();
        _time.Advance(RelayProtocol.DefaultHeartbeat - JustBefore);
        var sending = SendOn(session, "alert-1")();
        _time.Advance(JustBefore);
        var ping = await context.NextAsync();
        ping();
        _time.Advance(RelayProtocol.DefaultHeartbeat);
        var giveUp = await context.NextAsync();
        giveUp();

        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<RelaySessionEndedException>();
        (await running.WaitAsync(Wait)).Should().BeNull();
        socket.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task AFrameWhoseSendIgnoresItsTokenFailsAsTheSessionEnds()
    {
        var socket = new HeldSocket { CancelsReceives = true, IgnoresSendToken = true };
        var (running, sending) = await HangUntilTheHeartbeatEndsTheSessionAsync(socket, SendAlert);
        await socket.Aborted.WaitAsync(Wait);

        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<RelaySessionEndedException>();
        (await running.WaitAsync(Wait)).Should().BeNull();
    }

    private static Task SendAlert(RelaySocketSession session) => SendOn(session, "alert-1")();

    /// <summary>
    /// Runs a session on <paramref name="socket"/> with its sends held from <paramref name="send"/> on, up
    /// to the time its first ping has to go out.
    /// </summary>
    private async Task<(Task<int?> Running, Task Sending)> HangUntilTheHeartbeatEndsTheSessionAsync(
        HeldSocket socket, Func<RelaySocketSession, Task> send)
    {
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        socket.HoldSends();
        _time.Advance(RelayProtocol.DefaultHeartbeat - JustBefore);
        var sending = send(session);
        await RelayRig.UntilWaitingAsync(_time, RelayProtocol.DefaultHeartbeat, () => _time.Advance(JustBefore));
        _time.Advance(RelayProtocol.DefaultHeartbeat);
        return (running, sending);
    }

    [Fact]
    public async Task ACallerThatCancelsASendTheSocketDoesNotGiveUpIsNotHeld()
    {
        var socket = new HeldSocket { IgnoresSendToken = true };
        socket.HoldSends();
        using var caller = new CancellationTokenSource();
        var sending = SendOn(Session(socket, chat: null), "alert-1", caller.Token)();

        await caller.CancelAsync();

        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
        socket.ReleaseSends();
    }

    [Fact]
    public async Task ASlowPingThatGoesOutInsideTheHeartbeatKeepsTheSession()
    {
        var slow = Open();
        slow.HoldSends();
        await BeatAsync();

        _time.Advance(RelayProtocol.DefaultHeartbeat - TimeSpan.FromSeconds(1));
        await RelayRig.UntilWaitingAsync(_time, RelayProtocol.DefaultHeartbeat, slow.ReleaseSends);

        (await slow.NextSentIdAsync()).Should().Be("1");
        slow.Receive($$"""{"type":"{{RelayProtocol.Frames.Pong}}","id":"1"}""");
        await BeatAsync();
        (await slow.NextSentIdAsync()).Should().Be("2");
        slow.State.Should().Be(WebSocketState.Open);
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingDuringAHungPingEndsTheSessionWithoutAWarning(bool ignoresToken)
    {
        var socket = new HeldSocket
        {
            CancelsReceives = true,
            IgnoresSendToken = ignoresToken,
            CancelledSend = new WebSocketException(WebSocketError.ConnectionClosedPrematurely),
        };
        using var stop = new CancellationTokenSource();
        var running = Session(socket, chat: null).RunAsync(stop.Token);
        socket.HoldSends();
        await BeatAsync();

        await stop.CancelAsync();

        (await running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().BeEmpty();
    }

    /// <summary>The send ends the session here, before the receive that still waits can.</summary>
    [Fact]
    public async Task APingWhoseStopAbortsTheSocketEndsTheSessionWithoutAWarning()
    {
        var socket = new HeldSocket
        {
            CancelledSend = new WebSocketException(WebSocketError.ConnectionClosedPrematurely),
        };
        using var stop = new CancellationTokenSource();
        var session = Session(socket, chat: null);
        var running = session.RunAsync(stop.Token);
        socket.HoldSends();
        await BeatAsync();

        await stop.CancelAsync();
        await SendOn(session, "alert-1").Should().ThrowAsync<RelaySessionEndedException>();
        socket.EndReceive();

        (await running.WaitAsync(Wait)).Should().BeNull();
        socket.Attempts.Should().Be(1);
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Left.Ping)]
    [InlineData(Left.Frame)]
    [InlineData(Left.Close)]
    public async Task ASendThatFaultsAfterTheSessionLeftItIsObserved(Left left)
    {
        var marker = $"late fault {Guid.NewGuid()}";
        var control = $"control {Guid.NewGuid()}";
        var unobserved = new ConcurrentBag<string>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var inner in e.Exception.InnerExceptions.Where(inner => inner.Message == marker || inner.Message == control))
                unobserved.Add(inner.Message);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            // On the pool, with no synchronisation context, so that the fault has run through the session when this returns.
            await Task.Run(() =>
                left == Left.Close ? LeaveAHungCloseThatFaultsAsync(marker) : LeaveAHungSendThatFaultsAsync(left == Left.Ping, marker));
            LeaveUnobserved(control);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        unobserved.Should().Equal([control], "a fault that nobody observes is seen, and this one was not left so");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveUnobserved(string message) => _ = Task.FromException(new InvalidOperationException(message));

    /// <summary>What the session stopped waiting on before it ended.</summary>
    public enum Left
    {
        Ping,
        Frame,
        Close,
    }

    private async Task LeaveAHungCloseThatFaultsAsync(string marker)
    {
        var socket = new HeldSocket { HoldCloses = true, IgnoresCloseToken = true };
        var closing = Session(socket, chat: null).CloseAsync();
        _time.Advance(RelaySocketSession.CloseWithin);
        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();

        socket.FailHeldCloses(new InvalidOperationException(marker));
    }

    private async Task LeaveAHungSendThatFaultsAsync(bool ping, string marker)
    {
        var socket = new HeldSocket { CancelsReceives = true, IgnoresSendToken = true };
        var (running, sending) = await HangUntilTheHeartbeatEndsTheSessionAsync(
            socket, ping ? _ => Task.CompletedTask : SendAlert);
        await socket.Aborted.WaitAsync(Wait);
        await running.WaitAsync(Wait);
        if (!ping)
            await FluentActions.Awaiting(() => sending).Should().ThrowAsync<RelaySessionEndedException>();

        socket.FailHeldSends(new InvalidOperationException(marker));
    }

    [Fact]
    public async Task APingThatRunsOutOfTimeAfterThisSideStartedToCloseEndsTheSessionWithoutAWarning()
    {
        var socket = new HeldSocket { CancelsReceives = true, IgnoresSendToken = true };
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        socket.HoldSends();
        await BeatAsync();

        var closing = session.CloseAsync();
        _time.Advance(RelayProtocol.DefaultHeartbeat);

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        (await running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task PongsMissingAfterThisSideStartedToCloseEndTheSessionWithoutAWarning()
    {
        var socket = new HeldSocket { CancelsReceives = true };
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        for (var ping = 1; ping <= RelayProtocol.MissedPongs; ping++)
            await BeatAsync();

        await session.CloseAsync().WaitAsync(Wait);
        _time.Advance(RelayProtocol.DefaultHeartbeat);

        await socket.Aborted.WaitAsync(Wait);
        (await running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task AFrameThatFailsAfterThisSideStartedToCloseEndsTheSessionWithoutAWarning()
    {
        var socket = new HeldSocket { CancelsReceives = true };
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        socket.HoldSends();
        var sending = SendOn(session, "alert-1")();

        var closing = session.CloseAsync();
        socket.FailSends = true;
        socket.ReleaseSends();

        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<RelaySessionEndedException>();
        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        (await running.WaitAsync(Wait)).Should().BeNull();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task ACloseBehindAHungSendGivesUpAtItsLimitAndDoesNotGoOutLater()
    {
        var socket = new HeldSocket { IgnoresSendToken = true };
        var session = Session(socket, chat: null);
        socket.HoldSends();
        using var caller = new CancellationTokenSource();
        var sending = SendOn(session, "alert-1", caller.Token)();

        var closing = session.CloseAsync();
        _time.Advance(RelaySocketSession.CloseWithin - TimeSpan.FromSeconds(1));
        closing.IsCompleted.Should().BeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        socket.ReleaseSends();
        await socket.NextSentIdAsync();
        var after = SendOn(session, "alert-2", caller.Token)();
        (await socket.NextSentIdAsync()).Should().Be("alert-2", "the close gave its turn up");
        socket.CloseStarted.IsCompleted.Should().BeFalse();
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => Task.WhenAll(sending, after)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ACloseThatWaitsItsTurnEndsWithTheSession()
    {
        var socket = new HeldSocket { IgnoresSendToken = true };
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        socket.HoldSends();
        var sending = SendOn(session, "alert-1")();
        var closing = session.CloseAsync();

        socket.EndReceive();

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<RelaySessionEndedException>();
        await running.WaitAsync(Wait);
        _time.GetUtcNow().Should().Be(RelayRig.Start, "the limit did not run");
    }

    [Fact]
    public async Task ACloseWhoseTurnComesAsItsLimitEndsDoesNotGoOut()
    {
        var socket = new HeldSocket();
        var session = Session(socket, chat: null);
        var (closing, resume) = await CloseGivenItsTurnAsync(socket, session);

        _time.Advance(RelaySocketSession.CloseWithin);
        resume();

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        socket.CloseStarted.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task ACloseWhoseTurnComesAsTheSessionEndsSaysItDidNotGoOut()
    {
        var socket = new HeldSocket();
        var session = Session(socket, chat: null);
        var running = session.RunAsync(CancellationToken.None);
        var (closing, resume) = await CloseGivenItsTurnAsync(socket, session);

        socket.EndReceive();
        await running.WaitAsync(Wait);
        resume();

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A close that waited behind a send and holds the lock now, but does not go on until <c>Resume</c>.</summary>
    private static async Task<(Task Closing, Action Resume)> CloseGivenItsTurnAsync(HeldSocket socket, RelaySocketSession session)
    {
        socket.HoldSends();
        using var caller = new CancellationTokenSource();
        var sending = SendOn(session, "alert-1", caller.Token)();
        var context = new HeldContext();
        var closing = context.Start(session.CloseAsync);

        socket.ReleaseSends();
        var resume = await context.NextAsync();
        context.Release();
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
        return (closing, resume);
    }

    [Fact]
    public async Task ASessionStoppedBeforeItRunsClosesItsSocketAndReturns()
    {
        var socket = new HeldSocket { CancelsReceives = true };

        var running = Session(socket, chat: null).RunAsync(new CancellationToken(canceled: true));

        (await running.WaitAsync(Wait)).Should().BeNull();
        socket.State.Should().Be(WebSocketState.CloseSent);
        socket.Attempts.Should().Be(0);
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloseTheSocketHoldsGivesUpAtItsLimit(bool ignoresToken)
    {
        var socket = new HeldSocket { HoldCloses = true, IgnoresCloseToken = ignoresToken };
        var closing = Session(socket, chat: null).CloseAsync();
        await socket.CloseStarted.WaitAsync(Wait);

        _time.Advance(RelaySocketSession.CloseWithin);

        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task NoFrameStartsBesideACloseTheSocketStillHolds()
    {
        var socket = new HeldSocket { HoldCloses = true, IgnoresCloseToken = true };
        var session = Session(socket, chat: null);
        var closing = session.CloseAsync();
        _time.Advance(RelaySocketSession.CloseWithin);
        await FluentActions.Awaiting(() => closing.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        using var caller = new CancellationTokenSource();

        var sending = SendOn(session, "alert-1", caller.Token)();

        socket.Attempts.Should().Be(0);
        socket.ReleaseCloses();
        (await socket.NextSentIdAsync()).Should().Be("alert-1");
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopWhoseCloseTheSocketHoldsDoesNotHoldTheSession(bool ignoresToken)
    {
        var socket = new HeldSocket { CancelsReceives = true, HoldCloses = true, IgnoresCloseToken = ignoresToken };
        using var stop = new CancellationTokenSource();
        var running = Session(socket, chat: null).RunAsync(stop.Token);
        await stop.CancelAsync();
        await socket.CloseStarted.WaitAsync(Wait);
        running.IsCompleted.Should().BeFalse();

        _time.Advance(RelaySocketSession.CloseWithin);

        (await running.WaitAsync(Wait)).Should().BeNull();
    }

    /// <summary>A cancelled send can end in either: the cancellation, or the failure of the socket it aborted.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendWhoseCancellationAbortsTheSocketEndsTheSessionAndThrowsTheCancellation(bool socketFailsFirst)
    {
        var socket = new HeldSocket
        {
            CancelledSend = socketFailsFirst
                ? new WebSocketException(WebSocketError.ConnectionClosedPrematurely)
                : new OperationCanceledException(),
        };
        socket.HoldSends();
        var session = Session(socket, chat: null);
        using var caller = new CancellationTokenSource();
        var sending = SendOn(session, "alert-1", caller.Token)();

        await caller.CancelAsync();

        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
        socket.ReleaseSends();
        await SendOn(session, "alert-2").Should().ThrowAsync<RelaySessionEndedException>();
        socket.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task AFrameCancelledWhileAnotherIsSentLeavesTheSessionOpen()
    {
        var socket = Open();
        socket.HoldSends();
        var first = RequestAsync("alert-1");
        using var caller = new CancellationTokenSource();
        var queued = RequestAsync("alert-2", ct: caller.Token);

        await caller.CancelAsync();
        await FluentActions.Awaiting(() => queued.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
        socket.ReleaseSends();

        await AnswerNextAsync(socket, first, "alert-1");
        await AnswerNextAsync(socket, RequestAsync("alert-3"), "alert-3");
    }

    [Fact]
    public async Task AFrameCancelledWhileItWaitsForTheBudgetLeavesTheSessionOpen()
    {
        var socket = Open();
        for (var i = 0; i < RelayProtocol.ControlBudget.Burst; i++)
            await AnswerNextAsync(socket, RequestAsync($"link-{i}", control: true), $"link-{i}");
        using var caller = new CancellationTokenSource();
        var over = RequestAsync("link-over", control: true, ct: caller.Token);
        socket.Attempts.Should().Be(RelayProtocol.ControlBudget.Burst);

        await caller.CancelAsync();
        await FluentActions.Awaiting(() => over.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();

        await AnswerNextAsync(socket, RequestAsync("alert-1"), "alert-1");
    }

    [Fact]
    public async Task APingCountsAgainstTheControlBudget()
    {
        var socket = Open();
        _time.Advance(RelayProtocol.DefaultHeartbeat);
        (await socket.NextSentIdAsync()).Should().Be("1");
        for (var i = 1; i < RelayProtocol.ControlBudget.Burst; i++)
            await AnswerNextAsync(socket, RequestAsync($"link-{i}", control: true), $"link-{i}");
        using var caller = new CancellationTokenSource();

        var over = RequestAsync("link-over", control: true, ct: caller.Token);

        socket.Attempts.Should().Be(RelayProtocol.ControlBudget.Burst);
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => over.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ASocketThatOpensAsTheDeadlinePassesIsNotGivenTheFrame()
    {
        var deadline = RelayProtocol.ReconnectWait / 2;
        var context = new HeldContext();
        var request = context.Start(() => RequestAsync("alert-1", deadline: deadline));
        var socket = Open();
        var resume = await context.NextAsync();

        _time.Advance(deadline + TimeSpan.FromSeconds(1));
        context.Release();
        resume();

        (await request.WaitAsync(Wait)).Error.Should().Be(RelayProtocol.ChatErrors.NotConnected);
        socket.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task MissedPongsEndTheSessionAndItsWaitingFrameGoesAgainOnTheNext()
    {
        var silent = Open();
        for (var ping = 1; ping <= RelayProtocol.MissedPongs; ping++)
        {
            await BeatAsync();
            (await silent.NextSentIdAsync()).Should().Be($"{ping}");
        }

        // Sent after the last ping, or its own wait for an answer would end the session first.
        var waiting = RequestAsync("alert-1");
        (await silent.NextSentIdAsync()).Should().Be("alert-1");

        _time.Advance(RelayProtocol.DefaultHeartbeat);
        var next = Open();
        (await next.NextSentIdAsync()).Should().Be("alert-1");
        next.Answer("alert-1");

        (await waiting.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task ASessionWhoseSendFailedEndsWithoutWaitingForAnEntitlementCall()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new HeldSocket();
        var session = Session(socket, chat: null, async (_, ct) =>
        {
            called.TrySetResult();
            await release.Task.WaitAsync(ct);
        });
        var running = session.RunAsync(CancellationToken.None);
        socket.Receive($$"""{"type":"{{RelayProtocol.Frames.Entitlement}}","entitlement":"token"}""");
        await called.Task.WaitAsync(Wait);

        try
        {
            socket.FailSends = true;
            await SendOn(session, "alert-1").Should().ThrowAsync<RelaySessionEndedException>();

            (await running.WaitAsync(Wait)).Should().BeNull();
        }
        finally
        {
            release.TrySetResult();
            socket.EndReceive();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARelayThatNeverAnswersTheCloseForAnOversizedFrameDoesNotHoldTheSession(bool ignoresToken)
    {
        var socket = Open(new HeldSocket { IgnoresCloseToken = ignoresToken });
        socket.HoldCloses = true;
        socket.ReceiveOversized();
        (await socket.CloseStarted.WaitAsync(Wait)).Should().Be(WebSocketCloseStatus.MessageTooBig);

        _time.Advance(RelaySocketSession.CloseWithin);

        (await _opened[0].Running.WaitAsync(Wait)).Should().BeNull();
    }

    [Fact]
    public async Task AFrameWaitsOnThroughASocketThatOpenedAndClosedAgain()
    {
        var context = new HeldContext();
        var request = context.Start(() => RequestAsync("alert-1"));

        await FlapAsync(context);
        request.IsCompleted.Should().BeFalse();

        context.Release();
        var next = Open();
        (await next.NextSentIdAsync()).Should().Be("alert-1");
        next.Answer("alert-1");
        (await request.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task ASocketThatKeepsOpeningAndClosingDoesNotExtendTheWaitForOne()
    {
        var step = RelayProtocol.ReconnectWait / 4;
        var context = new HeldContext();
        var request = context.Start(() => RequestAsync("alert-1"));

        for (var flap = 0; flap < 3; flap++)
        {
            _time.Advance(step);
            await FlapAsync(context);
            request.IsCompleted.Should().BeFalse();
        }

        context.Release();
        _time.Advance(step);

        (await request.WaitAsync(Wait)).Error.Should().Be(RelayProtocol.ChatErrors.NotConnected);
    }

    /// <summary>Opens a socket and closes it before the frame that waits for one can resume, then lets it resume.</summary>
    private async Task FlapAsync(HeldContext context)
    {
        IRelayChatSink sink = _chat;
        var session = Session(new HeldSocket(), chat: null);
        sink.Opened(session);
        sink.Closed(session);
        var resume = await context.NextAsync();
        resume();
    }

    /// <summary>
    /// Advances the clock by the default heartbeat, the wait for the next ping, and returns once the
    /// session waits <paramref name="then"/> (the same by default) for that ping to go out, or for the
    /// one after.
    /// </summary>
    private Task BeatAsync(TimeSpan? then = null) =>
        RelayRig.UntilWaitingAsync(
            _time, then ?? RelayProtocol.DefaultHeartbeat, () => _time.Advance(RelayProtocol.DefaultHeartbeat));

    /// <summary>
    /// Opens a socket whose relay asked for <paramref name="heartbeat"/>, which counts from its second
    /// heartbeat on: the wait for the first has begun by then. By default <see cref="AskedHeartbeat"/>, so
    /// short that a ping that hangs ends the session before a frame sent beside it stops waiting for its answer.
    /// </summary>
    private async Task<HeldSocket> OpenGreetedAsync(bool ignoresSendToken = false, TimeSpan? heartbeat = null)
    {
        var socket = Open(new HeldSocket
        {
            CancelsReceives = true,
            IgnoresSendToken = ignoresSendToken,
            CancelledSend = new WebSocketException(WebSocketError.ConnectionClosedPrematurely),
        });
        socket.Receive(
            $$"""{"type":"{{RelayProtocol.Frames.Hello}}","instance_id":"instance-1","heartbeat_seconds":{{(heartbeat ?? AskedHeartbeat).TotalSeconds}}}""");
        await RelayRig.Until(() => _chat.Greeted);
        return socket;
    }

    /// <summary>Answers <paramref name="ping"/> and returns once the session has read it.</summary>
    private async Task PongAsync(HeldSocket socket, int ping)
    {
        var last = _state.Snapshot().LastHeartbeatAt;
        socket.Receive($$"""{"type":"{{RelayProtocol.Frames.Pong}}","id":"{{ping}}"}""");
        await RelayRig.Until(() => _state.Snapshot().LastHeartbeatAt != last);
    }

    private static async Task AnswerNextAsync(HeldSocket socket, Task<RelayChatAnswer> request, string id)
    {
        (await socket.NextSentIdAsync()).Should().Be(id);
        socket.Answer(id);
        (await request.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    private static Func<Task> SendOn(RelaySocketSession session, string id, CancellationToken ct = default, bool control = false) =>
        () => session.RequestAsync(RelayProtocol.Frames.Send, id, _ => { }, control, RelayDiscordSender.Deadline, ct).WaitAsync(Wait);

    private Task<RelayChatAnswer> RequestAsync(
        string id, bool control = false, TimeSpan? deadline = null, CancellationToken ct = default,
        string type = RelayProtocol.Frames.Send) =>
        _chat.RequestAsync(type, id, _ => { }, control, deadline ?? RelayDiscordSender.Deadline, ct);

    private RelaySocketSession Session(
        HeldSocket socket, IRelayChatSink? chat, Func<string, CancellationToken, Task>? onEntitlement = null) =>
        new(socket, _state, onEntitlement ?? ((_, _) => Task.CompletedTask), "instance-1", _time, _log, chat);

    private HeldSocket Open(HeldSocket? socket = null)
    {
        socket ??= new HeldSocket();
        _opened.Add((socket, Session(socket, _chat).RunAsync(CancellationToken.None)));
        return socket;
    }

    /// <summary>Holds each continuation posted to it until it is taken from <see cref="NextAsync"/> and run, or <see cref="Release"/>.</summary>
    private sealed class HeldContext : SynchronizationContext
    {
        private readonly Channel<Action> _posted = Channel.CreateUnbounded<Action>();
        private volatile bool _released;

        public T Start<T>(Func<T> start)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                return start();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (_released)
                base.Post(d, state);
            else
                _posted.Writer.TryWrite(() => d(state));
        }

        public async Task<Action> NextAsync()
        {
            var next = await _posted.Reader.ReadAsync().AsTask().WaitAsync(RelayFailedSendTests.Wait);
            return () => Start<object?>(() =>
            {
                next();
                return null;
            });
        }

        public void Release() => _released = true;
    }

    /// <summary>A socket whose receive goes on waiting after an abort, until <see cref="EndReceive"/>.</summary>
    private sealed class HeldSocket : WebSocket
    {
        private readonly Channel<(byte[] Bytes, bool End, WebSocketCloseStatus? Close)> _received =
            Channel.CreateUnbounded<(byte[] Bytes, bool End, WebSocketCloseStatus? Close)>();
        private readonly TaskCompletionSource _closeRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<WebSocketCloseStatus> _closeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _heldSends;
        private readonly Channel<string> _sent = Channel.CreateUnbounded<string>();
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private int _attempts;
        private readonly TaskCompletionSource _heldCloses = new();

        public bool FailSends { get; set; }

        /// <summary>What every send throws when set, for a failure that is not the transport's.</summary>
        public Exception? SendFailure { get; set; }

        /// <summary>Whether a close waits, until <see cref="ReleaseCloses"/> or <see cref="FailHeldCloses"/>.</summary>
        public bool HoldCloses { get; set; }

        /// <summary>Whether a held close goes on after its token is cancelled.</summary>
        public bool IgnoresCloseToken { get; init; }

        public void ReleaseCloses() => _heldCloses.TrySetResult();

        public void FailHeldCloses(Exception failure) => _heldCloses.TrySetException(failure);

        /// <summary>The status of the first close, once the socket is given it.</summary>
        public Task<WebSocketCloseStatus> CloseStarted => _closeStarted.Task;

        public Task Aborted => _aborted.Task;

        /// <summary>Completes when a receive has read the close of <see cref="ReceiveClose"/>, which that receive does not return.</summary>
        public Task CloseRead => _closeRead.Task;

        /// <summary>Whether a receive ends when its token is cancelled, as a real socket's does.</summary>
        public bool CancelsReceives { get; init; }

        /// <summary>Whether a held send goes on after its token is cancelled.</summary>
        public bool IgnoresSendToken { get; init; }

        /// <summary>
        /// Runs within the cancellation that ends the first send, once that send was cancelled and before the
        /// session's other tokens are.
        /// </summary>
        public Action? FirstSendCancelled { get; init; }

        /// <summary>The attempt from which on a send never ends, whatever its token.</summary>
        public int HangsFromAttempt { get; init; } = int.MaxValue;

        /// <summary>What a held send throws when it is cancelled, once it has aborted the socket.</summary>
        public Exception? CancelledSend { get; init; }

        /// <summary>Holds sends until they are released or failed, which carries them on at once, on the caller's thread.</summary>
        public void HoldSends() => _heldSends = new();

        public void ReleaseSends() => _heldSends?.TrySetResult();

        public void FailHeldSends(Exception failure) => _heldSends?.TrySetException(failure);

        public int Attempts => Volatile.Read(ref _attempts);

        public async Task<string> NextSentIdAsync() => await _sent.Reader.ReadAsync().AsTask().WaitAsync(Wait);

        public void Answer(string id) =>
            Receive($$"""{"type":"send_result","id":"{{id}}","ok":true}""");

        public void Receive(string frame) => _received.Writer.TryWrite((Encoding.UTF8.GetBytes(frame), true, null));

        public void ReceiveOversized() => _received.Writer.TryWrite((new byte[RelaySocketSession.MaxFrameBytes], false, null));

        public void ReceiveClose(int code) => _received.Writer.TryWrite(([], true, (WebSocketCloseStatus)code));

        public void EndReceive() => _received.Writer.TryComplete();

        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _aborted.TrySetResult();
        }

        /// <summary>Its own close frame goes out at once, so what a held one waits for is the other end's.</summary>
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return HeldCloseAsync(closeStatus, cancellationToken);
        }

        public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            await HeldCloseAsync(closeStatus, cancellationToken);
            _state = WebSocketState.CloseSent;
        }

        private Task HeldCloseAsync(WebSocketCloseStatus status, CancellationToken cancellationToken)
        {
            _closeStarted.TrySetResult(status);
            return HoldCloses
                ? _heldCloses.Task.WaitAsync(IgnoresCloseToken ? CancellationToken.None : cancellationToken)
                : Task.CompletedTask;
        }

        public override void Dispose()
        {
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            while (await _received.Reader.WaitToReadAsync(CancelsReceives ? cancellationToken : CancellationToken.None))
            {
                var (bytes, end, close) = await _received.Reader.ReadAsync(CancellationToken.None);
                if (close is not null)
                {
                    _closeStatus = close;
                    _closeRead.TrySetResult();
                    continue;
                }

                bytes.CopyTo(buffer.AsSpan());
                return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, end);
            }

            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        }

        public override async Task SendAsync(
            ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            // Registered before the wait below, so it runs after that wait has been cancelled. Not disposed:
            // that would keep this send, and the send lock with it, until the callback ends.
            if (FirstSendCancelled is not null && attempt == 1)
                _ = cancellationToken.Register(FirstSendCancelled);
            if (attempt >= HangsFromAttempt)
                await new TaskCompletionSource().Task;
            if (_heldSends is { } held)
            {
                try
                {
                    await held.Task.WaitAsync(IgnoresSendToken ? CancellationToken.None : cancellationToken);
                }
                catch (OperationCanceledException) when (CancelledSend is not null)
                {
                    Abort();
                    throw CancelledSend;
                }
            }

            if (SendFailure is not null)
                throw SendFailure;
            if (FailSends)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            _sent.Writer.TryWrite(JsonNode.Parse(buffer)!["id"]!.GetValue<string>());
        }
    }
}
