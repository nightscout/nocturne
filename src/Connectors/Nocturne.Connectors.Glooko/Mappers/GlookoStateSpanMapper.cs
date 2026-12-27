using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

public class GlookoStateSpanMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly string _connectorSource;
    private readonly ILogger _logger;
    private readonly GlookoTimeMapper _timeMapper;
    private readonly GlookoV2Spans _v2Spans;
    private readonly GlookoV3Spans _v3Spans;

    public GlookoStateSpanMapper(
        string connectorSource,
        GlookoTimeMapper timeMapper,
        ILogger logger)
    {
        _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
        _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _v2Spans = new GlookoV2Spans(connectorSource, timeMapper, logger);
        _v3Spans = new GlookoV3Spans(timeMapper);
    }

    public GlookoStateSpans TransformV3ToStateSpans(GlookoV3GraphResponse graphData)
    {
        var stateSpans = new GlookoStateSpans();

        if (graphData?.Series == null)
            return stateSpans;

        var series = graphData.Series;

        // Pump mode only: the zero-rate delivery is a TempBasal from GlookoTempBasalMapper.
        if (series.SuspendBasal != null)
            foreach (var (suspend, startTimestamp, endTimestamp, again) in _v3Spans.Place(
                         Readable(series.SuspendBasal, "V3 suspendBasal", stateSpans)))
            {
                var durationSeconds = suspend.Duration ?? 0;

                stateSpans.Add(
                    new StateSpan
                    {
                        OriginalId = Marked(LegacyIds.Of("suspend", suspend.X), again),
                        Category = StateSpanCategory.PumpMode,
                        State = PumpModeState.Suspended.ToString(),
                        StartTimestamp = startTimestamp,
                        EndTimestamp = endTimestamp,
                        Metadata = new Dictionary<string, object>
                        {
                            { "label", suspend.Label ?? "Suspended" },
                            { "durationSeconds", durationSeconds }
                        }
                    }
                );
            }

        // Pump mode only: the zero-rate delivery is a TempBasal from GlookoTempBasalMapper.
        if (series.LgsPlgs != null)
            foreach (var (lgsEvent, startTimestamp, endTimestamp, again) in _v3Spans.Place(
                         Readable(series.LgsPlgs, "V3 lgsPlgs", stateSpans)))
            {
                var durationSeconds = lgsEvent.Duration ?? 0;

                var stateValue = lgsEvent.EventType?.ToUpperInvariant() switch
                {
                    "LGS" => PumpModeState.Limited.ToString(),
                    "PLGS" => PumpModeState.Limited.ToString(),
                    "SUSPEND" => PumpModeState.Suspended.ToString(),
                    _ => PumpModeState.Limited.ToString()
                };

                stateSpans.Add(
                    new StateSpan
                    {
                        OriginalId = Marked(LegacyIds.Of("lgsplgs", lgsEvent.X), again),
                        Category = StateSpanCategory.PumpMode,
                        State = stateValue,
                        StartTimestamp = startTimestamp,
                        EndTimestamp = endTimestamp,
                        Metadata = new Dictionary<string, object>
                        {
                            { "label", lgsEvent.Label ?? lgsEvent.EventType ?? "LGS/PLGS" },
                            { "eventType", lgsEvent.EventType ?? "unknown" },
                            { "durationSeconds", durationSeconds }
                        }
                    }
                );
            }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} state spans from v3 data",
            _connectorSource,
            stateSpans.Count
        );

        return stateSpans;
    }

    /// <summary>
    ///     The v3 <c>profileChange</c> series as the profile the pump ran from each change until the next.
    /// </summary>
    public List<ProfileActivation> TransformV3ToProfileActivations(GlookoV3GraphResponse graphData)
    {
        var activations = new List<ProfileActivation>();
        if (graphData?.Series?.ProfileChange == null)
            return activations;

        var profileChanges = ConnectorFaults
            .NonNullRecords(graphData.Series.ProfileChange, _logger, _connectorSource, "V3 profileChange")
            .OrderBy(p => p.X)
            .ToList();
        for (var i = 0; i < profileChanges.Count; i++)
        {
            var change = profileChanges[i];
            activations.Add(new ProfileActivation
            {
                SyncIdentifier = LegacyIds.Of("profile", change.X),
                StartTimestamp = _timeMapper.GetCorrectedGlookoTime(change.X),
                EndTimestamp = i < profileChanges.Count - 1
                    ? _timeMapper.GetCorrectedGlookoTime(profileChanges[i + 1].X)
                    : null,
                Phase = ProfileActivationPhase.Effective,
                Origin = ProfileActivationOrigin.Connector,
                BaseProfileName = change.ProfileName ?? change.Label ?? "Unknown",
            });
        }

        return activations;
    }

    public GlookoStateSpans TransformV3PumpModeToStateSpans(GlookoV3GraphResponse graphData)
    {
        var stateSpans = new GlookoStateSpans();

        if (graphData?.Series == null)
            return stateSpans;

        var series = graphData.Series;

        // PumpMode mappings
        MapPumpModeSeries(stateSpans, series.PumpCamapsAutomaticMode, "camaps_automatic", PumpModeState.Automatic);
        MapPumpModeSeries(stateSpans, series.PumpCamapsManualMode, "camaps_manual", PumpModeState.Manual);
        MapPumpModeSeries(stateSpans, series.PumpCamapsBoostMode, "camaps_boost", PumpModeState.Boost);
        MapPumpModeSeries(stateSpans, series.PumpCamapsEaseOffMode, "camaps_easeoff", PumpModeState.EaseOff);
        MapPumpModeSeries(stateSpans, series.PumpCamapsLibertyMode, "camaps_liberty", PumpModeState.Liberty);
        MapPumpModeSeries(stateSpans, series.PumpCamapsPumpDeliverySuspendedMode, "camaps_suspended", PumpModeState.Suspended);
        MapPumpModeSeries(stateSpans, series.PumpControliqAutomaticMode, "controliq_automatic", PumpModeState.Automatic);
        MapPumpModeSeries(stateSpans, series.PumpControliqManualMode, "controliq_manual", PumpModeState.Manual);
        MapPumpModeSeries(stateSpans, series.PumpControliqSleepMode, "controliq_sleep", PumpModeState.Sleep);
        MapPumpModeSeries(stateSpans, series.PumpControliqExerciseMode, "controliq_exercise", PumpModeState.Exercise);
        MapPumpModeSeries(stateSpans, series.PumpOp5AutomaticMode, "op5_automatic", PumpModeState.Automatic);
        MapPumpModeSeries(stateSpans, series.PumpOp5ManualMode, "op5_manual", PumpModeState.Manual);
        MapPumpModeSeries(stateSpans, series.PumpOp5LimitedMode, "op5_limited", PumpModeState.Limited);
        MapPumpModeSeries(stateSpans, series.PumpOp5HypoprotectMode, "op5_hypoprotect", PumpModeState.Limited);
        MapPumpModeSeries(stateSpans, series.PumpBasaliqAutomaticMode, "basaliq_automatic", PumpModeState.Automatic);
        MapPumpModeSeries(stateSpans, series.PumpBasaliqManualMode, "basaliq_manual", PumpModeState.Manual);
        MapPumpModeSeries(stateSpans, series.PumpGenericAutomaticMode, "generic_automatic", PumpModeState.Automatic);
        MapPumpModeSeries(stateSpans, series.PumpGenericManualMode, "generic_manual", PumpModeState.Manual);

        // PumpConnectivity mappings
        MapPumpConnectivitySeries(stateSpans, series.PumpCamapsNoPumpConnectivityMode, "camaps_no_pump", PumpConnectivityState.Disconnected);
        MapPumpConnectivitySeries(stateSpans, series.PumpCamapsBluetoothTurnedOffMode, "camaps_bt_off", PumpConnectivityState.BluetoothOff);

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} pump mode/connectivity state spans from v3 data",
            _connectorSource,
            stateSpans.Count
        );

        return stateSpans;
    }

    private void MapPumpModeSeries(
        GlookoStateSpans stateSpans,
        GlookoV3PumpModeDataPoint[]? dataPoints,
        string glookoType,
        PumpModeState state)
    {
        if (dataPoints == null)
            return;

        foreach (var (point, startTimestamp, endTimestamp, again) in PlaceEvents(dataPoints, glookoType, stateSpans))
        {
            var durationSeconds = point.Duration ?? 0;

            stateSpans.Add(
                new StateSpan
                {
                    OriginalId = Marked(LegacyIds.Of("pumpmode", glookoType, point.X), again),
                    Category = StateSpanCategory.PumpMode,
                    State = state.ToString(),
                    StartTimestamp = startTimestamp,
                    EndTimestamp = endTimestamp,
                    Metadata = new Dictionary<string, object>
                    {
                        { "label", point.Type ?? glookoType },
                        { "glookoType", glookoType },
                        { "durationSeconds", durationSeconds }
                    }
                }
            );
        }
    }

    private void MapPumpConnectivitySeries(
        GlookoStateSpans stateSpans,
        GlookoV3PumpModeDataPoint[]? dataPoints,
        string glookoType,
        PumpConnectivityState state)
    {
        if (dataPoints == null)
            return;

        foreach (var (point, startTimestamp, end, again) in PlaceEvents(dataPoints, glookoType, stateSpans))
        {
            var durationSeconds = point.Duration ?? 0;
            // Assumed: a length of 0 is a lost connection that was over at once. No sample shows what Glooko means
            // by it, and left open it would count as lost for ever. With no length the end is not known.
            var endTimestamp = point.Duration is 0 ? startTimestamp : end;

            stateSpans.Add(
                new StateSpan
                {
                    OriginalId = Marked(LegacyIds.Of("pumpconn", glookoType, point.X), again),
                    Category = StateSpanCategory.PumpConnectivity,
                    State = state.ToString(),
                    StartTimestamp = startTimestamp,
                    EndTimestamp = endTimestamp,
                    Metadata = new Dictionary<string, object>
                    {
                        { "label", point.Type ?? glookoType },
                        { "glookoType", glookoType },
                        { "durationSeconds", durationSeconds }
                    }
                }
            );
        }
    }

    private IEnumerable<GlookoV3Span<GlookoV3PumpModeDataPoint>> PlaceEvents(
        GlookoV3PumpModeDataPoint[] dataPoints, string glookoType, GlookoStateSpans stateSpans) =>
        _v3Spans.Place([.. Readable(dataPoints, $"V3 {glookoType}", stateSpans).Where(point => !point.Interpolated)]);

    private IReadOnlyList<T> Readable<T>(T?[] records, string recordType, GlookoStateSpans stateSpans) where T : class
    {
        var readable = ConnectorFaults.NonNullRecords(records, _logger, _connectorSource, recordType);
        stateSpans.SkippedRecords += records.Length - readable.Count;
        return readable;
    }

    private static string Marked(string id, bool again) => again ? id + GlookoTempBasalId.Again : id;

    private static string V2SuspendId(DateTime raw) => LegacyIds.Of("v2_suspend", raw.Ticks);

    /// <summary>The original ids of the suspensions Glooko sent as deleted.</summary>
    public IReadOnlySet<string> DeletedV2StateSpans(GlookoBatchData batchData) =>
        _v2Spans.Read(batchData.SuspendBasals, "V2 suspend basal").Deleted.Select(V2SuspendId).ToHashSet();

    public GlookoStateSpans TransformV2ToStateSpans(GlookoBatchData batchData)
    {
        var stateSpans = new GlookoStateSpans();

        if (batchData == null)
            return stateSpans;

        // Pump mode only: the zero-rate delivery is a TempBasal from GlookoTempBasalMapper.
        var feed = _v2Spans.Read(batchData.SuspendBasals, "V2 suspend basal");
        stateSpans.SkippedRecords = feed.Skipped;
        foreach (var span in feed.Spans)
            stateSpans.Add(
                new StateSpan
                {
                    OriginalId = Marked(V2SuspendId(span.Raw), span.Again),
                    Category = StateSpanCategory.PumpMode,
                    State = PumpModeState.Suspended.ToString(),
                    StartTimestamp = span.Start,
                    EndTimestamp = span.End,
                    Metadata = new Dictionary<string, object>
                    {
                        { "suspendReason", span.Record.SuspendReason ?? "unknown" },
                        { "durationSeconds", span.Record.Duration ?? 0 }
                    }
                }
            );

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} state spans from v2 data (Suspends={SuspendCount})",
            _connectorSource,
            stateSpans.Count,
            batchData.SuspendBasals?.Length ?? 0
        );

        return stateSpans;
    }
}
