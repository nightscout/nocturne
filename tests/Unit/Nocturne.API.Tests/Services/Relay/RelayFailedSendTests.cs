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
/// A session that ended, by a failed send while its receive still waits or by its socket closing, takes no
/// more frames, and every frame on it goes to the next socket.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayFailedSendTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new(RelayRig.Start);
    private readonly RelayConnectionState _state;
    private readonly RelayChat _chat;
    private readonly List<(HeldSocket Socket, Task Running)> _opened = [];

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

    private static Func<Task> SendOn(RelaySocketSession session, string id) =>
        () => session.RequestAsync(RelayProtocol.Frames.Send, id, _ => { }, control: false, CancellationToken.None);

    private Task<RelayChatAnswer> RequestAsync(string id) =>
        _chat.RequestAsync(RelayProtocol.Frames.Send, id, _ => { }, control: false, RelayDiscordSender.Deadline, CancellationToken.None);

    private RelaySocketSession Session(HeldSocket socket, IRelayChatSink? chat) =>
        new(socket, _state, (_, _) => Task.CompletedTask, "instance-1", _time, NullLogger.Instance, chat);

    private HeldSocket Open()
    {
        var socket = new HeldSocket();
        _opened.Add((socket, Session(socket, _chat).RunAsync(CancellationToken.None)));
        return socket;
    }

    /// <summary>A socket whose receive goes on waiting after an abort, until <see cref="EndReceive"/>.</summary>
    private sealed class HeldSocket : WebSocket
    {
        private readonly Channel<string> _received = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _sent = Channel.CreateUnbounded<string>();
        private WebSocketState _state = WebSocketState.Open;
        private int _attempts;

        public bool FailSends { get; set; }

        public int Attempts => Volatile.Read(ref _attempts);

        public async Task<string> NextSentIdAsync() => await _sent.Reader.ReadAsync().AsTask().WaitAsync(Wait);

        public void Answer(string id) =>
            _received.Writer.TryWrite($$"""{"type":"send_result","id":"{{id}}","ok":true}""");

        public void EndReceive() => _received.Writer.TryComplete();

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await _received.Reader.WaitToReadAsync(CancellationToken.None))
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            var length = Encoding.UTF8.GetBytes(await _received.Reader.ReadAsync(CancellationToken.None), buffer);
            return new WebSocketReceiveResult(length, WebSocketMessageType.Text, endOfMessage: true);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            if (FailSends)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            _sent.Writer.TryWrite(JsonNode.Parse(buffer)!["id"]!.GetValue<string>());
            return Task.CompletedTask;
        }
    }
}
