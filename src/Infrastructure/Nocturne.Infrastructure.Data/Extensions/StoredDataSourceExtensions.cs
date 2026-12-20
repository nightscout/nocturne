using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The rule for a write to a stored row: the sync key <c>(data_source, sync_identifier)</c> is provenance, as
/// <c>writer_grant_id</c> is, so a write keeps the key the row was stored with, whatever the upload says. A
/// source-keyed reconcile finds the row by it, and a half-kept pair names a record no writer sent.
/// </summary>
/// <remarks>
/// An upsert (<see cref="UpsertKeepingSyncKey(ISourcedEntity, Action)"/>) claims a row whose stored source names
/// no one uploader (<see cref="DataSources.NamesOneUploader"/>), so a row a Nightscout import stored with no
/// source or under its own label follows the uploader that sends it again. A row with no source takes any
/// upload's pair. An import's label gives way only to an upload that names an uploader, so no upload erases it.
/// A state span uploaded with no source is stored under who entered it or <c>nightscout</c>, each of which names
/// an uploader, so it is kept. An edit by id (<see cref="EditKeepingSyncKey(ISourcedEntity, Action)"/>) never
/// claims.
/// </remarks>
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
    /// record id: a row the upload may claim takes its data source and sync identifier as a pair.
    /// </summary>
    public static void UpsertKeepingSyncKey(this ISourcedEntity entity, Action edit)
        => Keep(entity, claimable: true, edit);

    /// <inheritdoc cref="EditKeepingSyncKey(ISourcedEntity, Action)"/>
    public static void EditKeepingSyncKey(this StateSpanEntity entity, Action edit)
        => Keep(() => entity.Source, claimable: false, edit, source => entity.Source = source);

    /// <inheritdoc cref="UpsertKeepingSyncKey(ISourcedEntity, Action)"/>
    public static void UpsertKeepingSyncKey(this StateSpanEntity entity, Action edit)
        => Keep(() => entity.Source, claimable: true, edit, source => entity.Source = source);

    /// <inheritdoc cref="UpsertKeepingSyncKey(ISourcedEntity, Action)"/>
    public static void UpsertKeepingSyncKey(this SystemEventEntity entity, Action edit)
        => Keep(() => entity.Source, claimable: true, edit, source => entity.Source = source);

    /// <summary>Whether an upsert sent with <paramref name="uploaded"/> claims a row stored with <paramref name="stored"/>.</summary>
    internal static bool UpsertClaims(string? stored, string? uploaded) =>
        string.IsNullOrEmpty(stored)
        || (!DataSources.NamesOneUploader(stored) && DataSources.NamesOneUploader(uploaded));

    /// <summary>
    /// The sync key a part added to a stored record takes: the key of the first stored sibling that names a
    /// source, after the upsert's claim (<see cref="UpsertClaims"/>), which is the key that sibling ends with.
    /// <paramref name="stored"/> lists the siblings' keys in a fixed order. A part takes the upload's whole
    /// key when the upload claims the sibling or none names a source, and the sibling's whole key otherwise,
    /// so the pair <c>(data_source, sync_identifier)</c> is never half kept. Siblings that already disagree
    /// leave the record under more than one source, and the order says which one the new part follows.
    /// </summary>
    public static SyncKey SyncKeyOfAddedPart(IEnumerable<SyncKey> stored, SyncKey uploaded)
    {
        var sibling = stored.FirstOrDefault(k => !string.IsNullOrEmpty(k.DataSource));
        return UpsertClaims(sibling.DataSource, uploaded.DataSource) ? uploaded : sibling;
    }

    private static void Keep(ISourcedEntity entity, bool claimable, Action edit)
    {
        var syncIdentifier = (entity as ISyncDedupable)?.SyncIdentifier;
        Keep(
            () => entity.DataSource,
            claimable,
            edit,
            source =>
            {
                entity.DataSource = source;
                if (entity is ISyncDedupable keyed)
                    keyed.SyncIdentifier = syncIdentifier;
            });
    }

    private static void Keep(Func<string?> source, bool claimable, Action edit, Action<string?> restore)
    {
        var stored = source();
        edit();
        var uploaded = source();
        if (!claimable || !UpsertClaims(stored, uploaded))
            restore(stored);
    }
}

/// <summary>The sync key of a row: where it came from and the identifier that source gave it.</summary>
public readonly record struct SyncKey(string? DataSource, string? SyncIdentifier);
