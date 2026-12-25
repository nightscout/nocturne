using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Legacy;

/// <summary>
/// A Nightscout v3 delete of one document, over the live rows it is stored in and the tombstones
/// they leave: the rows the id names, and the rows decomposed beside them under a shared correlation
/// (the rest of a device status, a meal or a profile).
/// </summary>
public interface ITombstoneStore
{
    /// <summary>
    /// Deletes the document <paramref name="tombstones"/> names after <paramref name="deleteLive"/> has
    /// deleted its live rows, as Nightscout v15.0.9 answers a v3 DELETE:
    /// <list type="bullet">
    /// <item>A document with no live rows left but tombstones is deleted again: their history stamp
    /// moves, so a v3 history read sends them again.</item>
    /// <item>With <paramref name="permanent"/>, every tombstone is erased in one transaction: the rows
    /// and their duplicate links are hard-deleted, the payloads of their earlier audit rows are cleared,
    /// each leaves one payload-free <c>permanent_delete</c> audit row and, when the collection's
    /// erasure leaves one, a data-free re-creation block. A v3 history read never sends them again.</item>
    /// </list>
    /// </summary>
    /// <param name="collection">The collection the document belongs to.</param>
    /// <param name="permanent">Whether the document is erased rather than kept as a tombstone.</param>
    /// <param name="deleteLive">Deletes the document's live rows by the collection's own path; whether there were any.</param>
    /// <param name="tombstones">
    /// The tombstones the document's id names, read after <paramref name="deleteLive"/>, each row once. For an erasure
    /// they may include rows of another collection's table that go with the document.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Whether the id named a document, live or deleted.</returns>
    Task<bool> DeleteAsync(
        V3Collection collection,
        bool permanent,
        Func<CancellationToken, Task<bool>> deleteLive,
        Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>> tombstones,
        CancellationToken ct);

    /// <summary>
    /// Whether <paramref name="id"/> names a document of <paramref name="collection"/> that was erased: the id it was
    /// stored under, or the one a read served its record by (<see cref="MongoObjectId.FromGuid"/>).
    /// </summary>
    Task<bool> IsErasedAsync(V3Collection collection, string id, CancellationToken ct);
}
