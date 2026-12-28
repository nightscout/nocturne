namespace Nocturne.API.Configuration;

/// <summary>
/// Whether the instance counts how often each page of the web app is opened. Bound to the
/// <c>Telemetry:PageCounts</c> configuration section. See the portal's <c>page-counts.svx</c>.
/// </summary>
public sealed class PageCountsOptions
{
    public const string SectionName = "Telemetry:PageCounts";

    /// <summary>
    /// The operator's own choice, which wins over the switch on the platform admin page. Unset or blank,
    /// pages are counted until an administrator opts out of usage tracking.
    /// </summary>
    public bool? Enabled { get; set; }
}
