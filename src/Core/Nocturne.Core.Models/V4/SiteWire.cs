namespace Nocturne.Core.Models.V4;

/// <summary>
/// The <c>location</c> and <c>arrow</c> AAPS sends on a "Site Change" or "Sensor Change" treatment, read
/// into a <see cref="SitePlacement"/> and served back from one. AAPS sends a zone and an arrow by their
/// display text, and <c>"&lt;none&gt;"</c> for neither.
/// </summary>
public static class SiteWire
{
    public const string None = "<none>";

    /// <summary>The kind of placement an event of <paramref name="type"/> makes, or null for one that makes none.</summary>
    public static SitePlacementKind? KindPlacedBy(DeviceEventType type) => type switch
    {
        DeviceEventType.SiteChange => SitePlacementKind.InfusionSite,
        DeviceEventType.SensorChange => SitePlacementKind.Sensor,
        _ => null,
    };

    /// <summary>
    /// What an upload of <paramref name="location"/> and <paramref name="arrow"/> does to the live placement
    /// of its event, <paramref name="stored"/>. A field left out (null) leaves its part alone, so a client
    /// that never sends them keeps the placement.
    /// </summary>
    /// <remarks>
    /// AAPS reads a zone it does not know as none, and sends that none back on its next upload of the
    /// treatment. So a <see cref="None"/> removes only a placement in a zone AAPS knows: one in any other
    /// zone stays, and the arrow sent with it still applies.
    /// </remarks>
    public static SiteEdit Edit(SiteState? stored, string? location, string? arrow)
    {
        var (named, rawArrow) = arrow is null ? (stored?.Arrow, stored?.RawArrow) : ReadArrow(arrow);
        if (location is not null && !Clears(location))
            return new SiteEdit.Place(ReadLocation(location) with { Arrow = named, RawArrow = rawArrow });

        if (stored is not { } placed)
            return SiteEdit.Kept;

        if (location is not null && AapsKnows(placed))
            return SiteEdit.Removed;

        return arrow is null
            ? SiteEdit.Kept
            : new SiteEdit.Place(placed with { Arrow = named, RawArrow = rawArrow });
    }

    /// <summary>The zone named by <paramref name="location"/>: <see cref="BodySite.Other"/>, keeping the string, for one no member names.</summary>
    public static SiteState ReadLocation(string location) =>
        EnumWireNames<BodySite>.Parse(location) is { } site
            ? new SiteState(site, null, null, null)
            : new SiteState(BodySite.Other, location, null, null);

    /// <summary>The arrow named by <paramref name="arrow"/>, none for <see cref="None"/> or empty, and the string kept for one no member names.</summary>
    public static (SiteArrow? Arrow, string? RawArrow) ReadArrow(string arrow) =>
        Clears(arrow) ? (null, null)
        : EnumWireNames<SiteArrow>.Parse(arrow) is { } named ? (named, null)
        : (null, arrow);

    public static string LocationOf(SiteState site) => site.RawBodySite ?? EnumWireNames<BodySite>.Of(site.BodySite);

    public static string? ArrowOf(SiteState site) =>
        site.RawArrow ?? (site.Arrow is { } arrow ? EnumWireNames<SiteArrow>.Of(arrow) : null);

    private static bool Clears(string text) => text.Length == 0 || text == None;

    private static bool AapsKnows(SiteState site) => site.RawBodySite is null && site.BodySite != BodySite.Other;
}

/// <summary>The zone and arrow of a <see cref="SitePlacement"/>, the parts <see cref="SiteWire"/> reads and serves.</summary>
public readonly record struct SiteState(BodySite BodySite, string? RawBodySite, SiteArrow? Arrow, string? RawArrow)
{
    public static SiteState Of(SitePlacement placement) =>
        new(placement.BodySite, placement.RawBodySite, placement.Arrow, placement.RawArrow);

    /// <summary>
    /// The site after a person chose <paramref name="zone"/> and <paramref name="arrow"/>. A text an app sent that
    /// Nocturne has no member for stays until they choose another: no form can offer it to them or send it.
    /// </summary>
    public SiteState Chosen(BodySite zone, SiteArrow? arrow) =>
        new(zone, zone == BodySite ? RawBodySite : null, arrow, arrow is null ? RawArrow : null);
}

/// <summary>What an upload does to its event's placement (<see cref="SiteWire.Edit"/>).</summary>
public abstract record SiteEdit
{
    public static readonly SiteEdit Kept = new Keep();

    public static readonly SiteEdit Removed = new Remove();

    public sealed record Keep : SiteEdit;

    public sealed record Remove : SiteEdit;

    public sealed record Place(SiteState Site) : SiteEdit;
}
