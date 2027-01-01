using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <inheritdoc cref="IDoubledMealRepair"/>
/// <remarks>
/// <para>
/// The rows do not say that their writer was limited, so a copy is proven by what it is. Its carbs have the time, the
/// amount, the fat and the protein of the carbs stored first at that moment, which belong to a bolus. They were stored more
/// than 24 hours after the meal, when a limited writer no longer sees it, and more than <see cref="AnotherUpload"/> after
/// the first, so the two are not one late upload. No import or connector wrote either. The writer of the copy, when it is
/// known, is a credential that is limited to 24 hours now. The amounts are compared as stored, so a copy with a changed
/// amount stays.
/// </para>
/// <para>
/// A bolus belongs to carbs that share its correlation id, or that name it as the meal they were split from
/// (<see cref="PreBolusSplit.MealIdField"/>). A copy that brought a bolus of its own is proven only when that
/// is one bolus, of the time, the units and the insulin of a bolus of the first meal, stored in the copy's upload by the
/// copy's writer, and of no other carbs. It is deleted with the carbs. Any other bolus keeps the whole copy. A copy that
/// brought none is proven only in the group, or under the key, of the first meal's bolus: other carbs alone can be food
/// that a person logged late.
/// </para>
/// <para>
/// These copies stay too: one with a bolus calculation that has carbs, which v1 would go on serving; one with food, or an
/// injection site, recorded on it; and one whose duplicate group has another live row, which the delete would only bring
/// forward. A note that a deleted copy brought stays, and v1 serves it alone.
/// </para>
/// <para>
/// The delete holds as a person's does, so an upload of the same copy does not store it again. A copy stored under the
/// key of the first meal's own bolus is not held: that would refuse every later edit of the meal, and an upload under that
/// key finds the first carbs in the bolus's group.
/// </para>
/// </remarks>
public sealed class DoubledMealRepair(INocturneDbContextFactory contexts) : IDoubledMealRepair
{
    /// <summary>How far apart two rows are stored to be of two uploads: a late backlog goes up in many pages.</summary>
    private const string AnotherUpload = "interval '1 hour'";

    /// <summary>How far apart the halves of one meal are stored by the upload that brought both.</summary>
    private const string OneUpload = "interval '5 minutes'";

    /// <summary>The times of tenant <c>{0}</c> at which a copy can be.</summary>
    private static readonly string MomentsSql = LiveRows.Expand($"""
        SELECT c."timestamp" AS "Value"
        FROM carb_intakes c
        WHERE LIVE_ROWS(c) AND NOT c.is_duplicate AND c.carbs > 0
        GROUP BY c."timestamp", c.carbs, c.fat_grams, c.protein_grams
        HAVING max(c.sys_created_at) > c."timestamp" + interval '24 hours'
           AND max(c.sys_created_at) > min(c.sys_created_at) + {AnotherUpload}
        """, "{0}", "c");

    /// <summary>Locks the live carbs of tenant <c>{0}</c> at the time <c>{1}</c>.</summary>
    private static readonly string LockCarbsSql = LiveRows.Expand("""
        SELECT c.id FROM carb_intakes c WHERE LIVE_ROWS(c) AND c."timestamp" = {1} ORDER BY c.id FOR UPDATE
        """, "{0}", "c");

    /// <summary>Locks the live boluses that belong to the carbs <see cref="LockCarbsSql"/> locks.</summary>
    private static readonly string LockBolusesSql = LiveRows.Expand("""
        SELECT b.id FROM boluses b
        WHERE LIVE_ROWS(b) AND b.id IN (
            SELECT d.id FROM carb_intakes c JOIN boluses d ON d.correlation_id = c.correlation_id
            WHERE LIVE_ROWS(c) AND LIVE_ROWS(d) AND c."timestamp" = {1}
            UNION
            SELECT d.id FROM carb_intakes c
            JOIN boluses d ON d.legacy_id IN (c.additional_properties ->> 'preBolusMealId', lower(c.additional_properties ->> 'preBolusMealId'))
            WHERE LIVE_ROWS(c) AND LIVE_ROWS(d) AND c."timestamp" = {1})
        ORDER BY b.id FOR UPDATE
        """, "{0}", "b", "c", "d");

