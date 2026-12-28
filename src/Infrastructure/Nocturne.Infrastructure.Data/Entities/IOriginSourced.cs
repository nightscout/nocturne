using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A health series row that can be a copy from another Nocturne instance. Its <see cref="ISourcedEntity.DataSource"/>
/// stays the connector that copied it, which its sync key, the connector's resume point and a purge of the connector's
/// data read, and the origin tells the sources of the copies apart.
/// </summary>
public interface IOriginSourced
{
    /// <summary>The source the record has on the instance it was copied from, or null for a record that is no copy.</summary>
    string? OriginSource { get; set; }
}

/// <inheritdoc cref="IOriginSourced"/>
internal static class OriginSourced
{
    /// <summary>The origin to store: only a record of the Nocturne Remote connector has one.</summary>
    public static string? StoredWith(string? dataSource, string? origin) =>
        dataSource == DataSources.NocturneRemoteConnector && !string.IsNullOrEmpty(origin) ? origin : null;
}
