using System.Collections.Immutable;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Replays a tenant's alert rules against historical glucose readings to show what alerts
/// <em>would</em> have fired had the current rule set been active. Used by the rule editor
/// to give the user feedback on rule sensitivity before committing.
/// </summary>
/// <remarks>
/// Replay is approximate by design. The live engine consumes IOB, COB, predictions, treatments,
/// pump events, and active-alert snapshots — most of which are not reconstructable retroactively
/// without large historical joins. Replay covers the common cases (threshold, sustained, trend,
/// time-of-day, staleness, alert_state-on-already-fired-rules); the FE owns the user-facing
/// limitations banner copy.
/// </remarks>
public interface IAlertReplayService
{
    /// <summary>
    /// Replay enabled rules over a window. When <paramref name="fromUtc"/>/<paramref name="toUtc"/>
    /// are both set, the window is exactly that absolute UTC range. Otherwise, when
    /// <paramref name="localDate"/> is null, the window is the rolling last 24 hours from
    /// "now"; when set, the window is that calendar day midnight-to-midnight in
    /// <paramref name="timezone"/> (UTC if none provided). The rules <paramref name="excludedRuleIds"/> names are replayed as
    /// if they were off: they never fire, silence no other rule, and a rule that reads one never sees it fire.
    /// </summary>
    Task<AlertReplayResult> ReplayAsync(
        DateOnly? localDate,
        string? timezone,
        DateTime? fromUtc,
        DateTime? toUtc,
        IReadOnlyCollection<Guid> excludedRuleIds,
        CancellationToken ct);

    /// <summary>
    /// Replay variant for the rule editor. Runs the same simulation as
    /// <see cref="ReplayAsync"/> but with a single user-provided rule override layered in.
    /// When <paramref name="ruleOverride"/>'s <c>Id</c> matches an existing tenant rule, the
    /// override replaces it for the duration of the replay; when null/empty the override is
    /// appended (so authors can preview a rule before saving). Tenant DB state is never
    /// modified — the override lives in memory for one call. <paramref name="excludedRuleIds"/> can name the
    /// override too.
    /// </summary>
    Task<AlertReplayResult> ReplayDryRunAsync(
        DateOnly? localDate,
        string? timezone,
        DateTime? fromUtc,
        DateTime? toUtc,
        ReplayRuleOverride ruleOverride,
        IReadOnlyCollection<Guid> excludedRuleIds,
        CancellationToken ct);

    /// <summary>
    /// Finds the times <paramref name="ruleOverride"/> would have fired over the recent past, newest
    /// first, so the author of a rule sees the last occasion it applies to before saving it. Only
    /// that rule is evaluated, with the saved rules beside it when its condition reads their state.
    /// </summary>
    /// <param name="ruleOverride">The rule as the editor holds it, saved or not.</param>
    /// <param name="lastDayOnly">
    /// Search the last day only, for a reader limited to the last 24 hours: no earlier reading is
    /// shown to them, so an earlier day would be searched empty and reported as a day the alert
    /// did not start in.
    /// </param>
    /// <param name="ct">Stops the search.</param>
    Task<AlertFiringSearchResult> FindFiringsAsync(ReplayRuleOverride ruleOverride, bool lastDayOnly, CancellationToken ct);
}

/// <summary>A time a rule would have fired.</summary>
/// <param name="At">The instant, UTC.</param>
/// <param name="Kind">
/// <see cref="AlertReplayEventKind.Fired"/>, <see cref="AlertReplayEventKind.SuppressedByDnd"/>
/// when Do Not Disturb would have kept it silent, or <see cref="AlertReplayEventKind.Superseded"/>
/// when a rule that supersedes it would have.
/// </param>
/// <param name="EndedAt">When the alert would have ended, UTC; null when the search found no end, as for one still open at <c>SearchedTo</c>.</param>
public record AlertFiring(DateTime At, AlertReplayEventKind Kind, DateTime? EndedAt = null);

