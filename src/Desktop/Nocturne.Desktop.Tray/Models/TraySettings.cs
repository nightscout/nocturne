using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Widget.Contracts;

namespace Nocturne.Desktop.Tray.Models;

/// <summary>
/// Persistent settings for the tray application.
/// </summary>
public sealed class TraySettings
{
    private static readonly ClinicalTargets Consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);

    public string? ServerUrl { get; set; }
    public GlucoseUnit Unit { get; set; } = GlucoseUnit.MgDl;
    public int LowThreshold { get; set; } = (int)Consensus.TargetLow;
    public int HighThreshold { get; set; } = (int)Consensus.TargetHigh;
    public int UrgentLowThreshold { get; set; } = (int)GlucoseConstants.VeryLowMgdl;
    public int UrgentHighThreshold { get; set; } = (int)GlucoseConstants.VeryHighMgdl;
    public bool StartOnLogin { get; set; }
    public int PollingIntervalSeconds { get; set; } = 60;
    public int ChartHours { get; set; } = 3;
}
