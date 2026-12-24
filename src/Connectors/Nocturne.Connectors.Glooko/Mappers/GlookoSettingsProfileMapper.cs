using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Maps the SSV2 <c>pumps/settings</c> feed to a Nocturne <see cref="Profile"/>. The SSV2-native
///     counterpart to <see cref="GlookoProfileMapper"/> (which maps the v3 <c>devices_and_settings</c>
///     response), producing the same Profile/ProfileData/TimeValue shapes so the Profile publish
///     works unchanged. One Profile is produced from the most-current settings snapshot.
///     <para>
///     Unit conventions (see <see cref="GlookoSsv2PumpSettings"/>): segment <c>start</c>/<c>end</c> are
///     seconds-of-day; basal <c>rate</c> is U/hr; carb ratio is g/U; ISF and target-BG are mg/dL × 100
///     (divided by 100 here); <c>active_insulin_time</c> is DIA in seconds (divided by 3600 here).
///     </para>
/// </summary>
public class GlookoSettingsProfileMapper
{
    /// <summary>Glucose values in the SSV2 settings feed are encoded as mg/dL × 100.</summary>
    private const double GlucoseScale = 100.0;

    private readonly string _connectorSource;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    public GlookoSettingsProfileMapper(string connectorSource, ILogger logger, TimeProvider clock)
    {
        _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    ///     Transforms a list of SSV2 pump-settings records into a single Nocturne Profile built from the
    ///     most-current snapshot. Soft-deleted records are skipped. Returns null when there is nothing
    ///     mappable (no records, or no basal/bolus programs).
    /// </summary>
    /// <param name="records">The pump-settings snapshots the sync fetched.</param>
    /// <param name="bareKeyOwner">The guid of the pump whose documents keep the bare id (<see cref="GlookoProfileIds"/>).</param>
    public Profile? TransformSettingsToProfile(IReadOnlyList<GlookoSsv2PumpSettings> records, string? bareKeyOwner = null)
    {
        var current = SelectCurrent(records);
        if (current == null)
            return null;

        var profile = MapSettingsToProfile(current, bareKeyOwner);
        if (profile != null)
            _logger.LogInformation(
                "[{ConnectorSource}] Transformed pump settings {Guid} into profile with {Count} program(s)",
                _connectorSource, current.Guid, profile.Store.Count);

        return profile;
    }

    /// <summary>The pump of the snapshot <see cref="TransformSettingsToProfile"/> maps, which owns the bare profile ids of a tenant that has none recorded. Null when nothing maps.</summary>
    public string? MappedPump(IReadOnlyList<GlookoSsv2PumpSettings>? records) =>
        records is not null && TransformSettingsToProfile(records) is not null ? SelectCurrent(records)?.PumpGuid : null;

    /// <summary>
    ///     Picks the snapshot to map: skips soft-deleted records, prefers the one carrying a current
    ///     (<c>is_current</c>/<c>current</c>) program, and breaks ties (or falls back) on the latest
    ///     <c>pump_timestamp</c>.
    /// </summary>
    private static GlookoSsv2PumpSettings? SelectCurrent(IReadOnlyList<GlookoSsv2PumpSettings>? records)
    {
        if (records == null || records.Count == 0)
            return null;

        return records
            .Where(r => r is { SoftDeleted: false })
            .OrderByDescending(HasCurrentProgram)
            .ThenByDescending(r => ParseTimestamp(r.PumpTimestamp) ?? DateTime.MinValue)
            .FirstOrDefault();
    }

    private static bool HasCurrentProgram(GlookoSsv2PumpSettings settings) =>
        (settings.BasalSettings?.Any(b => b.IsCurrent) ?? false)
        || (settings.BolusSettings?.Any(b => b.Current) ?? false);

    private static DateTime? ParseTimestamp(string? timestamp) =>
        DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private Profile? MapSettingsToProfile(GlookoSsv2PumpSettings settings, string? bareKeyOwner)
    {
        var store = new Dictionary<string, ProfileData>();
        double? dia = settings.ActiveInsulinTime > 0 ? settings.ActiveInsulinTime / 3600.0 : null;

        if (settings.BasalSettings != null)
            foreach (var basal in ConnectorFaults.NonNullRecords(settings.BasalSettings, _logger, _connectorSource, "SSV2 basal setting"))
            {
                if (basal.Segments is not { Length: > 0 })
                    continue;

                var profileData = GetOrCreateProfileData(store, ResolveName(basal.ProfileName, basal.ProfileId), dia);
                profileData.Basal = basal.Segments
                    .OrderBy(s => s.Start)
                    .Select(s => SecondsToTimeValue(s.Start, s.Rate))
                    .ToList();
            }

        if (settings.BolusSettings != null)
        {
            var bolusProfiles = new Dictionary<string, ProfileData>();

            foreach (var bolus in ConnectorFaults.NonNullRecords(settings.BolusSettings, _logger, _connectorSource, "SSV2 bolus setting"))
            {
                var name = ResolveName(bolus.ProfileName, bolus.ProfileId);

                if (bolus.IsfSegments is { Length: > 0 })
                    GetOrCreateProfileData(bolusProfiles, name, dia).Sens = bolus.IsfSegments
                        .Where(s => s.InsulinSensitivityFactor > 0)
                        .OrderBy(s => s.Start)
                        .Select(s => SecondsToTimeValue(s.Start, s.InsulinSensitivityFactor / GlucoseScale))
                        .ToList();

                if (bolus.InsulinToCarbRatioSegments is { Length: > 0 })
                    GetOrCreateProfileData(bolusProfiles, name, dia).CarbRatio = bolus.InsulinToCarbRatioSegments
                        .Where(s => s.InsulinToCarbsRatio > 0)
                        .OrderBy(s => s.Start)
                        .Select(s => SecondsToTimeValue(s.Start, s.InsulinToCarbsRatio))
                        .ToList();

                if (bolus.TargetBgSegments is { Length: > 0 })
                    MapTargetBgSegments(GetOrCreateProfileData(bolusProfiles, name, dia), bolus.TargetBgSegments);
            }

            GlookoBolusProfiles.Apply(store, bolusProfiles, _logger, _connectorSource);
        }

        if (store.Count == 0)
            return null;

        var defaultProfile = ResolveDefaultProfileName(settings, store);
        var timestamp = ParseTimestamp(settings.PumpTimestamp) ?? _clock.GetUtcNow().UtcDateTime;
        var mills = timestamp.ToMills();

        var id = GlookoProfileIds.Of(mills, settings.PumpGuid, bareKeyOwner);

        return new Profile
        {
            Id = id,
            DefaultProfile = defaultProfile,
            StartDate = IsoTimestamp.Format(timestamp),
            Mills = mills,
            CreatedAt = IsoTimestamp.Format(timestamp),
            Units = "mg/dL",
            EnteredBy = "Glooko",
            IsExternallyManaged = true,
            Store = store
        };
    }

    /// <summary>
    ///     Default profile: the active basal program's name if it exists in the store, else the active bolus
    ///     program's, else the first program.
    /// </summary>
    private static string ResolveDefaultProfileName(GlookoSsv2PumpSettings settings, Dictionary<string, ProfileData> store)
    {
        var activeBasal = settings.BasalSettings?.FirstOrDefault(b => b.IsCurrent);
        if (activeBasal != null)
        {
            var name = ResolveName(activeBasal.ProfileName, activeBasal.ProfileId);
            if (store.ContainsKey(name))
                return name;
        }

        var activeBolus = settings.BolusSettings?.FirstOrDefault(b => b.Current);
        if (activeBolus != null)
        {
            var name = ResolveName(activeBolus.ProfileName, activeBolus.ProfileId);
            if (store.ContainsKey(name))
                return name;
        }

        return store.Keys.First();
    }

    private static string ResolveName(string? profileName, string? profileId) =>
        !string.IsNullOrWhiteSpace(profileName) ? profileName!
        : !string.IsNullOrWhiteSpace(profileId) ? profileId!
        : "Default";

    private static ProfileData GetOrCreateProfileData(Dictionary<string, ProfileData> store, string name, double? dia)
    {
        if (store.TryGetValue(name, out var existing))
            return existing;

        var profileData = new ProfileData { Dia = dia, Units = "mg/dL" };
        store[name] = profileData;
        return profileData;
    }

    private static void MapTargetBgSegments(ProfileData profileData, GlookoSsv2TargetBgSegment[] segments)
    {
        var targetLow = new List<TimeValue>();
        var targetHigh = new List<TimeValue>();

        foreach (var segment in segments.OrderBy(s => s.Start))
        {
            // A side that is 0 or missing takes the single target. A target is a range, so one side alone is no target.
            if ((Set(segment.TargetBgLow) ?? Set(segment.TargetBg)) is not { } low
                || (Set(segment.TargetBgHigh) ?? Set(segment.TargetBg)) is not { } high)
                continue;

            targetLow.Add(SecondsToTimeValue(segment.Start, low / GlucoseScale));
            targetHigh.Add(SecondsToTimeValue(segment.Start, high / GlucoseScale));
        }

        profileData.TargetLow = targetLow;
        profileData.TargetHigh = targetHigh;

        static double? Set(double? glucose) => glucose > 0 ? glucose : null;
    }

    /// <summary>Converts a seconds-of-day offset (0..86399) plus a value into a TimeValue.</summary>
    private static TimeValue SecondsToTimeValue(int secondsOfDay, double value)
    {
        var totalMinutes = secondsOfDay / 60;
        var h = totalMinutes / 60;
        var m = totalMinutes % 60;

        return new TimeValue
        {
            Time = $"{h:D2}:{m:D2}",
            Value = value,
            TimeAsSeconds = secondsOfDay
        };
    }
}
