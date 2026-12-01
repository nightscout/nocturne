using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump-mode spans from a window's start on: the spans the folds opened for the
/// records dated there are reset (<see cref="IStateSpanRepository.ResetPumpSuspensionsAsync"/>), and every
/// such record is folded again in the uploads the server stored them in
/// (<see cref="IDeviceStatusService.ReplayPumpModesAsync"/>, <see cref="ITreatmentService.ReplayPumpSuspensionsAsync"/>).
/// The spans then are what the folds make of the records, with what no fold makes carried over from the
/// rows they replace (<see cref="IStateSpanRepository.CarryPumpSuspensionsAsync"/>,
/// <see cref="IStateSpanRepository.KeepPumpSuspensionEndsAsync"/>). A rebuilt span is a new row, with a new id.
/// </summary>
/// <remarks>
/// <para>The window has no end, so it holds the records dated ahead of the run too: a span left in place
/// after it would already be stored when the records before it are folded again, and the store would end
/// each span they open at it. It starts where no span before it reaches into it
/// (<see cref="IStateSpanRepository.GetPumpSuspensionWindowStartAsync"/>) and no span in it was opened by a
/// record dated before it (<see cref="IDeviceStatusService.PumpSuspensionWindowStartAsync"/>).</para>
/// <para>One run resets the window, each run after folds the next uploads holding a page of records, and
/// the last keeps the ends of the rows replaced. The cursor holds the window's start in whole minutes since
/// the Unix epoch (<see cref="JobCursor.Page"/>) and when the server stored the last upload folded
/// (<see cref="JobCursor.At"/>): unset until the reset, and <see cref="ResetDone"/> after it. A run that
/// throws is retried from the same cursor, so the uploads a failed run folded are folded again, which writes
/// nothing new. The reset is a run of its own so that a fold that fails is never followed by a second reset:
/// that would delete the rows the failed fold wrote, and the user's edits are carried from the latest rows
/// deleted.</para>
/// <para>A span that no stored record ends, such as a suspension whose resume was deleted, keeps the end its
/// replaced row had, even one the store gave it at the start of a span dated ahead: the folds cannot tell
/// that end from one a user set.</para>
/// <para>An upload that arrives between the reset and the last fold is folded against the window part
/// rebuilt, and can end or open a span the rebuild would not have. Only an upload dated in the window
/// does: a resume finding no open suspension, or a span opened beside one the rebuild opens again.</para>
/// </remarks>
internal static class PumpModeSpanRefold
{
    /// <summary>The <see cref="JobCursor.At"/> of a window reset with nothing folded yet.</summary>
    public static readonly DateTimeOffset ResetDone = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// Moves <paramref name="start"/> back, to the minute, until no span before it reaches into the window
    /// and no span in it was opened by a record dated before it.
    /// </summary>
    public static async Task<DateTime> WindowStartAsync(
        IStateSpanRepository store, IDeviceStatusService statuses, DateTime start, PumpFoldSpans spans, CancellationToken ct)
    {
        start = AtMinute(start);
        while (true)
        {
            var widened = AtMinute(await store.GetPumpSuspensionWindowStartAsync(
                await statuses.PumpSuspensionWindowStartAsync(start, DateTime.MaxValue, ct), spans, ct));
            if (widened >= start)
                return start;
            start = widened;
        }
    }

    public static int WholeMinutes(DateTime at) => (int)((at - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

    /// <summary>
    /// One run of the rebuild of the window starting at <paramref name="startMinute"/>: the reset when
    /// <paramref name="at"/> is unset, else the fold of the uploads stored after it.
    /// </summary>
    public static async Task<JobOutcome> RunAsync(
        JobRun run, int startMinute, DateTimeOffset? at, PumpFoldSpans spans, int inputsPerRun, ILogger logger,
        CancellationToken ct)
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

            await store.ResetPumpSuspensionsAsync(from, spans, ct);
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

        foreach (var upload in Uploads(inputs))
        {
            List<Guid> ids = [.. upload.Select(i => i.Record.Id)];
            var opened = upload[0].Status
                ? await statuses.ReplayPumpModesAsync(ids, ct)
                : await treatments.ReplayPumpSuspensionsAsync(ids, ct);
            var carried = run.Attempts > 0 ? KeysOf(upload, spans) : opened;
            if (carried.Count > 0)
                await store.CarryPumpSuspensionsAsync(carried, spans, ct);
        }

        logger.LogInformation(
            "Folded {Count} pump-mode record(s) again from {From} for tenant {TenantId}",
            inputs.Count, from, run.Tenant!.TenantId);
        if (more)
        {
            var storedThrough = DateTime.SpecifyKind(inputs[^1].Record.ArrivedAt, DateTimeKind.Utc);
            return JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(storedThrough), Page: startMinute), run.StartedAt);
        }

        await store.KeepPumpSuspensionEndsAsync(from, spans, ct);
        return JobOutcome.Done;
    }

    private static DateTime AtMinute(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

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
    private static Dictionary<string, DateTime> KeysOf(List<Input> upload, PumpFoldSpans spans) =>
        upload.SelectMany(i => KeysOf(i, spans).Select(key => (Key: key, i.Record.ArrivedAt)))
            .DistinctBy(k => k.Key)
            .ToDictionary(k => k.Key, k => k.ArrivedAt, StringComparer.Ordinal);

    private static IEnumerable<string> KeysOf(Input input, PumpFoldSpans spans)
    {
        if (!input.Status)
        {
            if (input.Record.LegacyId is { } legacyId)
                yield return PumpSuspensionSpanKeys.OfTreatment(legacyId);
            yield break;
        }

        yield return PumpSuspensionSpanKeys.OfStatus(input.Record.Id);
        if (spans == PumpFoldSpans.SuspensionsAndLoopModes)
            yield return PumpModeSpanKeys.Of(input.Record.Id);
    }

    /// <summary>A record one of the folds reads, and whether it is a pump snapshot rather than a device event.</summary>
    private sealed record Input(StoredArrival Record, bool Status);
}
