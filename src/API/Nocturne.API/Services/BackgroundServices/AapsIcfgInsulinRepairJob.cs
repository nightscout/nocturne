using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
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
/// (<see cref="Nocturne.Core.Models.UploadedAppFields.IsAaps"/>: <c>app</c> or an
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
/// <para>
/// The cursor is the date and row id of the last record read, in the phase at <see cref="JobCursor.Page"/>. One with no
/// date is a place in the order of row ids, which an older version walked by, so its phase starts again.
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

    /// <summary>An insulin context linked to no patient insulin.</summary>
    private const string Unlinked = """{"PatientInsulinId": "00000000-0000-0000-0000-000000000000"}""";

    private const string UnlinkedSnapshot = $$"""{"Insulin": {{Unlinked}}}""";

    private const string UnlinkedInvention = $$"""{"PatientInsulinId": "00000000-0000-0000-0000-000000000000", "Curve": "{{InventedCurve}}"}""";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="BackfillJobs.MaxConcurrency"/>
    public int MaxConcurrency => BackfillJobs.MaxConcurrency;

    public string ConcurrencyGroup => BackfillJobs.ConcurrencyGroup;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var insulins = (await run.Services.GetRequiredService<IPatientInsulinRepository>().GetAllAsync(ct)).ToList();
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();

        var phase = run.Cursor?.Page ?? BolusPhase;
        var after = run.Cursor is { At: { } at, Id: { } id } ? new TimedKey(at.UtcDateTime, id) : TimedKey.Start;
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

            if (last is { } key)
            {
                after = key;
                await Task.Delay(page.Written > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
            }
            else if (phase != TempBasalPhase)
                (phase, after) = (phase + 1, TimedKey.Start);
            else
            {
                await ReportAsync(run, tenantId, total, ct);
                return JobOutcome.Done;
            }
        }

        await ReportAsync(run, tenantId, total, ct);
        return JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(after.At, TimeSpan.Zero), Id: after.Id, Page: phase), run.StartedAt);
    }

    internal static TreatmentInsulinContext ClearInventedCurve(TreatmentInsulinContext context) =>
        context is { Curve: InventedCurve } && context.PatientInsulinId == Guid.Empty
            ? context with { Curve = null }
            : context;

    private static Task<(TimedKey? Last, Repaired Repaired)> RepairBolusPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, TimedKey after, CancellationToken ct) =>
        RepairPageAsync(
            db, db.Boluses,
            b => (b.App!.ToLower() == "aaps" || b.Device!.ToLower().StartsWith("openaps://androidaps"))
                && EF.Functions.JsonContains(b.InsulinContextJson!, Unlinked),
            after,
            b => JsonSerializer.Deserialize<TreatmentInsulinContext>(b.InsulinContextJson!)!,
            (b, context) => b.InsulinContextJson = JsonSerializer.Serialize(context),
            insulins, InsulinRole.Bolus,
            (linked, unmatched, cleared) => new Repaired(Linked: linked, Unmatched: unmatched, Cleared: cleared),
            ct);

    private static async Task<(TimedKey? Last, Repaired Repaired)> RepairPageAsync<T>(
        NocturneDbContext db, IQueryable<T> rows, Expression<Func<T, bool>> candidate, TimedKey after,
        Func<T, TreatmentInsulinContext> read, Action<T, TreatmentInsulinContext> write,
        IReadOnlyList<PatientInsulin> insulins, InsulinRole role, Func<int, int, int, Repaired> counts, CancellationToken ct)
        where T : class, IV4TimeSeriesEntity
    {
        var page = await rows.After(after).ReadPageAsync(
            TenantSweepPaging.PageSize, r => new TimedKey(r.Timestamp, r.Id), candidate, ct);
        var repaired = default(Repaired);
        if (page.Found.Count == 0)
            return (page.Next, repaired);

        Guid[] ids = [.. page.Found.Select(key => key.Id)];
        foreach (var row in await db.ReadPlannedForAsync(
            ids.Length, token => rows.Where(candidate).Where(r => ids.Contains(r.Id)).ToListAsync(token), ct))
        {
            var stored = read(row);
            var (context, linked, unmatched, cleared) = RepairContext(stored, insulins, role);
            repaired += counts(linked, unmatched, cleared);
            if (context != stored)
                write(row, context);
        }

        await db.SaveChangesAsync(ct);
        return (page.Next, repaired);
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

    private static Task<(TimedKey? Last, Repaired Repaired)> RepairActivationPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, TimedKey after, CancellationToken ct) =>
        RepairPageAsync(
            db, db.ProfileActivations,
            a => (a.App!.ToLower() == "aaps" || a.EnteredBy!.ToLower().StartsWith("openaps://androidaps"))
                && EF.Functions.JsonContains(a.SnapshotJson!, UnlinkedSnapshot),
            after,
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

    private static Task<(TimedKey? Last, Repaired Repaired)> RepairTempBasalPageAsync(
        NocturneDbContext db, IReadOnlyList<PatientInsulin> insulins, TimedKey after, CancellationToken ct) =>
        RepairPageAsync(
            db, db.TempBasals,
            t => EF.Functions.JsonContains(t.InsulinContextJson!, UnlinkedInvention),
            after,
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
