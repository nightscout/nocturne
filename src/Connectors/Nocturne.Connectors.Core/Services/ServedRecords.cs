using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <summary>A stored record a pull is about to delete or overwrite without the document of it that decides.</summary>
/// <param name="LegacyId">The legacy id the record is stored under, or its own id when it has none.</param>
/// <param name="RecordId">The record's own id, which an earlier write-back may have sent it as.</param>
/// <param name="At">The time the record is stored at.</param>
/// <param name="Read">The treatment whose read deletes or overwrites the record, as the source served it.</param>
public abstract record StoredRecord(string LegacyId, Guid RecordId, DateTime At, Treatment Read)
{
    /// <summary>The other ids of documents that can hold the record, such as that of the meal it was sent in.</summary>
    public IReadOnlyList<string> OtherIds { get; init; } = [];

    /// <summary>Whether <paramref name="document"/>, one that names this record, says anything of the question. By default each does.</summary>
    public virtual bool IsAbout(Treatment document) => true;

    /// <summary>Whether <paramref name="document"/>, one of this record, still holds what the record holds.</summary>
    public abstract bool IsHeldBy(Treatment document);

    /// <summary>The answer when the read by time has none and the finds by id, which some releases refuse, could not be made.</summary>
    public virtual bool HeldWhenNotSearched => false;

    /// <summary>What tells two questions of one kind about one record apart.</summary>
    public virtual string? AskedAs => null;
}

/// <summary>Carbs stored apart from the bolus of their meal, which a pull now reads without carbs.</summary>
/// <param name="LegacyId"><inheritdoc cref="StoredRecord" path="/param[@name='LegacyId']"/></param>
/// <param name="RecordId"><inheritdoc cref="StoredRecord" path="/param[@name='RecordId']"/></param>
/// <param name="At"><inheritdoc cref="StoredRecord" path="/param[@name='At']"/></param>
/// <param name="HasCarbs">Whether the stored record has carbs, and not only fat or protein.</param>
/// <param name="Meal">The meal as the source served it.</param>
public sealed record StoredMealCarbs(string LegacyId, Guid RecordId, DateTime At, bool HasCarbs, Treatment Meal)
    : StoredRecord(LegacyId, RecordId, At, Meal)
{
    /// <remarks>
    /// Fat or protein alone counts only for a record without carbs: one with carbs was edited into it, and would keep
    /// carbs the source no longer has.
    /// </remarks>
    public override bool IsHeldBy(Treatment document) =>
        document.IsValid != false
        && (document.Carbs > 0 || document.UnreadDoses.HasFlag(UnreadDoses.Carbs)
            || (!HasCarbs && (document.Fat > 0 || document.Protein > 0)));
}

/// <summary>A copy of a record that a pull now reads as another type, linked with it as one event.</summary>
/// <param name="LegacyId"><inheritdoc cref="StoredRecord" path="/param[@name='LegacyId']"/></param>
/// <param name="RecordId"><inheritdoc cref="StoredRecord" path="/param[@name='RecordId']"/></param>
/// <param name="At"><inheritdoc cref="StoredRecord" path="/param[@name='At']"/></param>
/// <param name="Holds">Whether a document is still of the copy's type.</param>
/// <param name="Retyped">The re-typed document as the source served it.</param>
public sealed record StoredCopy(string LegacyId, Guid RecordId, DateTime At, Func<Treatment, bool> Holds, Treatment Retyped)
    : StoredRecord(LegacyId, RecordId, At, Retyped)
{
    public override bool IsHeldBy(Treatment document) => document.IsValid != false && Holds(document);
}

/// <summary>
/// A record of which a pull read a document under a name an earlier write-back sent it by. The source holds the record
/// under a more current name when it has a document that outranks the one read, also one marked invalid, which deletes
/// the record for every copy.
/// </summary>
/// <param name="LegacyId"><inheritdoc cref="StoredRecord" path="/param[@name='LegacyId']"/></param>
/// <param name="RecordId"><inheritdoc cref="StoredRecord" path="/param[@name='RecordId']"/></param>
/// <param name="At"><inheritdoc cref="StoredRecord" path="/param[@name='At']"/></param>
/// <param name="Name">The name the document was read under.</param>
/// <param name="Outranks">Whether a document of the record is more current than that one.</param>
/// <param name="Old">The document as the source served it.</param>
public sealed record OutdatedCopy(
    string LegacyId, Guid RecordId, DateTime At, string Name, Func<Treatment, bool> Outranks, Treatment Old)
    : StoredRecord(LegacyId, RecordId, At, Old)
{
    public override bool IsAbout(Treatment document) => Outranks(document);

    public override bool IsHeldBy(Treatment document) => true;

    /// <remarks>An old dose must not take the place of the stored one on a search that was not made.</remarks>
    public override bool HeldWhenNotSearched => true;

    public override string AskedAs => Name;
}

