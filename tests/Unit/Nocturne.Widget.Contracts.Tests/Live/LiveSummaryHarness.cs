using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.Widget;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Widget.Contracts.Live;

namespace Nocturne.Widget.Contracts.Tests.Live;

/// <summary>A <see cref="LiveSummary"/> over fake hubs, a fake server and a fake clock, and what it raised.</summary>
internal sealed class LiveSummaryHarness : IAsyncDisposable
{
    public LiveSummaryHarness(TimeSpan? pollInterval = null)
    {
        Source = new FakeSource(Clock);
        Live = new LiveSummary(
            Source,
            Hubs,
            new LiveSummaryOptions("Tests") { PollInterval = pollInterval ?? TimeSpan.FromDays(30) },
            Clock,
            Log);
        Live.ReadFinished += Reads.Enqueue;
        Live.BasalEnded += () => BasalEnds.Enqueue(Live.LastRead?.Latest?.HeldBasal);
        Live.AlarmRaised += Alarms.Enqueue;
        Live.ConnectionChanged += Connections.Enqueue;
    }

    public TimerObservingClock Clock { get; } = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
    public FakeSource Source { get; }
    public FakeHubs Hubs { get; } = new();
    public RecordingLogger Log { get; } = new();
    public LiveSummary Live { get; }

    public ConcurrentQueue<SummaryRead> Reads { get; } = new();

    /// <summary>The basal a display would still find, at each end of one.</summary>
    public ConcurrentQueue<V4BasalStatus?> BasalEnds { get; } = new();

    public ConcurrentQueue<LiveAlarm> Alarms { get; } = new();
    public ConcurrentQueue<bool> Connections { get; } = new();

    public double? ShownSgv => Live.LastRead?.Latest?.Summary.Current?.Sgv;

    /// <summary>Moves the clock a second at a time until the condition holds.</summary>
    public Task AdvanceUntilAsync(string description, Func<bool> condition) =>
        Eventually.UntilAsync(description, condition, eachStep: () => Clock.Advance(TimeSpan.FromSeconds(1)));

    /// <summary>Starts, joins both hubs and lets the reads that causes finish.</summary>
    public async Task ConnectAsync()
    {
        Live.Start();
        await AdvanceUntilAsync(
            "both hubs to be joined and a read to finish",
            () => Live.IsConnected && Hubs.Alarm.Any(h => h.Joined) && Live.LastRead is not null);
        await SettleAsync();
    }

    public async Task SettleAsync()
    {
        for (var i = 0; i < 4; i++)
        {
            Clock.Advance(LiveSummary.ReadSpacing);
            await Task.Delay(20);
        }
    }

    public ValueTask DisposeAsync() => Live.DisposeAsync();
}

internal sealed class FakeSource(FakeTimeProvider clock) : ILiveSummarySource
{
    private int _running;
    private int _mostRunning;

    public LiveSession? Session { get; set; } = new("https://one.example", "token-1");

    /// <summary>Stands in for the server's answer when set.</summary>
    public Func<Task<string>>? Answer { get; set; }

    public V4GlucoseReading? Current { get; set; } = new() { Sgv = 120, Mills = 0 };

    public V4BasalStatus? Basal { get; set; }

    public V4BasalInjectionStatus? BasalInjection { get; set; }

    public V4LoopStatus? Loop { get; set; }

    public V4AlarmState? Alarm { get; set; }

    public bool AlarmKnown { get; set; } = true;

    public ConcurrentQueue<DateTimeOffset> Starts { get; } = new();

    public int MostRunning => _mostRunning;

    public Task<LiveSession?> GetSessionAsync(CancellationToken cancellationToken) => Task.FromResult(Session);

