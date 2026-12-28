namespace Nocturne.API.Services.Caching;

/// <summary>
/// The <see cref="ITenantCache"/> key families held in the distributed tier: the first segment of
/// every key a cache writes there, and what <see cref="ITenantCache.RemoveFamilyAsync"/> clears.
/// </summary>
public static class TenantCacheFamily
{
    /// <summary>The legacy entry reads, built from sensor glucose, meter glucose and calibrations.</summary>
    public const string Entries = "entries";

    /// <summary>The legacy treatment reads, built from the V4 treatment-like records.</summary>
    public const string Treatments = "treatments";

    /// <summary>The multi-period statistics.</summary>
    public const string Statistics = "statistics";

    /// <summary>
    /// The year-in-review stories, and whether a year has the data for one. Only a change of the schedule in force or of
    /// the UI settings clears it; every other record waits out <see cref="Nocturne.API.Services.Wrapped.WrappedLimits.StoryLifetime"/>, since a story reads a year.
    /// </summary>
    public const string Wrapped = "wrapped";

    /// <summary>
    /// The eHbA1c timeline, keyed below this segment by year, then the zone its days are cut in, then the sources;
    /// the zone in the key is why no zone change clears it. See
    /// <see cref="Analytics.DataOverviewService.EHbA1cCacheFamilies"/>.
    /// </summary>
    public const string EHbA1c = "ehba1c";

    /// <summary>The profile activations the profile resolvers read.</summary>
    public const string ProfileActivations = "profile-activations";

    /// <summary>Every stored version of a profile's schedules, as the profile resolvers read them.</summary>
    public const string ProfileVersions = "profile-versions";

    /// <summary>
    /// The patient's own timezone, as the profile resolvers read it. A change of it clears the family
    /// (<see cref="LegacyReadCacheInvalidation"/>); the patient record announces a write only when its
    /// timezone changed, so nothing else of the record may be cached under it.
    /// </summary>
    public const string PatientRecord = "patient-record";

    /// <summary>The span and data sources of everything the tenant holds, for the data overview.</summary>
    public const string DataOverview = "data-overview";

    /// <summary>
    /// The first arrival of each connection's glucose, which replay tells imported history from late
    /// uploads by (<see cref="Alerts.ImportedHistory"/>).
    /// </summary>
    public const string GlucoseFirstArrivals = "glucose-first-arrivals";

    /// <summary>
    /// The tenant's goals as the People overview reads them (<see cref="Identity.TenantOverviewService"/>). Every goal
    /// write clears it: the goals controller, and the daily judging when it records a goal reached.
    /// </summary>
    public const string Goals = "goals";
}
