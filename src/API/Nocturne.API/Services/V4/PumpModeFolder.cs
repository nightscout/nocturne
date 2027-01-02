using System.Runtime.CompilerServices;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Audit;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Folds stored pump snapshots into the <see cref="StateSpanCategory.PumpMode"/> spans, whichever API
/// uploaded them: a suspension while the pump says it is suspended, and the loop mode it reports (<see cref="PumpModeReport"/>).
/// </summary>
public interface IPumpModeFolder
{
    /// <summary>
    /// Folds the stored snapshots <paramref name="written"/> names, those of one upload, and writes the spans that
    /// changed. Folding them again writes nothing.
    /// </summary>
    Task FoldWrittenAsync(IReadOnlyCollection<PumpSnapshot> written, WriteOrigin origin, CancellationToken ct = default);
}

/// <inheritdoc/>
/// <remarks>
/// The fold runs in a job scope of its own that reads as the uploader, past its history clamp where it decides what to
/// write, as the fold of a v1 or v3 status does. It answers nothing, and the spans keep the uploader as their writer,
/// as the snapshots do.
/// </remarks>
internal sealed class WrittenPumpModeFolder(
    IServiceProvider scope, IAuditContext auditContext) : IPumpModeFolder
{
    public const string AuditEndpoint = "pump-mode-fold";

    /// <inheritdoc/>
    public async Task FoldWrittenAsync(IReadOnlyCollection<PumpSnapshot> written, WriteOrigin origin, CancellationToken ct = default)
    {
        if (written.Count == 0)
            return;

        await using var job = TenantJobScope.OpenFor(scope, TenantReader.Of(scope), AuditEndpoint);
        if (job.ServiceProvider.GetRequiredService<IAuditContext>() is AuditContext audit)
            audit.KeptWriterGrantId = auditContext.WriterGrantId;
        var stored = await job.ServiceProvider.GetRequiredService<IPumpSnapshotRepository>()
            .GetByIdsPastClampAsync([.. written.Select(p => p.Id)], ct);
        if (stored.Count > 0)
        {
            var kept = new List<RefusedUpload>();
            await job.ServiceProvider.GetRequiredService<PumpModeFolder>().FoldAndWriteAsync(
                stored, origin, ct,
                kept: (span, category) => kept.Add(new(
                    "device status", StateSpanWriteScopeGuard.KeptReason(category), null, null, span.Source)));
            if (kept.Count > 0)
                await scope.GetRequiredService<IRejectedUploadRecorder>().RecordAsync(kept, CancellationToken.None);
        }
    }
}

/// <summary>The fold behind <see cref="IPumpModeFolder"/>, for a caller that folds in its own scope.</summary>
internal sealed class PumpModeFolder(IPumpSnapshotRepository pumpSnapshots, IStateSpanService stateSpans, IDeviceEventRepository events)
{
    /// <summary>
    /// Folds <paramref name="written"/> on their own, with no other fold sharing the spans, and writes what changed.
    /// The parameters are those of <see cref="FoldAsync"/>, and <paramref name="rebuilt"/>, given by a rebuild: the spans
    /// it reset, whose replaced rows the write carries (<see cref="IStateSpanService.WriteRefoldedPumpModeSpansAsync"/>).
    /// </summary>
    /// <returns>The spans as folded.</returns>
    public async Task<SpanState> FoldAndWriteAsync(
        IReadOnlyCollection<PumpSnapshot> written, WriteOrigin origin, CancellationToken ct,
        DateTime? storedBy = null, bool moveEndsWithStarts = false, PumpFoldSpans? rebuilt = null, bool storedBefore = false,
        Action<StateSpan, StateSpanCategory>? kept = null)
    {
        var owners = new Dictionary<StateSpan, Guid>(ReferenceEqualityComparer.Instance);
        var spans = new SpanState(await SpansAroundAsync(written, ct));
        await FoldAsync(written, spans, owners, ct, storedBy, moveEndsWithStarts, storedBefore);
        if (rebuilt is { } which)
            await stateSpans.WriteRefoldedPumpModeSpansAsync(spans.Changed, spans.Opened, origin, which, ct);
        else
            await spans.WriteAsync(stateSpans, new DecompositionResult(), owners, origin, ct, kept: kept);
        return spans;
    }

    /// <summary>
    /// The pump-mode spans open or overlapping the observations of <paramref name="snapshots"/>, each one's
    /// timestamp and its transition's <see cref="PumpModeSpanClock.Transition.ReadAt"/>, and the first
    /// <see cref="PumpModeSpanClock.FollowingRead"/> after them from each of their pumps.
    /// </summary>
    public async Task<IReadOnlyList<StateSpan>> SpansAroundAsync(
        IReadOnlyCollection<PumpSnapshot> snapshots, CancellationToken ct)
    {
        var transitions = snapshots.SelectMany(p => TransitionOf(p).ReadAt.Append(p.Timestamp)).ToList();
        return transitions.Count == 0
            ? []
            : await stateSpans.GetStateSpansAroundPastClampAsync(
                StateSpanCategory.PumpMode, transitions.Min(), transitions.Max(),
                [.. snapshots.Select(p => p.Device).Distinct()], PumpModeSpanClock.FollowingRead, ct);
    }

