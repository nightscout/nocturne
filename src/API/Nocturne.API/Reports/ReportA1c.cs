using Nocturne.Core.Models;

namespace Nocturne.API.Reports;

/// <summary>An HbA1c percent in the caller's HbA1c unit (<see cref="ReportDatasetRequest.A1cMmolMol"/>).</summary>
internal static class ReportA1c
{
    /// <summary>The value a row holds: percent to two decimals, or mmol/mol to one, as the eHbA1c page shows them.</summary>
    public static double Value(double percent, bool mmolMol) =>
        mmolMol ? ScaledRounding.Round(A1cDisplayValue.FromPercent(percent).MmolMol, 1) : ScaledRounding.Round(percent, 2);

    /// <summary>The value in words, without its unit.</summary>
    public static string Text(double percent, bool mmolMol) =>
        mmolMol ? ReportFacts.Number(A1cDisplayValue.FromPercent(percent).MmolMol, MmolMolFormat) : ReportFacts.Number(percent, PercentFormat);

    /// <summary>The value in words with its unit: <c>6.5%</c> or <c>47.5 mmol/mol</c>.</summary>
    /// <summary>A fact that is one HbA1c value.</summary>
    public static ReportFact Fact(string label, double percent, bool mmolMol, ReportText? note = null) =>
        mmolMol
            ? ReportFacts.Figure(label, A1cDisplayValue.FromPercent(percent).MmolMol, Unit(true), MmolMolFormat, note)
            : ReportFacts.Figure(label, percent, Unit(false), PercentFormat, note);

    private const string PercentFormat = "0.0#";
    private const string MmolMolFormat = "0.0";

    public static string WithUnit(double percent, bool mmolMol) =>
        mmolMol ? $"{Text(percent, true)} mmol/mol" : $"{Text(percent, false)}%";

    public static string Unit(bool mmolMol) => mmolMol ? "mmol/mol" : "%";

    /// <summary>A validated layer's unit as the caller reads it: the <see cref="ReportField.A1cUnit"/> token resolved.</summary>
    public static string? Shown(string? unit, bool mmolMol) => unit == ReportField.A1cUnit ? Unit(mmolMol) : unit;
}
