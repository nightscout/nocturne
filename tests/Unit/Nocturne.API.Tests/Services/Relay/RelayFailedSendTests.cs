using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Relay;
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

    private readonly FakeTimeProvider _time = new(RelayRig.Start);
    private readonly RelayConnectionState _state;
    private readonly RelayChat _chat;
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
        failing.State.Should().Be(WebSocketState.Aborted);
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
        socket.Closing = (WebSocketCloseStatus)RelayProtocol.CloseCodes.Restarting;
        socket.FailSends = true;

        _time.Advance(RelayProtocol.DefaultHeartbeat);
        await socket.Aborted.WaitAsync(Wait);
        socket.EndReceive();

        (await _opened[0].Running.WaitAsync(Wait)).Should().Be(RelayProtocol.CloseCodes.Restarting);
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
        await AdvanceUntilAsync(() => silent.Attempts == RelayProtocol.MissedPongs);
        for (var ping = 1; ping <= RelayProtocol.MissedPongs; ping++)
            (await silent.NextSentIdAsync()).Should().Be($"{ping}");
        // Sent after the last ping, or its own wait for an answer would run out before the session ends.
        var waiting = RequestAsync("alert-1");
        (await silent.NextSentIdAsync()).Should().Be("alert-1");

        await AdvanceUntilAsync(() => silent.State == WebSocketState.Aborted);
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

    [Fact]
    public async Task ARelayThatNeverAnswersTheCloseForAnOversizedFrameDoesNotHoldTheSession()
    {
        var socket = Open();
        socket.HoldCloses = true;
        socket.ReceiveOversized();
        await socket.CloseStarted.WaitAsync(Wait);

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

    private async Task AdvanceUntilAsync(Func<bool> condition)
    {
        var limit = RelayProtocol.DefaultHeartbeat * (RelayProtocol.MissedPongs + 2);
        for (var waited = TimeSpan.Zero; !condition(); waited += TimeSpan.FromSeconds(1))
        {
            waited.Should().BeLessThan(limit);
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    private static async Task AnswerNextAsync(HeldSocket socket, Task<RelayChatAnswer> request, string id)
    {
        (await socket.NextSentIdAsync()).Should().Be(id);
        socket.Answer(id);
        (await request.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    private static Func<Task> SendOn(RelaySocketSession session, string id, CancellationToken ct = default) =>
        () => session.RequestAsync(RelayProtocol.Frames.Send, id, _ => { }, control: false, ct).WaitAsync(Wait);

    private Task<RelayChatAnswer> RequestAsync(
        string id, bool control = false, TimeSpan? deadline = null, CancellationToken ct = default) =>
        _chat.RequestAsync(RelayProtocol.Frames.Send, id, _ => { }, control, deadline ?? RelayDiscordSender.Deadline, ct);

    private RelaySocketSession Session(
        HeldSocket socket, IRelayChatSink? chat, Func<string, CancellationToken, Task>? onEntitlement = null) =>
        new(socket, _state, onEntitlement ?? ((_, _) => Task.CompletedTask), "instance-1", _time, NullLogger.Instance, chat);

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
        private readonly Channel<(byte[] Bytes, bool End)> _received = Channel.CreateUnbounded<(byte[] Bytes, bool End)>();
        private readonly TaskCompletionSource _closeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _heldSends;
        private readonly Channel<string> _sent = Channel.CreateUnbounded<string>();
        private WebSocketState _state = WebSocketState.Open;
        private int _attempts;

        public bool FailSends { get; set; }

        /// <summary>Whether the other end never answers a close.</summary>
        public bool HoldCloses { get; set; }

        public Task CloseStarted => _closeStarted.Task;

        public Task Aborted => _aborted.Task;

        /// <summary>The code of the close the other end sent, before a receive returns it.</summary>
        public WebSocketCloseStatus? Closing { get; set; }

        /// <summary>Whether a receive ends when its token is cancelled, as a real socket's does.</summary>
        public bool CancelsReceives { get; init; }

        /// <summary>What a held send throws when it is cancelled, once it has aborted the socket.</summary>
        public Exception? CancelledSend { get; init; }

        public void HoldSends() => _heldSends = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseSends() => _heldSends?.TrySetResult();

        public int Attempts => Volatile.Read(ref _attempts);

        public async Task<string> NextSentIdAsync() => await _sent.Reader.ReadAsync().AsTask().WaitAsync(Wait);

        public void Answer(string id) =>
            Receive($$"""{"type":"send_result","id":"{{id}}","ok":true}""");

        public void Receive(string frame) => _received.Writer.TryWrite((Encoding.UTF8.GetBytes(frame), true));

        public void ReceiveOversized() => _received.Writer.TryWrite((new byte[RelaySocketSession.MaxFrameBytes], false));

        public void EndReceive() => _received.Writer.TryComplete();

        public override WebSocketCloseStatus? CloseStatus => Closing;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _aborted.TrySetResult();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStarted.TrySetResult();
            return HoldCloses ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await _received.Reader.WaitToReadAsync(CancelsReceives ? cancellationToken : CancellationToken.None))
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            var (bytes, end) = await _received.Reader.ReadAsync(CancellationToken.None);
            bytes.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, end);
        }

        public override async Task SendAsync(
            ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            if (_heldSends is { } held)
            {
                try
                {
                    await held.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (CancelledSend is not null)
                {
                    Abort();
                    throw CancelledSend;
                }
            }

            if (FailSends)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            _sent.Writer.TryWrite(JsonNode.Parse(buffer)!["id"]!.GetValue<string>());
        }
    }
}
