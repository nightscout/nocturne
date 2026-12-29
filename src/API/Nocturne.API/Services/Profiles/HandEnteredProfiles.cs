using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Profiles;

/// <summary>The schedules a person entered, as they are stored; null for one left out.</summary>
public sealed record ProfileSchedules(
    List<ScheduleEntry>? Basal,
    List<ScheduleEntry>? CarbRatio,
    List<ScheduleEntry>? Sensitivity,
    List<TargetRangeEntry>? TargetRange);

/// <summary>
/// What a person changed of the profile version whose settings row is <paramref name="VersionId"/>. A value that is
/// null stays as it is; sensitivity and targets are in <paramref name="GlucoseUnits"/>, and <paramref name="Dia"/> is
/// in hours.
/// </summary>
public sealed record ProfileEdit(
    Guid VersionId,
    string GlucoseUnits,
    IReadOnlyList<TherapyEntryInput>? Basal,
    IReadOnlyList<TherapyEntryInput>? CarbRatio,
    IReadOnlyList<TherapyEntryInput>? Sensitivity,
    IReadOnlyList<TargetEntryInput>? TargetRange,
    double? Dia = null);

/// <summary>The profiles a person enters in Nocturne: the first one, an edit, and a copy of an uploaded one.</summary>
public interface IHandEnteredProfiles
{
    /// <summary>Writes the tenant's first profile, named "Default", as its default.</summary>
    /// <exception cref="ConflictRefusedException">A therapy profile already exists.</exception>
    Task<TherapySettings> EnterFirstAsync(ProfileSchedules schedules, string? timezone, CancellationToken ct);

    /// <summary>Writes a new version of a hand-entered profile, in force from now.</summary>
    /// <returns>The new version's settings, or null when no profile has the name.</returns>
    /// <exception cref="ConflictRefusedException">
    /// The profile was not entered by hand, or it has a newer version than the one that was edited.
    /// </exception>
    /// <exception cref="InputRefusedException">The edit is empty, incomplete or malformed.</exception>
    Task<TherapySettings?> EditAsync(string profileName, ProfileEdit edit, CancellationToken ct);

    /// <summary>Copies the uploaded profile's values of now to a new hand-entered profile.</summary>
    /// <returns>The copy's settings, or null when no profile has the name.</returns>
    /// <exception cref="ConflictRefusedException">
    /// The profile was entered by hand, its values may be stored in the wrong unit, the new name is taken, or
    /// the copy may not become the default (<see cref="CheckMayBecomeDefaultAsync"/>).
    /// </exception>
    /// <exception cref="InputRefusedException">The new name is empty or too long.</exception>
    Task<TherapySettings?> CopyAsync(string profileName, string newName, bool makeDefault, CancellationToken ct);

