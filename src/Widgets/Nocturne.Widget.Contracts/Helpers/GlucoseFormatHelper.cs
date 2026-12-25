using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;

namespace Nocturne.Widget.Contracts.Helpers;

/// <summary>
/// Platform-independent glucose value formatting and unit conversion utilities.
/// </summary>
public static class GlucoseFormatHelper
{
    /// <summary>
    /// Formats a glucose value in mg/dL to the appropriate display string for the given unit.
    /// </summary>
    /// <param name="mgdl">Glucose value in mg/dL.</param>
    /// <param name="unit">The display unit.</param>
    /// <returns>Formatted glucose string (e.g. "120" for mg/dL or "6.7" for mmol/L).</returns>
    public static string FormatValue(double mgdl, GlucoseUnit unit)
    {
        return unit switch
        {
            GlucoseUnit.MmolL => (mgdl / GlucoseConstants.MgdlPerMmol).ToString("F1"),
            _ => ((int)mgdl).ToString(),
        };
    }

    /// <summary>
    /// The text of <paramref name="reading"/>'s value: LOW or HIGH, as the CGM shows it, when glucose was past what
    /// the sensor can measure, and else the number in <paramref name="unit"/>. The number too when the server names
    /// a side that this client does not know.
    /// </summary>
    public static string FormatReading(V4GlucoseReading reading, GlucoseUnit unit) =>
        ShownSide(reading)?.ToShownText() ?? FormatValue(reading.Sgv, unit);

    /// <summary>The unit written beside <see cref="FormatReading"/>; LOW and HIGH take none.</summary>
    public static string FormatReadingUnit(V4GlucoseReading reading, GlucoseUnit unit) =>
        ShownSide(reading) is not null ? "" : unit == GlucoseUnit.MmolL ? "mmol/L" : "mg/dL";

    private static SensorRangeSide? ShownSide(V4GlucoseReading reading) =>
        reading.OutsideSensorRange is { } side && Enum.IsDefined(side) ? side : null;

    /// <summary>
    /// Converts a glucose value from mg/dL to mmol/L.
    /// </summary>
    public static double ToMmol(double mgdl) => mgdl / GlucoseConstants.MgdlPerMmol;

    /// <summary>
    /// Converts a glucose value from mmol/L to mg/dL.
    /// </summary>
    public static double ToMgdl(double mmol) => mmol * GlucoseConstants.MgdlPerMmol;

    /// <summary>
    /// Formats a glucose delta value with sign prefix for the given unit.
    /// </summary>
    /// <param name="delta">Delta value in mg/dL, or null.</param>
    /// <param name="unit">The display unit.</param>
    /// <returns>Formatted delta string (e.g. "+5", "-0.3"), or empty string if null.</returns>
    public static string FormatDelta(double? delta, GlucoseUnit unit)
    {
        if (delta is null)
            return "";
        var value =
            unit == GlucoseUnit.MmolL ? delta.Value / GlucoseConstants.MgdlPerMmol : delta.Value;
        var formatted =
            unit == GlucoseUnit.MmolL ? value.ToString("+0.0;-0.0;0.0") : value.ToString("+0;-0;0");
        return formatted;
    }
}
