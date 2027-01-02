using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Repository port for alert rule configuration, alert instances, and excursion state.
/// Provides the persistence layer consumed by <see cref="IAlertOrchestrator"/>.
/// </summary>
/// <remarks>
/// A method runs as the scope's reader on its tenant unless it takes a tenant. One that takes a
/// tenant pins it in place of the scope's and keeps the scope's share and history-clamp state: a
/// loop calls it once per tenant from a scope that has none.
/// </remarks>
/// <seealso cref="IAlertOrchestrator"/>
/// <seealso cref="IExcursionTracker"/>
public interface IAlertRepository
{
    /// <summary>
    /// Returns all enabled <see cref="AlertRuleSnapshot"/> records of the tenant.
    /// </summary>
    Task<IReadOnlyList<AlertRuleSnapshot>> GetEnabledRulesAsync(CancellationToken ct);

    /// <summary>
    /// Returns the enabled rules of the tenant as <see cref="GetEnabledRulesAsync"/> does, together
    /// with the enabled rules it leaves out because they cannot be read.
    /// </summary>
    Task<EnabledAlertRules> ReadEnabledRulesAsync(CancellationToken ct);

    /// <summary>
    /// Returns the enabled rules of <paramref name="tenantId"/> as <see cref="ReadEnabledRulesAsync(CancellationToken)"/>
    /// does.
    /// </summary>
    /// <remarks>A startup loop calls it once per tenant.</remarks>
    Task<EnabledAlertRules> ReadEnabledRulesAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Returns every rule of the tenant, enabled or not, in <c>SortOrder</c>, each with its channels.
    /// </summary>
    /// <remarks>
    /// A viewer without an account, such as a public share or a guest link, could read rules and
    /// their channel destinations through it. A caller serving a request must refuse those viewers
    /// first, as <c>AlertRulesController</c> does with <c>[DenyNoAccountViewer]</c>.
    /// </remarks>
    Task<IReadOnlyList<AlertRuleRecord>> GetRulesAsync(CancellationToken ct);

    /// <summary>
    /// Returns every rule of <paramref name="tenantId"/>, enabled or not, in <c>SortOrder</c>,
    /// without its channels. A condition type, severity or scope class no member has reads as the
    /// stand-in the rule editor shows for it.
    /// </summary>
    /// <remarks>
    /// A startup loop calls it once per tenant. Callers serving a request are bound as for
    /// <see cref="GetRulesAsync"/>.
    /// </remarks>
    Task<IReadOnlyList<AlertRuleSnapshot>> GetRuleSnapshotsAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Returns one rule of the tenant, enabled or not, with its channels; null when the tenant has
    /// no rule <paramref name="ruleId"/>.
    /// </summary>
    /// <remarks>Callers are bound as for <see cref="GetRulesAsync"/>.</remarks>
    Task<AlertRuleRecord?> GetRuleAsync(Guid ruleId, CancellationToken ct);

    /// <summary>Those of <paramref name="ruleIds"/> that name no rule of the tenant, enabled or not.</summary>
    Task<IReadOnlySet<Guid>> GetDeletedRuleIdsAsync(IReadOnlyCollection<Guid> ruleIds, CancellationToken ct);

    /// <summary>
    /// Counts the tenant's rules, enabled or not.
    /// </summary>
    /// <remarks>Callers are bound as for <see cref="GetRulesAsync"/>.</remarks>
    Task<int> CountRulesAsync(CancellationToken ct);

    /// <summary>
    /// Returns the open excursions, acknowledged or not, of the rules whose <c>ManagedBy</c> tag is
    /// <paramref name="managedBy"/>.
    /// </summary>
    /// <remarks>Callers are bound as for <see cref="GetRulesAsync"/>.</remarks>
    Task<IReadOnlyList<Guid>> GetOpenExcursionIdsAsync(string managedBy, CancellationToken ct);

