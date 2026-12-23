using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump-mode spans from a window's start on: the spans the folds opened for the
/// records dated there are reset (<see cref="IStateSpanRepository.ResetPumpModeSpansAsync"/>), and every
/// such record is folded again in the uploads the server stored them in
/// (<see cref="IDeviceStatusService.ReplayPumpModesAsync"/>, <see cref="ITreatmentService.ReplayPumpSuspensionsAsync"/>).
/// The spans then are what the folds make of the records, with what no fold makes carried over from the
/// rows they replace (<see cref="IStateSpanRepository.CarryPumpModeSpansAsync"/>,
/// <see cref="IStateSpanRepository.KeepPumpModeSpanEndsAsync"/>). A rebuilt span is a new row, with a new id.
/// </summary>
/// <remarks>
/// <para>The window has no end, so it holds the records dated ahead of the run too: a span left in place
/// after it would already be stored when the records before it are folded again, and the store would end
/// each span they open at it. It starts where no span before it reaches into it
/// (<see cref="IStateSpanRepository.GetPumpModeWindowStartAsync"/>) and no span in it was opened by a
/// record dated before it (<see cref="IDeviceStatusService.PumpSuspensionWindowStartAsync"/>).</para>
/// <para>One run resets the window, each run after folds the next uploads holding a page of records, and
/// the last keeps the ends of the rows replaced. The cursor holds the window's start in whole minutes since
/// the Unix epoch (<see cref="JobCursor.Page"/>) and when the server stored the last upload folded
/// (<see cref="JobCursor.At"/>): unset until the reset, and <see cref="ResetDone"/> after it. A run that
/// throws, is cancelled or loses its lease is run again from the same cursor, so the uploads it folded are
/// folded again, which writes nothing new. The reset is a run of its own so that a fold that fails is never
/// followed by a second reset: that would delete the rows the failed fold wrote, and the user's edits are
/// carried from the latest rows deleted.</para>
/// <para>An upload of pump snapshots none of the folds can open or end a span for
/// (<see cref="IDeviceStatusService.GetPumpModeTransitionsAsync"/>) is not folded again: most snapshots
/// repeat the state of the one before, and until the last fold the window has no current pump mode. One that holds
/// a delivering snapshot is folded all the same while a suspension a snapshot opened is open, since it can end that
/// one (<see cref="PumpSuspensionFold.EndContradictedAsync"/>). One it ends keeps the end its replaced row had when that
/// is sooner, so a person's correction stays. Two differences from the live fold are left. A late upload that repeats
/// the state before it makes the live fold fold the stored snapshot after it again, which can open or end a span. The
/// rebuild leaves that upload out, so it can lack that span or that end. And an end a person set past the one the
/// delivering snapshots give is not kept.</para>
/// <para>A span that no stored record ends, such as a suspension whose resume was deleted, keeps the end its
/// replaced row had, even one the store gave it at the start of a span dated ahead: the folds cannot tell
/// that end from one a user set. After a correction of the clocks the spans start at, that end moves as the
/// span's start moved.</para>
/// <para>An upload that arrives between the reset and the last fold is folded against the window part
/// rebuilt, and can end or open a span the rebuild would not have. Only an upload dated in the window
/// does: a resume finding no open suspension, or a span opened beside one the rebuild opens again.</para>
/// </remarks>
internal static class PumpModeSpanRefold
{
    /// <summary>The <see cref="JobCursor.At"/> of a window reset with nothing folded yet.</summary>
    public static readonly DateTimeOffset ResetDone = DateTimeOffset.UnixEpoch;

    /// <summary>The jobs that rebuild pump-mode spans, whose runs count together against <see cref="MaxConcurrency"/>.</summary>
    public const string ConcurrencyGroup = "pump-mode-span-refolds";

    /// <summary>
    /// The most runs of <see cref="ConcurrencyGroup"/> one process holds at once. A rebuild's row is due again
    /// as each run ends, so it is due before the rows of the recurring jobs, and the claim takes the longest
    /// due first: uncapped, tenants mid-rebuild would hold every slot the connectors and the alert sweep need.
    /// </summary>
    public const int MaxConcurrency = 2;

