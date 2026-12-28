using System.Text.Json;
using System.Threading.Channels;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// The <c>discord</c> block of the relay's hello (wire protocol v1.4 section 1): the shared Discord
/// application, this instance's connect code, and the Discord users the relay routes to it.
/// </summary>
public sealed record RelayDiscordHello(string ApplicationId, string ConnectCode, IReadOnlyList<string> Links)
{
    /// <summary>The block in <paramref name="hello"/>, or null when it has none or it is not readable.</summary>
    public static RelayDiscordHello? Read(JsonElement hello)
    {
        if (!hello.TryGetProperty(RelayProtocol.DiscordPlatform, out var discord) || discord.ValueKind != JsonValueKind.Object)
            return null;
        if (Text(discord, "application_id") is not { } applicationId || !RelayDiscordIds.IsSnowflake(applicationId)
            || Text(discord, "connect_code") is not { Length: > 0 and <= 32 } connectCode)
            return null;
        return new RelayDiscordHello(applicationId, connectCode, Snowflakes(discord, "links"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<string> Snowflakes(JsonElement element, string name) =>
        element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String && RelayDiscordIds.IsSnowflake(v.GetString()))
                .Select(v => v.GetString()!)
                .Distinct(StringComparer.Ordinal)]
            : [];
}

public static class RelayDiscordIds
{
    /// <summary>Discord's ids: a decimal number of up to 20 digits.</summary>
    public static bool IsSnowflake(string? value) =>
        value is { Length: >= 1 and <= 20 } && value.All(char.IsAsciiDigit);

