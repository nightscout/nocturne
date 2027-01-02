using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Every <see cref="Interval"/>, keeps an active tenant's alert lifecycle moving where no reading
/// arrives to move it:
/// </summary>
/// <remarks>
/// <list type="number">
///   <item>Finish the work an excursion's opening or close still owes (<see cref="ActOnOwedTransitionsAsync"/>).</item>
///   <item>Close excursions whose hysteresis window has elapsed.</item>
///   <item>Close the excursion of a rule that is off (<see cref="CloseDisabledRulesAsync"/>).</item>
///   <item>Check snoozed instances for smart-snooze extension or re-fire.</item>
///   <item>Check each enabled rule's condition for a version that cannot be evaluated, and its channels for a level 0 with none that sends (<see cref="IUnevaluableRuleNotice"/>).</item>
///   <item>Close the excursion of a rule that cannot be read once its notice has stood for the hold bound (<see cref="CloseUnreadableRulesPastTheHoldBoundAsync"/>).</item>
///   <item>Tell the owners of each channel of an enabled rule that does not send (<see cref="IAlertChannelNotice"/>).</item>
///   <item>Archive a clock-anomaly notification once no stored reading is ahead of the clock (<see cref="IClockAnomalyNotice.NeedsReadingReport"/>).</item>
///   <item>Evaluate every enabled rule against a newest reading no evaluation completed for (<see cref="EvaluateLostReadingAsync"/>).</item>
///   <item>Evaluate rules with a wall-clock-sensitive condition (<see cref="RuleTrees.ReferencesWallClock"/>), and rules over the target range where it can have moved (<see cref="RuleTrees.FollowsTargetRange"/>).</item>
///   <item>Run periodic auto-resolve for excursions whose conditions don't depend on the latest reading.</item>
///   <item>Silence and release alerts that supersede one another (<see cref="IAlertSupersessionCheck"/>), send the repeats that are due (<see cref="IAlertRepeatCheck"/>), then the alerts Do Not Disturb no longer mutes (<see cref="IMutedAlertCheck"/>).</item>
///   <item>Fall back from chat sends with no status or that failed, and send fallbacks never sent (<see cref="FallBackFromSilentSendsAsync"/>).</item>
///   <item>Fail chat deliveries still pending past <see cref="ChatBotProvider.ReportBound"/> (<see cref="FailUnreportedChatDeliveriesAsync"/>).</item>
///   <item>Send again the failed chat deliveries whose next try is due (<see cref="IChatRetryCheck"/>).</item>
///   <item>Send again the relay notices a fallback channel did not take (<see cref="IRelayNoticeOutbox"/>).</item>
/// </list>
/// The wall-clock pass evaluates every such rule of the tenant, so it runs after the cheap,
/// time-critical passes rather than delaying them. A pass that throws does not stop the passes
/// after it; the run then fails with the first error, and is retried after <see cref="SweepMaxBackoff"/>.
/// An inactive tenant's row is not claimed (<see cref="SkipsInactiveTenants"/>), so a site turned on again is swept at
/// once: no reading has to arrive for its signal-loss alerts, snoozes, repeats and owed openings.
/// <para>
/// The job keeps three facts per tenant in memory, <see cref="_wallClock"/>, <see cref="_lostReported"/> and
/// <see cref="_evaluatedWithoutBattery"/>, and none is a write or a notification. A restart, or a run in
/// another replica, reads the first again from the database, the same wall-clock verdict. The second only
/// keeps a log line to once per reading, so such a run logs once more. The third only saves evaluations, so
/// such a run evaluates each of its rules once more.
/// </para>
/// </remarks>
/// <seealso cref="AlertOrchestrator"/>
/// <seealso cref="ExcursionTracker"/>
public sealed class AlertSweepJob(ILogger<AlertSweepJob> logger) : IScheduledJob
{
    internal const string JobName = "alert-sweep";

    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A failing run is retried at the sweep's own cadence, since any wait longer than that holds back
    /// the tenant's snooze re-fires, hysteresis closes and signal-loss alerts.
    /// </summary>
    internal static readonly TimeSpan SweepMaxBackoff = Interval;

    /// <summary>
    /// Per tenant, <see cref="RuleTrees.ReferencesWallClock"/>, <see cref="RuleTrees.WaitsForNextChange"/>,
    /// <see cref="RuleTrees.FollowsTargetRange"/> and <see cref="RuleTrees.FollowsUploaderBattery"/> per enabled rule, kept while the rule's body and
    /// auto-resolve configuration are unchanged, so a rule is asked about, and a failure reported, once per
    /// version rather than every run.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<Guid, WallClockVerdict>> _wallClock = new();

    /// <summary>
    /// Per tenant with no recent uploader battery level, the rules the sweep evaluated since it lapsed, so
    /// one that no hold marks is not evaluated every run for as long as the phone is silent.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, HashSet<Guid>> _evaluatedWithoutBattery = new();

    private sealed record WallClockVerdict(
        AlertConditionType Type,
        string Params,
        bool AutoResolveEnabled,
        string? AutoResolveParams,
        string OnUnknown,
        bool References,
        bool WaitsForNextChange,
        bool FollowsTargetRange,
        bool FollowsUploaderBattery);

    /// <summary>
    /// Per tenant, the reading <see cref="EvaluateLostReadingAsync"/> last logged, so a reading
    /// whose evaluation keeps failing is logged once rather than every run.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, EvaluatedReading> _lostReported = new();

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan MaxBackoff => SweepMaxBackoff;

    public TimeSpan Spread => Interval;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var sweep = new Sweep(
            run.Services, run.Services.GetRequiredService<IAlertRepository>(), tenantId, run.StartedAt.UtcDateTime,
            run.Services.GetRequiredService<AlertRuleDecisions>().BeginRead());
        Exception? failed = null;
        foreach (var (pass, what) in new (Func<Sweep, CancellationToken, Task>, string)[]
                 {
                     (ActOnOwedTransitionsAsync, "finishing owed transitions"),
                     (CloseHysteresisWindowsAsync, "closing hysteresis windows"),
                     (CloseDisabledRulesAsync, "closing excursions of rules that are off"),
                     (CheckSnoozedInstancesAsync, "checking snoozed instances"),
                     (CheckRuleConditionsAsync, "checking rule conditions"),
                     (CloseUnreadableRulesPastTheHoldBoundAsync, "closing excursions of rules that cannot be read"),
                     (CheckAlertChannelsAsync, "checking alert channels"),
                     (CheckClockAnomaliesAsync, "checking clock-anomaly notifications"),
                     (EvaluateLostReadingAsync, "evaluating a reading no evaluation completed for"),
                     (EvaluateWallClockRulesAsync, "evaluating wall-clock rules"),
                     (CheckHeldRulesAsync, "checking held rules"),
                     (EndHoldBacksOfRulesNotEvaluatedAsync, "ending hold-backs of rules that are not evaluated"),
                     (EvaluateAutoResolveAsync, "evaluating auto-resolve"),
                     (CheckSupersessionAsync, "checking superseded alerts"),
                     (CheckRepeatsAsync, "sending due repeats"),
                     (CheckMutedAlertsAsync, "sending alerts Do Not Disturb no longer mutes"),
                     (FallBackFromSilentSendsAsync, "falling back from chat sends that did not deliver"),
                     (FailUnreportedChatDeliveriesAsync, "failing chat deliveries the bot never reported"),
                     (RetryChatDeliveriesAsync, "sending failed chat deliveries again"),
                     (SendRelayNoticesAsync, "sending the relay notices that are due"),
                 })
        {
            try
            {
                await pass(sweep, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Error {Pass} for tenant {TenantId}", what, tenantId);
                failed ??= ex;
            }
        }

        if (failed is not null)
            ExceptionDispatchInfo.Throw(failed);

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }

