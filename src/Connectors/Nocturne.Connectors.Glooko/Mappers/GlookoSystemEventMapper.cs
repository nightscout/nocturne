using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

public class GlookoSystemEventMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly string _connectorSource;
    private readonly ILogger _logger;
    private readonly GlookoTimeMapper _timeMapper;

    public GlookoSystemEventMapper(
        string connectorSource,
        GlookoTimeMapper timeMapper,
        ILogger logger)
    {
        _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
        _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public List<SystemEvent> TransformV3ToSystemEvents(GlookoV3GraphResponse graphData)
    {
        var events = new List<SystemEvent>();

        if (graphData?.Series == null)
            return events;

        var series = graphData.Series;

        if (series.PumpAlarm != null)
            foreach (var (alarm, legacyId) in WithIds(
                ConnectorFaults.NonNullRecords(series.PumpAlarm, _logger, _connectorSource, "V3 pumpAlarm")))
            {
                var timestamp = _timeMapper.GetCorrectedGlookoTime(alarm.X);

                // Glooko populates the graph point's `name` (e.g. "Occlusion", "Low Battery") and
                // `alarmSeverity`; the older `alarmType`/`data.alarmCode`/`label` fields are absent on
                // this payload, so reading only those produced an Info "Unknown alarm" for every alarm
                // and lost occlusion/battery hazards entirely. Prefer the real fields, keep the legacy
                // ones as fallbacks, and fall back to the keyword heuristic only when severity is absent.
                var name = NameOf(alarm);
                var description = FirstText(name, alarm.Data?.AlarmDescription);
                var eventType = !string.IsNullOrWhiteSpace(alarm.AlarmSeverity)
                    ? MapAlarmSeverity(alarm.AlarmSeverity)
                    : DetermineAlarmEventType(description, alarm.Data?.AlarmCode);

                events.Add(
                    new SystemEvent
                    {
                        OriginalId = legacyId,
                        EventType = eventType,
                        Category = SystemEventCategory.Pump,
                        Code = name ?? alarm.Data?.AlarmCode,
                        Description = description ?? "Unknown alarm",
                        Mills = timestamp.ToMills(),
                        Metadata = new Dictionary<string, object>
                        {
                            { "severity", alarm.AlarmSeverity ?? "unknown" },
                            { "alarmType", alarm.AlarmType ?? "" },
                            { "label", alarm.Label ?? "" }
                        }
                    }
                );
            }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} system events from v3 data",
            _connectorSource,
            events.Count
        );

        return events;
    }

    /// <summary>
    /// Each alarm with the id it is stored under: its time in seconds, and its rank among the different alarms of that
    /// second, of which the first has no suffix. The rank follows what the alarms say and not their order, so another
    /// sync gives the same ids. An alarm sent twice counts once.
    /// </summary>
    private static IEnumerable<(GlookoV3AlarmDataPoint Alarm, string LegacyId)> WithIds(
        IEnumerable<GlookoV3AlarmDataPoint> alarms) =>
        alarms
            .GroupBy(alarm => alarm.X)
            .SelectMany(second => second
                .DistinctBy(alarm => (NameOf(alarm), alarm.AlarmSeverity, alarm.Data?.AlarmCode, alarm.Data?.AlarmDescription))
                .OrderBy(NameOf, StringComparer.Ordinal)
                .ThenBy(alarm => alarm.AlarmSeverity, StringComparer.Ordinal)
                .ThenBy(alarm => alarm.Data?.AlarmCode, StringComparer.Ordinal)
                .ThenBy(alarm => alarm.Data?.AlarmDescription, StringComparer.Ordinal)
                .Select((alarm, rank) => (
                    alarm, rank == 0 ? LegacyIds.Of("alarm", alarm.X) : LegacyIds.Of("alarm", alarm.X, rank))));

    private static string? NameOf(GlookoV3AlarmDataPoint alarm) => FirstText(alarm.Name, alarm.Label, alarm.AlarmType);

    private static string? FirstText(params string?[] texts) => texts.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    /// <summary>
    /// Maps the SSV2 <c>pumps/alarms</c> feed to <see cref="SystemEvent"/>s — the SSV2 counterpart to the
    /// v3 graph's <c>pumpAlarm</c> series. Severity comes straight from the record's <c>alarm_severity</c>
    /// (rather than the v3 path's keyword heuristic); the alarm code is its <c>value</c>. Keyed on the
    /// stable Glooko guid (raw-timestamp fallback) and skips soft-deleted records.
    /// </summary>
    public List<SystemEvent> TransformSsv2AlarmsToSystemEvents(IEnumerable<GlookoSsv2Alarm>? alarms)
    {
        var events = new List<SystemEvent>();
        if (alarms == null) return events;

        foreach (var alarm in ConnectorFaults.NonNullRecords(alarms, _logger, _connectorSource, "SSV2 alarm"))
        {
            try
            {
                if (alarm.SoftDeleted || string.IsNullOrWhiteSpace(alarm.PumpTimestamp)) continue;

                var timestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(alarm));
                var code = CodeOf(alarm);

                events.Add(new SystemEvent
                {
                    OriginalId = IdOf(alarm),
                    EventType = MapAlarmSeverity(alarm.AlarmSeverity),
                    Category = SystemEventCategory.Pump,
                    Code = code,
                    Description = code ?? "Unknown alarm",
                    Mills = timestamp.ToMills(),
                    Metadata = new Dictionary<string, object>
                    {
                        { "severity", alarm.AlarmSeverity ?? "unknown" },
                        { "alarmType", alarm.AlarmType ?? "" }
                    }
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 alarm {Guid}", _connectorSource, alarm.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} system events from SSV2 alarms", _connectorSource, events.Count);

        return events;
    }

    /// <summary>The ids of the system events whose alarms Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoSsv2Alarm> alarms) => GlookoDeletions.RowIds(alarms, IdOf);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2Alarm?> alarms) => GlookoDeletions.UnsettledFrom(alarms, RawTime);

    private DateTime RawTime(GlookoSsv2Alarm alarm) => _timeMapper.GetRawGlookoDate(alarm.PumpTimestamp ?? string.Empty, null);

    private static string? CodeOf(GlookoSsv2Alarm alarm) => alarm.Value ?? alarm.AlarmType;

    private static string IdOf(GlookoSsv2Alarm alarm) =>
        !string.IsNullOrEmpty(alarm.Guid)
            ? LegacyIds.Of("ssv2_alarm", alarm.Guid)
            : LegacyIds.Of("ssv2_alarm_raw", alarm.PumpTimestamp, CodeOf(alarm));

    private static SystemEventType MapAlarmSeverity(string? severity) =>
        (severity ?? string.Empty).ToLowerInvariant() switch
        {
            "hazard" => SystemEventType.Hazard,
            "warning" => SystemEventType.Warning,
            "info" or "information" or "informational" => SystemEventType.Info,
            _ => SystemEventType.Alarm
        };

    private static SystemEventType DetermineAlarmEventType(string? alarmType, string? alarmCode)
    {
        var type = (alarmType ?? "").ToUpperInvariant();
        var code = (alarmCode ?? "").ToUpperInvariant();

        if (
            type.Contains("OCCLUSION")
            || type.Contains("EMPTY")
            || code.Contains("OCCLUSION")
            || code.Contains("EMPTY")
        )
            return SystemEventType.Alarm;

        if (
            type.Contains("LOW")
            || type.Contains("SENSOR")
            || type.Contains("BATTERY")
            || code.Contains("LOW")
            || code.Contains("SENSOR")
        )
            return SystemEventType.Warning;

        return SystemEventType.Info;
    }
}