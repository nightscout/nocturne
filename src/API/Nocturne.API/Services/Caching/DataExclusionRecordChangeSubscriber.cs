using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Caching;

/// <summary>
/// Clears the cached statistics a committed <see cref="StateSpan"/> write changes, for a write of any
/// origin (<see cref="DataExclusionCacheInvalidation"/> says which spans change one).
/// </summary>
internal sealed class DataExclusionRecordChangeSubscriber(DataExclusionCacheInvalidation exclusions) : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Invalidate;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        var spans = batch.Changes.Where(c => c.RecordType == typeof(StateSpan)).ToList();
        return exclusions.ClearForAsync(
            spans.SelectMany(c => c.Created.OfType<StateSpan>()),
            spans.SelectMany(c => c.Updated.OfType<StateSpan>()),
            spans.SelectMany(c => c.Deleted.OfType<StateSpan>()));
    }
}