    /// <summary>
    /// Refuses a hand-entered profile as the default while the default is an uploaded profile that had an
    /// update within <see cref="ProfileOrigin.RecentUpdateWindow"/>. Any other profile passes.
    /// </summary>
    /// <exception cref="ConflictRefusedException">The profile may not become the default.</exception>
    Task CheckMayBecomeDefaultAsync(string profileName, CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// Every write is a complete version: the settings row and each schedule the profile has, stamped alike under
/// one correlation id in one transaction. v1 and v3 pair a settings row with its schedules by that id, so a
/// schedule written alone would be served there only with the next upload, and a version written in parts could
/// be read by a dosing app without its basal rates. Earlier versions are never changed, so the past keeps the
/// values it was calculated with.
/// </para>
/// <para>
/// The writes of a tenant run one at a time, and an edit names the version it was made from, so two people
/// who edit at once cannot undo each other's change unseen.
/// </para>
/// <para>
/// The <see cref="TherapySettings.IsDefault"/> flag stays on the version it was set on. It names the profile,
/// not the version, and moving it would make the versions before it read the default of the document before
/// them (<see cref="Resolvers.ProfileStoreTimeline"/>), which changes reports about the past.
/// </para>
/// </remarks>
internal sealed class HandEnteredProfiles(
    INocturneDbContextFactory contexts,
    ProfileOrigins origins,
    IRawMmolProfileDetector rawMmol,
    Core.Contracts.Profiles.Resolvers.IActiveProfileResolver activeProfiles,
    ITempBasalRateReresolver tempBasalRates,
    TimeProvider time,
    IRecordChangePublisher? changes = null) : IHandEnteredProfiles
{
    /// <summary>
    /// Stored numbers are mg/dL whatever the owner typed, and the units label says what they mean;
    /// an "mmol" label over mg/dL numbers is the mislabelling the legacy profile read suffers.
    /// </summary>
    private const string StoredUnits = "mg/dL";

    private sealed record Version(
        TherapySettings Settings,
        BasalSchedule? Basal,
        CarbRatioSchedule? CarbRatio,
        SensitivitySchedule? Sensitivity,
        TargetRangeSchedule? TargetRange);

    /// <inheritdoc />
    public async Task<TherapySettings> EnterFirstAsync(ProfileSchedules schedules, string? timezone, CancellationToken ct) =>
        (await WriteAsync(async (db, token) =>
        {
            if (await db.TherapySettings.AnyAsync(token))
                throw new ConflictRefusedException("A therapy profile already exists.");

            return await AddAsync(
                db, new TherapySettings { Timezone = timezone }, schedules, Now(), makeDefault: true, token);
        }, ct))!;

    /// <inheritdoc />
    public Task<TherapySettings?> EditAsync(string profileName, ProfileEdit edit, CancellationToken ct) =>
        WriteAsync(async (db, token) =>
        {
            var origin = await origins.OfAsync(db, profileName, token);
            if (origin.Source == TherapySource.None)
                return null;
            if (!origin.IsEditable)
                throw new ConflictRefusedException(
                    "This profile was not entered in Nocturne, so its values cannot be changed here.");

            var stored = await NewestAsync(db, profileName, token);
            if (stored.Id != edit.VersionId)
                throw new ConflictRefusedException(
                    "This profile has changed since you opened it. Check the values and make your change again.");

            var now = Now();
            var kept = await SchedulesAsync(db, profileName, now, token);
            var edited = Edited(edit, kept);
            stored.Dia = edit.Dia ?? stored.Dia;
            return await AddAsync(
                db, stored, edited, now > stored.Timestamp ? now : stored.Timestamp.AddMilliseconds(1),
                makeDefault: false, token);
        }, ct);

    /// <inheritdoc />
    public async Task<TherapySettings?> CopyAsync(
        string profileName, string newName, bool makeDefault, CancellationToken ct)
    {
        var name = newName.Trim();
        if (name.Length == 0)
            throw new InputRefusedException("The copy needs a name.");
        if (name.Length > RecordColumnLengths.ScheduleProfileName)
            throw new InputRefusedException(
                $"The name of the copy cannot be longer than {RecordColumnLengths.ScheduleProfileName} characters.");
        if ((await rawMmol.DetectAsync(ct)).Any(s => s.ProfileName == profileName))
            throw new ConflictRefusedException(
                "Some values of this profile may be stored in the wrong unit. Correct them before you copy it.");
        var defaultName = makeDefault ? await DefaultNameAsync(ct) : null;

        return await WriteAsync(async (db, token) =>
        {
            var origin = await origins.OfAsync(db, profileName, token);
            if (origin.Source == TherapySource.None)
                return null;
            if (origin.IsEditable)
                throw new ConflictRefusedException("This profile was entered in Nocturne, so you can change it as it is.");
            if (makeDefault)
            {
                RefuseWhileUpdated(origin);
                RefuseWhileUpdated(await origins.OfAsync(db, defaultName!, token));
            }

            var taken = await db.TherapySettings.Select(t => t.ProfileName)
                .Union(db.BasalSchedules.Select(s => s.ProfileName))
                .Union(db.CarbRatioSchedules.Select(s => s.ProfileName))
                .Union(db.SensitivitySchedules.Select(s => s.ProfileName))
                .Union(db.TargetRangeSchedules.Select(s => s.ProfileName))
                .ToListAsync(token);
            if (taken.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ConflictRefusedException("A profile with this name already exists. Use another name.");
            if (await db.TherapySettings.Where(t => t.LegacyId == null).Select(t => t.ProfileName).Distinct().CountAsync(token)
                >= ProfileStoreLimits.MaxStores)
                throw ProfileStoreLimits.NoRoom();

            var now = Now();
            var settings = await NewestAsync(db, profileName, token);
            settings.ProfileName = name;
            return await AddAsync(
                db, settings, Copied(await SchedulesAsync(db, profileName, now, token)), now, makeDefault, token);
        }, ct);
    }

    /// <inheritdoc />
    public async Task CheckMayBecomeDefaultAsync(string profileName, CancellationToken ct)
    {
        if ((await origins.OfAsync(profileName, ct)).IsEditable)
            RefuseWhileUpdated(await origins.OfAsync(await DefaultNameAsync(ct), ct));
    }

    private Task<string> DefaultNameAsync(CancellationToken ct) =>
        activeProfiles.GetDefaultProfileNameAsync(time.GetUtcNow().ToUnixTimeMilliseconds(), ct);

    private static void RefuseWhileUpdated(ProfileOrigin uploaded)
    {
        if (uploaded.UpdatedRecently)
            throw new ConflictRefusedException(
                $"The profile {uploaded.DisplayName} had an update in the last {ProfileOrigin.RecentUpdateWindow.TotalDays:0} days, so a profile you enter cannot become the default.");
    }

    /// <summary>Now, to the millisecond, which is what a v1 or v3 client reads and saves back.</summary>
    private DateTime Now() => time.GetUtcNow().ToUnixTimeMilliseconds().ToUtcDateTime();

    /// <summary>
    /// Runs <paramref name="write"/> in one transaction, one write of the tenant at a time, then announces what
    /// it wrote and brings what is derived from the profiles up to date. A null result wrote nothing.
    /// </summary>
    private async Task<TherapySettings?> WriteAsync(
        Func<NocturneDbContext, CancellationToken, Task<Version?>> write, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var written = await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockProfileWritesAsync(token);
                return await write(db, token);
            },
            async (version, token) => version is null
                || await db.TherapySettings.AnyAsync(t => t.Id == version.Settings.Id, token),
            ct: ct);
        if (written is null)
            return null;

        if (changes is not null)
            await changes.PublishAsync(new RecordsChanged(
            [
                Created(written.Settings), Created(written.Basal), Created(written.CarbRatio),
                Created(written.Sensitivity), Created(written.TargetRange),
            ]), CancellationToken.None);
        await tempBasalRates.AfterProfilesChangedAsync(CancellationToken.None);
        return written.Settings;
    }

    private static RecordTypeChange Created<TRecord>(TRecord? record) where TRecord : class =>
        new(typeof(TRecord), WriteOrigin.Live, record is null ? [] : [record], [], []);

    /// <summary>
    /// Adds one complete version: the therapy values of <paramref name="from"/> and <paramref name="schedules"/>.
    /// What <paramref name="from"/> says about its uploader is left behind, a remote-control token with it.
    /// </summary>
    private static async Task<Version> AddAsync(
        NocturneDbContext db, TherapySettings from, ProfileSchedules schedules, DateTime at, bool makeDefault,
        CancellationToken ct)
    {
        var name = from.ProfileName;
        var correlationId = Guid.CreateVersion7();
        T Stamp<T>(T record) where T : V4RecordBase
        {
            record.Timestamp = at;
            record.DataSource = DataSources.ManualEntry;
            record.CorrelationId = correlationId;
            return record;
        }

        var settings = TherapySettingsMapper.ToEntity(Stamp(new TherapySettings
        {
            ProfileName = name,
            Units = StoredUnits,
            Timezone = from.Timezone,
            Dia = from.Dia > 0 ? from.Dia : 0,
            CarbsHr = from.CarbsHr,
            Delay = from.Delay,
            PerGIValues = from.PerGIValues,
            CarbsHrHigh = from.CarbsHrHigh,
            CarbsHrMedium = from.CarbsHrMedium,
            CarbsHrLow = from.CarbsHrLow,
            DelayHigh = from.DelayHigh,
            DelayMedium = from.DelayMedium,
            DelayLow = from.DelayLow,
        }));
        var basal = schedules.Basal is { } b ? BasalScheduleMapper.ToEntity(Stamp(new BasalSchedule { ProfileName = name, Entries = b })) : null;
        var carbRatio = schedules.CarbRatio is { } c
            ? CarbRatioScheduleMapper.ToEntity(Stamp(new CarbRatioSchedule { ProfileName = name, Entries = c })) : null;
        var sensitivity = schedules.Sensitivity is { } s
            ? SensitivityScheduleMapper.ToEntity(Stamp(new SensitivitySchedule { ProfileName = name, Entries = s })) : null;
        var targetRange = schedules.TargetRange is { } t
            ? TargetRangeScheduleMapper.ToEntity(Stamp(new TargetRangeSchedule { ProfileName = name, Entries = t })) : null;

        db.AddRange(new object?[] { settings, basal, carbRatio, sensitivity, targetRange }.OfType<object>());
        await db.SaveChangesAsync(ct);

        if (makeDefault)
        {
            foreach (var other in await db.TherapySettings.Where(o => o.IsDefault).ToListAsync(ct))
                other.IsDefault = false;
            settings.IsDefault = true;
            await db.SaveChangesAsync(ct);
        }

        return new Version(
            TherapySettingsMapper.ToDomainModel(settings),
            basal is null ? null : BasalScheduleMapper.ToDomainModel(basal),
            carbRatio is null ? null : CarbRatioScheduleMapper.ToDomainModel(carbRatio),
            sensitivity is null ? null : SensitivityScheduleMapper.ToDomainModel(sensitivity),
            targetRange is null ? null : TargetRangeScheduleMapper.ToDomainModel(targetRange));
    }

    private static async Task<TherapySettings> NewestAsync(NocturneDbContext db, string profileName, CancellationToken ct) =>
        TherapySettingsMapper.ToDomainModel(await db.TherapySettings.AsNoTracking()
            .Where(t => t.ProfileName == profileName)
            .OrderByDescending(t => t.Timestamp)
            .ThenByDescending(t => t.Id)
            .FirstAsync(ct));

    /// <summary>
    /// The schedules the calculations read for the profile at <paramref name="at"/>, by its name: a schedule
    /// written on its own under another correlation id is the one in force.
    /// </summary>
    private static async Task<ProfileSchedules> SchedulesAsync(
        NocturneDbContext db, string profileName, DateTime at, CancellationToken ct)
    {
        async Task<TEntity?> InForce<TEntity>() where TEntity : class, IProfileScopedEntity =>
            await db.Set<TEntity>().AsNoTracking()
                .Where(s => s.ProfileName == profileName)
                .OrderByDescending(s => s.Timestamp <= at)
                .ThenByDescending(s => s.Timestamp)
                .ThenByDescending(s => s.Id)
                .FirstOrDefaultAsync(ct);

        static List<TEntry>? Held<TEntry>(List<TEntry>? entries) => entries is { Count: > 0 } ? entries : null;

        var basal = await InForce<BasalScheduleEntity>();
        var carbRatio = await InForce<CarbRatioScheduleEntity>();
        var sensitivity = await InForce<SensitivityScheduleEntity>();
        var targetRange = await InForce<TargetRangeScheduleEntity>();
        return new ProfileSchedules(
            Held(basal is null ? null : BasalScheduleMapper.ToDomainModel(basal).Entries),
            Held(carbRatio is null ? null : CarbRatioScheduleMapper.ToDomainModel(carbRatio).Entries),
            Held(sensitivity is null ? null : SensitivityScheduleMapper.ToDomainModel(sensitivity).Entries),
            Held(targetRange is null ? null : TargetRangeScheduleMapper.ToDomainModel(targetRange).Entries));
    }

    /// <summary><paramref name="stored"/> with the schedules <paramref name="edit"/> holds in place of its own.</summary>
    private static ProfileSchedules Edited(ProfileEdit edit, ProfileSchedules stored)
    {
        static T? Entered<T>(bool sent, Func<T?> read) where T : class =>
            !sent ? null : read() ?? throw new InputRefusedException("Enter a value for each time block.");

        var basal = Entered(edit.Basal is not null, () => ScheduleInput.Basal(edit.Basal!, allowZero: true));
        var carbRatio = Entered(edit.CarbRatio is not null, () => ScheduleInput.CarbRatio(edit.CarbRatio!));
        var sensitivity = Entered(edit.Sensitivity is not null, () => ScheduleInput.Sensitivity(edit.Sensitivity!, edit.GlucoseUnits));
        var targetRange = Entered(edit.TargetRange is not null, () => ScheduleInput.Targets(edit.TargetRange!, edit.GlucoseUnits));
        if (edit.Dia is not (null or > 0 and <= InsulinActionTime.MaxEnteredHours))
            throw new InputRefusedException(
                $"The insulin action time must be greater than zero, and {InsulinActionTime.MaxEnteredHours:0} hours or less.");
        if (basal is null && carbRatio is null && sensitivity is null && targetRange is null && edit.Dia is null)
            throw new InputRefusedException("Enter at least one value to change.");

        if (sensitivity is not null)
            KeepUnchanged(sensitivity, edit, stored.Sensitivity);
        if (targetRange is not null)
            KeepUnchanged(targetRange, edit, stored.TargetRange);

        return new ProfileSchedules(
            basal ?? stored.Basal, carbRatio ?? stored.CarbRatio, sensitivity ?? stored.Sensitivity,
            targetRange ?? stored.TargetRange);
    }

    /// <summary>
    /// Gives a block whose value is the stored one as shown its stored value back: mmol/L is shown to one
    /// decimal, so a block the person did not touch would otherwise move by up to 1 mg/dL with every save.
    /// </summary>
    private static double Kept(double entered, double typed, double? stored, string glucoseUnits) =>
        stored is { } value && ProfileDecomposer.FromMgdl(value, glucoseUnits).Equals(typed) ? value : entered;

    private static void KeepUnchanged(List<ScheduleEntry> entries, ProfileEdit edit, List<ScheduleEntry>? stored)
    {
        foreach (var entry in entries)
        {
            entry.Value = Kept(
                entry.Value, edit.Sensitivity!.First(e => e.Time == entry.Time).Value!.Value,
                stored?.FirstOrDefault(e => e.Time == entry.Time)?.Value, edit.GlucoseUnits);
        }
    }

    /// <summary>As the overload for one value, and keeps the outer bounds stored with the block in force then.</summary>
    private static void KeepUnchanged(List<TargetRangeEntry> entries, ProfileEdit edit, List<TargetRangeEntry>? stored)
    {
        if (stored is null)
            return;
        foreach (var entry in entries)
        {
            var typed = edit.TargetRange!.First(e => e.Time == entry.Time);
            var same = stored.FirstOrDefault(e => e.Time == entry.Time);
            entry.Low = Kept(entry.Low, typed.Low!.Value, same?.Low, edit.GlucoseUnits);
            entry.High = Kept(entry.High, typed.High!.Value, same?.High, edit.GlucoseUnits);
            if (!ScheduleEntryTime.TryEntryAt(
                    stored, ScheduleEntryTime.SecondsOf(entry.TimeAsSeconds, entry.Time),
                    e => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), out var inForce))
                continue;
            entry.VeryLow = inForce.VeryLow;
            entry.TightLow = inForce.TightLow;
            entry.TightHigh = inForce.TightHigh;
            entry.VeryHigh = inForce.VeryHigh;
        }
    }

