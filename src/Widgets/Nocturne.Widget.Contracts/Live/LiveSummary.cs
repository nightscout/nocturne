using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Widget;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>Settings of a <see cref="LiveSummary"/>.</summary>
/// <param name="ClientName">How the client names itself to the data hub.</param>
public sealed record LiveSummaryOptions(string ClientName)
{
    /// <summary>How often the summary is read when no event asks for it, connected or not.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Keeps a client's summary current. It holds the data hub and the alarm hub, which fail and retry apart, and
/// reads the summary at the start, each time the data hub is joined, on each hub event, when the basal of the
/// last summary stops holding and at each poll interval. A hub event is only a cue to read: no value is taken from it.
/// </summary>
/// <remarks>
/// <para>Events are raised on a thread-pool thread, so a client with a UI must marshal them. The one exception is
/// the <see cref="ConnectionChanged"/> of a stop or a restart, which is raised on the caller's thread before the
/// method returns. A handler must return quickly and must not block on <see cref="StopAsync"/> or
/// <see cref="RestartAsync"/>.</para>
/// <para>There is one read at a time, at least <see cref="ReadSpacing"/> after the start of the last. Cues that
/// arrive meanwhile cause one more read, however many they are. A read ends after <see cref="ReadLimit"/>, so
/// that is the longest an event waits for the start of the next read.</para>
/// <para>A failed read is made again without a cue, after the waits of <see cref="LiveRetry"/> but never later than
/// the next poll, so an event whose read failed is shown by the first read that succeeds.</para>
/// </remarks>
public sealed class LiveSummary : IAsyncDisposable
{
    /// <summary>The shortest time from the start of one read to the start of the next.</summary>
    public static readonly TimeSpan ReadSpacing = TimeSpan.FromSeconds(2);

    /// <summary>When a read that has not answered counts as failed.</summary>
    public static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after the end of a basal the summary is read for the next one. The end is timed by
    /// <see cref="SummarySnapshot.Age"/>, which counts from the request and so runs ahead of the server's clock by
    /// the time the request took to arrive: a read at the end itself can reach the server before it.
    /// </summary>
    public static readonly TimeSpan BasalEndMargin = TimeSpan.FromSeconds(1);

    /// <summary>How long a stop waits for connections to close before it leaves them behind.</summary>
    public static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    /// <summary>The V4 record categories, and the v1 collections for data written in that shape.</summary>
    private static readonly string[] Collections =
        ["glucose", "care", "device", "entries", "treatments", "devicestatus"];

    private static readonly HubEvent[] DataEvents =
    [
        HubEvent.DataUpdate, HubEvent.Create, HubEvent.Update, HubEvent.Delete, HubEvent.TrackerUpdate,
        HubEvent.TrackerDefinitionUpdate,
    ];

    private readonly ILiveSummarySource _source;
    private readonly ILiveHubConnectionFactory _hubs;
    private readonly LiveSummaryOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    // Held while ReadFinished, BasalEnded and ConnectionChanged are raised, so that nothing of an ended session
    // follows the events of its end.
    private readonly Lock _gate = new();
    private volatile Session? _session;
    private SummaryRead? _lastRead;
    private bool _connected;
    private bool _disposed;

    /// <summary>Creates a stopped instance.</summary>
    public LiveSummary(
        ILiveSummarySource source,
        ILiveHubConnectionFactory hubs,
        LiveSummaryOptions options,
        TimeProvider time,
        ILogger<LiveSummary> logger)
    {
        _source = source;
        _hubs = hubs;
        _options = options;
        _time = time;
        _logger = logger;
    }

    private TimeSpan PollInterval => _options.PollInterval > ReadSpacing ? _options.PollInterval : ReadSpacing;

    /// <summary>Raised after every read, failed ones included, so that a display can age what it shows.</summary>
    public event Action<SummaryRead>? ReadFinished;

    /// <summary>
    /// Raised when the basal of the last summary stops holding (<see cref="SummarySnapshot.HeldBasal"/> is null from
    /// then on), so that a display can take it away before any read answers. The read for the next basal starts
    /// <see cref="BasalEndMargin"/> later, or is running.
    /// </summary>
    public event Action? BasalEnded;

    /// <summary>Raised for each alarm event, before the read it causes.</summary>
    public event Action<LiveAlarm>? AlarmRaised;

    /// <summary>Raised when <see cref="IsConnected"/> changes. It says nothing about the alarm hub.</summary>
    public event Action<bool>? ConnectionChanged;