    /// <summary>
    /// The instance <paramref name="excursionId"/>'s opening raised, created <c>triggered</c> at
    /// <paramref name="triggeredAt"/> when it has none. Serialised per excursion across processes with
    /// <see cref="ResolveInstancesForExcursionAsync"/>, so callers acting on one opening at once raise one
    /// instance, and an opening and its close do not interleave. With <paramref name="whileOpen"/>, null
    /// instead of an instance once the excursion has ended or no longer exists: a late opening must not
    /// raise an instance its close will never resolve. <paramref name="metBy"/>, what the opening evaluation's
    /// conditions met, is stored with the instance this creates.
    /// </summary>
    Task<OpenedInstance?> EnsureInstanceAsync(
        Guid excursionId, DateTime triggeredAt, bool whileOpen, IReadOnlyList<AlertMetPoint> metBy, CancellationToken ct);

    /// <summary>
    /// The tenant's excursions of a condition, and notices that were resolved, whose opening or close
    /// still owes work (<c>IAlertTrackerRepository.CreateExcursionAsync</c>) and was last taken up
    /// before <paramref name="takenUpBefore"/>, oldest first. A standing notice owes its dispatch to
    /// its own check, which builds its payload.
    /// </summary>
    Task<IReadOnlyList<OwedTransition>> GetOwedTransitionsAsync(DateTime takenUpBefore, CancellationToken ct);

    /// <summary>
    /// Takes up the work <paramref name="kind"/> of <paramref name="excursionId"/> still owes, as of
    /// <paramref name="now"/>, when it was last taken up at <paramref name="seen"/>. False when
    /// another caller took it up or settled it since it was read.
    /// </summary>
    Task<bool> TakeUpOwedTransitionAsync(
        Guid excursionId, ExcursionTransitionType kind, DateTime seen, DateTime now, CancellationToken ct);

    /// <summary>
    /// Records that the work <paramref name="kind"/> of <paramref name="excursionId"/> owed is done
    /// while it is still owed as of <paramref name="owedAt"/>, the stamp the caller set or took up, so
    /// work owed again or taken up since stays owed.
    /// </summary>
    Task SettleTransitionAsync(Guid excursionId, ExcursionTransitionType kind, DateTime owedAt, CancellationToken ct);

    /// <summary>
    /// Records that the close of <paramref name="excursionId"/> owes its work again, taken up at
    /// <paramref name="now"/>, when the excursion has ended or the notice was resolved (its instance
    /// is resolved). False when it is open, stands, or does not exist.
    /// </summary>
    Task<bool> OweCloseIfEndedAsync(Guid excursionId, DateTime now, CancellationToken ct);

    /// <summary>
    /// Ends the snooze of <paramref name="instanceId"/> while it still holds the lapsed value
    /// <paramref name="lapsedUntil"/>, so of two resumes of one lapse only one ends it. With
    /// <paramref name="renotifyAt"/>, the same write records it as the start of the instance's
    /// latest send (<c>renotified_at</c>) and holds the excursion's opening owed, taken up then,
    /// unless it already owes work, so a resume that dies after it is finished by the sweep
    /// (<see cref="IAlertSnoozeService.ResumeAsync"/>). That write also ends the excursion's silence,
    /// and only while the excursion still holds <paramref name="silencedAt"/>, the silence the lapse
    /// read (null for none), and is still open, unacknowledged and out of hysteresis with the instance
    /// unresolved, the state a lapse re-notifies from: a silence, acknowledgement, hysteresis or close
    /// stored since loses it, and the snooze stays lapsed for the next resume to decide. The
    /// re-notification is recorded at <paramref name="level"/>, the escalation level the engine gave
    /// it, and the excursion's repeat clock moves to <paramref name="renotifyFrom"/>, the engine's,
    /// when it has one (docs/alerts/engine-semantics.md §6.5.7). Without a
    /// <paramref name="renotifyAt"/>, <paramref name="mutedBy"/> is the Do Not Disturb reason that stopped the
    /// send, marked in the same write (<see cref="MarkInstanceSuppressedAsync"/>) with the
    /// <paramref name="level"/> and cause the send would have had, so that it goes out once Do Not Disturb ends.
    /// </summary>
    Task<QuietEnd> EndLapsedSnoozeAsync(
        Guid instanceId, DateTime lapsedUntil, DateTime? silencedAt, DateTime? renotifyAt, int level,
        DateTime? renotifyFrom, string? mutedBy, CancellationToken ct);

