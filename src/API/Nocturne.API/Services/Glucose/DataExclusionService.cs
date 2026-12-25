using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Default <see cref="IDataExclusionService"/>, over <see cref="IStateSpanService"/>, which clears the cached statistics
/// a write of one of these spans changes.
/// </summary>
public sealed class DataExclusionService(IStateSpanService stateSpans) : IDataExclusionService
{
    private const string UserMarked = nameof(DataExclusionState.UserMarked);

    public Task<StateSpan> MarkAsync(
        DataExclusionState state,
        long startMills,
        long endMills,
        string source,
        WriteOrigin origin,
        IReadOnlyDictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfEmpty(startMills, endMills);
        return stateSpans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.DataExclusion,
            State = state.ToString(),
            StartTimestamp = startMills.ToUtcDateTime(),
            EndTimestamp = endMills.ToUtcDateTime(),
            Source = source,
            Metadata = metadata is null ? null : new Dictionary<string, object>(metadata),
        }, origin, cancellationToken);
    }

    public async Task<StateSpan?> UpdateMarkAsync(
        string id, long startMills, long endMills, WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        ThrowIfEmpty(startMills, endMills);
        if (await FindMarkAsync(id, cancellationToken) is not { } mark)
            return null;

        mark.StartTimestamp = startMills.ToUtcDateTime();
        mark.EndTimestamp = endMills.ToUtcDateTime();
        return await stateSpans.UpdateStateSpanAsync(id, mark, origin, cancellationToken);
    }

    public async Task<bool> DeleteMarkAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default) =>
        await FindMarkAsync(id, cancellationToken) is not null
        && (await stateSpans.DeleteStateSpanAsync(id, origin, cancellationToken)).Count > 0;

    public async Task<StateSpan?> EndOpenAsync(
        string id, long endMills, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        if (await FindOpenAsync(id, cancellationToken) is not { } open)
            return null;

        var end = endMills.ToUtcDateTime();
        if (endMills <= open.StartMills)
            throw new StateSpanEndsBeforeStartException(open.StartTimestamp, end);

        open.EndTimestamp = end;
        return await stateSpans.UpdateStateSpanAsync(id, open, origin, cancellationToken);
    }

    public async Task<bool> DeleteOpenAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default) =>
        await FindOpenAsync(id, cancellationToken) is not null
        && (await stateSpans.DeleteStateSpanAsync(id, origin, cancellationToken)).Count > 0;

    private async Task<StateSpan?> FindOpenAsync(string id, CancellationToken cancellationToken) =>
        await stateSpans.GetStateSpanByIdAsync(id, cancellationToken) is { } span && span.LeavesOutEveryLaterReading()
            ? span
            : null;

    private async Task<StateSpan?> FindMarkAsync(string id, CancellationToken cancellationToken)
    {
        var span = await stateSpans.GetStateSpanByIdAsync(id, cancellationToken);
        return span is { Category: StateSpanCategory.DataExclusion, State: UserMarked } ? span : null;
    }

    private static void ThrowIfEmpty(long startMills, long endMills)
    {
        if (endMills <= startMills)
            throw new ArgumentException("A data exclusion ends after it starts.", nameof(endMills));
    }
}
