using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Which schedules a settings record can read. <see cref="ProfileProjectionService"/> reads one of them:
/// the schedule of the same store name that shares its correlation id; for a settings record without a
/// correlation id, the newest filed under that name; failing both, the one stored under its legacy id.
/// A schedule that pairs here may be one that read does not pick, so a match is a superset.
/// </summary>
/// <remarks>
/// The store name is compared as a column rather than read off the legacy id: a profile name may
/// itself contain a colon, so the <c>"{profileId}:{storeName}"</c> composite is not unambiguously
/// parseable.
/// </remarks>
internal static class ScheduleOwnership
{
    /// <summary>Whether <paramref name="schedule"/> can be the one <paramref name="settings"/> reads.</summary>
    public static bool Pairs(TherapySettings settings, IV4Record schedule) =>
        PairsByKey(settings, schedule) || PairsByLegacyId(settings, schedule);

    /// <summary>
    /// The first step: the correlation id and store name, or the store name alone for a record
    /// without a correlation id.
    /// </summary>
    public static bool PairsByKey(TherapySettings settings, IV4Record schedule) =>
        StoreNameOf(schedule) == settings.ProfileName
        && (settings.CorrelationId is null || schedule.CorrelationId == settings.CorrelationId);

    /// <summary>
    /// The fallback for a schedule the correlation id does not reach: the same legacy id and store name.
    /// </summary>
    public static bool PairsByLegacyId(TherapySettings settings, IV4Record schedule) =>
        !string.IsNullOrEmpty(settings.LegacyId)
        && schedule.LegacyId == settings.LegacyId
        && StoreNameOf(schedule) == settings.ProfileName;

    private static string StoreNameOf(IV4Record schedule) => ((IProfileScoped)schedule).ProfileName;
}
