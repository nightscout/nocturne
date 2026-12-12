using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Runs <paramref name="before"/> ahead of each of the next <paramref name="times"/> non-query
/// statements that <paramref name="matches"/>, so a test can commit a change between the read a
/// write was decided on and the write. <paramref name="before"/> must change the row through a
/// context without this interceptor.
/// </summary>
public sealed class BeforeStatement(Func<DbCommand, bool> matches, int times, Func<Task> before) : DbCommandInterceptor
{
    private int _remaining = times;

    /// <summary>How many times <c>before</c> ran.</summary>
    public int Fired { get; private set; }

    /// <summary>Matches the <c>UPDATE</c> of <paramref name="table"/>, as EF writes it for either provider.</summary>
    public static Func<DbCommand, bool> UpdateOf(string table) => command =>
        command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
        && command.CommandText.Contains(table, StringComparison.Ordinal);

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (_remaining > 0 && matches(command))
        {
            _remaining--;
            await before();
            Fired++;
        }

        return result;
    }
}
