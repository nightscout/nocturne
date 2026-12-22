using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     The documents of one read a pull or an import leaves out when the source holds two copies of one record: a
///     document that names a key by its <c>identifier</c> alone, beside one served under that key as its
///     <c>_id</c>. Write-back moving a reading, or an uploader copying a document, leaves such a pair, and
///     both name the record the key is stored under, so each would be written over it in turn, sync after
///     sync. The <c>_id</c> copy is the record. The copy left out stays upstream.
/// </summary>
/// <remarks>
///     A read comes in pages, and the two copies of a pair can fall on different ones, so this holds every
///     <c>_id</c> the read has served so far. A catch-up's reconcile window holds the whole read, so the crawl
///     leaves to it every copy that <see cref="NamesAnother"/> from where the next sync's window is sure to read
///     it again, and it publishes them after the read. Below that, as in a catch-up longer than the recent
///     window or a backfill, and in a sync that holds no copy back, as in an explicit ranged one, one of a family no
///     crawl has reached, or one from further back than a full window widens to, the crawl tests each page as it
///     comes: an identifier copy on a page before its <c>_id</c> copy's is still published. The <c>_id</c> copy is
///     then written over it when the record is stored under that key, and beside it, as a second record, when it is
///     not. An import holds such a copy back for a day of records, or asks the database it reads for the
///     <c>_id</c>.
/// </remarks>
internal sealed class IdentifierCopies
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    /// <summary>Adds the <c>_id</c>s of <paramref name="page"/> to those the read has served.</summary>
    public void Read(IEnumerable<ProcessableDocumentBase> page)
    {
        foreach (var document in page)
            Serve(document.Id);
    }

    /// <summary>Adds <paramref name="id"/> to the <c>_id</c>s the read has served, for a document that could not be read.</summary>
    public void Serve(string? id)
    {
        if (LegacyIdCase.Stored(id) is { } served)
            _ids.Add(served);
    }

    /// <summary>Whether <paramref name="document"/> is a copy the read served another document's <c>_id</c> for.</summary>
    public bool Shadows(ProcessableDocumentBase document) =>
        NamesAnother(document) && _ids.Contains(LegacyIdCase.Stored(document.UpstreamIdentifier)!);

    /// <summary>Whether <paramref name="document"/> names a key by its <c>identifier</c> that is not its own <c>_id</c>.</summary>
    public static bool NamesAnother(ProcessableDocumentBase document) =>
        LegacyIdCase.Stored(document.UpstreamIdentifier) is { Length: > 0 } identifier
        && identifier != LegacyIdCase.Stored(document.Id);
}
