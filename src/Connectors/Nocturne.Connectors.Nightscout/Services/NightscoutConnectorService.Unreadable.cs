using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>The most unreadable documents one log line names.</summary>
    private const int LoggedUnreadable = 20;

    /// <summary>The most of a JSON path a log line holds: a path can carry a key an uploader named.</summary>
    private const int LoggedPathLength = 100;

    /// <summary>
    ///     The documents this sync crawled and could not read, each once whichever pages served it, by its
    ///     collection and its <c>_id</c>, or its text when it has none.
    /// </summary>
    private readonly HashSet<(Type Collection, string Document)> _unreadable = [];

    /// <summary>The treatments this sync read that hold a dose it could not read, each once, by <c>_id</c>.</summary>
    private readonly HashSet<string> _unreadDoses = new(StringComparer.Ordinal);

    /// <summary>What one request served: the documents read, and those the source holds that could not be.</summary>
    private sealed record Served<T>(T[] Documents, IReadOnlyList<JsonElement> Unreadable)
    {
        public int Count => Documents.Length + Unreadable.Count;

        /// <summary>Whether the source served anything, readable or not.</summary>
        public bool Any => Count > 0;

        /// <summary>Whether it served documents and none could be read.</summary>
        public bool NoneRead => Documents.Length == 0 && Unreadable.Count > 0;
    }

    private async Task<Served<T>> FetchDocumentsAsync<T>(
        string url, string operation, CancellationToken cancellationToken, NightscoutDocumentReader<T>? reader = null,
        int? maxAttempts = null)
        where T : class =>
        ReadServed(
            await FetchDataAsync<JsonElement[]>(url, operation, cancellationToken, maxAttempts) ?? throw FetchFailed(operation),
            operation, reader ?? new NightscoutDocumentReader<T>());

    private Served<T> ReadServed<T>(IReadOnlyList<JsonElement> documents, string operation, NightscoutDocumentReader<T> reader)
        where T : class
    {
        var page = reader.Read(documents);
        if (page.Unreadable.Count > 0)
        {
            _logger.LogWarning(
                "[{ConnectorSource}] {Operation} left out {Unreadable} of {Served} documents that could not be read: {Documents}",
                ConnectorSource, operation, page.Unreadable.Count, documents.Count,
                string.Join(", ", page.Unreadable.Take(LoggedUnreadable).Select(u => $"{u.Index} at {FoldedText.Capped(u.Path ?? "null", LoggedPathLength)}")));
        }

        return new Served<T>(page.Documents, [.. page.Unreadable.Select(u => documents[u.Index])]);
    }

    /// <summary>
    ///     Counts the documents of a crawled page that could not be read for
    ///     <see cref="SyncResult.ItemsUnreadable"/>. The rest of the page is published: a document
    ///     that never becomes readable would otherwise fail every sync, and hold back all that is newer. A page
    ///     of which nothing could be read fails, since that is a source answering in another form.
    /// </summary>
    private void CountUnreadable<T>(Served<T> served, string operation)
    {
        if (served.NoneRead)
            throw FetchFailed(operation, "Nightscout sent a page of records that Nocturne could not read", ConnectorSyncReason.AnswerUnreadable);

        foreach (var document in served.Unreadable)
            _unreadable.Add((typeof(T), UpstreamText.Of(document, "_id") ?? document.GetRawText()));

        CountUnreadDoses([.. served.Documents.OfType<Treatment>().Where(t => t.UnreadDoses != UnreadDoses.None)], operation);
    }

    /// <summary>
    ///     Counts for <see cref="SyncResult.DosesUnreadable"/> the treatments that were read all but a dose.
    ///     The rest of each is published, and the store keeps what it holds of that dose.
    /// </summary>
    private void CountUnreadDoses(IReadOnlyList<Treatment> treatments, string operation)
    {
        if (treatments.Count == 0)
            return;

        foreach (var treatment in treatments)
            _unreadDoses.Add(treatment.Id ?? "");

        _logger.LogWarning(
            "[{ConnectorSource}] {Operation} read {Count} treatments with a dose that could not be read: {Documents}",
            ConnectorSource, operation, treatments.Count,
            string.Join("; ", treatments.Take(LoggedUnreadable).Select(t => $"{FoldedText.Capped(t.Id ?? "null", LoggedPathLength)} {t.UnreadDoses}")));
    }

    /// <summary>The keys a stored row can be matched to an unreadable document by.</summary>
    private static IEnumerable<string> KeysOf(JsonElement unreadable) =>
        new[] { "_id", "id", "identifier" }.Select(name => UpstreamText.Of(unreadable, name)).OfType<string>();

    /// <summary>
    ///     Whether a document that could not be read may be the one stored under <paramref name="legacyId"/>. One
    ///     with no <c>_id</c> to read could be any.
    /// </summary>
    private static bool MayBe(JsonElement unreadable, string legacyId) =>
        UpstreamText.Of(unreadable, "_id") is null
        || KeysOf(unreadable).Any(key =>
            string.Equals(key, legacyId, StringComparison.OrdinalIgnoreCase)
            || LegacyIdCase.NamesUpstream(key, legacyId)
            || key == MongoObjectId.Coerce(legacyId));

    /// <summary>
    ///     The unreadable documents a read around a stored time met. A page of which nothing could be read has no
    ///     time to page back from, so it ends the read, and what lies below it is unknown.
    /// </summary>
    private sealed class UnreadableAround
    {
        private readonly List<JsonElement> _documents = [];
        private bool _cutShort;

        public void Take<T>(Served<T> served)
        {
            _documents.AddRange(served.Unreadable);
            _cutShort |= served.NoneRead;
        }

        public bool MayHold(string legacyId) => _cutShort || _documents.Any(d => MayBe(d, legacyId));
    }
}