/// <summary>Result of <see cref="IAlertReplayService.FindFiringsAsync"/>. Timestamps are UTC.</summary>
/// <param name="SearchedFrom">
/// Start of the span that was searched. Later than the configured lookback when the search ran
/// out of time.
/// </param>
/// <param name="SearchedTo">End of the span that was searched.</param>
/// <param name="HasReadings">Whether the span holds any glucose reading.</param>
/// <param name="Total">How many times the rule would have fired in the span.</param>
/// <param name="Firings">The most recent of them, newest first.</param>
public record AlertFiringSearchResult(
    DateTime SearchedFrom,
    DateTime SearchedTo,
    bool HasReadings,
    int Total,
    IReadOnlyList<AlertFiring> Firings);

/// <summary>
/// Thrown when a replay request's resolved window is longer than the configured maximum
/// (<c>AlertEvaluation:MaxReplayWindow</c>). Replay evaluates every enabled rule at each reading
/// and re-enriches each tick from the historical repositories, so an unbounded window is
/// an unbounded amount of work and an unbounded transition log. The request is rejected so the
/// caller narrows it, rather than being answered with a silently truncated window.
/// </summary>
public sealed class ReplayWindowTooLargeException : InputRefusedException
{
    /// <param name="requested">The resolved window span the caller asked for.</param>
    /// <param name="maximum">The configured maximum span.</param>
    public ReplayWindowTooLargeException(TimeSpan requested, TimeSpan maximum)
        : base(FormattableString.Invariant(
            $"Replay window of {requested.TotalHours:F1} hours exceeds the maximum of {maximum.TotalHours:F1} hours."))
    {
        Requested = requested;
        Maximum = maximum;
    }

    /// <summary>The resolved window span the caller asked for.</summary>
    public TimeSpan Requested { get; }

    public TimeSpan Maximum { get; }
}

/// <summary>
/// Thrown when a replay request's window is not between <see cref="Earliest"/> and <see cref="Latest"/>, the
/// days a reading can have with room for the time zone and for the time a rule reads back.
/// </summary>
public sealed class ReplayWindowOutOfRangeException()
    : InputRefusedException(FormattableString.Invariant($"A replay window is between {Earliest:yyyy-MM-dd} and {Latest:yyyy-MM-dd}."))
{
    public static readonly DateOnly Earliest = new(1970, 1, 1);

    public static readonly DateOnly Latest = new(9998, 12, 31);
}

/// <summary>
/// Thrown when a rule changes more often between two replay ticks than the engine steps
/// (docs/alerts/engine-semantics.md §8, the bound): the replay fails rather than return a result
/// cut short.
/// </summary>
public sealed class ReplayStepLimitException : InputRefusedException
{
    private const int MaxQuotedNameLength = 100;

    public ReplayStepLimitException(Guid ruleId, string ruleName, Exception innerException)
        : base($"The rule \"{FoldedText.Capped(ruleName, MaxQuotedNameLength)}\" changes too often between two readings to replay.", innerException)
    {
        RuleId = ruleId;
        RuleName = ruleName;
    }

    public Guid RuleId { get; }

    public string RuleName { get; }
}

/// <summary>
/// In-memory rule definition layered into a dry-run replay. Mirrors the editor's pre-save
/// shape. <see cref="Id"/> is optional: when present and matching an existing rule it
/// replaces it for the replay; otherwise the override is appended to the rule list.
/// <see cref="OnUnknown"/> null is the stored rule's word when <see cref="Id"/> names one, else
/// <c>hold</c>; <see cref="GlucoseFreshnessMinutes"/> null is the stored rule's bound in the same
/// way, else the engine's default.
/// </summary>
public record ReplayRuleOverride(
    Guid? Id,
    string Name,
    Nocturne.Core.Models.Alerts.AlertConditionType ConditionType,
    string ConditionParams,
    Nocturne.Core.Models.Alerts.AlertRuleSeverity Severity,
    bool AllowThroughDnd,
    bool AutoResolveEnabled,
    string? AutoResolveParams,
    string? OnUnknown = null,
    int? GlucoseFreshnessMinutes = null);

