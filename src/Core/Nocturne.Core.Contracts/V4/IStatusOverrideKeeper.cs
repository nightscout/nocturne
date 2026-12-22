using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.V4;

/// <summary>A live override span opened by a device status that a purge removes.</summary>
/// <param name="Id">The row id of the span.</param>
/// <param name="SentOverrideJson">The override the status sent, as its APS snapshot stores it, or null when it stores none.</param>
public sealed record OpenedStatusOverride(Guid Id, StateSpan Span, string? SentOverrideJson);

/// <summary>
/// Decides, by the rule the delete of one device status follows, which override spans of purged statuses a
/// status that stays still carries.
/// </summary>
public interface IStatusOverrideKeeper
{
    /// <summary>
    /// Keys each of <paramref name="opened"/> that a stored status still carries to that status, silently, and
    /// returns the row ids of the others, which the caller removes. Call it once the purged statuses are gone.
    /// </summary>
    Task<IReadOnlyList<Guid>> KeepHeldAsync(IReadOnlyCollection<OpenedStatusOverride> opened, CancellationToken ct = default);

    /// <summary>
    /// How many of <paramref name="opened"/> <see cref="KeepHeldAsync"/> would return after a purge of
    /// <paramref name="source"/>, whose statuses are still stored.
    /// </summary>
    Task<int> CountUnheldAsync(
        IReadOnlyCollection<OpenedStatusOverride> opened, string source, CancellationToken ct = default);
}
