using Nocturne.API.Authorization;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// The sends of <see cref="StateSpanRecordChangeSubscriber"/>: a state span as a native record, in the
/// shape <see cref="SignalRRecordChangeSubscriber"/> sends. The v1 and v3 treatment feeds serve an
/// override, a temporary target, a profile switch or a pump mode, and a classic socket client refetches
/// treatments only when a broadcast names them (see <c>legacy-delta.ts</c> in the bridge).
/// </summary>
/// <remarks>
/// Every <see cref="Nocturne.Core.Contracts.V4.WriteOrigin.Live"/> span write is sent, by whoever wrote
/// it, and a backfill sends nothing. A span rides the V4 category whose governing scope is the span
/// category's read scope (<see cref="StateSpanReadScopeGuard"/>), for the reason
/// <see cref="V4BroadcastMap"/> gives. A span category with no such scope sends nothing. A decomposed
/// upload also broadcasts its own treatment record; that is a different record from its span.
/// </remarks>
internal static class StateSpanBroadcast
{
    public const string RecordType = "stateSpan";

    private static readonly IReadOnlyDictionary<string, string> CategoryOfReadScope =
        RealtimeCategories.V4.ToDictionary(category => RealtimeCategories.GoverningScopes[category]);

    /// <summary>The broadcast category of a span category, or null when none reads it.</summary>
    public static string? CategoryOf(StateSpanCategory category) =>
        CategoryOfReadScope.GetValueOrDefault(StateSpanReadScopeGuard.RequiredReadScope(category));

    public static Task StateSpanCreatedAsync(this ISignalRBroadcastService broadcast, StateSpan span) =>
        CategoryOf(span.Category) is { } category
            ? broadcast.BroadcastStorageCreateAsync(category, new { colName = category, recordType = RecordType, doc = span })
            : Task.CompletedTask;

    public static Task StateSpanUpdatedAsync(this ISignalRBroadcastService broadcast, StateSpan span) =>
        CategoryOf(span.Category) is { } category
            ? broadcast.BroadcastStorageUpdateAsync(category, new { colName = category, recordType = RecordType, doc = span })
            : Task.CompletedTask;

    public static Task StateSpanDeletedAsync(this ISignalRBroadcastService broadcast, StateSpan span) =>
        CategoryOf(span.Category) is { } category
            ? broadcast.BroadcastStorageDeleteAsync(category, new { colName = category, recordType = RecordType, id = span.Id })
            : Task.CompletedTask;
}
