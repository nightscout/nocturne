using System.Diagnostics.CodeAnalysis;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Lazy populator for <see cref="SensorContext"/> optional fields. Walks the rules being
/// evaluated this pass once, decides which optional fields need real values, and only fetches
/// data the rules will actually consult.
/// </summary>
/// <remarks>
/// Why lazy: a tenant whose only enabled rule is a glucose threshold should not pay for an
/// IOB calculation, a treatments query, a predictions call, and a device-events lookup on
/// every reading. Each branch in <see cref="EnrichAsOfAsync"/> is gated on the corresponding
/// flag in <see cref="DataNeedsSet"/>.
///
/// Treatments are fetched once and shared between IOB and COB when both are needed — they
/// are the most expensive shared dependency.
///
/// <see cref="IPredictionService"/> is resolved through the service provider so the alert
/// engine continues to function in deployments where prediction is not configured (the type
/// is registered conditionally based on <c>PredictionOptions</c>).
///
/// Live and replay paths share a single internal dispatch; <see cref="EnrichAsync"/>
/// passes "now" as the as-of timestamp, and <c>EnrichAsOfAsync</c> passes the replay tick.
/// Replay reads the forecast as of its tick, skips the active-alerts repo fetch (the replay walker
/// maintains its own running set across the window and threads it in via
/// <see cref="SensorContext.ActiveAlerts"/>), and reads no recent readings: the walker
/// selects <see cref="SensorContext.GlucoseSeries"/> from the readings it walks, by
/// <see cref="RecentReadings"/> as this does.
///
/// Data-source dependencies are bundled into <see cref="SensorContextEnricherDependencies"/>
/// so this constructor stays focused on orchestration concerns (service provider for the
/// optional prediction service, time, logging) rather than plumbing.
/// </remarks>
internal sealed class SensorContextEnricher : ISensorContextEnricher
{
    /// <summary>How far back <see cref="FetchRecentTreatmentsAsync"/> reads. IOB and COB come
    /// from <see cref="IIobCobReader"/>.</summary>
    private const int TreatmentLookbackHours = 24;

    /// <summary>Predictions are produced at fixed intervals from "now"; this is the cadence
    /// used by both AID device-status uploads and the oref WASM curve.</summary>
    private const int PredictionIntervalMinutes = 5;
    private const long MinuteMs = 60_000;

    private readonly SensorContextEnricherDependencies _deps;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SensorContextEnricher> _logger;