    /// <summary>
    /// Stores the snoozes the engine decided, each claim's instance until its
    /// <see cref="SnoozeClaim.SnoozedUntil"/> and counted as its <see cref="SnoozeClaim.SnoozeCount"/>,
    /// while it still holds the <see cref="SnoozeClaim.ReadUntil"/> and <see cref="SnoozeClaim.ReadCount"/>
    /// the decision read, and is still open (unresolved, its excursion not ended), so of two snoozes
    /// decided from one read only one is stored, the rule's cap holds and a closed alarm is not snoozed.
    /// Every claim holds and each snooze is stored with its event on the alarm's timeline at
    /// <paramref name="snoozedAt"/> as <paramref name="actor"/>, in one transaction, or none is and
    /// nothing changes. False when an instance no longer holds what was read.
    /// </summary>
    Task<bool> RecordSnoozesAsync(
        IReadOnlyList<SnoozeClaim> claims, AlertActor actor, DateTime snoozedAt, CancellationToken ct);

    /// <summary>
    /// Extends the snooze of <paramref name="instanceId"/> to <paramref name="snoozedUntil"/>, counted
    /// as <paramref name="snoozeCount"/>, while it still holds the lapsed value
    /// <paramref name="lapsedUntil"/>, so an extension never re-snoozes an alert a resume or a new
    /// snooze wrote since. False when it no longer holds it. The extension is on the alarm's timeline
    /// at <paramref name="extendedAt"/>.
    /// </summary>
    Task<bool> ExtendLapsedSnoozeAsync(
        Guid instanceId, DateTime lapsedUntil, DateTime snoozedUntil, int snoozeCount, DateTime extendedAt,
        CancellationToken ct);

    /// <summary>
    /// The tenant's stored <c>supersedes</c> relation and the rules with an excursion of their
    /// condition open, a test fire aside (docs/alerts/engine-semantics.md §6.5.6).
    /// </summary>
    Task<AlertSupersession> GetSupersessionAsync(CancellationToken ct);

    /// <summary>
    /// The open excursions of a condition, a test fire aside, of the rules in
    /// <paramref name="ruleIds"/>, and every one that is silent, with what a supersession action
    /// reads: the rows the engine may find silent, or no longer silent.
    /// </summary>
    Task<IReadOnlyList<SupersessionCandidate>> GetSupersessionCandidatesAsync(
        IReadOnlySet<Guid> ruleIds, CancellationToken ct);

    /// <summary>
    /// Records <paramref name="silence"/> on the open excursion <paramref name="excursionId"/> while it is
    /// open and not silent already, with its event on the alarm's timeline. False otherwise, with
    /// nothing recorded.
    /// </summary>
    Task<bool> SilenceExcursionAsync(Guid excursionId, ExcursionSilence silence, CancellationToken ct);

    /// <summary>
    /// Records on the timeline of the open excursion <paramref name="excursionId"/>, which is not silent,
    /// that <paramref name="higherRuleId"/> is open and would silence it but reaches nobody. Recorded once
    /// until the alarm is silenced or another rule is named, so a check that finds it again writes nothing.
    /// </summary>
    Task RecordUnheardSupersederAsync(Guid excursionId, Guid higherRuleId, DateTime at, CancellationToken ct);

