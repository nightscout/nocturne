using System.Diagnostics;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// The walk of a one-time repair over a tenant's stored duplicate groups, a batch at a time: by canonical
/// id from <see cref="JobCursor.Id"/> within the type at <see cref="JobCursor.Page"/> of
/// <see cref="LinkedRecordTypes.TypePhases"/>.
/// </summary>
internal static class DuplicateGroupWalk
{
    /// <summary>Groups one batch holds.</summary>
    internal const int BatchSize = 1000;

    /// <param name="from">Where the slice starts.</param>
    /// <param name="sliceLength">How long the slice lasts; it always handles one batch.</param>
    /// <param name="walks">Whether the repair reads a type.</param>
    /// <param name="nextBatch">The next canonical ids of a type after one, in order; none ends the type.</param>
    /// <param name="handle">Repairs a batch.</param>
    /// <returns>Where the next slice resumes, or null when the walk is done.</returns>
    public static async Task<JobCursor?> RunAsync(
        JobCursor? from,
        TimeSpan sliceLength,
        Func<RecordType, bool> walks,
        Func<RecordType, Guid?, Task<Guid[]>> nextBatch,
        Func<RecordType, Guid[], Task> handle)
    {
        var slice = Stopwatch.StartNew();
        var after = from?.Id;
        for (var index = from?.Page ?? 0; index < LinkedRecordTypes.TypePhases.Length; index++, after = null)
        {
            var recordType = LinkedRecordTypes.TypePhases[index].RecordType;
            if (!walks(recordType))
                continue;

            while (await nextBatch(recordType, after) is { Length: > 0 } batch)
            {
                await handle(recordType, batch);
                after = batch[^1];
                if (slice.Elapsed >= sliceLength)
                    return new JobCursor(Id: after, Page: index);
            }
        }

        return null;
    }
}