    /// <summary>
    /// The proven copies of tenant <c>{0}</c> at the time <c>{1}</c>, but for the other rows of their duplicate groups.
    /// </summary>
    private static readonly string CopiesSql = LiveRows.Expand($$"""
        WITH twins AS MATERIALIZED (
            SELECT t.* FROM (
                SELECT c.id, c.tenant_id, c."timestamp", c.correlation_id, c.legacy_id, c.data_source, c.sys_created_at, c.writer_grant_id,
                       c.additional_properties ->> 'preBolusMealId' AS meal_id,
                       first_value(c.id) OVER moment AS first_id,
                       count(*) OVER (PARTITION BY c."timestamp", c.carbs, c.fat_grams, c.protein_grams) AS held
                FROM carb_intakes c
                WHERE LIVE_ROWS(c) AND NOT c.is_duplicate AND c.carbs > 0
                  AND c."timestamp" = {1}
                WINDOW moment AS (
                    PARTITION BY c."timestamp", c.carbs, c.fat_grams, c.protein_grams ORDER BY c.sys_created_at, c.id)
            ) t
            WHERE t.held > 1
        ),
        doses AS MATERIALIZED (
            SELECT t.id AS carbs_id, b.*
            FROM twins t
            JOIN boluses b ON b.correlation_id = t.correlation_id
            WHERE LIVE_ROWS(b)
            UNION
            SELECT t.id AS carbs_id, b.*
            FROM twins t
            JOIN boluses b ON b.legacy_id IN (t.meal_id, lower(t.meal_id))
            WHERE LIVE_ROWS(b)
        ),
        own AS MATERIALIZED (
            SELECT d.* FROM doses d
            JOIN twins t ON t.id = d.carbs_id
            WHERE NOT EXISTS (SELECT 1 FROM doses f WHERE f.carbs_id = t.first_id AND f.id = d.id)
        )
        SELECT c.id AS "CarbIntakeId", c.first_id AS "FirstId",
               (SELECT o.id FROM own o WHERE o.carbs_id = c.id LIMIT 1) AS "BolusId",
               EXISTS (SELECT 1 FROM doses d WHERE d.carbs_id = f.id AND lower(d.legacy_id) = lower(c.legacy_id)) AS "UnderTheMealsKey"
        FROM twins c
        JOIN twins f ON f.id = c.first_id
        WHERE c.id <> f.id
          AND c.sys_created_at > c."timestamp" + interval '24 hours'
          AND c.sys_created_at > f.sys_created_at + {{AnotherUpload}}
          AND {{Uploaded("c")}} AND {{Uploaded("f")}}
          AND (c.writer_grant_id IS NULL OR EXISTS (
              SELECT 1 FROM oauth_grants g
              WHERE g.tenant_id = c.tenant_id AND g.id = c.writer_grant_id AND g.limit_to_24_hours))
          AND NOT (c.writer_grant_id IS NULL AND EXISTS (
              SELECT 1 FROM mutation_audit_log a
              WHERE a.tenant_id = c.tenant_id AND a.entity_type = 'CarbIntake' AND a.entity_id = c.id
                AND a.action = 'create' AND a.actor_subject_id IS NOT NULL))
          AND EXISTS (SELECT 1 FROM doses d WHERE d.carbs_id = f.id)
          AND CASE (SELECT count(*) FROM own o WHERE o.carbs_id = c.id)
                  WHEN 1 THEN true
                  WHEN 0 THEN EXISTS (SELECT 1 FROM doses d WHERE d.carbs_id = c.id)
                      OR EXISTS (SELECT 1 FROM doses d WHERE d.carbs_id = f.id AND lower(d.legacy_id) = lower(c.legacy_id))
                  ELSE false
              END
          AND NOT EXISTS (
              SELECT 1 FROM own o
              WHERE o.carbs_id = c.id
                AND NOT (
                    NOT o.is_duplicate
                    AND {{Uploaded("o")}}
                    AND o.writer_grant_id IS NOT DISTINCT FROM c.writer_grant_id
                    AND o.sys_created_at BETWEEN c.sys_created_at - {{OneUpload}} AND c.sys_created_at + {{OneUpload}}
                    AND NOT EXISTS (SELECT 1 FROM site_placements s WHERE s.bolus_id = o.id AND LIVE_ROWS(s))
                    AND NOT EXISTS (
                        SELECT 1 FROM carb_intakes y
                        WHERE LIVE_ROWS(y) AND NOT y.is_duplicate AND y.id <> c.id
                          AND (y.correlation_id = o.correlation_id OR lower(y.additional_properties ->> 'preBolusMealId') = lower(o.legacy_id)))
                    AND EXISTS (
                        SELECT 1 FROM doses d
                        WHERE d.carbs_id = f.id
                          AND d."timestamp" = o."timestamp" AND d.insulin = o.insulin
                          AND o.sys_created_at > d.sys_created_at + {{AnotherUpload}}
                          AND {{Uploaded("d")}}
                          AND lower(d.insulin_type) IS NOT DISTINCT FROM lower(o.insulin_type)
                          AND d.insulin_context ->> 'PatientInsulinId' IS NOT DISTINCT FROM o.insulin_context ->> 'PatientInsulinId')))
          AND NOT EXISTS (
              SELECT 1 FROM bolus_calculations k
              WHERE LIVE_ROWS(k) AND k.carb_input > 0
                AND k.correlation_id IS DISTINCT FROM f.correlation_id
                AND (k.correlation_id = c.correlation_id
                     OR EXISTS (
                         SELECT 1 FROM own o
                         WHERE o.carbs_id = c.id AND (o.bolus_calculation_id = k.id OR o.correlation_id = k.correlation_id))))
          AND NOT EXISTS (SELECT 1 FROM treatment_foods m WHERE m.tenant_id = c.tenant_id AND m.carb_intake_id = c.id)
          AND NOT EXISTS (
              SELECT 1 FROM connector_food_entries e WHERE e.tenant_id = c.tenant_id AND e.matched_carb_intake_id = c.id)
        ORDER BY c.id
        """, "{0}", "c", "b", "k", "s", "y");

