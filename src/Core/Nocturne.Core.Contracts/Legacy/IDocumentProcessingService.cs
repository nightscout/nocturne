using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Legacy;

/// <summary>
/// Generic service for processing documents with sanitization and timestamp conversion
/// </summary>
public interface IDocumentProcessingService
{
    /// <summary>
    /// Process a collection of documents by sanitizing HTML content and converting timestamps
    /// </summary>
    /// <typeparam name="T">Document type that implements IProcessableDocument</typeparam>
    /// <returns>Processed documents with sanitized content and converted timestamps</returns>
    IEnumerable<T> ProcessDocuments<T>(IEnumerable<T> documents)
        where T : IProcessableDocument;

    /// <returns>Sanitized HTML content safe for display</returns>
    string SanitizeHtml(string? htmlContent);

    /// <summary>
    /// Sanitizes the sanitizable fields of <paramref name="document"/> that <paramref name="named"/>
    /// names by wire name: a change sanitizes only the fields it sets, as Nightscout purifies only the
    /// body of an update.
    /// </summary>
    void SanitizeNamed(IProcessableDocument document, IReadOnlyCollection<string> named);

    /// <summary>
    /// Convert timezone-aware timestamps to UTC and set utcOffset. An entry's own time wins over
    /// <c>created_at</c>, as in Nightscout. For a treatment or activity, a <c>created_at</c> that names
    /// an offset sets the time and offset, and one that names none never moves a time it already
    /// holds. A <c>created_at</c> that does not parse never overrides a record's own time; a record
    /// with no time of its own and such a <c>created_at</c> is dated now.
    /// </summary>
    void ProcessTimestamp(IProcessableDocument document);

    /// <returns>Processed entry</returns>
    Entry ProcessEntry(Entry entry);

    /// <returns>Processed treatment</returns>
    Treatment ProcessTreatment(Treatment treatment);
}
