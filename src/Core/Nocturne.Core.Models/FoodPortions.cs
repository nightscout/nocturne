namespace Nocturne.Core.Models;

/// <summary>
/// Arithmetic of the portions of a catalog food. A number of portions times what one portion of the food holds
/// is what was eaten: the fat and protein totals and an edit of a food line multiply the two.
/// </summary>
public static class FoodPortions
{
    // Fine enough that a small part of a large food keeps its fat and protein.
    private const int Digits = 4;

    /// <summary>
    /// What one portion holds of an <paramref name="amount"/> that is for <paramref name="portions"/> of them, null when
    /// the amount is unknown.
    /// </summary>
    public static decimal? PerPortion(decimal? amount, decimal portions) =>
        amount is { } known && portions != 1 ? Round(known / portions) : amount;

    /// <summary>
    /// <paramref name="portions"/>, which hold <paramref name="held"/>, scaled to hold <paramref name="wanted"/>.
    /// They stay as they are when nothing tells what they hold, or an amount is unknown (null).
    /// </summary>
    public static decimal Scale(decimal portions, decimal? held, decimal? wanted) =>
        held is > 0 and var holds && wanted is { } amount && holds != amount ? Round(portions * amount / holds) : portions;

    private static decimal Round(decimal value) => Math.Round(value, Digits, MidpointRounding.AwayFromZero);
}
