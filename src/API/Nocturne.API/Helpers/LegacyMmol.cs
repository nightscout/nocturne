using System.Globalization;

namespace Nocturne.API.Helpers;

/// <summary>
/// The mg/dL to mmol/L conversion the v1 to v3 surfaces serve, as <c>units.mgdlToMMOL</c> does in
/// Nightscout 15.0.9: its factor, then the nearest tenth with a half rounded toward positive
/// infinity.
/// </summary>
/// <remarks>
/// v4 and the clinical code convert with <see cref="Nocturne.Core.Constants.GlucoseConstants.MgdlPerMmol"/>,
/// which is a different factor, and are not served through this.
/// </remarks>
public static class LegacyMmol
{
    /// <summary>Nightscout's <c>MMOL_TO_MGDL</c>.</summary>
    public const double MgdlPerMmol = 18.01559;

    /// <summary>JavaScript's <c>Math.round(value * 10) / 10</c>: <c>-0.25</c> is <c>-0.2</c>.</summary>
    public static double RoundToTenth(double value) => Math.Floor(value * 10 + 0.5) / 10;

    /// <summary>The reading in mmol/L to one decimal place.</summary>
    public static double FromMgdl(double mgdl) => RoundToTenth(mgdl / MgdlPerMmol);

    /// <summary>The reading as <c>mgdlToMMOL</c> writes it, with one decimal place.</summary>
    public static string FormatMgdl(double mgdl) =>
        FromMgdl(mgdl).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>
    /// The change between two means in mmol/L as <c>bgnow.js</c> takes it: each reading scaled,
    /// then the difference rounded to a tenth.
    /// </summary>
    public static double Delta(double recentMean, double mean5MinsAgo) =>
        RoundToTenth(FromMgdl(recentMean) - FromMgdl(mean5MinsAgo));

    /// <summary>
    /// A delta as <c>bgnow.js</c> writes <c>delta.display</c>: the JavaScript number with a plus
    /// sign for zero and above, so a whole mmol is "+1".
    /// </summary>
    public static string DeltaDisplay(double scaled) =>
        (scaled >= 0 ? "+" : string.Empty)
        + (scaled == 0 ? "0" : scaled.ToString(CultureInfo.InvariantCulture));
}
