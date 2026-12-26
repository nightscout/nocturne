using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>The documents a find by an id first asks for: more copies than an id nearly always has.</summary>
    private const int CopiesPerId = 10;

    /// <summary>
    ///     The time the finds by id of one sync's <see cref="ServedRecords"/> questions have together. They decide
    ///     nothing when they fail, and a batch is written only after each of its questions has an answer.
    /// </summary>
    private sealed class RecordFindAllowance(ILogger logger, string source) : FindAllowance, IDisposable
    {
        private int _notSearchedFor;

        public void SkipRecord() => _notSearchedFor++;

        public void Dispose()
        {
            if (_notSearchedFor > 0)
                logger.LogWarning(
                    "[{ConnectorSource}] Finds by id used all the time they have in a sync. {Records} stored records were not searched for; the read by time found none",
                    source, _notSearchedFor);
        }
    }

    /// <summary>What the source served of one stored record.</summary>
    private enum Holding
    {
        /// <summary>No document of it.</summary>
        None,

        /// <summary>Only documents marked invalid or that no longer hold the record (<see cref="StoredRecord.IsHeldBy"/>).</summary>
        Gone,

        /// <summary>A valid document that holds the record, or one that may be it.</summary>
        Held,
    }

    /// <summary>
    ///     Whether the source still holds <paramref name="record"/>. The read around its stored time decides: it is
    ///     the read the crawl makes, so it works for every shape of id and on every release. Finds by id
    ///     (<see cref="FindMovedRecordAsync"/>) only add a record that moved further than it reaches.
    /// </summary>
    /// <remarks>
    ///     A read that serves nothing is not yet an answer. The source has just served <see cref="StoredRecord.Read"/>,
    ///     so a read around that time must serve something: when it does, there is nothing at the record's time.
    /// </remarks>
    /// <exception cref="RecordUnansweredException">The read by time failed, or served nothing at the time of the treatment just read.</exception>
    private async Task<bool> ServesRecordAsync(
        StoredRecord record, RecordFindAllowance allowance, CancellationToken cancellationToken)
    {
        Holding holding;
        try
        {
            (holding, var answered) = await ReadRecordAroundAsync(record, record.At, cancellationToken);
            if (!answered)
                (holding, answered) = await ReadRecordAroundAsync(
                    record, TreatmentTime(record.Read) ?? record.Read.Mills.ToUtcDateTime(), cancellationToken);
            if (!answered)
                throw new RecordUnansweredException(
                    FetchFailed("ReadStoredRecord", "Nightscout served no treatments around one it had just served", ConnectorSyncReason.FetchFailed),
                    sourceResponded: true);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            throw new RecordUnansweredException(ex, sourceResponded: false);
        }

        return holding switch
        {
            Holding.Held => true,
            Holding.Gone => false,
            _ => await FindMovedRecordAsync(record, allowance, cancellationToken),
        };
    }

    /// <returns>
    ///     What the treatments around <paramref name="at"/> hold of the record, and whether the source served any. A
    ///     page of which nothing could be read ends the read, so what lies below it is unknown and counts as held.
    /// </returns>
    private async Task<(Holding Holding, bool Answered)> ReadRecordAroundAsync(
        StoredRecord record, DateTime at, CancellationToken cancellationToken)
    {
        var holding = Holding.None;
        var answered = false;
        var pages = FetchCreatedAtPagesAsync<Treatment>(
            at - ReconcileReadMargin, at + ReconcileReadMargin, "treatments", t => t.CreatedAt,
            "ReadStoredRecord", cancellationToken,
            served =>
            {
                answered |= served.Any;
                holding = Stronger(holding, served.NoneRead ? Holding.Held : HoldingOf(served, record));
            });
        await foreach (var _ in pages)
        {
        }

        return (holding, answered);
    }

    /// <summary>
    ///     Whether a find by an id write-back sends the record under serves it at any time. Releases differ in the
    ///     shapes of id a find takes, so one that fails decides nothing. Each is tried once, and the first that fails
    ///     ends them (but see <c>FindHoldingAsync</c>). With <paramref name="allowance"/> used up none is sent, which
    ///     decides nothing either. The answer is then the question's own (<see cref="StoredRecord.HeldWhenNotSearched"/>).
    /// </summary>
    private async Task<bool> FindMovedRecordAsync(
        StoredRecord record, RecordFindAllowance allowance, CancellationToken cancellationToken)
    {
        if (allowance.Left <= TimeSpan.Zero)
        {
            allowance.SkipRecord();
            return record.HeldWhenNotSearched;
        }

        var id = record.LegacyId;
        var objectId = MongoObjectId.IsObjectIdAnyCase(id) ? id : MongoObjectId.Coerce(id)!;
        // The lists of one field decide together: a document without the record in one does not show that the next has none.
        string[][] finds =
        [
            [FindAny("_id", [objectId])],
            [FindStringIds(LegacyIdCase.UpstreamForms(id).Append(objectId))],
            [FindAny("id", LegacyIdCase.UpstreamForms(id))],
            [.. LegacyIdCase.UpstreamForms(id).Append(objectId)
                .Concat(record.OtherIds.SelectMany(other => LegacyIdCase.UpstreamForms(other).Append(MongoObjectId.Coerce(other)!)))
                .Distinct(StringComparer.Ordinal)
                .Chunk(ValuesPerList)
                .Select(values => FindAny("identifier", values))],
        ];
        var leftOut = false;
        try
        {
            return await FindWithinAsync(allowance, async limited =>
            {
                foreach (var lists in finds)
                {
                    var holding = Holding.None;
                    foreach (var find in lists)
                    {
                        holding = Stronger(holding, await FindHoldingAsync(find, limited));
                        if (holding is Holding.Held)
                            return true;
                    }

                    if (holding is not Holding.None)
                        return false;
                }

                return false;
            }, cancellationToken);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _logger.LogWarning(
                "[{ConnectorSource}] A find of a stored record by id failed; the read by time found none", ConnectorSource);
        }

        return leftOut || record.HeldWhenNotSearched;

        // A meal of many boluses can be in more documents than CopiesPerId, so a full answer that lacks the record is
        // asked for whole. While that is not answered, or full again, the record can have been left out and is held.
        async Task<Holding> FindHoldingAsync(string find, CancellationToken limited)
        {
            foreach (var count in new[] { CopiesPerId, _currentConfig.MaxCount })
            {
                var served = await FetchDocumentsAsync<Treatment>(
                    BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null, count) + find,
                    "FindStoredRecord", limited, maxAttempts: 1);
                var holding = HoldingOf(served, record);
                leftOut = holding is Holding.Gone && served.Count >= count;
                if (!leftOut)
                    return holding;
            }

            return Holding.Held;
        }
    }

    /// <summary>
    ///     What <paramref name="served"/> holds of the record. Each document is matched by its own ids, since a source
    ///     can ignore a filter it does not know.
    /// </summary>
    private static Holding HoldingOf(Served<Treatment> served, StoredRecord record)
    {
        string[] keys = [record.LegacyId, record.RecordId.ToString(), .. record.OtherIds];
        if (served.Unreadable.Any(document => keys.Any(key => MayBe(document, key))))
            return Holding.Held;

        return served.Documents
            .Where(t => record.IsAbout(t) && keys.Any(key => Names(t, key)
                || string.Equals(t.Id, key, StringComparison.OrdinalIgnoreCase)
                || t.Id == MongoObjectId.Coerce(key)))
            .Select(t => record.IsHeldBy(t) ? Holding.Held : Holding.Gone)
            .Aggregate(Holding.None, Stronger);
    }

    private static Holding Stronger(Holding one, Holding other) => one > other ? one : other;
}
