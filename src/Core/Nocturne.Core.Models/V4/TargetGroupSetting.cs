namespace Nocturne.Core.Models.V4;

/// <summary>
/// The population whose consensus targets the tenant's person is judged against, kept outside the therapy profile.
/// </summary>
public record TargetGroupSetting
{
    /// <summary>One of <see cref="TargetGroups.Choices"/>; null clears the choice.</summary>
    public DiabetesPopulation? Group { get; init; }
}

/// <summary>The person's target group, the groups they may choose from and what each one sets.</summary>
public record TargetGroupState
{
    /// <summary>The group the person is judged against: their choice, else <see cref="Default"/>.</summary>
    public required DiabetesPopulation Group { get; init; }

    /// <summary>The group of a person who has chosen none (<see cref="TargetGroups.Default"/>).</summary>
    public required DiabetesPopulation Default { get; init; }

    /// <summary>Every group a person may choose, in the order they are offered, each with its consensus targets.</summary>
    public required IReadOnlyList<TargetGroupChoice> Choices { get; init; }
}

/// <summary>A group a person may choose, with the consensus targets it sets (<see cref="ClinicalTargets.ForPopulation"/>).</summary>
public record TargetGroupChoice(DiabetesPopulation Group, ClinicalTargets Targets);
