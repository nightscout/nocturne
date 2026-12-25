using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Holds a transaction open once a non-query statement that <paramref name="matches"/> has run in it,
/// until the test releases it.
/// </summary>
public sealed class HoldAfterStatement(Func<DbCommand, bool> matches) : DbCommandInterceptor
{
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (matches(command))
        {
            Reached.TrySetResult();
            await Release.Task.WaitAsync(Eventually.DefaultPatience, cancellationToken);
        }

        return result;
    }
}