    /// <summary>
    /// Ends the silence of <paramref name="excursionId"/> while it still holds the value
    /// <paramref name="silencedSince"/> the engine read, so of two releases of one silence only one
    /// ends it, and only while the excursion is open, with the event of its end at <paramref name="endedAt"/> on the alarm's timeline. With
    /// <paramref name="renotifyAt"/>, the same write records it as the start of the
    /// latest send of the excursion's unresolved instances (<c>renotified_at</c>) and holds its
    /// opening owed, as <see cref="EndLapsedSnoozeAsync"/> does, and only while the excursion still
    /// holds <paramref name="hysteresisStartedAt"/>, the hysteresis state the engine read: a release
    /// that an entry into hysteresis overtook keeps the silence for the resume to release, and one that an
    /// acknowledgement or a snooze overtook keeps it for the next check to end quietly
    /// (docs/alerts/engine-semantics.md §6.5.6). The re-notification is recorded at
    /// <paramref name="level"/> with the repeat clock <paramref name="renotifyFrom"/>, as
    /// <see cref="EndLapsedSnoozeAsync"/> records them, as it does <paramref name="mutedBy"/>.
    /// </summary>
    Task<QuietEnd> EndSilenceAsync(
        Guid excursionId, DateTime silencedSince, DateTime endedAt, DateTime? hysteresisStartedAt, DateTime? renotifyAt,
        int level, DateTime? renotifyFrom, string? mutedBy, CancellationToken ct);

    /// <summary>
    /// The open excursions of a condition, a test fire aside, that are neither acknowledged nor
    /// silent, of an enabled rule with a repeat policy, and with an unresolved instance: the rows an
    /// interval repeat may be due on (docs/alerts/engine-semantics.md §6.5.7), with what the engine
    /// reads to decide it.
    /// </summary>
    Task<IReadOnlyList<RepeatCandidate>> GetRepeatCandidatesAsync(CancellationToken ct);

    /// <summary>
    /// Records the interval repeat the engine decided on <paramref name="read"/>: the instance's repeat
    /// count, its level and the start of its latest send, <paramref name="renotifyAt"/>, the
    /// excursion's repeat clock as the engine returned it, <paramref name="renotifyFrom"/>, and holds
    /// the excursion's opening owed, taken up then, unless it already owes work, as
    /// <see cref="EndLapsedSnoozeAsync"/> does. Only while every value the engine read still holds and
    /// the excursion is open, active, unacknowledged and not silent: otherwise
    /// <see cref="QuietEnd.Lost"/>, and nothing is written.
    /// </summary>
    Task<QuietEnd> RecordRepeatAsync(
        RepeatCandidate read, int count, int level, DateTime renotifyAt, DateTime renotifyFrom, CancellationToken ct);

    /// <summary>
    /// Stores the repeat clock the engine started on <paramref name="read"/>, an excursion able to repeat
    /// that had none (docs/alerts/engine-semantics.md §6.5.7). Nothing is sent, so nothing is owed.
    /// Only while the excursion still has no clock and is open, active, unacknowledged, unsnoozed and
    /// not silent; false otherwise.
    /// </summary>
    Task<bool> StartRepeatClockAsync(RepeatCandidate read, DateTime renotifyFrom, CancellationToken ct);

    /// <summary>
    /// The open alerts with a send, the first or a later one, that Do Not Disturb holds back (<see cref="MarkInstanceSuppressedAsync"/>)
    /// and nobody has answered: active, unacknowledged, unsnoozed, not silent, a test fire aside, with an
    /// opening that owes no work.
    /// </summary>
    Task<IReadOnlyList<MutedAlert>> GetMutedAlertsAsync(CancellationToken ct);

    /// <summary>
    /// Clears the mark that a send of <paramref name="alert"/> is held back and holds its opening owed,
    /// taken up at <paramref name="at"/>, for the caller to dispatch. For an alert sent before, the write
    /// also records <paramref name="at"/> as the start of its latest send, so the dispatch sends it again to
    /// every channel, at the level and with the cause that the end of its quiet stored. The repeat clock, when the excursion
    /// has one, moves to <paramref name="at"/>, since it runs from the last notification
    /// (docs/alerts/engine-semantics.md §6.5.7). Only while the alert is still one
    /// <see cref="GetMutedAlertsAsync"/> returns; false otherwise, with nothing written, so of two runs
    /// one sends.
    /// </summary>
    Task<bool> OweMutedOpeningAsync(MutedAlert alert, DateTime at, CancellationToken ct);

    Task<IReadOnlyList<AlertInstanceSnapshot>> GetInstancesForExcursionAsync(Guid excursionId, CancellationToken ct);

