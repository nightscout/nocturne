using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     The documents of one read a pull leaves out when the source holds two copies of one record: a
///     document that names a key by its <c>identifier</c> alone, beside one served under that key as its
///     <c>_id</c>. Write-back moving a reading, or an uploader copying a document, leaves such a pair, and
///     both name the record the key is stored under, so each would be written over it in turn, sync after
///     sync. The <c>_id</c> copy is the record. The copy left out stays upstream.
/// </summary>
internal static class IdentifierCopies
{
    public static IReadOnlySet<T> Shadowed<T>(IReadOnlyCollection<T> read) where T : ProcessableDocumentBase
    {
        var ids = read.Select(d => LegacyIdCase.Stored(d.Id)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return new HashSet<T>(
            read.Where(d => LegacyIdCase.Stored(d.UpstreamIdentifier) is { } identifier
                && identifier != LegacyIdCase.Stored(d.Id)
                && ids.Contains(identifier)),
            ReferenceEqualityComparer.Instance);
    }
}
