using Nocturne.Core.Models;
using Nocturne.Widget.Contracts;

namespace Nocturne.Desktop.Tray.Models;

/// <summary>
/// Persistent settings for the tray application.
/// </summary>
public sealed class TraySettings
{
    public string? ServerUrl { get; set; }
    public GlucoseUnit Unit { get; set; } = GlucoseUnit.MgDl;
    public int LowThreshold { get; set; } = DefaultGlucoseThresholds.Low;
    public int HighThreshold { get; set; } = DefaultGlucoseThresholds.High;
    public int UrgentLowThreshold { get; set; } = DefaultGlucoseThresholds.UrgentLow;
    public int UrgentHighThreshold { get; set; } = DefaultGlucoseThresholds.UrgentHigh;
    public bool StartOnLogin { get; set; }
    public int PollingIntervalSeconds { get; set; } = 60;
    public int ChartHours { get; set; } = 3;
}
