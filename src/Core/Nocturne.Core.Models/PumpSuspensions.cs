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
    private readonly (Guid Id, long Start, long? End)[] _spans;

    private PumpSuspensions((Guid Id, long Start, long? End)[] spans) => _spans = spans;

    /// <summary>
    /// No suspension. A reader that asks what temp basal records the pump reported, not what it
    /// delivered, passes this: a suspension reported only as pump state is not a temp basal record.
    /// </summary>
    public static PumpSuspensions None { get; } = new([]);

    /// <summary>The suspensions among <paramref name="spans"/>; spans of any other category or line are ignored.</summary>
    public static PumpSuspensions Of(IEnumerable<StateSpan> spans) =>
        new([
            .. spans
                .Where(s => s.Category == StateSpanCategory.PumpMode && PumpModeLines.Of(s.State) == PumpModeLine.Suspension)
                .Select(s => (Guid.TryParse(s.Id, out var id) ? id : Guid.Empty, s.StartMills, s.EndMills))
                .OrderBy(s => s.StartMills),
        ]);

    /// <summary>
    /// Each suspension as a zero-rate <see cref="TempBasalOrigin.Suspended"/> temp basal carrying its span's
    /// id, in start order. One still open runs to <paramref name="untilMills"/>, or for
    /// <see cref="TempBasal.MaxDuration"/> when that ends first, and none runs past it.
    /// </summary>
    public IEnumerable<TempBasal> Until(long untilMills)
    {
        foreach (var (id, start, end) in _spans)
        {
            // A resume that never arrives leaves a span open, and withholding basal without end
            // understates IOB, which is the dangerous direction; so an open one is bounded as an open temp is.
            var stop = Math.Min(end ?? start + (long)TempBasal.MaxDuration.TotalMilliseconds, untilMills);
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
}
