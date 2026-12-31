using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The stored records of one health series (body weight, heart rate, step count), one context of the
/// scope's reader per call.
/// </summary>
/// <remarks>
/// A route id is the record's own id or the MongoDB ObjectId it carried into the migration, so a
/// link minted against the legacy database keeps resolving.
/// </remarks>
/// <typeparam name="T">The domain record type.</typeparam>
public interface IHealthSeriesRepository<T>
    where T : class
{
    /// <summary>A page of records, newest first.</summary>
    Task<IReadOnlyList<T>> GetNewestFirstAsync(int count, int skip, CancellationToken ct = default);

    /// <summary>The record with the given route id, or <see langword="null"/>.</summary>
    Task<T?> GetByIdAsync(string id, CancellationToken ct = default);

    /// <summary>Whether any record was observed in <c>[from, to)</c>. Reads one row at most.</summary>
    Task<bool> AnyObservedInAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>The number of records observed in <c>[from, to)</c>.</summary>
    Task<int> CountObservedInAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>The latest <paramref name="count"/> records observed in <c>[from, to)</c>, newest first.</summary>
    Task<IReadOnlyList<T>> GetObservedInNewestFirstAsync(
        DateTime from, DateTime to, int count, CancellationToken ct = default);

    /// <summary>
    /// Stores <paramref name="records"/> and returns what was stored, in their order. A record whose
    /// (DataSource, SyncIdentifier), or else whose id, is held by a live row updates it in place; one
    /// with either key held only by a row the user deleted is dropped; one whose id names a row the
    /// system deleted revives it. Of the records that share a key or a row, the last that is not dropped is stored.
    /// </summary>
    Task<IReadOnlyList<T>> UpsertAsync(IReadOnlyCollection<T> records, CancellationToken ct = default);

    /// <summary>
    /// Overwrites the record with the given route id, or returns <see langword="null"/> when there is none.
    /// </summary>
    Task<T?> UpdateAsync(string id, T record, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes the record with the given route id. Returns <see langword="false"/> when there is none.
    /// </summary>
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Hard-deletes every record <paramref name="source"/> wrote, user tombstones included, so that
    /// none of its sync keys is held any more. Returns the number deleted.
    /// </summary>
    Task<int> PurgeSourceAsync(string source, CancellationToken ct = default);

    /// <summary>
    /// The live records <paramref name="source"/> wrote that carry a sync identifier and were observed
    /// in <c>[from, to)</c>, at most <paramref name="limit"/> of them, in no order.
    /// </summary>
    Task<IReadOnlyList<SourceRecordKey>> GetSyncKeysAsync(
        string source, DateTime from, DateTime to, int limit, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes the live records of <paramref name="ids"/> that <paramref name="source"/> wrote, as
    /// a system delete that a later sync may re-create. They are deleted at <paramref name="deletedAt"/>, or now when it
    /// is null. One a person changed stays: its source may name it under the time it had before. Returns the number deleted.
    /// </summary>
    Task<int> RetireAsync(
        string source, IReadOnlyCollection<Guid> ids, DateTime? deletedAt, CancellationToken ct = default);
}

/// <summary>A stored record and the key its source identifies it by.</summary>
/// <param name="Id">The record's own id.</param>
/// <param name="Key">The source's identifier for the record.</param>
public sealed record SourceRecordKey(Guid Id, string Key);

/// <summary>
/// <see cref="IHealthSeriesRepository{T}"/> for a series keyed on the instant each measurement was
/// observed, with the reads that timestamp makes possible.
/// </summary>
/// <typeparam name="T">The domain record type.</typeparam>
public interface IObservedHealthSeriesRepository<T> : IHealthSeriesRepository<T>
    where T : class
{
    /// <summary>A page of records newest first, limited to those observed in <c>[from, to]</c>.</summary>
    /// <param name="count">Maximum number of records to return.</param>
    /// <param name="skip">Number of records to skip.</param>
    /// <param name="from">Inclusive lower bound, or <see langword="null"/> for none.</param>
    /// <param name="to">Inclusive upper bound, or <see langword="null"/> for none.</param>
    /// <param name="hidden">The records to leave out.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<T>> GetNewestFirstAsync(
        int count, int skip, DateTime? from, DateTime? to, HiddenSourceSpans hidden, CancellationToken ct = default);

    /// <summary>Whether any record observed in <c>[from, to)</c> is not in <paramref name="hidden"/>. Reads one row at most.</summary>
    Task<bool> AnyObservedInAsync(DateTime from, DateTime to, HiddenSourceSpans hidden, CancellationToken ct = default);

    /// <summary>The number of records observed in <c>[from, to]</c> that are not in <paramref name="hidden"/>, a <see langword="null"/> bound being none.</summary>
    Task<int> CountInWindowAsync(DateTime? from, DateTime? to, HiddenSourceSpans hidden, CancellationToken ct = default);

    /// <summary>
    /// Records observed in <c>[from, to)</c> that are not in <paramref name="hidden"/>, oldest first. A
    /// <see langword="null"/> <paramref name="count"/> returns every such record in the range.
    /// </summary>
    Task<IReadOnlyList<T>> GetByDateRangeAsync(
        DateTime from, DateTime to, int? count, int skip, HiddenSourceSpans hidden, CancellationToken ct = default);

    /// <summary>
    /// The latest timestamp written by <paramref name="source"/> at or before <paramref name="notAfter"/>
    /// (a connector's resume watermark, <see cref="DeviceClockSkew.LatestCredible"/>), or <see langword="null"/>
    /// when that source has written none at or before <paramref name="notAfter"/>.
    /// </summary>
    Task<DateTime?> GetLatestTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default);
}

/// <summary><see cref="IHealthSeriesRepository{T}"/> for body weight.</summary>
public interface IBodyWeightRepository : IHealthSeriesRepository<BodyWeight>
{
    /// <summary>
    /// Whether any record observed in <c>[from, to)</c> carries <paramref name="measure"/>. Reads one row at most.
    /// </summary>
    Task<bool> AnyMeasuredInAsync(DateTime from, DateTime to, BodyWeightMeasure measure, CancellationToken ct = default);
}

/// <summary>A figure a body weight record may carry.</summary>
public enum BodyWeightMeasure
{
    /// <summary>The weight, which every record carries.</summary>
    Weight,

    /// <summary>The body fat percent, where the scale measures it.</summary>
    BodyFat,

    /// <summary>The lean mass, where the scale measures it.</summary>
    LeanMass,
}

/// <summary><see cref="IObservedHealthSeriesRepository{T}"/> for heart rate.</summary>
public interface IHeartRateRepository : IObservedHealthSeriesRepository<HeartRate>
{
    /// <summary>
    /// One reading per UTC minute observed in <c>[from, to)</c>, its rounded mean without the readings in
    /// <paramref name="hidden"/>, oldest first.
    /// Grouped in the database so a dense wearable stream does not cross into the caller.
    /// </summary>
    Task<IReadOnlyList<HeartRate>> GetMinuteAveragesAsync(
        DateTime from, DateTime to, HiddenSourceSpans hidden, CancellationToken ct = default);
}