    /// <summary>
    /// The rule an excursion belongs to, or null when the excursion does not exist.
    /// </summary>
    Task<ExcursionRuleSnapshot?> GetExcursionRuleAsync(Guid excursionId, CancellationToken ct);

    /// <summary>
    /// Resolves all active alert instances for the specified excursion, marking them with the given
    /// resolution timestamp and reason, under the excursion's instance lock
    /// (<see cref="EnsureInstanceAsync"/>). <paramref name="resolutionReason"/> is the wire string of
    /// <see cref="Nocturne.Core.Models.Alerts.ExcursionCloseReason"/> (e.g. <c>"hysteresis"</c>,
    /// <c>"auto"</c>); null is allowed only as a defensive fall-back, since every production call site has
    /// a reason.
    /// </summary>
    Task ResolveInstancesForExcursionAsync(Guid excursionId, DateTime resolvedAt, string? resolutionReason, CancellationToken ct);

    /// <summary>
    /// Returns every open excursion of the tenant whose owning rule has auto-resolve enabled
    /// and a non-null <c>AutoResolveParams</c>.
    /// </summary>
    Task<IReadOnlyList<AutoResolveExcursionSnapshot>> GetAutoResolveExcursionsAsync(CancellationToken ct);

    /// <summary>
    /// Returns the distinct InApp delivery <c>Destination</c> values (user identifiers) that
    /// received any delivery for this excursion's instances. Used by
    /// <c>ExcursionResolutionHandler</c> to auto-archive in-app notifications when the
    /// excursion closes.
    /// </summary>
    Task<IReadOnlyList<string>> GetInAppDestinationsForExcursionAsync(Guid excursionId, CancellationToken ct);

