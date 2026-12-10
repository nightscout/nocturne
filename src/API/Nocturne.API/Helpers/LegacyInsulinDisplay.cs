using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// Insulin as the v1 to v3 surfaces write it, by <c>roundInsulinForDisplayFormat</c> in Nightscout
/// 15.0.9: floored to the hundredth toward negative infinity, with a margin of <c>1e-9</c> so a
/// value a hair under a hundredth, such as <c>0.29</c>, stays on it.
/// </summary>
/// <remarks>
/// Nightscout also rounds to a tenth for a <c>roundingStyle</c> of <c>medtronic</c>. Nothing in the
/// server sets that property, so it is not served.
/// </remarks>
public static class LegacyInsulinDisplay
{
    private const double Margin = 1e-9;

    public static string Format(double insulin) =>
        insulin == 0 ? "0" : JsNumber.ToFixed2(Math.Floor(insulin * 100 + Margin) / 100);
}
