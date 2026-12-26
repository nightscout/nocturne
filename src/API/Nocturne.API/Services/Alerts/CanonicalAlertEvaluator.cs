using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Default <see cref="ICanonicalAlertEvaluator"/>: selects the reading an alert context is built
/// from (<see cref="AlertReadings"/>) and hands a <see cref="SensorContext"/> and the rules the moved
/// facts select to the <see cref="IAlertOrchestrator"/>.
/// </summary>
/// <remarks>
/// A reading not yet evaluated selects every enabled rule (docs/alerts/engine-semantics.md §5.2); any
/// other moved fact selects the rules that read it (<see cref="RuleTrees.Reads"/>), glucose included
/// when it moved without a reading (<see cref="MovedFacts.GlucoseWithoutReading"/>), and a rule whose
/// facts the engine cannot read is selected by every write. A saved rule (<see cref="MovedFacts.Rules"/>)
/// is selected whatever it reads, and alone when nothing else moved. With no reading selected nothing is
/// evaluated; the sweep then evaluates every wall-clock rule. A selected reading with no glucose value
/// is evaluated with <see cref="ContextForValueless"/>.
/// <para>
/// A reading dated beyond the clock tolerance is not selected, so its arrival evaluates nothing new:
/// the selected reading is the one evaluated before it, and the watermark skips it as such. The
/// arrival is reported to <see cref="IClockAnomalyNotice"/> after the evaluation, whatever the
/// watermark says, unless the caller reports it (<see cref="ReadingReport.ByCaller"/>), and a failure
/// of the notice is only logged.
/// Writers publish in chunks and re-publish readings they have already stored, so the same
/// canonical reading arrives here many times over; <see cref="AlertEvaluationWatermark"/> collapses
/// those repeats to one pass per reading per <see cref="AlertEvaluationWatermark.MaxSkipWindow"/>,
/// claimed before the pass dispatches and released if it does not complete. A repeat still evaluates
/// the rules the batch's other facts select. A pass on a reading it claimed that decided every
/// enabled rule records the reading (<see cref="IEvaluatedReadingStore"/>); the sweep evaluates a
/// newest reading with no such record (<see cref="AlertSweepJob.LostEvaluationGrace"/>). Hysteresis
/// closure, snooze expiry, auto-resolve and wall-clock rules (<see cref="RuleTrees.ReferencesWallClock"/>)
/// are also driven by the timer in <see cref="AlertSweepJob"/>.
/// </para>
/// </remarks>
internal sealed class CanonicalAlertEvaluator : ICanonicalAlertEvaluator
{
    private readonly ICanonicalGlucoseService _canonicalGlucose;
    private readonly IAlertOrchestrator _alertOrchestrator;
    private readonly IAlertRepository _alertRepository;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly AlertEvaluationWatermark _watermark;
    private readonly AlertRuleDecisions _decisions;
    private readonly IEvaluatedReadingStore _evaluatedReadings;
    private readonly IClockAnomalyNotice _clockAnomalyNotice;
    private readonly ILogger<CanonicalAlertEvaluator> _logger;

