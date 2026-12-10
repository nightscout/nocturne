namespace Nocturne.Core.Models.V4;

/// <summary>
/// The tenant's own carbs absorbed per hour, kept outside the therapy profile. COB uses it only when
/// the active profile sets no rate.
/// </summary>
public record CarbAbsorptionRateSetting
{
    /// <summary>Grams per hour, above zero; null when unset.</summary>
    public int? GramsPerHour { get; init; }
}
