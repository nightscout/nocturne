namespace Nocturne.Connectors.Core.Utilities;

/// <summary>The basal rate a source reported, read so that one it did not give is unknown and never 0 U/h.</summary>
public static class ReportedBasalRate
{
    /// <returns><paramref name="rate"/>, or <c>null</c> when it is missing, negative or not a finite number.</returns>
    public static double? Known(double? rate) => rate is >= 0 and < double.PositiveInfinity ? rate : null;
}
