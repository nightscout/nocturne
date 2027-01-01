using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>
/// What a person typed in place of the values of a listed schedule; the one its kind does not have is null.
/// <paramref name="OthersAreRight"/> says that a sensitivity they left as it was is mg/dL. No target in doubt is.
/// </summary>
public sealed record RawMmolCorrection(
    string GlucoseUnits,
    IReadOnlyList<TherapyEntryInput>? Sensitivity,
    IReadOnlyList<TargetEntryInput>? TargetRange,
    bool OthersAreRight);

/// <summary>
/// Finds the target and sensitivity schedules in force now that can hold mmol/L values, which every reader takes as
/// mg/dL, and takes a person's answer to them.
/// </summary>
public interface IRawMmolProfileDetector
{
    /// <summary>The schedules in doubt of the profiles the tenant has now, by profile, its target first.</summary>
    Task<IReadOnlyList<RawMmolSchedule>> DetectAsync(CancellationToken ct = default);

    /// <summary>Whether a schedule in force of the profile is in doubt, also of a profile the tenant's newest settings no longer hold.</summary>
    Task<bool> IsInDoubtAsync(string profileName, CancellationToken ct = default);

    /// <summary>
    /// Records that the values of a listed schedule are right, or writes <paramref name="correction"/> in their place.
    /// Either way they are not listed again.
    /// </summary>
    /// <exception cref="ConflictRefusedException">The schedule is not listed with these values.</exception>
    /// <exception cref="InputRefusedException">The correction is empty, incomplete or malformed, or leaves a value in doubt.</exception>
    Task AnswerAsync(Guid id, string revision, RawMmolCorrection? correction, CancellationToken ct = default);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// A target is in doubt when a value is in <see cref="MmolTherapyBand"/>. A sensitivity in the band is when it is too low
/// for a mg/dL one, or when something speaks for mmol/L: a target in the band beside it, now or in an earlier version
/// that held the same sensitivity, a target a person had to answer for, or the label of an import that did not convert
/// on settings that have no target.
/// A sensitivity from 9 up beside a right target is a mg/dL one.
/// </para>
/// <para>
/// Values a person answered for (<see cref="CheckedTherapyValues"/>) are not in doubt, in whichever schedule of the
/// tenant they are, since an app can upload the same settings as a new version each day. An answer from before the mark
/// covered it is the <see cref="IsfIsMgdlKey"/> key on the settings row.
/// </para>
/// </remarks>
internal sealed class RawMmolProfileDetector(
    INocturneDbContextFactory contexts,
    ProfileStoreTimelineSource stores,
    ITherapySettingsRepository settingsRepo,
    ISensitivityScheduleRepository sensitivityRepo,
    ITargetRangeScheduleRepository targetRepo,
    ITenantOwnerResolver owners,
    IInAppNotificationService notifications,
    TimeProvider time,
    IRecordChangePublisher? changes = null) : IRawMmolProfileDetector
{
    private const string IsfIsMgdlKey = "isfIsMgdl";

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawMmolSchedule>> DetectAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var timeline = await stores.GetAsync(ct);
        var listed = new List<RawMmolSchedule>();
        var names = timeline.Names
            .Concat(await targetRepo.GetProfileNamesAsync(ct))
            .Concat(await sensitivityRepo.GetProfileNamesAsync(ct))
            .Distinct(StringComparer.Ordinal);
        foreach (var name in names.Where(name => timeline.StoreFor(name, now) == name).Order(StringComparer.Ordinal))
            listed.AddRange(await InDoubtAsync(name, ct));
        return listed;
    }

    /// <inheritdoc />
    public async Task<bool> IsInDoubtAsync(string profileName, CancellationToken ct = default) =>
        (await InDoubtAsync(profileName, ct)).Count > 0;

    /// <inheritdoc />
    public async Task AnswerAsync(Guid id, string revision, RawMmolCorrection? correction, CancellationToken ct = default)
    {
        if ((await DetectAsync(ct)).FirstOrDefault(s => s.Id == id && s.Revision == revision) is not { } listed)
            throw Changed();

        var written = listed.Kind == RawMmolScheduleKind.TargetRange
            ? await WriteAsync<TargetRangeScheduleEntity, TargetRangeSchedule, TargetRangeEntry>(
                listed, "target_range_schedules", TargetRangeScheduleMapper.ToDomainModel, TargetRangeScheduleMapper.UpdateEntity,
                schedule => schedule.Entries,
                schedule =>
                {
                    var shown = ScheduleEntryTime.DayFromMidnight(schedule.Entries);
                    schedule.Entries = ScheduleInput.CorrectedTargets(correction!.TargetRange, shown, correction.GlucoseUnits);
                    if (InBand(schedule))
                        throw new InputRefusedException("Some targets still look like mmol/L. Correct each time block.");
                }, correction, ct)
            : await WriteAsync<SensitivityScheduleEntity, SensitivitySchedule, ScheduleEntry>(
                listed, "sensitivity_schedules", SensitivityScheduleMapper.ToDomainModel, SensitivityScheduleMapper.UpdateEntity,
                schedule => schedule.Entries,
                schedule =>
                {
                    var shown = ScheduleEntryTime.DayFromMidnight(schedule.Entries);
                    schedule.Entries = ScheduleInput.CorrectedSensitivity(correction!.Sensitivity, shown, correction.GlucoseUnits);
                    if (!correction.OthersAreRight && schedule.Entries.Any(e => MmolTherapyBand.Holds(e.Value) && IsAsShown(e, shown, correction.GlucoseUnits)))
                        throw new InputRefusedException(
                            "Some values still look like mmol/L. Correct each time block, or say that the values you did not change are right.");
                }, correction, ct);
        if (changes is not null)
            await changes.PublishAsync(new RecordsChanged([written]), CancellationToken.None);

        if ((await DetectAsync(ct)).Count == 0)
            await ClearNoticeAsync(ct);
    }

