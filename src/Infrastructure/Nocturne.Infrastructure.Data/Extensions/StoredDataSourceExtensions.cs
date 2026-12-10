using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The rule for an edit of a stored row: the sync key <c>(data_source, sync_identifier)</c> is provenance, as
/// <c>writer_grant_id</c> is, so an edit keeps the key the row was stored with. A source-keyed reconcile finds
/// the row by it, and a half-kept pair names a record no writer sent. An upsert that matches a row by its
/// record id re-attributes it and does not go through here.
/// </summary>
public static class StoredDataSourceExtensions
{
    /// <summary>
    /// Runs <paramref name="edit"/> on <paramref name="entity"/>, then puts back the data source it held and,
    /// for a row keyed by an upstream sync key, the sync identifier.
    /// </summary>
    public static void EditKeepingSyncKey(this ISourcedEntity entity, Action edit)
    {
        var source = entity.DataSource;
        var syncIdentifier = (entity as ISyncDedupable)?.SyncIdentifier;
        edit();
        entity.DataSource = source;
        if (entity is ISyncDedupable keyed)
            keyed.SyncIdentifier = syncIdentifier;
    }
}