    /// <summary>One run's tenant, its scope and its clock.</summary>
    private sealed class Sweep(
        IServiceProvider services, IAlertRepository repository, Guid tenantId, DateTime now, ReadStart read)
    {
        private TenantAlertContext? _tenant;
        private EnabledAlertRules? _enabledRules;
        private Task<RuleChannelStates>? _channelStates;
        private AlertReadingSelection? _selection;
        private UsableReading? _usable;
        private bool _readingReported;
        private (Guid ReadingId, DateTime At, ReadingTrend Trend)? _trend;

        public IServiceProvider Services => services;

        public IAlertRepository Repository => repository;

        public Guid TenantId => tenantId;

        public DateTime Now => now;

        /// <summary>
        /// The run's place in the read order, taken before it read anything, so a rule a write's
        /// evaluation decided since is not decided again from what the run read before it
        /// (<see cref="AlertRuleDecisions"/>).
        /// </summary>
        public long ReadAt => read.Sequence;

        /// <summary>The tenant's alert context, read once and only by a run that needs it.</summary>
        public async Task<TenantAlertContext> TenantAsync(CancellationToken ct) =>
            _tenant ??= await repository.GetTenantAlertContextAsync(tenantId, ct)
                        ?? throw new InvalidOperationException($"Tenant {tenantId} has no alert context.");

        /// <summary>The tenant's enabled rules and those it cannot read, read once per run.</summary>
        public async Task<EnabledAlertRules> ReadEnabledRulesAsync(CancellationToken ct) =>
            _enabledRules ??= await repository.ReadEnabledRulesAsync(ct);

        /// <summary>
        /// The channels of the tenant's readable enabled rules and whether each sends, read once per
        /// run. A failed load of the channels is kept too, so the passes that need it fail alike
        /// without reading again; a failed read of the rules is not, as <see cref="ReadEnabledRulesAsync"/> keeps none.
        /// </summary>
        public async Task<RuleChannelStates> ChannelStatesAsync(CancellationToken ct)
        {
            var rules = await EnabledRulesAsync(ct);
            return await (_channelStates ??= LoadChannelStatesAsync(rules, ct));
        }

        private Task<RuleChannelStates> LoadChannelStatesAsync(IReadOnlyList<AlertRuleSnapshot> rules, CancellationToken ct) =>
            RuleChannelStates.LoadAsync(
                [.. rules.Select(r => r.Id)],
                services.GetRequiredService<IAlertRuleRepository>(),
                tenantId,
                now,
                services.GetRequiredService<ITenantMembershipRepository>(),
                services.GetRequiredService<INocturneDbContextFactory>(),
                services.GetRequiredService<IRelayChannelGate>(),
                ct);

        /// <summary>The tenant's enabled rules that can be read, read once per run.</summary>
        public async Task<IReadOnlyList<AlertRuleSnapshot>> EnabledRulesAsync(CancellationToken ct) =>
            (await ReadEnabledRulesAsync(ct)).Rules;

        /// <summary>The reading the tenant's alert contexts are built from (<see cref="AlertReadings"/>), read once per run.</summary>
        public async Task<AlertReadingSelection> SelectionAsync(CancellationToken ct) =>
            _selection ??= await AlertReadings.SelectAsync(services.GetRequiredService<ICanonicalGlucoseService>(), read.Now, ct);

        /// <summary>Whether <see cref="SelectionAsync"/> is still the reading a run would select.</summary>
        public async Task<bool> SelectionStandsAsync(CancellationToken ct)
        {
            var decided = (await SelectionAsync(ct)).Selected;
            var stored = (await AlertReadings.SelectAsync(services.GetRequiredService<ICanonicalGlucoseService>(), read.Now, ct)).Selected;
            return (decided?.Id, decided?.Timestamp, decided?.Mgdl).Equals((stored?.Id, stored?.Timestamp, stored?.Mgdl));
        }

        /// <summary>What <see cref="SelectionAsync"/> gives an alert context, looked for once per run.</summary>
        public async Task<UsableReading> UsableAsync(CancellationToken ct)
        {
            if (_usable is not null) return _usable;
            var selected = (await SelectionAsync(ct)).Selected;
            return _usable = await AlertReadings.UsableAsync(
                services.GetRequiredService<ICanonicalGlucoseService>(), selected,
                selected is null ? (await TenantAsync(ct)).LastReadingAt : null, ct);
        }

        /// <summary>
        /// Reports <see cref="SelectionAsync"/> to <see cref="IClockAnomalyNotice"/> the first time a
        /// pass measures from it, and never again in the run.
        /// </summary>
        public async Task ReportReadingAsync(ILogger logger, CancellationToken ct)
        {
            if (_readingReported) return;
            var selection = await SelectionAsync(ct);
            _readingReported = true;
            await services.GetRequiredService<IClockAnomalyNotice>().ReportReadingIsolatedAsync(selection, read.Now, logger, ct);
        }

        /// <summary>The rules <see cref="EvaluateLostReadingAsync"/> evaluated in this run.</summary>
        public HashSet<Guid> EvaluatedByBackstop { get; } = [];

        /// <summary>
        /// The trend of <paramref name="reading"/>, read once per run: the snooze and wall-clock
        /// contexts both measure the same usable reading.
        /// </summary>
        public async Task<ReadingTrend> TrendOfAsync(SensorGlucose reading, CancellationToken ct)
        {
            if (_trend is { } kept && kept.ReadingId == reading.Id && kept.At == reading.Timestamp)
                return kept.Trend;

            var trend = await ReadingTrend.ForAsync(reading, services.GetRequiredService<ICanonicalGlucoseService>(), ct);
            _trend = (reading.Id, reading.Timestamp, trend);
            return trend;
        }
    }