    public async Task<string> ReadSummaryAsync(CancellationToken cancellationToken)
    {
        var running = Interlocked.Increment(ref _running);
        if (running > _mostRunning)
            _mostRunning = running;
        Starts.Enqueue(clock.GetUtcNow());
        try
        {
            return Answer is { } answer ? await answer() : Body();
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    public string Body() => JsonSerializer.Serialize(new V4SummaryResponse
    {
        ServerMills = clock.GetUtcNow().ToUnixTimeMilliseconds(),
        Current = Current,
        Basal = Basal,
        BasalInjection = BasalInjection,
        Loop = Loop,
        Alarm = Alarm,
        AlarmKnown = AlarmKnown,
    });
}

internal sealed class FakeHubs : ILiveHubConnectionFactory
{
    private readonly ConcurrentQueue<FakeHub> _made = new();

    public volatile bool DataUp = true;
    public volatile bool AlarmUp = true;
    public volatile bool CloseHangs;

    /// <summary>The hub methods that answer <c>success: false</c>.</summary>
    public ConcurrentDictionary<string, bool> Refused { get; } = new();

    /// <summary>Awaited before each connection is made.</summary>
    public Task Connecting { get; set; } = Task.CompletedTask;

    /// <summary>Awaited before each hub method answers.</summary>
    public Task Answering { get; set; } = Task.CompletedTask;

    public List<FakeHub> Data => _made.Where(h => h.Url.EndsWith("/hubs/data", StringComparison.Ordinal)).ToList();

    public List<FakeHub> Alarm => _made.Where(h => h.Url.EndsWith("/hubs/alarms", StringComparison.Ordinal)).ToList();

    public List<FakeHub> All => _made.ToList();

    public ILiveHubConnection Create(string url, Func<Task<string?>> accessToken)
    {
        var hub = new FakeHub(this, url, accessToken);
        _made.Enqueue(hub);
        return hub;
    }

    public bool IsUp(string url) => url.EndsWith("/hubs/data", StringComparison.Ordinal) ? DataUp : AlarmUp;
}

internal sealed class FakeHub(FakeHubs hubs, string url, Func<Task<string?>> accessToken) : ILiveHubConnection
{
    private readonly ConcurrentDictionary<string, Action<JsonElement>> _handlers = new();
    private readonly TaskCompletionSource<Exception?> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Url { get; } = url;
    public Func<Task<string?>> AccessToken { get; } = accessToken;
    public volatile bool StartAsked;
    public volatile bool Started;
    public volatile bool JoinAsked;
    public volatile bool Joined;
    public volatile bool Disposed;
    public volatile string? JoinToken;

    public Task<Exception?> Closed => _closed.Task;

    public void On(string eventName, Action<JsonElement> handler) => _handlers[eventName] = handler;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var connecting = hubs.Connecting;
        StartAsked = true;
        await connecting;
        if (!hubs.IsUp(Url))
            throw new HttpRequestException("The server is down");
        Started = true;
    }

    public async Task<JsonElement> InvokeAsync(string method, object argument, CancellationToken cancellationToken)
    {
        var answering = hubs.Answering;
        JoinAsked = true;
        await answering;
        var sent = JsonSerializer.SerializeToElement(argument);
        if (sent.TryGetProperty("token", out var token) || sent.TryGetProperty("jwtToken", out token))
            JoinToken = token.GetString();

        var success = !hubs.Refused.ContainsKey(method);
        if (success && method == "Subscribe")
            Joined = true;
        return JsonSerializer.SerializeToElement(new { success });
    }

    public void Raise(string eventName, object payload) =>
        _handlers[eventName](JsonSerializer.SerializeToElement(payload));

    public void Drop() => _closed.TrySetResult(new IOException("The connection was lost"));

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return hubs.CloseHangs ? new ValueTask(new TaskCompletionSource().Task) : ValueTask.CompletedTask;
    }
}

internal sealed class RecordingLogger : ILogger<LiveSummary>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Text)> _lines = new();

    public IReadOnlyList<string> Warnings =>
        _lines.Where(l => l.Level == LogLevel.Warning).Select(l => l.Text).ToList();

    public IReadOnlyList<string> All => _lines.Select(l => l.Text).ToList();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _lines.Enqueue((logLevel, $"{formatter(state, exception)} {exception?.Message}"));
}
