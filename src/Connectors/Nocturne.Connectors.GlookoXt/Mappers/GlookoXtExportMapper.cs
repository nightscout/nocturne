using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.GlookoXt.Mappers;

/// <summary>
///     Turns export rows into what the record stream cannot carry: pump modes, Boost and Ease-off, safety alerts,
///     consumable changes and the profile the pump settings describe. Rows have no server id, so every key is built
///     from the row's minute, its event and its duration: two mode changes in one minute differ by duration.
/// </summary>
public class GlookoXtExportMapper(ILogger logger, TimeProvider timeProvider)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoXtConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    private const string ModePrefix = "pumpMode - ";
    private const string OverridePrefix = "pumpSettingsOverride - ";
    private const string SafetyAlertPrefix = "Alerte de sécurité - ";

    /// <summary>
    ///     Doses, readings and the occlusion alarm arrive through the record stream with exact
    ///     seconds and a server id; the export repeats them at minute precision. Skipped here so
    ///     they are not stored twice.
    /// </summary>
    private static readonly HashSet<string> CarriedByRecords = new(StringComparer.OrdinalIgnoreCase) { "AlarmOcclusion" };

    /// <summary>Rows that describe nothing the tenant keeps: daily totals and the settings markers themselves.</summary>
    private static readonly string[] IgnoredEventPrefixes = ["info - ", "cgm settings", "pump settings"];

    /// <summary>
    ///     Maps every row of every export in one pass into <paramref name="batch"/>, so a row two of them hold lands
    ///     once. A pump mode that starts before <paramref name="from"/> is left out: one that cuts it
    ///     (<see cref="WithoutTimeOf"/>) can lie before the rows read.
    /// </summary>
    public void Map(IEnumerable<GlookoXtExport> exports, DateTime from, GlucoseUnit? unit, GlookoXtMappedBatch batch)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var modes = new List<StateSpan>();
        var overrides = new List<StateSpan>();

        foreach (var row in exports.SelectMany(e => e.Rows))
        {
            if (row.SettingsJson is not null && MapSettings(row, batch, now, seen))
                continue;

            if (string.IsNullOrWhiteSpace(row.Event)) continue;
            var ev = row.Event.Trim();

            if (IgnoredEventPrefixes.Any(p => ev.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            if (CarriedByRecords.Contains(ev)) continue;

            if (ev.StartsWith(ModePrefix, StringComparison.OrdinalIgnoreCase))
            {
                AddSpan(modes, seen, row, "mode", ev[ModePrefix.Length..], ModeState(ev[ModePrefix.Length..]), now);
                continue;
            }

            if (ev.StartsWith(OverridePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var label = ev[OverridePrefix.Length..];
                if (OverrideState(label) is { } state)
                    AddSpan(overrides, seen, row, "override", label, state, now);
                else
                    _logger.LogWarning("Glooko XT reported an override that is not known: {Override}", label);
                continue;
            }

            if (ev.StartsWith(SafetyAlertPrefix, StringComparison.OrdinalIgnoreCase))
            {
                AddSafetyAlert(batch, seen, row, ev[SafetyAlertPrefix.Length..], unit, now);
                continue;
            }

            switch (ev)
            {
                case "ReservoirChange":
                    AddDeviceEvent(batch, seen, row, DeviceEventType.ReservoirChange, now);
                    break;
                case "SiteSetChange":
                    AddDeviceEvent(batch, seen, row, DeviceEventType.SiteChange, now);
                    break;
                default:
                    if (ev.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase))
                        AddPumpAlarm(batch, seen, row, ev, now);
                    else
                        _logger.LogDebug("Glooko XT export event {Event} is not mapped", ev);
                    break;
            }
        }

        // The loop reports that it runs also while Boost or Ease-off adjusts it, and a pump is in one mode at a time.
        // Any other mode says that the loop does not run, so there is nothing to adjust.
        var running = modes.ToLookup(mode => mode.State == nameof(PumpModeState.Automatic));
        batch.StateSpans.AddRange(running[true].SelectMany(mode => WithoutTimeOf(mode, overrides))
            .Concat(overrides.SelectMany(adjusted => WithoutTimeOf(adjusted, running[false])))
            .Concat(running[false])
            .Where(span => span.StartTimestamp >= from));
    }

    /// <summary>
    ///     What is left of <paramref name="mode"/> outside <paramref name="others"/>. The piece at its start keeps the
    ///     key of the row, and each later one adds its own start.
    /// </summary>
    private static IEnumerable<StateSpan> WithoutTimeOf(StateSpan mode, IEnumerable<StateSpan> others)
    {
        var start = mode.StartTimestamp;
        foreach (var cut in others.OrderBy(o => o.StartTimestamp))
        {
            if (cut.StartTimestamp >= (mode.EndTimestamp ?? DateTime.MaxValue) || cut.EndTimestamp <= start)
                continue;
            if (cut.StartTimestamp > start)
                yield return PieceOf(mode, start, cut.StartTimestamp);
            if (cut.EndTimestamp is not { } end)
                yield break;
            start = end;
        }

        if (mode.EndTimestamp is null || start < mode.EndTimestamp)
            yield return PieceOf(mode, start, mode.EndTimestamp);
    }

    private static StateSpan PieceOf(StateSpan mode, DateTime start, DateTime? end) => new()
    {
        OriginalId = start == mode.StartTimestamp
            ? mode.OriginalId
            : string.Create(CultureInfo.InvariantCulture, $"{mode.OriginalId}_{new DateTimeOffset(start).ToUnixTimeSeconds()}"),
        Category = mode.Category,
        State = mode.State,
        StartTimestamp = start,
        EndTimestamp = end,
        Source = mode.Source,
        CreatedAt = mode.CreatedAt,
        Metadata = mode.Metadata,
    };

    /// <summary>
    ///     CamAPS names its states in the export; the loop running is automatic, the loop trying to
    ///     resume (no sensor, no pump contact) is limited, and anything that says manual, open or
    ///     stopped is the pump on its own. A name not seen before is limited rather than dropped:
    ///     the span still says the loop was not fully in charge, and the label keeps the raw word.
    /// </summary>
    public static PumpModeState ModeState(string label)
    {
        var l = label.Trim().ToLowerInvariant();
        if (l.Contains("closed")) return PumpModeState.Automatic;
        if (l.Contains("attempt")) return PumpModeState.Limited;
        if (l.Contains("manual") || l.Contains("open") || l.Contains("standalone")) return PumpModeState.Manual;
        if (l.Contains("suspend") || l.Contains("stop")) return PumpModeState.Suspended;
        if (l == "off") return PumpModeState.Off;
        return PumpModeState.Limited;
    }

    /// <summary>
    ///     The pump mode of a CamAPS override, or null for one that is not known. Glooko reports the same two as
    ///     modes, so both connectors store them the same way.
    /// </summary>
    public static PumpModeState? OverrideState(string label) =>
        new string([.. label.Where(char.IsLetter)]).ToLowerInvariant() switch
        {
            "boost" => PumpModeState.Boost,
            "easeoff" => PumpModeState.EaseOff,
            _ => null,
        };

    private static void AddSpan(List<StateSpan> spans, HashSet<string> seen, GlookoXtExportRow row, string facet, string label, PumpModeState state, DateTime now)
    {
        var key = Key(row, facet, label);
        if (!seen.Add(key)) return;

        spans.Add(new StateSpan
        {
            OriginalId = key,
            Category = StateSpanCategory.PumpMode,
            State = state.ToString(),
            StartTimestamp = row.TimestampUtc,
            EndTimestamp = row.DurationMs is > 0 ? row.TimestampUtc.AddMilliseconds(row.DurationMs.Value) : null,
            Source = DataSources.GlookoXtConnector,
            CreatedAt = now,
            Metadata = new Dictionary<string, object>
            {
                ["label"] = label,
                ["durationSeconds"] = (row.DurationMs ?? 0) / 1000,
                ["device"] = row.PumpDevice ?? string.Empty,
            },
        });
    }

    /// <summary>
    ///     "Hypoglycémie : 69.06 mg/dl" - the app's language names the kind, the number is the
    ///     reading. Kind is told apart by the word's stem so the French and English exports read
    ///     the same; the reading is kept in the unit the export names.
    /// </summary>
    private void AddSafetyAlert(GlookoXtMappedBatch batch, HashSet<string> seen, GlookoXtExportRow row, string detail, GlucoseUnit? unitOfAccount, DateTime now)
    {
        var key = Key(row, "alert", detail);
        if (!seen.Add(key)) return;

        var lower = detail.ToLowerInvariant();
        var isLow = lower.Contains("hypo");
        var isHigh = lower.Contains("hyper");
        var code = isLow ? "safety_low" : isHigh ? "safety_high" : "safety_alert";

        var metadata = new Dictionary<string, object> { ["label"] = detail };
        var colon = detail.IndexOf(':');
        if (colon >= 0)
        {
            var number = new string(detail[(colon + 1)..].TrimStart().TakeWhile(c => char.IsDigit(c) || c is '.' or ',').ToArray()).Replace(',', '.');
            if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                var unit = lower.Contains("mmol") ? GlucoseUnit.Mmol : lower.Contains("mg") ? GlucoseUnit.MgDl : unitOfAccount;
                if (unit is { } known)
                    metadata["mgdl"] = GlookoXtGlucoseUnits.ToMgdl(value, known);
            }
        }

        batch.SystemEvents.Add(new SystemEvent
        {
            OriginalId = key,
            EventType = isLow ? SystemEventType.Hazard : SystemEventType.Warning,
            Category = SystemEventCategory.Cgm,
            Code = code,
            Description = detail,
            Mills = new DateTimeOffset(row.TimestampUtc).ToUnixTimeMilliseconds(),
            Source = DataSources.GlookoXtConnector,
            Metadata = metadata,
            CreatedAt = now,
        });
    }

    /// <summary>
    ///     Glooko XT reduces every pump alarm it does not classify to the word <c>AlarmOther</c>:
    ///     the export carries no text, code or value beside it, and no other call returns the
    ///     device's alarm log. Kept as information rather than a warning, since nothing says what
    ///     the pump wanted, with a description that says so.
    /// </summary>
    private static void AddPumpAlarm(GlookoXtMappedBatch batch, HashSet<string> seen, GlookoXtExportRow row, string ev, DateTime now)
    {
        var key = Key(row, "alarm", ev);
        if (!seen.Add(key)) return;

        var unclassified = ev.Equals("AlarmOther", StringComparison.OrdinalIgnoreCase);
        batch.SystemEvents.Add(new SystemEvent
        {
            OriginalId = key,
            EventType = unclassified ? SystemEventType.Info : SystemEventType.Warning,
            Category = SystemEventCategory.Pump,
            Code = ev,
            Description = unclassified
                ? "Pump alarm (type not reported by Glooko XT)"
                : GlookoXtRecordMapper.AlarmDescription(ev),
            Mills = new DateTimeOffset(row.TimestampUtc).ToUnixTimeMilliseconds(),
            Source = DataSources.GlookoXtConnector,
            Metadata = new Dictionary<string, object> { ["device"] = row.PumpDevice ?? string.Empty },
            CreatedAt = now,
        });
    }

    private static void AddDeviceEvent(GlookoXtMappedBatch batch, HashSet<string> seen, GlookoXtExportRow row, DeviceEventType type, DateTime now)
    {
        var key = Key(row, "device", type.ToString());
        if (!seen.Add(key)) return;

        batch.DeviceEvents.Add(new Nocturne.Core.Models.V4.DeviceEvent
        {
            Timestamp = row.TimestampUtc,
            LegacyId = key,
            SyncIdentifier = key,
            Device = row.PumpDevice ?? DataSources.GlookoXtConnector,
            DataSource = DataSources.GlookoXtConnector,
            EventType = type,
            CreatedAt = now,
            ModifiedAt = now,
        });
    }

    /// <summary>
    ///     The settings snapshot as a profile: one store entry per schedule id, the active schedule
    ///     as default, the pump's target band on every entry, and insulin action time as DIA.
    ///     Glucose values are in the unit the snapshot names.
    /// </summary>
    private bool MapSettings(GlookoXtExportRow row, GlookoXtMappedBatch batch, DateTime now, HashSet<string> seen)
    {
        var settings = GlookoXtPumpSettings.TryParse(row.SettingsJson);
        if (settings is null) return false;

        var timestamp = settings.Time ?? row.TimestampUtc;
        var mills = new DateTimeOffset(timestamp).ToUnixTimeMilliseconds();
        var id = LegacyIds.Of("settings", mills.ToString(CultureInfo.InvariantCulture));
        if (!seen.Add(id)) return true;

        if (GlookoXtGlucoseUnits.Parse(settings.BgUnit) is not { } unit)
        {
            _logger.LogWarning("The Glooko XT pump settings of {Time:O} name no glucose unit; leaving them out", timestamp);
            return true;
        }

        var dia = settings.IobDurationSeconds is > 0 ? settings.IobDurationSeconds.Value / 3600.0 : 3.0;

        var store = new Dictionary<string, ProfileData>();
        ProfileData Data(string name)
        {
            if (!store.TryGetValue(name, out var d))
                store[name] = d = new ProfileData { Dia = dia, Units = "mg/dL", Timezone = null };
            return d;
        }

        foreach (var (name, segs) in settings.BasalSchedules)
            Data(name).Basal = segs.Select(s => TimeValue(s.StartMs, s.Value)).ToList();
        foreach (var (name, segs) in settings.CarbRatios)
            Data(name).CarbRatio = segs.Select(s => TimeValue(s.StartMs, s.Value)).ToList();
        foreach (var (name, segs) in settings.InsulinSensitivities)
            Data(name).Sens = segs.Select(s => TimeValue(s.StartMs, GlookoXtGlucoseUnits.ToMgdl(s.Value, unit))).ToList();
        foreach (var (name, segs) in settings.GlucoseTargets)
        {
            var d = Data(name);
            d.TargetLow = segs.Select(s => TimeValue(s.StartMs, GlookoXtGlucoseUnits.ToMgdl(s.Value, unit))).ToList();
            d.TargetHigh = segs.Select(s => TimeValue(s.StartMs, GlookoXtGlucoseUnits.ToMgdl(s.Value, unit))).ToList();
        }

        if (store.Count == 0)
        {
            _logger.LogDebug("Glooko XT settings snapshot at {Time:O} carried no schedules", timestamp);
            return true;
        }

        // The pump's own low/high band outranks a single-value target: it is what the loop steers within.
        if (settings.GlucoseTargetLow is { } low && settings.GlucoseTargetHigh is { } high)
        {
            foreach (var d in store.Values)
            {
                d.TargetLow = [TimeValue(0, GlookoXtGlucoseUnits.ToMgdl(low, unit))];
                d.TargetHigh = [TimeValue(0, GlookoXtGlucoseUnits.ToMgdl(high, unit))];
            }
        }

        var defaultProfile = settings.ActiveSchedule is { } active && store.ContainsKey(active) ? active : store.Keys.First();

        batch.Profiles.Add(new Profile
        {
            Id = id,
            DefaultProfile = defaultProfile,
            StartDate = timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            Mills = mills,
            CreatedAt = timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            Units = "mg/dL",
            EnteredBy = settings.Model ?? "Glooko XT",
            IsExternallyManaged = true,
            Store = store,
        });
        return true;
    }

    private static TimeValue TimeValue(int startMs, double value)
    {
        var seconds = Math.Clamp(startMs / 1000, 0, 86399);
        return new TimeValue
        {
            Time = $"{seconds / 3600:D2}:{seconds % 3600 / 60:D2}",
            Value = value,
            TimeAsSeconds = seconds,
        };
    }

    public static string Key(GlookoXtExportRow row, string facet, string label)
    {
        var seconds = new DateTimeOffset(row.TimestampUtc).ToUnixTimeSeconds();
        var slug = new string(label.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        return LegacyIds.Of("export", facet, seconds.ToString(CultureInfo.InvariantCulture),
            (row.DurationMs ?? 0).ToString(CultureInfo.InvariantCulture), slug);
    }
}
