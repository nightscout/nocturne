using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Runs <paramref name="before"/> ahead of each of the next <paramref name="times"/> non-query
/// statements that <paramref name="matches"/>, so a test can commit a change between the read a
/// write was decided on and the write. <paramref name="before"/> must change the row through a
/// context without this interceptor. With <paramref name="readers"/>, a statement run as a reader counts
/// too, as a <c>SaveChanges</c> batch is, so the same race can be forced on a tracked save and on a
/// set-based write.
/// </summary>
public sealed partial class BeforeStatement(Func<DbCommand, bool> matches, int times, Func<Task> before, bool readers = false)
    : DbCommandInterceptor
{
    private int _remaining = times;

    /// <summary>How many times <c>before</c> ran.</summary>
    public int Fired { get; private set; }

    /// <summary>Matches the <c>UPDATE</c> of <paramref name="table"/>, as EF writes it for either provider.</summary>
    public static Func<DbCommand, bool> UpdateOf(string table) => command =>
        command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
        && command.CommandText.Contains(table, StringComparison.Ordinal);

    /// <summary>
    /// Matches a command with an <c>UPDATE</c> or a <c>DELETE</c> of <paramref name="table"/> anywhere in it,
    /// as a <c>SaveChanges</c> batch carries it among other statements.
    /// </summary>
    public static Func<DbCommand, bool> WriteOf(string table) => command =>
        Write().Matches(command.CommandText).Any(m => m.Groups["table"].Value.Trim('"') == table);

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await RunBeforeAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (readers)
            await RunBeforeAsync(command);
        return result;
    }

    private async Task RunBeforeAsync(DbCommand command)
    {
        if (_remaining > 0 && matches(command))
        {
            _remaining--;
            await before();
            Fired++;
        }
    }

    [GeneratedRegex(@"\b(?:UPDATE|DELETE\s+FROM)\s+(?<table>""?\w+""?)", RegexOptions.IgnoreCase)]
    private static partial Regex Write();
}
