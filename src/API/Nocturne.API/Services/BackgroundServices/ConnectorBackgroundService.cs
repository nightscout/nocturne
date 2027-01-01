using Nocturne.Infrastructure.Outbound;
using System.Collections.Concurrent;
using System.Diagnostics;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Jobs;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Polls one connector for each tenant: the <see cref="IScheduledJob"/> <c>connector:&lt;id&gt;</c>,
/// whose ledger row per tenant holds when that tenant is next due.
/// </summary>
/// <typeparam name="TConfig">
/// The connector configuration type, which must extend <see cref="BaseConnectorConfiguration"/>.
/// </typeparam>
/// <remarks>
/// <para>
/// A run loads the tenant's configuration afresh through
/// <see cref="IConnectorConfigurationLoader{TConfig}"/>, syncs it when it is enabled, and comes due
/// again after <c>SyncIntervalMinutes</c>, or sooner when <see cref="GetAlignedSyncTimeAsync"/> says
/// the source has new data then. A sync that throws or times out fails the run, and the ledger
/// retries it after its backoff, capped at <see cref="ConnectorMaxBackoff"/>. A sync that returns a
/// failure comes due at the later of the interval and the same backoff, counted over the failures in
/// a row, unless current glucose arrived with it, and a configuration write starts the count again.
/// </para>
/// <para>
/// Every tenant gets a row, and most tenants never configure most connectors. A tenant with no stored
/// configuration finishes its row: only a configuration write can store one, and the write's request
/// (<see cref="RequestConfigurationRead"/>) makes the row due a minute later. A tenant whose stored
/// configuration is not usable is parked for <see cref="UnconfiguredRecheckInterval"/>, since it can
/// become usable without a write.
/// </para>
/// <para>
/// A connector on a <see cref="ConnectorSignInHold"/> keeps its interval and reads the hold on each run,
/// but does not sync, so the end of the hold needs no request.
/// </para>
/// <para>
/// A connector whose source other tenants of this process ask too comes due at its turn in the
/// <see cref="SourcePace"/>, at or after the time worked out above.
/// </para>
/// <para>
/// A tenant's row is first due at its <see cref="JobPhase"/> within <see cref="Spread"/>, and every
/// interval due time after that falls on a point of that phase (<see cref="OnPhase"/>), so the tenants
/// of one connector and the connectors of one tenant do not come due together, and a restart (which
/// reads the due times from the ledger) keeps them apart.
/// </para>
/// </remarks>
public abstract class ConnectorBackgroundService<TConfig> : IScheduledJob
    where TConfig : BaseConnectorConfiguration
{
    protected readonly ILogger Logger;

    private static readonly ConnectorRegistrationAttribute Registration =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig));

    private static readonly ConnectorNoticeName NoticeName = new(Registration.ConnectorName, Registration.DisplayName);

    /// <summary>
    /// The sensor cadence the connector declares (see
    /// <see cref="ConnectorRegistrationAttribute.SensorReadingIntervalSeconds"/>), or <c>null</c> when
    /// it declares none or no data source to find its readings by, in which case it is polled on its
    /// interval alone.
    /// </summary>
    private static readonly TimeSpan? SensorCadence =
        Registration.SensorReadingIntervalSeconds > 0 && !string.IsNullOrEmpty(Registration.DataSourceId)
            ? TimeSpan.FromSeconds(Registration.SensorReadingIntervalSeconds)
            : null;

    /// <summary>
    /// The longest a failing sync waits between attempts: shorter than the scheduler's default,
    /// since no data arrives for the tenant while it waits.
    /// </summary>
    public static readonly TimeSpan ConnectorMaxBackoff = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The last time a real-time listener's event was let through per tenant; see
    /// <see cref="RequestImmediateSync"/>.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, DateTime> _lastNudgeByTenant = new();

    private static readonly TimeSpan NudgeDebounceWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many syncs in a row returned a failure per tenant. The count is per process: each replica
    /// keeps its own, and a restart starts it again at one.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, int> _failedResultsByTenant = new();

    /// <inheritdoc cref="ConnectorRunLimits.PerTenantSyncTimeout"/>
    /// <remarks>Overridable for tests.</remarks>
    protected virtual TimeSpan PerTenantSyncTimeout => ConnectorRunLimits.PerTenantSyncTimeout;

    private readonly ConnectorSyncBudget _budget;
    private readonly IJobLedger _ledger;
    private readonly TimeProvider _timeProvider;
    private readonly ConnectorSyncMetrics? _metrics;

    /// <summary>
    /// Absent, a scheduled sync does not check for one already in flight; production supplies the
    /// singleton so a manual sync of the same tenant and connector makes the scheduled one skip.
    /// </summary>
    private readonly TenantRunGuard? _runGuard;

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>The clock the schedule and every deadline of this service run on.</summary>
    protected TimeProvider Clock => _timeProvider;

    /// <summary>
    /// Initialises a new <see cref="ConnectorBackgroundService{TConfig}"/>.
    /// </summary>
    /// <param name="budget">The process-wide budget.</param>
    /// <param name="ledger">The job ledger a configuration write or listener event makes a tenant due in.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="timeProvider">Clock the schedule is computed against.</param>
    /// <param name="nudge">Delivers configuration writes for this connector; absent, a change is noticed on the tenant's next run, which a tenant with no stored configuration never has.</param>
    /// <param name="metrics">Connector sync instruments; absent, the sync runs unmeasured.</param>
    /// <param name="runGuard">Refuses a sync for a key another run already holds; absent, no exclusion.</param>
    protected ConnectorBackgroundService(
        ConnectorSyncBudget budget,
        IJobLedger ledger,
        ILogger logger,
        TimeProvider timeProvider,
        ConnectorPollerNudge? nudge = null,
        ConnectorSyncMetrics? metrics = null,
        TenantRunGuard? runGuard = null
    )
    {
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _metrics = metrics;
        _runGuard = runGuard;
        nudge?.Subscribe(ConnectorName, RequestConfigurationRead);
    }

    /// <summary>
    /// <c>connector:&lt;id&gt;</c>, the audit endpoint a manual sync of the connector is attributed under.
    /// </summary>
    public string Name => AuditEndpoint;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan MaxBackoff => ConnectorMaxBackoff;

    /// <summary>A minute: the shortest interval a tenant can configure.</summary>
    public TimeSpan Spread => TimeSpan.FromMinutes(1);

    public bool SkipsInactiveTenants => true;

    /// <summary>
    /// Leaves slots to the other jobs while every connector's tenants are stuck against unreachable
    /// upstreams, each run held to <see cref="PerTenantSyncTimeout"/>: the cap is shared by every
    /// connector (<see cref="ConcurrencyGroup"/>), so the short jobs, the alert sweep among them, keep
    /// the slots it leaves.
    /// </summary>
    public int MaxConcurrency => 8;

    public string ConcurrencyGroup => ConnectorsGroup;

    internal const string ConnectorsGroup = "connectors";

    /// <summary>
    /// How long after a configuration write the tenant is synced: a connect flow writes its
    /// configuration several times (OAuth state, tokens, inventory, options), and the sync starts no
    /// sooner than this after the last write.
    /// </summary>
    internal static readonly TimeSpan ConfigurationSettleDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Makes the tenant due <see cref="ConfigurationSettleDelay"/> after a configuration write, which
    /// <see cref="ConnectorPollerNudge"/> delivers, whenever it was due before. A request made while
    /// the tenant's sync runs is kept, and the run that follows reads it.
    /// </summary>
    private void RequestConfigurationRead(Guid tenantId)
    {
        _failedResultsByTenant.TryRemove(tenantId, out _);
        _ = RequestAsync(tenantId, ConfigurationSettleDelay, ConfigurationRequestRetryDelays);
    }

    /// <summary>
    /// The waits before each further attempt at a configuration write's request: a tenant with no
    /// configuration stored before the write has a finished row, which nothing but this request reopens.
    /// </summary>
    internal static readonly TimeSpan[] ConfigurationRequestRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    /// <summary>
    /// Makes the tenant due now for a real-time listener's event. Events within
    /// <see cref="NudgeDebounceWindow"/> of the last one let through for the same tenant are dropped,
    /// so a burst of upstream changes costs one sync rather than one each.
    /// </summary>
    /// <param name="tenantId">The tenant to sync.</param>
    protected void RequestImmediateSync(Guid tenantId)
    {
        var now = UtcNow;
        if (_lastNudgeByTenant.TryGetValue(tenantId, out var lastNudge) && now - lastNudge < NudgeDebounceWindow)
            return;

        _lastNudgeByTenant[tenantId] = now;
        _ = RequestAsync(tenantId, TimeSpan.Zero, []);
    }

    private async Task RequestAsync(Guid tenantId, TimeSpan after, IReadOnlyList<TimeSpan> retryDelays)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await (after == TimeSpan.Zero
                    ? _ledger.RequestAsync(Name, tenantId, CancellationToken.None)
                    : _ledger.RequestAsync(Name, tenantId, after, CancellationToken.None));
                Logger.LogDebug(
                    "Sync requested for {ConnectorName} tenant {TenantId} in {After}",
                    ConnectorName, tenantId, after);
                return;
            }
            catch (Exception ex) when (attempt < retryDelays.Count)
            {
                Logger.LogWarning(
                    ex,
                    "Could not request a {ConnectorName} sync for tenant {TenantId}; trying again in {Delay}",
                    ConnectorName, tenantId, retryDelays[attempt]);
            }
            catch (Exception ex) when (retryDelays.Count == 0)
            {
                Logger.LogWarning(
                    ex,
                    "Could not request a {ConnectorName} sync for tenant {TenantId}; it syncs at its next due time",
                    ConnectorName, tenantId);
                return;
            }
            catch (Exception ex)
            {
                Logger.LogError(
                    ex,
                    "Could not request a {ConnectorName} sync for tenant {TenantId}; it syncs at its next due time, and a tenant that had no configuration stored before this write not until its configuration is written again",
                    ConnectorName, tenantId);
                return;
            }

            await Task.Delay(retryDelays[attempt], _timeProvider);
        }
    }

    /// <summary>
    /// The connector's configuration-section name; must match the name its stored health state is
    /// filed under.
    /// </summary>
    /// <seealso cref="ConnectorRegistrationAttribute.DeclaredOn"/>
    protected static string ConnectorName => Registration.ConnectorName;

    /// <summary>
    /// The audit endpoint a real-time listener's scope is attributed under, the one
    /// <c>ConnectorSyncService</c> uses for a manual sync too.
    /// </summary>
    public static string AuditEndpoint => $"connector:{Registration.ConnectorId}";

    /// <summary>
    /// How long a tenant whose stored configuration is not usable (turned off, missing a required
    /// value, or with secrets that do not decrypt) is parked. It can become usable without a
    /// configuration write: a connector default from the environment, a secret that decrypts again
    /// after a key restore, a release that reads the configuration differently. A write's request still
    /// reopens the row within a minute.
    /// </summary>
    internal static readonly TimeSpan UnconfiguredRecheckInterval = TimeSpan.FromDays(1);

    /// <summary>
    /// The earliest an aligned sync may be scheduled after the sync that produced it. Guards the
    /// source against a <see cref="GetAlignedSyncTimeAsync"/> that answers "now" on every run, which
    /// would otherwise sync the tenant back to back. Overridable for tests.
    /// </summary>
    protected virtual TimeSpan MinimumAlignedSyncSpacing => TimeSpan.FromSeconds(30);

    /// <summary>
    /// Called after each sync that brought current data to say when the tenant should next be synced, ahead of
    /// <c>SyncIntervalMinutes</c>, or <c>null</c> to leave the interval in charge. For a connector
    /// that declares a sensor cadence this is just after its next reading should reach the cloud (see
    /// <see cref="SensorSyncAlignment"/>, whose own jitter spreads it), worked out from the newest
    /// reading stored under the connector's data source; every other connector answers <c>null</c>.
    /// Overridable for tests.
    /// </summary>
    /// <param name="scopeProvider">The tenant-scoped provider the sync ran in.</param>
    /// <param name="config">The tenant's connector configuration.</param>
    /// <param name="now">The current UTC time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    protected virtual async Task<DateTime?> GetAlignedSyncTimeAsync(
        IServiceProvider scopeProvider,
        TConfig config,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (SensorCadence is not { } cadence)
            return null;

        var publisher = scopeProvider.GetService<IGlucosePublisher>();
        if (publisher is null)
            return null;

        if (await NewestReadingAsync(publisher, now, cancellationToken) is not { } reading)
            return null;

        return SensorSyncAlignment.NextSyncAt(reading.AsUtc(), cadence, now, Random.Shared.NextDouble());
    }

    /// <summary>
    /// Whether the source's newest stored reading is no older than <see cref="ConnectorMaxBackoff"/>. A
    /// count of saved readings does not say so, since every run saves the last few again. A failed read
    /// is logged and answers false, which leaves the backoff in charge.
    /// </summary>
    private async Task<bool> GlucoseIsCurrentAsync(
        IServiceProvider scopeProvider, string tenantSlug, CancellationToken cancellationToken)
    {
        if (scopeProvider.GetService<IGlucosePublisher>() is not { } publisher)
            return false;

        try
        {
            var now = UtcNow;
            return await NewestReadingAsync(publisher, now, cancellationToken) is { } newest
                   && now - newest.AsUtc() <= ConnectorMaxBackoff;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "Could not read the newest {ConnectorName} reading of tenant {TenantSlug}; backing off",
                ConnectorName, tenantSlug);
            return false;
        }
    }

    /// <summary>
    /// Whether the sync failed on a limit of the source that is short so far, which is not shown as a failed
    /// connection: the glucose is current, and the last sync that brought everything is no older than
    /// <see cref="ConnectorMaxBackoff"/> either, so data other than glucose cannot stay away unnoticed.
    /// </summary>
    /// <param name="scopeProvider">The tenant-scoped provider the sync ran in.</param>
    /// <param name="tenantSlug">Names the tenant in the log.</param>
    /// <param name="reason">What the sync says ended it.</param>
    /// <param name="wasLimited">Whether the pace saw it limited, which some connectors name otherwise.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<bool> IsShortLimitAsync(
        IServiceProvider scopeProvider, string tenantSlug, ConnectorSyncReason reason, bool wasLimited, CancellationToken ct)
    {
        if (reason != ConnectorSyncReason.RateLimited && !(wasLimited && CanHideLimit(reason)))
            return false;

        try
        {
            var health = await scopeProvider.GetRequiredService<IConnectorConfigurationService>()
                .GetHealthStateAsync(ConnectorName, ct);
            return health?.LastSuccessfulSync is { } worked
                   && UtcNow - worked.AsUtc() <= ConnectorMaxBackoff
                   && await GlucoseIsCurrentAsync(scopeProvider, tenantSlug, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "Could not read the last {ConnectorName} sync of tenant {TenantSlug} that worked; showing the limit",
                ConnectorName, tenantSlug);
            return false;
        }
    }

    /// <summary>The reasons under which a connector reports a request that got no usable answer.</summary>
    private static bool CanHideLimit(ConnectorSyncReason reason) => reason
        is ConnectorSyncReason.SignInUnavailable
        or ConnectorSyncReason.SourceUnavailable
        or ConnectorSyncReason.SourceUnreachable
        or ConnectorSyncReason.FetchFailed;

    private static Task<DateTime?> NewestReadingAsync(
        IGlucosePublisher publisher, DateTime now, CancellationToken cancellationToken) =>
        publisher.GetLatestSensorGlucoseTimestampAsync(
            Registration.DataSourceId, DeviceClockSkew.LatestCredible(now), cancellationToken);

    /// <summary>
    /// What to record as the error of a successful sync of a CGM connector that is stalled
    /// (<see cref="ConnectorDataStall"/>), or null when it is not. A failed read is logged and
    /// answers null: the sync itself succeeded, and the next one checks again.
    /// </summary>
    private async Task<string?> DataStallMessageAsync(
        IServiceProvider scopeProvider,
        string tenantSlug,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (SensorCadence is null || scopeProvider.GetService<IGlucosePublisher>() is not { } publisher)
            return null;

        try
        {
            var newest = await NewestReadingAsync(publisher, now, cancellationToken);
            if (!ConnectorDataStall.IsStalled(Registration, newest, DateTimeOffset.MinValue, now))
                return null;

            var configuredAt = (await scopeProvider.GetRequiredService<IConnectorConfigurationService>()
                .GetConfigurationAsync(ConnectorName, cancellationToken))?.LastModified ?? DateTimeOffset.MinValue;
            if (!ConnectorDataStall.IsStalled(Registration, newest, configuredAt, now))
                return null;

            var source = Registration.DisplayName;
            return newest is { } reading
                ? $"The sync works, but {source} has sent no new readings since {reading.AsUtc():yyyy-MM-dd HH:mm} UTC. Make sure that sharing is on in the sensor app."
                : $"The sync works, but {source} has sent no readings since the connector was set up. Make sure that sharing is on in the sensor app.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "Could not check {ConnectorName} for tenant {TenantSlug} for new readings",
                ConnectorName, tenantSlug);
            return null;
        }
    }

    /// <summary>
    /// How long a source has to connect one tenant's real-time listener, and to answer when one is
    /// stopped. A tenant whose source takes longer relies on polling.
    /// </summary>
    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many tenants' listeners one connector starts and stops at once.</summary>
    internal const int ConcurrentListeners = 8;

    /// <summary>
    /// Stops the listeners of the tenants that are not in <paramref name="active"/> and runs
    /// <paramref name="start"/> for each that is, on the terms of <see cref="ForEachListenerAsync"/>. The stops
    /// are queued ahead of the starts and share the limit with them. A failure of one tenant is logged and does not
    /// reach the others.
    /// </summary>
    protected Task SuperviseListenersAsync<TClient>(
        ConcurrentDictionary<Guid, TClient> clients,
        IReadOnlyList<ActiveTenant> active,
        Func<ActiveTenant, CancellationToken, Task> start,
        Func<TClient, Task> disposeAsync,
        CancellationToken cancellationToken)
    {
        var activeIds = active.Select(tenant => tenant.Id).ToHashSet();
        var stops = clients
            .Where(listener => !activeIds.Contains(listener.Key))
            .Select<KeyValuePair<Guid, TClient>, Func<CancellationToken, Task>>(
                listener => _ => StopInactiveAsync(listener.Key, listener.Value));
        var starts = active.Select<ActiveTenant, Func<CancellationToken, Task>>(
            tenant => ct => StartOrLogAsync(tenant, ct));

        return ForEachListenerAsync([.. stops, .. starts], (work, ct) => work(ct), cancellationToken);

        Task StopInactiveAsync(Guid tenantId, TClient client)
        {
            Logger.LogInformation(
                "Stopping the {ConnectorName} real-time listener for tenant {TenantId}, which is not active",
                ConnectorName, tenantId);
            return RemoveListenerAsync(clients, tenantId, client, disposeAsync);
        }

        async Task StartOrLogAsync(ActiveTenant tenant, CancellationToken ct)
        {
            try
            {
                await start(tenant, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                Logger.LogWarning(
                    ex,
                    "Unexpected error starting real-time listener for tenant {TenantSlug}",
                    tenant.Slug);
            }
        }
    }

    /// <summary>
    /// Stops every listener in <paramref name="clients"/>, on the terms of <see cref="ForEachListenerAsync"/>.
    /// </summary>
    protected Task StopListenersAsync<TClient>(
        ConcurrentDictionary<Guid, TClient> clients, Func<TClient, Task> disposeAsync) =>
        ForEachListenerAsync(
            [.. clients],
            (listener, _) => RemoveListenerAsync(clients, listener.Key, listener.Value, disposeAsync),
            CancellationToken.None);

    /// <summary>
    /// Runs <paramref name="work"/> for each of <paramref name="items"/>, <see cref="ConcurrentListeners"/> at once:
    /// in sequence, it would take the sum of the <see cref="ConnectTimeout"/> of every source that does not answer.
    /// </summary>
    private static Task ForEachListenerAsync<T>(
        IReadOnlyList<T> items, Func<T, CancellationToken, Task> work, CancellationToken cancellationToken) =>
        Parallel.ForEachAsync(
            items,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = ConcurrentListeners,
                CancellationToken = cancellationToken
            },
            async (item, ct) => await work(item, ct));

    /// <summary>
    /// Reports whether a real-time listener must be started for a tenant, evicting and disposing a
    /// tracked client that <paramref name="isAlive"/> rejects so the caller can replace it. The loss of
    /// real-time delivery is logged at the point of eviction.
    /// </summary>
    protected async Task<bool> ListenerNeedsStartAsync<TClient>(
        ConcurrentDictionary<Guid, TClient> clients,
        Guid tenantId,
        string tenantSlug,
        Func<TClient, bool> isAlive,
        Func<TClient, Task> disposeAsync)
    {
        if (!clients.TryGetValue(tenantId, out var existing))
            return true;

        if (isAlive(existing))
            return false;

        Logger.LogWarning(
            "{ConnectorName} real-time listener for tenant {TenantSlug} is no longer connected; polling only until it is re-established",
            ConnectorName, tenantSlug);
        await RemoveListenerAsync(clients, tenantId, existing, disposeAsync);
        return true;
    }

    /// <summary>What each tenant's tracked listener connected with.</summary>
    private readonly ConcurrentDictionary<Guid, ListenerTarget> _listenerTargets = new();

    /// <summary>Tracks a connected listener, unless the tenant has one.</summary>
    private protected bool TrackListener<TClient>(
        ConcurrentDictionary<Guid, TClient> clients, Guid tenantId, TClient client, ListenerTarget target)
    {
        if (!clients.TryAdd(tenantId, client))
            return false;

        _listenerTargets[tenantId] = target;
        return true;
    }

    /// <summary>
    /// Whether the tenant's tracked listener is connected with <paramref name="wanted"/>, what its stored
    /// settings say now, or null when they want no listener. One connected with anything else is stopped.
    /// Each instance reads the settings on each supervision pass, so a save reaches the listeners of every
    /// instance and not only of the one that took it.
    /// </summary>
    private protected async Task<bool> ListenerIsCurrentAsync<TClient>(
        ConcurrentDictionary<Guid, TClient> clients,
        Guid tenantId,
        string tenantSlug,
        ListenerTarget? wanted,
        Func<TClient, Task> disposeAsync)
    {
        if (!clients.TryGetValue(tenantId, out var existing))
            return false;

        if (wanted is not null && _listenerTargets.GetValueOrDefault(tenantId) == wanted)
            return true;

        Logger.LogInformation(
            "Stopping the {ConnectorName} real-time listener for tenant {TenantSlug}, as its settings changed or the source refused them",
            ConnectorName, tenantSlug);
        await RemoveListenerAsync(clients, tenantId, existing, disposeAsync);
        return false;
    }

    private async Task RemoveListenerAsync<TClient>(
        ConcurrentDictionary<Guid, TClient> clients,
        Guid tenantId,
        TClient client,
        Func<TClient, Task> disposeAsync)
    {
        if (!clients.TryRemove(new KeyValuePair<Guid, TClient>(tenantId, client)))
            return;

        _listenerTargets.TryRemove(tenantId, out _);
        try
        {
            await disposeAsync(client);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                ex,
                "Error disposing a {ConnectorName} real-time listener for tenant {TenantId}",
                ConnectorName, tenantId);
        }
    }

    /// <summary>
    /// Whether the source refused the credentials in <paramref name="config"/>, so its settings want no
    /// listener (<see cref="ConnectorSignInHold"/>). One that lost its connection would go on sending them.
    /// </summary>
    protected static async Task<bool> IsHeldAsync(
        IServiceProvider scopeProvider, TConfig config, CancellationToken ct) =>
        await scopeProvider.GetRequiredService<ConnectorSignInHold>().FindAsync(config, ct) is { InForce: true };

    /// <summary>
    /// The tenant's configured instance URL as an absolute origin, or null when the stored value
    /// cannot be read as one. A listener cannot reach an unresolvable URL and the tenant's polling
    /// path rejects it in the same words, so this reports it against the listener and leaves the
    /// caller to fall back to polling rather than raising it as an unexpected failure.
    /// </summary>
    protected string? ResolveListenerBaseUrl(string? url, string tenantSlug)
    {
        try
        {
            return ConnectorUrl.ResolveBase(url, ConnectorName);
        }
        catch (UnusableConnectorAddressException ex)
        {
            Logger.LogWarning(
                "{ConnectorName} URL for tenant {TenantSlug} cannot be resolved to an absolute http(s) URL ({Reason}), will rely on polling",
                ConnectorName, tenantSlug, ex.Message);

            return null;
        }
    }

    /// <summary>
    /// Performs a single sync operation using the connector service.
    /// Services should be resolved from the provided <paramref name="scopeProvider"/>
    /// which has the tenant context already set.
    /// </summary>
    /// <param name="scopeProvider">Tenant-scoped service provider</param>
    /// <param name="config">Per-tenant connector configuration loaded by the framework</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="progressReporter">Optional progress reporter for sync status updates</param>
    /// <returns>A SyncResult indicating success/failure and any error details</returns>
    protected abstract Task<SyncResult> PerformSyncAsync(
        IServiceProvider scopeProvider,
        TConfig config,
        CancellationToken cancellationToken,
        ISyncProgressReporter? progressReporter = null);

    /// <summary>
    /// Persists the health state for this connector to the database via <see cref="IConnectorConfigurationService"/>.
    /// Errors are swallowed and logged as warnings so that health-state failures do not abort sync.
    /// </summary>
    private async Task UpdateHealthStateAsync(
        IServiceProvider scopeProvider,
        DateTime? lastSyncAttempt = null,
        DateTime? lastSuccessfulSync = null,
        string? lastErrorMessage = null,
        ConnectorSyncReason? lastErrorReason = null,
        ConnectorFailedRead? lastErrorRead = null,
        DateTime? lastErrorAt = null,
        bool? isHealthy = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var configService = scopeProvider.GetRequiredService<IConnectorConfigurationService>();

            await configService.UpdateHealthStateAsync(
                ConnectorName,
                lastSyncAttempt,
                lastSuccessfulSync,
                lastErrorMessage,
                lastErrorReason,
                lastErrorRead,
                lastErrorAt,
                isHealthy,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                ex,
                "Failed to update health state for {ConnectorName}",
                ConnectorName
            );
        }
    }

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenant = run.RequiredTenant;

        // Waiting for a slot is not the tenant's time, so the timeout starts once one is held.
        using var slot = await AcquireSlotAsync(tenant.Slug, ct);

        using var timeout = new CancellationTokenSource(PerTenantSyncTimeout, _timeProvider);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            return await SyncAsync(run, ct, stopping.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            Logger.LogWarning(
                "{ConnectorName} sync for tenant {TenantSlug} exceeded {Timeout} and was cancelled",
                ConnectorName, tenant.Slug, PerTenantSyncTimeout);
            throw new TimeoutException(TimeoutMessage);
        }
    }

    private string TimeoutMessage => $"The {ConnectorName} sync exceeded {PerTenantSyncTimeout}.";

    /// <summary>
    /// How long a tenant may queue for a budget slot before the wait is reported. A saturated budget
    /// otherwise shows only as syncs running late.
    /// </summary>
    protected virtual TimeSpan SlotWaitWarningAfter => TimeSpan.FromSeconds(30);

    private async Task<ConnectorSyncBudget.Lease> AcquireSlotAsync(string tenantSlug, CancellationToken stoppingToken)
    {
        var started = Stopwatch.GetTimestamp();

        var acquire = _budget.AcquireAsync(stoppingToken);
        if (acquire.IsCompleted)
        {
            var fastPath = await acquire;
            _metrics?.RecordSlotWait(ConnectorName, Stopwatch.GetElapsedTime(started));
            return fastPath;
        }

        var pending = acquire.AsTask();
        while (await Task.WhenAny(pending, Task.Delay(SlotWaitWarningAfter, stoppingToken)) != pending)
        {
            Logger.LogWarning(
                "{ConnectorName} sync for tenant {TenantSlug} has waited {Waited} for a sync slot; {InFlight} of {Slots} in use",
                ConnectorName, tenantSlug, Stopwatch.GetElapsedTime(started), _budget.InFlight, _budget.Slots);
        }

        var held = await pending;
        _metrics?.RecordSlotWait(ConnectorName, Stopwatch.GetElapsedTime(started));
        return held;
    }

    private async Task<JobOutcome> SyncAsync(JobRun run, CancellationToken shutdownToken, CancellationToken stoppingToken)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var tenantSlug = run.RequiredTenant.Slug;
        var config = await run.Services.GetRequiredService<IConnectorConfigurationLoader<TConfig>>()
            .LoadForTenantAsync(stoppingToken);

        if (!config.Enabled || config.SyncIntervalMinutes <= 0)
        {
            var stored = await run.Services.GetRequiredService<IConnectorConfigurationService>()
                .GetConfigurationAsync(ConnectorName, stoppingToken);
            await UpdateNoticeOfStoppedAsync(run, config.NotSyncingReason, stored is not null, stoppingToken);
            return stored is null
                ? JobOutcome.Done
                : JobOutcome.Resume(null, run.StartedAt + UnconfiguredRecheckInterval);
        }

        var intervalDue = OnPhase(run.StartedAt, TimeSpan.FromMinutes(config.SyncIntervalMinutes), tenantId);

        // A manual sync of the same tenant and connector holds this key for its whole run. This
        // poller never waits: the manual run is already fetching this tenant's data.
        using var lease = _runGuard?.TryAcquire(tenantId, Registration.ConnectorId);
        if (_runGuard is not null && lease is null)
        {
            Logger.LogInformation(
                "{ConnectorName} sync for tenant {TenantSlug} skipped: a sync is already running",
                ConnectorName, tenantSlug);
            return JobOutcome.Resume(null, intervalDue);
        }

        var signInNotices = run.Services.GetRequiredService<IConnectorSignInNotices>();
        var holds = run.Services.GetRequiredService<ConnectorSignInHold>();
        var hold = await holds.FindAsync(config, stoppingToken);
        if (hold is { InForce: true })
        {
            Logger.LogDebug(
                "{ConnectorName} sync for tenant {TenantSlug} skipped: the source refused the sign-in ({Reason})",
                ConnectorName, tenantSlug, hold.Reason);
            await ShowWaitAsync(run.Services, hold.Reason, stoppingToken);
            if (hold.AwaitsPerson)
                await signInNotices.SendAsync(run.Services, NoticeName, run.StartedAt, stoppingToken);
            return JobOutcome.Resume(null, intervalDue);
        }

        var pace = run.Services.GetRequiredService<SourcePace>();
        var connection = new SourceConnection(tenantId, Registration.ConnectorId);
        if (pace.NotBefore(connection) is { } turn)
        {
            Logger.LogDebug(
                "{ConnectorName} sync for tenant {TenantSlug} waits for its turn at {Turn:HH:mm:ss} UTC",
                ConnectorName, tenantSlug, turn);
            return JobOutcome.Resume(null, turn);
        }

        Logger.LogDebug("Syncing {ConnectorName} for tenant {TenantSlug}", ConnectorName, tenantSlug);

        // The last failure can be of credentials that are gone, and a run that never signs in leaves it.
        var tokenCache = run.Services.GetRequiredService<IConnectorTokenCache>();
        tokenCache.SetSignInFailure(ConnectorName, tenantId, null);

        await UpdateHealthStateAsync(
            run.Services,
            lastSyncAttempt: UtcNow,
            cancellationToken: stoppingToken);

        var started = Stopwatch.GetTimestamp();
        var progressReporter = run.Services.GetService<ISyncProgressReporter>();
        SyncResult result;
        try
        {
            using var call = ConnectorCall.Enter(tenantId, config, scheduled: true);
            using var reach = PrivateAddressPermit.Enter(config.ApprovedOrigins);
            result = await PerformSyncAsync(run.Services, config, stoppingToken, progressReporter);
        }
        catch (Exception ex)
        {
            var shuttingDown = shutdownToken.IsCancellationRequested;
            var timedOut = ex is OperationCanceledException && !shuttingDown && stoppingToken.IsCancellationRequested;

            _metrics?.RecordSyncDuration(
                ConnectorName,
                ex is OperationCanceledException && shuttingDown ? "cancelled"
                    : timedOut ? "timeout"
                    : "failure",
                Stopwatch.GetElapsedTime(started));

            var refusal = tokenCache.GetSignInFailure(ConnectorName, tenantId);
            if (!await holds.StartIfRefusedAsync(config, refusal, hold))
                refusal = null;

            var retryAt = pace.RetryAt(connection);
            var reason = refusal ?? (timedOut
                ? ConnectorSyncReason.TimedOut
                : ConnectorFaults.ReasonOf(ex) ?? ConnectorSyncReason.Failed);
            if (!shuttingDown && !await IsShortLimitAsync(run.Services, tenantSlug, reason, retryAt is not null, shutdownToken))
            {
                await UpdateHealthStateAsync(
                    run.Services,
                    isHealthy: false,
                    lastErrorMessage: timedOut ? TimeoutMessage : $"{ex.GetType().Name}: {ex.Message}",
                    lastErrorReason: reason,
                    lastErrorAt: UtcNow,
                    cancellationToken: shutdownToken);
            }

            if (!shuttingDown && retryAt is { } thrownTurn)
            {
                Logger.LogWarning(
                    ex,
                    "{ConnectorName} sync for tenant {TenantSlug} failed after a limit of its source; it syncs at its next turn",
                    ConnectorName, tenantSlug);
                return JobOutcome.Resume(null, thrownTurn);
            }

            throw;
        }

        // A run that never got a token has nothing to fetch, which several connectors report as a
        // successful sync that found no data. Reading the failure here rather than in each connector
        // is what makes a connector that cannot sign in visible for all of them.
        var signInFailure = tokenCache.GetSignInFailure(ConnectorName, tenantId);

        if (!result.Success || signInFailure != null)
            await holds.StartIfRefusedAsync(config, signInFailure ?? result.Reason, hold);
        else if (hold is not null)
            await holds.EndAsync(config, stoppingToken);

        _metrics?.RecordSyncDuration(
            ConnectorName,
            result.Success && signInFailure == null ? "success" : "failure",
            Stopwatch.GetElapsedTime(started));

        if (result.Success && signInFailure == null)
        {
            Logger.LogInformation(
                "{ConnectorName} sync completed for tenant {TenantSlug}",
                ConnectorName, tenantSlug);

            var syncedAt = UtcNow;
            if (await DataStallMessageAsync(run.Services, tenantSlug, syncedAt, stoppingToken) is { } stall)
            {
                Logger.LogWarning(
                    "{ConnectorName} sync for tenant {TenantSlug} succeeded but stored no reading: {Stall}",
                    ConnectorName, tenantSlug, stall);

                await UpdateHealthStateAsync(
                    run.Services,
                    lastSuccessfulSync: syncedAt,
                    isHealthy: false,
                    lastErrorMessage: stall,
                    lastErrorReason: ConnectorSyncReason.Stalled,
                    lastErrorAt: syncedAt,
                    cancellationToken: stoppingToken);
            }
            else
            {
                await UpdateHealthStateAsync(
                    run.Services,
                    lastSuccessfulSync: syncedAt,
                    isHealthy: true,
                    lastErrorMessage: string.Empty,
                    lastErrorAt: DateTime.MinValue,
                    cancellationToken: stoppingToken);
            }

            await signInNotices.EndAsync(run.Services, NoticeName, stoppingToken);

            _failedResultsByTenant.TryRemove(tenantId, out _);
            var aligned = await AlignedSyncAtAsync(run.Services, tenantSlug, config, stoppingToken);
            return JobOutcome.Resume(null, pace.NextTurn(connection, TimeBounds.Earlier(intervalDue, aligned)));
        }

        // Distinct because the same message repeats per chunk; see
        // ConnectorConfigurationRecord.LastErrorMessageMaxLength. A failed sign-in outranks
        // whatever the run made of it, because it names the step that stopped the run.
        var errorMessage = signInFailure is { } failure
            ? SignInFailedMessage(failure)
            : (result.Errors.Count > 0
                ? string.Join("; ", result.Errors.Distinct(StringComparer.Ordinal))
                : !string.IsNullOrWhiteSpace(result.Message)
                    ? result.Message
                    : "Sync failed");

        Logger.LogWarning(
            "{ConnectorName} sync failed for tenant {TenantSlug}: {ErrorMessage}",
            ConnectorName, tenantSlug, errorMessage);

        var failureReason = signInFailure ?? result.Reason ?? ConnectorSyncReason.Failed;
        var nextTurn = pace.RetryAt(connection);
        if (!await IsShortLimitAsync(run.Services, tenantSlug, failureReason, nextTurn is not null, stoppingToken))
            await UpdateHealthStateAsync(
                run.Services,
                isHealthy: false,
                lastErrorMessage: errorMessage,
                lastErrorReason: failureReason,
                lastErrorRead: signInFailure is null ? result.FailedRead : null,
                lastErrorAt: UtcNow,
                cancellationToken: stoppingToken);

        if (ConnectorSignInNotices.NeedsPerson(signInFailure ?? result.Reason))
            await signInNotices.SendAsync(run.Services, NoticeName, run.StartedAt, stoppingToken);

        // A longer wait would only delay the readings and the alerts on them. A source that limits the
        // rate asked for the wait.
        if (signInFailure == null
            && result.Reason != ConnectorSyncReason.RateLimited
            && result.ItemsSynced.GetValueOrDefault(SyncDataType.Glucose) > 0
            && await GlucoseIsCurrentAsync(run.Services, tenantSlug, stoppingToken))
        {
            _failedResultsByTenant.TryRemove(tenantId, out _);
            return JobOutcome.Resume(
                null,
                pace.NextTurn(
                    connection,
                    TimeBounds.Earlier(intervalDue, await AlignedSyncAtAsync(run.Services, tenantSlug, config, stoppingToken))));
        }

        if (nextTurn is { } at)
            return JobOutcome.Resume(null, at);

        var failedInARow = _failedResultsByTenant.AddOrUpdate(tenantId, 1, (_, n) => n + 1);
        return JobOutcome.Resume(
            null,
            TimeBounds.Later(intervalDue, UtcNow + JobScheduler.Backoff(failedInARow, ConnectorMaxBackoff)));
    }

    /// <summary>
    /// Keeps the sign-in notice right for a connector that does not sync. Only a person's own choice ends it:
    /// settings that cannot be read for a time say nothing about the sign-in.
    /// </summary>
    private async Task UpdateNoticeOfStoppedAsync(
        JobRun run, ConnectorSyncReason? reason, bool isStored, CancellationToken ct)
    {
        var notices = run.Services.GetRequiredService<IConnectorSignInNotices>();
        if (!isStored || reason is null or ConnectorSyncReason.TurnedOff)
        {
            await notices.EndAsync(run.Services, NoticeName, ct);
            return;
        }

        // Google Health drops a grant that Google refused, or that another client was issued, so a lost grant reads
        // as not connected. Its health still names the loss, or what became of an attempt to connect again, and a
        // person who disconnects leaves it empty or with a revocation to do by hand.
        if (reason == ConnectorSyncReason.GoogleHealthNotConnected)
        {
            reason = (await run.Services.GetRequiredService<IConnectorConfigurationService>()
                .GetHealthStateAsync(ConnectorName, ct))?.LastErrorReason;
            if (reason is null or ConnectorSyncReason.GoogleHealthRevokeInGoogle)
            {
                await notices.EndAsync(run.Services, NoticeName, ct);
                return;
            }
        }

        if (!ConnectorSignInNotices.NeedsPerson(reason))
            return;

        await ShowWaitAsync(run.Services, reason.Value, ct);
        await notices.SendAsync(run.Services, NoticeName, run.StartedAt, ct);
    }

    /// <summary>
    /// Records why the connector waits as its error when its health does not name it yet: a manual sync that
    /// was refused starts a hold and records no health.
    /// </summary>
    private async Task ShowWaitAsync(IServiceProvider scopeProvider, ConnectorSyncReason reason, CancellationToken ct)
    {
        var health = await scopeProvider.GetRequiredService<IConnectorConfigurationService>()
            .GetHealthStateAsync(ConnectorName, ct);
        if (health is { IsHealthy: false } && health.LastErrorReason == reason)
            return;

        await UpdateHealthStateAsync(
            scopeProvider,
            isHealthy: false,
            lastErrorMessage: SignInFailedMessage(reason),
            lastErrorReason: reason,
            lastErrorAt: UtcNow,
            cancellationToken: ct);
    }

    private static string SignInFailedMessage(ConnectorSyncReason reason) => $"Sign-in failed: {reason}";

    /// <summary>
    /// When the connector says its source next has new data, no sooner than
    /// <see cref="MinimumAlignedSyncSpacing"/> from now, or null. A failure here is logged and costs
    /// only the alignment: the run already saved what it read, and the plain interval still stands.
    /// </summary>
    private async Task<DateTimeOffset?> AlignedSyncAtAsync(
        IServiceProvider scopeProvider,
        string tenantSlug,
        TConfig config,
        CancellationToken cancellationToken)
    {
        DateTime? aligned;
        try
        {
            aligned = await GetAlignedSyncTimeAsync(scopeProvider, config, UtcNow, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "Could not align the next {ConnectorName} sync for tenant {TenantSlug}; using the sync interval",
                ConnectorName, tenantSlug);
            return null;
        }

        if (aligned is not { } at)
            return null;

        var earliest = UtcNow + MinimumAlignedSyncSpacing;
        at = TimeBounds.Later(earliest, at);

        Logger.LogDebug(
            "{ConnectorName} next sync for tenant {TenantSlug} aligned to {AlignedAt:HH:mm:ss} UTC",
            ConnectorName, tenantSlug, at);

        return new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc));
    }

    /// <summary>
    /// The first point of the tenant's <see cref="JobPhase"/> at or after <paramref name="interval"/>
    /// from <paramref name="startedAt"/>, less two <see cref="JobScheduler.PollInterval"/>s: a run the
    /// scheduler started a poll or two late keeps its phase rather than skipping a whole step, and no
    /// run comes due sooner than that after the last.
    /// </summary>
    private DateTimeOffset OnPhase(DateTimeOffset startedAt, TimeSpan interval, Guid tenantId)
    {
        var phase = JobPhase.Of(Name, tenantId, Spread);
        var period = Spread.Ticks;
        var earliest = (startedAt + interval - 2 * JobScheduler.PollInterval - phase).UtcTicks;
        var point = (earliest + period - 1) / period * period;
        return new DateTimeOffset(point, TimeSpan.Zero) + phase;
    }
}