    /// <summary>The most records a run of <see cref="RunAsync"/> folds again, unless a job sets fewer.</summary>
    public const int InputsPerRun = 10_000;

    /// <summary>
    /// Moves <paramref name="start"/> back until no span before it reaches into the window and no span in it
    /// was opened by a record dated before it, then down to the minute.
    /// </summary>
    /// <remarks>
    /// Rounded once, after the search: a start rounded down inside it falls within the loop-mode span ending
    /// there, which draws the window back through the loop-mode line one span at a time.
    /// </remarks>
    public static async Task<DateTime> WindowStartAsync(
        IStateSpanRepository store, IDeviceStatusService statuses, DateTime start, PumpFoldSpans spans, CancellationToken ct)
    {
        while (true)
        {
            var widened = await store.GetPumpModeWindowStartAsync(
                await statuses.PumpSuspensionWindowStartAsync(start, DateTime.MaxValue, ct), spans, ct);
            if (widened >= start)
                return AtMinute(start);
            start = widened;
        }
    }

    public static int WholeMinutes(DateTime at) => (int)((at - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

    /// <summary>How long a run that <see cref="WaitForAsync"/> holds back waits.</summary>
    public static readonly TimeSpan PendingRecheck = TimeSpan.FromMinutes(15);

    /// <summary>
    /// What the first run of a rebuild returns while any of <paramref name="jobs"/>, which rebuild the spans too,
    /// is still to run for the tenant; null when none is.
    /// </summary>
    /// <remarks>
    /// <see cref="ConcurrencyGroup"/> caps runs per process, not per tenant, and the runs of two rebuilds of one
    /// tenant can interleave: one's reset between the other's reset and folds deletes the rows those folds wrote,
    /// and the user's edits are then carried from those rows. Each rebuild finishes once and is never due again,
    /// so one that waits for the others runs alone once it starts. No rebuild may wait for one that waits for it.
    /// </remarks>
    public static async Task<JobOutcome?> WaitForAsync(
        JobRun run, IReadOnlyList<string> jobs, ILogger logger, CancellationToken ct)
    {
        foreach (var job in jobs)
        {
            if (!await run.Services.GetRequiredService<IJobLedger>().IsPendingAsync(job, run.RequiredTenant.TenantId, ct))
                continue;

            logger.LogWarning(
                "Pump-mode spans for tenant {TenantId} wait for {Job} to finish; checking again in {Recheck}",
                run.RequiredTenant.TenantId, job, PendingRecheck);
            return JobOutcome.Resume(null, run.StartedAt + PendingRecheck);
        }

        return null;
    }

    /// <summary>
    /// One run of the rebuild of the window starting at <paramref name="startMinute"/>: the reset when
    /// <paramref name="at"/> is unset, else the fold of the uploads stored after it.
    /// </summary>
    /// <remarks>
    /// <paramref name="moveEndsWithStarts"/> is what <see cref="IStateSpanRepository.KeepPumpModeSpanEndsAsync"/> is given:
    /// true for a rebuild after the clocks the spans start at were corrected.
    /// </remarks>
    public static async Task<JobOutcome> RunAsync(
        JobRun run, int startMinute, DateTimeOffset? at, PumpFoldSpans spans, bool moveEndsWithStarts, int inputsPerRun,
        ILogger logger, CancellationToken ct)
    {
        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        var statuses = run.Services.GetRequiredService<IDeviceStatusService>();
        var treatments = run.Services.GetRequiredService<ITreatmentService>();

        var from = DateTime.UnixEpoch.AddMinutes(startMinute);
        if (at is not { } storedFrom)
        {
            if ((await statuses.GetPumpSuspensionInputsAsync(from, null, 1, ct)).Count == 0
                && (await treatments.GetPumpSuspensionInputsAsync(from, null, 1, ct)).Count == 0)
                return JobOutcome.Done;

            await store.ResetPumpModeSpansAsync(from, WriteOrigin.Backfill, spans, ct);
            return JobOutcome.Resume(new JobCursor(At: ResetDone, Page: startMinute), run.StartedAt);
        }

        var storedAfter = storedFrom.UtcDateTime;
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

        var transitions = statusInputs.Count > 0
            ? await statuses.GetPumpModeTransitionsAsync(from, storedAfter, StoredAt(inputs[^1]), ct)
            : new HashSet<Guid>();
        var folded = 0;
        bool? suspended = null;
        foreach (var upload in Uploads(inputs))
        {
            if (upload[0].Status && !upload.Any(i => transitions.Contains(i.Record.Id)))
            {
                if (!upload.Any(i => i.Record.Delivering))
                    continue;
                suspended ??= await HoldsOpenStatusSuspensionAsync(store, from, ct);
                if (suspended is false)
                    continue;
            }

            suspended = null;

            List<Guid> ids = [.. upload.Select(i => i.Record.Id)];
            var opened = upload[0].Status
                ? await statuses.ReplayPumpModesAsync(ids, WriteOrigin.Backfill, moveEndsWithStarts, ct)
                : await treatments.ReplayPumpSuspensionsAsync(ids, WriteOrigin.Backfill, ct);
            await store.CarryPumpModeSpansAsync(Carried(upload, opened, spans), WriteOrigin.Backfill, spans, ct);
            folded += upload.Count;
        }

        logger.LogInformation(
            "Folded {Folded} of {Count} pump-mode record(s) again from {From} for tenant {TenantId}",
            folded, inputs.Count, from, run.RequiredTenant.TenantId);
        if (more)
            return JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(StoredAt(inputs[^1])), Page: startMinute), run.StartedAt);

        await store.KeepPumpModeSpanEndsAsync(from, WriteOrigin.Backfill, spans, moveEndsWithStarts, ct);
        return JobOutcome.Done;
    }

