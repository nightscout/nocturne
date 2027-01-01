using System.Collections;
using System.Runtime.CompilerServices;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// The records a bulk write returns, and how many of the submitted records it did not write because the
/// user had deleted them. A repository returns what it persisted; a service returns what it returned
/// before it carried the count.
/// </summary>
/// <remarks>
/// A collection expression builds one with nothing skipped.
/// </remarks>
[CollectionBuilder(typeof(BulkWrite), nameof(BulkWrite.Create))]
public sealed class BulkWrite<TRecord>(IReadOnlyList<TRecord> written, int skippedDeleted) : IReadOnlyList<TRecord>
{
    /// <summary>
    /// Records the caller asked to write that were not written because the user had deleted them,
    /// counted once the batch is collapsed to one record per identity. A re-import never brings those
    /// back.
    /// </summary>
    public int SkippedDeleted { get; } = skippedDeleted;

    /// <summary>
    /// The written records that updated a stored row in place rather than inserting one. The same
    /// instances the collection enumerates.
    /// </summary>
    public IReadOnlyList<TRecord> Updated { get; init; } = [];

    /// <summary>
    /// The records whose stored row already held what they carry, so nothing was written for them.
    /// Disjoint from <see cref="Updated"/>; the same instances the collection enumerates.
    /// </summary>
    public IReadOnlyList<TRecord> Unchanged { get; init; } = [];

    /// <summary>The records that inserted a row: those neither <see cref="Updated"/> nor <see cref="Unchanged"/>.</summary>
    public IReadOnlyList<TRecord> Created
    {
        get
        {
            if (Updated.Count == 0 && Unchanged.Count == 0 && SpansKept.Count == 0)
                return written;
            var stored = new HashSet<object?>(
                Updated.Concat(Unchanged).Concat(SpansKept.Select(kept => kept.Record)).Cast<object?>(), ReferenceEqualityComparer.Instance);
            return written.Where(r => !stored.Contains(r)).ToList();
        }
    }

    /// <summary>
    /// Submitted records not written because another record of the batch, with a legacy id of its own, holds their sync
    /// key, which names one record.
    /// </summary>
    public IReadOnlyList<TRecord> HeldByAnother { get; init; } = [];

    /// <summary>
    /// Submitted records not written because writing them fails the same way every time, in
    /// submission order. The rest of the batch was still written.
    /// </summary>
    public IReadOnlyList<BulkWriteRejection<TRecord>> Rejected { get; init; } = [];

    /// <summary>
    /// Submitted records not written because their id names a stored span an upload does not change
    /// (<see cref="Contracts.Repositories.StateSpanUpsert.Kept"/>). Unlike one of <see cref="Rejected"/>, such a record is answered
    /// to its uploader as if it was stored. A repository leaves it out of the collection, and a service puts it back.
    /// </summary>
    public IReadOnlyList<KeptSpan<TRecord>> SpansKept { get; init; } = [];

    /// <summary>
    /// Submitted records stored without a value that cannot be read, in submission order, each with what was left out.
    /// They are among the written records too.
    /// </summary>
    public IReadOnlyList<BulkWriteRejection<TRecord>> StoredInPart { get; init; } = [];

    /// <summary>
    /// The submitted records sent with <c>isValid: false</c> that deleted the live record their id
    /// names, in submission order. The rest of those were stored already deleted, or wrote nothing.
    /// </summary>
    public IReadOnlyList<TRecord> Invalidated { get; init; } = [];

    public int Count => written.Count;

    public TRecord this[int index] => written[index];

    public IEnumerator<TRecord> GetEnumerator() => written.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A submitted record a bulk write refused, in whole or in part, and why.</summary>
/// <param name="Index">Its zero-based position in the submitted batch.</param>
/// <param name="Record">The record as submitted.</param>
/// <param name="Reason">Why it cannot be stored, fit to show the client.</param>
public sealed record BulkWriteRejection<TRecord>(int Index, TRecord Record, string Reason)
{
    /// <summary>
    /// What a change to the stored <see cref="Record"/> lost, or null for a record sent whole. The change does not repeat
    /// what an earlier write of the record lost, so it is no resend of that.
    /// </summary>
    public string? Change { get; init; }
}

/// <summary>A submitted record left out of a bulk write because of the span stored under its id.</summary>
/// <param name="Position">Where the answer holds it: its zero-based position among the written records and those kept.</param>
/// <param name="Record">The record as submitted.</param>
/// <param name="Stored">The category of the stored span.</param>
public sealed record KeptSpan<TRecord>(int Position, TRecord Record, StateSpanCategory Stored);

/// <summary>Builds a <see cref="BulkWrite{TRecord}"/> from a collection expression.</summary>
public static class BulkWrite
{
    public static BulkWrite<TRecord> Create<TRecord>(ReadOnlySpan<TRecord> written) => new(written.ToArray(), 0);
}

/// <summary>
/// What a write committed, carried on the exception a step after its commit threw, so the caller
/// still accounts for it.
/// </summary>
/// <remarks>
/// Carried on the exception rather than wrapping it, so a cancellation stays a cancellation.
/// </remarks>
public static class CommittedWrite
{
    private const string Key = "Nocturne.CommittedWrite";

    public static void Attach<TResult>(Exception exception, TResult committed) where TResult : class =>
        exception.Data[Key] = committed;

    public static bool TryGet<TResult>(Exception exception, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TResult? committed)
        where TResult : class
    {
        committed = exception.Data[Key] as TResult;
        return committed is not null;
    }

    /// <summary>
    /// Runs <paramref name="write"/> and gives what it wrote to <paramref name="handOn"/>, also when it failed after its
    /// commit. The failure is then thrown, unless <paramref name="handOn"/> throws one of its own.
    /// </summary>
    public static async Task<BulkWrite<TRecord>> HandingOnAsync<TRecord>(
        Func<Task<BulkWrite<TRecord>>> write, Func<BulkWrite<TRecord>, Task> handOn)
    {
        BulkWrite<TRecord> written;
        try
        {
            written = await write();
        }
        catch (Exception ex) when (TryGet<BulkWrite<TRecord>>(ex, out var committed))
        {
            await handOn(committed);
            throw;
        }

        await handOn(written);
        return written;
    }
}

/// <summary>
/// The outcome of <see cref="ILegacyKeyedRepository{TRecord}.BulkUpsertByLegacyIdAsync"/>: each
/// written record keyed by legacy id, and how many records were withheld because the user had
/// deleted them.
/// </summary>
/// <typeparam name="TRecord">The V4 record type.</typeparam>
public sealed record LegacyUpsertBatch<TRecord>(
    IReadOnlyDictionary<string, LegacyUpsert<TRecord>> Outcomes,
    int SkippedDeleted);
