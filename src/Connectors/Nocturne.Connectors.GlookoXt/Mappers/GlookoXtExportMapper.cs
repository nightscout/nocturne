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
///     from the row's minute and its event.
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
    ///     once. Only what starts from <paramref name="from"/> to before <paramref name="to"/> is mapped. A mode is
    ///     stored whole, with each piece that others leave of it, by the window it starts in, so the exports must
    ///     reach to <see cref="LatestModeEnd"/>.
    /// </summary>
    public void Map(IEnumerable<GlookoXtExport> exports, DateTime from, DateTime to, GlucoseUnit? unit, GlookoXtMappedBatch batch)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var modes = new List<StateSpan>();
        var overrides = new List<StateSpan>();

        foreach (var row in exports.SelectMany(e => e.Rows))
        {
            var inWindow = row.TimestampUtc >= from && row.TimestampUtc < to;
            if (row.SettingsJson is not null && !inWindow)
                continue;
            if (row.SettingsJson is not null && MapSettings(row, batch, now, seen))
                continue;

            if (string.IsNullOrWhiteSpace(row.Event)) continue;
            var ev = row.Event.Trim();

            if (IgnoredEventPrefixes.Any(p => ev.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            if (CarriedByRecords.Contains(ev)) continue;

            if (ev.StartsWith(ModePrefix, StringComparison.OrdinalIgnoreCase))
            {
                AddSpan(modes, row, "mode", ev[ModePrefix.Length..], ModeState(ev[ModePrefix.Length..]), now);
                continue;
            }

            if (ev.StartsWith(OverridePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var label = ev[OverridePrefix.Length..];
                if (OverrideState(label) is { } state)
                    AddSpan(overrides, row, "override", label, state, now);
                else
                    _logger.LogWarning("Glooko XT reported an override that is not known: {Override}", label);
                continue;
            }

            if (ev.StartsWith(SafetyAlertPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (inWindow)
                    AddSafetyAlert(batch, seen, row, ev[SafetyAlertPrefix.Length..], unit, now);
                continue;
            }

            if (!inWindow)
                continue;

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
        var pieces = running[true].Where(StartsInWindow).SelectMany(mode => WithoutTimeOf(mode, overrides))
            .Concat(overrides.Where(StartsInWindow).SelectMany(adjusted => WithoutTimeOf(adjusted, running[false])))
            .Concat(running[false].Where(StartsInWindow))
            .ToLookup(span => span.EndTimestamp > span.StartTimestamp);
        batch.StateSpans.AddRange(pieces[true]);
        batch.CoveredModes.AddRange(pieces[false]);

        bool StartsInWindow(StateSpan mode) => mode.StartTimestamp >= from && mode.StartTimestamp < to;
    }

    /// <summary>When the last mode ends that starts from <paramref name="from"/> to before <paramref name="to"/>.</summary>
    public static DateTime? LatestModeEnd(GlookoXtExport export, DateTime from, DateTime to) => export.Rows
        .Where(row => row.TimestampUtc >= from && row.TimestampUtc < to && row.DurationMs > 0
                      && (row.Event?.StartsWith(ModePrefix, StringComparison.OrdinalIgnoreCase) == true
                          || row.Event?.StartsWith(OverridePrefix, StringComparison.OrdinalIgnoreCase) == true))
        .Max(row => (DateTime?)row.TimestampUtc.AddMilliseconds(row.DurationMs!.Value));

    /// <summary>
    ///     What is left of <paramref name="mode"/> outside <paramref name="others"/>. The pieces are numbered, and
    ///     the first has the key of the row, so what arrives later moves the stored pieces. Each number that a shorter
    ///     cut can have used gets a piece with no length.
    /// </summary>
    private static IEnumerable<StateSpan> WithoutTimeOf(StateSpan mode, IEnumerable<StateSpan> others)
    {
        var number = 0;
        var mostPieces = 1;
        var start = mode.StartTimestamp;
        foreach (var cut in others.OrderBy(o => o.StartTimestamp))
        {
            if (cut.StartTimestamp >= mode.EndTimestamp || cut.EndTimestamp <= start)
                continue;
            mostPieces++;
            if (cut.StartTimestamp > start)
                yield return Piece(start, cut.StartTimestamp);
            start = cut.EndTimestamp!.Value;
        }

        if (start < mode.EndTimestamp)
            yield return Piece(start, mode.EndTimestamp.Value);
        while (number < mostPieces)
            yield return Piece(mode.StartTimestamp, mode.StartTimestamp);

        StateSpan Piece(DateTime from, DateTime to) => new()
        {
            OriginalId = ++number == 1
                ? mode.OriginalId
                : string.Create(CultureInfo.InvariantCulture, $"{mode.OriginalId}_{number}"),
            Category = mode.Category,
            State = mode.State,
            StartTimestamp = from,
            EndTimestamp = to,
            Source = mode.Source,
            CreatedAt = mode.CreatedAt,
            Metadata = mode.Metadata,
        };
    }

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

    /// <remarks>
    ///     A row with no length says nothing about how long the mode ran, and one in the hour that the clock repeats
    ///     does not say in which pass, so both leave the time empty.
    /// </remarks>
    private static void AddSpan(List<StateSpan> spans, GlookoXtExportRow row, string facet, string label, PumpModeState state, DateTime now)
    {
        if (row.DurationMs is not > 0 || row.TimeIsAmbiguous) return;

        // The key leaves the length out, which can grow while the mode runs. Of two rows with one name in one
        // minute, as a pump reports a retry, the longer one covers the other.
        var key = Key(row, facet, label);
        var twin = spans.Find(span => span.OriginalId == key);
        if (twin is not null)
        {
            if (twin.EndTimestamp < row.TimestampUtc.AddMilliseconds(row.DurationMs.Value))
                spans.Remove(twin);
            else
                return;
        }

        spans.Add(new StateSpan
        {
            OriginalId = key,
            Category = StateSpanCategory.PumpMode,
            State = state.ToString(),
            StartTimestamp = row.TimestampUtc,
            EndTimestamp = row.TimestampUtc.AddMilliseconds(row.DurationMs.Value),
            Source = DataSources.GlookoXtConnector,
            CreatedAt = now,
            Metadata = new Dictionary<string, object>
            {
                ["label"] = label,
                ["durationSeconds"] = row.DurationMs.Value / 1000,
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
    ///     as default, and insulin action time as DIA. The low and high limits of the snapshot are the range that reports
    ///     count as in range, not what the loop steers to, so they are no target.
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

        var dia = settings.IobDurationSeconds is > 0 ? settings.IobDurationSeconds.Value / 3600.0 : (double?)null;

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
        return LegacyIds.Of("export", facet, seconds.ToString(CultureInfo.InvariantCulture), slug);
    }
}
