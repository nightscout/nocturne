using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Which finger sticks are copies: a meter sends its test to a pump, and Tidepool then holds the test of each.
/// </summary>
internal static class LinkedSticks
{
    /// <summary>How far the clocks of a meter and a pump may lie apart.</summary>
    internal static readonly TimeSpan Window = DuplicateMatchingWindow.Drifted;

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
                    && IsSameValue(stick.Check.Mgdl, linked.Check.Mgdl)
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

    /// <summary>
    ///     Whether two values are the same whole mg/dL, or one is given in tenths of a mmol/L and the other rounds to it:
    ///     120 mg/dL in one device is 6.7 mmol/L, or 120.7 mg/dL, in another.
    /// </summary>
    private static bool IsSameValue(double a, double b)
    {
        if (Math.Abs(a - b) < 0.5)
            return true;

        double tenthsOfA = Tenths(a), tenthsOfB = Tenths(b);
        return Math.Round(tenthsOfA) == Math.Round(tenthsOfB) && (IsWhole(tenthsOfA) || IsWhole(tenthsOfB));

        static double Tenths(double mgdl) => mgdl / GlucoseConstants.MgdlPerMmol * 10;
        static bool IsWhole(double value) => Math.Abs(value - Math.Round(value)) < 1e-6;
    }
}
