namespace Nocturne.Core.Models.V4;

/// <summary>
/// The site a write gives the record it stores. It is stored as the record's <see cref="SitePlacement"/> in the save
/// of the record, and never on the record.
/// </summary>
/// <param name="Zone">Where on the body it went.</param>
/// <param name="Orientation">Which way it points, or null when that is not known.</param>
/// <param name="OnlyIfNone">Leaves a site the record already has as it is.</param>
public sealed record InlineSite(BodySite Zone, Orientation? Orientation, bool OnlyIfNone = false);

/// <summary>A record, or the row it is stored in, that puts something in at a place on the body.</summary>
public interface ISiteSource
{
    /// <summary>The site this write gives the record, or null to leave its placement alone.</summary>
    InlineSite? InlineSite { get; set; }
}

/// <summary>Which boluses a person gives themselves with a pen or syringe.</summary>
public static class InjectableBolus
{
    /// <summary>
    /// Whether a site can be recorded for <paramref name="bolus"/>: a bolus that a loop gave came out of a pump, whose
    /// site is recorded once for the set.
    /// </summary>
    public static bool IsInjectable(this Bolus bolus) => !bolus.Automatic && bolus.Kind != BolusKind.Algorithm;
}
