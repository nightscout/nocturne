namespace Nocturne.Core.Models.V4;

/// <summary>Which kinds of site a tenant records, and how long a zone rests after each.</summary>
/// <remarks>A kind that is off is only not asked for: a site an app sends is stored and shown all the same.</remarks>
public sealed record SiteRotationSettings(IReadOnlyList<SiteKindSettings> Kinds)
{
    /// <summary>The settings of a tenant that never saved any: every kind is off.</summary>
    public static SiteRotationSettings Default { get; } = new(
        [.. Enum.GetValues<SitePlacementKind>().Select(kind => new SiteKindSettings(kind, false, SiteRotation.DefaultRestDays(kind)))]);

    public SiteKindSettings Of(SitePlacementKind kind) => Kinds.First(k => k.Kind == kind);
}

/// <param name="Kind">The kind of site.</param>
/// <param name="Enabled">Whether the forms ask where one went.</param>
/// <param name="RestDays">How many days a zone rests after one came out, 0 to <see cref="SiteRotation.MaxRestDays"/>.</param>
public sealed record SiteKindSettings(SitePlacementKind Kind, bool Enabled, int RestDays)
{
    /// <summary>The device events that put this kind of site in, which a form asks the place of.</summary>
    public IReadOnlyList<DeviceEventType> EventTypes => [.. SiteEvents.About(Kind).Where(type => SiteEvents.KindInsertedBy(type) == Kind)];

    /// <summary>The trackers that follow this kind of site.</summary>
    public IReadOnlyList<TrackerCategory> TrackerCategories =>
        [.. Enum.GetValues<TrackerCategory>().Where(category => SiteEvents.KindFollowedBy(category) == Kind)];
}
