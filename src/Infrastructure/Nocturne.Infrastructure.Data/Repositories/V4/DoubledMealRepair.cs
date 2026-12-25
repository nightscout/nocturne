using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <inheritdoc cref="IDoubledMealRepair"/>
/// <remarks>
/// <para>
/// The rows do not say that their writer was limited, so a copy is proven by what it is. Its carbs have the time, the
/// amount, the fat and the protein of carbs of a meal that were stored first. They were stored more than 24 hours after
/// the meal, when a limited writer no longer sees it, and more than <see cref="AnotherUpload"/> after the first, so the
/// two are not one late upload. No import or connector wrote either. The credential that wrote the copy, when the row
/// names one, is limited to 24 hours now. The amounts are compared as stored, so a copy with a changed amount stays.
/// </para>
/// <para>
/// A bolus belongs to carbs that share its correlation id, or that name it as the meal they were split from
/// (<see cref="Core.Models.PreBolusSplit.MealIdField"/>). A copy that brought a bolus of its own is proven only when that
/// is one bolus, of the time, the units and the insulin of a bolus of the first meal, stored in the copy's upload by the
/// copy's writer. It is deleted with the carbs. Any other bolus keeps the whole copy.
/// </para>
/// <para>
/// These copies stay too: carbs that belong to no bolus, on either side, since a lone amount is little to compare; one
/// with a bolus calculation that has carbs, which v1 would go on serving; one with food, or an injection site, recorded
/// on it; and one whose duplicate group has another live row, which the delete would only bring forward.
/// </para>
/// <para>
/// The delete holds as a person's does, so the writer's next upload does not store the copy again. A copy stored under the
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

    /// <summary>
    /// The proven copies of tenant <c>{0}</c>, at the time <c>{1}</c> alone when it is not null.
    /// </summary>
    /// <remarks>The rows at one moment are few, so the boluses are read for the carbs that have a twin alone.</remarks>
    private static readonly string CopiesSql = LiveRows.Expand($$"""
        WITH twins AS MATERIALIZED (
            SELECT t.* FROM (
                SELECT c.id, c.tenant_id, c."timestamp", c.correlation_id, c.legacy_id, c.data_source, c.sys_created_at, c.writer_grant_id,
                       c.additional_properties ->> 'preBolusMealId' AS meal_id,
                       first_value(c.id) OVER moment AS first_id,
                       count(*) OVER (PARTITION BY c."timestamp", c.carbs, c.fat_grams, c.protein_grams) AS held
                FROM carb_intakes c
                WHERE LIVE_ROWS(c) AND NOT c.is_duplicate AND c.carbs > 0
                  AND ({1}::timestamptz IS NULL OR c."timestamp" = {1}::timestamptz)
                WINDOW moment AS (
                    PARTITION BY c."timestamp", c.carbs, c.fat_grams, c.protein_grams ORDER BY c.sys_created_at, c.id)
            ) t
            WHERE t.held > 1
        ),
        doses AS MATERIALIZED (
            SELECT t.id AS carbs_id, b.*
            FROM twins t
            JOIN boluses b ON b.correlation_id = t.correlation_id
            WHERE LIVE_ROWS(b) AND NOT b.is_duplicate
            UNION
            SELECT t.id AS carbs_id, b.*
            FROM twins t
            JOIN boluses b ON b.legacy_id IN (t.meal_id, lower(t.meal_id))
            WHERE LIVE_ROWS(b) AND NOT b.is_duplicate
        ),
        own AS MATERIALIZED (
            SELECT d.* FROM doses d
            JOIN twins t ON t.id = d.carbs_id
            WHERE NOT EXISTS (SELECT 1 FROM doses f WHERE f.carbs_id = t.first_id AND f.id = d.id)
        )
        SELECT c.id AS "CarbIntakeId", c.first_id AS "FirstId", c."timestamp" AS "Timestamp",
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
          AND EXISTS (SELECT 1 FROM doses d WHERE d.carbs_id = f.id)
          AND (SELECT count(*) FROM own o WHERE o.carbs_id = c.id) <= 1
          AND NOT EXISTS (
              SELECT 1 FROM own o
              WHERE o.carbs_id = c.id
                AND NOT (
                    {{Uploaded("o")}}
                    AND o.writer_grant_id IS NOT DISTINCT FROM c.writer_grant_id
                    AND o.sys_created_at BETWEEN c.sys_created_at - {{OneUpload}} AND c.sys_created_at + {{OneUpload}}
                    AND NOT EXISTS (SELECT 1 FROM site_placements s WHERE s.tenant_id = o.tenant_id AND s.bolus_id = o.id AND s.deleted_at IS NULL)
                    AND NOT EXISTS ({{LiveMate("boluses", "bolus", "o")}})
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
          AND NOT EXISTS ({{LiveMate("carb_intakes", "carbintake", "c")}})
        ORDER BY c."timestamp", c.id
        """, "{0}", "c", "b", "k");

    /// <inheritdoc />
    public async Task<DoubledMealRepairResult> RepairAsync(CancellationToken ct = default)
    {
        List<Copy> copies;
        await using (var db = await contexts.CreateAsync(ct))
            copies = await FindAsync(db, at: null, ct);

        var (carbIntakes, boluses) = (0, 0);
        foreach (var copy in copies)
        {
            await using var db = await contexts.CreateAsync(ct);
            var deleted = await db.ExecuteInTransactionAsync(token => DeleteAsync(db, copy, token), ct: ct);
            carbIntakes += deleted.CarbIntakes;
            boluses += deleted.Boluses;
        }

        return new DoubledMealRepairResult(carbIntakes, boluses);
    }

    /// <summary>Deletes <paramref name="copy"/> if it is still one: the rows can change after the first read.</summary>
    private static async Task<DoubledMealRepairResult> DeleteAsync(NocturneDbContext db, Copy copy, CancellationToken ct)
    {
        if (!(await FindAsync(db, copy.Timestamp, ct)).Contains(copy))
            return new DoubledMealRepairResult(0, 0);

        var scope = $"doubled meal: carbs {copy.CarbIntakeId}, bolus {copy.BolusId?.ToString() ?? "none"}, first carbs {copy.FirstId}";
        var carbIntakes = await db.AuditedSoftDeleteAsync(
            db.CarbIntakes.Where(c => c.Id == copy.CarbIntakeId), db.AuditContext, scope, holds: !copy.UnderTheMealsKey, ct: ct);
        var boluses = copy.BolusId is { } bolusId
            ? await db.AuditedSoftDeleteAsync(
                db.Boluses.Where(b => b.Id == bolusId), db.AuditContext, scope, holds: true, ct: ct)
            : 0;
        return new DoubledMealRepairResult(carbIntakes, boluses);
    }

    private static Task<List<Copy>> FindAsync(NocturneDbContext db, DateTime? at, CancellationToken ct) =>
        db.Database.SqlQueryRaw<Copy>(CopiesSql, db.TenantId, new Npgsql.NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz,
            Value = (object?)at ?? DBNull.Value,
        }).ToListAsync(ct);

    /// <summary>The condition that no import and no connector wrote the row <paramref name="alias"/>.</summary>
    private static string Uploaded(string alias) =>
        $"""
        ({alias}.data_source IS NULL OR NOT (
            {alias}.data_source LIKE '%-connector'
            OR {alias}.data_source IN ('{DataSources.MongoDbImport}', '{DataSources.NightscoutApiImport}', '{DataSources.CsvImport}', '{DataSources.TidepoolImport}')))
        AND NOT {ConnectorWrittenRows.SqlKeyPrefixPredicate($"{alias}.legacy_id")}
        """;

    /// <summary>The other live rows of the duplicate groups that the row <paramref name="alias"/> is in.</summary>
    private static string LiveMate(string table, string recordType, string alias) =>
        $"""
        SELECT 1 FROM linked_records l
        JOIN linked_records n ON n.tenant_id = l.tenant_id AND n.record_type = l.record_type AND n.canonical_id = l.canonical_id
        JOIN {table} x ON x.id = n.record_id AND x.tenant_id = l.tenant_id AND x.deleted_at IS NULL
        WHERE l.tenant_id = {alias}.tenant_id AND l.record_type = '{recordType}' AND l.record_id = {alias}.id AND n.record_id <> l.record_id
        """;

    private sealed record Copy(Guid CarbIntakeId, Guid FirstId, DateTime Timestamp, Guid? BolusId, bool UnderTheMealsKey);
}
