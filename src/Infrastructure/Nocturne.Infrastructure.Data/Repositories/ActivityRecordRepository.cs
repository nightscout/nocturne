using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IActivityRecordRepository"/> over <see cref="NocturneDbContext"/>, one context of the
/// scope's reader per call.
/// </summary>
public sealed class ActivityRecordRepository(INocturneDbContextFactory contexts, TimeProvider time)
    : IActivityRecordRepository
{
    private static readonly List<string> ActivityCategoryNames =
        ActivityStateSpanMapper.ActivityCategories.Select(c => c.ToString()).ToList();

    /// <inheritdoc />
    /// <remarks>
    /// Each record is matched to its row as every writer of these tables matches it
    /// (<see cref="HealthSeriesUpsertPlan{TEntity}"/>), then one save writes both tables. The round trips do not
    /// grow with the batch.
    /// </remarks>
    public Task<ActivitySeriesWrites> WriteHealthSeriesAsync(
        IReadOnlyList<(int Index, HeartRate Record)> heartRates,
        IReadOnlyList<(int Index, StepCount Record)> stepCounts,
        CancellationToken ct = default) =>
        OverlappingInsert.AgainAsync(
            () => PersonEdits.AgainAsync<HeartRateEntity, ActivitySeriesWrites>(() => WriteOnceAsync(heartRates, stepCounts, ct)));

    private async Task<ActivitySeriesWrites> WriteOnceAsync(
        IReadOnlyList<(int Index, HeartRate Record)> heartRates,
        IReadOnlyList<(int Index, StepCount Record)> stepCounts,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var heartRatePlan = await HealthSeriesUpsertPlan.CreateAsync(
            db, heartRates.Select(h => h.Record), HeartRateMapper.ToEntity, HeartRateMapper.UpdateEntity, h => h.Timestamp.ToMills(), ct);
        var stepCountPlan = await HealthSeriesUpsertPlan.CreateAsync(
            db, stepCounts.Select(s => s.Record), StepCountMapper.ToEntity, StepCountMapper.UpdateEntity, s => s.Timestamp.ToMills(), ct);

        db.HeartRates.AddRange(heartRatePlan.Inserted);
        db.StepCounts.AddRange(stepCountPlan.Inserted);
        if (heartRatePlan.Writes.Any(w => w.Outcome != UpsertOutcome.Unchanged)
            || stepCountPlan.Writes.Any(w => w.Outcome != UpsertOutcome.Unchanged))
            await db.WriteWithHistoryClampLiftedAsync(async token => await db.SaveChangesAsync(token), ct);

        return new ActivitySeriesWrites(
            Written(heartRatePlan, heartRates, HeartRateMapper.ToDomainModel),
            Written(stepCountPlan, stepCounts, StepCountMapper.ToDomainModel));
    }

    /// <inheritdoc />
    /// <remarks>A stored block counts as a user tombstone (<see cref="RecreationBlockStore"/>), as the write path counts it.</remarks>
    public async Task<bool> IsDeletedByUserAsync(string id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);

        return await db.UserTombstones<StateSpanEntity>()
                .Where(s => ActivityCategoryNames.Contains(s.Category))
                .AnyAsync(RecordIdKey.MatchingLegacy<StateSpanEntity>(id), ct)
            || await db.UserTombstones<SleepSessionEntity>()
                .Where(s => s.Source == ActivityStateSpanMapper.StoredSleepSessionSource)
                .AnyAsync(RecordIdKey.Matching<SleepSessionEntity>(id), ct)
            || await db.UserTombstones<HeartRateEntity>().AnyAsync(RecordIdKey.Matching<HeartRateEntity>(id), ct)
            || await db.UserTombstones<StepCountEntity>().AnyAsync(RecordIdKey.Matching<StepCountEntity>(id), ct)
            || await IsHeldAsync<StateSpanEntity>(db, RecreationBlockKind.LegacyId, id, ct)
            || await IsHeldAsync<SleepSessionEntity>(
                db, RecreationBlockKind.OriginalId, id, ct, from: ActivityStateSpanMapper.StoredSleepSessionSource)
            || await IsHeldAsync<HeartRateEntity>(db, RecreationBlockKind.OriginalId, id, ct)
            || await IsHeldAsync<StepCountEntity>(db, RecreationBlockKind.OriginalId, id, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Read past the history clamp, as <see cref="SleepSessionRepository.UpsertSessionAsync"/> reads the rows it
    /// matches: a session deleted before a clamped writer's window still refuses it, and a live one there does not.
    /// </remarks>
    public async Task<bool> IsSleepDeletedByUserAsync(string id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var named = RecordIdKey.Matching<SleepSessionEntity>(id);

        return await db.WriteWithHistoryClampLiftedAsync(
            async token =>
                (await db.UserTombstones<SleepSessionEntity>().AnyAsync(named, token)
                    || await IsHeldAsync<SleepSessionEntity>(db, RecreationBlockKind.OriginalId, id, token))
                && !await db.SleepSessions
                    .Where(s => s.Source == ActivityStateSpanMapper.StoredSleepSessionSource)
                    .AnyAsync(named, token),
            ct);
    }

    /// <summary>
    /// Whether a block of <typeparamref name="TEntity"/>'s table, of a row from <paramref name="from"/> when it is given,
    /// holds <paramref name="id"/> as <paramref name="kind"/> or as the row id derived from it.
    /// </summary>
    private static async Task<bool> IsHeldAsync<TEntity>(
        NocturneDbContext db, string kind, string id, CancellationToken ct, string? from = null)
        where TEntity : class
    {
        return await AnyAsync(kind, id)
            || await AnyAsync(RecreationBlockKind.Id, RecordIdKey.ParseIdToGuid(id).ToString());

        async Task<bool> AnyAsync(string keyKind, string key) =>
            (from is null
                ? await db.HeldKeysAsync<TEntity>(keyKind, [key], ct)
                : await db.HeldKeysFromAsync<TEntity>(keyKind, [key], from, ct)).Count > 0;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Soft-deletes, as <see cref="HealthSeriesRepository{TModel,TEntity}.DeleteAsync"/> does: the
    /// tombstone a user's delete leaves is what keeps a connector resync from bringing the record back
    /// (<see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>).
    /// </remarks>
    public Task<int> DeleteByLegacyIdAsync(string legacyId, CancellationToken ct = default) =>
        PersonEdits.AgainAsync<HeartRateEntity, int>(() => DeleteOnceAsync(legacyId, ct));

    private async Task<int> DeleteOnceAsync(string legacyId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var deleted = 0;
        var now = time.GetUtcNow().UtcDateTime;

        var heartRate = await db.HeartRates.FirstOrDefaultAsync(RecordIdKey.Matching<HeartRateEntity>(legacyId), ct);
        if (heartRate != null)
        {
            heartRate.DeletedAt = now;
            deleted++;
        }

        var stepCount = await db.StepCounts.FirstOrDefaultAsync(RecordIdKey.Matching<StepCountEntity>(legacyId), ct);
        if (stepCount != null)
        {
            stepCount.DeletedAt = now;
            deleted++;
        }

        if (deleted > 0)
            await db.SaveChangesAsync(ct);

        return deleted;
    }

    /// <summary>The committed rows of <paramref name="plan"/> as their models, by the batch index each record came with.</summary>
    private static ActivitySeriesWrite<TModel> Written<TModel, TEntity>(
        HealthSeriesUpsertPlan<TEntity> plan, IReadOnlyList<(int Index, TModel Record)> sent, Func<TEntity, TModel> toDomain)
        where TEntity : class
    {
        return new(
            [.. plan.DeletedByUser.Select(position => sent[position].Index)],
            [.. plan.RefusedMoves.Select(position => sent[position].Index)],
            With(UpsertOutcome.Created), With(UpsertOutcome.Updated), With(UpsertOutcome.Unchanged));

        List<(int Index, TModel Record)> With(UpsertOutcome outcome) =>
            [.. plan.Writes.Where(w => w.Outcome == outcome).Select(w => (sent[w.Position].Index, toDomain(w.Answer)))];
    }
}