    public SensorContextEnricher(
        SensorContextEnricherDependencies deps,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILogger<SensorContextEnricher> logger)
    {
        _deps = deps;
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task<SensorContext> EnrichAsync(
        SensorContext baseContext,
        IEnumerable<AlertRuleSnapshot> rules,
        CancellationToken ct)
        => EnrichForAsync(baseContext, RuleDataNeeds.Walk(rules, _logger), ct);

    /// <summary><see cref="EnrichAsync"/> for needs already read from the rules.</summary>
    internal Task<SensorContext> EnrichForAsync(SensorContext baseContext, DataNeedsSet needs, CancellationToken ct)
        => EnrichInternalAsync(
            baseContext, needs, _timeProvider.GetUtcNow().UtcDateTime, isReplay: false, sensorReports: null, ct);

    /// <inheritdoc/>
    public Task<SensorContext> EnrichAsOfAsync(
        SensorContext baseContext,
        IEnumerable<AlertRuleSnapshot> rules,
        DateTime asOf,
        IReadOnlyList<ArrivedSensorStateReport>? sensorReports,
        CancellationToken ct)
        => EnrichInternalAsync(baseContext, RuleDataNeeds.Walk(rules, _logger), asOf, isReplay: true, sensorReports, ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ArrivedSensorStateReport>> ReadSensorReportsAsync(
        IEnumerable<AlertRuleSnapshot> rules, DateTime from, DateTime to, CancellationToken ct)
        => RuleDataNeeds.Walk(rules, _logger).NeedsSensorState
            ? await _deps.SensorStates.GetWindowAsync(from - SensorStateReports.MaxAge, to, ct)
            : [];

    /// <summary>
    /// Single dispatch path used by both <see cref="EnrichAsync"/> and <see cref="EnrichAsOfAsync"/>.
    /// <paramref name="now"/> is the time every fetch is pinned to (the live clock for the
    /// orchestrator path, the replay tick for replay). <paramref name="isReplay"/> toggles
    /// branches that don't have a sensible historical answer (predictions, active alerts).
    /// </summary>
    private async Task<SensorContext> EnrichInternalAsync(
        SensorContext baseContext,
        DataNeedsSet needs,
        DateTime now,
        bool isReplay,
        IReadOnlyList<ArrivedSensorStateReport>? sensorReports,
        CancellationToken ct)
    {
        var enriched = baseContext;
        var newestAt = isReplay ? now : NewestRecordAt(now);

        // Read uncached and calculated here, not through IIobCobReader.ReadTotalAsync: its live
        // reading can be a minute old, older than the treatment that triggered this evaluation.
        if (needs.NeedsIob || needs.NeedsCob)
        {
            var inputs = await ReadIobCobInputsAsync(now, ct);
            if (inputs is not null)
            {
                if (needs.NeedsIob)
                    enriched = enriched with { IobUnits = await ComputeIobAsync(now, inputs, live: !isReplay, ct) };
                if (needs.NeedsCob)
                    enriched = enriched with { CobGrams = await ComputeCobAsync(now, inputs, live: !isReplay, ct) };
            }
        }

        if (needs.NeedsPredicted)
        {
            // Live: the prediction service anchors at its own UtcNow. Replay: we pin the
            // forecast to the tick so a `predicted` rule sees the curve the user would have
            // had at that moment (oref runs against treatments/glucose ≤ tick, profile
            // resolved at tick, oref's `currentTimeMillis` set to tick).
            var asOf = isReplay
                ? new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc))
                : (DateTimeOffset?)null;
            var latest = baseContext.SensorState?.State is SensorState.NoValue ? null : RecentReadings.NewestOf(baseContext);
            var (predictions, curves) = await FetchPredictionsAsync(asOf, now, latest, ct);
            enriched = enriched with { Predictions = predictions, PredictionCurves = curves };
        }

        // Replay fills the series per tick from the readings it walks (AlertReplayService).
        if (needs.NeedsGlucoseSeries && !isReplay && RecentReadings.NewestOf(baseContext) is { } newest)
        {
            enriched = With(
                enriched,
                await ReadAsync("recent readings", () => RecentReadings.ReadAsync(newest, _deps.CanonicalGlucose, ct), ct),
                static (ctx, series) => ctx with { GlucoseSeries = series });
        }

        if (needs.NeedsReservoir)
        {
            enriched = With(
                enriched,
                await ReadFoundAsync("reservoir", () => _deps.Reservoir.GetEstimateAsync(isReplay ? now : null, ct), ct),
                static (ctx, estimate) => ctx with
                {
                    ReservoirUnits = estimate.Value?.Units,
                    ReservoirIsLowerBound = estimate.Value?.IsLowerBound ?? false,
                    ReservoirIsUpperBound = estimate.Value?.IsUpperBound ?? false,
                    ReservoirFloor = estimate.Value?.Floor,
                });
        }

        if (needs.NeedsSiteAge)
        {
            enriched = With(
                enriched,
                await ReadFoundAsync(
                    "site change", () => _deps.DeviceEvents.GetLatestOfAnyTypeAsync(DeviceRenewals.Site, newestAt, ct), ct),
                static (ctx, change) => ctx with { LastSiteChangeAt = change.Value?.Timestamp });
        }

        if (needs.NeedsSensorAge)
        {
            enriched = With(
                enriched,
                await ReadFoundAsync(
                    "sensor start",
                    () => _deps.DeviceEvents.GetLatestByEventTypeAsync(DeviceEventType.SensorStart, newestAt, ct),
                    ct),
                static (ctx, start) => ctx with { LastSensorStartAt = start.Value?.Timestamp });
        }

        if (needs.NeedsActiveAlerts)
        {
            // Live: pull the canonical snapshot from the alert repo. Replay: the walker
            // computes its own running tally across the replay window and threads it into
            // baseContext.ActiveAlerts before each tick — preserve that as-is.
            if (!isReplay)
            {
                enriched = await ReadAsync("active alerts", () => _deps.Alerts.GetActiveAlertSnapshotsAsync(ct), ct) is { } activeAlerts
                    ? enriched with { ActiveAlerts = activeAlerts }
                    : enriched with { ActiveAlertsUnknown = true };

                // When the read fails every rule counts as deleted, so no alert is resolved on a guess.
                var deleted = await ReadAsync(
                    "rules an alert-state condition names",
                    () => _deps.Alerts.GetDeletedRuleIdsAsync(needs.ReferencedAlertRules, ct), ct);
                enriched = enriched with
                {
                    DeletedAlertRules = deleted ?? needs.ReferencedAlertRules,
                    DeletedAlertRulesUnread = deleted is null,
                };
            }
        }

        var pumpModeSpans = new Lazy<Task<PumpModeSpans?>>(() => ReadAsync("pump modes", () => ReadPumpModeSpansAsync(now, isReplay, ct), ct));
        enriched = await EnrichLoopingFactsAsync(enriched, needs, now, isReplay, pumpModeSpans, sensorReports, ct);
        var leafZone = needs.NeedsTenantTimeZone ? await ReadZoneAsync(ct) : default;
        if (needs.NeedsTenantTimeZone && !leafZone.Unread)
            enriched = enriched with { TenantTimeZoneId = leafZone.Id };
        enriched = await EnrichPhase2FactsAsync(enriched, needs, now, pumpModeSpans, ct);
        if (!isReplay && pumpModeSpans.IsValueCreated)
            enriched = enriched with { PumpModesRead = (await pumpModeSpans.Value)?.Read };

        // DND state is fetched unconditionally — engine-level suppression in the orchestrator
        // applies to every rule regardless of whether its tree references the do_not_disturb
        // condition fact. Gating on a NeedsDoNotDisturb walker flag would silently exempt
        // every typical glucose/threshold rule from suppression, which is the opposite of
        // what users expect. The lookups are one indexed row from `tenant_alert_settings` plus
        // the tenant's uncleared `dnd_windows` (partial-index scan) per evaluation pass — cheap
        // enough to make unconditional. Runs after Phase 2 so `enriched.TenantTimeZoneId`
        // (populated from the canonical PatientRecord) is available to interpret the scheduled
        // DND window.
        if (!isReplay)
        {
            // A zone a leaf needed was read above, failed or not; otherwise the service reads it, since
            // the schedule needs it.
            var knownZone = needs.NeedsTenantTimeZone ? leafZone
                : string.IsNullOrEmpty(enriched.TenantTimeZoneId) ? (KnownZone?)null
                : new KnownZone(enriched.TenantTimeZoneId);
            var dnd = await _deps.DoNotDisturb.ReadAsync(now, knownZone: knownZone, ct: ct);
            if (string.IsNullOrEmpty(enriched.TenantTimeZoneId))
                enriched = enriched with { TenantTimeZoneId = dnd.ZoneId };

            var scheduleGuessed = dnd.ZoneUnread && !dnd.ManualActive;
            enriched = enriched with
            {
                ActiveDoNotDisturb = scheduleGuessed ? null : dnd.Resolution.ActiveDoNotDisturb,
                ActiveDoNotDisturbUnknown = scheduleGuessed,
                ActiveDndScopes = dnd.Resolution.Scopes,
            };
        }

        return enriched;
    }

