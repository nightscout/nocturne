using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>
/// Maps a Tandem pump-settings snapshot to a Nocturne <see cref="Profile"/> with one store entry per
/// pump profile (IDP). Mirrors <c>tconnectsync</c>'s <c>tandemsource_profile_store</c>: basal and
/// carb ratios are converted from milliunits to units, ISF/correction factors pass through, and the
/// glucose targets come from the pump's CGM alert thresholds.
/// </summary>
public sealed class TandemProfileMapper(ILogger logger)
{
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>Builds a single profile document, or null when no usable settings are present.</summary>
    public Profile? Map(TandemPumpSettings? settings, DateTime now)
    {
        if (settings?.Profiles?.Profile is not { Count: > 0 } pumpProfiles)
            return null;

        var store = new Dictionary<string, ProfileData>();
        foreach (var pumpProfile in pumpProfiles)
            store[pumpProfile.Name] = BuildProfileData(pumpProfile, settings.CgmSettings);

        if (store.Count == 0)
            return null;

        var active = pumpProfiles.FirstOrDefault(p => p.Idp == settings.Profiles.ActiveIdp);

        _logger.LogDebug("Mapped Tandem profile with {Count} store entries", store.Count);
        return new Profile
        {
            DefaultProfile = active?.Name ?? pumpProfiles[0].Name,
            Mills = now.ToMills(),
            CreatedAt = IsoTimestamp.Format(now),
            StartDate = IsoTimestamp.Format(now),
            Units = "mg/dl",
            EnteredBy = TandemMapHelpers.Source,
            Store = store,
        };
    }

    /// <summary>
    /// Identifies what <paramref name="profile"/> says, leaving out the time <see cref="Map"/>
    /// stamps it with, so two syncs of unchanged pump settings yield the same value.
    /// </summary>
    public static string Fingerprint(Profile profile) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { profile.DefaultProfile, profile.Units, profile.Store })));

    private static ProfileData BuildProfileData(TandemPumpProfile profile, TandemPumpCgmSettings? cgm)
    {
        // tconnectsync drops all-zero placeholder segments globally (PumpProfile.__post_init__)
        // before building the profile store, so basal, carb-ratio and ISF all use the same
        // skip-filtered set.
        var segments = profile.TDependentSegs
            .Where(s => !s.Skip)
            .OrderBy(s => s.StartTime)
            .ToList();

        // A target is a range, and a reader takes a missing high target as the low one, so one side alone is no target.
        var target = cgm is { LowGlucoseAlertMgPerDl: > 0 and var low, HighGlucoseAlertMgPerDl: > 0 and var high }
            ? (Low: low, High: high)
            : ((int Low, int High)?)null;

        return new ProfileData
        {
            Dia = profile.InsulinDuration > 0 ? profile.InsulinDuration / 60.0 : null,
            Timezone = null,
            Units = "mg/dl",
            Basal = Schedule(segments, s => s.BasalRate / 1000.0),
            CarbRatio = Schedule(segments, s => Set(s.CarbRatio) / 1000.0),
            Sens = Schedule(segments, s => Set(s.Isf)),
            TargetLow = target is { Low: var from } ? [TimeValue(0, from)] : [],
            TargetHigh = target is { High: var to } ? [TimeValue(0, to)] : [],
        };
    }

    /// <summary>
    /// The values of <paramref name="segments"/> for one setting, or none when a segment lacks it: an entry left out
    /// would give its time the value of the segment before it.
    /// </summary>
    private static List<TimeValue> Schedule(List<TandemPumpProfileSegment> segments, Func<TandemPumpProfileSegment, double?> valueOf) =>
        segments.TrueForAll(s => valueOf(s) is not null)
            ? [.. segments.Select(s => TimeValue(s.StartTime, valueOf(s)!.Value))]
            : [];

    /// <summary>A setting that is never 0, so a 0 is one the pump did not give.</summary>
    private static double? Set(int value) => value > 0 ? value : null;

    private static TimeValue TimeValue(int startMinutes, double value) => new()
    {
        Time = $"{startMinutes / 60:00}:{startMinutes % 60:00}",
        TimeAsSeconds = startMinutes * 60,
        Value = value,
    };
}
