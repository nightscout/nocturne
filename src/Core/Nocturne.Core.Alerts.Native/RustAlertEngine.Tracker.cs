namespace Nocturne.Core.Alerts.Native;

public static partial class RustAlertEngine
{
    /// <summary>
    /// Advances the excursion state machine for one evaluation's truth, decided elsewhere
    /// (docs/alerts/engine-semantics.md §6).
    /// </summary>
    /// <exception cref="RustAlertEngineException">
    /// The engine rejected the request or returned a response <see cref="ParseTrackerResponse"/> refuses.
    /// </exception>
    public static RustTrackerResponse TrackerProcess(RustTrackerProcessRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ParseTrackerResponse(AlertsInterop.TrackerProcess(Serialize(request)), "tracker_process");
    }

    /// <summary>Closes the tracker's excursion, if it has one, from any state (§6.2).</summary>
    /// <exception cref="RustAlertEngineException">
    /// The engine rejected the request or returned a response <see cref="ParseTrackerResponse"/> refuses.
    /// </exception>
    public static RustTrackerResponse TrackerForceClose(RustTrackerForceCloseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ParseTrackerResponse(AlertsInterop.TrackerForceClose(Serialize(request)), "tracker_force_close");
    }

    /// <summary>
    /// Closes the tracker's excursion when it is in hysteresis and the window has elapsed (§6.1).
    /// The returned tracker can differ even on a <c>none</c> transition, so persist it either way.
    /// </summary>
    /// <exception cref="RustAlertEngineException">
    /// The engine rejected the request or returned a response <see cref="ParseTrackerResponse"/> refuses.
    /// </exception>
    public static RustTrackerResponse TrackerCloseElapsedHysteresis(RustTrackerCloseElapsedHysteresisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ParseTrackerResponse(
            AlertsInterop.TrackerCloseElapsedHysteresis(Serialize(request)), "tracker_close_elapsed_hysteresis");
    }

    /// <summary>
    /// Applies one action to the open excursion's lifecycle (docs/alerts/engine-semantics.md §6.5).
    /// A refusal is a transition, not an exception.
    /// </summary>
    /// <exception cref="RustAlertEngineException">
    /// The engine rejected the request or returned a response <see cref="ParseTrackerActResponse"/> refuses.
    /// </exception>
    public static RustTrackerActResponse TrackerAct(RustTrackerActRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ParseTrackerActResponse(AlertsInterop.TrackerAct(Serialize(request)), "tracker_act");
    }

    /// <summary>
    /// A rule's snooze policy as the engine reads it (docs/alerts/engine-semantics.md §6.5); null
    /// <paramref name="clientConfiguration"/> is the default policy.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request or returned no policy.</exception>
    public static RustSnoozePolicy SnoozePolicy(string? clientConfiguration)
    {
        var response = ParseResponse<RustSnoozePolicyResponse>(
            AlertsInterop.SnoozePolicy(Serialize(new RustSnoozePolicyRequest { ClientConfiguration = clientConfiguration })),
            "snooze_policy");
        Require(response.Policy is not null, "snooze_policy", "policy");
        return response.Policy!;
    }

    /// <summary>
    /// A successful act envelope carries <c>transition</c> and <c>tracker</c>; the transition carries
    /// <c>lapse</c>, <c>released</c>, <c>interval</c>, <c>quiet</c> and <c>refusal</c> exactly on the
    /// outcomes that have them. A re-notification has exactly one cause: a lapse, a release or an
    /// interval.
    /// </summary>
    internal static RustTrackerActResponse ParseTrackerActResponse(string responseJson, string operation)
    {
        var response = ParseResponse<RustTrackerActResponse>(responseJson, operation);
        Require(response.Transition is not null, operation, "transition");
        var transition = response.Transition!;
        var type = transition.Type;
        Require(
            (type is RustLifecycleOutcome.SnoozeExtended or RustLifecycleOutcome.SnoozeEnded
                 || (type == RustLifecycleOutcome.Renotify && !transition.Released && !transition.Interval))
                == (transition.Lapse is not null),
            operation, "transition.lapse");
        Require(!transition.Released || type == RustLifecycleOutcome.Renotify, operation, "transition.released");
        Require(!transition.Interval || type == RustLifecycleOutcome.Renotify, operation, "transition.interval");
        Require(!(transition.Released && transition.Interval), operation, "transition.interval");
        Require(
            (type is RustLifecycleOutcome.SnoozeEnded or RustLifecycleOutcome.SilenceEnded) == (transition.Quiet is not null),
            operation, "transition.quiet");
        Require((type == RustLifecycleOutcome.Refused) == (response.Transition.Refusal is not null), operation, "transition.refusal");
        Require(response.Tracker is not null, operation, "tracker");
        Require(response.Tracker!.State is null || response.Tracker.UpdatedAt is not null, operation, "tracker.updated_at");
        return response;
    }

    /// <summary>
    /// A successful tracker envelope carries <c>transition</c> and <c>tracker</c>. The transition
    /// carries <c>close_reason</c> exactly when it is a close, and a tracker holding a <c>state</c>
    /// carries its <c>updated_at</c>.
    /// </summary>
    internal static RustTrackerResponse ParseTrackerResponse(string responseJson, string operation)
    {
        var response = ParseResponse<RustTrackerResponse>(responseJson, operation);
        Require(response.Transition is not null, operation, "transition");
        Require(
            (response.Transition!.Type == RustTransition.Closed) == (response.Transition.CloseReason is not null),
            operation, "transition.close_reason");
        Require(response.Tracker is not null, operation, "tracker");
        Require(response.Tracker!.State is null || response.Tracker.UpdatedAt is not null, operation, "tracker.updated_at");
        return response;
    }
}
