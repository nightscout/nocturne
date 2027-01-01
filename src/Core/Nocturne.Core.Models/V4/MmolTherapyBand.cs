namespace Nocturne.Core.Models.V4;

/// <summary>
/// The one test for a target or sensitivity, stored as mg/dL, that can be a mmol/L number. A target in the band is one:
/// no mg/dL target is that low. A sensitivity in it can be a mg/dL one from <see cref="LowestMgdlSensitivity"/> up.
/// </summary>
public static class MmolTherapyBand
{
    public const double Lowest = 0.5;

    public const double Highest = 22.2;

    /// <summary><see cref="Lowest"/> in mg/dL per unit, rounded.</summary>
    public const double LowestMgdlSensitivity = 9;

    public static bool Holds(double value) => value is >= Lowest and <= Highest;
}