    /// <summary>
    /// Folds each of <paramref name="stored"/>, and the snapshot it is now the prior of (<see cref="PumpFoldSuccessors"/>),
    /// oldest first, into the <see cref="StateSpanCategory.PumpMode"/> spans, each against the newest snapshot
    /// dated strictly before it (of those dated alike, the one with the lowest id). A span a successor's fold
    /// opens or changes belongs to the snapshot of <paramref name="stored"/> that made it a successor. For the
    /// suspension, the priors and successors are those among the snapshots that say whether the pump is suspended
    /// (<see cref="ReportedSuspensions"/>).
    /// </summary>
    /// <remarks>
    /// <para>Given <paramref name="storedBy"/>, only the snapshots stored by then are priors or successors: stored
    /// snapshots folded again are judged against the prior their first fold had, as a snapshot stored after
    /// them was not there. A live batch reads every stored snapshot, since one sent again keeps the time it
    /// was first stored, which says nothing of what it is folded against now. So does a stored snapshot folded again because
    /// a record around it went, which <paramref name="storedBefore"/> says no writer sent now
    /// (<see cref="StateSpan.OpenedFromRecordAt"/>).</para>
    /// <para>An unchanged snapshot is folded too: its spans may not have been written when it was, since the
    /// snapshots and the spans commit separately. The already-folded guards in
    /// <see cref="PumpSuspensionFold"/> and <see cref="FoldPumpMode"/> make a second fold write nothing. They
    /// look for the spans keyed to each snapshot and its prior, and for the spans a transition ended, which
    /// are read by key and by the ends each transition can give (<see cref="PumpModeSpanClock.Transition.Ends"/>),
    /// since <see cref="PumpModeSpanClock.OpensAt"/> can start one outside the window the fold reads.</para>
    /// </remarks>
    public async Task FoldAsync(
        IEnumerable<PumpSnapshot> stored, SpanState spans, Dictionary<StateSpan, Guid> owners, CancellationToken ct,
        DateTime? storedBy = null, bool moveEndsWithStarts = false, bool storedBefore = false)
    {
        var batch = stored.ToList();
        if (batch.Count == 0)
            return;

        var timeline = await pumpSnapshots.GetTimelineAsync(
            batch.Min(p => p.Timestamp), batch.Max(p => p.Timestamp), storedBy, ct);
        var priors = timeline.OrderBy(p => p.Timestamp).ThenBy(p => p.Id).ToList();
        var modePriors = priors.DistinctBy(p => p.Timestamp).ToList();
        var modeSuccessors = PumpFoldSuccessors.Of(batch, priors);
        var reported = await ReportedSuspensions.ReadAsync(
            pumpSnapshots, batch, timeline, HoldsAStatusSuspension(spans, batch), storedBy, ct);
        var suspensionSuccessors = PumpFoldSuccessors.Of(batch, reported.Snapshots);
        var successors = new Dictionary<Guid, (PumpSnapshot Successor, PumpSnapshot Follows)>(modeSuccessors);
        foreach (var (id, successor) in suspensionSuccessors)
            successors.TryAdd(id, successor);

        await ReadSuspensionsAroundAsync(
            [.. suspensionSuccessors.Values.Where(s => s.Successor.SaysSuspended() == true).Select(s => TransitionOf(s.Successor).At)
                .Where(at => !HoldsASuspensionAt(spans, at))],
            spans, ct);
        var since = await SuspendedSinceAsync(
            reported, [.. batch.Select(p => p.Id), .. suspensionSuccessors.Keys], storedBy, ct);
        PumpModeSpanClock.Transition EndOf(ReportedSuspensions.Expiry expiry) => Since(TransitionOf(expiry), expiry.Status, since);

        var ids = batch.Select(p => p.Id).ToHashSet();
        // Of a snapshot that is only a successor for its pump mode, the reports around it were not read.
        bool FoldsSuspensionOf(PumpSnapshot pump) => ids.Contains(pump.Id) || suspensionSuccessors.ContainsKey(pump.Id);
        var repeatsADeleted = await SentAgainAfterADeleteAsync(batch, timeline, ct);
        var newest = batch.MaxBy(p => p.Timestamp)!;
        PumpSnapshot OwnerOf(PumpSnapshot pump) =>
            successors.TryGetValue(pump.Id, out var successor) ? successor.Follows : pump;
        // The expiries first: the snapshot that ends one can open the next suspension.
        var folds = reported.Expiries.Select(expiry => new PumpFold(
                expiry.First,
                successors.TryGetValue(expiry.Status.Id, out var successor)
                    ? successor.Follows
                    : batch.Where(p => p.Timestamp >= expiry.Status.Timestamp).MinBy(p => p.Timestamp) ?? newest,
                new PumpTransition.Resume(EndOf(expiry))
                {
                    Prior = expiry.Delivering is { } delivering ? SuspendOf(expiry.Status, delivering.Device) : null,
                }))
            .Concat(batch.Concat(successors.Values.Select(s => s.Successor)).Select(pump => new PumpFold(
                pump, OwnerOf(pump),
                !FoldsSuspensionOf(pump) || repeatsADeleted.Contains(pump.Id) ? null
                    : SuspensionOf(pump, reported.SuspendedBefore(pump.Timestamp), successors.ContainsKey(pump.Id), since)
                        ?? (reported.EndsASilence(pump) ? new PumpTransition.Resume(TransitionOf(pump)) : null))
            {
                FoldsMode = ids.Contains(pump.Id) || modeSuccessors.ContainsKey(pump.Id),
                RepeatsASuspended = FoldsSuspensionOf(pump) && reported.SuspendedBefore(pump.Timestamp) is not null && pump.SaysSuspended() == true,
            }))
            .OrderBy(f => f.Pump.Timestamp)
            .ToList();

        var openers = timeline.Concat(reported.Snapshots).DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        var expired = new ExpiredSuspensions(pumpSnapshots, stateSpans, storedBy);
        folds = await WithSuspendsAfterAnExpiryAsync(folds, expired, spans, openers, successors.ContainsKey, ct);
        await ReadGuardedSpansAsync(folds, spans, ct);
        // A suspension that expired can have ended long before the batch, at an end none of its transitions gives. It may
        // have before a resume whose suspend arrived after it, or is old, or with a snapshot between the two that does not say.
        bool MayHaveExpired(PumpTransition.Resume resume, PumpTransition.Suspend prior) =>
            prior.Clock.ArrivedAt > resume.Clock.ArrivedAt || resume.Clock.SuspendedAt is not null
            || timeline.Any(p => p.Timestamp > prior.Clock.SentAt && p.Timestamp < resume.Clock.SentAt);
        await expired.ReadAroundAsync(
            [.. reported.Expiries.Select(e => TransitionOf(e.Status))
                .Concat(folds.Select(f => f.Suspension).OfType<PumpTransition.Resume>()
                    .Where(r => r.Prior is { } prior && MayHaveExpired(r, prior)).Select(r => r.Prior!.Clock))
                .Where(t => !HoldsASuspensionAt(spans, SuspendedAt(t)))],
            spans[StateSpanCategory.PumpMode], ct);
        folds = await WithoutCountedPriorsAsync(folds, expired, spans, openers, ct);
        var openerOf = await OpenersAsync(spans, openers, ct);
        var transitions = folds.Select(f => f.Suspension).OfType<PumpTransition>().ToList();
        var endsOfExpired = await expired.EndsAroundAsync(
            [.. transitions.OfType<PumpTransition.Resume>()], spans[StateSpanCategory.PumpMode], openerOf, ct);
        var statuses = new StoredStatuses(
            pumpSnapshots, stateSpans, events, batch, reported,
            [.. reported.Expiries.Select(EndOf), .. endsOfExpired],
            folds.Where(f => f.Suspension is not null).ToDictionary(f => f.Suspension!, f => f.Pump), storedBy);
        await statuses.ReadResumedRunsAsync(folds.Where(f => f.RepeatsASuspended).Select(f => f.Pump), spans, ct);
        if (statuses.ResumedRuns.Count > 0)
        {
            // A suspension that the resume event ended can be before the window read around the batch.
            await ReadSuspensionsAroundAsync(
                [.. transitions.OfType<PumpTransition.Resume>().Select(r => r.Prior).OfType<PumpTransition.Suspend>()
                    .Where(p => statuses.ResumedRuns.Any(r => r.Holds(p.Key)) && !HoldsASuspensionAt(spans, p.At)).Select(p => p.At)],
                spans, ct);
            openerOf = await OpenersAsync(spans, openers, ct);
        }

        await statuses.ReadRepeatedAsync(spans[StateSpanCategory.PumpMode], ct);
        var counted = PastACutEnd(transitions, spans[StateSpanCategory.PumpMode], openerOf, statuses.Repeated);
        await statuses.ReadStoredResumesAsync(transitions, counted, spans, ct);
        var suspensionFold = await PumpSuspensionFold.OpenAsync(spans, transitions, statuses, openerOf, ct);
        foreach (var fold in folds)
        {
            var owner = fold.Owner.CorrelationId ?? Guid.Empty;
            DateTime? storedAt = storedBy is null && !storedBefore && ids.Contains(fold.Pump.Id) ? null : fold.Pump.Timestamp;
            if (fold.Suspension is not null)
            {
                var folded = suspensionFold.Fold(fold.Suspension);
                foreach (var span in folded.Ended)
                    owners[span] = owner;
                if (folded.Opened is { } opened)
                {
                    owners[opened] = owner;
                    opened.OpenedFromRecordAt = storedAt;
                }
            }

            if (!fold.FoldsMode)
                continue;
            foreach (var span in FoldPumpMode(
                fold.Pump, ReportedSuspensions.NewestBefore(modePriors, fold.Pump.Timestamp), spans, openerOf,
                span => OpenerId(span) is { } id ? openers.GetValueOrDefault(id) : null))
            {
                owners[span] = owner;
                if (span.OriginalId == $"{ModeSpanKey}{fold.Pump.Id}")
                    span.OpenedFromRecordAt = storedAt;
            }
        }

        var contradicted = await suspensionFold.EndContradictedAsync(
            RepeatedDeliveries(batch, reported.Snapshots),
            sentAt => RepeatedDeliveriesAsync(sentAt, newest.Timestamp, storedBy, ct),
            span => storedBy is null ? Task.FromResult<(DateTime End, bool Expired)?>(null) : ReplacedEndAsync(span, moveEndsWithStarts, ct));
        foreach (var span in contradicted.Concat(suspensionFold.EndRepeated()))
            owners[span] = newest.CorrelationId ?? Guid.Empty;
        await EndJoinedAtTheirLimitAsync(suspensionSuccessors.Values, expired, spans, openers, owners, storedBy, ct);
    }

