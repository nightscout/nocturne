using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Legacy;

/// <summary>
/// Generic service for processing documents with sanitization and timestamp conversion
/// </summary>
public interface IDocumentProcessingService
{
    /// <summary>
    /// Process a collection of documents by converting timestamps and sanitizing every string
    /// </summary>
    /// <typeparam name="T">Document type that implements IProcessableDocument</typeparam>
    /// <returns>Processed documents with sanitized content and converted timestamps</returns>
    IEnumerable<T> ProcessDocuments<T>(IEnumerable<T> documents)
        where T : IProcessableDocument;

    /// <summary>
    /// Sanitizes text as Nightscout 15.0.9's purifier does: text with no possible markup token is returned
    /// as sent, and sanitized text that decodes to the same as the input is too, so <c>BG &lt; 70 &amp; falling</c>
    /// is kept and a <c>script</c> element is dropped.
    /// </summary>
    /// <returns>Sanitized HTML content safe for display</returns>
    string SanitizeHtml(string? htmlContent);

    /// <summary>
    /// Sanitizes every string of <paramref name="document"/>, nested objects, dictionaries, lists and JSON
    /// values included, as Nightscout purifies each document it stores, and removes the credentials it was sent
    /// with (<see cref="UploadedCredentials"/>).
    /// </summary>
    void PurifyDocument(object document);

    /// <summary>Calls <see cref="PurifyDocument"/> on each of <paramref name="documents"/>.</summary>
    void PurifyDocuments(IEnumerable<object> documents);

    /// <summary>
    /// Sanitizes the strings of the members of <paramref name="document"/> that <paramref name="named"/>
    /// names by wire name: a change sanitizes only the fields it sets, as Nightscout purifies only the
    /// body of an update. A create controller also sanitizes the members it reads before the record
    /// service purifies the whole document, so it decides on the values that are stored. The credentials of the
    /// document (<see cref="UploadedCredentials"/>) are removed whatever is named, those it was stored with too.
    /// </summary>
    void SanitizeNamed(object document, IReadOnlyCollection<string> named);

    /// <summary>
    /// Convert timezone-aware timestamps to UTC and set utcOffset. An entry's own time wins over
    /// <c>created_at</c>, as in Nightscout. For a treatment or activity, a <c>created_at</c> that names
    /// an offset sets the time and offset, and one that names none never moves a time it already
    /// holds. A <c>created_at</c> that does not parse never overrides a record's own time; a record
    /// with no time of its own and such a <c>created_at</c> is dated now. An own time no date can hold
    /// stays as sent, for the write to refuse (<see cref="RepresentableInstant"/>).
    /// </summary>
    void ProcessTimestamp(IProcessableDocument document);

    /// <returns>Processed entry</returns>
    Entry ProcessEntry(Entry entry);

    /// <returns>Processed treatment</returns>
    Treatment ProcessTreatment(Treatment treatment);
}
