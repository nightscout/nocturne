using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// Loop's maximum basal rate setting as the stored profile versions record it, over time for Loop Analysis and at one
/// instant for the reservoir estimate.
/// </summary>
internal static class LoopMaximumBasalRate
{
    /// <summary>The maximum basal rate in units per hour that <paramref name="version"/> records, or null.</summary>
    internal static double? Of(TherapySettings? version) => version?.LoopSettings?.MaximumBasalRatePerHour;

    /// <summary>
    /// The setting over time: the version of each active profile's settings in force, where it records one.
    /// </summary>
    internal static StepTimeline<double> Steps(
        IReadOnlyList<ProfileSpan> profiles, IReadOnlyDictionary<string, TherapySettings[]> versions, long to)
    {
        var steps = new List<Step<double>>();
        foreach (var profile in profiles)
        {
            foreach (var slice in ProfileVersionCache.Slice(
                versions[profile.ProfileName], profile.StartMills, profile.EndMills ?? to))
            {
                if (Of(slice.Version) is { } maximum)
                    steps.Add(new Step<double>(slice.StartMills, slice.EndMills, maximum));
            }
        }
        return StepTimeline<double>.LatestStartedWins(steps);
    }

    /// <summary>
    /// The setting of the version of the profile active at <paramref name="at"/> in force then; before the profile's
    /// first version, its newest, as <see cref="ProfileVersionCache.ActiveAt{TRecord}"/> reads it.
    /// </summary>
    internal static async Task<double?> AtAsync(
        IActiveProfileResolver profiles, ITherapySettingsRepository settings, DateTime at, CancellationToken ct)
    {
        var profileName = await profiles.GetProfileNameAsync(at.ToMills(), ct);
        var version = await settings.GetActiveAtAsync(profileName, at, ct)
            ?? (await settings.GetByProfileNameAsync(profileName, ct)).MaxBy(v => v.Timestamp);
        return Of(version);
    }
}
