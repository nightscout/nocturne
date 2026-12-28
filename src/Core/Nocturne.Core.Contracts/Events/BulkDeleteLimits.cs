namespace Nocturne.Core.Contracts.Events;

/// <summary>What one delete of many records announces.</summary>
public static class BulkDeleteLimits
{
    /// <summary>
    /// The most rows a delete names, one by one, to its caller and the event sinks. A per-record event stream longer
    /// than this is worse for subscribers than one coarse invalidation, and it keeps a delete from materializing a
    /// source's whole history.
    /// </summary>
    public const int NamedRows = 500;
}