    /// <summary>
    /// Writes one answer in one transaction. The row is locked before it is compared with what was shown, so an app or
    /// another person that writes at the same time is neither confirmed unseen nor written over.
    /// </summary>
    /// <param name="listed">The schedule as it was shown.</param>
    /// <param name="table">The table of <typeparamref name="TEntity"/>.</param>
    /// <param name="read">Maps the row to its record.</param>
    /// <param name="write">Maps the record back onto the row.</param>
    /// <param name="entriesOf">The time blocks of the record.</param>
    /// <param name="correct">Puts the typed values in.</param>
    /// <param name="correction">What was typed; null when the values are right.</param>
    /// <param name="ct">Cancels the write.</param>
    private async Task<RecordTypeChange> WriteAsync<TEntity, TRecord, TEntry>(
        RawMmolSchedule listed, string table, Func<TEntity, TRecord> read, Action<TEntity, TRecord> write,
        Func<TRecord, List<TEntry>> entriesOf, Action<TRecord> correct, RawMmolCorrection? correction, CancellationToken ct)
        where TEntity : V4TimeSeriesEntityBase
        where TRecord : V4RecordBase
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync(
                $"SELECT 1 FROM {table} WHERE tenant_id = {{0}} AND id = {{1}} FOR UPDATE", [db.TenantId, listed.Id], token);
            var row = await db.Set<TEntity>().FirstOrDefaultAsync(s => s.Id == listed.Id, token);
            var schedule = row is null ? null : read(row);
            if (schedule is null || CheckedTherapyValues.Holds(schedule) || RevisionOf(entriesOf(schedule)) != listed.Revision)
                throw Changed();