    public CanonicalAlertEvaluator(
        ICanonicalGlucoseService canonicalGlucose,
        IAlertOrchestrator alertOrchestrator,
        IAlertRepository alertRepository,
        ITenantAccessor tenantAccessor,
        AlertEvaluationWatermark watermark,
        AlertRuleDecisions decisions,
        IEvaluatedReadingStore evaluatedReadings,
        IClockAnomalyNotice clockAnomalyNotice,
        ILogger<CanonicalAlertEvaluator> logger)
    {
        _canonicalGlucose = canonicalGlucose ?? throw new ArgumentNullException(nameof(canonicalGlucose));
        _alertOrchestrator = alertOrchestrator ?? throw new ArgumentNullException(nameof(alertOrchestrator));
        _alertRepository = alertRepository ?? throw new ArgumentNullException(nameof(alertRepository));
        _tenantAccessor = tenantAccessor ?? throw new ArgumentNullException(nameof(tenantAccessor));
        _watermark = watermark ?? throw new ArgumentNullException(nameof(watermark));
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _evaluatedReadings = evaluatedReadings ?? throw new ArgumentNullException(nameof(evaluatedReadings));
        _clockAnomalyNotice = clockAnomalyNotice ?? throw new ArgumentNullException(nameof(clockAnomalyNotice));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// The base context an evaluation pass starts from for <paramref name="latest"/>, the reading
    /// <see cref="AlertReadings"/> selected, and its <paramref name="trend"/>; the
    /// orchestrator's enricher fills in the rest. The reading's age runs from when it was stored
    /// (<see cref="V4RecordBase.CreatedAt"/>), so one that arrives late is fresh on arrival.
    /// </summary>
    /// <remarks>
    /// An older reading that arrives later does not displace it, so it does not refresh the age.
    /// A re-upload or edit of the reading updates its row and keeps its stored time.
    /// </remarks>
    internal static SensorContext ContextFor(SensorGlucose latest, ReadingTrend trend) => new()
    {
        LatestValue = latest.Mgdl.ToDecimal(),
        LatestOutsideSensorRange = latest.OutsideSensorRange,
        LatestTimestamp = latest.Timestamp,
        LatestReceivedAt = latest.CreatedAt,
        TrendRate = trend.Rate,
        TrendBucket = trend.Bucket,
        LastReadingAt = latest.Timestamp,
        LatestSource = ReadingSource.Of(latest),
    };

    /// <summary>
    /// The base context for <paramref name="newest"/>, a reading with no glucose value
    /// (docs/alerts/engine-semantics.md §4, sensor state). Its time and arrival are the newest
    /// reading's, so the context is that reading's; <see cref="SensorContext.LastReadingAt"/> is the
    /// last reading with a value (<paramref name="back"/>), since <c>signal_loss</c> and
    /// <c>staleness</c> mean no reading with a value; and the sensor's state says why the glucose
    /// leaves cannot read it.
    /// </summary>
    internal static SensorContext ContextForValueless(SensorGlucose newest, UsableLookBack back) => new()
    {
        LatestValue = null,
        LatestTimestamp = newest.Timestamp,
        LatestReceivedAt = newest.CreatedAt,
        TrendRate = null,
        LastReadingAt = back.At,
        SensorState = new SensorStateSnapshot(SensorState.NoValue, back.ValuelessSince),
        LatestSource = ReadingSource.Of(newest),
    };

    /// <summary>
    /// The base context of every evaluation, smart snooze and send: <see cref="ContextFor"/> a reading with a value,
    /// <see cref="ContextForValueless"/> one without, and otherwise no glucose value with the time of the
    /// last signal, so a stale value is never presented as a current one. A reading marked
    /// <see cref="StoredAfterSilence"/> is never current, but still names the source whose sensor state counts.
    /// </summary>
    /// <remarks>
    /// The sweep's auto-resolve pass carries no glucose facts on purpose and builds its own, and replay
    /// fills one per tick from the readings it walks.
    /// </remarks>
    /// <param name="last">What the newest selectable reading gives (<see cref="AlertReadings.UsableAsync"/>).</param>
    /// <param name="trendOf">Reads a reading's trend; asked only for a reading whose value the context carries.</param>
    /// <param name="freshAt">
    /// The instant at which the value must be <see cref="AlertReadings.Fresh"/>, for a context that says
    /// what the glucose is now; null for one whose glucose leaves the engine ages itself.
    /// </param>
    internal static async Task<SensorContext> ContextOfAsync(
        UsableReading last, Func<SensorGlucose, Task<ReadingTrend>> trendOf, DateTime? freshAt = null) => last switch
        {
            { Valueless: var (newest, back) } => ContextForValueless(newest, back),
            { Reading: { } usable } when !StoredAfterSilence.Is(usable)
                && (freshAt is not { } now || AlertReadings.Fresh(usable, now) is not null) =>
                ContextFor(usable, await trendOf(usable)),
            { Reading: { } marked } when freshAt is null =>
                ContextFor(marked, default) with { LatestValue = null, LatestOutsideSensorRange = null },
            _ => new SensorContext
            {
                LatestValue = null,
                LatestTimestamp = last.At,
                TrendRate = null,
                LastReadingAt = last.At,
            },
        };

    /// <inheritdoc />
    public async Task<bool> EvaluateAsync(
        MovedFacts moved, ReadingReport report = ReadingReport.Here, CancellationToken ct = default)
    {
        var ran = false;
        try
        {
            var (readAt, now) = _decisions.BeginRead();
            var selection = await AlertReadings.SelectAsync(_canonicalGlucose, now, ct);
            ran = await EvaluateSelectedAsync(selection.Selected, readAt, moved, ct);
            if (report == ReadingReport.Here)
                await _clockAnomalyNotice.ReportReadingIsolatedAsync(selection, now, _logger, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // The write is already stored, and the evaluation runs off its request: a fault here
            // must not stop the next one.
            _logger.LogError(ex, "Alert evaluation against the canonical stream failed");
        }

        return ran;
    }

    /// <returns>Whether this call claimed <paramref name="latest"/> and its pass ran to its end.</returns>
    private async Task<bool> EvaluateSelectedAsync(SensorGlucose? latest, long readAt, MovedFacts moved, CancellationToken ct)
    {
        if (latest is null || moved.IsEmpty) return false;

        var tenantId = _tenantAccessor.TenantId;
        if (tenantId == Guid.Empty) return false;

        var glucose = moved.Facts.Contains(ContextFactWrites.Glucose);
        var reading = glucose && _watermark.TryClaim(tenantId, latest);
        if (glucose && !reading)
        {
            _logger.LogTrace(
                "Glucose rules skipped for tenant {TenantId}: reading at {ReadingTimestamp} was already evaluated",
                tenantId, latest.Timestamp);
        }

        var completed = false;
        AlertPassOutcome? outcome = null;
        try
        {
            var selecting = moved.Facts
                .Where(fact => fact != ContextFactWrites.Glucose || moved.GlucoseWithoutReading)
                .ToHashSet(StringComparer.Ordinal);
            if (reading || selecting.Count > 0 || moved.Rules.Count > 0)
            {
                var enabled = await _alertRepository.GetEnabledRulesAsync(ct);
                var selected = reading
                    ? enabled
                    : enabled.Where(rule => moved.Rules.Contains(rule.Id) || (selecting.Count > 0 && ReadsAny(rule, selecting))).ToList();
                if (selected.Count > 0)
                {
                    var context = await ContextOfAsync(
                        await AlertReadings.UsableAsync(_canonicalGlucose, latest, lastSignalAt: null, ct),
                        reading => ReadingTrend.ForAsync(reading, _canonicalGlucose, ct));
                    outcome = await _alertOrchestrator.EvaluateRulesAsync(
                        selected, enabled.Select(r => r.Id).ToHashSet(), context, readAt, runsAgain: false, ct);
                }
            }
            // The claim stands even when the orchestrator skipped rules: it skips only a rule a
            // later pass has decided, which a repeat of this reading would skip too. A rule that
            // threw is undecided, and one decided without a fact that could not be read is worth
            // deciding again, so the reading is released for the next write or the sweep.
            completed = outcome != AlertPassOutcome.Failed;
        }
        finally
        {
            if (reading && !completed)
                _watermark.Release(tenantId, latest);
        }

        if (reading && outcome == AlertPassOutcome.Decided)
            await RecordEvaluatedAsync(latest, ct);
        return reading;
    }

    /// <summary>
    /// Records <paramref name="latest"/> as evaluated. A failure only costs the sweep one more
    /// evaluation of the reading, so it is logged and the evaluation stands.
    /// </summary>
    private async Task RecordEvaluatedAsync(SensorGlucose latest, CancellationToken ct)
    {
        try
        {
            await _evaluatedReadings.RecordAsync(EvaluatedReading.Of(latest), ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Could not record the reading at {ReadingTimestamp} as evaluated", latest.Timestamp);
        }
    }

    private bool ReadsAny(AlertRuleSnapshot rule, IReadOnlySet<string> facts)
    {
        try
        {
            return RuleTrees.Reads(rule).Any(facts.Contains);
        }
        catch (RustAlertEngineException ex)
        {
            _logger.LogWarning(ex,
                "The engine could not read the facts rule {AlertRuleId} reads; every write evaluates it", rule.Id);
            return true;
        }
    }
}
