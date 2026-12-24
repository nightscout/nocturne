namespace Nocturne.Core.Models;

/// <summary>Whether two reports of an amount describe one amount.</summary>
public static class PumpStep
{
    /// <summary>
    /// The step the coarsest pumps set a dose (U) and a basal rate (U/h) in. Two reports exactly one step apart are one
    /// amount, since each source rounds to the step for itself.
    /// </summary>
    public const double Size = 0.05;

    /// <summary>
    /// The binary rounding a difference of two decimal amounts carries: 1.05 - 1.00 is a little over 0.05, and
    /// 2.05 - 2.00 a little under it.
    /// </summary>
    public const double Noise = 1e-6;

    /// <summary>Whether two amounts differ by at most <paramref name="tolerance"/>, itself included at every size.</summary>
    public static bool Within(double a, double b, double tolerance) => Math.Abs(a - b) <= tolerance + Noise;

    /// <summary>Whether two doses, or two rates, are the same one: at most one <see cref="Size"/> apart.</summary>
    public static bool Same(double a, double b) => Within(a, b, Size);

    /// <summary>
    /// Whether two amounts are less than a whole step apart. Among several that are the <see cref="Same"/> as one amount,
    /// these fit it better than its neighbour a step away.
    /// </summary>
    public static bool LessThanAStepApart(double a, double b) => Math.Abs(a - b) < Size - Noise;
}
