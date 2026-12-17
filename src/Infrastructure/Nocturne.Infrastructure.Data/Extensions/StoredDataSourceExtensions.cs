using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The rule for a write to a stored row: the sync key <c>(data_source, sync_identifier)</c> is provenance, as
/// <c>writer_grant_id</c> is, so a write keeps the key the row was stored with, whatever the upload says. A
/// source-keyed reconcile finds the row by it, and a half-kept pair names a record no writer sent. A row stored
/// with no data source, as a Nightscout import stores it, is the one exception to an upsert
/// (<see cref="UpsertKeepingSyncKey(ISourcedEntity, Action)"/>): the uploader that matches it claims it. An edit
/// by id never claims (<see cref="EditKeepingSyncKey(ISourcedEntity, Action)"/>).
/// </summary>
public static class StoredDataSourceExtensions
{
    /// <summary>
    /// Runs <paramref name="edit"/> on <paramref name="entity"/>, then puts back the data source it held and,
    /// for a row keyed by an upstream sync key, the sync identifier.
    /// </summary>
    public static void EditKeepingSyncKey(this ISourcedEntity entity, Action edit)
        => Keep(entity, claimable: false, edit);

    /// <summary>
    /// As <see cref="EditKeepingSyncKey(ISourcedEntity, Action)"/>, for an upsert that matched the row by its
    /// record id: a row stored with no data source takes the upload's data source and sync identifier as a pair.
    /// </summary>
    public static void UpsertKeepingSyncKey(this ISourcedEntity entity, Action edit)
        => Keep(entity, claimable: true, edit);

    /// <inheritdoc cref="EditKeepingSyncKey(ISourcedEntity, Action)"/>
    public static void EditKeepingSyncKey(this StateSpanEntity entity, Action edit)
        => Keep(entity.Source, claimable: false, edit, source => entity.Source = source);

    /// <inheritdoc cref="UpsertKeepingSyncKey(ISourcedEntity, Action)"/>
    public static void UpsertKeepingSyncKey(this StateSpanEntity entity, Action edit)
        => Keep(entity.Source, claimable: true, edit, source => entity.Source = source);

    /// <inheritdoc cref="UpsertKeepingSyncKey(ISourcedEntity, Action)"/>
    public static void UpsertKeepingSyncKey(this SystemEventEntity entity, Action edit)
        => Keep(entity.Source, claimable: true, edit, source => entity.Source = source);

    private static void Keep(ISourcedEntity entity, bool claimable, Action edit)
    {
        var syncIdentifier = (entity as ISyncDedupable)?.SyncIdentifier;
        Keep(
            entity.DataSource,
            claimable,
            edit,
            source =>
            {
                entity.DataSource = source;
                if (entity is ISyncDedupable keyed)
                    keyed.SyncIdentifier = syncIdentifier;
            });
    }

    private static void Keep(string? stored, bool claimable, Action edit, Action<string?> restore)
    {
        edit();
        if (claimable && string.IsNullOrEmpty(stored))
            return;
        restore(stored);
    }
}
