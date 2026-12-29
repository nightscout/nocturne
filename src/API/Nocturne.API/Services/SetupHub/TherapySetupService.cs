using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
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
/// The profile reviewed is the default the calculations read now
/// (<see cref="IActiveProfileResolver.GetDefaultProfileNameAsync"/>), with its settings and each schedule
/// at the version they read (<see cref="ProfileVersionCache.ActiveAt{TRecord}"/>). Where it comes from is
/// <see cref="ProfileOrigins"/>' answer.
/// </remarks>
public class TherapySetupService(
    INocturneDbContextFactory contexts,
    IActiveProfileResolver profiles,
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
        var now = time.GetUtcNow();
        var name = await profiles.GetDefaultProfileNameAsync(now.ToUnixTimeMilliseconds(), ct);
        return await ReviewAsync(name, now, ct);
    }

    private async Task<TherapyReview> ReviewAsync(string name, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.UtcDateTime;
        var settings = await ProfileVersionCache.ReadActiveAtAsync(settingsRepo, name, at, ct);
        if (settings is null)
        {
            var source = (await settingsRepo.GetProfileNamesAsync(ct)).Count == 0
                ? TherapySource.None
                : TherapySource.Unresolved;
            return new TherapyReview(source, null, null, false, null, null, null, null, null, null, null,
                TherapyUnitPlausibility.Rules);
        }

        var basal = await ProfileVersionCache.ReadActiveAtAsync(basalRepo, name, at, ct);
        var carbRatio = await ProfileVersionCache.ReadActiveAtAsync(carbRatioRepo, name, at, ct);
        var sensitivity = await ProfileVersionCache.ReadActiveAtAsync(sensitivityRepo, name, at, ct);
        var targetRange = await ProfileVersionCache.ReadActiveAtAsync(targetRangeRepo, name, at, ct);
        var inUse = await profiles.GetProfileNameAsync(now.ToUnixTimeMilliseconds(), ct);

        var origin = await origins.OfAsync(name, ct);
        await using var db = await contexts.CreateAsync(ct);
        var confirmedRevision = await db.SetupHubItems.AsNoTracking()
            .Where(i => i.ItemKey == SetupHubItemKey.Therapy)
            .Select(i => i.ConfirmedRevision)
            .FirstOrDefaultAsync(ct);
        var lastUpdated = new DateTime?[]
            { settings.Timestamp, basal?.Timestamp, carbRatio?.Timestamp, sensitivity?.Timestamp, targetRange?.Timestamp }
            .Max();

        var revision = RevisionOf(settings, basal, carbRatio, sensitivity, targetRange);
        return new TherapyReview(
            origin.Source,
            origin.SourceName,
            lastUpdated,
            string.Equals(confirmedRevision, revision, StringComparison.Ordinal),
            revision,
            string.Equals(inUse, name, StringComparison.Ordinal) ? null : ProfileDisplayName.Of(inUse),
            settings, basal, carbRatio, sensitivity, targetRange,
            TherapyUnitPlausibility.Rules);
    }

    /// <summary>Writes a stored infinity by its name; the serializer throws on one otherwise.</summary>
    private static readonly JsonSerializerOptions RevisionJson =
        new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <remarks>
    /// Stored with a confirmation, so a change to what it is made from, or to how a schedule entry is written as
    /// JSON, asks every owner to confirm again.
    /// </remarks>
    private static string RevisionOf(
        TherapySettings settings,
        BasalSchedule? basal,
        CarbRatioSchedule? carbRatio,
        SensitivitySchedule? sensitivity,
        TargetRangeSchedule? targetRange) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            settings.Id,
            settings.ProfileName,
            settings.Units,
            settings.Dia,
            settings.Timezone,
            Basal = basal?.Entries,
            CarbRatio = carbRatio?.Entries,
            Sensitivity = sensitivity?.Entries,
            TargetRange = targetRange?.Entries,
        }, RevisionJson)))[..32];

    public async Task<TherapyReview> ConfirmAsync(string revision, CancellationToken ct)
    {
        var review = await GetReviewAsync(ct);
        if (review.Source is not (TherapySource.Synced or TherapySource.Imported))
            throw new ConflictRefusedException("There is no synced or imported profile to confirm.");
        if (!string.Equals(review.Revision, revision, StringComparison.Ordinal))
            throw new ConflictRefusedException("These settings changed after they were shown. Check them again.");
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
        item.ConfirmedRevision = revision;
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

        var created = await handEntered.EnterFirstAsync(schedules, (await patientRecords.GetAsync(ct))?.Timezone, ct);
        return await ReviewAsync(created.ProfileName, time.GetUtcNow(), ct);
    }
}
