using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// How large the profile store may grow through a write.
/// </summary>
internal static class ProfileStoreLimits
{
    /// <summary>
    /// The stores of one uploaded document, and the names of the profiles written on their own. The largest
    /// documents apps upload hold a few tens.
    /// </summary>
    internal const int MaxStores = 100;

    /// <summary>
    /// The schedule entries one answer may repeat, in stores more than one of its documents serve. A thousand
    /// edits beside ten profiles with an entry each half hour in every schedule fit, and so do any ten documents,
    /// which is what a client that names no count gets.
    /// </summary>
    internal const int MaxRepeatedEntries = 3_000_000;

    /// <summary>
    /// For each of <paramref name="profiles"/>, how many schedule entries it and those before it repeat. A store
    /// that several documents serve is one instance in memory (<see cref="ProfileProjectionService"/>), but is
    /// written out in each.
    /// </summary>
    internal static IReadOnlyList<long> RepeatedEntries(IEnumerable<Profile> profiles)
    {
        var seen = new HashSet<ProfileData>(ReferenceEqualityComparer.Instance);
        var repeated = new List<long>();
        var total = 0L;
        foreach (var profile in profiles)
        {
            total += profile.Store.Values.Where(store => store is not null && !seen.Add(store)).Sum(EntriesOf);
            repeated.Add(total);
        }

        return repeated;
    }

    /// <exception cref="InputRefusedException">The answer repeats more than <see cref="MaxRepeatedEntries"/>.</exception>
    internal static void CheckRepeated(IEnumerable<Profile> profiles)
    {
        if (RepeatedEntries(profiles) is [.., > MaxRepeatedEntries])
            throw new InputRefusedException("These profiles are too large to send together. Ask for fewer at a time.");
    }

    private static long EntriesOf(ProfileData store) =>
        new[] { store.Basal, store.CarbRatio, store.Sens, store.TargetLow, store.TargetHigh }
            .Sum(schedule => (long)(schedule?.Count ?? 0));

    /// <summary>Whether a schedule of <paramref name="store"/> is longer than <see cref="ScheduleEntryTime.MaxEntries"/>.</summary>
    internal static bool HasOverlongSchedule(ProfileData store) =>
        new[] { store.Basal, store.CarbRatio, store.Sens, store.TargetLow, store.TargetHigh }
            .Any(schedule => schedule?.Count > ScheduleEntryTime.MaxEntries);

    /// <summary>Why <paramref name="profile"/> is not written, or null. One sent to delete a document always passes.</summary>
    internal static string? RefusalOf(Profile profile)
    {
        if (profile.IsValid == false)
            return null;

        var written = profile.Store.Where(store => !ProfileDecomposer.IsProfileSwitchStoreName(store.Key)).ToList();
        if (written.Count > MaxStores)
            return $"A profile document can have at most {MaxStores} stores.";
        return written.Any(store => store.Value is not null && HasOverlongSchedule(store.Value))
            ? $"A schedule can have at most {ScheduleEntryTime.MaxEntries} time blocks."
            : null;
    }

    /// <summary>Refuses a row of a new name once the document it joins, or the rows written on their own, hold <see cref="MaxStores"/>.</summary>
    /// <param name="index">The tenant's stored rows.</param>
    /// <param name="written">The row about to be written.</param>
    /// <param name="replaced">The stored row it takes the place of, whose name no longer counts when it is renamed.</param>
    /// <exception cref="ConflictRefusedException">The store has no room for another name.</exception>
    internal static void CheckRoomFor(
        IReadOnlyList<ProfileStoreRow> index, TherapySettings written, TherapySettings? replaced = null)
    {
        var left = replaced is null ? null : TherapySettings.DocumentIdOf(replaced);
        var documentId = TherapySettings.DocumentIdOf(written);
        var staysWhereItIs = replaced is not null
            && (written.LegacyId is null ? replaced.LegacyId is null : replaced.LegacyId is not null && left == documentId);
        if (staysWhereItIs && replaced!.ProfileName == written.ProfileName)
            return;

        var names = index
            .Where(row => written.LegacyId is null ? !row.FromDocument : row.FromDocument && row.DocumentId == documentId)
            .Where(row => row.DocumentId != left || row.ProfileName != replaced!.ProfileName)
            .Select(row => row.ProfileName)
            .ToHashSet(StringComparer.Ordinal);
        if (names.Count >= MaxStores && !names.Contains(written.ProfileName))
            throw NoRoom();
    }

    internal static ConflictRefusedException NoRoom() =>
        new($"There are already {MaxStores} profiles. Delete one, or use the name of one of them.");
}
