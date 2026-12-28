using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>A stretch of time one schedule is read over; see <see cref="ActiveSchedule.EntriesOver{TRecord, TEntry}"/>.</summary>
internal readonly record struct EntrySlice<TEntry>(long StartMills, long EndMills, List<TEntry> Entries);

/// <summary>A stretch of time schedules are read in one timezone over; see <see cref="ActiveSchedule.TimezonesOver"/>.</summary>
internal readonly record struct ZoneSlice(long StartMills, long EndMills, string? TimeZoneId);

/// <summary>
/// The schedule a point resolver reads at a time: the active activation's snapshot when it carries
/// one (<see cref="ResolvedProfileActivation.Schedules"/>), else the stored profile's
/// version at that time, with the local time of day the entries are looked up at. Every reader of a
/// stretch of time takes the same rules from <see cref="EntriesOver{TRecord, TEntry}"/>,
/// <see cref="TimezonesOver"/> and <see cref="ShiftedMills"/>.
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

    /// <summary>
    /// <see cref="InForceAsync"/> over a stretch of time: the spans <c>[fromMills, toMills)</c> is read in. With
    /// <paramref name="specProfile"/> each reads that profile from the store, under the adjustment in force in it.
    /// </summary>
    public static async Task<IReadOnlyList<ProfileSpan>> InForceOverAsync(
        IActiveProfileResolver active, long fromMills, long toMills, string? specProfile, CancellationToken ct)
    {
        var spans = await active.GetProfileSpansForRangeAsync(fromMills, toMills, ct);
        return specProfile is null
            ? spans
            : [.. spans.Select(s => s with { ProfileName = specProfile, Schedules = null })];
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
    /// <see cref="EntriesOf{TRecord, TEntry}"/> over a stretch of time: <paramref name="span"/> cut wherever a stored
    /// version takes effect, each slice with its entries. A stretch with no schedule of this kind is left out.
    /// </summary>
    /// <param name="span">The stretch one profile and at most one activation are read over.</param>
    /// <param name="openEndMills">Where a span with no end stops, in Unix milliseconds.</param>
    /// <param name="newestFirst">The span's profile's stored versions, newest first.</param>
    /// <param name="storedEntries">Reads the entries of a stored version.</param>
    /// <param name="snapshotEntries">Reads the entries of the activation's snapshot, or null when it carries none of this kind.</param>
    public static IEnumerable<EntrySlice<TEntry>> EntriesOver<TRecord, TEntry>(
        ProfileSpan span,
        long openEndMills,
        TRecord[] newestFirst,
        Func<TRecord, List<TEntry>> storedEntries,
        Func<ProfileActivationSnapshot, List<TEntry>?> snapshotEntries)
        where TRecord : class, IV4Record
    {
        var end = span.EndMills ?? openEndMills;
        IEnumerable<(long StartMills, long EndMills, TRecord? Stored)> stretches = span.Schedules is null
            ? ProfileVersionCache.Slice(newestFirst, span.StartMills, end).Select(s => (s.StartMills, s.EndMills, (TRecord?)s.Version))
            : [(span.StartMills, end, null)];
        foreach (var (from, to, stored) in stretches)
        {
            if (EntriesOf(span.Schedules, stored, storedEntries, snapshotEntries) is { } entries)
                yield return new EntrySlice<TEntry>(from, to, entries);
        }
    }

    /// <summary>
    /// <see cref="TimezoneAt"/> over a stretch of time: <c>[fromMills, toMills)</c> cut wherever a settings version
    /// changes the timezone the schedules are read in.
    /// </summary>
    public static IEnumerable<ZoneSlice> TimezonesOver(
        string? patientTimezone, string? switchTimezone, TherapySettings[] settingsNewestFirst, long fromMills, long toMills)
    {
        var start = fromMills;
        var zone = TimezoneAt(patientTimezone, switchTimezone, settingsNewestFirst, fromMills);
        foreach (var slice in ProfileVersionCache.Slice(settingsNewestFirst, fromMills, toMills).Skip(1))
        {
            var next = TimezoneAt(patientTimezone, switchTimezone, settingsNewestFirst, slice.StartMills);
            if (string.Equals(next, zone, StringComparison.Ordinal))
                continue;
            yield return new ZoneSlice(start, slice.StartMills, zone);
            (start, zone) = (slice.StartMills, next);
        }

        yield return new ZoneSlice(start, toMills, zone);
    }

    /// <summary>
    /// <paramref name="entries"/> over a stretch in one timezone, for <see cref="BasalCalculator"/> to cut in real time
    /// under the percentage and timeshift of <paramref name="adjustment"/>.
    /// </summary>
    public static ScheduleAssignment AssignmentOf(
        string profileName, ZoneSlice zone, IReadOnlyList<ScheduleEntry> entries, CircadianAdjustment? adjustment) =>
        new(zone.StartMills, zone.EndMills, profileName, entries, adjustment?.Percentage ?? 100,
            ShiftedMills(0, adjustment), zone.TimeZoneId);

    /// <summary>
    /// <paramref name="entries"/> as a schedule in local time: the entries a lookup reads at the time of day plus
    /// the <paramref name="adjustment"/>'s timeshift, as <c>ResolveAsync</c> looks them up, starting at midnight and
    /// wherever the shifted schedule changes, including where the shifted time of day wraps past midnight.
    /// </summary>
    /// <param name="entries">The schedule's entries as written.</param>
    /// <param name="adjustment">The activation's percentage, which is not applied, and timeshift.</param>
    /// <param name="startOf">The local second of the day an entry starts at.</param>
    /// <param name="startingAt">The entry, starting at another second of the day.</param>
    public static List<TEntry> Shifted<TEntry>(
        List<TEntry> entries, CircadianAdjustment? adjustment, Func<TEntry, int> startOf, Func<TEntry, int, TEntry> startingAt)
    {
        var shiftSeconds = ScheduleEntryTime.SecondsOfDay(ShiftedMills(0, adjustment), null);
        if (shiftSeconds == 0)
            return entries;

        var starts = entries.Select(e => (startOf(e) - shiftSeconds + SecondsPerDay) % SecondsPerDay).ToHashSet();
        starts.Add(0);
        starts.Add((SecondsPerDay - shiftSeconds) % SecondsPerDay);
        return [.. starts
            .Order()
            .Select(start =>
            {
                ScheduleEntryTime.TryEntryAt(entries, (start + shiftSeconds) % SecondsPerDay, startOf, out var inForce);
                return startingAt(inForce, start);
            })];
    }

    /// <inheritdoc cref="Shifted{TEntry}"/>
    public static List<TargetRangeEntry> Shifted(List<TargetRangeEntry> entries, CircadianAdjustment? adjustment) =>
        Shifted(
            entries,
            adjustment,
            e => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time),
            (e, start) => new TargetRangeEntry
            {
                Time = TimeSpan.FromSeconds(start).ToString(),
                TimeAsSeconds = start,
                Low = e.Low,
                High = e.High,
                VeryLow = e.VeryLow,
                TightLow = e.TightLow,
                TightHigh = e.TightHigh,
                VeryHigh = e.VeryHigh,
            });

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
