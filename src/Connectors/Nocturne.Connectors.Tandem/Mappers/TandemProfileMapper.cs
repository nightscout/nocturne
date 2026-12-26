using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>
/// Maps a Tandem pump-settings snapshot to a Nocturne <see cref="Profile"/> with one store entry per
/// pump profile (IDP). Mirrors <c>tconnectsync</c>'s <c>tandemsource_profile_store</c>: basal and
/// carb ratios are converted from milliunits to units, and ISF/correction factors pass through. The target
/// is the pump's own, where <c>tconnectsync</c> takes the CGM alert thresholds, which the pump does not aim at.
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
            store[pumpProfile.Name] = BuildProfileData(pumpProfile);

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

    private static ProfileData BuildProfileData(TandemPumpProfile profile)
    {
        // tconnectsync drops all-zero placeholder segments globally (PumpProfile.__post_init__)
        // before building the profile store, so basal, carb-ratio and ISF all use the same
        // skip-filtered set.
        var segments = profile.TDependentSegs
            .Where(s => !s.Skip)
            .OrderBy(s => s.StartTime)
            .ToList();

        return new ProfileData
        {
            Dia = profile.InsulinDuration > 0 ? profile.InsulinDuration / 60.0 : null,
            Timezone = null,
            Units = "mg/dl",
            Basal = Schedule(segments, s => s.BasalRate / 1000.0),
            CarbRatio = Schedule(segments, s => Set(s.CarbRatio) / 1000.0),
            Sens = Schedule(segments, s => Set(s.Isf)),
            TargetLow = Schedule(segments, s => Set(s.TargetBg)),
            TargetHigh = Schedule(segments, s => Set(s.TargetBg)),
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
