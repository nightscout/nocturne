using Microsoft.Extensions.Options;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Demo;
using Nocturne.Services.Demo.Configuration;

namespace Nocturne.Services.Demo.Services;

/// <summary>
/// Current state of the demo data service lifecycle.
/// </summary>
public enum DemoServiceState
{
    Stopped,
    Provisioning,
    Running,
    Paused,
}

/// <summary>
/// Background service that provisions the demo tenant, regenerates its historical data when
/// <see cref="ShouldRegenerateOnStartup"/> says so, on the reset schedule and on request, returns the clinic persona's
/// views and rules to their seeds on the visitor reset schedule, and continuously generates real-time entries at
/// configured intervals. The people of the demo clinic are seeded through the API too, beside the realtime stream, and
/// the API's live feed carries them on.
/// All data persistence is performed via HTTP calls to the Nocturne API.
/// </summary>
/// <remarks>
/// A regeneration holds the loop only until the host's seed has stored its newest day, which the API writes first
/// (<see cref="RegenerateAsync"/>). The rest of the history and the people are followed beside the realtime stream
/// (<see cref="StartFollowing"/>), so the dashboard is current within seconds of a reset however long the seed runs.
/// </remarks>
public class DemoDataHostedService : BackgroundService
{
    private readonly ILogger<DemoDataHostedService> _logger;
    private readonly DemoModeConfiguration _config;
    private readonly IDemoDataGenerator _generator;
    private readonly DemoServiceHealthCheck _healthCheck;
    private readonly DemoApiClient _apiClient;
    private readonly TimeProvider _time;

    private volatile DemoServiceState _state = DemoServiceState.Stopped;
    private volatile bool _looping;
    private Task _following = Task.CompletedTask;
    private CancellationTokenSource? _followingStop;
    private TaskCompletionSource _resumeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _requested;

    private const int StaleAfterMissedReadings = 3;

    internal const int RegenerationRequested = 1;
    private const int ResumeRequested = 2;

    public DemoServiceState State => _state;

    public DemoDataHostedService(
        DemoApiClient apiClient,
        IOptions<DemoModeConfiguration> config,
        IDemoDataGenerator generator,
        DemoServiceHealthCheck healthCheck,
        TimeProvider time,
        ILogger<DemoDataHostedService> logger
    )
    {
        _apiClient = apiClient;
        _logger = logger;
        _config = config.Value;
        _generator = generator;
        _healthCheck = healthCheck;
        _time = time;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.Enabled)
        {
            _logger.LogInformation("Demo mode is disabled, service will not run");
            return;
        }

        // Provision the demo tenant
        _state = DemoServiceState.Provisioning;
        var tenantState = await RetryAsync(_apiClient.ProvisionAsync, 10, "Provision", stoppingToken);
        if (tenantState == null)
        {
            _logger.LogError("Failed to provision demo tenant after retries, service will not run");
            _state = DemoServiceState.Stopped;
            return;
        }

        _state = DemoServiceState.Running;
        _looping = true;
        ((DemoDataGenerator)_generator).IsRunning = true;

