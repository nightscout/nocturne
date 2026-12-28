namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Which stored documents of <typeparamref name="T"/> upstream holds because write-back put them there, for the
/// collections that keep no fingerprint of what was sent. A delete here removes only those upstream.
/// </summary>
/// <remarks>
/// A document is proven once upstream accepted a send of it that wrote no document upstream may have held before.
/// The proof is the id it was sent under, kept on its rows. It stays when the rows are deleted or replaced and when a
/// later pull claims them, so a delete never asks for their source again. Recording it is no change of the record:
/// it moves no update time and leaves no audit entry. Only live rows take it, so a document that is deleted while its
/// first send is under way stays upstream.
/// </remarks>
/// <typeparam name="T">The document the records go upstream as.</typeparam>
public interface IWriteBackSentIds<T>
{
    /// <summary>
    /// Keeps that upstream accepted each of <paramref name="sent"/>. One that is not proven yet becomes so only when
    /// it <see cref="SentDocument.IsNocturnes"/> and no row says that upstream held it before.
    /// </summary>
    /// <remarks>
    /// The send stands whatever becomes of this, so a store that fails is logged and never reaches the caller, and a
    /// caller passes no token of a request that may be dropped.
    /// </remarks>
    Task RecordSentAsync(IReadOnlyCollection<SentDocument> sent, CancellationToken ct = default);

    /// <summary>The ids upstream holds the documents <paramref name="ids"/> name under, those of proven ones alone.</summary>
    /// <param name="ids">The ids a read serves the documents by.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<IReadOnlySet<string>> GetSentIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);
}

/// <summary>A document upstream accepted.</summary>
/// <param name="Id">The id of the record it was sent as.</param>
/// <param name="IsNocturnes">
/// Whether the send can have replaced no document that another writer stored upstream. A delete finds such a document by
/// an id only write-back sends, and any other, which an accepted edit made Nocturne's to delete, by every id upstream may
/// hold the record under.
/// </param>
public sealed record SentDocument(string Id, bool IsNocturnes);