    /// <summary>
    /// Expires all pending (unsent) deliveries for the specified alert instances,
    /// typically called when instances are resolved or acknowledged.
    /// </summary>
    Task ExpirePendingDeliveriesAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct);

    /// <summary>
    /// The deliveries of the given channel types still <c>pending</c> that were last handed to their channel
    /// before <paramref name="handedOverBefore"/>, oldest first. Left out are those of an alert whose opening still owes its
    /// send: nothing shows that their channel was given them.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetUnreportedDeliveriesAsync(
        IReadOnlyCollection<ChannelType> channelTypes, DateTime handedOverBefore, CancellationToken ct);

    /// <summary>
    /// The failed chat deliveries whose next try is due (<see cref="ChatRetry.NextAt"/>), with what decides
    /// whether Do Not Disturb covers their rule. One whose glucose is in the recovery period of its alert
    /// waits. One whose alert is answered or over is among them, for
    /// <see cref="IAlertDeliveryService.RetryAsync"/> to end its tries.
    /// </summary>
    Task<IReadOnlyList<DueChatRetry>> GetDueChatRetriesAsync(DateTime now, CancellationToken ct);

    /// <summary>
    /// The sends of the given chat channel types since <paramref name="since"/>, not tests and not
    /// fallbacks, whose alert is open and not acknowledged and has no fallback since the send: those still
    /// <c>pending</c> that were created at or before <paramref name="pendingBefore"/>, and those that
    /// failed owing a fallback (a <c>fallback_reason</c>), with the severity and scope class of their rule.
    /// </summary>
    Task<IReadOnlyList<SendOwingFallback>> GetSendsOwingFallbackAsync(
        IReadOnlyCollection<ChannelType> channelTypes, DateTime pendingBefore, DateTime since, CancellationToken ct);

    /// <summary>
    /// The fallback deliveries created between <paramref name="since"/> and
    /// <paramref name="createdBefore"/> still <c>pending</c> and never handed to their channel: written
    /// by a process that stopped before it sent them. One handed to a bot that has not reported yet is
    /// not among them.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetUnsentFallbacksAsync(DateTime createdBefore, DateTime since, CancellationToken ct);

    /// <summary>
    /// Deletes every member's mute of a closed excursion, so no mute outlives the excursion it silenced.
    /// </summary>
    Task DeleteExcursionMutesAsync(Guid excursionId, CancellationToken ct);

    /// <summary>
    /// Counts the number of active (unresolved) excursions of the tenant.
    /// </summary>
    Task<int> CountActiveExcursionsAsync(CancellationToken ct);

    /// <summary>
    /// Returns the tenant's excursions that are in a hysteresis cool-down period.
    /// </summary>
    /// <returns>A read-only list of excursion snapshots in hysteresis.</returns>
    Task<IReadOnlyList<HysteresisExcursionSnapshot>> GetExcursionsInHysteresisAsync(CancellationToken ct);

    /// <summary>
    /// The tenant's rules that are off and whose tracker still holds an excursion open: the close that
    /// follows turning a rule off did not finish. A test alert has no tracker, so it is not among them.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetDisabledRulesWithOpenExcursionAsync(CancellationToken ct);

    /// <summary>
    /// Returns the tenant-level alert context (global mute state, timezone, etc.) used
    /// by the orchestrator to evaluate scheduling rules.
    /// </summary>
    /// <returns>The tenant alert context, or <c>null</c> if the tenant has no alert configuration.</returns>
    Task<TenantAlertContext?> GetTenantAlertContextAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Marks an alert instance whose current send, the opening or a re-notification, Do Not Disturb holds back.
    /// Writes <paramref name="reason"/> to <c>alert_instances.suppression_reason</c>, which keeps the
    /// instance out of every alarm that sounds. The reasons are the Do Not Disturb scopes
    /// (<c>DndSuppressionGate.SuppressionReason</c>).
    /// </summary>
    /// <remarks>
    /// The mark stands until the instance is sent: the write that owes its opening once Do Not Disturb no
    /// longer covers it (<see cref="OweMutedOpeningAsync"/>) and each write that records a re-notification
    /// (<see cref="RecordRepeatAsync"/>, <see cref="EndLapsedSnoozeAsync"/> and
    /// <see cref="EndSilenceAsync"/> with a <c>renotifyAt</c>) clear it. A re-notification Do Not
    /// Disturb covers is not recorded, so it leaves the mark, or sets it. The one after a long gap is recorded before
    /// Do Not Disturb is read, and marks the instance again when it is covered. On a notice about a rule,
    /// which sounds no alarm, the mark stays.
    /// <para>
    /// Does nothing to an instance with a delivery row of its latest send: that may have reached a channel, and
    /// a late run of its opening (the sweep finishing an opening or a snooze's re-notification that
    /// died) that meets a scope begun since must not record it as silenced, nor drop it from the alarm.
    /// </para>
    /// </remarks>
    Task<SuppressionMark> MarkInstanceSuppressedAsync(Guid instanceId, string reason, CancellationToken ct);

    /// <summary>
    /// Records a notice that version <paramref name="conditionVersion"/> of
    /// <paramref name="rule"/>'s condition, or of its auto-resolve and snooze trees, cannot be
    /// evaluated, unless one already stands for
    /// that version: an excursion row carrying the version, with no end until it is resolved, and
    /// one instance, unresolved while the notice stands. Serialised per rule across processes, so
    /// one version records one notice however many callers find it at once.
    /// </summary>
    /// <returns>
    /// The notice standing for the version, new or not, and whether it was dispatched (its
    /// opening owes no work, and it has a delivery row), which one that Do Not Disturb silenced was not; null when
    /// the rule is not enabled, or its stored body, auto-resolve tree or client configuration is no
    /// longer the one in <paramref name="rule"/>.
    /// </returns>
    Task<NoticeRecorded?> RecordUnevaluableNoticeAsync(
        AlertRuleSnapshot rule, string conditionVersion, DateTime at, CancellationToken ct);

    /// <summary>
    /// As <see cref="RecordUnevaluableNoticeAsync"/>, for a rule whose stored condition type or
    /// severity no member has: null when the rule is not enabled, or any of its stored columns
    /// named in <paramref name="rule"/> has changed.
    /// </summary>
    Task<NoticeRecorded?> RecordUnreadableRuleNoticeAsync(
        UnreadableAlertRule rule, string conditionVersion, DateTime at, CancellationToken ct);

    /// <summary>
    /// The notices that a rule cannot be evaluated that still stand (their instance is
    /// unresolved), of <paramref name="ruleId"/>, or of every rule of the tenant when null.
    /// </summary>
    Task<IReadOnlyList<StandingUnevaluableNotice>> GetStandingUnevaluableNoticesAsync(Guid? ruleId, CancellationToken ct);

    /// <summary>
    /// Ends a standing notice of either kind at <paramref name="at"/>, as it is resolved, and records
    /// that its close owes its work, which <see cref="GetOwedTransitionsAsync"/> offers once its
    /// instance is resolved.
    /// </summary>
    Task EndNoticeAsync(Guid excursionId, DateTime at, CancellationToken ct);

    /// <summary>
    /// Records a notice that <paramref name="ruleId"/>'s hold that began at
    /// <paramref name="heldSince"/> reached the engine's bound, unless one already stands for that
    /// hold: an excursion row carrying the instant, with no end until it is resolved, and one
    /// instance. Serialised per rule across processes with the notice that a rule cannot be
    /// evaluated, so one hold records one notice however many callers find it at once.
    /// </summary>
    /// <returns>
    /// The notice standing for the hold, new or not, and whether it was dispatched; null when the
    /// rule is not enabled or its tracker state no longer holds since <paramref name="heldSince"/>.
    /// </returns>
    Task<NoticeRecorded?> RecordHeldNoticeAsync(Guid ruleId, DateTime heldSince, DateTime at, CancellationToken ct);

    /// <summary>
    /// The notices that a rule's hold reached the bound that still stand, of
    /// <paramref name="ruleId"/>, or of every rule of the tenant when null.
    /// </summary>
    Task<IReadOnlyList<StandingHeldNotice>> GetStandingHeldNoticesAsync(Guid? ruleId, CancellationToken ct);

    /// <summary>The tenant's rules whose stored tracker state records a hold.</summary>
    Task<IReadOnlyList<HeldRuleState>> GetHeldRuleStatesAsync(CancellationToken ct);

    /// <summary>The alerts that hold back each of the tenant's rules now, the longest first.</summary>
    Task<ILookup<Guid, AlertHoldBack>> GetHoldBacksAsync(CancellationToken ct);

    /// <summary>
    /// The periods in which an alert held back <paramref name="ruleId"/>, or any rule when null, the newest first,
    /// and how many there are in all.
    /// </summary>
    Task<(IReadOnlyList<AlertHoldBackPeriod> Items, int TotalCount)> GetHoldBackPeriodsAsync(
        Guid? ruleId, int skip, int take, CancellationToken ct);

    /// <summary>Ends the open hold-backs of each of <paramref name="ruleIds"/>.</summary>
    Task EndHoldBacksAsync(IReadOnlyCollection<Guid> ruleIds, DateTime at, CancellationToken ct);

    /// <summary>Whether an excursion of the rule's condition was open at <paramref name="at"/>.</summary>
    Task<bool> HadExcursionOpenAtAsync(Guid ruleId, DateTime at, CancellationToken ct);

    /// <summary>
    /// The Home Assistant instances (OAuth client ids) that an excursion's instances were
    /// delivered to.
    /// </summary>
    Task<IReadOnlyList<string>> GetHomeAssistantInstancesSentExcursionAsync(Guid excursionId, CancellationToken ct);

    /// <summary>
    /// Returns the tenant's snoozed alert instances whose snooze period has expired as of
    /// <paramref name="asOf"/>, so they can resume escalation.
    /// </summary>
    Task<IReadOnlyList<SnoozedInstanceSnapshot>> GetExpiredSnoozedInstancesAsync(DateTime asOf, CancellationToken ct);

    /// <summary>
    /// Returns a snapshot of every active <see cref="AlertExcursion"/> for the tenant, keyed by
    /// the <see cref="AlertRule"/> id that owns it. Used by <c>alert_state</c> conditions to
    /// reference live alerts cross-rule.
    /// </summary>
    /// <returns>
    /// Dictionary keyed by alert rule id. Each value's <see cref="ActiveAlertSnapshot.State"/> is
    /// always <c>"firing"</c>; downstream evaluators decide the other states from
    /// <see cref="ActiveAlertSnapshot.AcknowledgedAt"/> and <see cref="ActiveAlertSnapshot.DeliveredAt"/>.
    /// </returns>
    Task<IReadOnlyDictionary<Guid, ActiveAlertSnapshot>> GetActiveAlertSnapshotsAsync(CancellationToken ct);
}