    /// <summary>A frame id the relay accepts: 1 to 64 characters from <c>[A-Za-z0-9_-]</c>.</summary>
    public static bool IsFrameId(string? id) =>
        id is { Length: >= 1 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

/// <summary>What the relay answered a chat frame with, or why nothing answered it.</summary>
public sealed record RelayChatAnswer(bool Ok, string? Error, JsonElement Frame)
{
    public static RelayChatAnswer NotConnected { get; } = new(false, RelayProtocol.ChatErrors.NotConnected, default);

    public static RelayChatAnswer NotHeldHere { get; } = new(false, RelayProtocol.ChatErrors.NotHeldHere, default);

    public static RelayChatAnswer Of(JsonElement frame) =>
        new(
            frame.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
            frame.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null,
            frame);

    public long? RetryAfterMs =>
        Frame.ValueKind == JsonValueKind.Object && Frame.TryGetProperty("retry_after_ms", out var wait) && wait.TryGetInt64(out var ms)
            ? ms
            : null;
}

/// <summary>
/// The chat side of the relay socket in this process (wire protocol v1.4): sends frames that the
/// relay answers, hands on what it sends unasked, and keeps its hello.
/// </summary>
/// <remarks>
/// Only the process holding the socket lease has a socket. A frame sent while the socket is
/// reconnecting waits up to <see cref="RelayProtocol.ReconnectWait"/> for the next one (design 6.2),
/// and a frame, a link frame too, whose socket closed before it was answered goes again with the same id on the next
/// (<see cref="RelayProtocol.Frames"/> has what the relay does with a repeated id). A process with no socket answers
/// <see cref="RelayProtocol.ChatErrors.NotConnected"/>, and a process that another holds the lease
/// beside answers <see cref="RelayProtocol.ChatErrors.NotHeldHere"/> at once: relayed Discord expects
/// a single API process.
/// </remarks>
public sealed class RelayChat(RelayConnectionState connection, TimeProvider time, ILogger<RelayChat> logger) : IRelayChatSink
{
    /// <summary>Inbound frames waiting to go to the web app. Past this many, the oldest is dropped and the relay tells the person.</summary>
    internal const int InboundQueue = 100;

    private readonly Lock _lock = new();
    private RelaySocketSession? _session;
    private TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RelayDiscordHello? _discord;
    private bool _greeted;
    private int _hellos;

    private readonly Channel<JsonElement> _inbound = Channel.CreateBounded<JsonElement>(
        new BoundedChannelOptions(InboundQueue) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly RelayWakeup _directoryWake = new();

    /// <summary>The inbound frames the relay sent, in order.</summary>
    public ChannelReader<JsonElement> InboundFrames => _inbound.Reader;

    /// <summary>Whether this process has an open socket that the relay greeted.</summary>
    public bool Greeted
    {
        get
        {
            lock (_lock)
                return _session is not null && _greeted;
        }
    }

    /// <summary>The <c>discord</c> block of the open socket's hello; null without one.</summary>
    public RelayDiscordHello? Discord
    {
        get
        {
            lock (_lock)
                return _session is not null && _greeted ? _discord : null;
        }
    }

    /// <summary>
    /// The <c>discord</c> block as <see cref="Discord"/> reads it, with how many hellos this process
    /// has had: a new count is a new hello, whose block is the relay's own rather than one this side
    /// updated. Null when no socket is greeted, which says nothing of what the relay offers.
    /// </summary>
    public (int Hellos, RelayDiscordHello? Discord)? Snapshot()
    {
        lock (_lock)
            return _session is not null && _greeted ? (_hellos, _discord) : null;
    }

    /// <summary>
    /// Completes when a hello arrives or <see cref="WakeDirectory"/> is called, or after
    /// <paramref name="timeout"/>.
    /// </summary>
    public Task WaitForDirectoryChangeAsync(TimeSpan timeout, CancellationToken ct) =>
        _directoryWake.WaitAsync(timeout, time, ct);

    /// <summary>Tells the directory sync that what this instance holds may have changed.</summary>
    public void WakeDirectory() => _directoryWake.Wake();

    void IRelayChatSink.Opened(RelaySocketSession session)
    {
        lock (_lock)
        {
            _session = session;
            _greeted = false;
            _discord = null;
            _opened.TrySetResult();
        }
    }

    void IRelayChatSink.Closed(RelaySocketSession session)
    {
        lock (_lock)
        {
            if (_session != session)
                return;
            _session = null;
            _greeted = false;
            _discord = null;
            _opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    void IRelayChatSink.Hello(RelaySocketSession session, RelayDiscordHello? discord)
    {
        lock (_lock)
        {
            if (_session != session)
                return;
            _greeted = true;
            _discord = discord;
            _hellos++;
        }

        _directoryWake.Wake();
    }

    void IRelayChatSink.Inbound(JsonElement frame)
    {
        if (!_inbound.Writer.TryWrite(frame))
            logger.LogWarning("Dropped an inbound frame from the relay: the web app is not taking them");
    }

    /// <summary>Records in <paramref name="update"/> a change the relay confirmed to the links it holds.</summary>
    public void Update(Func<RelayDiscordHello, RelayDiscordHello> update)
    {
        lock (_lock)
        {
            if (_discord is { } discord)
                _discord = update(discord);
        }
    }

    /// <summary>
    /// Sends a frame of <paramref name="type"/> with <paramref name="id"/>, and returns the relay's
    /// answer, or <see cref="RelayChatAnswer.NotConnected"/> when no socket answered it within
    /// <paramref name="deadline"/>. A <c>send</c> that a socket took before it closed is a
    /// <see cref="RelayProtocol.ChatErrors.Timeout"/> then: the relay may have passed it on.
    /// </summary>
    public async Task<RelayChatAnswer> RequestAsync(
        string type, string id, Action<Utf8JsonWriter> body, bool control, TimeSpan deadline, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        TimeSpan Left() => deadline - time.GetElapsedTime(started);

        var mayHaveArrived = false;
        RelayChatAnswer Unanswered(Func<RelayChatAnswer> refusal) =>
            mayHaveArrived ? new RelayChatAnswer(false, RelayProtocol.ChatErrors.Timeout, default) : refusal();

        while (Left() > TimeSpan.Zero)
        {
            if (connection.IsHeldElsewhere)
                return Unanswered(() => NotHeldHere(type));

            var session = await SessionAsync(Min(Left(), RelayProtocol.ReconnectWait), ct);
            if (session is null)
                return Unanswered(() => connection.IsHeldElsewhere ? NotHeldHere(type) : RelayChatAnswer.NotConnected);

            // A socket can open just as the deadline passes.
            var left = Left();
            if (left <= TimeSpan.Zero)
                break;

            try
            {
                return RelayChatAnswer.Of(await session.RequestAsync(type, id, body, control, left, ct));
            }
            catch (RelaySessionEndedException)
            {
                mayHaveArrived = type == RelayProtocol.Frames.Send;
                logger.LogInformation("The relay socket closed before it answered {Type} {Id}; sending it again on the next", type, id);
            }
            catch (RelayFrameIdInUseException)
            {
                logger.LogWarning("A {Type} with the id {Id} already waits for the relay's answer", type, id);
                return new RelayChatAnswer(false, RelayProtocol.ChatErrors.IdInUse, default);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("The relay did not answer {Type} {Id} in time", type, id);
                return new RelayChatAnswer(false, RelayProtocol.ChatErrors.Timeout, default);
            }
        }

        return Unanswered(() => RelayChatAnswer.NotConnected);
    }

    /// <summary>
    /// The refusal of a frame that another process's socket would carry, with a warning at most every
    /// <see cref="NotHeldHereWarningEvery"/>: a second API process run by mistake has every send it
    /// takes refused, and each of those alerts falls back.
    /// </summary>
    private RelayChatAnswer NotHeldHere(string type)
    {
        lock (_lock)
        {
            if (_notHeldHereWarnedAt is { } warned && time.GetElapsedTime(warned) < NotHeldHereWarningEvery)
                return RelayChatAnswer.NotHeldHere;
            _notHeldHereWarnedAt = time.GetTimestamp();
        }

        logger.LogWarning(
            "Refused a {Type} because another API process holds the relay socket; relayed Discord runs in one API process, so its alerts fall back",
            type);
        return RelayChatAnswer.NotHeldHere;
    }

    internal static readonly TimeSpan NotHeldHereWarningEvery = TimeSpan.FromMinutes(1);

    private long? _notHeldHereWarnedAt;

    /// <summary>The open session, or the first found open within <paramref name="wait"/>; null when that passes.</summary>
    private async Task<RelaySocketSession?> SessionAsync(TimeSpan wait, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            Task opened;
            lock (_lock)
            {
                if (_session is { } open)
                    return open;
                opened = _opened.Task;
            }

            var left = wait - time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
                return null;

            try
            {
                // The socket may close again before this resumes.
                await opened.WaitAsync(left, time, ct);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
