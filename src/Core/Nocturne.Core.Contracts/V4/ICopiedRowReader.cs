using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.V4;

/// <summary>What a connector copies besides the <see cref="Nocturne.Core.Models.V4.IV4Record"/>s of <see cref="CopiedRecord"/>.</summary>
public enum CopiedRowKind
{
    StateSpan,
    SleepSession,
    HeartRate,
    StepCount,
    DeviceStatus,
    Food,
}

/// <summary>A live row a connector copied.</summary>
/// <param name="Id">The id of the row here.</param>
/// <param name="Key">The key the connector stored it under.</param>
/// <param name="At">Its time: the start of a span or a night, and for a food, which has none, when it was stored.</param>
/// <param name="EditedByPerson">Whether it can hold a person's edit.</param>
/// <param name="SyncIdentifier">The sync identifier it is found by too, where it has one.</param>
/// <param name="Category">The category of a state span.</param>
public sealed record CopiedRow(
    Guid Id, string Key, DateTime At, bool EditedByPerson, string? SyncIdentifier = null, StateSpanCategory? Category = null);

/// <summary>Reads what a connector copied of each kind but device statuses, which are stored in parts.</summary>
public interface ICopiedRowReader
{
    /// <summary>
    /// The live rows of <paramref name="source"/> timed from <paramref name="from"/> to <paramref name="to"/>, both
    /// inclusive. Foods are all given.
    /// </summary>
    /// <param name="kind">Which rows.</param>
    /// <param name="source">The connector's data source.</param>
    /// <param name="from">The earliest time.</param>
    /// <param name="to">The latest time.</param>
    /// <param name="auditedSince">Since when the audit log is complete, or null when it always was.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<IReadOnlyList<CopiedRow>> GetAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, DateTime? auditedSince, CancellationToken ct = default);

    /// <summary>The live rows of <paramref name="source"/> stored under one of <paramref name="keys"/>.</summary>
    /// <inheritdoc cref="GetAsync" path="/param"/>
    Task<IReadOnlyList<CopiedRow>> GetByKeysAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, DateTime? auditedSince, CancellationToken ct = default);
}