/// <summary>
/// An open excursion an interval repeat may be due on (docs/alerts/engine-semantics.md §6.5.7): its
/// rule's stored repeat policy, its unresolved instance's latest send and repeat count, its repeat
/// clock, and the lifecycle fields the engine reads.
/// </summary>
public record RepeatCandidate(
    Guid ExcursionId,
    Guid AlertRuleId,
    Guid InstanceId,
    string Renotify,
    DateTime? RenotifiedAt,
    DateTime? RenotifyFrom,
    int RenotifyCount,
    DateTime? HysteresisStartedAt,
    DateTime? SnoozedUntil,
    int SnoozeCount);

/// <summary>An open alert that Do Not Disturb kept from being sent (<see cref="IAlertRepository.GetMutedAlertsAsync"/>).</summary>
public record MutedAlert(Guid ExcursionId, Guid AlertRuleId, Guid InstanceId);

/// <summary>
/// An open excursion a supersession action is applied to, with the lifecycle fields of its rows
/// (docs/alerts/engine-semantics.md §6.5): the excursion's, and its unresolved instance's when it
/// has one, and the rule's repeat policy and the instance's repeat count, which a release's level is
/// read from.
/// </summary>
public record SupersessionCandidate(
    Guid ExcursionId,
    Guid AlertRuleId,
    DateTime? HysteresisStartedAt,
    DateTime? AcknowledgedAt,
    DateTime? SilencedAt,
    Guid? InstanceId,
    DateTime? SnoozedUntil,
    int SnoozeCount,
    int RenotifyCount = 0,
    string? Renotify = null);