    /// <summary>
    /// Populates the Phase-2 leaf inputs (glucose bucket, last-carb/bolus,
    /// pump-mode and generic state-span snapshots) when their corresponding needs flags are set.
    /// </summary>
    private async Task<SensorContext> EnrichPhase2FactsAsync(
        SensorContext baseCtx, DataNeedsSet needs, DateTime now,
        Lazy<Task<PumpModeSpans?>> pumpModeSpans, CancellationToken ct)
    {
        var enriched = baseCtx;

        // The target-range entry in effect gives the glucose bucket (BucketOf) and the target_low and
        // target_high a limit can name, so both read one resolution. A failed read is not
        // "no entry": it leaves the bucket absent too, so only the rules that read them wait.
        var bucketReading = needs.NeedsGlucoseBucket ? enriched.LatestValue : null;
        if (needs.NeedsTargetRange || bucketReading is not null)
        {
            try
            {
                var entry = await _deps.TargetRanges.FindBGTargetEntryAsync(now.ToMills(), ct: ct);
                if (needs.NeedsTargetRange && entry is not null)
                    enriched = enriched with { TargetLow = entry.Low.ToDecimal(), TargetHigh = entry.High.ToDecimal() };
                if (bucketReading is { } latestValue)
                    enriched = enriched with { GlucoseBucket = BucketOf(latestValue, entry) };
                // Replay hands on the instant of the tick before while it is still ahead.
                if (enriched.TargetRangeHoldsUntil is not { } until || until <= now)
                {
                    enriched = enriched with
                    {
                        TargetRangeHoldsUntil = await _deps.TargetRanges.BGTargetHoldsUntilAsync(now, ct),
                    };
                }
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                _logger.LogWarning(ex, "Failed to resolve the target range; glucose-bucket and target evaluators will read as unknown");
            }
        }

        if (needs.NeedsTreatments)
        {
            var last = await ReadAsync("recent treatments", () => ReadLastDosesAsync(now, ct), ct);
            enriched = enriched with
            {
                LastCarbAt = last?.CarbAt,
                LastCarbUnknown = last is null,
                LastBolusAt = last?.BolusAt,
                LastBolusUnknown = last is null,
            };
        }

        if (needs.NeedsFluid)
        {
            enriched = With(
                enriched,
                await ReadAsync(
                    "fluid intakes",
                    () => _deps.Fluid.GetFluidIntakesAsync(FluidNow.LatestScan, 0, to: now, cancellationToken: ct),
                    ct),
                static (ctx, recent) => ctx with
                {
                    LastFluidAt = recent.FirstOrDefault(r => r.VolumeMl > 0)?.Mills.ToUtcDateTime(),
                });
        }

        if (needs.NeedsPumpModes)
        {
            enriched = await pumpModeSpans.Value is { } spans
                ? enriched with { ActivePumpModes = ActivePumpModes(spans.Sent) }
                : enriched with { ActivePumpModesUnknown = true };
        }

        if (needs.ReferencedStateSpans.Count > 0)
        {
            var dict = new Dictionary<(StateSpanCategory, string?), StateSpanSnapshot>(needs.ReferencedStateSpans.Count);
            var unread = new HashSet<(StateSpanCategory, string?)>();
            var overrun = new HashSet<(StateSpanCategory, string?)>();
            foreach (var key in needs.ReferencedStateSpans)
            {
                var read = await ReadAsync(
                    "state spans",
                    async () =>
                    {
                        // Before the active span, so that a span stored between the reads is found active.
                        var isOverrun = await _deps.StateSpans.IsOverrunAtAsync(key.Category, key.State, now, ct);
                        var startedAt = key.Category == StateSpanCategory.Profile
                            ? await ActiveProfileStartAsync(key.State, now, ct)
                            : (await _deps.StateSpans.GetActiveAtAsync(key.Category, key.State, now, ct))?.StartTimestamp;
                        if (startedAt is null && isOverrun)
                            overrun.Add(key);
                        return new ReadInstant(startedAt);
                    },
                    ct);
                if (read is null)
                    unread.Add(key);
                else if (read.At is { } start)
                {
                    dict[key] = new StateSpanSnapshot(key.Category, key.State, start);
                }
            }
            enriched = enriched with
            {
                ActiveStateSpans = dict,
                ActiveStateSpansUnknown = unread,
                OverrunStateSpans = overrun,
            };
        }

        if (needs.NeedsSleepSession)
        {
            var sessions = await ReadAsync(
                "sleep session",
                () => _deps.Sleep.GetSessionsAsync(from: now, to: now, limit: 1, cancellationToken: ct),
                ct);
            enriched = enriched with { SleepSessionActive = sessions?.Any() ?? false, SleepSessionUnknown = sessions is null };
        }

        if (needs.ReferencedTrackerDefinitions.Count > 0)
        {
            // One query for the whole referenced set. `now` is the live clock for
            // orchestrator/sweep passes and the replay tick for replay, so the same
            // fetch answers "active at this instant" in both paths.
            var references = await ReadAsync(
                "trackers",
                () => _deps.Trackers.GetActiveTrackerReferencesAsync(needs.ReferencedTrackerDefinitions, now, ct),
                ct);
            enriched = references is null
                ? enriched with { ActiveTrackersUnknown = true }
                : enriched with { ActiveTrackers = references };
        }

        return enriched;
    }