/// <summary>
/// Discriminator for the per-rule timeline events surfaced by replay. Defaults to
/// <see cref="Fired"/> so existing callers reading this enum from a value-less event keep
/// their semantics. <see cref="AutoResolved"/> mirrors the live engine's
/// <c>resolution_reason="auto_resolve"</c> path; <see cref="SuppressedByDnd"/> and
/// <see cref="Superseded"/> mirror the "instance created, dispatch skipped" outcome of an opening
/// under Do Not Disturb, or while a rule that supersedes it is open (docs/alerts/engine-semantics.md §6.5.6).
/// <see cref="Closed"/> is the end of an alert whose condition stayed false for its hysteresis window.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertReplayEventKind>))]
public enum AlertReplayEventKind
{
    [EnumMember(Value = "fired"), JsonStringEnumMemberName("fired")]
    Fired = 0,

    [EnumMember(Value = "auto_resolved"), JsonStringEnumMemberName("auto_resolved")]
    AutoResolved = 1,

    [EnumMember(Value = "suppressed_by_dnd"), JsonStringEnumMemberName("suppressed_by_dnd")]
    SuppressedByDnd = 2,

    [EnumMember(Value = "superseded"), JsonStringEnumMemberName("superseded")]
    Superseded = 3,

    [EnumMember(Value = "closed"), JsonStringEnumMemberName("closed")]
    Closed = 4,
}

/// <summary>
/// A single point on a rule's replay timeline. <see cref="Kind"/> distinguishes an excursion
/// opening, its close, by itself or by auto-resolve, and an opening that the live engine would have suppressed
/// under DND or while a rule that supersedes it is open. One excursion produces one
/// <see cref="AlertReplayEventKind.Fired"/> (or <see cref="AlertReplayEventKind.SuppressedByDnd"/>, or <see cref="AlertReplayEventKind.Superseded"/>) when it opens, however often its condition goes false
/// and true again inside its hysteresis window; a new excursion after it closes, or after an
/// auto-resolve, produces a second.
/// </summary>
public record AlertReplayEvent(
    DateTime At,
    Guid RuleId,
    string RuleName,
    AlertRuleSeverity Severity,
    AlertReplayEventKind Kind = AlertReplayEventKind.Fired)
{
    /// <summary>
    /// On an opening, what each true forecast and loop condition of the rule, and each true glucose
    /// condition whose limit names a fact, met its comparison with; null when there is none.
    /// </summary>
    public IReadOnlyList<AlertMetPoint>? MetBy { get; init; }

    /// <summary>
    /// On an opening, when the excursion ended, UTC; null when it was still open at the window's end, and on a close.
    /// </summary>
    public DateTime? EndedAt { get; init; }
}

/// <summary>
/// Result of <see cref="IAlertReplayService.ReplayAsync"/>. Window timestamps are UTC; the
/// caller localises for display.
/// </summary>
public record AlertReplayResult(
    DateTime WindowStart,
    DateTime WindowEnd,
    IReadOnlyList<AlertReplayEvent> Events)
{
    /// <summary>
    /// By rule id, the truth over the window of every condition of the rule, groups, NOT and "for at least" included. The
    /// first entry is the root's, which is the rule's own truth. A rule the engine could not evaluate has no entry.
    /// </summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<ConditionTruthLog>> TruthsByRule { get; init; }
        = ImmutableDictionary<Guid, IReadOnlyList<ConditionTruthLog>>.Empty;

    /// <summary>
    /// Per-tick numeric fact snapshots captured from <see cref="Nocturne.Core.Models.SensorContext"/> alongside
    /// rule evaluation. Keyed by snake_case fact name;
    /// values are in the fact's natural unit so the FE can render them directly next to the
    /// matching condition leaf at the playhead (e.g. "Site age &lt; 3d · 1.2d"). Compressed
    /// the same way as the truth log: only points where the rounded display value changed
    /// are emitted, with a baseline at first observation. Empty by default for backward
    /// compatibility.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FactSnapshotPoint>> FactTimelines { get; init; }
        = ImmutableDictionary<string, IReadOnlyList<FactSnapshotPoint>>.Empty;
}