        try
        {
            var reset = new ResetResult(tenantState.LastResetAt, ResetFailed: false);
            var follow = Follow.PeopleOnly;
            // The API makes the next reset due as a reset starts and clears it as that one succeeds. A time left by an
            // earlier reset schedule reads the same and costs one reset.
            var resetUnfinished = tenantState.NextResetAt <= UtcNow;
            if (!resetUnfinished && await TryReadRunningSeedAsync(stoppingToken) is { } running)
            {
                _logger.LogInformation("Following the demo seed still running");
                follow = follow with { Host = await AwaitNewestDayAsync(() => Task.FromResult(running), stoppingToken) };
            }
            else
            {
                var history = await RetryAsync(TryReadGlucoseHistoryAsync, 5, "Glucose history read", stoppingToken);
                if (resetUnfinished || ShouldRegenerateOnStartup(_config, UtcNow, reset.LastResetUtc, history))
                {
                    (reset, follow) = await RegenerateAsync(stoppingToken);
                }
                else if (history?.Newest is { } newest)
                {
                    _logger.LogInformation(
                        "Keeping the existing demo data, last reading at {LatestReading}", newest.TimestampUtc);
                    _generator.SeedCurrentGlucose(newest.Mgdl);
                }
                else
                {
                    _logger.LogWarning("Could not read the demo glucose history, keeping the existing data");
                }
            }

            var nextVisitorResetUtc = NextVisitorResetDue(_config, tenantState.NextVisitorResetAt, UtcNow);
            if (tenantState.NextVisitorResetAt is null && nextVisitorResetUtc is { } firstVisitorReset)
                await RecordNextVisitorResetAsync(firstVisitorReset, stoppingToken);

            var generationInterval = TimeSpan.FromMinutes(_config.IntervalMinutes);
            var nextGenerationUtc = UtcNow.Add(generationInterval);
            var nextResetUtc = NextResetAfter(reset);

            async Task RunTickAsync(Func<Task> tick)
            {
                try
                {
                    await tick();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Demo data generation service is stopping");
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, stoppingToken))
                {
                    _logger.LogError(ex, "Error generating demo data");
                    var failedAt = UtcNow;
                    var retryAt = failedAt.Add(generationInterval);
                    nextGenerationUtc = DeferIfDue(nextGenerationUtc, failedAt, retryAt);
                    nextResetUtc = DeferIfDue(nextResetUtc, failedAt, retryAt);
                    nextVisitorResetUtc = DeferIfDue(nextVisitorResetUtc, failedAt, retryAt);
                }
            }

            async Task RegenerateInTickAsync()
            {
                var (regenerated, followed) = await RegenerateAsync(stoppingToken);
                nextResetUtc = NextResetAfter(regenerated);
                StartFollowing(followed, stoppingToken);
            }