    private async Task<KnownZone> ReadZoneAsync(CancellationToken ct)
    {
        try
        {
            return new KnownZone(await _deps.TherapySettings.GetTimezoneAsync(ct: ct));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to resolve tenant timezone; time-of-day/day-of-week evaluators will fall back to UTC");
            return new KnownZone(null, Unread: true);
        }
    }

    /// <summary>
    /// What <paramref name="read"/> returns, or null when it fails: the caller then marks the fact as unread,
    /// which leaves only the rules that read it unknown.
    /// </summary>
    private async Task<T?> ReadAsync<T>(string what, Func<Task<T>> read, CancellationToken ct) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to read the {Fact} for alert evaluation; it will read as unknown", what);
            return null;
        }
    }

    /// <summary><see cref="ReadAsync{T}"/> for a read whose own answer can be null: nothing was found.</summary>
    private Task<Found<T>?> ReadFoundAsync<T>(string what, Func<Task<T?>> read, CancellationToken ct) where T : class =>
        ReadAsync(what, async () => new Found<T>(await read()), ct);

    /// <summary>
    /// <paramref name="context"/> with a fact that is unknown whenever it is absent: as <paramref name="apply"/>
    /// sets it from what was <paramref name="read"/>, or absent and marked when the read failed.
    /// </summary>
    private static SensorContext With<T>(
        SensorContext context, T? read, Func<SensorContext, T, SensorContext> apply) where T : class =>
        read is null ? context with { AbsentFactUnread = true } : apply(context, read);

    /// <summary>
    /// The latest date of a record a live fact is read from. A device clock can run ahead, and the engine says
    /// so of the fact; a record no clock error explains (<see cref="FutureDatedReadings.Margin"/>) would stay the
    /// newest one until its date.
    /// </summary>
    private static DateTime NewestRecordAt(DateTime now) => now + FutureDatedReadings.Margin;

    /// <summary>A completed read of one record: it, or null when there is none.</summary>
    private sealed record Found<T>(T? Value) where T : class;

    /// <summary>A completed read of the uploader battery, or null when no recent level was found.</summary>
    private sealed record UploaderLevel(int? Percent);

    /// <summary>A completed read of when something last started or ran, or null when it did not.</summary>
    private sealed record ReadInstant(DateTime? At);

    /// <summary>
    /// The bucket of <paramref name="glucoseMgdl"/> by <paramref name="entry"/>'s boundaries. The
    /// consensus in-range band stands in for a range there is none of: no entry, or a single target
    /// (low and high equal), which is what a pump or loop aims at and not where glucose is low or high.
    /// </summary>
    private static GlucoseBucket BucketOf(decimal glucoseMgdl, TargetRangeEntry? entry)
    {
        var low = GlucoseConstants.TargetBottomMgdl.ToDecimal();
        var high = GlucoseConstants.TargetTopMgdl.ToDecimal();
        if (entry is not null && entry.Low.ToDecimal() != entry.High.ToDecimal())
            (low, high) = (entry.Low.ToDecimal(), entry.High.ToDecimal());
        return GlucoseBucketResolver.Compute(
            glucoseMgdl, low, high, entry?.VeryLow, entry?.TightHigh, entry?.VeryHigh);
    }

    /// <summary>
    /// Populates the looping-related facts (APS cycle/enaction/sensitivity, pump status and
    /// suspension, temp basal, uploader, override) when their corresponding needs flags are
    /// set. Extracted from <see cref="EnrichInternalAsync"/> to keep that method focused on
    /// dispatch — this section grew to ~90 LOC of fetch-and-project once cold-start flags
    /// and freshness gating landed.
    /// </summary>
    private async Task<SensorContext> EnrichLoopingFactsAsync(
        SensorContext baseCtx, DataNeedsSet needs, DateTime now, bool isReplay,
        Lazy<Task<PumpModeSpans?>> pumpModeSpans,
        IReadOnlyList<ArrivedSensorStateReport>? sensorReports, CancellationToken ct)
    {
        var enriched = baseCtx;

        // For replay we pin to `now` (the replay tick). The HasEver* flag is computed from the
        // same as-of-bounded result, so a fact only "exists" if it was observed by `now`; future
        // facts must not leak backwards into the replay window.
        DateTime? asOf = isReplay ? now : NewestRecordAt(now);

        if (needs.NeedsLastApsCycle || needs.NeedsLastApsEnacted || needs.NeedsSensitivityRatio)
        {
            if (needs.NeedsLastApsCycle)
            {
                enriched = With(
                    enriched,
                    await ReadAsync(
                        "loop cycle",
                        async () => new ReadInstant(await _deps.ApsSnapshots.GetLatestTimestampAsOfAsync(asOf, ct)),
                        ct),
                    static (ctx, cycle) => ctx with { LastApsCycleAt = cycle.At, HasEverApsCycled = cycle.At.HasValue });
            }
            if (needs.NeedsLastApsEnacted)
            {
                enriched = With(
                    enriched,
                    await ReadAsync(
                        "loop enactment",
                        async () => new ReadInstant(await _deps.ApsSnapshots.GetLatestEnactedTimestampAsync(asOf, ct)),
                        ct),
                    static (ctx, enacted) => ctx with { LastApsEnactedAt = enacted.At });
            }
            if (needs.NeedsSensitivityRatio)
            {
                enriched = With(
                    enriched,
                    await ReadAsync(
                        "sensitivity ratio",
                        async () => Tuple.Create(await _deps.ApsSnapshots.GetLatestSensitivityRatioAsync(asOf, ct)),
                        ct),
                    static (ctx, ratio) => ctx with
                    {
                        SensitivityRatio = ratio.Item1,
                        HasEverApsSensitivity = ratio.Item1.HasValue,
                    });
            }
        }

        if (needs.NeedsApsDetermination)
        {
            // At any age: the engine judges the determination's freshness (engine-semantics.md §3).
            enriched = With(
                enriched,
                await ReadFoundAsync(
                    "loop determination",
                    async () => (await _deps.ApsSnapshots.GetAsync(
                            from: null, to: asOf, device: null, source: null, limit: 1, offset: 0, descending: true, ct: ct))
                        .FirstOrDefault() is { } latest
                            ? ApsDeterminations.Of(latest)
                            : null,
                    ct),
                static (ctx, determination) => ctx with { ApsDetermination = determination.Value });
        }

        if (needs.NeedsPumpStatus)
        {
            var read = await ReadFoundAsync("pump status", () => ReadPumpAsync(asOf, ct), ct);
            enriched = With(enriched, read, static (ctx, _) => ctx);
            if (read?.Value is { } pump)
            {
                enriched = enriched with
                {
                    PumpBatteryPercent = pump.BatteryPercent,
                    HasEverPumpSnapshot = true,
                };

                // Freshness gate: only project active pump-suspension when the underlying pump
                // snapshot is itself fresh — prevents suspension state latching after the
                // uploader goes offline.
                // Strictly less-than: a snapshot exactly at the threshold is treated as stale,
                // biasing toward "unknown" rather than "still suspended" at the edge of upload timing.
                var pumpFresh = (now - pump.At) < _deps.Options.Value.PumpFreshnessThreshold;
                if (pumpFresh)
                {
                    var spans = await pumpModeSpans.Value;
                    if (spans is null)
                        enriched = enriched with { ActivePumpSuspensionUnknown = true };
                    else if (OpenSuspension(spans.Sent) is { } span)
                    {
                        enriched = enriched with
                        {
                            ActivePumpSuspension = new PumpSuspensionSnapshot(span.StartTimestamp)
                        };
                    }
                }
            }
        }

        if (needs.NeedsTempBasal)
        {
            var running = await ReadRunningTempBasalAsync(now, ct);
            var projected = running.Piece is { } piece && piece.DeliveredRate() is { } rate
                ? ProjectTempBasal(piece, rate)
                : null;
            enriched = enriched with
            {
                ActiveTempBasal = projected,
                ActiveTempBasalUnknown = running.IsUnknown || (projected is null && running.Piece?.DeliveredRate() is not null),
            };
        }

        if (needs.NeedsUploaderStatus)
        {
            enriched = With(
                enriched,
                await ReadAsync(
                    "uploader status",
                    async () => new UploaderLevel(await RecentUploaderBattery.ReadAsync(
                        _deps.UploaderSnapshots, now, isReplay ? now : DeviceClockSkew.LatestCredible(now), ct)),
                    ct),
                static (ctx, uploader) => ctx with
                {
                    UploaderBatteryPercent = uploader.Percent,
                    HasEverUploaderSnapshot = uploader.Percent is not null,
                });
        }

        if (needs.NeedsTransmitterStatus)
        {
            enriched = With(
                enriched,
                await ReadFoundAsync(
                    "transmitter status",
                    async () => TransmitterStatus.From(
                        await _deps.UploaderSnapshots.GetLatestOfTypeAsync(TransmitterStatus.UploaderType, asOf, ct)),
                    ct),
                static (ctx, transmitter) => ctx with
                {
                    TransmitterVoltageA = transmitter.Value?.VoltageA,
                    TransmitterVoltageB = transmitter.Value?.VoltageB,
                    TransmitterResistance = transmitter.Value?.Resistance,
                    TransmitterDays = transmitter.Value?.Days,
                });
        }

        if (needs.NeedsOverride)
        {
            var running = await ReadAsync(
                "override",
                async () => new ReadInstant((await _deps.StateSpans.GetActiveAtAsync(
                    StateSpanCategory.Override, state: null, at: now, ct))?.StartTimestamp),
                ct);
            var start = running?.At;
            var unread = running is null;
            if (!isReplay)
            {
                var deviceStatus = await ReadAsync("overrides of device statuses", () => DeviceStatusOverridesAsync(now, ct), ct);
                unread |= deviceStatus is null;
                if (running is not null)
                    start ??= StartingAhead(deviceStatus ?? [], now).MinBy(s => s.StartTimestamp)?.StartTimestamp;
                enriched = enriched with
                {
                    OverridesRead = deviceStatus is null
                        ? null
                        : new SpansRead(now, deviceStatus.Select(s => (DateTime?)s.StartTimestamp).Max()),
                };
            }
            enriched = enriched with
            {
                ActiveOverride = start is { } at ? new OverrideSnapshot(at) : null,
                ActiveOverrideUnknown = start is null && unread,
            };
        }

        if (needs.NeedsSensorState)
        {
            var before = enriched;
            enriched = With(
                before,
                await ReadAsync("sensor state", () => WithReportedSensorStateAsync(before, now, sensorReports, ct), ct),
                static (_, reported) => reported);
        }

        return enriched;
    }

    /// <summary>
    /// The sensor state the newest recent <see cref="Nocturne.Core.Models.V4.SensorStateReport"/> of the newest reading's source states
    /// (<see cref="SensorStateReports"/>), with the instant the engine stops counting it. A state other
    /// than ok replaces the <see cref="SensorState.NoValue"/> the base context may carry for a newest
    /// reading with no value, since it says why, and that <see cref="SensorState.NoValue"/> holds again
    /// once the report lapses (<see cref="SensorStateSnapshot.OnceLapsed"/>); an ok one does not replace it.
    /// A context whose reading source lacks a device or a data source reads no report.
    /// </summary>
    private async Task<SensorContext> WithReportedSensorStateAsync(
        SensorContext context, DateTime now, IReadOnlyList<ArrivedSensorStateReport>? sensorReports, CancellationToken ct)
    {
        if (context.LatestSource is not { Device: { Length: > 0 } device, DataSource: { Length: > 0 } dataSource })
            return context;
        var since = now - SensorStateReports.MaxAge;
        var newest = sensorReports is null
            ? await _deps.SensorStates.GetNewestAsync(device, dataSource, since, now, ct)
            : sensorReports.NewestOf(device, dataSource, since, now);
        return SensorStateReports.StateOf(newest) is var (reported, until)
               && (reported != SensorState.Ok || context.SensorState is null)
            ? context with
            {
                SensorState = new SensorStateSnapshot(
                    reported, Since: null, until,
                    OnceLapsed: context.SensorState is { State: SensorState.NoValue } noValue
                        ? new LapsedSensorState(noValue.State, noValue.Since)
                        : null),
            }
            : context;
    }

    private async Task<RunningTempBasal> ReadRunningTempBasalAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            return await _deps.CurrentBasal.ReadRunningAsync(now, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to read the running temp basal for alert evaluation; it will read as unknown");
            return new RunningTempBasal(null, IsUnknown: true);
        }
    }

    /// <summary>The temp basal <paramref name="t"/> runs at <paramref name="rate"/>, or null when no pump runs that rate.</summary>
    private static TempBasalSnapshot? ProjectTempBasal(TempBasal t, double rate) =>
        rate.OrUnknown(ValueLimits.InsulinUnits) is { } known
            ? new TempBasalSnapshot(
                Rate: known.ToDecimal(),
                ScheduledRate: t.ScheduledRate.OrUnknown(ValueLimits.InsulinUnits)?.ToDecimal(),
                StartedAt: t.RecordStartMills.ToUtcDateTime())
            : null;

    /// <summary>
    /// Fetches treatments within the IOB/COB lookback window ending at <paramref name="now"/>.
    /// Uses <c>ITreatmentService.GetTreatmentsByRangeAsync</c> so the read is bounded by
    /// <c>[now - 24h, now]</c> directly at the data layer — replay paths land on the correct
    /// historical window regardless of how many newer treatments the tenant has logged after
    /// <paramref name="now"/>.
    /// </summary>
    private async Task<IReadOnlyList<Treatment>> FetchRecentTreatmentsAsync(DateTime now, CancellationToken ct)
    {
        var nowMills = now.ToMills();
        var cutoffMills = nowMills - (TreatmentLookbackHours * 60L * 60L * 1000L);

        return HistoryReadWindow.Current is null
            ? await _deps.Treatments.GetTreatmentsByRangeAsync(cutoffMills, nowMills, ct)
            : await _deps.Treatments.GetDosesByRangeAsync(cutoffMills, nowMills, ct);
    }

    private sealed record LastDoses(DateTime? CarbAt, DateTime? BolusAt);

    private async Task<LastDoses> ReadLastDosesAsync(DateTime now, CancellationToken ct)
    {
        DateTime? lastCarbAt = null;
        DateTime? lastBolusAt = null;
        foreach (var t in await FetchRecentTreatmentsAsync(now, ct))
        {
            if (t.Mills <= 0) continue;
            var at = t.Mills.ToUtcDateTime();
            if (t.Carbs is > 0 && (lastCarbAt is null || at > lastCarbAt))
                lastCarbAt = at;
            if (t.Insulin is > 0 && (lastBolusAt is null || at > lastBolusAt))
                lastBolusAt = at;
        }
        return new LastDoses(lastCarbAt, lastBolusAt);
    }

    private async Task<IobCobInputs?> ReadIobCobInputsAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            return await _deps.IobCob.ReadInputsAsync(now.ToMills(), ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to read treatments for IOB and COB for alert evaluation; leaving both null");
            return null;
        }
    }

    // Both anchored at `now`, the replay tick on replay: a decay anchored at the wall clock would
    // put every bolus of a past tick beyond DIA.
    private async Task<decimal?> ComputeIobAsync(DateTime now, IobCobInputs inputs, bool live, CancellationToken ct)
    {
        try
        {
            var result = inputs.Whole(await _deps.Iob.CalculateTotalAsync(
                inputs.Boluses, inputs.TempBasals, inputs.Suspensions, now.ToMills(), live: live, ct: ct));
            _logger.LogDebug(
                "IOB compute @ {Now}: boluses={BolusCount}, tempBasals={TempBasalCount}, result.Iob={Iob}, source={Source}",
                now, inputs.Boluses.Count, inputs.TempBasals.Count, result.Iob, result.Source ?? "(none)");
            var reading = new IobCobReading(result, Cob: null, inputs)
            {
                InsulinInWindow = IobCobReader.IsInsulinInWindow(result, inputs, now.ToMills()),
            };
            return reading.HasIob ? result.Iob.OrUnknown(ValueLimits.InsulinUnits)?.ToDecimal() : null;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to compute IOB for alert evaluation; leaving null");
            return null;
        }
    }

    private async Task<decimal?> ComputeCobAsync(DateTime now, IobCobInputs inputs, bool live, CancellationToken ct)
    {
        try
        {
            var result = inputs.Whole(await _deps.Cob.CalculateTotalAsync(
                inputs.CarbIntakes, inputs.Boluses, inputs.TempBasals, inputs.Suspensions, now.ToMills(), live: live, ct: ct));
            _logger.LogDebug(
                "COB compute @ {Now}: carbIntakes={CarbCount}, result.Cob={Cob}, source={Source}",
                now, inputs.CarbIntakes.Count, result?.Cob, result?.Source ?? "(none)");
            // Zero with no carbs on record, unlike IobCobReading.HasCob: unknown would hold a rule such as
            // "low, unless carbs are on board" through every night that nobody logged food.
            return (result?.Cob).OrUnknown(ValueLimits.Grams)?.ToDecimal();
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to compute COB for alert evaluation; leaving null");
            return null;
        }
    }

    private static readonly (IReadOnlyList<PredictedGlucosePoint>, IReadOnlyDictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>>)
        NoPredictions = (Array.Empty<PredictedGlucosePoint>(), new Dictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>>());

    /// <summary>
    /// The default series the prediction service returns and every named curve it returns, each
    /// under its name with the same offsets as the default (engine-semantics.md §4).
    /// </summary>
    private async Task<(IReadOnlyList<PredictedGlucosePoint> Default, IReadOnlyDictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>> Curves)>
        FetchPredictionsAsync(DateTimeOffset? asOf, DateTime now, SensorGlucose? latest, CancellationToken ct)
    {
        // Optional dependency — registered conditionally based on PredictionOptions.
        // GetService<> returns null when unavailable (PredictionSource.None or DI not wired).
        var predictionService = _serviceProvider.GetService<IPredictionService>();
        if (predictionService is null)
            return NoPredictions;

        GlucosePredictionResponse response;
        try
        {
            response = await predictionService.GetPredictionsAsync(asOf: asOf, latest: latest, cancellationToken: ct);
        }
        catch (InvalidOperationException ex)
        {
            // Documented "no readings available" path — silent empty mirrors the leaf evaluators.
            _logger.LogWarning(ex, "Prediction service had insufficient data; returning empty predictions");
            return NoPredictions;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Prediction service failed; returning empty predictions");
            return NoPredictions;
        }

        var interval = response.IntervalMinutes > 0 ? response.IntervalMinutes : PredictionIntervalMinutes;
        // Its device's clock is wrong, so it does not say when any of its points is.
        if (response.Timestamp.UtcDateTime > DeviceClockSkew.LatestCredible(now))
            return NoPredictions;

        var startsIn = (int)(response.Timestamp.ToUnixTimeMilliseconds() / MinuteMs - now.ToMills() / MinuteMs);
        var curves = new (ForecastCurve Name, IReadOnlyList<double>? Values)[]
        {
            (ForecastCurve.Iob, response.Predictions.IobOnly),
            (ForecastCurve.Cob, response.Predictions.Cob),
            (ForecastCurve.Uam, response.Predictions.Uam),
            (ForecastCurve.Zt, response.Predictions.ZeroTemp),
        };
        if (response.Algorithm is { } algorithm && LoopHealthCalculator.IsOref(algorithm))
            curves = UntrimmedOrefCurves(curves);
        var named = new Dictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>>();
        foreach (var (name, curve) in curves)
        {
            if (IsForecast(curve) && Points(curve, startsIn, interval) is { Count: > 0 } ahead)
                named[name] = ahead;
        }
        var main = response.Predictions.Default;
        return (IsForecast(main) ? Points(main, startsIn, interval) : [], named);
    }

    /// <summary>
    /// The named oref curves, each one oref shortened carried out to the longest by
    /// <see cref="OrefCurveTails"/>, so a <c>min_of</c> or <c>max_of</c> reads them as far as any
    /// goes (engine-semantics.md §4). <c>default</c> is never touched.
    /// </summary>
    private static (ForecastCurve Name, IReadOnlyList<double>? Values)[] UntrimmedOrefCurves(
        (ForecastCurve Name, IReadOnlyList<double>? Values)[] curves)
    {
        var longest = curves.Max(c => c.Values?.Count ?? 0);
        return curves
            .Select(c => c.Values is { Count: > 0 } values
                && (c.Name == ForecastCurve.Zt ? values.Count < longest : OrefCurveTails.IsLevelTrimmed(values.Count, longest))
                    ? (c.Name, (IReadOnlyList<double>?)OrefCurveTails.HoldLast(values, longest))
                    : c)
            .ToArray();
    }

    /// <summary>
    /// Whether <paramref name="curve"/> has values and each can be glucose. One that cannot makes the curve
    /// absent, since its place is a time and the points after it cannot be told from it.
    /// </summary>
    private static bool IsForecast([NotNullWhen(true)] IReadOnlyList<double>? curve) =>
        curve is { Count: > 0 } && curve.All(v => ValueLimits.IsWithin(v, ValueLimits.GlucoseMgdl));

    /// <summary>
    /// The points of a curve whose first value is <paramref name="startsIn"/> minutes from now, negative for
    /// a forecast that started before. A point before the current minute has passed and is left out.
    /// </summary>
    private static IReadOnlyList<PredictedGlucosePoint> Points(IReadOnlyList<double> curve, int startsIn, int interval) =>
    [
        .. curve
            .Select((mgdl, i) => new PredictedGlucosePoint(startsIn + i * interval, mgdl.ToDecimal()))
            .Where(point => point.OffsetMinutes >= 0),
    ];

    /// <summary>When the newest pump status is of, and its battery level (<see cref="LastPumpLevels"/>).</summary>
    private sealed record PumpStatusFact(DateTime At, int? BatteryPercent);

    private async Task<PumpStatusFact?> ReadPumpAsync(DateTime? asOf, CancellationToken ct) =>
        await _deps.PumpSnapshots.GetLatestAsync(asOf, ct) is { } newest
            ? new PumpStatusFact(
                newest.Timestamp,
                CareLinkLevels.BatteryOf(await LastPumpLevels.FromAsync(_deps.PumpSnapshots, newest, PumpLevel.Battery, ct)))
            : null;

    /// <summary>
    /// The pump-mode spans the facts read at <paramref name="now"/>: those open at it, less the suspensions
    /// <see cref="InsulinDeliveryReader.InEffectAsync"/> drops, and live, per mode with
    /// none open, the soonest open span starting no later than <see cref="AlertReadings.Bound"/> after it, as
    /// the engine-semantics.md section 5.4 Host paragraph states. The ahead spans are a separate, bounded read,
    /// so no span beyond the bound can use up the cap of the current one or push the one sent out of its page.
    /// Read once for every pump-mode fact. A live read also learns the newest start among the spans not ended
    /// before <paramref name="now"/>, open or closed, sent or not, from a third read of that span alone.
    /// </summary>
    private async Task<PumpModeSpans> ReadPumpModeSpansAsync(DateTime now, bool isReplay, CancellationToken ct)
    {
        var current = await _deps.InsulinDelivery.InEffectAsync(
            (await _deps.StateSpans.GetStateSpansAsync(
                StateSpanCategory.PumpMode, from: now, to: now, cancellationToken: ct))
            .Where(s => s.EndTimestamp is null || s.EndTimestamp > now),
            now,
            ct);
        if (isReplay)
            return new PumpModeSpans(current, null);

        var ahead = (await _deps.StateSpans.GetStateSpansAsync(
                StateSpanCategory.PumpMode, from: now, to: AlertReadings.Bound(now), active: true, cancellationToken: ct))
            .ToList();
        var newestStored = (await _deps.StateSpans.GetStateSpansAsync(
                StateSpanCategory.PumpMode, from: now, count: 1, cancellationToken: ct))
            .ToList();
        var covered = current.Select(ModeKey).ToHashSet(StringComparer.Ordinal);
        var sent = (IReadOnlyList<StateSpan>)
        [
            .. current,
            .. StartingAhead(ahead, now)
                .Where(s => !covered.Contains(ModeKey(s)))
                .GroupBy(ModeKey, StringComparer.Ordinal)
                .Select(g => g.MinBy(s => s.StartTimestamp)!),
        ];
        var newest = newestStored.FirstOrDefault()?.StartTimestamp;
        return new PumpModeSpans(sent, new SpansRead(now, newest));
    }

    /// <summary>
    /// The overrides a device status wrote that have not ended before <paramref name="now"/>, open or with an
    /// end after their start. A fast uploader clock dates one ahead: the soonest no later than
    /// <see cref="AlertReadings.Bound"/> after <paramref name="now"/> is sent, and one further ahead is reported.
    /// An override written any other way is a plan, and stays held back until its time. Read with the copies
    /// deduplication hides, since Loop reports one override as a treatment and as a device status, and the
    /// treatment copy can be the group's primary. A device status exists only when the uploader reports the
    /// override running, so its copy being hidden does not make the override a plan.
    /// </summary>
    private async Task<IReadOnlyList<StateSpan>> DeviceStatusOverridesAsync(DateTime now, CancellationToken ct) =>
        [
            .. (await _deps.StateSpans.GetAllCopiesAsync(StateSpanCategory.Override, from: now, to: null, cancellationToken: ct))
                .Where(s => s.Metadata.IsFromDeviceStatus() && (s.EndTimestamp is null || s.EndTimestamp > s.StartTimestamp)),
        ];

    /// <summary>
    /// The name of the mode a span's state names (<see cref="PumpModeLines.ModeOf"/>), or the state as written
    /// when it names none: the key <see cref="ActivePumpModes"/> lists a span under.
    /// </summary>
    private static string? ModeKey(StateSpan span) => PumpModeLines.ModeOf(span.State)?.ToString() ?? span.State;

    private static IEnumerable<StateSpan> StartingAhead(IEnumerable<StateSpan> spans, DateTime now) =>
        spans.Where(s => s.StartTimestamp > now && s.StartTimestamp <= AlertReadings.Bound(now));

    /// <param name="Sent">The spans the facts read.</param>
    /// <param name="Read">What a live read saw of the stored spans; null for a replay read.</param>
    private sealed record PumpModeSpans(IReadOnlyList<StateSpan> Sent, SpansRead? Read);

    /// <summary>
    /// Every span <see cref="ReadPumpModeSpansAsync"/> sent, its state as the name of the mode it names
    /// (<see cref="PumpModeLines.ModeOf"/>), or as written when it names none. Spans of different modes
    /// overlap (a Suspended span runs on top of an Automatic or Manual one), so none is chosen over another; the
    /// engine reads the entry for the mode each leaf names.
    /// </summary>
    private static IReadOnlyList<PumpModeSnapshot> ActivePumpModes(IReadOnlyList<StateSpan> spans) =>
        spans
            .Where(s => s.State is { Length: > 0 })
            .Select(s => new PumpModeSnapshot(ModeKey(s)!, s.StartTimestamp))
            .OrderBy(m => m.StartedAt)
            .ThenBy(m => m.Mode, StringComparer.Ordinal)
            .ToList();

    private static StateSpan? OpenSuspension(IReadOnlyList<StateSpan> spans) =>
        spans
            .Where(s => PumpModeLines.IsSuspension(s.State))
            .MaxBy(s => s.StartTimestamp);

    /// <summary>
    /// When the profile activation in force at <paramref name="now"/> started, for a
    /// <see cref="StateSpanCategory.Profile"/> leaf. Its state matches any activation when null or
    /// <see cref="ProfileState.Active"/>, the one state a profile span carried; otherwise it names the
    /// profile.
    /// </summary>
    private async Task<DateTime?> ActiveProfileStartAsync(string? state, DateTime now, CancellationToken ct)
    {
        var nowMills = now.ToMills();
        var resolved = await _deps.ProfileActivations.GetAtAsync(nowMills, ct);
        if (resolved is null)
            return null;

        var matches = state is null
            || string.Equals(state, nameof(ProfileState.Active), StringComparison.Ordinal)
            || string.Equals(state, resolved.ProfileName, StringComparison.Ordinal);
        return matches ? resolved.Activation.StartTimestamp : null;
    }
}
