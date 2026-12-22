using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// The temp basals of unknown rate among served treatments, for a reader that works on treatments and has no way to
/// show an unknown rate. It leaves them out, and each still ends the temp basal it replaced.
/// </summary>
/// <param name="temps">The temp basals whose rate is unknown.</param>
public sealed class UnknownTempBasals(IEnumerable<Treatment> temps)
{
    private readonly List<TempBasal> _unknown = [.. temps.Select(temp => RecordOf(temp, rate: null))];

    /// <summary>
    /// The minutes <paramref name="known"/> ran before one of unknown rate replaced it, on the rule of
    /// <see cref="StatisticsService.ClipOverlappingTempBasals"/>. One that starts with it does not replace it.
    /// </summary>
    public double MinutesOf(Treatment known)
    {
        var minutes = known.Duration ?? 0;
        if (minutes <= 0 || _unknown.Count == 0)
            return minutes;

        var record = RecordOf(known, rate: 0);
        var end = record.EndMills!.Value;
        var ranTo = StatisticsService.ClipOverlappingTempBasals([.. _unknown, record], PumpSuspensions.None, end)
            .Where(piece => piece.Rate is not null)
            .Select(piece => piece.EndMills!.Value)
            .FirstOrDefault(end);
        return ranTo == end ? minutes : (ranTo - record.StartMills) / 60_000.0;
    }

    private static TempBasal RecordOf(Treatment temp, double? rate) => new()
    {
        StartTimestamp = temp.Mills.ToUtcDateTime(),
        EndTimestamp = (temp.Mills + (long)(Math.Max(temp.Duration ?? 0, 0) * 60_000)).ToUtcDateTime(),
        Rate = rate,
    };
}
