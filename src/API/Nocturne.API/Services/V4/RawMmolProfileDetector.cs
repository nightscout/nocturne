using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>What a person typed in place of the values of a listed schedule; the one its kind does not have is null.</summary>
public sealed record RawMmolCorrection(
    string GlucoseUnits,
    IReadOnlyList<TherapyEntryInput>? Sensitivity,
    IReadOnlyList<TargetEntryInput>? TargetRange);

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
    /// <exception cref="InputRefusedException">The correction is empty, incomplete or malformed.</exception>
    Task AnswerAsync(Guid id, string revision, RawMmolCorrection? correction, CancellationToken ct = default);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// A target is in doubt when a value is in <see cref="MmolTherapyBand"/>. A sensitivity in the band is when it is too low
/// for a mg/dL one, or when something speaks for mmol/L: a target in the band beside it, now or in an earlier version
/// that held the same sensitivity, a target a person had to correct, or settings labelled mmol/L that have no target.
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
    TimeProvider time) : IRawMmolProfileDetector
{
    private const string IsfIsMgdlKey = "isfIsMgdl";

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawMmolSchedule>> DetectAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var timeline = await stores.GetAsync(ct);
        var listed = new List<RawMmolSchedule>();
        foreach (var name in timeline.Names.Where(name => timeline.Holds(name, now)).Order(StringComparer.Ordinal))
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
            throw new ConflictRefusedException("These settings changed after they were shown. Check them again.");

        if (listed.Kind == RawMmolScheduleKind.TargetRange)
        {
            var schedule = (await targetRepo.GetByIdAsync(id, ct))!;
            if (correction is not null)
                schedule.Entries = ScheduleInput.CorrectedTargets(correction.TargetRange, schedule.Entries, correction.GlucoseUnits);
            CheckedTherapyValues.Mark(schedule);
            await targetRepo.UpdateAsync(id, schedule, WriteOrigin.Live, ct);
        }
        else
        {
            var schedule = (await sensitivityRepo.GetByIdAsync(id, ct))!;
            if (correction is not null)
                schedule.Entries = ScheduleInput.CorrectedSensitivity(correction.Sensitivity, schedule.Entries, correction.GlucoseUnits);
            CheckedTherapyValues.Mark(schedule);
            await sensitivityRepo.UpdateAsync(id, schedule, WriteOrigin.Live, ct);
        }

        if ((await DetectAsync(ct)).Count == 0)
            await ClearNoticeAsync(ct);
    }

    /// <summary>Takes the notice of <see cref="RawMmolProfileNotifier"/> out of the owner's bell once nothing is in doubt.</summary>
    private async Task ClearNoticeAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await owners.GetOwnerSubjectIdAsync(db.TenantId, ct) is { } owner)
            await notifications.ArchiveBySourceAsync(
                owner, InAppNotificationType.ProfileRawMmolValues, db.TenantId.ToString(), NotificationArchiveReason.Completed, ct);
    }

    private async Task<List<RawMmolSchedule>> InDoubtAsync(string name, CancellationToken ct)
    {
        var at = time.GetUtcNow().UtcDateTime;
        var target = await targetRepo.GetActiveAtAsync(name, at, ct);
        var sensitivity = await sensitivityRepo.GetActiveAtAsync(name, at, ct);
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
            return GlucoseUnits.Parse((await settingsRepo.GetActiveAtAsync(sensitivity.ProfileName, at, ct))?.Units) == GlucoseUnit.Mmol;
        if (InBand(target) || CheckedTherapyValues.Holds(target))
            return true;

        var earlier = (await sensitivityRepo.GetByProfileNameAsync(sensitivity.ProfileName, ct))
            .Where(s => SameValues(s, sensitivity))
            .Select(s => s.Timestamp)
            .ToHashSet();
        return (await targetRepo.GetByProfileNameAsync(sensitivity.ProfileName, ct))
            .Any(t => earlier.Contains(t.Timestamp) && InBand(t));
    }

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
            || (await settingsRepo.GetActiveAtAsync(sensitivity.ProfileName, at, ct))?.AdditionalProperties?.ContainsKey(IsfIsMgdlKey) == true)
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
