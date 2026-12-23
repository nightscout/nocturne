using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// The schedule a point resolver reads at a time: the active activation's snapshot when it carries
/// one (<see cref="ResolvedProfileActivation.Schedules"/>), else the stored profile's
/// version at that time, with the local time of day the entries are looked up at.
/// </summary>
internal static class ActiveSchedule
{
    /// <param name="Entries">The schedule's entries, from the snapshot or the stored version.</param>
    /// <param name="SecondsFromMidnight">The local time of day to look the entries up at.</param>
    /// <param name="Adjustment">The percentage still to apply; its timeshift is already in <paramref name="SecondsFromMidnight"/>.</param>
    internal sealed record At<TEntry>(
        List<TEntry> Entries, int SecondsFromMidnight, CircadianAdjustment? Adjustment);

    /// <param name="ProfileName">The stored profile the schedule versions are read by.</param>
    /// <param name="Schedules">The schedules the activation carries, read in place of the stored ones; null when it carries none.</param>
    /// <param name="Adjustment">The percentage and timeshift still to apply, if any.</param>
    internal readonly record struct InForce(
        string ProfileName, ProfileActivationSnapshot? Schedules, CircadianAdjustment? Adjustment);

    /// <summary>
    /// What a lookup at <paramref name="timeMills"/> reads, from one read of the activations: a reader without a
    /// cache partition goes to the database for each one.
    /// </summary>
    /// <param name="active">Resolves the profile and activation in force.</param>
    /// <param name="timeMills">The time looked up, in Unix milliseconds.</param>
    /// <param name="specProfile">
    /// A profile named by the caller, read from the store in place of the active one, under the adjustment in force.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    public static async Task<InForce> InForceAsync(
        IActiveProfileResolver active, long timeMills, string? specProfile, CancellationToken ct)
    {
        var (profileName, activation) = (await active.GetActiveAtAsync([timeMills], ct))[0];
        return specProfile is null
            ? new InForce(profileName, activation?.Schedules, activation?.Scaling)
            : new InForce(specProfile, null, activation?.Scaling);
    }

    /// <param name="timeMills">The time to resolve the schedule at, in Unix milliseconds.</param>
    /// <param name="specProfile">A profile named by the caller, read from the store in place of the active one.</param>
    /// <param name="active">Resolves the active profile's snapshot, name and adjustment at the time.</param>
    /// <param name="repo">The store the profile's schedule versions are read from.</param>
    /// <param name="versions">The cache the stored schedule and settings versions are read through.</param>
    /// <param name="storedEntries">Reads the entries of a stored schedule version.</param>
    /// <param name="snapshotEntries">Reads the entries of an activation's snapshot, or null when it carries none of this kind.</param>
    /// <param name="therapyRepo">The store the profile's timezone is read from.</param>
    /// <param name="patientRecordRepo">The store the patient's own timezone is read from.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Null when no schedule exists for the profile at the time.</returns>
    public static async Task<At<TEntry>?> ResolveAsync<TRecord, TEntry>(
        long timeMills,
        string? specProfile,
        IActiveProfileResolver active,
        IProfileScopedRepository<TRecord> repo,
        ProfileVersionCache versions,
        Func<TRecord, List<TEntry>> storedEntries,
        Func<ProfileActivationSnapshot, List<TEntry>?> snapshotEntries,
        ITherapySettingsRepository therapyRepo,
        IPatientRecordRepository patientRecordRepo,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped
    {
        var (profileName, snapshot, adjustment) = await InForceAsync(active, timeMills, specProfile, ct);
        return await ResolveAsync(
            timeMills, profileName, snapshot, adjustment, repo, versions, storedEntries, snapshotEntries, therapyRepo,
            await versions.GetPatientTimezoneAsync(patientRecordRepo, ct), ct);
    }

    /// <summary>
    /// The schedule at <paramref name="timeMills"/> of an active profile already resolved: its
    /// <paramref name="snapshot"/> when it carries one, else <paramref name="profileName"/>'s stored version then.
    /// </summary>
    /// <param name="timeMills">The time to resolve the schedule at, in Unix milliseconds.</param>
    /// <param name="profileName">The active profile's name, which the stored versions are read by.</param>
    /// <param name="snapshot">The schedules the active activation carries, if any.</param>
    /// <param name="adjustment">The activation's percentage and timeshift, if any.</param>
    /// <param name="repo">The store the profile's schedule versions are read from.</param>
    /// <param name="versions">The cache the stored schedule and settings versions are read through.</param>
    /// <param name="storedEntries">Reads the entries of a stored schedule version.</param>
    /// <param name="snapshotEntries">Reads the entries of the snapshot, or null when it carries none of this kind.</param>
    /// <param name="therapyRepo">The store the profile's timezone is read from.</param>
    /// <param name="patientTimezone">The patient's own timezone, which takes precedence over the profile's.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Null when no schedule exists for the profile at the time.</returns>
    public static async Task<At<TEntry>?> ResolveAsync<TRecord, TEntry>(
        long timeMills,
        string profileName,
        ProfileActivationSnapshot? snapshot,
        CircadianAdjustment? adjustment,
        IProfileScopedRepository<TRecord> repo,
        ProfileVersionCache versions,
        Func<TRecord, List<TEntry>> storedEntries,
        Func<ProfileActivationSnapshot, List<TEntry>?> snapshotEntries,
        ITherapySettingsRepository therapyRepo,
        string? patientTimezone,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped
    {
        var timestamp = timeMills.ToUtcDateTime();
        var entries = await EntriesAsync(timestamp, profileName, snapshot, repo, versions, storedEntries, snapshotEntries, ct);
        if (entries is null)
            return null;

        var shiftedMills = ShiftedMills(timeMills, adjustment);
        var timezone = ScheduleTimeHelper.TimezoneOf(
            patientTimezone,
            snapshot?.Timezone,
            (await versions.GetActiveAtAsync(therapyRepo, profileName, timestamp, ct))?.Timezone);
        var secondsFromMidnight = ScheduleEntryTime.SecondsOfDay(
            shiftedMills, TimeZoneHelper.GetTimeZoneInfoFromId(timezone));

        return new At<TEntry>(entries, secondsFromMidnight, adjustment);
    }

    /// <summary>
    /// The entries of the schedule in force at <paramref name="timestamp"/>: the <paramref name="snapshot"/>'s
    /// when it carries one, else <paramref name="profileName"/>'s stored version then. Stored schedules
    /// stand without a therapy settings record.
    /// </summary>
    /// <returns>Null when the snapshot carries none of this kind, or no stored version exists.</returns>
    public static async Task<List<TEntry>?> EntriesAsync<TRecord, TEntry>(
        DateTime timestamp,
        string profileName,
        ProfileActivationSnapshot? snapshot,
        IProfileScopedRepository<TRecord> repo,
        ProfileVersionCache versions,
        Func<TRecord, List<TEntry>> storedEntries,
        Func<ProfileActivationSnapshot, List<TEntry>?> snapshotEntries,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped =>
        EntriesOf(
            snapshot,
            // The stored version is read only when there is no snapshot.
            snapshot is null ? await versions.GetActiveAtAsync(repo, profileName, timestamp, ct) : null,
            storedEntries,
            snapshotEntries);

    /// <summary>
    /// The one rule for which schedule is in force: the <paramref name="snapshot"/>'s entries when there is a
    /// snapshot, which is null when it carries none of this kind, and otherwise those of the
    /// <paramref name="stored"/> version.
    /// </summary>
    public static List<TEntry>? EntriesOf<TRecord, TEntry>(
        ProfileActivationSnapshot? snapshot,
        TRecord? stored,
        Func<TRecord, List<TEntry>> storedEntries,
        Func<ProfileActivationSnapshot, List<TEntry>?> snapshotEntries)
        where TRecord : class =>
        snapshot is not null
            ? snapshotEntries(snapshot)
            : stored is null ? null : storedEntries(stored);

    /// <summary>
    /// <paramref name="entries"/> as a schedule in local time: the entries a lookup reads at the time of day plus
    /// the <paramref name="adjustment"/>'s timeshift, as <c>ResolveAsync</c> looks them up, starting at midnight and
    /// wherever the shifted schedule changes, including where the shifted time of day wraps past midnight.
    /// </summary>
    public static List<TargetRangeEntry> Shifted(List<TargetRangeEntry> entries, CircadianAdjustment? adjustment)
    {
        var shiftSeconds = ScheduleEntryTime.SecondsOfDay(ShiftedMills(0, adjustment), null);
        if (shiftSeconds == 0)
            return entries;

        int StartOf(TargetRangeEntry e) => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time);
        var starts = entries.Select(e => (StartOf(e) - shiftSeconds + SecondsPerDay) % SecondsPerDay).ToHashSet();
        starts.Add(0);
        starts.Add((SecondsPerDay - shiftSeconds) % SecondsPerDay);
        return [.. starts
            .Order()
            .Select(start =>
            {
                ScheduleEntryTime.TryEntryAt(entries, (start + shiftSeconds) % SecondsPerDay, StartOf, out var inForce);
                return new TargetRangeEntry
                {
                    Time = TimeSpan.FromSeconds(start).ToString(),
                    TimeAsSeconds = start,
                    Low = inForce.Low,
                    High = inForce.High,
                    VeryLow = inForce.VeryLow,
                    TightLow = inForce.TightLow,
                    TightHigh = inForce.TightHigh,
                    VeryHigh = inForce.VeryHigh,
                };
            })];
    }

    /// <summary>
    /// The timezone a schedule is read in at <paramref name="mills"/>, by <see cref="ScheduleTimeHelper.TimezoneOf"/>'s
    /// order, with the store's timezone from the settings version in force then.
    /// </summary>
    /// <param name="patientTimezone">The patient's own timezone, which takes precedence.</param>
    /// <param name="switchTimezone">The timezone the profile switch in force was uploaded with.</param>
    /// <param name="settingsNewestFirst">The profile's settings versions, newest first.</param>
    /// <param name="mills">The time the schedule is read at, in Unix milliseconds.</param>
    public static string? TimezoneAt(
        string? patientTimezone, string? switchTimezone, TherapySettings[] settingsNewestFirst, long mills) =>
        ScheduleTimeHelper.TimezoneOf(
            patientTimezone,
            switchTimezone,
            ProfileVersionCache.ActiveAt(settingsNewestFirst, mills.ToUtcDateTime())?.Timezone);

    /// <summary>The instant a schedule is looked up at for <paramref name="mills"/>: moved by the adjustment's timeshift.</summary>
    public static long ShiftedMills(long mills, CircadianAdjustment? adjustment) => mills + (adjustment?.TimeshiftMs ?? 0);

    private const int SecondsPerDay = 86_400;
}
