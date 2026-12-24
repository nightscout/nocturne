using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// The insulin activity at instants that are past, kept between the ticks of one series. The carb delay asks for it
/// at the ends of the same meals at each tick, and what has acted by then no longer changes.
/// </summary>
/// <param name="reachMs">
/// How far before a tick an instant may lie. The tick reads its insulin from a fixed look-back, so for an older instant
/// it lacks insulin an earlier tick still had.
/// </param>
public sealed class SettledInsulinActivity(long reachMs)
{
    private readonly Dictionary<long, double?> _byInstant = [];
    private TherapySnapshot? _snapshot;

    /// <summary>
    /// The activity at <paramref name="instant"/>, from an earlier tick where it is the same at
    /// <paramref name="tick"/>, else from <paramref name="calculate"/>. An activity that is not known is not kept,
    /// because it can become known.
    /// </summary>
    public (bool Known, double? Value) At(
        long instant, long tick, TherapySnapshot snapshot, Func<long, (bool Known, double? Value)> calculate)
    {
        if (instant > tick || instant < tick - reachMs)
            return calculate(instant);
        if (!ReferenceEquals(_snapshot, snapshot))
        {
            _byInstant.Clear();
            _snapshot = snapshot;
        }
        if (_byInstant.TryGetValue(instant, out var kept))
            return (true, kept);

        var activity = calculate(instant);
        if (activity.Known && snapshot.Dia is not null)
            _byInstant[instant] = activity.Value;
        return activity;
    }
}
