using Nocturne.API.Services.Alerts;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions from the first <see cref="CutShortPumpModeSpan"/>, stored before
/// the store let a span ending at its own start end nothing, on: the spans the two suspension folds opened
/// for the records dated there are reset (<see cref="IStateSpanRepository.ResetPumpSuspensionsAsync"/>), and
/// every such record is folded again in the uploads the server stored them in
/// (<see cref="IDeviceStatusService.ReplayPumpModesAsync"/>, <see cref="ITreatmentService.ReplayPumpSuspensionsAsync"/>).
/// The spans then are what the folds make of the records, with what no fold makes carried over from the
/// rows they replace (<see cref="IStateSpanRepository.CarryPumpSuspensionsAsync"/>,
/// <see cref="IStateSpanRepository.KeepPumpSuspensionEndsAsync"/>). A rebuilt span is a new row, with a new id.
/// </summary>
/// <remarks>
/// <para>The window has no end, so it holds the records dated ahead of the run too: a span left in place
/// after it would already be stored when the records before it are folded again, and the store would end
/// each suspension they open at it, as it ended the cut-short one. It starts where no span before it reaches
/// into it (<see cref="IStateSpanRepository.GetPumpSuspensionWindowStartAsync"/>) and no span in it was
/// opened by a record dated before it (<see cref="IDeviceStatusService.PumpSuspensionWindowStartAsync"/>).</para>
/// <para>The first run finds the window and the next resets it. Each run after folds the next uploads
/// holding <see cref="InputsPerRun"/> records, and the last keeps the ends of the rows replaced. The cursor
/// holds the window's start in whole minutes since the Unix epoch (<see cref="JobCursor.Page"/>) and when the
/// server stored the last upload folded (<see cref="JobCursor.At"/>): unset until the reset, and
/// <see cref="ResetDone"/> after it. A run that throws is retried from the same cursor, so the uploads a
/// failed run folded are folded again, which writes nothing new. The reset is a run of its own so that a fold
/// that fails is never followed by a second reset: that would delete the rows the failed fold wrote, and the
/// user's edits are carried from the latest rows deleted.</para>
/// <para>A span that no stored record ends, such as a suspension whose resume was deleted, keeps the end its
/// replaced row had, even one the store gave it at the start of a span dated ahead: the folds cannot tell
/// that end from one a user set.</para>
/// <para>An upload that arrives between the reset and the last fold is folded against the window part
/// rebuilt, and can end or open a span the rebuild would not have. Only an upload dated in the window
/// does: a resume finding no open suspension, or a suspension opened beside one the rebuild opens again.
/// </para>
/// </remarks>
internal sealed class RefoldCutShortPumpModeSpansJob(
    ILogger<RefoldCutShortPumpModeSpansJob> logger, int inputsPerRun = RefoldCutShortPumpModeSpansJob.InputsPerRun)
    : IScheduledJob
{
    internal const string JobName = "refold-cut-short-pump-mode-spans";

    internal const int InputsPerRun = 10_000;

    /// <summary>The <see cref="JobCursor.At"/> of a window reset with nothing folded yet.</summary>
    internal static readonly DateTimeOffset ResetDone = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// How far past its arrival a span starts to be dated ahead, as <see cref="AlertReadings.AheadOfArrival"/>
    /// judges it; the store's query states that rule in SQL.
    /// </summary>
    private static TimeSpan AheadBy => RustAlertEngine.ClockTolerance();

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        var statuses = run.Services.GetRequiredService<IDeviceStatusService>();
        var treatments = run.Services.GetRequiredService<ITreatmentService>();

        if (run.Cursor is not { Page: { } startMinute } cursor)
        {
            var first = await store.GetFirstCutShortPumpSuspensionAsync(AheadBy, ct);
            if (first is null)
                return JobOutcome.Done;

            var start = await WindowStartAsync(store, statuses, first.Start, ct);
            return JobOutcome.Resume(new JobCursor(Page: WholeMinutes(start)), run.StartedAt);
        }

        var from = DateTime.UnixEpoch.AddMinutes(startMinute);
        if (cursor.At is not { } at)
        {
            if ((await statuses.GetPumpSuspensionInputsAsync(from, null, 1, ct)).Count == 0
                && (await treatments.GetPumpSuspensionInputsAsync(from, null, 1, ct)).Count == 0)
                return JobOutcome.Done;

            await store.ResetPumpSuspensionsAsync(from, ct);
            return JobOutcome.Resume(new JobCursor(At: ResetDone, Page: startMinute), run.StartedAt);
        }

        var storedAfter = at.UtcDateTime;
        var statusInputs = await statuses.GetPumpSuspensionInputsAsync(from, storedAfter, inputsPerRun, ct);
        var treatmentInputs = await treatments.GetPumpSuspensionInputsAsync(from, storedAfter, inputsPerRun, ct);
        List<Input> inputs =
        [
            .. statusInputs.Select(i => new Input(i, Status: true)),
            .. treatmentInputs.Select(i => new Input(i, Status: false)),
        ];
        inputs = [.. inputs.OrderBy(i => i.Record.ArrivedAt).ThenBy(i => !i.Status).ThenBy(i => i.Record.At).ThenBy(i => i.Record.Id)];
        var more = statusInputs.Count >= inputsPerRun || treatmentInputs.Count >= inputsPerRun;
        if (more)
        {
            var through = inputs[inputsPerRun - 1].Record.ArrivedAt;
            inputs = [.. inputs.Where(i => i.Record.ArrivedAt <= through)];
        }

        foreach (var upload in Uploads(inputs))
        {
            List<Guid> ids = [.. upload.Select(i => i.Record.Id)];
            var opened = upload[0].Status
                ? await statuses.ReplayPumpModesAsync(ids, ct)
                : await treatments.ReplayPumpSuspensionsAsync(ids, ct);
            var carried = run.Attempts > 0 ? KeysOf(upload) : opened;
            if (carried.Count > 0)
                await store.CarryPumpSuspensionsAsync(carried, ct);
        }

        logger.LogInformation(
            "Folded {Count} pump suspension record(s) again from {From} for tenant {TenantId}",
            inputs.Count, from, run.Tenant!.TenantId);
        if (more)
        {
            var storedThrough = DateTime.SpecifyKind(inputs[^1].Record.ArrivedAt, DateTimeKind.Utc);
            return JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(storedThrough), Page: startMinute), run.StartedAt);
        }

        await store.KeepPumpSuspensionEndsAsync(from, ct);
        return JobOutcome.Done;
    }

    /// <summary>
    /// Moves <paramref name="start"/> back until no span before it reaches into the window and no span in
    /// it was opened by a record dated before it.
    /// </summary>
    private static async Task<DateTime> WindowStartAsync(
        IStateSpanRepository store, IDeviceStatusService statuses, DateTime start, CancellationToken ct)
    {
        start = AtMinute(start);
        while (true)
        {
            var widened = AtMinute(await store.GetPumpSuspensionWindowStartAsync(
                await statuses.PumpSuspensionWindowStartAsync(start, DateTime.MaxValue, ct), ct));
            if (widened >= start)
                return start;
            start = widened;
        }
    }

    private static DateTime AtMinute(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

    private static int WholeMinutes(DateTime at) => (int)((at - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

    /// <summary>
    /// The records in the uploads they arrived in: consecutive records of one fold stored at one instant
    /// were saved together, and are folded as one batch, as they were.
    /// </summary>
    private static IEnumerable<List<Input>> Uploads(List<Input> inputs)
    {
        var upload = new List<Input>();
        foreach (var input in inputs)
        {
            if (upload.Count > 0 && (upload[0].Status != input.Status || upload[0].Record.ArrivedAt != input.Record.ArrivedAt))
            {
                yield return upload;
                upload = [];
            }

            upload.Add(input);
        }

        if (upload.Count > 0)
            yield return upload;
    }

    /// <summary>
    /// The keys of the spans <paramref name="upload"/> can open, with its arrival. A retried run carries
    /// these rather than the spans each fold opened: the run that failed may have folded an upload and not
    /// carried it, and folding it again opens nothing.
    /// </summary>
    private static Dictionary<string, DateTime> KeysOf(List<Input> upload) =>
        upload.Select(i => (Key: i.Status
                ? PumpSuspensionSpanKeys.OfStatus(i.Record.Id)
                : i.Record.LegacyId is { } legacyId ? PumpSuspensionSpanKeys.OfTreatment(legacyId) : null,
            i.Record.ArrivedAt))
            .Where(k => k.Key is not null)
            .DistinctBy(k => k.Key)
            .ToDictionary(k => k.Key!, k => k.ArrivedAt, StringComparer.Ordinal);

    /// <summary>A record one of the folds reads, and whether it is a pump snapshot rather than a device event.</summary>
    private sealed record Input(StoredArrival Record, bool Status);
}
