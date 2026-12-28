using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// The time a pump was suspended: the <see cref="StateSpanCategory.PumpMode"/> spans on
/// <see cref="PumpModeLine.Suspension"/>. A suspended pump delivers nothing, yet a source that reports a
/// suspension only as pump state writes no temp basal for it, so every reader of basal delivery takes these
/// beside its temp basals and reads them through <c>StatisticsService.ClipOverlappingTempBasals</c>.
/// </summary>
public sealed class PumpSuspensions
{
    private static readonly long MaxOpenMills = (long)TempBasal.MaxDuration.TotalMilliseconds;

    /// <summary>
    /// How far apart two statuses that say suspended may be for the pump to have been suspended between them, and how old
    /// the last one may be for a status that says delivering to tell when the pump resumed.
    /// </summary>
    /// <remarks>
    /// A loop sends a pump status every five minutes, so one can be lost and the next can come late. A longer limit would
    /// withhold more basal that nobody knows was not delivered, up to its length. With an app that sends less often, a
    /// suspension ends at the first delivery in it, which can be hours too early: the direction <see cref="Until"/> calls
    /// the safe one.
    /// </remarks>
    public static readonly TimeSpan Confirmed = TimeSpan.FromMinutes(15);

    /// <summary>One suspension, and whether its end is one it expired at (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>).</summary>
    private readonly record struct Suspension(Guid Id, long Start, long? End, bool Expired);

    private readonly Suspension[] _spans;

    /// <summary>The spans as the pump reported them, before <see cref="ResumedBy"/>.</summary>
    private readonly Suspension[] _recorded;

    /// <summary>What <see cref="NextRecordedChange"/> looks up, in order.</summary>
    private readonly long[] _changes;

    private PumpSuspensions(Suspension[] spans, Suspension[] recorded)
    {
        _spans = spans;
        _recorded = recorded;
        RecordedChanges = [.. ChangesOf(recorded)];
        _changes = [.. ChangesOf(recorded.Where(s => s.End != s.Start)).Order()];
    }

    /// <summary>
    /// No suspension. A reader that asks what temp basal records the pump reported, not what it
    /// delivered, passes this: a suspension reported only as pump state is not a temp basal record.
    /// </summary>
    public static PumpSuspensions None { get; } = new([], []);

    /// <summary>The suspensions among <paramref name="spans"/>; spans of any other category or line are ignored.</summary>
    public static PumpSuspensions Of(IEnumerable<StateSpan> spans)
    {
        Suspension[] held =
        [
            .. spans
                .Where(IsSuspension)
                .Select(s => new Suspension(IdOf(s), s.StartMills, s.EndMills, s.EndedByExpiry()))
                .OrderBy(s => s.Start),
        ];
        return new(held, held);
    }

    /// <summary>
    /// Each start and each end the pump reported, in no order. An end <see cref="ResumedBy"/> inferred is not one:
    /// no pump record was made then.
    /// </summary>
    public IReadOnlyList<long> RecordedChanges { get; }

    /// <summary>
    /// The first of <see cref="RecordedChanges"/> after <paramref name="mills"/>, or <see cref="long.MaxValue"/>.
    /// A suspension that ends at its own start was found to be none, so it changes nothing.
    /// </summary>
    public long NextRecordedChange(long mills) => FirstAfter(_changes, mills);

    /// <summary>
    /// For each suspension still open, and each that expired (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>),
    /// the time in which a delivery ends it (<see cref="ResumedBy"/>): after its start, before
    /// <see cref="TempBasal.MaxDuration"/> has passed and before its end.
    /// </summary>
    public IEnumerable<(long After, long Before)> ResumeWindows =>
        _spans.Where(IsResumable).Select(s => (s.Start, ResumableUntil(s)));

    /// <summary>
    /// These suspensions, each one still open or expired ended at the first delivery in its
    /// <see cref="ResumeWindows"/> window (<see cref="DeliveriesIn"/>) that <paramref name="statuses"/> do not contradict:
    /// the last one that says before it and the first after it both say suspended, at most <see cref="Confirmed"/> apart.
    /// A pump that delivers has resumed, though its resume record may never arrive. Any other closed suspension keeps its
    /// end.
    /// </summary>
    /// <remarks>
    /// <para>A bolus of any kind counts, one given with a pen too, since the record does not always tell them apart:
    /// reading a resume too early errs towards more insulin on board, the safe direction <see cref="Until"/> names. A
    /// basal injection is another kind of record and ends none.</para>
    /// <para>A delivery the statuses contradict was a pen's, or its record is wrong: the pump was still suspended, so to
    /// end the suspension there would lower insulin on board later, when a status says that the pump resumed.</para>
    /// <para>An app that cannot reach the pump sends its last reading again, which says nothing of a delivery since. So a
    /// status that says suspended counts from when the pump was read: what its pump clock reads, less the error of that
    /// clock, which is the least that the statuses of the device within <see cref="Confirmed"/> of the delivery were sent
    /// after their clocks.</para>
    /// <para>No record says when the pump resumed from a suspension that expired, so a delivery says more than its end
    /// does. With the same reading before and after it expires, the status that ends it does not lower insulin on board.
    /// It is decided at each read, so a delivery that arrives after the end counts too.</para>
    /// </remarks>
    public PumpSuspensions ResumedBy(
        IEnumerable<TempBasal> tempBasals, IEnumerable<Bolus> boluses, IEnumerable<PumpSnapshot> statuses)
    {
        Reading[] readings =
        [
            .. statuses.Select(s => new Reading(s.Mills, RecordTime.ParseUploaded(s.Clock)?.ToMills(), s.SaysSuspended(), s.Device))
                .OrderBy(r => r.Sent),
        ];
        long[] deliveries = [.. DeliveriesIn(tempBasals, boluses).Where(at => !SuspendedAround(readings, at))];
        return new([.. _spans.Select(Resumed)], _recorded);

        Suspension Resumed(Suspension s)
        {
            if (!IsResumable(s))
                return s;
            var delivered = FirstAfter(deliveries, s.Start);
            return s with { End = delivered < ResumableUntil(s) ? delivered : StopOf(s.Start, s.End) };
        }
    }