            if (correction is not null)
                correct(schedule);
            CheckedTherapyValues.Mark(schedule);
            write(row!, schedule);
            await db.SaveChangesAsync(token);
            return new RecordTypeChange(typeof(TRecord), WriteOrigin.Live, [], [read(row!)], []);
        }, standsWithoutCheck: _ => false, ct: ct);
    }

    private static ConflictRefusedException Changed() =>
        new("These settings changed after they were shown. Check them again.");

    /// <summary>
    /// Whether a typed block holds what was shown for its time, so nobody corrected it. A correction of only some blocks
    /// would look like an answer for all of them.
    /// </summary>
    private static bool IsAsShown(ScheduleEntry typed, List<ScheduleEntry> shown, string units) =>
        ScheduleEntryTime.TryEntryAt(shown, typed.TimeAsSeconds!.Value, e => e.TimeAsSeconds!.Value, out var before)
        && ProfileDecomposer.FromMgdl(before.Value, units).Equals(ProfileDecomposer.FromMgdl(typed.Value, units));

    /// <summary>Takes the notice of <see cref="RawMmolProfileNotifier"/> out of the owner's bell once nothing is in doubt.</summary>
    private async Task ClearNoticeAsync(CancellationToken ct)
    {
        Guid tenantId;
        await using (var db = await contexts.CreateAsync(ct))
            tenantId = db.TenantId;
        await RawMmolProfileNotifier.ClearAsync(owners, notifications, tenantId, ct);
    }

    private async Task<List<RawMmolSchedule>> InDoubtAsync(string name, CancellationToken ct)
    {
        var at = time.GetUtcNow().UtcDateTime;
        var target = await InForceAsync(targetRepo, name, at, ct);
        var sensitivity = await InForceAsync(sensitivityRepo, name, at, ct);
        var listed = new List<RawMmolSchedule>();

        if (target is not null && InBand(target) && !await IsAnsweredAsync(target, ct))
            listed.Add(new RawMmolSchedule
            {
                Kind = RawMmolScheduleKind.TargetRange,
                Id = target.Id,
                ProfileName = name,
                Revision = RevisionOf(target.Entries),
                Entries = [.. ScheduleEntryTime.DayFromMidnight(target.Entries)
                    .Select(e => new RawMmolScheduleEntry { Time = e.Time, Low = e.Low, High = e.High })],
            });

        if (sensitivity is not null && sensitivity.Entries.Any(e => MmolTherapyBand.Holds(e.Value))
            && await CanBeMmolAsync(sensitivity, target, at, ct) && !await IsAnsweredAsync(sensitivity, at, ct))
            listed.Add(new RawMmolSchedule
            {
                Kind = RawMmolScheduleKind.Sensitivity,
                Id = sensitivity.Id,
                ProfileName = name,
                Revision = RevisionOf(sensitivity.Entries),
                Entries = [.. ScheduleEntryTime.DayFromMidnight(sensitivity.Entries)
                    .Select(e => new RawMmolScheduleEntry { Time = e.Time, Value = e.Value })],
            });
        return listed;
    }

    private async Task<bool> CanBeMmolAsync(
        SensitivitySchedule sensitivity, TargetRangeSchedule? target, DateTime at, CancellationToken ct)
    {
        if (sensitivity.Entries.Any(e => MmolTherapyBand.Holds(e.Value) && e.Value < MmolTherapyBand.LowestMgdlSensitivity))
            return true;
        if (target is null || target.Entries.All(e => e is { Low: 0, High: 0 }))
        {
            // The label an import wrote without converting: the old one of Glooko mg/dL, any other mmol/L.
            var unit = GlucoseUnits.Parse((await InForceAsync(settingsRepo, sensitivity.ProfileName, at, ct))?.Units);
            return unit == (sensitivity.DataSource == DataSources.GlookoConnector ? GlucoseUnit.MgDl : GlucoseUnit.Mmol);
        }

        if (InBand(target) || CheckedTherapyValues.Holds(target))
            return true;

        var entries = JsonSerializer.Serialize(sensitivity.Entries);
        await using var db = await contexts.CreateAsync(ct);
        var beside = await db.SensitivitySchedules.AsNoTracking()
            .Where(s => s.ProfileName == sensitivity.ProfileName && s.EntriesJson == entries)
            .Join(db.TargetRangeSchedules, s => new { s.ProfileName, s.Timestamp }, t => new { t.ProfileName, t.Timestamp }, (_, t) => t)
            .Select(t => new
            {
                t.EntriesJson,
                Checked = t.AdditionalPropertiesJson != null && EF.Functions.JsonExists(t.AdditionalPropertiesJson, CheckedTherapyValues.Key),
            })
            .Distinct()
            .ToListAsync(ct);
        return beside.Any(t => t.Checked || InBand(TargetRangeScheduleMapper.ToDomainModel(new TargetRangeScheduleEntity { EntriesJson = t.EntriesJson })));
    }

    /// <summary>The version the calculations read, which is one that starts later when none started yet.</summary>
    private static async Task<TRecord?> InForceAsync<TRecord>(
        IProfileScopedRepository<TRecord> repo, string name, DateTime at, CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped =>
        await repo.GetActiveAtAsync(name, at, ct) ?? await ProfileVersionCache.ReadActiveAtAsync(repo, name, at, ct);

    private static bool InBand(TargetRangeSchedule target) =>
        target.Entries.Any(e => MmolTherapyBand.Holds(e.Low) || MmolTherapyBand.Holds(e.High));

    private async Task<bool> IsAnsweredAsync(TargetRangeSchedule target, CancellationToken ct)
    {
        if (CheckedTherapyValues.Holds(target))
            return true;
        await using var db = await contexts.CreateAsync(ct);
        return (await AnsweredAsync(db.TargetRangeSchedules, ct))
            .Any(s => ValuesOf(TargetRangeScheduleMapper.ToDomainModel(s)).SequenceEqual(ValuesOf(target)));
    }

    private async Task<bool> IsAnsweredAsync(SensitivitySchedule sensitivity, DateTime at, CancellationToken ct)
    {
        if (CheckedTherapyValues.Holds(sensitivity)
            || (await InForceAsync(settingsRepo, sensitivity.ProfileName, at, ct))?.AdditionalProperties?.ContainsKey(IsfIsMgdlKey) == true)
            return true;
        await using var db = await contexts.CreateAsync(ct);
        return (await AnsweredAsync(db.SensitivitySchedules, ct))
            .Any(s => SameValues(SensitivityScheduleMapper.ToDomainModel(s), sensitivity));
    }

    private static Task<List<TEntity>> AnsweredAsync<TEntity>(IQueryable<TEntity> schedules, CancellationToken ct)
        where TEntity : V4TimeSeriesEntityBase =>
        schedules.AsNoTracking()
            .Where(s => s.AdditionalPropertiesJson != null && EF.Functions.JsonExists(s.AdditionalPropertiesJson, CheckedTherapyValues.Key))
            .ToListAsync(ct);

    private static IEnumerable<(int, double, double)> ValuesOf(TargetRangeSchedule schedule) =>
        ScheduleEntryTime.DayFromMidnight(schedule.Entries).Select(e => (e.TimeAsSeconds!.Value, e.Low, e.High));

    private static bool SameValues(SensitivitySchedule a, SensitivitySchedule b) =>
        ScheduleEntryTime.DayFromMidnight(a.Entries).Select(e => (e.TimeAsSeconds, e.Value))
            .SequenceEqual(ScheduleEntryTime.DayFromMidnight(b.Entries).Select(e => (e.TimeAsSeconds, e.Value)));

    private static string RevisionOf<TEntry>(List<TEntry> entries) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)))[..32];
}