    /// <summary>Whether the data hub is connected and has joined its groups.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_gate)
                return _connected;
        }
    }

    /// <summary>The last read since the start, or null when none has finished.</summary>
    public SummaryRead? LastRead
    {
        get
        {
            lock (_gate)
                return _lastRead;
        }
    }

    /// <summary>The link in use, or null while stopped. Every start and restart makes a new one.</summary>
    public LiveLink? Link => _session?.Link;

    /// <summary>Starts reading and connecting, and returns at once. Does nothing while running.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_session is null && !_disposed)
                Begin();
        }
    }

    /// <summary>Asks for a read now. Does nothing while stopped.</summary>
    public void RequestRead() => _session?.Cue();

    /// <summary>
    /// Ends both hubs, their retries and the reads, and forgets the last summary. For a sign-out. It is stopped when
    /// the method returns: no event of the ended session starts after that, and a start takes effect. The task ends
    /// when the connections are closed, at most <see cref="StopLimit"/> later.
    /// </summary>
    public Task StopAsync() => SwapAsync(start: false);

    /// <summary>
    /// Replaces the connections and forgets the last summary, for another server or other credentials. As with
    /// <see cref="StopAsync"/>, the change is made when the method returns.
    /// </summary>
    public Task RestartAsync() => SwapAsync(start: true);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
            _disposed = true;
        await StopAsync();
    }

    /// <summary>Everything up to the first await is the swap, and runs before the caller goes on.</summary>
    private async Task SwapAsync(bool start)
    {
        Session? ended;
        lock (_gate)
        {
            ended = _session;
            _session = null;
            _lastRead = null;
            SetConnected(false);

            // A handler of the event above runs on this thread, so its own start gets through the lock.
            if (start && !_disposed && _session is null)
                Begin();
        }

        if (ended is not null && !await ended.EndAsync(StopLimit))
            _logger.LogWarning("The live connections did not close within {Limit}", StopLimit);
    }

    private void Begin()
    {
        var session = new Session(_time);
        _session = session;
        var data = new LiveHubLoop("data", "/hubs/data", _source, _hubs, _time, _logger)
        {
            Listen = connection =>
            {
                foreach (var dataEvent in DataEvents)
                    connection.On(EnumWireNames<HubEvent>.Of(dataEvent), _ => session.Cue());
            },
            Join = JoinDataAsync,
            JoinedChanged = joined => OnDataJoinedChanged(session, joined),
        };
        var alarms = new LiveHubLoop("alarm", "/hubs/alarms", _source, _hubs, _time, _logger)
        {
            Listen = connection =>
            {
                foreach (var (alarmEvent, kind) in AlarmHubEvents.Kinds)
                    connection.On(EnumWireNames<HubEvent>.Of(alarmEvent), payload => OnAlarm(session, LiveAlarm.From(payload, kind)));
            },
            Join = JoinAlarmsAsync,
        };

        var poll = PollInterval;
        session.Cue();
        session.Run(
            _time.CreateTimer(_ => session.Cue(), null, poll, poll),
            data.RunAsync,
            alarms.RunAsync,
            stopping => ReadLoopAsync(session, stopping));
    }

    private async Task<bool> JoinDataAsync(
        ILiveHubConnection connection, string token, CancellationToken cancellationToken)
    {
        var authorized = await connection.InvokeAsync(
            "Authorize", new { client = _options.ClientName, token }, cancellationToken);
        return HubJson.Succeeded(authorized)
            && HubJson.Succeeded(await connection.InvokeAsync(
                "Subscribe", new { collections = Collections }, cancellationToken));
    }

    private static async Task<bool> JoinAlarmsAsync(
        ILiveHubConnection connection, string token, CancellationToken cancellationToken) =>
        HubJson.Succeeded(await connection.InvokeAsync("Subscribe", new { jwtToken = token }, cancellationToken));

    private void OnDataJoinedChanged(Session session, bool joined)
    {
        lock (_gate)
        {
            if (_session != session)
                return;
            SetConnected(joined);
        }

        // The events sent while it was not joined are lost.
        if (joined)
            session.Cue();
    }

    private void OnAlarm(Session session, LiveAlarm alarm)
    {
        // Without the lock, which a ReadFinished handler may hold: an alarm waits for no read.
        if (_session != session)
            return;

        Raise(() => AlarmRaised?.Invoke(alarm));
        session.Cue();
    }

    private void SetConnected(bool connected)
    {
        if (_connected == connected)
            return;
        _connected = connected;
        Raise(() => ConnectionChanged?.Invoke(connected));
    }

    private async Task ReadLoopAsync(Session session, CancellationToken cancellationToken)
    {
        ITimer? basalEnd = null;
        try
        {
            long? lastStart = null;
            var failures = 0;
            SummarySnapshot? latest = null;
            while (true)
            {
                using (CueBeforePoll(session, failures))
                    await session.Cues.WaitToReadAsync(cancellationToken);

                if (lastStart is { } started)
                {
                    var rest = ReadSpacing - _time.GetElapsedTime(started);
                    if (rest > TimeSpan.Zero)
                        await Task.Delay(rest, _time, cancellationToken);
                }

                session.Reading = true;
                session.Cues.TryRead(out _);
                lastStart = _time.GetTimestamp();
                var (fresh, refused) = await ReadAsync(failures > 0, latest, cancellationToken);
                session.Reading = false;
                failures = fresh is null ? failures + 1 : 0;
                latest = fresh ?? latest;
                Publish(session, fresh, refused);
                if (fresh is not null)
                {
                    basalEnd?.Dispose();
                    basalEnd = FollowBasal(session, fresh);
                }
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Summary reads stopped");
        }
        finally
        {
            basalEnd?.Dispose();
        }
    }

    /// <summary>
    /// Asks for the next read once the wait after <paramref name="failures"/> is over, unless disposed first. Null
    /// when the last read succeeded.
    /// </summary>
    private ITimer? CueBeforePoll(Session session, int failures)
    {
        if (failures == 0)
            return null;

        var wait = LiveRetry.Wait(failures, Random.Shared.NextDouble());
        return _time.CreateTimer(
            _ => session.Cue(), null, wait < PollInterval ? wait : PollInterval, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Raises <see cref="BasalEnded"/> when the basal of <paramref name="summary"/> stops holding, also during a read,
    /// and asks for a read <see cref="BasalEndMargin"/> later when the server can have a newer basal. Null when
    /// there is no basal.
    /// </summary>
    private ITimer? FollowBasal(Session session, SummarySnapshot summary)
    {
        if (summary.BasalHoldsForMills is null)
            return null;

        var ended = false;
        ITimer? timer = null;
        timer = _time.CreateTimer(_ => Step(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        WaitForEnd();
        return timer;

        // Capped, because a timer refuses a wait of more than 49 days.
        void WaitForEnd()
        {
            var left = Math.Clamp((summary.BasalHoldsForMills ?? 0) + 1.0, 0, PollInterval.TotalMilliseconds);
            timer!.Change(TimeSpan.FromMilliseconds(left), Timeout.InfiniteTimeSpan);
        }

        void Step()
        {
            if (ended)
            {
                // The answer of a running read sets a timer of its own, and its failure has its own wait.
                if (!session.Reading)
                    session.Cue();
                return;
            }

            // A timer can fire a little before its time, when a display would still find the basal held.
            if (summary.BasalHoldsForMills >= 0)
            {
                WaitForEnd();
                return;
            }

            ended = true;
            if (summary.AnsweredBeforeBasalEnd)
                timer!.Change(BasalEndMargin, Timeout.InfiniteTimeSpan);
            lock (_gate)
            {
                if (_session == session)
                    Raise(() => BasalEnded?.Invoke());
            }
        }
    }

    private async Task<(SummarySnapshot? Fresh, bool Refused)> ReadAsync(
        bool failing, SummarySnapshot? latest, CancellationToken cancellationToken)
    {
        var askedAt = _time.GetTimestamp();
        try
        {
            using var limit = new CancellationTokenSource(ReadLimit, _time);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            var raw = await _source.ReadSummaryAsync(attempt.Token).WaitAsync(attempt.Token);
            var summary = JsonSerializer.Deserialize<V4SummaryResponse>(raw, JsonSerializerOptions.Web);

            // Every summary carries the server's time. A body without it is some other document, which would
            // otherwise pass for a summary with no reading.
            return summary is { ServerMills: > 0 }
                ? (new SummarySnapshot(summary, raw, _time, askedAt, latest), false)
                : throw new JsonException("The answer is not a summary");
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            var expected = failing || cancellationToken.IsCancellationRequested;
            _logger.Log(expected ? LogLevel.Debug : LogLevel.Warning, ex, "The summary could not be read");
            return (null, AccessRefusal.Is(ex));
        }
    }

    private void Publish(Session session, SummarySnapshot? fresh, bool refused)
    {
        lock (_gate)
        {
            if (_session != session)
                return;
            var read = new SummaryRead(fresh ?? _lastRead?.Latest, fresh is not null, refused);
            _lastRead = read;
            Raise(() => ReadFinished?.Invoke(read));
        }
    }

    /// <summary>A handler that throws must not end the loop that raised the event.</summary>
    private void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "A live summary event handler failed");
        }
    }

    /// <summary>What runs between a start and a stop.</summary>
    private sealed class Session(TimeProvider time)
    {
        private readonly CancellationTokenSource _stopping = new();

        // One slot: any number of cues before a read ask for that one read.
        private readonly Channel<bool> _cues = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        private ITimer? _poll;
        private Task _loops = Task.CompletedTask;

        /// <summary>Whether a read has started and not ended.</summary>
        public volatile bool Reading;

        public LiveLink Link { get; } = new(time);

        public ChannelReader<bool> Cues => _cues.Reader;

        public void Cue() => _cues.Writer.TryWrite(true);

        public void Run(ITimer poll, params Func<CancellationToken, Task>[] loops)
        {
            _poll = poll;
            var stopping = _stopping.Token;
            _loops = Task.WhenAll(loops.Select(loop => Task.Run(() => loop(stopping))));
        }

        /// <summary>Returns false when the loops outlast <paramref name="limit"/>.</summary>
        public async Task<bool> EndAsync(TimeSpan limit)
        {
            _poll?.Dispose();
            await _stopping.CancelAsync();
            try
            {
                await _loops.WaitAsync(limit, time);
            }
            catch (TimeoutException)
            {
                return false;
            }

            _stopping.Dispose();
            return true;
        }
    }
}