    /// <summary>
    /// The snapshots of <paramref name="batch"/> that say again what one stored for the same time says, from the same device
    /// and with the same pump clock, whose suspension a person deleted. An app that names no sync identifier has each send
    /// stored as a new row.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> SentAgainAfterADeleteAsync(
        List<PumpSnapshot> batch, IReadOnlyList<PumpSnapshot> timeline, CancellationToken ct)
    {
        var earlier = batch.Where(p => p.SaysSuspended() == true)
            .SelectMany(p => timeline
                .Where(o => o.Id != p.Id && o.SaysSuspended() == true && o.CreatedAt < p.CreatedAt
                    && (o.Timestamp, o.Device, o.Clock) == (p.Timestamp, p.Device, p.Clock))
                .Select(o => (p.Id, Key: PumpSuspensionSpanKeys.OfStatus(o.Id))))
            .ToList();
        if (earlier.Count == 0)
            return new HashSet<Guid>();

        var deleted = await stateSpans.GetDeletedPumpSuspensionsAsync([.. earlier.Select(e => e.Key).Distinct(StringComparer.Ordinal)], ct);
        return earlier.Where(e => deleted.Contains(e.Key)).Select(e => e.Id).ToHashSet();
    }

    /// <summary>
    /// Adds to <paramref name="spans"/> the suspensions that hold one of <paramref name="times"/>, when suspended snapshots
    /// after the batch are folded again. The window read around the batch ends before them, and holds past it only the spans of the
    /// batch's devices, so a suspension a pump event opened would be missing and a second one would open inside it.
    /// </summary>
    private async Task ReadSuspensionsAroundAsync(IReadOnlyCollection<DateTime> times, SpanState spans, CancellationToken ct)
    {
        if (times.Count == 0)
            return;

        var pumpModes = spans[StateSpanCategory.PumpMode];
        var held = pumpModes.Select(s => s.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var read = await stateSpans.GetStateSpansAroundPastClampAsync(StateSpanCategory.PumpMode, times.Min(), times.Max(), [], 0, ct);
        pumpModes.AddRange(read.Where(s => PumpModeLines.IsSuspension(s.State) && (s.Id is not { } id || !held.Contains(id))));
    }

    /// <summary>
    /// Shortens the suspensions that a late suspended snapshot of the batch joins to an earlier one, and that ended without
    /// a snapshot that says when the pump resumed, to the limit they have as one run
    /// (<see cref="PumpModeSpanClock.Transition.SuspendedSince"/>). The snapshot that ended them is not folded again.
    /// </summary>
    private async Task EndJoinedAtTheirLimitAsync(
        IEnumerable<(PumpSnapshot Successor, PumpSnapshot Follows)> successors, ExpiredSuspensions expired, SpanState spans,
        Dictionary<Guid, PumpSnapshot> openers, Dictionary<StateSpan, Guid> owners, DateTime? storedBy, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        foreach (var (successor, late) in successors)
        {
            if (late.SaysSuspended() != true || successor.SaysSuspended() != true
                || await SuspendedRun.AroundAsync(pumpSnapshots, late.Timestamp, storedBy, ct) is not { } run
                || (await pumpSnapshots.GetByIdsPastClampAsync([run.LastId], ct)).FirstOrDefault() is not { } last)
                continue;

            var end = TransitionOf(last) with { SuspendedAt = SuspendedAt(TransitionOf(last)), SuspendedSince = run.Since };
            await expired.ReadAroundAsync([TransitionOf(late), end], pumpModes, ct);
            var openerOf = await OpenersAsync(spans, openers, ct);
            foreach (var span in pumpModes.Where(s => PumpModeLines.IsSuspension(s.State) && s.EndedByExpiry()
                && s.EndTimestamp > s.StartTimestamp
                && openerOf(s)?.SentAt is { } sent && sent >= run.Since && sent <= run.Last).ToList())
            {
                var limit = end.Limit(span, span.EndTimestamp!.Value);
                if (limit >= span.EndTimestamp)
                    continue;
                span.EndTimestamp = limit;
                span.MarkExpired();
                spans.Change(span);
                owners.TryAdd(span, late.CorrelationId ?? Guid.Empty);
            }
        }
    }

    /// <summary>
    /// <paramref name="folds"/>, with the suspend of the first snapshot after each suspension that expired that says the
    /// pump is still suspended and opens one again (<see cref="ExpiredSuspensions"/>). The ones after it repeat it.
    /// </summary>
    private async Task<List<PumpFold>> WithSuspendsAfterAnExpiryAsync(
        List<PumpFold> folds, ExpiredSuspensions expired, SpanState spans, Dictionary<Guid, PumpSnapshot> openers,
        Func<Guid, bool> foldedAgain, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var repeats = folds.Where(f => f.RepeatsASuspended).ToList();
        if (repeats.Count == 0)
            return folds;

        var openerOf = await OpenersAsync(spans, openers, ct);
        repeats.RemoveAll(f => ExpiredSuspensions.Holds(
            ExpiredSuspensions.LatestBefore(TransitionOf(f.Pump), pumpModes, openerOf), TransitionOf(f.Pump)));
        if (repeats.Count == 0)
            return folds;

        await expired.ReadAroundAsync([.. repeats.Select(f => TransitionOf(f.Pump))], pumpModes, ct);
        openerOf = await OpenersAsync(spans, openers, ct);
        var opening = new Dictionary<PumpFold, StateSpan>(ReferenceEqualityComparer.Instance);
        foreach (var fold in repeats)
        {
            var status = TransitionOf(fold.Pump);
            if (ExpiredSuspensions.LatestBefore(status, pumpModes, openerOf) is { EndTimestamp: not null } latest
                && !ExpiredSuspensions.Holds(latest, status) && !opening.ContainsValue(latest)
                && await expired.OpensAfterAsync(latest, status, openerOf, ct))
                opening[fold] = latest;
        }

        return [.. folds.Select(f => opening.TryGetValue(f, out var latest)
            ? f with { Suspension = SuspendOf(f.Pump, f.Pump.Device, foldedAgain(f.Pump.Id), afterExpiry: latest.EndTimestamp) }
            : f)];
    }

    /// <summary>
    /// <paramref name="folds"/>, where a resume stored before the suspended snapshot it follows has no prior when the end
    /// of an expired suspension counts that snapshot (<see cref="ExpiredSuspensions.CountsAsync"/>): it then says nothing
    /// of the time from that end to the resume.
    /// </summary>
    private async Task<List<PumpFold>> WithoutCountedPriorsAsync(
        List<PumpFold> folds, ExpiredSuspensions expired, SpanState spans, Dictionary<Guid, PumpSnapshot> openers,
        CancellationToken ct)
    {
        var opening = folds.Select(f => f.Suspension).OfType<PumpTransition.Suspend>().Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var late = folds.Where(f => f.Suspension is PumpTransition.Resume { Prior: { } prior } resume
            && prior.Clock.ArrivedAt > resume.Clock.ArrivedAt && !opening.Contains(prior.Key)).ToList();
        if (late.Count == 0)
            return folds;

        var pumpModes = spans[StateSpanCategory.PumpMode];
        var openerOf = await OpenersAsync(spans, openers, ct);
        var counted = new HashSet<PumpFold>(ReferenceEqualityComparer.Instance);
        foreach (var fold in late)
        {
            var resume = (PumpTransition.Resume)fold.Suspension!;
            if (ExpiredSuspensions.LatestBefore(resume.Prior!.Clock, pumpModes, openerOf) is { } latest
                && !resume.Clock.Ended(latest, openerOf(latest))
                && await expired.CountsAsync(latest, resume.Prior.Clock, openerOf, ct))
                counted.Add(fold);
        }

        return [.. folds.Select(f => counted.Contains(f) ? f with { Suspension = new PumpTransition.Resume(f.Suspension!.Clock) } : f)];
    }

    /// <summary>
    /// When the statuses in a row up to a suspended one first said so (<see cref="PumpModeSpanClock.Transition.SuspendedSince"/>),
    /// by the id of that one: of each that expired, and of each before a delivering snapshot of <paramref name="folded"/>
    /// that does not say when the pump resumed (<see cref="ResumeOf"/>).
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, DateTime>> SuspendedSinceAsync(
        ReportedSuspensions reported, HashSet<Guid> folded, DateTime? storedBy, CancellationToken ct)
    {
        var last = reported.Snapshots.Where(p => folded.Contains(p.Id) && p.SaysSuspended() == false)
            .Select(p => (Delivering: p, Suspended: reported.SuspendedBefore(p.Timestamp)))
            .Where(p => p.Suspended is not null && ResumeOf(p.Delivering, p.Suspended).SuspendedAt is not null)
            .Select(p => p.Suspended!)
            .Concat(reported.Expiries.Select(e => e.Status))
            .DistinctBy(p => p.Id);
        var since = new Dictionary<Guid, DateTime>();
        foreach (var status in last)
            since[status.Id] = await SuspendedRun.SinceAsync(pumpSnapshots, status.Timestamp, storedBy, ct);

        return since;
    }

    private static PumpModeSpanClock.Transition Since(
        PumpModeSpanClock.Transition end, PumpSnapshot suspended, IReadOnlyDictionary<Guid, DateTime> since) =>
        end.SuspendedAt is not null && since.TryGetValue(suspended.Id, out var first) ? end with { SuspendedSince = first } : end;

    /// <summary>
    /// The suspends of <paramref name="transitions"/> folded again past the end of a suspension that a resume of
    /// <paramref name="transitions"/> cuts, or that it is dated after. That end covered them, as the one an expiry gave
    /// does, the one of a pump clock that is behind, and the one a resume event gave (<see cref="ResumedRun"/>), so the
    /// suspends then open on their own, and the snapshot that would end them is stored. Also those whose span was ended at
    /// its own start while they repeated a suspension (<see cref="IPumpTransitionRecords.Repeated"/>).
    /// </summary>
    private static HashSet<PumpTransition.Suspend> PastACutEnd(
        List<PumpTransition> transitions, List<StateSpan> pumpModes, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf,
        IReadOnlySet<StateSpan> repeated) =>
        [
            .. transitions.OfType<PumpTransition.Suspend>().Where(s => (s.FoldedAgain
                    && ExpiredSuspensions.LatestBefore(s.Clock, pumpModes, openerOf) is { } latest && latest.EndTimestamp <= s.At
                    && transitions.OfType<PumpTransition.Resume>().Any(r => r.At > latest.StartTimestamp && r.At <= s.At))
                || repeated.Any(p => p.OriginalId == s.Key)),
        ];

    private static bool HoldsASuspensionAt(SpanState spans, DateTime at) =>
        spans[StateSpanCategory.PumpMode].Any(s => PumpModeLines.IsSuspension(s.State)
            && s.StartTimestamp <= at && !(s.EndTimestamp < at) && s.EndTimestamp != s.StartTimestamp);

    /// <summary>One snapshot a fold takes in order, and what it says.</summary>
    /// <param name="Pump">The snapshot.</param>
    /// <param name="Owner">The snapshot of the batch the spans it opens or changes belong to.</param>
    /// <param name="Suspension">The suspend or resume it reports, if any.</param>
    private sealed record PumpFold(PumpSnapshot Pump, PumpSnapshot Owner, PumpTransition? Suspension)
    {
        /// <summary>Whether its pump mode is folded, not only its suspension.</summary>
        public bool FoldsMode { get; init; }

        /// <summary>Whether it says suspended, as the one before it that says does.</summary>
        public bool RepeatsASuspended { get; init; }
    }

    /// <summary>Whether a suspension a snapshot opened is open, or overlaps <paramref name="batch"/>.</summary>
    private static bool HoldsAStatusSuspension(SpanState spans, List<PumpSnapshot> batch)
    {
        // A span has the time of the pump's clock, which can be hours from the time a snapshot was sent.
        var dated = batch.SelectMany(p => new[] { p.Timestamp, TransitionOf(p).At }).ToList();
        var (from, through) = (dated.Min(), dated.Max());
        return spans[StateSpanCategory.PumpMode].Any(s => PumpModeLines.IsSuspension(s.State)
            && PumpSuspensionSpanKeys.IsOfStatus(s)
            && (s.EndTimestamp is null || (s.StartTimestamp <= through && s.EndTimestamp >= from)));
    }

    /// <summary>
    /// The end of the row a rebuild deleted under the key of <paramref name="span"/>, moved as the span's start moved
    /// when <paramref name="moveWithStart"/> says so, and whether that row expired there; none when that row had no end.
    /// </summary>
    private async Task<(DateTime End, bool Expired)?> ReplacedEndAsync(StateSpan span, bool moveWithStart, CancellationToken ct)
    {
        if (await stateSpans.GetResetPumpModeSpanAsync(span.OriginalId!, ct) is not { } row || row.End is not { } end)
            return null;
        return (moveWithStart ? end + (span.StartTimestamp - row.Start) : end, row.Expired);
    }

    /// <summary>
    /// The pairs in a row of the run of delivering snapshots that ends <paramref name="reported"/>, oldest first; none
    /// unless <paramref name="batch"/> holds the newest. Of those dated alike, the first stands for all, and each must
    /// say that the pump delivers.
    /// </summary>
    /// <remarks>
    /// All of the run, not its last two: the newest can be dated ahead, which gives no order, when those before it
    /// contradict a suspension.
    /// </remarks>
    /// <param name="batch">The snapshots folded.</param>
    /// <param name="reported">The snapshots around them that say whether the pump is suspended, in date order.</param>
    private static IReadOnlyList<PumpSuspensionFold.RepeatedDelivery> RepeatedDeliveries(
        List<PumpSnapshot> batch, List<PumpSnapshot> reported)
    {
        var ids = batch.Select(p => p.Id).ToHashSet();
        var dates = reported.GroupBy(p => p.Timestamp).ToList();
        if (dates.Count == 0 || !dates[^1].Any(p => ids.Contains(p.Id)))
            return [];

        var run = Enumerable.Reverse(dates)
            .TakeWhile(dated => dated.All(p => p.SaysSuspended() == false))
            .Select(dated => dated.First())
            .Reverse()
            .ToList();
        if (run.Count < 2)
            return [];
        var suspended = dates[..^run.Count].LastOrDefault()?.FirstOrDefault(p => p.SaysSuspended() == true);
        return [.. run.Zip(run.Skip(1), (previous, repeated) => RepeatedDelivery(suspended, run[0], previous, repeated))];
    }

    /// <summary>
    /// Two snapshots in a row of a run that starts at <paramref name="first"/>, after <paramref name="suspended"/>. When the
    /// first of the run did not say when the pump resumed (<see cref="ResumeOf"/>), no later one does.
    /// </summary>
    private static PumpSuspensionFold.RepeatedDelivery RepeatedDelivery(
        PumpSnapshot? suspended, PumpSnapshot first, PumpSnapshot previous, PumpSnapshot repeated, DateTime? since = null)
    {
        var resume = ResumeOf(first, suspended);
        return new(TransitionOf(previous), TransitionOf(repeated) with { SuspendedAt = resume.SuspendedAt, SuspendedSince = since })
        {
            Resumed = suspended is not null && resume.SuspendedAt is null ? resume : null,
        };
    }

    private const int DeliveriesPage = 500;

    /// <summary>
    /// The pairs <see cref="RepeatedDeliveries"/> describes among all the stored snapshots dated from
    /// <paramref name="from"/> through <paramref name="through"/>, oldest first, read a page at a time: a suspension can
    /// have been open for months, and its reader stops at the first pairs.
    /// </summary>
    private async IAsyncEnumerable<PumpSuspensionFold.RepeatedDelivery> RepeatedDeliveriesAsync(
        DateTime from, DateTime through, DateTime? storedBy, [EnumeratorCancellation] CancellationToken ct)
    {
        PumpSnapshot? previous = null;
        PumpSnapshot? dated = null;
        PumpSnapshot? suspended = null;
        PumpSnapshot? first = null;
        DateTime? since = null;
        var delivers = false;
        var after = (At: from, Id: Guid.Empty);
        while (true)
        {
            var page = await pumpSnapshots.GetPageAfterAsync(after, through, DeliveriesPage, storedBy, ct);
            foreach (var snapshot in page.Where(p => p.SaysSuspended() is not null))
            {
                if (snapshot.Timestamp == dated?.Timestamp)
                {
                    delivers &= snapshot.SaysSuspended() == false;
                    continue;
                }

                if (delivers && previous is not null)
                    yield return RepeatedDelivery(suspended, first!, previous, dated!, since ??= await SinceAsync());
                previous = delivers ? dated : null;
                first = delivers ? first ?? dated : null;
                if (!delivers)
                    (suspended, since) = (dated ?? suspended, null);
                dated = snapshot;
                delivers = snapshot.SaysSuspended() == false;
            }

            if (page.Count < DeliveriesPage)
                break;
            after = (page[^1].Timestamp, page[^1].Id);
        }

        if (delivers && previous is not null)
            yield return RepeatedDelivery(suspended, first!, previous, dated!, since ?? await SinceAsync());

        async Task<DateTime?> SinceAsync() => suspended is null
            ? null
            : await SuspendedRun.SinceAsync(pumpSnapshots, suspended.Timestamp, storedBy, ct);
    }

    /// <summary>
    /// The suspend or resume <paramref name="snapshot"/> reports, given the snapshot before it that says the pump is
    /// still suspended (<see cref="ReportedSuspensions.SuspendedBefore"/>), if any. None from one that does not say.
    /// </summary>
    /// <remarks>
    /// It assumes one insulin pump a tenant, as alerting does, and compares the snapshots of every device: a second
    /// pump's resume can end the first one's suspension.
    /// </remarks>
    private static PumpTransition? SuspensionOf(
        PumpSnapshot snapshot, PumpSnapshot? suspendedBy, bool foldedAgain, IReadOnlyDictionary<Guid, DateTime> since) =>
        (snapshot.SaysSuspended(), suspendedBy) switch
        {
            (true, null) => SuspendOf(snapshot, snapshot.Device, foldedAgain),
            (false, { } prior) => new PumpTransition.Resume(Since(ResumeOf(snapshot, prior), prior, since)) { Prior = SuspendOf(prior, snapshot.Device) },
            _ => null,
        };

    private static PumpTransition.Suspend SuspendOf(
        PumpSnapshot snapshot, string? source, bool foldedAgain = false, DateTime? afterExpiry = null) =>
        new(TransitionOf(snapshot))
        {
            Key = PumpSuspensionSpanKeys.OfStatus(snapshot.Id),
            Source = source,
            ArrivedAt = snapshot.CreatedAt,
            RepeatsAState = true,
            FoldedAgain = foldedAgain,
            AfterExpiry = afterExpiry,
        };

    /// <summary>The stored snapshots around those a fold reads.</summary>
    /// <param name="snapshots">Reads the snapshots.</param>
    /// <param name="corrections">Reads which suspensions a person corrected.</param>
    /// <param name="events">Reads the stored resume events.</param>
    /// <param name="batch">The snapshots of the batch, which <paramref name="reported"/> holds.</param>
    /// <param name="reported">The snapshots read around the batch.</param>
    /// <param name="expiries">The ends of the suspensions that expired, now or before the batch arrived.</param>
    /// <param name="snapshotOf">The snapshot each transition takes its time from.</param>
    /// <param name="storedBy">Given, only the snapshots stored by then are read.</param>
    private sealed class StoredStatuses(
        IPumpSnapshotRepository snapshots, IStateSpanService corrections, IDeviceEventRepository events, IReadOnlyList<PumpSnapshot> batch,
        ReportedSuspensions reported, IReadOnlyCollection<PumpModeSpanClock.Transition> expiries,
        IReadOnlyDictionary<PumpTransition, PumpSnapshot> snapshotOf,
        DateTime? storedBy) : IPumpTransitionRecords
    {
        private readonly Dictionary<PumpTransition.Suspend, PumpModeSpanClock.Transition> _storedResumes = [];

        public IReadOnlyCollection<PumpModeSpanClock.Transition> Resumes { get; } =
            [.. reported.Snapshots.Where(p => p.SaysSuspended() == false).Select(TransitionOf), .. expiries];

        public IReadOnlyCollection<DateTime> Suspends { get; } = [.. reported.Suspends().Select(p => TransitionOf(p).At)];

        public IReadOnlyCollection<ResumedRun> ResumedRuns { get; private set; } = [];

        /// <remarks>None: only a resume event cuts by this.</remarks>
        public IReadOnlySet<StateSpan> EndedByAStatus { get; } = new HashSet<StateSpan>();

        public IReadOnlySet<StateSpan> Repeated { get; private set; } = new HashSet<StateSpan>();

        /// <summary>
        /// Reads <see cref="Repeated"/> from <paramref name="pumpModes"/>. No row says why a span ended at its own start, so
        /// one stays when another reason is known: a person set that end, a resume of either kind is dated there, or a pump
        /// clock dated the span ahead.
        /// </summary>
        public async Task ReadRepeatedAsync(List<StateSpan> pumpModes, CancellationToken ct)
        {
            var suspends = snapshotOf.Keys.OfType<PumpTransition.Suspend>().ToDictionary(s => s.Key, StringComparer.Ordinal);
            var ended = pumpModes.Where(s => s.EndTimestamp == s.StartTimestamp && PumpModeLines.IsSuspension(s.State)
                    && s.OriginalId is { } key && suspends.TryGetValue(key, out var suspend)
                    && !(suspend.ArrivedAt is { } arrived && AlertReadings.AheadOfArrival(s.StartTimestamp, arrived))
                    && !Resumes.Any(r => r.At == s.StartTimestamp || r.SentAt == suspend.Clock.SentAt))
                .ToList();
            if (ended.Count == 0)
                return;

            var byAPerson = await corrections.GetEndedByAPersonAsync([.. ended.Select(s => s.RecordId).OfType<Guid>()], ct);
            var repeated = new HashSet<StateSpan>(ReferenceEqualityComparer.Instance);
            foreach (var span in ended.Where(s => !(s.RecordId is { } id && byAPerson.Contains(id))))
            {
                var there = await events.GetKeyedTimelineAsync(
                    span.StartTimestamp, span.StartTimestamp, [DeviceEventType.PumpResume], storedBy, ct);
                if (there.All(e => RecordTime.AtMillisecond(e.Timestamp) != span.StartTimestamp))
                    repeated.Add(span);
            }

            Repeated = repeated;
        }

        /// <summary>
        /// Reads <see cref="ResumedRuns"/>, and into <paramref name="spans"/> the suspensions their statuses opened: around
        /// each suspend, the prior of each resume, and each of <paramref name="repeats"/>, statuses that repeat the state
        /// before them, that opened a suspension of its own before that one arrived.
        /// </summary>
        public async Task ReadResumedRunsAsync(IEnumerable<PumpSnapshot> repeats, SpanState spans, CancellationToken ct)
        {
            var pumpModes = spans[StateSpanCategory.PumpMode];
            List<PumpModeSpanClock.Transition> suspended =
            [
                .. snapshotOf.Keys.Select(t => t is PumpTransition.Resume resume ? resume.Prior?.Clock : t.Clock).OfType<PumpModeSpanClock.Transition>(),
                .. repeats.Where(p => pumpModes.Any(s => OpenerId(s) == p.Id && s.EndTimestamp != s.StartTimestamp)).Select(TransitionOf),
            ];
            if (suspended.Count == 0)
                return;

            // Every run starts no earlier than the one around the first of them, which a suspend that repeats none begins.
            var first = suspended.MinBy(t => t.SentAt);
            var since = snapshotOf.Keys.Any(t => t is PumpTransition.Suspend { AfterExpiry: null } && t.Clock == first)
                ? first.SentAt!.Value
                : await SuspendedRun.SinceAsync(snapshots, first.SentAt!.Value, storedBy, ct);
            var resumes = await events.GetKeyedTimelineAsync(
                suspended.Select(t => t.At).Append(since).Min(), snapshotOf.Values.Select(p => p.Timestamp).Append(first.At).Max(),
                [DeviceEventType.PumpResume], storedBy, ct);
            if (resumes.Count == 0)
                return;

            ResumedRuns = await ResumedRun.ReadAsync(
                snapshots, corrections, suspended.Select(t => t.SentAt!.Value), (_, _) => Task.FromResult(resumes), spans, storedBy, ct);
        }

        /// <remarks>
        /// During a suspension a status arrives every few minutes, so the timeline does not reach the resume. It also
        /// reads when the timeline holds it: one read a batch costs less than telling that case apart. It reads nothing
        /// for a moved start, since no status's span is told as moved (<see cref="MovedAsync"/>).
        /// </remarks>
        public async Task<IReadOnlyCollection<PumpModeSpanClock.Transition>> ResumesAfterAsync(
            IReadOnlyCollection<PumpTransition> inside, IReadOnlyCollection<DateTime> movedStarts, CancellationToken ct)
        {
            var read = await snapshots.GetFirstDeliveringAfterAsync(
                [.. inside.Select(t => snapshotOf[t].Timestamp)], [.. batch.Select(p => p.Id)], storedBy, ct);
            return [.. read.Select(TransitionOf)];
        }

        /// <remarks>
        /// The snapshot after a resume is folded again as its successor, and those after that one repeat its state.
        /// </remarks>
        public Task<SuspendsInsideCuts> SuspendsInsideAsync(
            IReadOnlyCollection<PumpSuspensionCut> cuts, IReadOnlyCollection<StateSpan> startingAtACutEnd,
            IReadOnlyCollection<PumpTransition.Suspend> unheld, CancellationToken ct) =>
            Task.FromResult(SuspendsInsideCuts.None);

        /// <remarks>None: a status's span also starts later than its pump time when the pump clock is behind.</remarks>
        public Task<IReadOnlyCollection<StateSpan>> MovedAsync(IReadOnlyCollection<StateSpan> spans, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<StateSpan>>([]);

        /// <remarks>
        /// Only of one whose span a person deleted, of one before such a suspension, and of one past a cut end. The stored
        /// status next after any other late one is folded again with it. Also of one whose run a resume event ended.
        /// </remarks>
        public PumpModeSpanClock.Transition? StoredResumeOf(PumpTransition.Suspend suspend) =>
            ResumedRuns.FirstOrDefault(r => r.Holds(suspend.Key))?.Resume
                ?? (_storedResumes.TryGetValue(suspend, out var resume) ? resume : null);

        /// <summary>
        /// Reads what <see cref="StoredResumeOf"/> answers. The store refuses the span of a suspend whose span a person
        /// deleted, but the fold holds it, and one with no end would cover a suspension that started after the pump resumed.
        /// One of <paramref name="counted"/> (<see cref="PastACutEnd"/>) was the prior of its resume, which opened
        /// nothing or ended the suspension before the status, and that resume is not folded again; one more than <see cref="PumpSuspensionFold.Expiry"/> later is left
        /// to the expiry. One followed by another transition of the batch before that resume is left to it. One dated before the
        /// first status of a run whose suspension a person deleted finds no suspension that ends it, and the statuses after it
        /// repeat it, so it ends at the first stored resume, of either kind.
        /// </summary>
        public async Task ReadStoredResumesAsync(
            IReadOnlyCollection<PumpTransition> transitions, IReadOnlySet<PumpTransition.Suspend> counted, SpanState spans,
            CancellationToken ct)
        {
            var held = spans[StateSpanCategory.PumpMode].Where(s => s.EndTimestamp != s.StartTimestamp).Select(s => s.OriginalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var newest = reported.Snapshots.Select(p => p.Timestamp).DefaultIfEmpty().Max();
            var followed = transitions.OfType<PumpTransition.Suspend>()
                .Where(s => !held.Contains(s.Key) && (counted.Contains(s) || snapshotOf[s].Timestamp < newest))
                .ToList();
            if (followed.Count == 0)
                return;

            var deleted = await corrections.GetDeletedPumpSuspensionsAsync([.. followed.Select(s => s.Key)], ct);
            foreach (var suspend in followed.Where(s => !deleted.Contains(s.Key) && !counted.Contains(s)).ToList())
            {
                followed.Remove(suspend);
                if (await ResumeAfterADeletedRunAsync(suspend, ct) is { } resume)
                    _storedResumes[suspend] = resume;
            }

            if (followed.Count == 0)
                return;

            var resumes = (await snapshots.GetFirstDeliveringAfterAsync(
                    [.. followed.Select(s => snapshotOf[s].Timestamp)], [.. batch.Select(p => p.Id)], storedBy, ct))
                .OrderBy(p => p.Timestamp).ThenBy(p => p.Id).ToList();
            foreach (var suspend in followed)
            {
                var from = snapshotOf[suspend].Timestamp;
                if (resumes.FirstOrDefault(p => p.Timestamp > from) is { } first
                    && (!counted.Contains(suspend) || first.Timestamp - from <= PumpSuspensionFold.Expiry)
                    && !transitions.Any(t => snapshotOf.TryGetValue(t, out var p) && p.Timestamp > from && p.Timestamp <= first.Timestamp))
                    _storedResumes[suspend] = counted.Contains(suspend) ? ResumeOf(first, snapshotOf[suspend]) : TransitionOf(first);
            }
        }

        /// <summary>
        /// The first stored resume after <paramref name="suspend"/>, when the stored status next after it says suspended too
        /// and a person corrected the suspension of its run; none otherwise.
        /// </summary>
        private async Task<PumpModeSpanClock.Transition?> ResumeAfterADeletedRunAsync(PumpTransition.Suspend suspend, CancellationToken ct)
        {
            var from = snapshotOf[suspend].Timestamp;
            var next = reported.Snapshots.FirstOrDefault(p => p.Timestamp > from);
            if (next?.SaysSuspended() != true || batch.Any(p => p.Id == next.Id))
                return null;

            var delivering = (await snapshots.GetFirstDeliveringAfterAsync([from], [], storedBy, ct)).FirstOrDefault();
            var run = (await snapshots.GetSuspendedRunAsync(delivering?.Timestamp ?? DateTime.MaxValue, storedBy, ct))
                .Where(p => p.At > from).ToList();
            if (run.Count == 0 || !await corrections.IsPumpSuspensionCorrectedAsync(
                [.. run.Select(p => PumpSuspensionSpanKeys.OfStatus(p.Id))], from, run.Max(p => p.At), openSince: from,
                since: DateTime.UnixEpoch, ct))
                return null;

            var last = (await snapshots.GetByIdsPastClampAsync([run.MaxBy(p => p.At).Id], ct)).FirstOrDefault();
            PumpModeSpanClock.Transition? resumed = delivering is null ? null : ResumeOf(delivering, last);
            var resume = (await events.GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [suspend.At], [], storedBy, ct)).FirstOrDefault();
            return resume is not null && !(resumed?.At <= resume.Timestamp) ? new(resume.Timestamp, resume.CreatedAt) : resumed;
        }

        /// <remarks>
        /// A suspension keeps the key of its first status, or of the event that opened it before one, and a resume
        /// names the last status before it, so every status between is asked. A last status that arrived after the correction
        /// is a new report, which the correction did not know of.
        /// </remarks>
        public async Task<IReadOnlySet<PumpTransition.Resume>> WithCorrectedPriorAsync(
            IReadOnlyCollection<PumpTransition.Resume> resumes, CancellationToken ct)
        {
            var corrected = new HashSet<PumpTransition.Resume>();
            foreach (var resume in resumes)
            {
                var run = await snapshots.GetSuspendedRunAsync(resume.Prior!.Clock.SentAt!.Value, storedBy, ct);
                if (run.Count == 0)
                    continue;
                var from = run.Min(p => p.At);
                if (await corrections.IsPumpSuspensionCorrectedAsync(
                    [.. run.Select(p => PumpSuspensionSpanKeys.OfStatus(p.Id))], from, run.Max(p => p.At),
                    from - PumpSuspensionFold.Expiry, resume.Prior!.ArrivedAt ?? DateTime.MinValue, ct))
                    corrected.Add(resume);
            }

            return corrected;
        }

        /// <remarks>
        /// None is named. The suspension a deleted span reported covers the suspended status after it: without it, that
        /// status, folded again, opens a suspension that runs past a stored resume no fold reads again.
        /// So a status whose span a person deleted can still end the suspension before it. That is accepted: the error is
        /// mostly towards more insulin on board, the safe direction <see cref="PumpSuspensions.Until"/> names.
        /// </remarks>
        public Task<IReadOnlySet<PumpTransition.Suspend>> WithDeletedSpanAsync(
            IReadOnlyCollection<PumpTransition.Suspend> suspends, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<PumpTransition.Suspend>>(new HashSet<PumpTransition.Suspend>());
    }

    /// <summary>
    /// Adds to <paramref name="spans"/> the stored pump-mode spans the already-folded guards look for that it
    /// does not hold yet: those keyed to each snapshot of <paramref name="folds"/> and to the prior of its resume, and those
    /// ending where its transition can end one. Also those ending where a span it holds starts, if that span
    /// starts no earlier than the first of those ends, and in turn those the store ended where a span read
    /// starts: a span a transition ends at its own start starts no earlier, and the store releases the chain of
    /// spans it ended back to the real one (<see cref="PumpModeSpanClock.OpenAfterRelease"/>). Also the first
    /// suspension after each suspend, and after the prior of each resume when no open span is held under that
    /// prior's key, however far past the window, where the store ends the suspension opened there
    /// (<see cref="PumpSuspensionEnds"/>).
    /// </summary>
    /// <remarks>One read for the whole chain: a read per link would cost one per stored span between the batch
    /// and the open span.</remarks>
    private async Task ReadGuardedSpansAsync(
        IReadOnlyList<PumpFold> folds, SpanState spans, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var heldKeys = pumpModes.Select(s => s.OriginalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var keys = folds
            .SelectMany(f => f.Suspension is PumpTransition.Resume { Prior: { } prior }
                ? new[] { $"{SuspendedSpanKey}{f.Pump.Id}", $"{ModeSpanKey}{f.Pump.Id}", prior.Key }
                : [$"{SuspendedSpanKey}{f.Pump.Id}", $"{ModeSpanKey}{f.Pump.Id}"])
            .Where(key => !heldKeys.Contains(key))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var ends = folds.SelectMany(f => (f.Suspension?.Clock ?? TransitionOf(f.Pump)).Ends).ToHashSet();
        var from = ends.Min();
        ends.UnionWith(pumpModes.Select(s => s.StartTimestamp).Where(start => start >= from));
        var openKeys = pumpModes.Where(s => s.EndTimestamp is null).Select(s => s.OriginalId).ToHashSet(StringComparer.Ordinal);
        var suspends = folds.Select(f => f.Suspension switch
            {
                PumpTransition.Suspend suspend => suspend,
                PumpTransition.Resume { Prior: { } prior } when !openKeys.Contains(prior.Key) => prior,
                _ => null,
            })
            .OfType<PumpTransition.Suspend>()
            .Select(s => s.At)
            .Distinct()
            .ToList();
        await PumpSuspensionFold.ReadSpansAsync(stateSpans, spans, keys, [.. ends], suspends, ct);
    }

    /// <summary>
    /// The transition of the snapshot that opened a pump-mode span, for the spans <paramref name="spans"/> holds
    /// and those the batch opens, whose snapshots are in <paramref name="openers"/>, which takes those read. <see cref="PumpModeSpanClock"/>
    /// orders it against each transition. A span another source wrote has none.
    /// </summary>
    private async Task<Func<StateSpan, PumpModeSpanClock.Transition?>> OpenersAsync(
        SpanState spans, Dictionary<Guid, PumpSnapshot> openers, CancellationToken ct)
    {
        var missing = spans[StateSpanCategory.PumpMode].Select(OpenerId).OfType<Guid>()
            .Where(id => !openers.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
        {
            foreach (var opener in await pumpSnapshots.GetByIdsPastClampAsync(missing, ct))
                openers[opener.Id] = opener;
        }

        return span => OpenerId(span) is { } id && openers.TryGetValue(id, out var opener) ? TransitionOf(opener) : null;
    }

    private const string SuspendedSpanKey = PumpSuspensionSpanKeys.StatusPrefix;
    private const string ModeSpanKey = PumpModeSpanKeys.Prefix;

    /// <summary>The id of the snapshot whose transition opened <paramref name="span"/>, read off its key.</summary>
    internal static Guid? OpenerId(StateSpan span)
    {
        var key = span.OriginalId;
        var id = key?.StartsWith(SuspendedSpanKey, StringComparison.Ordinal) == true ? key[SuspendedSpanKey.Length..]
            : key?.StartsWith(ModeSpanKey, StringComparison.Ordinal) == true ? key[ModeSpanKey.Length..]
            : null;
        return Guid.TryParse(id, out var opener) ? opener : null;
    }

    /// <summary>
    /// Maintains the <see cref="PumpModeLine.Loop"/> spans of <see cref="StateSpanCategory.PumpMode"/> on a change of
    /// the mode the snapshots report (<see cref="PumpModeReport"/>).
    /// </summary>
    /// <remarks>
    /// <para>A snapshot that says that no mode runs ends the open spans and opens none. One whose text is unknown ends
    /// only what an AAPS text opened, of its device or of the phone its device replaced, so the line stays empty until a
    /// known text arrives. A replacement that sent a status with no text just before is not told, and the mode goes on.</para>
    /// <para>On a change (or first observation), closes every open span of another mode on the new mode's
    /// line (<see cref="PumpModeLines"/>), whichever writer opened it, and opens one for the new mode.
    /// Steady-state (equal modes) is a no-op, so the open span spans the whole period rather than
    /// fragmenting per snapshot. A mode reported again after <see cref="PumpSuspensionFold.Expiry"/> without a snapshot
    /// opens a span when none is open: the backfill ends a mode at such a silence. An older
    /// transition opens nothing inside a span of another mode on its line that a newer one opened, open or ended, and
    /// changes no span that has ended.</para>
    /// <para>Independent of <see cref="PumpSuspensionFold"/>: a suspension is on a line of its own, so a
    /// loop-mode span and a Suspended span may legitimately overlap.</para>
    /// <para>Idempotency: the open span carries a deterministic
    /// <c>OriginalId = "pump-mode:{snapshotId}"</c>, and the open-span guard prevents duplicates when
    /// the same device status is re-decomposed.</para>
    /// <para>A span that starts after the transition is judged by <see cref="PumpModeSpanClock"/>.</para>
    /// </remarks>
    /// <returns>The spans the transition opened or changed.</returns>
    internal static List<StateSpan> FoldPumpMode(
        PumpSnapshot snapshot, PumpSnapshot? prior, SpanState spans,
        Func<StateSpan, PumpModeSpanClock.Transition?> openerOf, Func<StateSpan, PumpSnapshot?> openingSnapshotOf)
    {
        if (PumpModeReport.Of(snapshot) is not { } report)
            return [];
        var transition = TransitionOf(snapshot);
        if (report.Unknown)
            return EndMode(s => openingSnapshotOf(s) is { } opener && (opener.Device == snapshot.Device
                    || (prior?.Device == snapshot.Device && OrefClosedLoop.AapsModeOf(prior?.PumpStatus) is not null))
                && OrefClosedLoop.AapsModeOf(opener.PumpStatus) is not null);

        if (prior is not null && PumpModeReport.Of(prior) == report
            && snapshot.Timestamp - prior.Timestamp <= PumpSuspensionFold.Expiry)
            return [];
        if (report.State is not { } mode)
            return EndMode(_ => true);

        var state = mode.ToString();
        bool LineMate(string? other) => PumpModeLines.ModeOf(other) != mode && PumpModeLines.OnOneLine(other, state);
        var pumpModes = spans[StateSpanCategory.PumpMode];

        // A span already keyed to this snapshot was opened by it; upserting it again would reopen it.
        var key = $"{ModeSpanKey}{snapshot.Id}";
        var folded = pumpModes.Any(s => s.OriginalId == key);

        // One read of the line: a span of this mode ended at its own start releases the line-mates it ended,
        // which this transition then ends like any other.
        DateTime? EndOf(StateSpan s) =>
            LineMate(s.State) ? PumpModeSpanClock.EndAt(s, transition, openerOf(s))
            : folded ? null
            : PumpModeSpanClock.OvertakenEnd(s, transition, openerOf(s));
        var line = PumpModeSpanClock.OpenAfterRelease(pumpModes, s => PumpModeLines.OnOneLine(s, state), EndOf);
        var touched = End(line, EndOf, spans);
        if (folded || pumpModes.Any(s => PumpModeLines.ModeOf(s.State) == mode && s.EndTimestamp == null))
            return touched;

        // The store ends a span where the next of its line starts, so this span would end a newer mode. One a
        // later transition ended after this span would start still overlaps it, so a fold run again skips too.
        var opensAt = PumpModeSpanClock.OpensAt(transition, state, pumpModes, openerOf);
        if (pumpModes.Any(s => LineMate(s.State) && PumpModeSpanClock.Inside(s, opensAt, transition, openerOf(s))))
            return touched;

        // The prior can say nothing of the mode, so a status sent again inside a span that ended can look like a change.
        if (pumpModes.Any(s => PumpModeLines.ModeOf(s.State) == mode && s.StartTimestamp <= opensAt && s.EndTimestamp > opensAt))
            return touched;

        var opened = PumpModeSpan(state, opensAt, snapshot.Device, key, snapshot.CreatedAt);
        spans.Open(opened);
        touched.Add(opened);
        return touched;

        List<StateSpan> EndMode(Func<StateSpan, bool> speaksAgainst)
        {
            DateTime? Stop(StateSpan s) =>
                speaksAgainst(s) ? PumpModeSpanClock.EndAt(s, transition, openerOf(s)) : null;
            var open = PumpModeSpanClock.OpenAfterRelease(
                spans[StateSpanCategory.PumpMode], s => PumpModeLines.Of(s) == PumpModeLine.Loop, Stop);
            return End(open, Stop, spans);
        }
    }

    /// <summary>
    /// Ends each of <paramref name="open"/> that <paramref name="endOf"/> gives an end, and returns those.
    /// </summary>
    private static List<StateSpan> End(List<StateSpan> open, Func<StateSpan, DateTime?> endOf, SpanState spans)
    {
        var ended = new List<StateSpan>();
        foreach (var span in open)
        {
            if (endOf(span) is not { } end)
                continue;
            span.EndTimestamp = end;
            spans.Change(span);
            ended.Add(span);
        }

        return ended;
    }

    /// <summary>
    /// A snapshot's transition: the pump's own clock, else the ingestion timestamp, judged against when the
    /// server stored the snapshot. The ingestion timestamp is the time the source dated the status, which
    /// orders it.
    /// </summary>
    internal static PumpModeSpanClock.Transition TransitionOf(PumpSnapshot snapshot) =>
        new(RecordTime.ParseUploaded(snapshot.Clock) ?? snapshot.Timestamp, snapshot.CreatedAt, snapshot.Timestamp);

    /// <summary>
    /// The transition of <paramref name="delivering"/>, which says that the pump delivers after
    /// <paramref name="suspended"/> said suspended. More than <see cref="PumpSuspensions.Confirmed"/> later it does not
    /// say when the pump resumed, so it ends the suspension no later than an expiry would.
    /// </summary>
    internal static PumpModeSpanClock.Transition ResumeOf(PumpSnapshot delivering, PumpSnapshot? suspended) =>
        suspended is not null && delivering.Timestamp - suspended.Timestamp > PumpSuspensions.Confirmed
            ? TransitionOf(delivering) with { SuspendedAt = SuspendedAt(TransitionOf(suspended)) }
            : TransitionOf(delivering);

    /// <summary>The end of a suspension that expired.</summary>
    internal static PumpModeSpanClock.Transition TransitionOf(ReportedSuspensions.Expiry expiry) =>
        TransitionOf(expiry.First) with { SuspendedAt = SuspendedAt(TransitionOf(expiry.Status)) };

    /// <summary>
    /// When the last snapshot that said suspended before an expiry said it
    /// (<see cref="PumpModeSpanClock.Transition.SuspendedAt"/>). A pump clock that ran ahead then does not put it later
    /// than it was sent.
    /// </summary>
    internal static DateTime SuspendedAt(PumpModeSpanClock.Transition suspended) =>
        TimeBounds.Earlier(suspended.At, suspended.SentAt ?? suspended.At);

    /// <summary>
    /// A pump-mode span whose arrival, until it is stored, is <paramref name="arrivedAt"/>: when the snapshot
    /// that opens it was stored (<see cref="PumpModeSpanClock"/>).
    /// </summary>
    private static StateSpan PumpModeSpan(
        string state, DateTime start, string? source, string originalId, DateTime arrivedAt) => new()
        {
            Category = StateSpanCategory.PumpMode,
            State = state,
            StartTimestamp = start,
            EndTimestamp = null,
            Source = source,
            OriginalId = originalId,
            CreatedAt = arrivedAt,
        };
}