/// <summary>The source did not say whether it still holds a record, so the batch that would delete it cannot be written.</summary>
/// <param name="inner">What went wrong.</param>
/// <param name="sourceResponded">
/// True when the source was read and what it served is no answer for this record. False when the read failed: no
/// response, an error status, or a body that could not be read. The source is then not asked about other records either.
/// </param>
public sealed class RecordUnansweredException(Exception inner, bool sourceResponded)
    : Exception("The source did not say whether it still holds a record", inner)
{
    /// <summary>Whether the source was read; false when the read failed, also with an error the source sent.</summary>
    public bool SourceResponded { get; } = sourceResponded;
}

/// <summary>
/// Whether the source of a pull still holds a <see cref="StoredRecord"/> of which the batch holds no document: the
/// document may be in another batch of the pull, or at a time the pull does not read.
/// </summary>
/// <remarks>
/// Ambient so that the publisher, the service and the store between the connector and the batch do not each pass it
/// on. The connector's treatment sync opens it and disposes of it. What flows is the question to the source and the
/// answers it gave, one for each stored record and question, so a retry asks nothing again. Once a read of the source
/// failed, every record it has not answered for is unanswered without a request: each would cost the whole of its
/// retries, and a few use up the time a sync has. A scope inside another is an error. Work that outlives the scope
/// reads none: disposing closes the scope itself, not only the flow that opened it.
/// </remarks>
public static class ServedRecords
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Whether a source can be asked. Without one <see cref="StillServedAsync"/> is false for every record.</summary>
    public static bool CanAsk => Current.Value is { Closed: false };

    /// <summary>Opens the scope for the current flow until it is disposed.</summary>
    /// <param name="ask">
    /// Asks the source. It throws <see cref="RecordUnansweredException"/> when the source does not answer.
    /// </param>
    /// <exception cref="InvalidOperationException">A scope is open.</exception>
    public static IDisposable Open(Func<StoredRecord, CancellationToken, Task<bool>> ask)
    {
        if (CanAsk)
            throw new InvalidOperationException("A pull is already asking its source about stored records.");

        return Current.Value = new Scope(ask);
    }

    /// <summary>Whether the source still holds <paramref name="record"/>; false with no scope open.</summary>
    /// <exception cref="RecordUnansweredException">The source did not answer, now or earlier in the scope.</exception>
    public static Task<bool> StillServedAsync(StoredRecord record, CancellationToken ct) =>
        Current.Value is { Closed: false } scope ? scope.AnswerAsync(record, ct) : Task.FromResult(false);

    private sealed class Scope(Func<StoredRecord, CancellationToken, Task<bool>> ask) : IDisposable
    {
        private readonly Dictionary<(Type Question, Guid RecordId, string? AskedAs), (bool Served, RecordUnansweredException? Unanswered)> _answers = [];
        private RecordUnansweredException? _unresponsive;

        public bool Closed { get; private set; }

        public async Task<bool> AnswerAsync(StoredRecord record, CancellationToken ct)
        {
            var key = (record.GetType(), record.RecordId, record.AskedAs);
            if (!_answers.TryGetValue(key, out var answer))
            {
                if (_unresponsive is not null)
                    throw Again(_unresponsive);

                try
                {
                    answer = (await ask(record, ct), null);
                }
                catch (RecordUnansweredException ex)
                {
                    answer = (false, ex);
                    if (!ex.SourceResponded)
                        _unresponsive = ex;
                }

                _answers[key] = answer;
            }

            return answer.Unanswered is { } unanswered
                ? throw Again(unanswered)
                : answer.Served;
        }

        private static RecordUnansweredException Again(RecordUnansweredException unanswered) =>
            new(unanswered.InnerException!, unanswered.SourceResponded);

        public void Dispose() => Closed = true;
    }
}