    private static async Task<bool> HoldsOpenStatusSuspensionAsync(IStateSpanRepository store, DateTime from, CancellationToken ct) =>
        (await store.GetStateSpansAroundAsync(StateSpanCategory.PumpMode, from, from, [], 0, ct)).Any(s =>
            s.EndTimestamp is null && PumpModeLines.IsSuspension(s.State)
            && s.OriginalId?.StartsWith(PumpSuspensionSpanKeys.StatusPrefix, StringComparison.Ordinal) == true);

    private static DateTime AtMinute(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

    private static DateTime StoredAt(Input input) => DateTime.SpecifyKind(input.Record.ArrivedAt, DateTimeKind.Utc);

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
    /// The keys of the spans the fold of <paramref name="upload"/> opened, and of every span its own records can
    /// open, with its arrival. A run stopped part-way, by a failure, a cancellation or a lost lease, may have folded
    /// the upload and not carried it, and folding it again opens nothing; carrying a span again writes nothing.
    /// </summary>
    /// <remarks>
    /// A fold can also open the span of a record stored before the upload: a suspend inside what a late resume cut, or
    /// the status after a late one. A run stopped before it carried that span leaves it uncarried, since only
    /// <paramref name="opened"/> names it.
    /// </remarks>
    private static Dictionary<string, DateTime> Carried(
        List<Input> upload, IReadOnlyDictionary<string, DateTime> opened, PumpFoldSpans spans)
    {
        var carried = upload.SelectMany(i => KeysOf(i, spans).Select(key => (Key: key, i.Record.ArrivedAt)))
            .DistinctBy(k => k.Key)
            .ToDictionary(k => k.Key, k => k.ArrivedAt, StringComparer.Ordinal);
        foreach (var (key, arrived) in opened)
            carried[key] = arrived;
        return carried;
    }

    private static IEnumerable<string> KeysOf(Input input, PumpFoldSpans spans)
    {
        if (!input.Status)
        {
            if (input.Record.LegacyId is { } legacyId)
                yield return PumpSuspensionSpanKeys.OfDeviceEvent(legacyId);
            yield break;
        }

        yield return PumpSuspensionSpanKeys.OfStatus(input.Record.Id);
        if (spans == PumpFoldSpans.SuspensionsAndLoopModes)
            yield return PumpModeSpanKeys.Of(input.Record.Id);
    }

    /// <summary>A record one of the folds reads, and whether it is a pump snapshot rather than a device event.</summary>
    private sealed record Input(StoredArrival Record, bool Status);
}
