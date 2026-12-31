using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Takes from stored temp basals the rate that was worked out from a dose: an app sent insulin, carbs and a temp basal
/// without a rate as one upload, and the insulin was stored as a bolus and, divided by the length, as the basal rate too.
/// The row gets what such an upload stores now: the rate its percent and the schedule give, or none.
/// </summary>
/// <remarks>
/// <para>
/// A row is corrected only when it proves all of this (<see cref="IsWorkedOut"/>), and stays as it is otherwise:
/// a live bolus of its source is stored under its id, and its rate is to the last bit what that insulin and the sent
/// length give; the length was sent, since one that was worked out from a sent rate gives the same quotient; nothing says
/// that the rate was sent, as the raw rate of a pump or a loop's snapshot does; and it was last written before this server
/// began to correct, since what it writes itself has the quotient only when that was sent.
/// </para>
/// <para>
/// A row that anyone changed stays too, by <see cref="ChangedSql"/>. An app can write for a person, so its edits count.
/// A device that is linked to the row does not. The audit log is complete only from its oldest entry on: the tenant's
/// retention can have been shorter before. A row stored before that and written since may have lost its edit.
/// </para>
/// <para>
/// What a row cannot say is whether its app sent the very rate that the dose gives.
/// </para>
/// </remarks>
public static class DoseCountedAsBasal
{
    /// <summary>What a page did: the rows it corrected, and those it left because someone changed them, or may have.</summary>
    /// <param name="Next">The last row the page read, or null when there is no other.</param>
    /// <param name="Corrected">How many rows it corrected.</param>
    /// <param name="Changed">How many it left.</param>
    /// <param name="Relative">The times of the first and the last corrected row whose rate is the schedule's, if one is in force there.</param>
    public readonly record struct Page(TimedKey? Next, int Corrected, int Changed, (DateTime First, DateTime Last)? Relative);

    /// <summary>Gives the rate and the scheduled rate of percent temp basals, in their order.</summary>
    public delegate Task<IReadOnlyList<(double? Rate, double? ScheduledRate)>> ScheduledRates(
        IReadOnlyList<TempBasal> tempBasals, CancellationToken ct);

    /// <summary>
    /// Those of the rows <c>{0}</c> of tenant <c>{1}</c> that hold a change of a person or an app, or may hold one that the
    /// log let go of. <c>{2}</c> is the time from which the retention of today keeps the log.
    /// </summary>
    private static readonly string ChangedSql = LiveRows.Expand($$"""
        SELECT t.id AS "Value"
        FROM temp_basals t
        WHERE LIVE_ROWS(t) AND t.id = ANY({0})
          AND (t.edited_fields IS NOT NULL
            OR (t.sys_updated_at <> t.sys_created_at
                AND t.sys_created_at < GREATEST(
                    {2}, COALESCE((SELECT min(l.created_at) FROM mutation_audit_log l WHERE l.tenant_id = {1}), 'infinity')))
            OR EXISTS (
                SELECT 1 FROM mutation_audit_log a
                WHERE a.tenant_id = t.tenant_id AND a.entity_type = 'TempBasal' AND a.entity_id = t.id
                  AND a.action <> 'create'
                  AND a.auth_type IS DISTINCT FROM '{{SystemAuditContext.SystemAuthType}}'
                  AND (a.action <> 'update' OR a.changes IS NULL
                    OR a.changes - ARRAY['{{nameof(TempBasalEntity.PatientDeviceId)}}', '{{nameof(TempBasalEntity.DeviceId)}}'] <> jsonb_build_object())))
        """, "{1}", "t");

    private static readonly string LockSql = LiveRows.Expand(
        "SELECT t.id FROM temp_basals t WHERE LIVE_ROWS(t) AND t.id = ANY({0}) ORDER BY t.id FOR UPDATE", "{1}", "t");

