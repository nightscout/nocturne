using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.SetupHub;

/// <inheritdoc />
/// <remarks>
/// The profile reviewed is the one the profile page opens on: the default row, else the newest
/// document row, by its newest version and with each schedule the newest for its name. Where it comes from
/// is <see cref="ProfileOrigins"/>' answer.
/// </remarks>
public class TherapySetupService(
    INocturneDbContextFactory contexts,
    ITherapySettingsRepository settingsRepo,
    IBasalScheduleRepository basalRepo,
    ICarbRatioScheduleRepository carbRatioRepo,
    ISensitivityScheduleRepository sensitivityRepo,
    ITargetRangeScheduleRepository targetRangeRepo,
    IPatientRecordRepository patientRecords,
    IProfileOrigins origins,
    IHandEnteredProfiles handEntered,
    TimeProvider time) : ITherapySetupService
{
    public async Task<TherapyReview> GetReviewAsync(CancellationToken ct)
    {
        var reviewed = (await settingsRepo.GetDefaultsAsync(ct)).FirstOrDefault()
            ?? await settingsRepo.GetNewestDocumentRowAsync(ct);
        if (reviewed is null)
            return new TherapyReview(TherapySource.None, null, null, false, null, null, null, null, null,
                TherapyUnitPlausibility.Rules);

        var now = time.GetUtcNow().UtcDateTime;
        var name = reviewed.ProfileName;
        var settings = (await settingsRepo.GetNewestByProfileNamesAsync([name], ct)).FirstOrDefault() ?? reviewed;
        var basal = await basalRepo.GetActiveAtAsync(name, now, ct);
        var carbRatio = await carbRatioRepo.GetActiveAtAsync(name, now, ct);
        var sensitivity = await sensitivityRepo.GetActiveAtAsync(name, now, ct);
        var targetRange = await targetRangeRepo.GetActiveAtAsync(name, now, ct);

        var origin = await origins.OfAsync(name, ct);
        await using var db = await contexts.CreateAsync(ct);
        var confirmedId = await db.SetupHubItems.AsNoTracking()
            .Where(i => i.ItemKey == SetupHubItemKey.Therapy)
            .Select(i => i.ConfirmedRecordId)
            .FirstOrDefaultAsync(ct);
        var lastUpdated = new DateTime?[]
            { settings.Timestamp, basal?.Timestamp, carbRatio?.Timestamp, sensitivity?.Timestamp, targetRange?.Timestamp }
            .Max();

        return new TherapyReview(
            origin.Source,
            origin.SourceName,
            lastUpdated,
            confirmedId == settings.Id,
            settings, basal, carbRatio, sensitivity, targetRange,
            TherapyUnitPlausibility.Rules);
    }

    public async Task<TherapyReview> ConfirmAsync(CancellationToken ct)
    {
        var review = await GetReviewAsync(ct);
        if (review.Source is not (TherapySource.Synced or TherapySource.Imported))
            throw new ConflictRefusedException("There is no synced or imported profile to confirm.");
        if (review.Confirmed)
            return review;

        await using var db = await contexts.CreateAsync(ct);
        var item = await db.SetupHubItems.FirstOrDefaultAsync(i => i.ItemKey == SetupHubItemKey.Therapy, ct);
        if (item is null)
        {
            item = new SetupHubItemEntity { Id = Guid.CreateVersion7(), ItemKey = SetupHubItemKey.Therapy };
            db.SetupHubItems.Add(item);
        }
        item.ConfirmedRecordId = review.Settings!.Id;
        await db.SaveChangesAsync(ct);
        return review with { Confirmed = true };
    }

    public async Task<TherapyReview> EnterAsync(
        string glucoseUnits,
        IReadOnlyList<TherapyEntryInput> basal,
        IReadOnlyList<TherapyEntryInput> carbRatio,
        IReadOnlyList<TherapyEntryInput> sensitivity,
        IReadOnlyList<TargetEntryInput> targetRange,
        int? carbsHr,
        CancellationToken ct)
    {
        var schedules = new ProfileSchedules(
            ScheduleInput.Basal(basal, allowZero: false),
            ScheduleInput.CarbRatio(carbRatio),
            ScheduleInput.Sensitivity(sensitivity, glucoseUnits),
            ScheduleInput.Targets(targetRange, glucoseUnits));
        if (carbsHr is <= 0)
            throw new InputRefusedException("Carbs absorbed per hour needs a value above zero.");
        var noSchedule = schedules is { Basal: null, CarbRatio: null, Sensitivity: null, TargetRange: null };
        if (noSchedule && carbsHr is null)
            throw new InputRefusedException("Enter at least one schedule or the carbs absorbed per hour.");

        if ((await GetReviewAsync(ct)).Source != TherapySource.None)
            throw new ConflictRefusedException("A therapy profile already exists.");

        if (carbsHr is not null)
            await patientRecords.SetCarbAbsorptionRateAsync(carbsHr, ct);
        if (noSchedule)
            return await GetReviewAsync(ct);

        await handEntered.EnterFirstAsync(schedules, (await patientRecords.GetAsync(ct))?.Timezone, ct);
        return await GetReviewAsync(ct);
    }
}