/// <summary>
/// Polls <typeparamref name="TService"/> on the schedule <typeparamref name="TConfig"/> configures.
/// <c>AddConnectors</c> closes this over every connector that registers a sync executor and has no
/// subclass of its own, so a connector needs no scheduling code to be polled.
/// </summary>
public class ConnectorBackgroundService<TService, TConfig>(
    ConnectorSyncBudget budget,
    IJobLedger ledger,
    ILogger<ConnectorBackgroundService<TService, TConfig>> logger,
    TimeProvider timeProvider,
    ConnectorPollerNudge? nudge = null,
    ConnectorSyncMetrics? metrics = null,
    TenantRunGuard? runGuard = null)
    : ConnectorBackgroundService<TConfig>(budget, ledger, logger, timeProvider, nudge, metrics, runGuard)
    where TService : class, IConnectorService<TConfig>
    where TConfig : BaseConnectorConfiguration
{
    protected sealed override Task<SyncResult> PerformSyncAsync(
        IServiceProvider scopeProvider,
        TConfig config,
        CancellationToken cancellationToken,
        ISyncProgressReporter? progressReporter = null)
    {
        var service = scopeProvider.GetRequiredService<TService>();
        if (service is IBackfillBudgeted budgeted)
            budgeted.BackfillBudget = ConnectorRunLimits.BackfillBudgetFor(PerTenantSyncTimeout);
        return service.SyncDataAsync(config, cancellationToken, since: null, progressReporter);
    }
}
