using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>Reads one instant's report from those of a window, for a caller that asks at many instants.</summary>
public static class SensorStateReportWindow
{
    /// <summary>
    /// What <see cref="ISensorStateReportRepository.GetNewestAsync"/> returns for these arguments, from
    /// <paramref name="reports"/> read by <see cref="ISensorStateReportRepository.GetWindowAsync"/> over a window that holds them.
    /// </summary>
    public static ArrivedSensorStateReport? NewestOf(
        this IReadOnlyList<ArrivedSensorStateReport> reports, string device, string dataSource, DateTime since, DateTime asOf)
    {
        var storedDevice = ColumnText.DeviceOrApp(device);
        return reports.FirstOrDefault(r =>
            r.Report.DataSource == dataSource && r.Report.Device == storedDevice
            && r.Report.Timestamp >= since
            && r.Report.CreatedAt >= since && r.Report.CreatedAt <= asOf);
    }
}
