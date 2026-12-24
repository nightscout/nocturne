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

    /// <summary>One suspension, and whether its end is one it expired at (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>).</summary>
    private readonly record struct Suspension(Guid Id, long Start, long? End, bool Expired);

    private readonly Suspension[] _spans;

    /// <summary>The spans as the pump reported them, before <see cref="ResumedBy"/>.</summary>
    private readonly Suspension[] _recorded;

    private PumpSuspensions(Suspension[] spans, Suspension[] recorded)
    {
        _spans = spans;
        _recorded = recorded;
        RecordedChanges = [.. ChangesOf(recorded)];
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
    public long NextRecordedChange(long mills) =>
        ChangesOf(_recorded.Where(s => s.End != s.Start)).Where(at => at > mills).DefaultIfEmpty(long.MaxValue).Min();

    /// <summary>
    /// For each suspension still open, and each that expired (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>),
    /// the time in which a delivery ends it (<see cref="ResumedBy"/>): after its start, before
    /// <see cref="TempBasal.MaxDuration"/> has passed and before its end.
    /// </summary>
    public IEnumerable<(long After, long Before)> ResumeWindows =>
        _spans.Where(IsResumable).Select(s => (s.Start, ResumableUntil(s)));

    /// <summary>
    /// These suspensions, each one still open or expired ended at the first delivery in its
    /// <see cref="ResumeWindows"/> window: a temp basal at a rate above zero that is not
    /// <see cref="TempBasalOrigin.Suspended"/>, or a bolus. A pump that delivers has resumed, though its resume
    /// record may never arrive. Any other closed suspension keeps its end.
    /// </summary>
    /// <remarks>
    /// <para>A bolus of any kind counts, one given with a pen too, since the record does not always tell them apart:
    /// reading a resume too early errs towards more insulin on board, the safe direction <see cref="Until"/> names. A
    /// basal injection is another kind of record and ends none.</para>
    /// <para>No record says when the pump resumed from a suspension that expired, so a delivery says more than its end does. With the
    /// same reading before and after it expires, the status that ends it does not lower insulin on board. It is decided
    /// at each read, so a delivery that arrives after the end counts too.</para>
    /// </remarks>
    public PumpSuspensions ResumedBy(IEnumerable<TempBasal> tempBasals, IEnumerable<Bolus> boluses)
    {
        long[] deliveries =
        [
            .. tempBasals
                .Where(tb => tb.Rate > 0 && tb.Origin != TempBasalOrigin.Suspended)
                .Select(tb => tb.StartMills)
                .Concat(boluses.Select(b => b.Mills))
                .Order(),
        ];
        return new([.. _spans.Select(Resumed)], _recorded);

        Suspension Resumed(Suspension s)
        {
            if (!IsResumable(s))
                return s;
            var delivered = FirstAfter(deliveries, s.Start);
            return s with { End = delivered < ResumableUntil(s) ? delivered : StopOf(s.Start, s.End) };
        }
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
        foreach (var mills in ascending)
        {
            if (mills > after)
                return mills;
        }

        return long.MaxValue;
    }

    private static bool IsSuspension(StateSpan span) =>
        span.Category == StateSpanCategory.PumpMode && PumpModeLines.IsSuspension(span.State);

    private static Guid IdOf(StateSpan span) => Guid.TryParse(span.Id, out var id) ? id : Guid.Empty;
}