    /// <summary>
    /// How long after the work of an opening or close was last taken up the sweep takes it up
    /// again. The evaluation that made the transition takes it up as it commits it and normally
    /// settles it within seconds, so only work whose taker died, or failed, is this old.
    /// </summary>
    internal static readonly TimeSpan OwedTransitionLease = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Finishes the work each opening or close still owes once its <see cref="OwedTransitionLease"/>
    /// has run out: a process that died, or a handler that threw, after the transition committed
    /// (docs/alerts/engine-semantics.md §7). The first run after a start is the start's pass, since
    /// the ledger finds the tenant's run overdue. Each is taken up first
    /// (<see cref="IAlertRepository.TakeUpOwedTransitionAsync"/>), so of two sweeps one acts, and a
    /// handler still running past the lease can be overlapped: its pending sends may then go twice.
    /// </summary>
    /// <remarks>
    /// An opening is dispatched while its excursion is open, acknowledged or not: an acknowledgement
    /// can be an acknowledge-all made for another alarm, and must not consume an alert nobody
    /// received. Exactly two cutoffs settle it without a send, since an alert for a condition that
    /// has ended misleads: the excursion has closed (checked again under the instance lock,
    /// <see cref="IAlertRepository.EnsureInstanceAsync"/>), or the rule is disabled or deleted. An
    /// enabled rule whose stored row cannot be read keeps its opening owed, taken up again each
    /// lease, until one of the two applies. A close is finished whatever its age. A handler that
    /// throws leaves its work owed and stops the pass; the work it took up waits out a new lease,
    /// so the next run goes on with the rest.
    /// </remarks>
    private async Task ActOnOwedTransitionsAsync(Sweep sweep, CancellationToken ct)
    {
        var owed = await sweep.Repository.GetOwedTransitionsAsync(sweep.Now - OwedTransitionLease, ct);
        if (owed.Count == 0) return;

        var resolutionHandler = sweep.Services.GetRequiredService<IExcursionResolutionHandler>();
        var openedHandler = sweep.Services.GetRequiredService<IExcursionOpenedHandler>();
        var enabled = await sweep.ReadEnabledRulesAsync(ct);
        var rules = enabled.Rules.ToDictionary(r => r.Id);
        var unreadable = enabled.Unreadable.Select(r => r.Id).ToHashSet();
        SensorContext? context = null;

        foreach (var transition in owed)
        {
            if (!await sweep.Repository.TakeUpOwedTransitionAsync(
                    transition.ExcursionId, transition.Kind, transition.TakenUpAt, sweep.Now, ct))
                continue;

            if (transition.Kind == ExcursionTransitionType.ExcursionClosed)
            {
                logger.LogWarning(
                    "Finishing the close of excursion {ExcursionId}, which its evaluation left unfinished",
                    transition.ExcursionId);
                await resolutionHandler.HandleClosedAsync(
                    new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, transition.ExcursionId, OwedAt: sweep.Now),
                    sweep.TenantId, ct);
                continue;
            }

            if (transition.EndedAt is null && unreadable.Contains(transition.AlertRuleId))
            {
                logger.LogWarning(
                    "Excursion {ExcursionId} opened without being dispatched, and its rule {AlertRuleId} cannot be read; it stays owed",
                    transition.ExcursionId, transition.AlertRuleId);
                continue;
            }

            if (transition.EndedAt is not null || !rules.TryGetValue(transition.AlertRuleId, out var rule))
            {
                logger.LogWarning(
                    "Excursion {ExcursionId} opened without being dispatched and has since closed or lost its rule; it is not sent",
                    transition.ExcursionId);
                if (transition.EndedAt is not null)
                    await resolutionHandler.CloseAgainIfEndedAsync(transition.ExcursionId, sweep.TenantId, ct);
                await sweep.Repository.SettleTransitionAsync(transition.ExcursionId, transition.Kind, sweep.Now, ct);
                continue;
            }

            context ??= await OwedDispatchContextAsync(sweep, owed, rules, ct);
            // One that Do Not Disturb holds back is taken up again each lease until it ends.
            logger.Log(
                DndSuppressionGate.SuppressingScope(rule, context.ActiveDndScopes) is null ? LogLevel.Warning : LogLevel.Debug,
                "Dispatching excursion {ExcursionId} of rule {AlertRuleId}, which its evaluation opened without finishing its dispatch",
                transition.ExcursionId, rule.Id);
            await openedHandler.HandleOpenedAsync(
                rule, transition.ExcursionId, sweep.Now, context, sweep.TenantId, late: true, metBy: [], callerCloses: false, ct);
        }
    }

    /// <summary>
    /// The context a late dispatch is built from (<see cref="CurrentContextAsync"/>), so the payload
    /// never presents an old value or the dispatch time as a current reading. Enriched for the owed
    /// rules, which gives the Do Not Disturb scopes active now.
    /// </summary>
    private async Task<SensorContext> OwedDispatchContextAsync(
        Sweep sweep,
        IReadOnlyList<OwedTransition> owed,
        IReadOnlyDictionary<Guid, AlertRuleSnapshot> rules,
        CancellationToken ct)
    {
        var owedRules = owed
            .Select(t => rules.GetValueOrDefault(t.AlertRuleId))
            .OfType<AlertRuleSnapshot>()
            .DistinctBy(r => r.Id)
            .ToList();
        return await sweep.Services.GetRequiredService<ISensorContextEnricher>().EnrichAsync(
            await CurrentContextAsync(sweep, ct), owedRules, ct);
    }

    /// <summary>
    /// Runs <see cref="IAlertSupersessionCheck"/>, so a release the close of an alert did not finish,
    /// or a silence an edit of the relation changed, is acted on within a run. It runs after every
    /// pass that can close an excursion or resume one from hysteresis.
    /// </summary>
    private static Task CheckSupersessionAsync(Sweep sweep, CancellationToken ct) =>
        sweep.Services.GetRequiredService<IAlertSupersessionCheck>().CheckAsync(ct);

    /// <summary>
    /// Runs <see cref="IAlertRepeatCheck"/> after the supersession check, so an alert that check
    /// silences is not sent again.
    /// </summary>
    private static Task CheckRepeatsAsync(Sweep sweep, CancellationToken ct) =>
        sweep.Services.GetRequiredService<IAlertRepeatCheck>().CheckAsync(ct);

    /// <summary>
    /// Runs <see cref="IMutedAlertCheck"/> after the repeats, since a repeat that is due sends a muted
    /// alert itself, and after every pass that can close an excursion.
    /// </summary>
    private async Task CheckMutedAlertsAsync(Sweep sweep, CancellationToken ct) =>
        await sweep.Services.GetRequiredService<IMutedAlertCheck>()
            .CheckAsync(await sweep.EnabledRulesAsync(ct), token => CurrentContextAsync(sweep, token), ct);

    /// <summary>
    /// Closes excursions whose hysteresis window has elapsed, so a window still expires when no
    /// evaluation arrives. Routes through the tracker (single owner of
    /// <c>AlertTrackerState.ActiveExcursionId</c>, and of the window check) and the shared
    /// resolution handler so resolution_reason="hysteresis" is stamped, pending deliveries
    /// expire, and <c>alert_resolved</c> broadcasts — same close pathway the orchestrator's
    /// per-reading hysteresis-expiry uses.
    /// </summary>
    private async Task CloseHysteresisWindowsAsync(Sweep sweep, CancellationToken ct)
    {
        var excursions = await sweep.Repository.GetExcursionsInHysteresisAsync(ct);
        if (excursions.Count == 0) return;

        var tracker = sweep.Services.GetRequiredService<IExcursionTracker>();
        var resolutionHandler = sweep.Services.GetRequiredService<IExcursionResolutionHandler>();
        var closedCount = 0;

        foreach (var excursion in excursions)
        {
            try
            {
                var transition = await tracker.CloseElapsedHysteresisAsync(excursion.AlertRuleId, ct);
                if (transition.Type == ExcursionTransitionType.ExcursionClosed)
                {
                    await resolutionHandler.HandleClosedAsync(transition, sweep.TenantId, ct);
                    closedCount++;
                }
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex,
                    "Error closing hysteresis excursion {ExcursionId} for rule {AlertRuleId}",
                    excursion.Id, excursion.AlertRuleId);
            }
        }

        if (closedCount > 0)
        {
            logger.LogInformation("Closed {Count} excursions in hysteresis", closedCount);
        }
    }

    /// <summary>
    /// Finishes turning a rule off (<see cref="AlertRuleRetirement.CloseDisabledAsync"/>): the writer
    /// closes the rule's excursion after it saved the rule, so a close that failed, or a process that
    /// stopped between the two, leaves it open, where it stays listed and can silence other rules.
    /// Evaluation, auto-resolve and the hold bound read only rules that are on, so nothing else ends it.
    /// </summary>
    private async Task CloseDisabledRulesAsync(Sweep sweep, CancellationToken ct)
    {
        foreach (var ruleId in await sweep.Repository.GetDisabledRulesWithOpenExcursionAsync(ct))
        {
            try
            {
                logger.LogInformation(
                    "Alert rule {AlertRuleId} is off and holds an open excursion; closing it", ruleId);
                await sweep.Services.GetRequiredService<AlertRuleRetirement>()
                    .CloseDisabledAsync([ruleId], sweep.TenantId, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex,
                    "Closing the excursion of alert rule {AlertRuleId}, which is off, failed; the next run tries again", ruleId);
            }
        }
    }

    /// <summary>
    /// Decides each snoozed instance whose snooze has lapsed through the engine
    /// (docs/alerts/engine-semantics.md §6.5): from the rule's snooze policy, the stored count, the
    /// excursion's state and the tenant's recent readings, and, when the engine asks for them, the
    /// rule's snooze conditions evaluated against a context built from the tenant's fresh canonical
    /// reading. An extension is written only while the snooze still holds the lapse the sweep read and
    /// the readings it was decided from are still the newest (<see cref="ReadingsStandAsync"/>); with
    /// newer ones it stays lapsed, and the next run decides it from them.
    /// Anything else hands the instance to <see cref="IAlertSnoozeService.ResumeAsync"/>, which ends
    /// the snooze and re-notifies if the alert still stands. A resume that fails before it ends the
    /// snooze leaves it lapsed for the next run, which decides it again.
    /// </summary>
    private async Task CheckSnoozedInstancesAsync(Sweep sweep, CancellationToken ct)
    {
        var now = sweep.Now;
        var instances = await sweep.Repository.GetExpiredSnoozedInstancesAsync(now, ct);
        if (instances.Count == 0) return;

        logger.LogDebug("Processing {Count} expired snoozed instances", instances.Count);

        var lifecycle = sweep.Services.GetRequiredService<ExcursionLifecycle>();
        var readings = await LoadRecentReadingsAsync(sweep, ct);
        Lazy<Task<SensorContext?>> conditionsContext = new(() => BuildSnoozeContextAsync(sweep, instances, ct));

        foreach (var instance in instances)
        {
            bool extended;
            try
            {
                extended = await ExtendLapseAsync(sweep, lifecycle, instance, readings, conditionsContext, ct);
            }
            catch (Exception ex) when (ex is RustAlertEngineException || StoreFailure.Is(ex))
            {
                logger.LogError(
                    ex, "Failed to decide the lapsed snooze on alert instance {InstanceId}; the next run decides it",
                    instance.InstanceId);
                continue;
            }

            if (!extended)
                await ResumeAsync(sweep.Services, instance.InstanceId, ct);
        }

        logger.LogInformation("Processed {Count} expired snoozed instances", instances.Count);
    }

    /// <summary>
    /// Whether the engine extends <paramref name="instance"/>'s lapsed snooze, writing the extension
    /// when the snooze still holds the lapse the sweep read. One another run or a new snooze ended or
    /// replaced first counts as decided, and is left as it is, as is one whose readings a newer one has
    /// replaced. An engine or store failure throws, and
    /// the caller leaves the lapse for the next run rather than resume on a decision nobody made
    /// (docs/alerts/engine-semantics.md §6.5.5).
    /// </summary>
    private async Task<bool> ExtendLapseAsync(
        Sweep sweep,
        ExcursionLifecycle lifecycle,
        SnoozedInstanceSnapshot instance,
        List<RustTrendReading> readings,
        Lazy<Task<SensorContext?>> conditionsContext,
        CancellationToken ct)
    {
        var now = sweep.Now;
        var tracker = ExcursionLifecycle.Tracker(
            open: instance.ExcursionEndedAt is null,
            instance.HysteresisStartedAt,
            instance.AcknowledgedAt,
            instance.SnoozedUntil,
            instance.SnoozeCount,
            now);
        var lapse = new RustLifecycleAction
        {
            Type = RustLifecycleActionType.SnoozeLapsed,
            ClientConfiguration = instance.ClientConfiguration,
            ConditionType = AlertConditionTypeNames.ToWireString(instance.ConditionType),
            ConditionParams = PayloadOf(instance.ConditionParams),
            Readings = readings,
        };

        var response = lifecycle.Act(tracker, lapse, now);
        if (response.MalformedPolicy)
        {
            logger.LogWarning(
                "Snooze configuration for rule {RuleId} is partly unreadable; unreadable fields use their defaults",
                instance.AlertRuleId);
        }
        if (response.Transition!.Type == RustLifecycleOutcome.ConditionsNeeded)
        {
            var conditions = await EvaluateSnoozeConditionsAsync(
                sweep.Services, instance, await conditionsContext.Value, ct);
            response = lifecycle.Act(tracker, lapse with { Conditions = conditions }, now);
        }

        if (response.Transition!.Type == RustLifecycleOutcome.SnoozeExtended)
        {
            if (!await ReadingsStandAsync(sweep, readings, ct))
            {
                logger.LogInformation(
                    "The readings the extension of alert instance {InstanceId} was decided from are no longer the newest; the next run decides its lapsed snooze",
                    instance.InstanceId);
                return true;
            }
            var post = response.Tracker!;
            if (await sweep.Repository.ExtendLapsedSnoozeAsync(
                    instance.InstanceId, instance.SnoozedUntil, post.SnoozedUntil!.Value, post.SnoozeCount, now, ct))
                logger.LogInformation(
                    "Smart snooze extended instance {InstanceId} until {SnoozedUntil} (count: {Count}, reason: {Reason})",
                    instance.InstanceId, post.SnoozedUntil, post.SnoozeCount, response.Transition.Lapse);
            else
                logger.LogInformation(
                    "The lapsed snooze on alert instance {InstanceId} was ended or replaced by another run or a new snooze; not extended",
                    instance.InstanceId);
            return true;
        }

        logger.LogInformation(
            "Snooze lapsed for instance {InstanceId} (count: {Count}, outcome: {Outcome}, reason: {Reason})",
            instance.InstanceId, instance.SnoozeCount, response.Transition.Type,
            response.Transition.Lapse ?? response.Transition.Refusal?.ToString());
        return false;
    }

    /// <summary>A stored body the engine reads; one that is not JSON goes as none, which no gate applies to.</summary>
    private static JsonElement? PayloadOf(string conditionParams)
    {
        try
        {
            return RustEnvelopeMapper.ParseJson(conditionParams);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ends a lapsed snooze through <see cref="IAlertSnoozeService.ResumeAsync"/>, which re-notifies
    /// when the alert still stands. One instance's failure is logged, not rethrown, so the rest of the
    /// tenant's pass still runs.
    /// </summary>
    private async Task ResumeAsync(IServiceProvider services, Guid instanceId, CancellationToken ct)
    {
        try
        {
            await services.GetRequiredService<IAlertSnoozeService>().ResumeAsync(instanceId, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Failed to resume alert instance {InstanceId} after its snooze lapsed", instanceId);
        }
    }

    /// <summary>
    /// Whether the readings an extension was decided from, <paramref name="readings"/> for the trend and
    /// the run's selected one for the snooze conditions, are still what the store gives. It is asked just
    /// before the extension is written: the pass reads both once for every lapsed snooze, and an alert
    /// sent for an earlier one can take as long as its slowest channel.
    /// </summary>
    private static async Task<bool> ReadingsStandAsync(
        Sweep sweep, List<RustTrendReading> readings, CancellationToken ct) =>
        await sweep.SelectionStandsAsync(ct)
        && (await ReadRecentReadingsAsync(sweep, ct)).SequenceEqual(readings);

    /// <summary>
    /// The readings a snooze's trend is judged on: while the run reads the primary CGM, the recent readings of that one
    /// alone (<see cref="RecentReadings.Of"/>).
    /// </summary>
    private static async Task<List<RustTrendReading>> ReadRecentReadingsAsync(Sweep sweep, CancellationToken ct)
    {
        var canonical = sweep.Services.GetRequiredService<ICanonicalGlucoseService>();
        var bound = AlertReadings.Bound(sweep.Now);
        var selection = await sweep.SelectionAsync(ct);
        var since = sweep.Now - RustAlertEngine.SnoozeTrendHistory();
        if (selection is { OfPrimary: true, Selected: { } primary })
            return RecentReadings.Of(primary, await canonical.GetStreamSeriesAsync(primary, since, ct))
                .Select(p => new RustTrendReading(p.At, p.Mgdl))
                .ToList();

        return (await canonical.GetRecentAsync(since, ct))
            .Where(r => r.Timestamp <= bound)
            .Select(r => new RustTrendReading(
                r.Timestamp, double.IsFinite(r.Mgdl) && AlertReadings.HasValue(r) ? r.Mgdl.ToDecimal() : null))
            .ToList();
    }

    private async Task<List<RustTrendReading>> LoadRecentReadingsAsync(Sweep sweep, CancellationToken ct)
    {
        try
        {
            return await ReadRecentReadingsAsync(sweep, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Failed to load recent glucose for snooze evaluation on tenant {TenantId}", sweep.TenantId);
            return [];
        }
    }

    /// <summary>
    /// Context for snooze conditions (<see cref="CurrentContextAsync"/>), enriched for every lapsed
    /// instance's stored conditions. With a stale value, or a newest reading with none, a
    /// <c>threshold</c> or <c>trend</c> condition reads unknown, which ends the snooze.
    /// </summary>
    private async Task<SensorContext?> BuildSnoozeContextAsync(
        Sweep sweep,
        IEnumerable<SnoozedInstanceSnapshot> instances,
        CancellationToken ct)
    {
        var enricher = sweep.Services.GetRequiredService<ISensorContextEnricher>();

        // Each instance's conditions become a synthetic composite{and, conditions} rule so
        // RuleDataNeeds.Walk sees what to enrich; rule identity is not used during enrichment.
        var syntheticRules = new List<AlertRuleSnapshot>();
        foreach (var instance in instances)
        {
            if (SmartSnoozeConditions.StoredConditions(instance.ClientConfiguration) is not { } conditions
                || conditions.GetArrayLength() == 0)
                continue;
            syntheticRules.Add(new AlertRuleSnapshot(
                instance.AlertRuleId,
                sweep.TenantId,
                "<snooze>",
                AlertConditionType.Composite,
                SmartSnoozeConditions.AndBody(conditions),
                AlertRuleSeverity.Info,
                "{}",
                0,
                AutoResolveEnabled: false,
                AutoResolveParams: null));
        }

        try
        {
            return await enricher.EnrichAsync(await CurrentContextAsync(sweep, ct), syntheticRules, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Failed to enrich sensor context for snooze evaluation on tenant {TenantId}", sweep.TenantId);
            return null;
        }
    }

    /// <summary>
    /// The rule's stored snooze conditions evaluated as one <c>composite{and}</c>: unknown when there
    /// is no context or the evaluation fails, which the engine reads as not extending.
    /// </summary>
    private async Task<RustSnoozeConditionsResult> EvaluateSnoozeConditionsAsync(
        IServiceProvider services,
        SnoozedInstanceSnapshot instance,
        SensorContext? enrichedContext,
        CancellationToken ct)
    {
        if (enrichedContext is null
            || SmartSnoozeConditions.StoredConditions(instance.ClientConfiguration) is not { } conditions)
            return RustSnoozeConditionsResult.Unknown;

        var engine = services.GetRequiredService<IAlertEvaluationEngine>();
        try
        {
            return await engine.EvaluateSnoozeAsync(instance.AlertRuleId, conditions, enrichedContext, ct)
                ? RustSnoozeConditionsResult.Met
                : RustSnoozeConditionsResult.NotMet;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Snooze conditions evaluation failed for instance {InstanceId}", instance.InstanceId);
            return RustSnoozeConditionsResult.Unknown;
        }
    }

    /// <summary>
    /// Periodic counterpart to the orchestrator's per-reading auto-resolve. Catches
    /// auto-resolve conditions that don't depend on the latest glucose reading
    /// (time-of-day, IOB, sensor age) — those would never fire from the per-reading
    /// path because no new reading triggers re-evaluation.
    /// </summary>
    /// <remarks>
    /// LatestValue is left null on the synthesised <see cref="SensorContext"/>: any
    /// LatestValue-dependent auto-resolve params (e.g. threshold-based) are still the
    /// orchestrator's job and will have been evaluated on the most recent reading.
    /// Reading times come from <see cref="LastUsableReadingAsync"/>; the enricher fills in
    /// IOB/COB/predictions/etc. as needed. A rule a pass that read later has decided is left to the
    /// next run (<see cref="AlertRuleDecisions"/>): that evaluation read its auto-resolve tree too.
    /// </remarks>
    private async Task EvaluateAutoResolveAsync(Sweep sweep, CancellationToken ct)
    {
        var openExcursions = await sweep.Repository.GetAutoResolveExcursionsAsync(ct);
        if (openExcursions.Count == 0) return;

        var engine = sweep.Services.GetRequiredService<IAlertEvaluationEngine>();
        var enricher = sweep.Services.GetRequiredService<ISensorContextEnricher>();
        var resolutionHandler = sweep.Services.GetRequiredService<IExcursionResolutionHandler>();
        var gate = sweep.Services.GetRequiredService<AlertRuleEvaluationGate>();
        var decisions = sweep.Services.GetRequiredService<AlertRuleDecisions>();

        var last = await LastUsableReadingAsync(sweep, ct);
        var baseContext = new SensorContext
        {
            LatestValue = null,
            LatestTimestamp = last.At,
            TrendRate = null,
            LastReadingAt = last.At,
        };
        var enriched = await enricher.EnrichAsync(baseContext, openExcursions.Select(x => x.Rule).ToList(), ct);
        var stamp = AlertRuleDecisions.StampOf(enriched, sweep.ReadAt);

        foreach (var entry in openExcursions)
        {
            if (string.IsNullOrWhiteSpace(entry.Rule.AutoResolveParams)) continue;

            // The engine evaluates the auto-resolve tree under the reserved
            // "auto_resolve" path root (parse failures and evaluation errors are
            // logged + skipped inside) and force-closes the active excursion when it
            // fires; this loop only applies the close side effects.
            ExcursionTransition transition;
            try
            {
                transition = await gate.RunExclusiveAsync(
                    entry.Rule.Id,
                    async () => decisions.DecidedByLater(entry.Rule.Id, stamp, runsAgain: true)
                        ? new ExcursionTransition(ExcursionTransitionType.None)
                        : await engine.EvaluateAutoResolveAsync(entry.Rule, enriched, ct),
                    ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Auto-resolve evaluation failed for rule {AlertRuleId}", entry.Rule.Id);
                continue;
            }

            if (transition.Type == ExcursionTransitionType.ExcursionClosed)
            {
                await resolutionHandler.HandleClosedAsync(transition, sweep.TenantId, ct);
            }
        }
    }

    /// <summary>
    /// Hands every enabled rule to <see cref="IUnevaluableRuleNotice"/>, the only sender of the
    /// notice, so a rule whose condition cannot be evaluated is told within one run of being stored
    /// rather than at the next reading, and a notice whose dispatch did not finish is sent by the
    /// next run. It runs with no enabled rule too: that is when every standing notice is one the
    /// run must resolve, and then it costs one read and no validation.
    /// </summary>
    private async Task CheckRuleConditionsAsync(Sweep sweep, CancellationToken ct)
    {
        var enabled = await sweep.ReadEnabledRulesAsync(ct);
        RuleChannelStates? channels = null;
        try
        {
            channels = await sweep.ChannelStatesAsync(ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex,
                "Reading the alert channels of tenant {TenantId} failed; their level 0 channels are checked again next run",
                sweep.TenantId);
        }

        await sweep.Services.GetRequiredService<IUnevaluableRuleNotice>()
            .CheckAsync(enabled, channels, ct);
    }

    /// <summary>
    /// Closes the open excursion of each enabled rule that cannot be read with
    /// <see cref="ExcursionCloseReason.HoldBound"/> once the rule's notice for that version has stood
    /// for <see cref="RustAlertEngine.HoldBound"/> (docs/alerts/engine-semantics.md §6.4). Evaluation,
    /// auto-resolve and the hysteresis close all leave such a rule out, so nothing else ends it.
    /// </summary>
    private static async Task CloseUnreadableRulesPastTheHoldBoundAsync(Sweep sweep, CancellationToken ct)
    {
        var unreadable = (await sweep.ReadEnabledRulesAsync(ct)).Unreadable;
        if (unreadable.Count == 0) return;

        var notices = (await sweep.Repository.GetStandingUnevaluableNoticesAsync(null, ct))
            .Where(n => unreadable.Any(rule => rule.Id == n.AlertRuleId
                                               && UnevaluableRuleNotice.VersionOf(rule) == n.ConditionVersion))
            .ToList();
        if (notices.Count == 0) return;

        var heldUntil = sweep.Now - RustAlertEngine.HoldBound();
        var due = notices.Where(n => n.StartedAt <= heldUntil).ToList();
        if (due.Count == 0) return;

        var open = await sweep.Repository.GetActiveAlertSnapshotsAsync(ct);
        due = due.Where(n => open.ContainsKey(n.AlertRuleId)).ToList();
        if (due.Count == 0) return;

        var tracker = sweep.Services.GetRequiredService<IExcursionTracker>();
        var resolutionHandler = sweep.Services.GetRequiredService<IExcursionResolutionHandler>();
        foreach (var notice in due)
        {
            var transition = await tracker.CloseUnreadableAsync(notice.AlertRuleId, ct);
            await resolutionHandler.HandleClosedAsync(transition, sweep.TenantId, ct);
        }
    }

    private static async Task CheckAlertChannelsAsync(Sweep sweep, CancellationToken ct) =>
        await sweep.Services.GetRequiredService<IAlertChannelNotice>()
            .CheckAsync(await sweep.EnabledRulesAsync(ct), await sweep.ChannelStatesAsync(ct), ct);

    /// <summary>
    /// How far back the sweep looks for a send through Nocturne Relay that still owes a fallback. An
    /// alert older than this has been sent again by its repeats or escalation, or acted on.
    /// </summary>
    internal static readonly TimeSpan FallbackBackstopWindow = TimeSpan.FromHours(1);

    /// <summary>How long a fallback delivery may wait unsent before the sweep sends it.</summary>
    internal static readonly TimeSpan UnsentFallbackAfter = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The backstop for a process that stopped between a chat send and its fallback. Falls back from
    /// each chat send still pending past <see cref="RelayDeliveryWatch.Bound"/> for
    /// a watched alert (<see cref="RelayDeliveryWatch.IsWatched"/>) or past <see cref="ChatBotProvider.ReportBound"/> for any other, and
    /// from each that failed owing a fallback, whose alert has not fallen back since. Then sends each
    /// fallback delivery not handed to its channel after <see cref="UnsentFallbackAfter"/>. The timer and the
    /// failure report of the process that sent it have usually done both already.
    /// </summary>
    private async Task FallBackFromSilentSendsAsync(Sweep sweep, CancellationToken ct)
    {
        var since = sweep.Now - FallbackBackstopWindow;
        var owing = await sweep.Repository.GetSendsOwingFallbackAsync(
            ChatBotProvider.SupportedChannelTypes, sweep.Now - RelayDeliveryWatch.Bound, since, ct);
        var unsent = await sweep.Repository.GetUnsentFallbacksAsync(sweep.Now - UnsentFallbackAfter, since, ct);
        if (owing.Count == 0 && unsent.Count == 0)
            return;

        var deliveries = sweep.Services.GetRequiredService<IAlertDeliveryService>();
        var watch = sweep.Services.GetRequiredService<RelayDeliveryWatch>();
        var reportBound = sweep.Now - ChatBotProvider.ReportBound;
        foreach (var send in owing)
        {
            var reason = !send.Pending ? send.FallbackReason!
                : send.CreatedAt <= reportBound ? RelayFallbackReasons.Wire(RelayFallbackReason.NoReport)
                : watch.IsWatched(send.Severity, send.Rule) ? RelayDeliveryWatch.NoStatus
                : null;
            if (reason is not null)
                await IsolatedAsync(
                    send.DeliveryId, () => deliveries.FallBackAsync(send.DeliveryId, reason, onlyWhilePending: send.Pending, ct));
        }

        foreach (var fallback in unsent)
            await IsolatedAsync(fallback, () => deliveries.DispatchFallbackAsync(fallback, ct));

        async Task IsolatedAsync(Guid deliveryId, Func<Task> fallBack)
        {
            try
            {
                await fallBack();
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "The fallback of delivery {DeliveryId} failed; the next sweep tries it again", deliveryId);
            }
        }
    }

    /// <summary>
    /// Fails each chat delivery with no report <see cref="ChatBotProvider.ReportBound"/> after it was handed
    /// to the bot. A report that comes later still replaces the failure.
    /// </summary>
    private async Task FailUnreportedChatDeliveriesAsync(Sweep sweep, CancellationToken ct)
    {
        var unreported = await sweep.Repository.GetUnreportedDeliveriesAsync(
            ChatBotProvider.SupportedChannelTypes, sweep.Now - ChatBotProvider.ReportBound, ct);
        if (unreported.Count == 0)
            return;

        var deliveries = sweep.Services.GetRequiredService<IAlertDeliveryService>();
        foreach (var delivery in unreported)
            await deliveries.MarkFailedAsync(delivery, ChatBotProvider.NoReport, ChatSendFailure.Unknown, ct);
        logger.LogWarning("Failed {Count} chat deliveries the bot did not report on for tenant {TenantId}", unreported.Count, sweep.TenantId);
    }

    /// <summary>
    /// Runs <see cref="IChatRetryCheck"/> after every pass that sends an alert again itself, since such a send
    /// ends the tries of the one before it.
    /// </summary>
    private async Task RetryChatDeliveriesAsync(Sweep sweep, CancellationToken ct) =>
        await sweep.Services.GetRequiredService<IChatRetryCheck>().CheckAsync(token => CurrentContextAsync(sweep, token), ct);

    private static Task SendRelayNoticesAsync(Sweep sweep, CancellationToken ct) =>
        sweep.Services.GetRequiredService<IRelayNoticeOutbox>().SendDueAsync(ct);

    private async Task CheckClockAnomaliesAsync(Sweep sweep, CancellationToken ct)
    {
        if (sweep.Services.GetRequiredService<IClockAnomalyNotice>().NeedsReadingReport(sweep.Now))
            await sweep.ReportReadingAsync(logger, ct);
    }

    /// <summary>
    /// Hands every enabled rule to <see cref="IHeldRuleNotice"/>, after the evaluation pass has
    /// evaluated each hold that reached its bound, so a reported hold is told within the run.
    /// </summary>
    private static async Task CheckHeldRulesAsync(Sweep sweep, CancellationToken ct) =>
        await sweep.Services.GetRequiredService<IHeldRuleNotice>()
            .CheckAsync(await sweep.EnabledRulesAsync(ct), ct);

    /// <summary>
    /// Ends what is recorded to hold back a rule that no pass evaluates any more, since only an evaluation of the
    /// rule would: one that is off, or that <see cref="RuleReferenceResolver.FilterEvaluable"/> drops.
    /// </summary>
    private static async Task EndHoldBacksOfRulesNotEvaluatedAsync(Sweep sweep, CancellationToken ct)
    {
        if (await sweep.Repository.GetHoldBacksAsync(ct) is not { Count: > 0 } holdBacks)
            return;
        var evaluated = RuleReferenceResolver.FilterEvaluable(await sweep.EnabledRulesAsync(ct))
            .Select(rule => rule.Id)
            .ToHashSet();
        var ended = holdBacks.Select(rule => rule.Key).Where(id => !evaluated.Contains(id)).ToList();
        if (ended.Count > 0)
            await sweep.Repository.EndHoldBacksAsync(ended, sweep.Now, ct);
    }

    /// <summary>
    /// Evaluates every enabled rule that <see cref="RuleTrees.ReferencesWallClock"/> selects
    /// through the orchestrator's full pipeline. Those conditions change truth with the clock
    /// alone, so between readings, or with no readings at all, only this pass moves them. The
    /// excursion tracker dedupes: a condition that stays true is <c>ExcursionContinues</c>.
    /// <c>alert_state</c> references resolve against every enabled rule of the tenant, since an
    /// escalation's parent is usually reading-driven and so not in the swept set.
    /// </summary>
    /// <remarks>
    /// The context is the one the per-reading path builds for the selected reading
    /// (<see cref="CanonicalAlertEvaluator.ContextOfAsync"/>), so reading-driven leaves in the same
    /// tree judge what its last pass judged until the engine finds that reading stale
    /// (docs/alerts/engine-semantics.md §3). A context without the glucose facts would read them
    /// unknown before then, and a rule whose <c>on_unknown</c> is <c>not_met</c> would close an
    /// excursion they hold open.
    /// <para>
    /// A rule that <see cref="RuleTrees.WaitsForNextChange"/> is skipped while the next change its
    /// last evaluation recorded is still ahead, or it recorded none, and that evaluation read the
    /// glucose facts this context carries (<see cref="NextChange.GlucoseOf"/>): every write that moves
    /// a fact such a rule reads evaluates it (<see cref="ContextFactWrites"/>), so between them only
    /// the clock moves it. That holds only while the newest canonical reading is usable, the one a
    /// write's evaluation measures (<see cref="CanonicalAlertEvaluator"/>); with none, or with one
    /// that has no value, every rule is evaluated: the context then rests on a reading found by
    /// looking back, which a write behind it can change without moving the newest reading.
    /// </para>
    /// <para>
    /// Every enabled rule whose hold has reached the engine's bound unreported is evaluated as well
    /// (<see cref="IHeldRuleNotice.DueAsync"/>), wall-clock or not and whatever its next change, so
    /// the bound is reached with no reading (docs/alerts/engine-semantics.md §6.4).
    /// </para>
    /// <para>
    /// A rule that <see cref="RuleTrees.FollowsTargetRange"/> is evaluated once at each instant the target
    /// range can have moved (<see cref="WhereTargetRangeMovedAsync"/>), so it does not wait for the next
    /// reading there.
    /// </para>
    /// <para>
    /// A rule that <see cref="RuleTrees.FollowsUploaderBattery"/> is evaluated once after the last recent level
    /// lapsed: a phone that went silent sends nothing that would evaluate it, and its hold, which bounds an
    /// open alert, starts only at an evaluation.
    /// </para>
    /// <para>
    /// A rule <see cref="EvaluateLostReadingAsync"/> evaluated in the same run is skipped: it was just
    /// decided against the same reading. One that threw there is not retried here but by the next
    /// run's backstop, since its reading is neither recorded as evaluated nor kept claimed.
    /// </para>
    /// </remarks>
    private async Task EvaluateWallClockRulesAsync(Sweep sweep, CancellationToken ct)
    {
        var enabled = await sweep.EnabledRulesAsync(ct);
        _wallClock.TryGetValue(sweep.TenantId, out var kept);
        var verdicts = new Dictionary<Guid, WallClockVerdict>(enabled.Count);
        var wallClockRules = enabled
            .Where(rule => ReferencesWallClock(rule, kept, verdicts) && !sweep.EvaluatedByBackstop.Contains(rule.Id))
            .ToList();
        _wallClock[sweep.TenantId] = verdicts;
        var alsoDue = (await sweep.Services.GetRequiredService<IHeldRuleNotice>().DueAsync(enabled, sweep.Now, ct))
            .Where(rule => !sweep.EvaluatedByBackstop.Contains(rule.Id))
            .ToList();
        alsoDue.AddRange(await WhereTargetRangeMovedAsync(
            sweep,
            enabled.Where(rule => verdicts[rule.Id].FollowsTargetRange
                                  && !sweep.EvaluatedByBackstop.Contains(rule.Id)
                                  && alsoDue.All(r => r.Id != rule.Id)),
            ct));
        var withoutBattery = await WhereUploaderBatteryLapsedAsync(
            sweep,
            enabled.Where(rule => verdicts[rule.Id].FollowsUploaderBattery
                                  && !sweep.EvaluatedByBackstop.Contains(rule.Id)
                                  && alsoDue.All(r => r.Id != rule.Id))
                .ToList(),
            ct);
        alsoDue.AddRange(withoutBattery);
        if (wallClockRules.Count == 0 && alsoDue.Count == 0) return;

        var last = await LastUsableReadingAsync(sweep, ct);
        var context = await CanonicalAlertEvaluator.ContextOfAsync(last, reading => sweep.TrendOfAsync(reading, ct));
        if (last.Reading is not null)
            wallClockRules = await NotYetDueAsync(sweep, wallClockRules, verdicts, NextChange.GlucoseOf(context), ct);
        wallClockRules.AddRange(alsoDue.Where(rule => wallClockRules.All(r => r.Id != rule.Id)));
        if (wallClockRules.Count == 0) return;

        var orchestrator = sweep.Services.GetRequiredService<IAlertOrchestrator>();
        var outcome = await orchestrator.EvaluateRulesAsync(
            wallClockRules, enabled.Select(r => r.Id).ToHashSet(), context, sweep.ReadAt, runsAgain: true, ct);
        if (withoutBattery.Count > 0 && outcome == AlertPassOutcome.Decided)
            _evaluatedWithoutBattery.AddOrUpdate(
                sweep.TenantId,
                _ => withoutBattery.Select(rule => rule.Id).ToHashSet(),
                (_, before) => [.. before, .. withoutBattery.Select(rule => rule.Id)]);
    }

    /// <summary>
    /// How long after a reading was stored the sweep takes its evaluation as lost. A glucose write's
    /// evaluation starts at once, with no debounce (<see cref="AlertFactEvaluationScheduler"/>), and is
    /// one canonical read, one enrichment and one engine call per rule, so it normally completes well
    /// within a second; the rest leaves room for a slow delivery inside the pass. How late a lost
    /// evaluation is then made good is bounded in docs/alerts/engine-semantics.md §5.2.
    /// </summary>
    internal static readonly TimeSpan LostEvaluationGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The oldest arrival a reading the sweep makes good can have: the largest glucose freshness bound
    /// a rule can have. A reading that arrived longer ago is stale to every glucose leaf, which ages a
    /// reading from its arrival as the sweep does here (docs/alerts/engine-semantics.md §3), so its
    /// evaluation could open nothing through glucose and would only start holds nothing started before.
    /// </summary>
    internal static readonly TimeSpan LostEvaluationReach = TimeSpan.FromMinutes(AlertRuleGlucoseFreshness.MaxMinutes);

    /// <summary>
    /// Evaluates every enabled rule, through <see cref="ICanonicalAlertEvaluator"/> as a glucose write
    /// does, when the newest reading <see cref="AlertReadings"/> selects, with a value or not, is not the
    /// one the tenant's last completed pass recorded (<see cref="IEvaluatedReadingStore"/>), was
    /// stored at least <see cref="LostEvaluationGrace"/> ago and at most <see cref="LostEvaluationReach"/>
    /// ago: its write's evaluation was dropped at shutdown, died with its process, threw, or left a rule
    /// undecided (docs/alerts/engine-semantics.md §5.2).
    /// </summary>
    /// <remarks>
    /// The evaluation claims the reading (<see cref="AlertEvaluationWatermark.TryClaim"/>), so in one
    /// process it does not run while the write's own pass on the reading runs, or after one completed
    /// within <see cref="AlertEvaluationWatermark.MaxSkipWindow"/>. A pass of another process on the
    /// reading that outlasts the grace is evaluated twice; the transition lock re-reads the tracker and
    /// drops the stale decision (<see cref="ExcursionTransitionWriter"/>), so an alert opens once.
    /// <para>
    /// The reading's stored time and <see cref="Sweep.Now"/> are both read from the API's clock. A
    /// stored time ahead of the sweep's clock is another process's clock running ahead, which cannot
    /// say how long the reading has been stored, so the reading is evaluated: a second evaluation is
    /// harmless and a missed one is not.
    /// </para>
    /// <para>
    /// A tenant with no record has had no evaluation recorded since the record began, which is no
    /// sign of a loss, so its first is logged as information. A record that names another reading is
    /// such a sign, so it is logged as a warning. Each is logged only once the pass has run, and once per
    /// reading.
    /// </para>
    /// </remarks>
    private async Task EvaluateLostReadingAsync(Sweep sweep, CancellationToken ct)
    {
        var enabled = await sweep.EnabledRulesAsync(ct);
        if (enabled.Count == 0) return;
        if ((await sweep.SelectionAsync(ct)).Selected is not { } newest) return;

        var stored = sweep.Now - newest.CreatedAt;
        if (stored > LostEvaluationReach) return;

        var reading = EvaluatedReading.Of(newest);
        var recorded = await sweep.Services.GetRequiredService<IEvaluatedReadingStore>().GetAsync(ct);
        if (recorded == reading)
        {
            _lostReported.TryRemove(sweep.TenantId, out _);
            return;
        }

        if (stored >= TimeSpan.Zero && stored < LostEvaluationGrace) return;

        var ran = await sweep.Services.GetRequiredService<ICanonicalAlertEvaluator>().EvaluateAsync(
            new MovedFacts(new HashSet<string>(StringComparer.Ordinal) { ContextFactWrites.Glucose }),
            ReadingReport.ByCaller,
            ct);
        await sweep.ReportReadingAsync(logger, ct);
        if (ran)
            sweep.EvaluatedByBackstop.UnionWith(enabled.Select(rule => rule.Id));
        if (!ran || (_lostReported.TryGetValue(sweep.TenantId, out var reported) && reported == reading)) return;

        _lostReported[sweep.TenantId] = reading;
        if (recorded is null)
        {
            logger.LogInformation(
                "The sweep evaluated every enabled rule of tenant {TenantId} against its newest reading, the one at {ReadingTimestamp}: no evaluation was recorded for the tenant before",
                sweep.TenantId, newest.Timestamp);
        }
        else
        {
            logger.LogWarning(
                "No evaluation of the reading at {ReadingTimestamp} was recorded as complete for tenant {TenantId}; the sweep evaluated every enabled rule against it, and does so each run until one is",
                newest.Timestamp, sweep.TenantId);
        }
    }

    /// <summary>
    /// <paramref name="rules"/> without each that waits for its next change and whose last
    /// evaluation, from the <paramref name="glucose"/> facts of the run's context, recorded one
    /// still ahead of the run, or none.
    /// </summary>
    private static async Task<List<AlertRuleSnapshot>> NotYetDueAsync(
        Sweep sweep,
        List<AlertRuleSnapshot> rules,
        Dictionary<Guid, WallClockVerdict> verdicts,
        string glucose,
        CancellationToken ct)
    {
        var tracker = sweep.Services.GetRequiredService<IAlertTrackerRepository>();
        var due = new List<AlertRuleSnapshot>(rules.Count);
        foreach (var rule in rules)
        {
            if (verdicts[rule.Id].WaitsForNextChange
                && await tracker.GetTrackerStateAsync(rule.Id, ct) is { NextChangeKnown: true } state
                && state.NextChangeGlucose == glucose
                && (state.NextChangeAt is not { } next || next > sweep.Now))
                continue;
            due.Add(rule);
        }
        return due;
    }

    /// <summary>
    /// Those of <paramref name="rules"/> whose last evaluation came before an instant the target range
    /// can have moved at, now past (<see cref="ITargetRangeResolver.BGTargetHoldsUntilAsync"/>). That
    /// evaluation recorded a next change no later than the instant, and one after it records a later one,
    /// so a rule is due once per instant. A rule whose newest reading is stale to it is left to the next
    /// evaluation (docs/alerts/engine-semantics.md §5.1).
    /// </summary>
    private static async Task<List<AlertRuleSnapshot>> WhereTargetRangeMovedAsync(
        Sweep sweep, IEnumerable<AlertRuleSnapshot> rules, CancellationToken ct)
    {
        var due = new List<AlertRuleSnapshot>();
        foreach (var rule in rules)
        {
            if ((await sweep.SelectionAsync(ct)).Selected is not { } newest
                || !AlertReadings.HasValue(newest)
                || StoredAfterSilence.Is(newest)
                || sweep.Now - newest.CreatedAt > Freshness(rule))
                continue;

            if (await sweep.Services.GetRequiredService<IAlertTrackerRepository>().GetTrackerStateAsync(rule.Id, ct)
                    is not { NextChangeKnown: true, NextChangeAt: { } next }
                || next > sweep.Now)
                continue;

            var held = await sweep.Services.GetRequiredService<ITargetRangeResolver>()
                .BGTargetHoldsUntilAsync(next.AddMilliseconds(-1), ct);
            if (held <= sweep.Now)
                due.Add(rule);
        }
        return due;
    }

    /// <summary>
    /// Those of <paramref name="rules"/> not evaluated by the sweep since the last recent battery level of an
    /// uploader lapsed; none while there is one.
    /// </summary>
    private async Task<List<AlertRuleSnapshot>> WhereUploaderBatteryLapsedAsync(
        Sweep sweep, List<AlertRuleSnapshot> rules, CancellationToken ct)
    {
        if (rules.Count == 0
            || await RecentUploaderBattery.ReadAsync(
                sweep.Services.GetRequiredService<IUploaderSnapshotRepository>(),
                sweep.Now, DeviceClockSkew.LatestCredible(sweep.Now), ct) is not null)
        {
            _evaluatedWithoutBattery.TryRemove(sweep.TenantId, out _);
            return [];
        }

        return _evaluatedWithoutBattery.TryGetValue(sweep.TenantId, out var evaluated)
            ? rules.Where(rule => !evaluated.Contains(rule.Id)).ToList()
            : rules;
    }

    private static TimeSpan Freshness(AlertRuleSnapshot rule) =>
        rule.GlucoseFreshnessMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : AlertRuleGlucoseFreshness.Default;

    /// <summary>
    /// The reading every swept context measures <see cref="SensorContext.LastReadingAt"/> from
    /// (<see cref="AlertReadings.UsableAsync"/>), so <c>signal_loss</c> counts readings with no value as
    /// no signal; looked for once per run.
    /// </summary>
    /// <remarks>
    /// With no canonical reading at all <see cref="UsableReading.At"/> is the tenant's
    /// <c>LastReadingAt</c>, from a reading of any source. It is null for a tenant that has never had
    /// one, or only ones dated past <see cref="DeviceClockSkew.LatestCredible"/>, which
    /// <c>signal_loss</c> and <c>staleness</c> treat as cold start.
    /// </remarks>
    private async Task<UsableReading> LastUsableReadingAsync(Sweep sweep, CancellationToken ct)
    {
        await sweep.ReportReadingAsync(logger, ct);
        return await sweep.UsableAsync(ct);
    }

    /// <summary>
    /// The base context that says what the glucose is now, as the write path's evaluation builds it but
    /// with a value only while it is <see cref="AlertReadings.Fresh"/>.
    /// </summary>
    private async Task<SensorContext> CurrentContextAsync(Sweep sweep, CancellationToken ct) =>
        await CanonicalAlertEvaluator.ContextOfAsync(
            await LastUsableReadingAsync(sweep, ct), reading => sweep.TrendOfAsync(reading, ct), freshAt: sweep.Now);

    /// <summary>
    /// Whether <paramref name="rule"/> references the wall clock, reusing its verdict in
    /// <paramref name="kept"/> while the rule is unchanged, and recording it in <paramref name="verdicts"/>.
    /// </summary>
    private bool ReferencesWallClock(
        AlertRuleSnapshot rule,
        IReadOnlyDictionary<Guid, WallClockVerdict>? kept,
        Dictionary<Guid, WallClockVerdict> verdicts)
    {
        if (kept is not null
            && kept.TryGetValue(rule.Id, out var cached)
            && cached.Type == rule.ConditionType
            && string.Equals(cached.Params, rule.ConditionParams, StringComparison.Ordinal)
            && cached.AutoResolveEnabled == rule.AutoResolveEnabled
            && string.Equals(cached.AutoResolveParams, rule.AutoResolveParams, StringComparison.Ordinal)
            && string.Equals(cached.OnUnknown, rule.OnUnknown, StringComparison.Ordinal))
        {
            verdicts[rule.Id] = cached;
            return cached.References;
        }

        bool? references = null;
        try
        {
            references = RuleTrees.ReferencesWallClock(rule);
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogWarning(ex,
                "The engine could not read the condition trees of rule {AlertRuleId}; it evaluates per reading only",
                rule.Id);
        }

        var waits = false;
        var followsTargetRange = false;
        var followsUploaderBattery = false;
        try
        {
            waits = references is true && RuleTrees.WaitsForNextChange(rule);
            followsTargetRange = references is false && RuleTrees.FollowsTargetRange(rule);
            followsUploaderBattery = references is false && RuleTrees.FollowsUploaderBattery(rule);
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogWarning(ex,
                "The engine could not read the facts rule {AlertRuleId} reads; the sweep evaluates it every run when it is on the wall clock, and otherwise not where a target range moves or an uploader goes silent",
                rule.Id);
        }

        verdicts[rule.Id] = new WallClockVerdict(
            rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled, rule.AutoResolveParams, rule.OnUnknown,
            references ?? false, waits, followsTargetRange, followsUploaderBattery);
        return references ?? false;
    }
}
