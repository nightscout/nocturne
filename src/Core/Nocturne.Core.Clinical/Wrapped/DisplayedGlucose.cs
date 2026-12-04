using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// A reading as the person sees it: whole mg/dL, or mmol/L to one decimal. The coincidence and
/// number facts compare these, never the stored mg/dL.
/// </summary>
/// <remarks>
/// A displayed value is handled as an integer step (<see cref="Key"/>): mg/dL itself, or tenths of
/// a mmol/L, so that 5.5 is 55 and counts, ranges and equality are exact.
/// </remarks>
internal static class DisplayedGlucose
{
    /// <summary>The largest key a plausible reading has: 600 mg/dL, or 33.3 mmol/L.</summary>
    internal const int MaxKey = 600;

    internal static int Key(double mgdl, GlucoseUnit unit) =>
        unit == GlucoseUnit.Mmol
            ? (int)Math.Round(mgdl / GlucoseConstants.MgdlPerMmol * 10, MidpointRounding.AwayFromZero)
            : (int)Math.Round(mgdl, MidpointRounding.AwayFromZero);

    /// <summary>The displayed value of a key: equal to <see cref="Of"/> for any reading with that key.</summary>
    internal static double Value(int key, GlucoseUnit unit) => unit == GlucoseUnit.Mmol ? key / 10.0 : key;

    internal static double Of(double mgdl, GlucoseUnit unit) =>
        unit == GlucoseUnit.Mmol
            ? ScaledRounding.Round(mgdl / GlucoseConstants.MgdlPerMmol, 1, MidpointRounding.AwayFromZero)
            : Math.Round(mgdl, MidpointRounding.AwayFromZero);

    /// <summary>The keys of the consensus range, 3.9 to 10.0 mmol/L or 70 to 180 mg/dL, both inclusive.</summary>
    internal static (int Low, int High) InRangeKeys(GlucoseUnit unit) =>
        unit == GlucoseUnit.Mmol ? (39, 100) : (70, 180);
}