    /// <summary>
    /// Corrects the rows among the next <paramref name="size"/> temp basals after <paramref name="after"/>, in one
    /// transaction with an audit row of the system for each.
    /// </summary>
    /// <param name="db">A context of the tenant that nothing else uses.</param>
    /// <param name="after">The last row an earlier page read.</param>
    /// <param name="size">The temp basals one page reads.</param>
    /// <param name="writtenBefore">When this server began to correct the tenant's rows.</param>
    /// <param name="auditedSince">The time from which the retention of today keeps the audit log, or null when it is not purged.</param>
    /// <param name="scheduledRates">Gives a temp basal that was set by a percent its rate.</param>
    /// <param name="ct">Cancels the page.</param>
    public static async Task<Page> CorrectPageAsync(
        NocturneDbContext db, TimedKey after, int size, DateTime writtenBefore, DateTime? auditedSince, ScheduledRates scheduledRates, CancellationToken ct)
    {
        var page = await db.TempBasals.After(after).ReadPageAsync(
            size, t => new TimedKey(t.Timestamp, t.Id),
            t => t.LegacyId != null && t.Rate > 0 && t.SysUpdatedAt < writtenBefore
                && db.Boluses.Any(b => b.LegacyId == t.LegacyId && b.Insulin > 0), ct);
        var found = await WorkedOutAsync(db, [.. page.Found.Select(key => key.Id)], writtenBefore, tracked: false, ct);
        if (found.Count == 0)
            return new Page(page.Next, 0, 0, null);

        var changed = await db.ReadPlannedForAsync(
            found.Count, token => ChangedAsync(db, [.. found.Select(t => t.Id)], auditedSince, token), ct);
        var unchanged = found.Where(t => !changed.Contains(t.Id)).ToList();
        var relative = unchanged.Where(t => t.Percent is not null).ToList();
        var rates = relative
            .Zip(await scheduledRates([.. relative.Select(TempBasalMapper.ToDomainModel)], ct))
            .ToDictionary(pair => pair.First.Id, pair => (Read: pair.First, pair.Second.Rate, pair.Second.ScheduledRate));

        List<TempBasalEntity> corrected = unchanged.Count == 0
            ? []
            : await db.ExecuteInTransactionAsync(
                token => CorrectAsync([.. unchanged.Select(t => t.Id)], token), detachBeforeEachAttempt: _ => true, ct: ct);
        var starts = corrected.Where(t => t.Percent is not null).Select(t => t.Timestamp).Order().ToList();
        return new Page(page.Next, corrected.Count, changed.Count, starts.Count > 0 ? (starts[0], starts[^1]) : null);

        // The rows are read again under their lock, since an upload or an edit can have written one meanwhile.
        async Task<List<TempBasalEntity>> CorrectAsync(Guid[] ids, CancellationToken token)
        {
            await db.PlanForEachArrayAsync(ids.Length, token);
            await db.Database.ExecuteSqlRawAsync(LockSql, [ids, db.TenantId], token);
            var locked = await WorkedOutAsync(db, ids, writtenBefore, tracked: true, token);
            var edited = await ChangedAsync(db, ids, auditedSince, token);
            List<TempBasalEntity> done = [];
            foreach (var row in locked.Where(t => !edited.Contains(t.Id)))
            {
                if (row.Percent is null)
                    row.Rate = null;
                else if (rates.TryGetValue(row.Id, out var given) && given.Read.Percent == row.Percent && given.Read.Timestamp == row.Timestamp)
                    (row.Rate, row.ScheduledRate, row.RateFromSchedule) = (given.Rate, given.ScheduledRate, given.Rate is not null);
                else
                    continue;

                JudgeOriginAgain(row);
                db.MutationAuditLog.Add(MutationAuditLogEntity.Create(
                    db.TenantId, db.AuditContext, MutationAuditInterceptor.EntityName(typeof(TempBasalEntity)), row.Id, "update",
                    MutationAuditInterceptor.BuildUpdateChanges(db.Entry(row)), db.NowAtStoredPrecision()));
                done.Add(row);
            }

            await db.SaveChangesAsync(token);
            return done;
        }
    }

    private static async Task<HashSet<Guid>> ChangedAsync(NocturneDbContext db, Guid[] ids, DateTime? auditedSince, CancellationToken ct) =>
        [.. await db.Database
            .SqlQueryRaw<Guid>(ChangedSql, ids, db.TenantId, auditedSince ?? DateTime.UnixEpoch)
            .ToListAsync(ct)];

