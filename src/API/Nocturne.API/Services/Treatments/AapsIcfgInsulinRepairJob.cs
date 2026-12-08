using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Repairs what AAPS doses stored before the legacy write linked them hold: each AAPS bolus that holds the
/// insulin of an <c>icfg</c> and no patient insulin is linked to the insulin its <c>insulinLabel</c> names
/// (<see cref="PatientInsulinLinker"/>), and the curve the write invented for an <c>icfg</c> is cleared
/// from the bolus and from the profile switch that carries it.
/// </summary>
/// <remarks>
/// <para>
/// Two steps, counted apart. The link step never creates an insulin: a label that names none the person
/// has leaves the dose unlinked. A stored record keeps no <c>icfg</c>, only the context built from it, so an
/// AAPS record (<see cref="ProfileActivations.ProfileActivationSource.IsAaps"/>: <c>app</c> or an
/// <c>openaps://AndroidAPS</c> uploader) whose context is unlinked and holds a DIA and a peak is the
/// <c>icfg</c>'s. The curve step clears <see cref="InventedCurve"/> only from such a context, so a curve the
/// person's insulin or another source supplied stays.
/// </para>
/// <para>
/// Rows are rewritten in place under the system's audit actor, with no realtime broadcast. Their v1 and v3
/// documents do not change, but a history client is sent each rewritten row once more, as a save stamps it.
/// A second run reads the same rows and writes nothing.
/// </para>
/// </remarks>
internal sealed class AapsIcfgInsulinRepairJob(ILogger<AapsIcfgInsulinRepairJob> logger, int pagesPerRun = AapsIcfgInsulinRepairJob.PagesPerRun)
    : IScheduledJob
{
    internal const string JobName = "aaps-icfg-insulin-repair";

    internal const int PagesPerRun = 20;

    /// <summary>The curve the legacy write gave every <c>icfg</c> though AAPS sends none.</summary>
    internal const string InventedCurve = "rapid-acting";

    private const int BolusPhase = 0;
    private const int ActivationPhase = 1;

    private static readonly string NoInsulin = Guid.Empty.ToString();

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.Tenant!.TenantId;
        var insulins = (await run.Services.GetRequiredService<IPatientInsulinRepository>().GetAllAsync(ct)).ToList();
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();

        var (phase, after) = (run.Cursor?.Page ?? BolusPhase, run.Cursor?.Id ?? Guid.Empty);
        var total = new Repaired(0, 0, 0, 0);
        for (var pages = 0; pages < pagesPerRun; pages++)
        {
            await using var db = await contexts.CreateAsync(ct);
            var (last, page) = phase == BolusPhase
                ? await RepairBolusPageAsync(db, insulins, after, ct)
                : await RepairActivationPageAsync(db, after, ct);
            total += page;

            if (last is { } id)
            {
                after = id;
                await Task.Delay(page.Written > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
            }
            else if (phase == BolusPhase)
                (phase, after) = (ActivationPhase, Guid.Empty);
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

    private static async Task<(Guid? Last, Repaired Repaired)> RepairBolusPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, Guid after, CancellationToken ct)
    {
        var page = await db.Boluses
            .FromSql($"""
                SELECT * FROM boluses
                WHERE deleted_at IS NULL
                  AND (lower(app) = 'aaps' OR lower(device) LIKE 'openaps://androidaps%')
                  AND insulin_context ->> 'PatientInsulinId' = {NoInsulin}
                """)
            .Where(b => b.Id > after)
            .OrderBy(b => b.Id)
            .Take(TenantSweepPaging.PageSize)
            .ToListAsync(ct);
        if (page.Count == 0)
            return (null, new Repaired(0, 0, 0, 0));

        int cleared = 0, linked = 0, unmatched = 0;
        foreach (var bolus in page)
        {
            var stored = JsonSerializer.Deserialize<TreatmentInsulinContext>(bolus.InsulinContextJson!)!;
            if (stored is not { Dia: > 0, Peak: > 0 })
                continue;

            var context = ClearInventedCurve(stored);
            if (context != stored)
                cleared++;

            if (PatientInsulinLinker.Link(context, insulins, InsulinRole.Bolus) is { } link)
            {
                context = link;
                linked++;
            }
            else if (!string.IsNullOrWhiteSpace(context.InsulinName))
                unmatched++;

            if (context != stored)
                bolus.InsulinContextJson = JsonSerializer.Serialize(context);
        }

        await db.SaveChangesAsync(ct);
        return (page[^1].Id, new Repaired(linked, unmatched, cleared, 0));
    }

    private static async Task<(Guid? Last, Repaired Repaired)> RepairActivationPageAsync(
        NocturneDbContext db, Guid after, CancellationToken ct)
    {
        var page = await db.ProfileActivations
            .FromSql($"""
                SELECT * FROM profile_activations
                WHERE deleted_at IS NULL
                  AND (lower(app) = 'aaps' OR lower(entered_by) LIKE 'openaps://androidaps%')
                  AND snapshot -> 'Insulin' ->> 'Curve' = {InventedCurve}
                  AND snapshot -> 'Insulin' ->> 'PatientInsulinId' = {NoInsulin}
                """)
            .Where(a => a.Id > after)
            .OrderBy(a => a.Id)
            .Take(TenantSweepPaging.PageSize)
            .ToListAsync(ct);
        if (page.Count == 0)
            return (null, new Repaired(0, 0, 0, 0));

        foreach (var activation in page)
        {
            var snapshot = JsonNode.Parse(activation.SnapshotJson!)!;
            snapshot["Insulin"]!["Curve"] = null;
            activation.SnapshotJson = snapshot.ToJsonString();
        }

        await db.SaveChangesAsync(ct);
        return (page[^1].Id, new Repaired(0, 0, 0, page.Count));
    }

    private async Task ReportAsync(JobRun run, Guid tenantId, Repaired total, CancellationToken ct)
    {
        if (total.Linked + total.Cleared + total.ClearedActivations == 0)
            return;

        await run.Services.GetRequiredService<ILegacyReadCacheInvalidation>().WrittenAsync([typeof(Bolus), typeof(ProfileActivation)]);
        await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Statistics, ct);
        logger.LogInformation(
            "Linked {Linked} AAPS bolus(es) to a patient insulin and left {Unmatched} unlinked, cleared the invented curve of {Cleared} bolus(es) and {Activations} profile switch(es) for tenant {TenantId}",
            total.Linked, total.Unmatched, total.Cleared, total.ClearedActivations, tenantId);
    }

    private readonly record struct Repaired(int Linked, int Unmatched, int Cleared, int ClearedActivations)
    {
        public int Written => Linked + Cleared + ClearedActivations;

        public static Repaired operator +(Repaired a, Repaired b) =>
            new(a.Linked + b.Linked, a.Unmatched + b.Unmatched, a.Cleared + b.Cleared, a.ClearedActivations + b.ClearedActivations);
    }
}
