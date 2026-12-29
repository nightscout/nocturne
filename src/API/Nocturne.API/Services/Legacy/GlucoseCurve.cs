using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy;

/// <summary>
/// The glucose Nightscout's <c>lib/data/treatmenttocurve.js</c> places a treatment without one at: the mean of the
/// readings either side of it, the only one where it has one, or 180 with none.
/// </summary>
internal sealed class GlucoseCurve
{
    private const double ErrorCodeCeiling = 39;
    private const double WithoutReadings = 180;

    private readonly List<(long Mills, double Mgdl)> _readings;

    public GlucoseCurve(IEnumerable<Entry> sgvs) =>
        _readings = [.. sgvs
            .Select(e => (e.Mills, Mgdl: e.GlucoseMgdl()))
            .Where(r => r.Mgdl is > ErrorCodeCeiling and <= ValueLimits.GlucoseMgdl)
            .OrderBy(r => r.Mills)];

    public double MgdlAt(long mills)
    {
        int lo = 0, hi = _readings.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (_readings[mid].Mills < mills)
                lo = mid + 1;
            else
                hi = mid;
        }

        double? after = lo < _readings.Count ? _readings[lo].Mgdl : null;
        double? before = lo < _readings.Count && _readings[lo].Mills == mills ? after
            : lo > 0 ? _readings[lo - 1].Mgdl
            : null;
        var mgdl = before is { } b && after is { } a ? (b + a) / 2 : before ?? after;
        return mgdl is { } found ? Math.Floor(found + 0.5) : WithoutReadings;
    }
}
