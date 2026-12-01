using System.Globalization;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// A read the run's cache refused: the glucose readings and chart glucose points the run would hold pass
/// <see cref="ReportRunCache.MaxHeldReadings"/>. The panel or layer that asked for it is not drawn, and says why; the
/// others are.
/// </summary>
internal sealed class ReportReadTooLargeException() : Exception(Note)
{
    internal static readonly string Note =
        $"Not shown: this report must keep more than {ReportRunCache.MaxHeldReadings.ToString("N0", CultureInfo.InvariantCulture)} "
        + "glucose readings, the limit for one report. Make the range shorter, or put the panels that have different ranges in "
        + "different reports.";
}
