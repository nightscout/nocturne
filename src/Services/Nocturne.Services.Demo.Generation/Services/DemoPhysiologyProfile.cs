namespace Nocturne.Services.Demo.Services;

/// <summary>
/// How one simulated person responds to insulin and carbs, for <see cref="OrefPhysiologySimulator"/>.
/// </summary>
public sealed record DemoPhysiologyProfile
{
    /// <summary>Duration of insulin action, in hours.</summary>
    public required double Dia { get; init; }

    /// <summary>The basal rate that holds glucose level, in U/hr.</summary>
    public required double CurrentBasal { get; init; }

    /// <summary>Insulin sensitivity, in mg/dL per unit.</summary>
    public required double Sens { get; init; }

    /// <summary>Carb ratio, in grams per unit.</summary>
    public required double CarbRatio { get; init; }

    /// <summary>Minutes from a dose to its greatest activity.</summary>
    public required int Peak { get; init; }
}