    /// <summary>Those of the rows <paramref name="ids"/> whose rate is a dose divided by their length.</summary>
    private static async Task<List<TempBasalEntity>> WorkedOutAsync(
        NocturneDbContext db, Guid[] ids, DateTime writtenBefore, bool tracked, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        var rows = await db.ReadPlannedForAsync(
            ids.Length,
            token => (tracked ? db.TempBasals.AsTracking() : db.TempBasals.AsNoTracking())
                .Where(t => ids.Contains(t.Id)).OrderBy(t => t.Id).ToListAsync(token),
            ct);
        string[] legacyIds = [.. rows.Select(t => t.LegacyId).OfType<string>().Distinct()];
        var doses = (await db.ReadPlannedForAsync(
                legacyIds.Length,
                token => db.Boluses.AsNoTracking()
                    .Where(b => legacyIds.Contains(b.LegacyId!))
                    .Select(b => new { b.LegacyId, b.DataSource, b.Insulin })
                    .ToListAsync(token),
                ct))
            .ToDictionary(b => b.LegacyId!);
        return
        [
            .. rows.Where(t => t.SysUpdatedAt < writtenBefore && t.LegacyId is not null && doses.TryGetValue(t.LegacyId, out var dose)
                && dose.DataSource == t.DataSource && IsWorkedOut(t, dose.Insulin)),
        ];
    }

    /// <summary>Whether the rate of <paramref name="row"/> is <paramref name="insulin"/> divided by the length it was sent with.</summary>
    internal static bool IsWorkedOut(TempBasalEntity row, double insulin)
    {
        if (insulin <= 0 || row.RateFromSchedule || row.ExtendedBolusRate is not null || row.ApsSnapshotId is not null
            || row.Origin is nameof(TempBasalOrigin.Suspended) or nameof(TempBasalOrigin.ExtendedBolus)
            || (row.Origin is nameof(TempBasalOrigin.Algorithm) && IsJudgedBySnapshot(row)))
            return false;

        var kept = MapperHelpers.DeserializeJson<Dictionary<string, object?>>(row.AdditionalPropertiesJson);
        if (UploadedRest.KeepsAnotherFormOfTheDose(kept) || TempBasalUploadedFields.UploadedDuration(kept) is not (> 0 and var minutes))
            return false;

        var length = UploadedLength.ExactOf(kept) is > 0 and var exact ? exact : (long)(minutes * 60 * 1000);
        // The quotient as the server made it: another order of the same operations can differ in the last bit.
        return row.EndTimestamp - row.Timestamp == TimeSpan.FromMilliseconds(length)
            && row.Rate is { } rate && rate == insulin / (minutes / 60.0)
            && (row.Percent is not { } percent
                || row.ScheduledRate == (percent > -100 ? rate * 100 / (100 + percent) : null));
    }

    /// <summary>
    /// A snapshot judged the origin by the rate that goes, so the origin is its uploader's default again and is judged
    /// anew, as after an upload with another rate (<see cref="TempBasalOriginProvenance.OnUpdate"/>).
    /// </summary>
    private static void JudgeOriginAgain(TempBasalEntity row)
    {
        if (IsJudgedBySnapshot(row))
            row.Origin = TempBasalOriginProvenance.UploaderDefault(
                TempBasalOriginProvenance.UploaderOf(row.Device, row.App, row.LegacyId), row.App).ToString();
        else if (row.OriginEvidence is not nameof(TempBasalOriginEvidence.Uncorroborated) || row.Rate is null)
            return;

        row.OriginEvidence = nameof(TempBasalOriginEvidence.Uploader);
    }

    /// <summary>
    /// Whether a loop's snapshot gave the row its origin: <see cref="TempBasalOrigin.Algorithm"/> when it proposed the rate
    /// of the row, <see cref="TempBasalOrigin.Manual"/> when it proposed another.
    /// </summary>
    private static bool IsJudgedBySnapshot(TempBasalEntity row) =>
        row.OriginEvidence is nameof(TempBasalOriginEvidence.Snapshot) or nameof(TempBasalOriginEvidence.OtherDevice);
}
