namespace Nocturne.Core.Models.Queries;

public static class RowScan
{
    /// <summary>
    /// The same rows, ending with an <see cref="OperationCanceledException"/> at the next one once
    /// <paramref name="ct"/> is cancelled. For a loop over loaded rows that awaits nothing, such as a find's
    /// filter, which would otherwise run on after its caller has gone.
    /// </summary>
    public static IEnumerable<T> Until<T>(this IEnumerable<T> rows, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            yield return row;
        }
    }
}