    /// <summary>
    /// When insulin was delivered, in order: the start of each temp basal at a rate above zero that is not
    /// <see cref="TempBasalOrigin.Suspended"/>, and each bolus.
    /// </summary>
    public static IEnumerable<long> DeliveriesIn(IEnumerable<TempBasal> tempBasals, IEnumerable<Bolus> boluses) =>
        tempBasals
            .Where(tb => tb.Rate > 0 && tb.Origin != TempBasalOrigin.Suspended)
            .Select(tb => tb.StartMills)
            .Concat(boluses.Select(b => b.Mills))
            .Order();

    /// <summary>What a status says, when it was sent and what its pump clock reads.</summary>
    private readonly record struct Reading(long Sent, long? Clock, bool? Suspended, string? Device);

    private static bool SuspendedAround(Reading[] readings, long at)
    {
        var confirmed = (long)Confirmed.TotalMilliseconds;
        var (low, high) = (0, readings.Length);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (readings[middle].Sent < at - confirmed)
                low = middle + 1;
            else
                high = middle;
        }

        var around = readings.Skip(low).TakeWhile(r => r.Sent <= at + confirmed)
            .GroupBy(r => r.Device)
            .SelectMany(device =>
            {
                var error = device.Min(r => r.Sent - r.Clock) ?? 0;
                return device.Where(r => r.Suspended is not null)
                    .Select(r => (At: r.Suspended == true && r.Clock is { } clock ? clock + error : r.Sent, Suspended: r.Suspended == true));
            })
            .GroupBy(r => r.At)
            .Select(same => (At: same.Key, Suspended: same.All(r => r.Suspended)))
            .OrderBy(r => r.At)
            .ToArray();
        var after = Array.FindIndex(around, r => r.At > at);
        return after > 0 && around[after].Suspended && around[after - 1].Suspended
            && around[after].At - around[after - 1].At <= confirmed;
    }

    private static bool IsResumable(Suspension s) => s.End is null || (s.Expired && s.End > s.Start);

    private static long ResumableUntil(Suspension s) => Math.Min(s.Start + MaxOpenMills, StopOf(s.Start, s.End));

    /// <summary>
    /// Each suspension as a zero-rate <see cref="TempBasalOrigin.Suspended"/> temp basal carrying its span's
    /// id, in start order. One still open runs to <paramref name="untilMills"/>, or for
    /// <see cref="TempBasal.MaxDuration"/> when that ends first, and none runs past it.
    /// </summary>
    /// <remarks>
    /// A resume that never arrives leaves a span open, and withholding basal without end understates
    /// insulin on board, which is the dangerous direction. So an open span is bounded as an open temp
    /// basal is, and a reading that resumes it too early errs towards more insulin on board instead.
    /// </remarks>
    public IEnumerable<TempBasal> Until(long untilMills)
    {
        foreach (var (id, start, end, _) in _spans)
        {
            var stop = Math.Min(StopOf(start, end), untilMills);
            if (stop > start)
                yield return new TempBasal
                {
                    Id = id,
                    StartTimestamp = start.ToUtcDateTime(),
                    EndTimestamp = stop.ToUtcDateTime(),
                    Rate = 0,
                    Origin = TempBasalOrigin.Suspended,
                };
        }
    }

    /// <summary>
    /// The end of <paramref name="span"/> as the basal readers read it: its own, for a suspension that expired the
    /// end <see cref="ResumedBy"/> gives it, or for one still open the end <see cref="Until"/> gives it once that
    /// has come by <paramref name="nowMills"/>. Null while it still runs, and for an open span of another kind. An
    /// open suspension these do not hold has no delivery read for it, so it ends at
    /// <see cref="TempBasal.MaxDuration"/> after its start.
    /// </summary>
    public long? EndOf(StateSpan span, long nowMills)
    {
        if (!IsSuspension(span))
            return span.EndMills;
        if (span.EndMills is not null)
            return span.EndedByExpiry() && TryFind(span, out var expired) ? expired.End : span.EndMills;
        var stop = TryFind(span, out var held) ? StopOf(held.Start, held.End) : StopOf(span.StartMills, null);
        return stop <= nowMills ? stop : null;
    }

    private bool TryFind(StateSpan span, out Suspension found)
    {
        var id = IdOf(span);
        foreach (var s in _spans)
        {
            if (s.Id != id || s.Start != span.StartMills)
                continue;
            found = s;
            return true;
        }

        found = default;
        return false;
    }

    private static IEnumerable<long> ChangesOf(IEnumerable<Suspension> spans) =>
        spans.SelectMany(s => s.End is { } end ? new[] { s.Start, end } : [s.Start]);

    private static long StopOf(long start, long? end) => end ?? start + MaxOpenMills;

    private static long FirstAfter(long[] ascending, long after)
    {
        int low = 0, high = ascending.Length;
        while (low < high)
        {
            var mid = (low + high) >>> 1;
            if (ascending[mid] <= after)
                low = mid + 1;
            else
                high = mid;
        }

        return low < ascending.Length ? ascending[low] : long.MaxValue;
    }

    private static bool IsSuspension(StateSpan span) =>
        span.Category == StateSpanCategory.PumpMode && PumpModeLines.IsSuspension(span.State);

    private static Guid IdOf(StateSpan span) => Guid.TryParse(span.Id, out var id) ? id : Guid.Empty;
}
