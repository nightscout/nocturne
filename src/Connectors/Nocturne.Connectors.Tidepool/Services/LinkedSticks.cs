using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Which finger sticks are copies: a meter sends its test to a pump, and Tidepool then holds the test of each.
/// </summary>
internal static class LinkedSticks
{
    /// <summary>How far the clocks of a meter and a pump may lie apart.</summary>
    internal static readonly TimeSpan Window = DuplicateMatchingWindow.Drifted;

    /// <summary>How much of a value the change of units and its rounding can take.</summary>
    private const double SameMgdl = 0.5;

    /// <summary>
    ///     The sticks of <paramref name="sticks"/>, in time order, that a device got from a meter and that another
    ///     device also has: the same value within <see cref="Window"/>. Each comes with the stick it is a copy of.
    /// </summary>
    /// <remarks>
    ///     Each stick stands for one copy of each other device, so two tests in a row with the same value stay two.
    /// </remarks>
    public static IReadOnlyDictionary<FingerStick, FingerStick> CopiesIn(IReadOnlyList<FingerStick> sticks)
    {
        var copies = new Dictionary<FingerStick, FingerStick>(ReferenceEqualityComparer.Instance);
        var shown = sticks.Where(stick => !stick.IsLinked).ToList();
        var taken = new HashSet<(string? Device, FingerStick Stick)>();
        var first = 0;
        foreach (var linked in sticks.Where(stick => stick.IsLinked))
        {
            while (first < shown.Count && linked.Check.Timestamp - shown[first].Check.Timestamp > Window)
                first++;

            var original = shown.Skip(first)
                .TakeWhile(stick => stick.Check.Timestamp - linked.Check.Timestamp <= Window)
                .FirstOrDefault(stick => stick.DeviceId != linked.DeviceId
                    && Math.Abs(stick.Check.Mgdl - linked.Check.Mgdl) < SameMgdl
                    && !taken.Contains((linked.DeviceId, stick)));
            if (original is null)
            {
                var at = shown.FindIndex(first, stick => stick.Check.Timestamp > linked.Check.Timestamp);
                shown.Insert(at < 0 ? shown.Count : at, linked);
            }
            else
            {
                taken.Add((linked.DeviceId, original));
                copies.Add(linked, original);
            }
        }

        return copies;
    }
}
