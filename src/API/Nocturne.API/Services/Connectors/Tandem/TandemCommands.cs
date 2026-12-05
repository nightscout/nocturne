using System.Globalization;

namespace Nocturne.API.Services.Connectors.Tandem;

/// <summary>
/// The operator's Tandem verbs on the API binary (<see cref="TandemRedateCommand"/>,
/// <see cref="TandemDedupeSnapshotsCommand"/>). A verb runs in place of the server: no migrations, no
/// hosted services, no requests served.
/// </summary>
internal static class TandemCommands
{
    public static bool IsInvoked(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0] is TandemRedateCommand.Verb or TandemDedupeSnapshotsCommand.Verb;

    /// <summary>Keeps the host's information logs out of the report a verb prints.</summary>
    public static void QuietLogging(IServiceCollection services) =>
        services.PostConfigure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.Warning;
        });

    /// <returns>The process's exit code.</returns>
    public static Task<int> RunAsync(
        IServiceProvider services, IReadOnlyList<string> args, TextWriter output, CancellationToken ct) =>
        args[0] == TandemRedateCommand.Verb
            ? TandemRedateCommand.RunAsync(services, args, output, ct)
            : TandemDedupeSnapshotsCommand.RunAsync(services, args, output, ct);

    /// <summary>
    /// The arguments after a verb: <c>--tenant</c>, the dates, the flags given of those the verb takes, and
    /// the values given of those it takes, by name.
    /// </summary>
    internal sealed record Arguments(
        string Tenant, DateOnly? From, DateOnly? To, IReadOnlySet<string> Flags, IReadOnlyDictionary<string, string> Values);

    /// <summary>
    /// Reads <c>--tenant</c>, <c>--from</c> and <c>--to</c> (dates as <c>yyyy-MM-dd</c>), the
    /// <paramref name="flags"/> and the <paramref name="valued"/> options of a verb.
    /// </summary>
    internal static (Arguments? Parsed, string? Error) Read(
        IReadOnlyList<string> args, IReadOnlySet<string> flags, IReadOnlySet<string> valued)
    {
        var given = new HashSet<string>();
        var values = new Dictionary<string, string>();
        DateOnly? from = null, to = null;

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (flags.Contains(name))
            {
                given.Add(name);
                continue;
            }

            if (name is not ("--tenant" or "--from" or "--to") && !valued.Contains(name))
                return (null, $"Unknown argument '{name}'.");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return (null, $"{name} needs a value.");
            var value = args[++i];

            if (name is not ("--from" or "--to"))
            {
                values[name] = value;
                continue;
            }

            if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return (null, $"{name} needs a date as yyyy-MM-dd, not '{value}'.");
            if (name == "--from")
                from = date;
            else
                to = date;
        }

        if (!values.Remove("--tenant", out var tenant) || string.IsNullOrWhiteSpace(tenant))
            return (null, "--tenant is required.");
        if (from > to)
            return (null, "--from is after --to.");

        return (new Arguments(tenant, from, to, given, values), null);
    }
}
