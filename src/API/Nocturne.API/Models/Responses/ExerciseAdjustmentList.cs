using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Models.Responses;

/// <summary>
/// Every temporary target and override the tenant has used, its Loop override presets that never ran,
/// and which of them count as exercise in Loop Analysis. Read over all of history, so it does not
/// change with a report's range.
/// </summary>
public class ExerciseAdjustmentList
{
    /// <summary>
    /// Whether the tenant has saved a choice. Until it has, nothing is marked and Loop Analysis
    /// counts only Exercise entries as exercise; <see cref="ExerciseAdjustmentRow.Suggested"/> is the
    /// choice the picker starts from.
    /// </summary>
    public bool Saved { get; set; }

    /// <summary>The lowest target, in mg/dL, of a temporary target <see cref="ExerciseAdjustmentRow.Suggested"/> ticks.</summary>
    public int RaisedTargetMgdl { get; set; }

    /// <summary>The marked temporary targets, which Loop Analysis counts as exercise.</summary>
    public int MarkedTemporaryTargets { get; set; }

    /// <summary>The marked overrides, which Loop Analysis counts as exercise.</summary>
    public int MarkedOverrides { get; set; }

    /// <summary>Most used first; presets that never ran, and marked identities with no use left, last.</summary>
    public List<ExerciseAdjustmentRow> Adjustments { get; set; } = [];
}

/// <summary>One temporary target or override identity in <see cref="ExerciseAdjustmentList"/>.</summary>
public class ExerciseAdjustmentRow
{
    public AdjustmentIdentity Identity { get; set; } = new();

    /// <summary>Separate times it ran; 0 for a preset that never ran.</summary>
    public int Uses { get; set; }

    /// <summary>The time it ran, in milliseconds, each instant once.</summary>
    public long DurationMs { get; set; }

    /// <summary>When its last use started; null when it never ran.</summary>
    public long? LastStartMills { get; set; }

    /// <summary>The target range of its last use, or of the preset, in mg/dL.</summary>
    public int? TargetLowMgdl { get; set; }

    /// <inheritdoc cref="TargetLowMgdl"/>
    public int? TargetHighMgdl { get; set; }

    /// <summary>The insulin percentage of its last use, or of the preset; null for a temporary target.</summary>
    public int? InsulinPercent { get; set; }

    /// <summary>Whether the saved choice counts it as exercise.</summary>
    public bool Marked { get; set; }

    /// <summary>
    /// Whether its values meet the rule the picker starts from before a choice is saved
    /// (<see cref="Nocturne.Core.Clinical.LoopAnalysis.ExerciseAdjustments.IsSuggested"/>).
    /// </summary>
    public bool Suggested { get; set; }
}
