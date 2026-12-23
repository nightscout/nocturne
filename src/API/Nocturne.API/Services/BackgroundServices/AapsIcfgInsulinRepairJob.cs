using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Repairs what AAPS records stored before the legacy write linked them hold: each AAPS bolus, and each AAPS
/// profile switch, that holds the insulin of an <c>icfg</c> and no patient insulin is linked to the insulin
/// its <c>insulinLabel</c> names (<see cref="PatientInsulinLinker"/>: a bolus by <see cref="InsulinRole.Bolus"/>,
/// a profile switch by <see cref="InsulinRole.Basal"/>), and the curve the write invented for an <c>icfg</c>
/// is cleared from each. A temp basal copied that context from the profile switch active when it was written,
/// so one that holds it is repaired the same way, by <see cref="InsulinRole.Basal"/>.
/// </summary>
/// <remarks>
/// <para>
/// Four steps, counted apart: the bolus link, the profile switch link, the temp basal link and the curve clear. A link step never
/// creates an insulin: a label that names none the person has leaves the record unlinked. A stored record
/// keeps no <c>icfg</c>, only the context built from it, so an AAPS record
/// (<see cref="ProfileActivations.ProfileActivationSource.IsAaps"/>: <c>app</c> or an
/// <c>openaps://AndroidAPS</c> uploader) whose context is unlinked and holds a DIA and a peak is the
/// <c>icfg</c>'s. The curve step clears <see cref="InventedCurve"/> only from such a context, so a curve the
/// person's insulin or another source supplied stays.
/// </para>
/// <para>
/// A temp basal's <c>app</c> says nothing of where its context came from, so a temp basal is the job's when the
/// context alone can only be an <c>icfg</c>'s: a DIA, a peak, no patient insulin and <see cref="InventedCurve"/>.
/// </para>
/// <para>
/// Rows are rewritten in place under the system's audit actor, with no realtime broadcast. Their v1 and v3
/// documents do not change, but a history client is sent each rewritten row once more, as a save stamps it.
/// A second run reads the same rows and writes nothing.
/// </para>
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Links AAPS boluses, profile switches and temp basals to the patient insulin their icfg label names and clears the curve (Dia and Peak of insulin_context) the legacy write invented. The insulin amount, time, duration, rate and identity columns are untouched; a rewritten row is stamped for history only.")]
internal sealed class AapsIcfgInsulinRepairJob(ILogger<AapsIcfgInsulinRepairJob> logger, int pagesPerRun = AapsIcfgInsulinRepairJob.PagesPerRun)
    : IScheduledJob
{
    internal const string JobName = "aaps-icfg-insulin-repair-v3";

    internal const int PagesPerRun = 20;

    /// <summary>The curve the legacy write gave every <c>icfg</c> though AAPS sends none.</summary>
    internal const string InventedCurve = "rapid-acting";

    private const int BolusPhase = 0;
    private const int ActivationPhase = 1;
    private const int TempBasalPhase = 2;

    private static readonly string NoInsulin = Guid.Empty.ToString();

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var insulins = (await run.Services.GetRequiredService<IPatientInsulinRepository>().GetAllAsync(ct)).ToList();
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();

        var (phase, after) = (run.Cursor?.Page ?? BolusPhase, run.Cursor?.Id ?? Guid.Empty);
        var total = default(Repaired);
        for (var pages = 0; pages < pagesPerRun; pages++)
        {
            await using var db = await contexts.CreateAsync(ct);
            var (last, page) = phase switch
            {
                BolusPhase => await RepairBolusPageAsync(db, insulins, after, ct),
                ActivationPhase => await RepairActivationPageAsync(db, insulins, after, ct),
                _ => await RepairTempBasalPageAsync(db, insulins, after, ct),
            };
            total += page;

            if (last is { } id)
            {
                after = id;
                await Task.Delay(page.Written > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
            }
            else if (phase != TempBasalPhase)
                (phase, after) = (phase + 1, Guid.Empty);
            else
            {
                await ReportAsync(run, tenantId, total, ct);
                return JobOutcome.Done;
            }
        }

        await ReportAsync(run, tenantId, total, ct);
        return JobOutcome.Resume(new JobCursor(Id: after, Page: phase), run.StartedAt);
    }

    internal static TreatmentInsulinContext ClearInventedCurve(TreatmentInsulinContext context) =>
        context is { Curve: InventedCurve } && context.PatientInsulinId == Guid.Empty
            ? context with { Curve = null }
            : context;

    private static Task<(Guid? Last, Repaired Repaired)> RepairBolusPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, Guid after, CancellationToken ct) =>
        RepairPageAsync(
            db,
            db.Boluses
                .FromSql(LiveRows.Apply(db.TenantId, $"""
                    SELECT * FROM boluses b
                    WHERE LIVE_ROWS(b)
                      AND (lower(app) = 'aaps' OR lower(device) LIKE 'openaps://androidaps%')
                      AND insulin_context ->> 'PatientInsulinId' = {NoInsulin}
                    """,
                    // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                    "b"))
                .Where(b => b.Id > after)
                .OrderBy(b => b.Id),
            b => b.Id,
            b => JsonSerializer.Deserialize<TreatmentInsulinContext>(b.InsulinContextJson!)!,
            (b, context) => b.InsulinContextJson = JsonSerializer.Serialize(context),
            insulins, InsulinRole.Bolus,
            (linked, unmatched, cleared) => new Repaired(Linked: linked, Unmatched: unmatched, Cleared: cleared),
            ct);

    private static async Task<(Guid? Last, Repaired Repaired)> RepairPageAsync<T>(
        NocturneDbContext db, IQueryable<T> candidates, Func<T, Guid> idOf, Func<T, TreatmentInsulinContext> read,
        Action<T, TreatmentInsulinContext> write, IReadOnlyList<PatientInsulin> insulins, InsulinRole role,
        Func<int, int, int, Repaired> counts, CancellationToken ct)
    {
        var page = await candidates.Take(TenantSweepPaging.PageSize).ToListAsync(ct);
        if (page.Count == 0)
            return (null, default);

        var repaired = default(Repaired);
        foreach (var row in page)
        {
            var stored = read(row);
            var (context, linked, unmatched, cleared) = RepairContext(stored, insulins, role);
            repaired += counts(linked, unmatched, cleared);
            if (context != stored)
                write(row, context);
        }

        await db.SaveChangesAsync(ct);
        return (idOf(page[^1]), repaired);
    }

    private static (TreatmentInsulinContext Context, int Linked, int Unmatched, int Cleared) RepairContext(
        TreatmentInsulinContext stored, IReadOnlyList<PatientInsulin> insulins, InsulinRole role)
    {
        if (stored is not { Dia: > 0, Peak: > 0 })
            return (stored, 0, 0, 0);

        var context = ClearInventedCurve(stored);
        var cleared = context != stored ? 1 : 0;
        if (PatientInsulinLinker.Link(context, insulins, role) is { } link)
            return (link, 1, 0, cleared);

        return (context, 0, context.NamesAnInsulin() ? 1 : 0, cleared);
    }

    private static Task<(Guid? Last, Repaired Repaired)> RepairActivationPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, Guid after, CancellationToken ct) =>
        RepairPageAsync(
            db,
            db.ProfileActivations
                .FromSql(LiveRows.Apply(db.TenantId, $"""
                    SELECT * FROM profile_activations a
                    WHERE LIVE_ROWS(a)
                      AND (lower(app) = 'aaps' OR lower(entered_by) LIKE 'openaps://androidaps%')
                      AND snapshot -> 'Insulin' ->> 'PatientInsulinId' = {NoInsulin}
                    """,
                    // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                    "a"))
                .Where(a => a.Id > after)
                .OrderBy(a => a.Id),
            a => a.Id,
            a => JsonNode.Parse(a.SnapshotJson!)!["Insulin"].Deserialize<TreatmentInsulinContext>()!,
            (a, context) =>
            {
                var snapshot = JsonNode.Parse(a.SnapshotJson!)!;
                snapshot["Insulin"] = JsonSerializer.SerializeToNode(context);
                a.SnapshotJson = snapshot.ToJsonString();
            },
            insulins, InsulinRole.Basal,
            (linked, unmatched, cleared) =>
                new Repaired(LinkedActivations: linked, UnmatchedActivations: unmatched, ClearedActivations: cleared),
            ct);

    private static Task<(Guid? Last, Repaired Repaired)> RepairTempBasalPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, Guid after, CancellationToken ct) =>
        RepairPageAsync(
            db,
            db.TempBasals
                .FromSql(LiveRows.Apply(db.TenantId, $"""
                    SELECT * FROM temp_basals t
                    WHERE LIVE_ROWS(t)
                      AND insulin_context ->> 'PatientInsulinId' = {NoInsulin}
                      AND insulin_context ->> 'Curve' = {InventedCurve}
                      AND (insulin_context ->> 'Dia')::numeric > 0
                      AND (insulin_context ->> 'Peak')::numeric > 0
                    """,
                    // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                    "t"))
                .Where(t => t.Id > after)
                .OrderBy(t => t.Id),
            t => t.Id,
            t => JsonSerializer.Deserialize<TreatmentInsulinContext>(t.InsulinContextJson!)!,
            (t, context) => t.InsulinContextJson = JsonSerializer.Serialize(context),
            insulins, InsulinRole.Basal,
            (linked, unmatched, cleared) =>
                new Repaired(LinkedTempBasals: linked, UnmatchedTempBasals: unmatched, ClearedTempBasals: cleared),
            ct);

    private async Task ReportAsync(JobRun run, Guid tenantId, Repaired total, CancellationToken ct)
    {
        if (total.Written == 0)
            return;

        await run.Services.GetRequiredService<IRecordChangePublisher>()
            .PublishWrittenAsync([typeof(Bolus), typeof(ProfileActivation), typeof(TempBasal)]);
        await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Statistics, ct);
        logger.LogInformation(
            "Linked {Linked} AAPS bolus(es), {LinkedActivations} profile switch(es) and {LinkedTempBasals} temp basal(s) to a patient insulin and left {Unmatched} bolus(es), {UnmatchedActivations} profile switch(es) and {UnmatchedTempBasals} temp basal(s) unlinked, cleared the invented curve of {Cleared} bolus(es), {ClearedActivations} profile switch(es) and {ClearedTempBasals} temp basal(s) for tenant {TenantId}",
            total.Linked, total.LinkedActivations, total.LinkedTempBasals, total.Unmatched, total.UnmatchedActivations,
            total.UnmatchedTempBasals, total.Cleared, total.ClearedActivations, total.ClearedTempBasals, tenantId);
    }

    private readonly record struct Repaired(
        int Linked = 0, int Unmatched = 0, int Cleared = 0, int LinkedActivations = 0, int UnmatchedActivations = 0,
        int ClearedActivations = 0, int LinkedTempBasals = 0, int UnmatchedTempBasals = 0, int ClearedTempBasals = 0)
    {
        public int Written => Linked + Cleared + LinkedActivations + ClearedActivations + LinkedTempBasals + ClearedTempBasals;

        public static Repaired operator +(Repaired a, Repaired b) =>
            new(
                a.Linked + b.Linked, a.Unmatched + b.Unmatched, a.Cleared + b.Cleared,
                a.LinkedActivations + b.LinkedActivations, a.UnmatchedActivations + b.UnmatchedActivations,
                a.ClearedActivations + b.ClearedActivations, a.LinkedTempBasals + b.LinkedTempBasals,
                a.UnmatchedTempBasals + b.UnmatchedTempBasals, a.ClearedTempBasals + b.ClearedTempBasals);
    }
}
