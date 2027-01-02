using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Runs work of a test just before a statement the API sends, so that a second write meets a request at a chosen
/// point between what it reads and what it writes.
/// </summary>
public sealed class StatementHook : DbCommandInterceptor
{
    /// <summary>How long the statement waits for work that waits itself, for a lock the request holds.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(400);

    private sealed class Armed(int before, Func<Task> work)
    {
        private int _left = before;

        public TaskCompletionSource<Task> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task OnStatementAsync()
        {
            if (Interlocked.Decrement(ref _left) != -1)
                return;
            var running = Task.Run(work);
            Started.SetResult(running);
            await Task.WhenAny(running, Task.Delay(Patience));
        }
    }

    private volatile Armed? _armed;

    /// <summary>
    /// Runs <paramref name="request"/>, and <paramref name="other"/> just before its statement number
    /// <paramref name="statement"/>, counted from 0. Answers false when the request sent fewer, and then
    /// <paramref name="other"/> has not run.
    /// </summary>
    public async Task<bool> MeetAsync(int statement, Func<Task> request, Func<Task> other)
    {
        var armed = new Armed(statement, other);
        _armed = armed;
        try
        {
            await request();
        }
        finally
        {
            _armed = null;
        }

        if (!armed.Started.Task.IsCompleted)
            return false;
        await await armed.Started.Task;
        return true;
    }

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<StatementHook>();
        services.ConfigureDbContext<NocturneDbContext>((sp, options) => options.AddInterceptors(sp.GetRequiredService<StatementHook>()));
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (_armed is { } armed)
            await armed.OnStatementAsync();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (_armed is { } armed)
            await armed.OnStatementAsync();
        return result;
    }
}