            await RunTickAsync(() => GenerateAndPostEntryAsync(stoppingToken));
            StartFollowing(follow, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                var resumed = Volatile.Read(ref _resumeSignal).Task;
                var wake = Volatile.Read(ref _wake).Task;
                var request = Interlocked.Exchange(ref _requested, 0);
                if (request != 0)
                {
                    if (_state == DemoServiceState.Stopped)
                    {
                        _logger.LogInformation("Ignoring a regeneration requested as the demo service stopped");
                        continue;
                    }

                    await RunTickAsync(RegenerateInTickAsync);
                    if ((request & ResumeRequested) != 0)
                        Resume();
                    continue;
                }

                var delay = _state != DemoServiceState.Running
                    ? Timeout.InfiniteTimeSpan
                    : DelayUntilNextWake(UtcNow, nextGenerationUtc, nextResetUtc, nextVisitorResetUtc);
                BeforeWait?.Invoke();
                await SleepAsync(delay, wake, resumed, stoppingToken);
                if (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Demo data generation service is stopping");
                    break;
                }

                if (wake.IsCompleted || _state != DemoServiceState.Running)
                    continue;

                await RunTickAsync(async () =>
                {
                    var now = UtcNow;

                    if (nextResetUtc is { } resetDue && now >= resetDue)
                    {
                        await RegenerateInTickAsync();
                        now = UtcNow;
                    }

                    if (nextVisitorResetUtc is { } visitorResetDue && now >= visitorResetDue)
                    {
                        nextVisitorResetUtc = await ResetVisitorStateAndRecordAsync(stoppingToken);
                        now = UtcNow;
                    }

                    if (now >= nextGenerationUtc)
                    {
                        await GenerateAndPostEntryAsync(stoppingToken);
                        nextGenerationUtc = now.Add(generationInterval);
                    }
                });
            }
        }
        finally
        {
            _looping = false;
            try
            {
                await _following;
            }
            catch (OperationCanceledException)
            {
            }

            _healthCheck.IsHealthy = false;
            ((DemoDataGenerator)_generator).IsRunning = false;
            _state = DemoServiceState.Stopped;
        }
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// A start regenerates when forced, when the periodic reset fell due while the service was
    /// down, when the tenant has no readings, when the newest reading is old enough that carrying
    /// on from now would leave a visible gap, or when the history does not reach back
    /// <see cref="DemoModeConfiguration.BackfillDays"/> less a day before the last reset, which means
    /// the seed after that reset failed or was cut short: the seed writes its newest day first.
    /// Otherwise it keeps the data, so a redeploy neither rewrites the whole backfill nor restarts
    /// the reset schedule. A null <paramref name="history"/> could not be read and keeps the data,
    /// because a failed read must never wipe fresh data. A seed still running is followed instead
    /// of asking this, since its history has a gap until it ends.
    /// </summary>
    internal static bool ShouldRegenerateOnStartup(
        DemoModeConfiguration config,
        DateTime now,
        DateTime? lastResetUtc,
        GlucoseHistory? history)
    {
        if (config.ClearOnStartup || config.RegenerateOnStartup)
            return true;

        if (NextResetDue(config, lastResetUtc) is { } due && now >= due)
            return true;

        if (history is null)
            return false;

        if (history is not { Oldest: { } oldest, Newest: { } newest })
            return true;

        var interval = TimeSpan.FromMinutes(config.IntervalMinutes);
        if (now - newest.TimestampUtc > interval * StaleAfterMissedReadings)
            return true;

        var reach = TimeBounds.Longer(TimeSpan.FromDays(config.BackfillDays - 1), interval);
        return lastResetUtc is { } reset && oldest.TimestampUtc > reset - reach;
    }

    /// <summary>
    /// The periodic reset is due one reset interval after the last one, which the API records on
    /// the demo tenant, so the schedule survives a restart. A tenant with no recorded reset is due
    /// at once. Null when periodic resets are off.
    /// </summary>
    internal static DateTime? NextResetDue(DemoModeConfiguration config, DateTime? lastResetUtc) =>
        config.ResetIntervalMinutes > 0
            ? (lastResetUtc ?? DateTime.MinValue).AddMinutes(config.ResetIntervalMinutes)
            : null;

    /// <summary>
    /// The visitor reset is due when the API's record says, so the schedule survives a restart, and one visitor reset
    /// interval from now when it records none. Null when visitor resets are off.
    /// </summary>
    internal static DateTime? NextVisitorResetDue(DemoModeConfiguration config, DateTime? recorded, DateTime now) =>
        config.VisitorResetIntervalMinutes > 0
            ? recorded ?? now.AddMinutes(config.VisitorResetIntervalMinutes)
            : null;

    /// <summary>
    /// The time of a step that was due when a tick failed moves to <paramref name="retryAt"/>, so a step that fails at
    /// once is not tried again at once. A step not yet due keeps its time.
    /// </summary>
    internal static DateTime DeferIfDue(DateTime due, DateTime now, DateTime retryAt) => due <= now ? retryAt : due;

    /// <inheritdoc cref="DeferIfDue(DateTime, DateTime, DateTime)"/>
    internal static DateTime? DeferIfDue(DateTime? due, DateTime now, DateTime retryAt) =>
        due is { } at ? DeferIfDue(at, now, retryAt) : null;

    internal static TimeSpan DelayUntilNextWake(
        DateTime now,
        DateTime nextGenerationUtc,
        DateTime? nextResetUtc,
        DateTime? nextVisitorResetUtc)
    {
        var nextWakeUtc = nextGenerationUtc;
        foreach (var due in new[] { nextResetUtc, nextVisitorResetUtc })
            nextWakeUtc = TimeBounds.Earlier(nextWakeUtc, due);

        var delay = nextWakeUtc - now;
        return TimeBounds.Longer(delay, TimeSpan.Zero);
    }

    /// <summary>
    /// Pauses real-time data generation. The service remains provisioned.
    /// </summary>
    public void Pause()
    {
        if (_state == DemoServiceState.Running)
        {
            _state = DemoServiceState.Paused;
            _logger.LogInformation("Demo service paused");
        }
    }

    /// <summary>
    /// Resumes real-time data generation after a pause.
    /// </summary>
    public void Resume()
    {
        if (_state == DemoServiceState.Paused)
        {
            _state = DemoServiceState.Running;
            // Signal the paused loop to continue
            _resumeSignal.TrySetResult();
            _resumeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _logger.LogInformation("Demo service resumed");
        }
    }

    /// <summary>
    /// Resets the demo tenant via the API, clearing its data and configuration.
    /// </summary>
    public async Task WipeAsync(CancellationToken ct)
    {
        _logger.LogInformation("Resetting demo tenant");
        await _apiClient.ResetAsync(ct);
        _logger.LogInformation("Demo tenant reset complete");
    }

    /// <summary>
    /// Stops the demo service and marks it as inactive.
    /// </summary>
    public void Stop()
    {
        Pause();
        _state = DemoServiceState.Stopped;
        _healthCheck.IsHealthy = false;
        ((DemoDataGenerator)_generator).IsRunning = false;
        _logger.LogInformation("Demo service stopped");
    }

    /// <summary>
    /// Asks the loop to reset the demo and seed it again, as the reset schedule does, and returns at once.
    /// </summary>
    /// <returns>False when no loop will run it (<see cref="WhyNoLoop"/>), which leaves everything as it was.</returns>
    public bool RequestRegeneration() => Request(RegenerationRequested);

    /// <summary>
    /// Pauses real-time data generation and asks the loop to regenerate, resuming once the newest day of the host's
    /// seed is stored. Returns at once.
    /// </summary>
    /// <inheritdoc cref="RequestRegeneration" path="/returns"/>
    public bool Reconfigure()
    {
        if (WhyNoLoop is not null)
            return false;

        _logger.LogInformation("Reconfiguring demo service (wipe + regenerate + resume)");
        Pause();
        return Request(RegenerationRequested | ResumeRequested);
    }

    /// <summary>Why no loop will take a request: none is running, or the service was stopped. Null while one will.</summary>
    public string? WhyNoLoop =>
        _looping ? (_state == DemoServiceState.Stopped ? "The demo service is stopped." : null)
        : !_config.Enabled ? "Demo mode is disabled, so the demo service runs no loop."
        : _state == DemoServiceState.Provisioning ? "The demo tenant is still being provisioned. Try again once it is."
        : "The demo service is not running: the demo tenant could not be provisioned, or the service is shutting down.";

    private bool Request(int request)
    {
        if (WhyNoLoop is not null)
            return false;

        Publish(request);
        return true;
    }

    /// <summary>
    /// Hands <paramref name="request"/> to the loop and wakes it. The loop drops it when the service has stopped
    /// by then, so a stop between <see cref="Request"/>'s check and this call regenerates nothing.
    /// </summary>
    internal void Publish(int request)
    {
        Interlocked.Or(ref _requested, request);
        Interlocked.Exchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
    }

    /// <summary>
    /// Invoked in the loop once it has chosen how long to wait and before it waits: the point where a resume
    /// or a request can land between the loop reading the state and waiting.
    /// </summary>
    internal Action? BeforeWait { get; set; }

    /// <summary>
    /// Waits <paramref name="delay"/>, or less when a request wakes the loop (<paramref name="wake"/>) or a resume does
    /// (<paramref name="resumed"/>). Both are read before the loop reads the state, so a resume that lands after that
    /// read completes the one waited on.
    /// </summary>
    private async Task SleepAsync(TimeSpan delay, Task wake, Task resumed, CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        await Task.WhenAny(Task.Delay(delay, _time, stop.Token), wake, resumed);
        await stop.CancelAsync();
    }

    /// <summary>
    /// Resets the demo and requests the host's seed, returning once the seed's newest day is stored; the rest of it
    /// and the people are for <see cref="StartFollowing"/>. A failed reset seeds nothing, so a new backfill never
    /// lands over data the reset did not delete. Stops following an earlier regeneration, whose seeds the reset
    /// replaces.
    /// </summary>
    /// <returns>The reset the next periodic one is measured from, and what to follow.</returns>
    private async Task<(ResetResult Reset, Follow Follow)> RegenerateAsync(CancellationToken cancellationToken)
    {
        var startedAt = UtcNow;
        if (_followingStop is { } previous)
            await previous.CancelAsync();

        _logger.LogInformation("Regenerating demo data - resetting the tenant first");
        try
        {
            await _apiClient.ResetAsync(cancellationToken);
        }
        catch (Exception ex) when (DemoApiFailure.Is(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to reset the demo tenant, not seeding over its data");
            return (new ResetResult(startedAt, ResetFailed: true), Follow.PeopleOnly);
        }

        var lastResetUtc = (await _apiClient.GetStatusAsync(cancellationToken))?.LastResetAt ?? startedAt;
        var host = await AwaitNewestDayAsync(
            () => _apiClient.RequestSeedAsync(_config.BackfillDays, cancellationToken), cancellationToken);
        return (new ResetResult(lastResetUtc, ResetFailed: false), new Follow(startedAt, host, lastResetUtc));
    }

    /// <summary>
    /// Waits for the host's seed <paramref name="seed"/> gives to store its newest day, then continues the realtime
    /// stream from the newest reading. A seed that fails is not fatal: realtime ticks keep building a live chart
    /// even without history. The filter keeps real shutdown cancellation propagating, but an HttpClient timeout
    /// (TaskCanceledException with an uncancelled token) must not fault ExecuteAsync or be mistaken for shutdown.
    /// </summary>
    /// <returns>The seed to follow to its end, or null when it failed.</returns>
    private async Task<DemoSeedStatus?> AwaitNewestDayAsync(Func<Task<DemoSeedStatus>> seed, CancellationToken cancellationToken)
    {
        DemoSeedStatus? status;
        try
        {
            status = await seed();
            await _apiClient.WaitForNewestDayAsync(status, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogError(ex, "Failed to seed the demo sample set");
            status = null;
        }

        if ((await TryReadGlucoseHistoryAsync(cancellationToken))?.Newest is { } newest)
            _generator.SeedCurrentGlucose(newest.Mgdl);
        return status;
    }

    /// <summary>
    /// The host's seed the API's job is still running, as after a restart during a regeneration; null when none is
    /// or its status cannot be read, which leaves it to the job.
    /// </summary>
    private async Task<DemoSeedStatus?> TryReadRunningSeedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var status = await _apiClient.GetSeedStatusAsync(person: null, cancellationToken);
            return status.Pending ? status : null;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to follow the demo seed still running");
            return null;
        }
    }

    /// <summary>
    /// Follows <paramref name="follow"/> beside the realtime stream rather than in it, so the host's chart takes no
    /// gap for as long as the seeds run. A run still going finishes first and this one follows it, because a reset may
    /// have wiped what that run already seeded; <see cref="RegenerateAsync"/> stops it first.
    /// </summary>
    private void StartFollowing(Follow follow, CancellationToken stoppingToken)
    {
        var previous = _following;
        var previousStop = _followingStop;
        var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _followingStop = stop;
        _following = Task.Run(
            async () =>
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                previousStop?.Dispose();
                await FollowAsync(follow, stop.Token);
            },
            CancellationToken.None);
    }

    /// <summary>
    /// Follows the host's seed to its end and records the next reset from it, then seeds each person of the demo
    /// clinic who is not yet seeded; the API keeps the live feed running for those it seeds. A seed that fails is left
    /// to the API's seed job, and the rest are still seeded. Last, logs the regeneration's time, so it covers every seed.
    /// </summary>
    private async Task FollowAsync(Follow follow, CancellationToken cancellationToken)
    {
        if (follow.Host is { } host)
        {
            try
            {
                await _apiClient.WaitForSeedAsync(person: null, host, cancellationToken);
                _logger.LogInformation("Seeded the demo sample set of the host via API");
                if (follow.ResetAt is { } resetAt)
                    await RecordNextResetAsync(resetAt, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                _logger.LogError(ex, "Failed to seed the demo sample set");
            }
        }

        foreach (var person in DemoClinic.People)
        {
            try
            {
                await _apiClient.SeedPersonAsync(person.Key, DemoClinic.PersonBackfillDays, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                _logger.LogError(ex, "Failed to seed demo clinic person {Person}", person.Key);
            }
        }

        if (follow.StartedAt is { } startedAt)
            _logger.LogInformation("Completed demo data regeneration in {Duration}", UtcNow - startedAt);
    }

    /// <summary>
    /// Records the next periodic reset, measured from <paramref name="lastResetUtc"/>, once the seed after that reset
    /// finished. A failed seed records nothing; <see cref="NextResetAfter"/> decides when it is tried again.
    /// </summary>
    private async Task RecordNextResetAsync(DateTime lastResetUtc, CancellationToken cancellationToken)
    {
        if (NextResetDue(_config, lastResetUtc) is not { } nextResetUtc)
            return;

        try
        {
            await _apiClient.UpdateStatusAsync(nextResetAt: nextResetUtc, ct: cancellationToken);
        }
        catch (Exception ex) when (DemoApiFailure.Is(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to update demo status after reset");
        }
    }

    /// <summary>
    /// The next periodic reset, or one generation interval after a reset that failed, periodic resets on or off: a
    /// failed reset may have deleted part of the history or all of it, which only the seed after a good reset brings back.
    /// A seed that failed after a good reset is not retried this way, because the retry would wipe the realtime
    /// readings taken since.
    /// </summary>
    private DateTime? NextResetAfter(ResetResult reset) =>
        reset.ResetFailed ? UtcNow.AddMinutes(_config.IntervalMinutes) : NextResetDue(_config, reset.LastResetUtc);

    /// <param name="LastResetUtc">The reset the next periodic one is measured from.</param>
    /// <param name="ResetFailed">Whether a regeneration's reset failed.</param>
    private readonly record struct ResetResult(DateTime? LastResetUtc, bool ResetFailed);

    /// <summary>What <see cref="FollowAsync"/> follows.</summary>
    /// <param name="StartedAt">When the regeneration it completes started; null for none, which logs nothing.</param>
    /// <param name="Host">The host's seed to follow to its end; null for none.</param>
    /// <param name="ResetAt">The reset that seed follows, from which the next one is recorded; null to record none.</param>
    private sealed record Follow(DateTime? StartedAt, DemoSeedStatus? Host, DateTime? ResetAt)
    {
        public static readonly Follow PeopleOnly = new(null, null, null);
    }

    /// <summary>
    /// Runs the visitor reset, then records the next one an interval from now, whether or not this one succeeded, so a
    /// failing reset is retried on the schedule rather than in a loop.
    /// </summary>
    /// <returns>When the next visitor reset is due.</returns>
    private async Task<DateTime> ResetVisitorStateAndRecordAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _apiClient.ResetVisitorStateAsync(cancellationToken);
        }
        catch (Exception ex) when (DemoApiFailure.Is(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to reset the clinic persona's views and rules");
        }

        var next = UtcNow.AddMinutes(_config.VisitorResetIntervalMinutes);
        await RecordNextVisitorResetAsync(next, cancellationToken);
        return next;
    }

    private async Task RecordNextVisitorResetAsync(DateTime nextVisitorResetUtc, CancellationToken cancellationToken)
    {
        try
        {
            await _apiClient.UpdateStatusAsync(nextVisitorResetAt: nextVisitorResetUtc, ct: cancellationToken);
        }
        catch (Exception ex) when (DemoApiFailure.Is(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to record the next visitor reset");
        }
    }

    private async Task<GlucoseHistory?> TryReadGlucoseHistoryAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _apiClient.GetGlucoseHistoryAsync(cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to read the demo glucose history");
            return null;
        }
    }

    private async Task GenerateAndPostEntryAsync(CancellationToken cancellationToken)
    {
        var entry = _generator.GenerateCurrentEntry();

        _logger.LogInformation(
            "Demo data: Generated entry SGV={Sgv}, Direction={Direction}",
            entry.Sgv,
            entry.Direction
        );

        await _apiClient.PostCurrentEntryAsync(entry, cancellationToken);

        var treatments = _generator.GenerateCurrentTreatments(entry).ToList();
        if (treatments.Count > 0)
        {
            await _apiClient.PostCurrentTreatmentsAsync(treatments, cancellationToken);
        }

        var deviceStatus = _generator.GenerateCurrentDeviceStatus(entry, treatments);
        await _apiClient.PostDeviceStatusAsync(deviceStatus, cancellationToken);
    }

    private async Task<T?> RetryAsync<T>(
        Func<CancellationToken, Task<T?>> attempt,
        int maxAttempts,
        string operation,
        CancellationToken ct)
        where T : class
    {
        var delay = TimeSpan.FromSeconds(2);

        for (var i = 1; i <= maxAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (await attempt(ct) is { } result)
                return result;

            if (i == maxAttempts)
                break;

            _logger.LogWarning(
                "{Operation} attempt {Attempt}/{MaxAttempts} failed, retrying in {Delay}",
                operation, i, maxAttempts, delay);

            try
            {
                await Task.Delay(delay, _time, ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            // Exponential backoff capped at 30 seconds
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
        }

        return null;
    }
}
