using Nocturne.Core.Constants;

namespace Nocturne.Core.Models;

/// <summary>
/// The four glucose thresholds a new alarm, tray or starter alert starts from, in whole mg/dL: the target range
/// of <see cref="TargetGroups.Default"/> for low and high, and the level-2 limits for the urgent pair.
/// </summary>
public static class DefaultGlucoseThresholds
{
    private static readonly ClinicalTargets Consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);

    public static int Low { get; } = (int)Consensus.TargetLow;

    public static int High { get; } = (int)Consensus.TargetHigh;

    public static int UrgentLow { get; } = (int)GlucoseConstants.VeryLowMgdl;

    public static int UrgentHigh { get; } = (int)GlucoseConstants.VeryHighMgdl;
}
