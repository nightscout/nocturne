using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// What a compatibility score means. The members are ordered from the worst to the best, so a
/// comparison reads "worse than". <see cref="NoData"/> is the lowest and is not a score: use
/// <see cref="CompatibilityBands.IsBelow"/> to compare a band with a bar.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CompatibilityBand>))]
public enum CompatibilityBand
{
    /// <summary>No request was compared, or there is no score.</summary>
    NoData,

    /// <summary>The score is below <see cref="CompatibilityBands.PoorMinimum"/>.</summary>
    Critical,

    /// <summary>The score is at least <see cref="CompatibilityBands.PoorMinimum"/>.</summary>
    Poor,

    /// <summary>The score is at least <see cref="CompatibilityBands.FairMinimum"/>.</summary>
    Fair,

    /// <summary>The score is at least <see cref="CompatibilityBands.GoodMinimum"/>.</summary>
    Good,

    /// <summary>The score is at least <see cref="CompatibilityBands.ExcellentMinimum"/>.</summary>
    Excellent,
}

/// <summary>
/// The one place a compatibility score (a percentage from 0 to 100) becomes a <see cref="CompatibilityBand"/>.
/// </summary>
public static class CompatibilityBands
{
    public const double ExcellentMinimum = 95;
    public const double GoodMinimum = 85;
    public const double FairMinimum = 70;
    public const double PoorMinimum = 50;

    /// <returns><see cref="CompatibilityBand.NoData"/> when no request was compared or there is no score.</returns>
    public static CompatibilityBand From(double? score, int totalRequests)
    {
        if (totalRequests <= 0 || score is not { } value)
            return CompatibilityBand.NoData;

        return value switch
        {
            >= ExcellentMinimum => CompatibilityBand.Excellent,
            >= GoodMinimum => CompatibilityBand.Good,
            >= FairMinimum => CompatibilityBand.Fair,
            >= PoorMinimum => CompatibilityBand.Poor,
            _ => CompatibilityBand.Critical,
        };
    }

    /// <returns>Whether there is data and its band is worse than <paramref name="bar"/>.</returns>
    public static bool IsBelow(CompatibilityBand band, CompatibilityBand bar) =>
        band != CompatibilityBand.NoData && band < bar;
}
