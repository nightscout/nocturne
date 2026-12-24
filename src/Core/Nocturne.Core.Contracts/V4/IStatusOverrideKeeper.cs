using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Contracts.V4;

/// <summary>A live override span opened by a device status that a purge removes.</summary>
/// <param name="Id">The row id of the span.</param>
/// <param name="Span">The span as it is stored before the purge.</param>
/// <param name="SentOverrideJson">The override the status sent, as its APS snapshot stores it, or null when it stores none.</param>
/// <param name="LeavingSnapshots">The row ids of the snapshots at the span's start that the purge removes.</param>
/// <param name="Contested">
/// Whether a live status the purge leaves is stored for the span's device where it could carry the span on. A span
/// without one goes.
/// </param>
public sealed record OpenedStatusOverride(
    Guid Id, StateSpan Span, string? SentOverrideJson, IReadOnlySet<Guid> LeavingSnapshots, bool Contested);

/// <summary>A live override span as it stands before a purge.</summary>
/// <param name="Id">The <see cref="StateSpan.Id"/> it is read under.</param>
/// <param name="Start">When the span starts.</param>
/// <param name="End">When the span ends; null while it is open.</param>
/// <param name="Group">The duplicate group of a hidden span and of the copies beside it, or null.</param>
/// <param name="IsDuplicate">Whether another copy of its group is shown in its place.</param>
/// <param name="Leaves">Whether the purge removes it whatever becomes of the spans it decides on.</param>
public sealed record LiveOverride(string Id, DateTime Start, DateTime? End, Guid? Group, bool IsDuplicate, bool Leaves);

/// <summary>The live override spans a purge decides on.</summary>
/// <param name="Spans">The spans the purged statuses opened.</param>
/// <param name="Live">Every live override span of the tenant, or none when no span is contested.</param>
public sealed record OpenedStatusOverrides(IReadOnlyList<OpenedStatusOverride> Spans, IReadOnlyList<LiveOverride> Live);

/// <summary>
/// Decides, by the rule the delete of one device status follows, which override spans of purged statuses a
/// status that stays still carries.
/// </summary>
/// <remarks>
/// Both members are asked while the purged statuses are still stored, and make the same decision.
/// </remarks>
public interface IStatusOverrideKeeper
{
    /// <summary>
    /// Moves each span of <paramref name="opened"/> that a status <paramref name="leaving"/> does not name carries to that
    /// status, silently, and returns the row ids of the others, which the caller removes before the statuses. A purge
    /// that stops partway can then be run again: a moved span is no longer one of its own, and any other still has
    /// the status that names it.
    /// </summary>
    Task<IReadOnlyList<Guid>> KeepHeldAsync(
        OpenedStatusOverrides opened, RecordSelector leaving, CancellationToken ct = default);

    /// <summary>How many spans of <paramref name="opened"/> <see cref="KeepHeldAsync"/> would return, writing nothing.</summary>
    Task<int> CountUnheldAsync(
        OpenedStatusOverrides opened, RecordSelector leaving, CancellationToken ct = default);
}
