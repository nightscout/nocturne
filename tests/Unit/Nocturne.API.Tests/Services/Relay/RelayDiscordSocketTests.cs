using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Services.Relay;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Discord over the relay socket (wire protocol v1.4): the hello's <c>discord</c> block, sends and
/// the relay's answers, a send whose socket drops, inbound frames, and the socket closed and opened
/// again when the relay stops answering heartbeats.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayDiscordSocketTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private const string Hello = """{"application_id":"1100000000000000001","connect_code":"K7Q2.M9XD","links":["123456789012345678","x"],"guilds":["42"]}""";

    private readonly RelayRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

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
    public async Task TheHellosDiscordBlockIsReadWithItsIdsChecked()
    {
        _rig.Relay.DiscordHello = Hello;
        await _rig.ConnectAsync();
        await OpenAsync();

        await Until(() => _rig.Chat.Discord is not null);
        var discord = _rig.Chat.Discord!;
        discord.ApplicationId.Should().Be("1100000000000000001");
        discord.ConnectCode.Should().Be("K7Q2.M9XD");
        discord.Links.Should().Equal("123456789012345678");
    }

    [Fact]
    public async Task AHelloWithoutDiscordOffersNone()
    {
        await _rig.ConnectAsync();
        await OpenAsync();

        await Until(() => _rig.Chat.Greeted);
        _rig.Chat.Discord.Should().BeNull();
    }

    [Fact]
    public async Task AnAlertGoesAsASendFrameAndReturnsTheRelaysAnswer()
    {
        _rig.Relay.Answer = frame => frame["type"]!.GetValue<string>() == RelayProtocol.Frames.Send
            ? $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":true,"message_id":"900","channel_id":"800"}"""
            : null;
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        var send = _rig.Sender.SendAsync(new RelayDiscordSendRequest
        {
            Id = "alert-1",
            Op = RelayProtocol.SendOps.MessageCreate,
            To = new RelayDiscordTarget { User = "123456789012345678" },
            Priority = RelayProtocol.Priorities.Alert,
            Message = Json("""{"content":"Low","embeds":[{"title":"Low glucose"}],"allowed_mentions":{"users":[]}}"""),
        }, CancellationToken.None);

        var frame = await NextSendAsync(peer);
        frame.Select(p => p.Key).Should().BeEquivalentTo(["type", "id", "op", "to", "priority", "message"]);
        frame["id"]!.GetValue<string>().Should().Be("alert-1");
        frame["op"]!.GetValue<string>().Should().Be("message.create");
        frame["to"]!.ToJsonString().Should().Be("""{"user":"123456789012345678"}""");
        frame["priority"]!.GetValue<string>().Should().Be("alert");
        frame["message"]!["embeds"]![0]!["title"]!.GetValue<string>().Should().Be("Low glucose");

        var result = await send.WaitAsync(Wait);
        result.Ok.Should().BeTrue();
        result.MessageId.Should().Be("900");
        result.ChannelId.Should().Be("800");
    }

    [Fact]
    public async Task AReplyToAnInteractionCarriesItsReferenceAndNoTarget()
    {
        _rig.Relay.Answer = frame => $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":true,"message_id":"901","channel_id":"800"}""";
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        var send = _rig.Sender.SendAsync(new RelayDiscordSendRequest
        {
            Op = RelayProtocol.SendOps.InteractionReply,
            Interaction = "ref-1",
            Ephemeral = true,
            Message = Json("""{"content":"5.4 mmol/L"}"""),
        }, CancellationToken.None);

        var frame = await NextSendAsync(peer);
        frame.Select(p => p.Key).Should().BeEquivalentTo(["type", "id", "op", "interaction", "ephemeral", "priority", "message"]);
        frame["interaction"]!.GetValue<string>().Should().Be("ref-1");
        frame["ephemeral"]!.GetValue<bool>().Should().BeTrue();
        frame["priority"]!.GetValue<string>().Should().Be("command");
        RelayDiscordIds.IsFrameId(frame["id"]!.GetValue<string>()).Should().BeTrue();
        (await send.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task ARefusalIsReturnedWithTheRelaysDetailAndIsNotARelayFault()
    {
        _rig.Relay.Answer = frame =>
            $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":false,"error":"discord_refused","status":403,"code":50007}""";
        await _rig.ConnectAsync();
        await OpenAsync();

        var result = await _rig.Sender.SendAsync(Create(), CancellationToken.None).WaitAsync(Wait);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be("discord_refused");
        result.Status.Should().Be(403);
        result.Code.Should().Be(50007);
        result.RelayFault.Should().BeFalse();
    }

    [Theory]
    [InlineData("discord_unavailable", true)]
    [InlineData("timeout", true)]
    [InlineData("busy", true)]
    [InlineData("not_linked", false)]
    [InlineData("entitlement_ended", false)]
    [InlineData("invalid_message", false)]
    public async Task OnlyTheRelaysOwnFailuresCountAsRelayFaults(string error, bool relayFault)
    {
        _rig.Relay.Answer = frame => $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":false,"error":"{{error}}"}""";
        await _rig.ConnectAsync();
        await OpenAsync();

        var result = await _rig.Sender.SendAsync(Create(), CancellationToken.None).WaitAsync(Wait);

        result.Error.Should().Be(error);
        result.RelayFault.Should().Be(relayFault);
    }

    [Fact]
    public async Task ASendTheRelayAsksToWaitGoesAgainWithTheSameIdAfterTheWait()
    {
        var answers = 0;
        _rig.Relay.Answer = frame => Interlocked.Increment(ref answers) == 1
            ? $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":false,"error":"rate_limited","scope":"alert","retry_after_ms":2000}"""
            : $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":true,"message_id":"902","channel_id":"800"}""";
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        var send = _rig.Sender.SendAsync(Create(), CancellationToken.None);
        var first = await NextSendAsync(peer);
        await Until(() => Volatile.Read(ref answers) == 1);

        var again = NextSendAsync(peer);
        while (!again.IsCompleted)
        {
            _rig.Time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.WhenAny(again, Task.Delay(20));
        }

        (await again)["id"]!.GetValue<string>().Should().Be(first["id"]!.GetValue<string>());
        (await send.WaitAsync(Wait)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task ASendWhoseSocketClosesGoesAgainWithTheSameIdOnTheNext()
    {
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        var send = _rig.Sender.SendAsync(Create(), CancellationToken.None);
        var first = await NextSendAsync(peer);
        await peer.CloseAsync(RelayProtocol.CloseCodes.Restarting);
        await _rig.Worker.SessionTask!.WaitAsync(Wait);
        await _rig.Worker.TickAsync(CancellationToken.None);

        _rig.Relay.Answer = frame => $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":true,"message_id":"903","channel_id":"800"}""";
        var next = await ReconnectAsync();
        var again = await NextSendAsync(next);

        again["id"]!.GetValue<string>().Should().Be(first["id"]!.GetValue<string>());
        (await send.WaitAsync(Wait)).MessageId.Should().Be("903");
    }

    [Fact]
    public async Task ASendTheSocketFailsUnderEndsTheSessionAndGoesAgainWithTheSameIdOnTheNext()
    {
        var sent = new List<string>();
        _rig.Relay.Answer = frame =>
        {
            sent.Add(frame["id"]!.GetValue<string>());
            return $$"""{"type":"send_result","id":"{{frame["id"]}}","ok":true,"message_id":"904","channel_id":"800"}""";
        };
        await _rig.ConnectAsync();
        await OpenAsync();
        await Until(() => _rig.Chat.Greeted);

        _rig.Relay.FailSends = true;
        var send = _rig.Sender.SendAsync(Create("alert-reset"), CancellationToken.None);
        (await _rig.Worker.SessionTask!.WaitAsync(Wait)).Should().BeNull();
        send.IsCompleted.Should().BeFalse("a send the socket failed waits for the next socket");

        _rig.Relay.FailSends = false;
        await _rig.Worker.TickAsync(CancellationToken.None);
        await ReconnectAsync();

        var result = await send.WaitAsync(Wait);
        (result.Ok, result.Error, result.MessageId).Should().Be((true, null, "904"));
        sent.Should().Equal("alert-reset");
    }

    [Fact]
    public async Task AfterAPingThatHangsTheWorkerOpensTheNextSocket()
    {
        _rig.Relay.IdleTimeout = null;
        await _rig.ConnectAsync();
        var peer = await OpenAsync();
        _rig.Relay.HangSends = true;

        var session = _rig.Worker.SessionTask!;
        for (var waited = TimeSpan.Zero; !session.IsCompleted; waited += TimeSpan.FromSeconds(1))
        {
            waited.Should().BeLessThan(TimeSpan.FromSeconds(FakeRelay.HeartbeatSeconds * RelayProtocol.MissedPongs));
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(session, Task.Delay(10));
        }

        (await session).Should().BeNull();
        _rig.Relay.HangSends = false;
        await _rig.Worker.TickAsync(CancellationToken.None);
        (await ReconnectAsync()).Should().NotBeSameAs(peer);
    }

    [Fact]
    public async Task ASendWithAnIdThatAlreadyWaitsIsRefusedAtOnceAndIsNotARelayFault()
    {
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        var first = _rig.Sender.SendAsync(Create("same-id"), CancellationToken.None);
        await NextSendAsync(peer);
        var second = await _rig.Sender.SendAsync(Create("same-id"), CancellationToken.None).WaitAsync(Wait);

        second.Error.Should().Be(RelayProtocol.ChatErrors.IdInUse);
        second.RelayFault.Should().BeFalse();
        first.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task AMessageOverTheFrameCapIsRefusedAsInvalidWithoutAFrame()
    {
        var request = Create();
        request.Message = Json($$"""{"content":"{{new string('a', RelaySocketSession.MaxFrameBytes)}}"}""");

        var result = await _rig.Sender.SendAsync(request, CancellationToken.None);

        result.Error.Should().Be(RelayProtocol.ChatErrors.InvalidMessage);
        result.Field.Should().Be("message");
        result.RelayFault.Should().BeFalse();
    }

    [Fact]
    public async Task ASendToAProcessWithoutTheLeaseIsRefusedAtOnceAndIsNotARelayFault()
    {
        _rig.State.HeldElsewhere();

        var result = await _rig.Sender.SendAsync(Create(), CancellationToken.None).WaitAsync(Wait);

        result.Error.Should().Be(RelayProtocol.ChatErrors.NotHeldHere);
        result.RelayFault.Should().BeFalse();
    }

    [Fact]
    public async Task ARefusedSendForAnotherProcessIsLoggedAtMostOnceAMinute()
    {
        _rig.State.HeldElsewhere();

        await _rig.Sender.SendAsync(Create("first"), CancellationToken.None).WaitAsync(Wait);
        await _rig.Sender.SendAsync(Create("second"), CancellationToken.None).WaitAsync(Wait);
        _rig.ChatLog.Warnings.Should().ContainSingle().Which.Should().Contain("another API process holds the relay socket");

        _rig.Time.Advance(RelayChat.NotHeldHereWarningEvery);
        await _rig.Sender.SendAsync(Create("third"), CancellationToken.None).WaitAsync(Wait);
        _rig.ChatLog.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public async Task ASendWithNoSocketFailsAsNotConnectedAfterWaitingForOne()
    {
        var send = _rig.Sender.SendAsync(Create(), CancellationToken.None);

        var waited = TimeSpan.Zero;
        while (!send.IsCompleted)
        {
            waited.Should().BeLessThan(RelayProtocol.ReconnectWait + TimeSpan.FromSeconds(2));
            _rig.Time.Advance(TimeSpan.FromMilliseconds(500));
            waited += TimeSpan.FromMilliseconds(500);
            await Task.WhenAny(send, Task.Delay(20));
        }

        var result = await send;
        waited.Should().BeGreaterThanOrEqualTo(RelayProtocol.ReconnectWait);
        result.Error.Should().Be(RelayProtocol.ChatErrors.NotConnected);
        result.RelayFault.Should().BeTrue();
    }

    [Theory]
    [InlineData("message.edit", "alert", null, "priority")]
    [InlineData("message.create", "urgent", null, "priority")]
    [InlineData("message.create", "alert", """{"content":"a","tts":true}""", "message.tts")]
    [InlineData("message.create", "alert", "[]", "message")]
    public async Task ASendTheRelayWouldRefuseIsRefusedHereWithoutAFrame(string op, string priority, string? message, string field)
    {
        var request = Create();
        request.Op = op;
        request.Priority = priority;
        request.MessageId = "905";
        if (message is not null)
            request.Message = Json(message);

        var result = await _rig.Sender.SendAsync(request, CancellationToken.None);

        result.Error.Should().Be(RelayProtocol.ChatErrors.InvalidMessage);
        result.Field.Should().Be(field);
        result.RelayFault.Should().BeFalse();
    }

    [Theory]
    [InlineData("123", "456")]
    [InlineData(null, null)]
    [InlineData("not-a-snowflake", null)]
    public async Task AMessageGoesToExactlyOneUserOrChannel(string? user, string? channel)
    {
        var request = Create();
        request.To = new RelayDiscordTarget { User = user, Channel = channel };

        (await _rig.Sender.SendAsync(request, CancellationToken.None)).Field.Should().Be("to");
    }

    [Fact]
    public async Task InboundFramesReachTheChatInOrder()
    {
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        await peer.SendAsync("""{"type":"inbound","id":"in-1","platform":"discord","interaction":"ref-1","kind":"command","user":{"id":"1","username":"a","global_name":null},"channel":{"id":"2","guild_id":null,"dm":true},"command":{"name":"bg","options":{}}}""");
        await peer.SendAsync("""{"type":"inbound","id":"in-2","platform":"discord","interaction":"ref-2","kind":"component","user":{"id":"1","username":"a","global_name":null},"channel":{"id":"2","guild_id":null,"dm":true},"component":{"custom_id":"ack","message_id":"9"}}""");

        using var timeout = new CancellationTokenSource(Wait);
        (await _rig.Chat.InboundFrames.ReadAsync(timeout.Token)).GetProperty("id").GetString().Should().Be("in-1");
        (await _rig.Chat.InboundFrames.ReadAsync(timeout.Token)).GetProperty("id").GetString().Should().Be("in-2");
    }

    [Fact]
    public async Task ARelayThatStopsAnsweringHeartbeatsHasItsSocketClosedAndAnotherOpened()
    {
        _rig.Relay.AnswerPings = false;
        _rig.Relay.IdleTimeout = null;
        await _rig.ConnectAsync();
        var peer = await OpenAsync();

        var waited = TimeSpan.Zero;
        while (!_rig.Worker.SessionTask!.IsCompleted)
        {
            waited.Should().BeLessThan(
                TimeSpan.FromSeconds(FakeRelay.HeartbeatSeconds * (RelayProtocol.MissedPongs + 2)),
                "the socket closes after the heartbeats the relay did not answer");
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
            waited += TimeSpan.FromSeconds(1);
            await Task.WhenAny(_rig.Worker.SessionTask, Task.Delay(10));
        }

        (await _rig.Worker.SessionTask).Should().BeNull();
        waited.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(FakeRelay.HeartbeatSeconds * (RelayProtocol.MissedPongs + 1)));
        _rig.WorkerLog.Warnings.Should().Contain(w => w.Contains("answered none of the last"));
        await peer.Closed.Task.WaitAsync(Wait);

        await _rig.Worker.TickAsync(CancellationToken.None);
        _rig.Relay.AnswerPings = true;
        var next = await ReconnectAsync();
        next.Should().NotBeSameAs(peer);
    }

    private static RelayDiscordSendRequest Create(string? id = null) => new()
    {
        Id = id,
        Op = RelayProtocol.SendOps.MessageCreate,
        To = new RelayDiscordTarget { User = "123456789012345678" },
        Priority = RelayProtocol.Priorities.Alert,
        Message = Json("""{"content":"Low"}"""),
    };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>The next <c>send</c> frame the instance sent, past its pings.</summary>
    private static async Task<JsonObject> NextSendAsync(RelaySocketPeer peer)
    {
        while (true)
        {
            var frame = await peer.ReceiveAsync(Wait);
            if (frame["type"]!.GetValue<string>() == RelayProtocol.Frames.Send)
                return frame;
        }
    }

    private async Task<RelaySocketPeer> OpenAsync()
    {
        await _rig.Worker.TickAsync(CancellationToken.None);
        if (!_rig.Relay.Sockets.Reader.TryRead(out var peer))
        {
            await _rig.Worker.TickAsync(CancellationToken.None);
            peer = await _rig.Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        }

        return peer;
    }

    /// <summary>Advances the clock a quarter second at a time, ticking the worker, until it opens a socket again.</summary>
    private async Task<RelaySocketPeer> ReconnectAsync()
    {
        for (var waited = TimeSpan.Zero; waited <= RelayWorker.MaxBackoff; waited += TimeSpan.FromMilliseconds(250))
        {
            if (_rig.Relay.Sockets.Reader.TryRead(out var peer))
                return peer;
            _rig.Time.Advance(TimeSpan.FromMilliseconds(250));
            await _rig.Worker.TickAsync(CancellationToken.None);
            await Task.Yield();
            if (_rig.Worker.SessionTask is { IsCompleted: false })
                return await _rig.Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        }

        throw new TimeoutException("The worker did not reconnect.");
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