/// <summary>
/// An excursion's opening or close whose work the host still owes: which transition
/// (<see cref="ExcursionTransitionType.ExcursionOpened"/> or
/// <see cref="ExcursionTransitionType.ExcursionClosed"/>), when the work was last taken up, and the
/// excursion's end as it stood when read.
/// </summary>
public record OwedTransition(
    Guid ExcursionId,
    Guid AlertRuleId,
    ExcursionTransitionType Kind,
    DateTime TakenUpAt,
    DateTime? EndedAt);

/// <summary>A failed chat delivery due to be sent again (<see cref="IAlertRepository.GetDueChatRetriesAsync"/>).</summary>
public sealed record DueChatRetry(
    Guid DeliveryId, AlertRuleSeverity Severity, bool AllowThroughDnd, RuleScopeClass ScopeClass);

/// <summary>
/// A chat send with no status yet, or failed, whose alert has not fallen back
/// (<see cref="IAlertRepository.GetSendsOwingFallbackAsync"/>). <paramref name="FallbackReason"/>
/// is the reason written with its failure; null while it is pending.
/// </summary>
public sealed record SendOwingFallback(
    Guid DeliveryId,
    DateTime CreatedAt,
    bool Pending,
    string? FallbackReason,
    AlertRuleSeverity Severity,
    RuleScope Rule);

/// <summary>What <see cref="IAlertRepository.MarkInstanceSuppressedAsync"/> did.</summary>
public enum SuppressionMark
{
    /// <summary>The instance is marked now.</summary>
    Marked,

    /// <summary>Nothing: it was marked before, is gone, or has an answer from every channel of its latest send.</summary>
    NotMarked,

    /// <summary>
    /// Nothing: its latest send has a delivery row with no answer. A process that stopped before it sent the row leaves the
    /// same, so the send may have reached nobody and is not finished.
    /// </summary>
    SendUnanswered,
}
