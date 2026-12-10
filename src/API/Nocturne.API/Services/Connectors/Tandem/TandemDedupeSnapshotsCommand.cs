using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors.Tandem;

/// <summary>
/// <c>tandem-dedupe-snapshots</c>, the operator's verb on the API binary for <see cref="TandemSnapshotDedupe"/>.
/// A dry run unless <c>--apply</c> is given. Its exit codes are <see cref="TandemRedateCommand"/>'s.
/// </summary>
/// <remarks>
/// An apply holds the tenant's Tandem sync lease while it deletes, as <c>tandem-redate</c> does, so no sync
/// stores a status while its copies are read and deleted. It never signs in to Tandem.
/// </remarks>
internal static class TandemDedupeSnapshotsCommand
{
    public const string Verb = "tandem-dedupe-snapshots";

    public const string Usage =
        "Usage: tandem-dedupe-snapshots --tenant <slug> [--dry-run | --apply] [--from yyyy-MM-dd] [--to yyyy-MM-dd]";

    private const string Actor = "service:tandem-dedupe-snapshots";

    /// <summary>The tenant, the stored dates and whether to delete.</summary>
    internal sealed record Arguments(string Tenant, DateOnly? From, DateOnly? To, bool Apply);

    /// <summary>The arguments after the verb, or why they do not make a run.</summary>
    internal static (Arguments? Parsed, string? Error) Parse(IReadOnlyList<string> args)
    {
        var (read, error) = TandemCommands.Read(args, new HashSet<string> { "--dry-run", "--apply" }, new HashSet<string>());
        if (read is null)
            return (null, error);

        var apply = read.Flags.Contains("--apply");
        if (apply && read.Flags.Contains("--dry-run"))
            return (null, "Give at most one of --dry-run and --apply.");

        return (new Arguments(read.Tenant, read.From, read.To, apply), null);
    }

    /// <returns>The process's exit code.</returns>
    public static async Task<int> RunAsync(
        IServiceProvider services, IReadOnlyList<string> args, TextWriter output, CancellationToken ct)
    {
        var (parsed, error) = Parse([.. args.Skip(1)]);
        if (parsed is null)
        {
            output.WriteLine(error);
            output.WriteLine(Usage);
            return TandemRedateCommand.UsageError;
        }

        if (await services.GetRequiredService<ITenantRepository>().FindBySlugAsync(parsed.Tenant, ct) is not { } tenant)
        {
            output.WriteLine($"No tenant has the slug '{parsed.Tenant}'.");
            return TandemRedateCommand.Unresolved;
        }

        JobRowHold? hold = null;
        if (parsed.Apply)
        {
            var (held, busy) = await TandemRedateCommand.HoldSyncAsync(
                services.GetRequiredService<IJobLedger>(), tenant.Id, Actor, services.GetRequiredService<TimeProvider>(), output, ct);
            if (busy)
            {
                output.WriteLine($"The Tandem sync of '{parsed.Tenant}' held its lease for {TandemRedateCommand.LeaseWait.TotalMinutes:0} minutes. Nothing was deleted.");
                return TandemRedateCommand.SyncHeld;
            }
            hold = held;
        }

        await using (hold)
        {
            await using var scope = TenantJobScope.Open(services, tenant.ToContext(), Actor);
            var report = await scope.ServiceProvider.GetRequiredService<TandemSnapshotDedupe>()
                .RunAsync(parsed.From, parsed.To, parsed.Apply, hold?.Lost ?? CancellationToken.None, ct);
            Write(report, parsed, output);
            if (!report.Stopped)
                return TandemRedateCommand.Succeeded;

            output.WriteLine("The Tandem sync lease could not be renewed, so the apply stopped before its next delete.");
            return TandemRedateCommand.LeaseLost;
        }
    }

    internal static void Write(TandemSnapshotDedupeReport report, Arguments arguments, TextWriter output)
    {
        string Count(int value) => TandemRedateCommand.Count(value);

        output.WriteLine($"Tandem pump snapshot copies of tenant '{arguments.Tenant}': {(report.Applied ? "APPLIED" : "DRY RUN, nothing deleted")}");
        output.WriteLine(
            $"Stored dates: {(arguments.From is { } from ? TandemRedateCommand.Day(from) : "first")} to "
            + $"{(arguments.To is { } to ? TandemRedateCommand.Day(to) : "last")}");
        output.WriteLine($"Pump snapshots read: {Count(report.Read)} ({Count(report.Keyed)} with a legacy id)");
        output.WriteLine($"Statuses: {Count(report.Statuses)}");
        output.WriteLine($"  kept as their row with a legacy id: {Count(report.KeptKeyed)}");
        output.WriteLine($"  kept as their earliest stored row: {Count(report.KeptEarliest)}");
        output.WriteLine($"Copies without a legacy id: {Count(report.Copies)}");
        output.WriteLine($"  of a status with a row that has a legacy id: {Count(report.CopiesOfKeyed)}");
        output.WriteLine($"  of an earlier stored row of their status: {Count(report.CopiesOfEarliest)}");
        output.WriteLine(
            $"Times holding snapshots whose values differ (none deleted for another): {Count(report.Differing.Count)}");
        foreach (var time in report.Differing)
            output.WriteLine($"  {TandemRedateCommand.Instant(time.Timestamp)}: {Count(time.Rows)} rows, {Count(time.Values)} sets of values");
        if (report.Applied)
            output.WriteLine($"Deleted: {Count(report.Deleted)}");
    }
}
