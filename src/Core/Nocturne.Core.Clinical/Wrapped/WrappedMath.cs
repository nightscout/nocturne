namespace Nocturne.Core.Clinical.Wrapped;

internal static class WrappedMath
{
    /// <summary>A 0 to 1 share as a whole percent.</summary>
    internal static int Percent(double share) => (int)Math.Round(share * 100, MidpointRounding.AwayFromZero);

    /// <summary>The median of <paramref name="values"/>, which it sorts; NaN when empty.</summary>
    internal static double Median(List<double> values)
    {
        if (values.Count == 0)
            return double.NaN;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }
}