    /// <inheritdoc />
    public async Task<IReadOnlyList<DateTime>> FindMomentsAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return [.. (await db.Database.SqlQueryRaw<DateTime>(MomentsSql, db.TenantId).ToListAsync(ct)).Distinct().Order()];
    }

    /// <inheritdoc />
    public async Task<DoubledMealRepairResult> RepairAsync(DateTime moment, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(token => RepairAsync(db, moment, token), ct: ct);
    }

    /// <remarks>
    /// The copies are read again once their rows are locked, since a person can edit or delete one of a pair meanwhile. The
    /// links are locked before the rows, as every soft delete locks them.
    /// </remarks>
    private static async Task<DoubledMealRepairResult> RepairAsync(NocturneDbContext db, DateTime moment, CancellationToken ct)
    {
        var found = await FindAsync(db, moment, ct);
        if (found.Count == 0)
            return new DoubledMealRepairResult(0, 0);

        await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.Bolus, [.. found.Select(c => c.BolusId).OfType<Guid>()], ct);
        await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.CarbIntake, [.. found.Select(c => c.CarbIntakeId)], ct);
        await db.Database.ExecuteSqlRawAsync(LockBolusesSql, [db.TenantId, moment], ct);
        await db.Database.ExecuteSqlRawAsync(LockCarbsSql, [db.TenantId, moment], ct);

        var (carbIntakes, boluses) = (0, 0);
        foreach (var copy in await FindAsync(db, moment, ct))
        {
            if (await HasLiveMateAsync(db, RecordType.CarbIntake, copy.CarbIntakeId, ct)
                || (copy.BolusId is { } brought && await HasLiveMateAsync(db, RecordType.Bolus, brought, ct)))
                continue;

            var scope = $"doubled meal: carbs {copy.CarbIntakeId}, bolus {copy.BolusId?.ToString() ?? "none"}, first carbs {copy.FirstId}";
            carbIntakes += await db.AuditedSoftDeleteAsync(
                db.CarbIntakes.Where(c => c.Id == copy.CarbIntakeId), db.AuditContext, scope, holds: !copy.UnderTheMealsKey, ct: ct);
            if (copy.BolusId is { } bolusId)
                boluses += await db.AuditedSoftDeleteAsync(
                    db.Boluses.Where(b => b.Id == bolusId), db.AuditContext, scope, holds: true, ct: ct);
        }

        return new DoubledMealRepairResult(carbIntakes, boluses);
    }

    private static Task<List<Copy>> FindAsync(NocturneDbContext db, DateTime moment, CancellationToken ct) =>
        db.Database.SqlQueryRaw<Copy>(CopiesSql, db.TenantId, moment).ToListAsync(ct);

    private static async Task<bool> HasLiveMateAsync(NocturneDbContext db, RecordType type, Guid id, CancellationToken ct) =>
        (await DuplicateGroupPrimaries.LiveIdsAsync(
            db, type, await DuplicateGroupPrimaries.GroupMatesAsync(db, type, [id], ct), ct)).Count > 0;

    /// <summary>The condition that no import and no connector wrote the row <paramref name="alias"/>.</summary>
    private static string Uploaded(string alias) =>
        $"""
        ({alias}.data_source IS NULL OR NOT (
            {alias}.data_source LIKE '%-connector'
            OR {alias}.data_source IN ('{DataSources.MongoDbImport}', '{DataSources.NightscoutApiImport}', '{DataSources.CsvImport}', '{DataSources.TidepoolImport}')))
        AND NOT {ConnectorWrittenRows.SqlKeyPrefixPredicate($"{alias}.legacy_id")}
        """;

    private sealed record Copy(Guid CarbIntakeId, Guid FirstId, Guid? BolusId, bool UnderTheMealsKey);
}
