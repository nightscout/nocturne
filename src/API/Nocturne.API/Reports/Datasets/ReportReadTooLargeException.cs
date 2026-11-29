namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// A read the run's cache refused: the readings it would hold pass <see cref="ReportRunCache.MaxHeldReadings"/>. The
/// panel or layer that asked for it is not drawn, and says why; the others are.
/// </summary>
internal sealed class ReportReadTooLargeException() : Exception(Note)
{
    internal static readonly string Note =
        "Not shown: this report reads more glucose readings than one report can hold, "
        + $"{ReportRunCache.MaxHeldReadings / (24 * 60)} days of a reading each minute. "
        + "Make the range shorter, or put the panels with different ranges in different reports.";
}