    /// <summary>
    /// The schedules a copy starts with, in the form the editor saves: times as HH:mm, and the earliest block,
    /// which is in force before its start too, from midnight. A carb ratio, sensitivity or target range schedule
    /// with a value of 0 or less, which an app sends for one it does not have, is left out, so the copy says it is
    /// not set.
    /// </summary>
    private static ProfileSchedules Copied(ProfileSchedules uploaded)
    {
        static void Normalize<TEntry>(
            List<TEntry> entries, Func<TEntry, int> secondsOf, Action<TEntry, string, int> setTime)
        {
            var earliest = entries.MinBy(secondsOf);
            foreach (var entry in entries)
            {
                var seconds = ReferenceEquals(entry, earliest) ? 0 : secondsOf(entry);
                setTime(entry, TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm"), seconds);
            }
        }

        static List<ScheduleEntry>? Values(List<ScheduleEntry>? entries, bool aboveZero)
        {
            if (entries is null || aboveZero && entries.Any(e => e.Value <= 0))
                return null;
            Normalize(
                entries, e => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time),
                (e, time, seconds) => (e.Time, e.TimeAsSeconds) = (time, seconds));
            return entries;
        }

        var targets = uploaded.TargetRange is { } sent && sent.All(t => t.Low > 0 && t.High > 0) ? sent : null;
        if (targets is not null)
            Normalize(
                targets, e => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time),
                (e, time, seconds) => (e.Time, e.TimeAsSeconds) = (time, seconds));
        return new ProfileSchedules(
            Values(uploaded.Basal, aboveZero: false), Values(uploaded.CarbRatio, aboveZero: true),
            Values(uploaded.Sensitivity, aboveZero: true), targets);
    }
}
