using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Populates the optional fields of a <see cref="SensorContext"/> (IOB, COB, predictions,
/// reservoir, site/sensor age, and active-alert snapshots) before evaluation.
/// </summary>
/// <remarks>
/// The orchestrator hands the enricher the base context (latest reading, trend rate and
/// bucket, last reading time) along with the rules being evaluated this pass. The enricher walks the
/// rules' condition trees, decides which optional fields any rule actually needs, and then
/// fetches only those — IOB/COB/predictions/reservoir/site-age/sensor-age/active-alerts plus
/// the looping facts (APS cycle/enaction timestamps, pump/uploader status, active temp basal,
/// active override, sensitivity ratio) — from their respective sources. A rule set that only
/// consults BG and trend triggers no downstream fetches.
///
/// Two entry points: <see cref="EnrichAsync"/> populates state as-of "now" (live alert
/// engine path); <see cref="EnrichAsOfAsync"/> pins every fetch to a historical timestamp,
/// powering the replay walker. Live <see cref="EnrichAsync"/> simply delegates to
/// <see cref="EnrichAsOfAsync"/> with the current time.
/// </remarks>
public interface ISensorContextEnricher
{
    /// <summary>
    /// Returns a <see cref="SensorContext"/> derived from <paramref name="baseContext"/> with
    /// only the optional fields required by <paramref name="rules"/> populated, evaluated at
    /// the current time.
    /// </summary>
    /// <param name="baseContext">Base context already containing <see cref="SensorContext.LatestValue"/>,
    /// <see cref="SensorContext.LatestTimestamp"/>, <see cref="SensorContext.TrendRate"/>, and
    /// <see cref="SensorContext.LastReadingAt"/>.</param>
    /// <param name="rules">Enabled rules being evaluated this pass; their condition trees are walked
    /// to determine which optional fields to populate.</param>
    /// <param name="ct">Stops the reads.</param>
    Task<SensorContext> EnrichAsync(
        SensorContext baseContext,
        IEnumerable<AlertRuleSnapshot> rules,
        CancellationToken ct);

    /// <summary>
    /// Replay-aware variant: every fetch is pinned to <paramref name="asOf"/>. Used by
    /// <c>AlertReplayService</c> to reconstruct what the engine would have seen at a past tick.
    /// </summary>
    /// <remarks>
    /// Differences from <see cref="EnrichAsync"/>:
    /// <list type="bullet">
    /// <item>APS / pump / uploader / temp-basal / state-span fetches use their as-of overloads
    /// (filtering to records with timestamp ≤ <paramref name="asOf"/>).</item>
    /// <item>IOB/COB treatments are sliced to those ending at-or-before <paramref name="asOf"/>.</item>
    /// <item>Predictions are produced by re-running the prediction pipeline with
    /// <paramref name="asOf"/> threaded through every input (glucose readings ≤ asOf,
    /// 24h treatment window ending at asOf, profile resolved at asOf, oref's
    /// <c>currentTimeMillis</c> set to asOf). The forecast is the curve the user would have
    /// had at that tick.</item>
    /// <item>The active-alerts snapshot is taken from <see cref="SensorContext.ActiveAlerts"/>
    /// on <paramref name="baseContext"/>; the enricher does not call the alert repository.
    /// The replay walker computes its own running set across the replay window.</item>
    /// <item>The recent readings are taken from <see cref="SensorContext.GlucoseSeries"/> on
    /// <paramref name="baseContext"/>: the replay walker selects them from the readings it walks.</item>
    /// </list>
    /// </remarks>
    /// <param name="baseContext">Per-tick base context. <see cref="SensorContext.ActiveAlerts"/> and
    /// <see cref="SensorContext.GlucoseSeries"/> are preserved through to the returned context.</param>
    /// <param name="rules">Rules being evaluated this tick.</param>
    /// <param name="asOf">Replay timestamp; every fact in the returned context reflects state
    /// at this instant. UTC.</param>
    /// <param name="sensorReports">The sensor state reports of a window that holds <paramref name="asOf"/>
    /// (<see cref="ReadSensorReportsAsync"/>), or null to read the tick's own.</param>
    /// <param name="ct">Stops the reads.</param>
    Task<SensorContext> EnrichAsOfAsync(
        SensorContext baseContext,
        IEnumerable<AlertRuleSnapshot> rules,
        DateTime asOf,
        IReadOnlyList<ArrivedSensorStateReport>? sensorReports,
        CancellationToken ct);

    /// <summary>
    /// The sensor state reports <see cref="EnrichAsOfAsync"/> reads at any instant from <paramref name="from"/>
    /// to <paramref name="to"/>, read once for all of them; empty when no rule needs one.
    /// </summary>
    Task<IReadOnlyList<ArrivedSensorStateReport>> ReadSensorReportsAsync(
        IEnumerable<AlertRuleSnapshot> rules,
        DateTime from,
        DateTime to,
        CancellationToken ct);
}
