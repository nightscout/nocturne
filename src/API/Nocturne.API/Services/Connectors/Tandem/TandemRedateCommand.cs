using System.Data.Common;
using System.Globalization;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors.Tandem;

/// <summary>
/// <c>tandem-redate</c>, the operator's verb on the API binary for <see cref="TandemRedate"/>. It runs
/// in place of the server: no migrations, no hosted services, no requests served.
/// </summary>
/// <remarks>
/// An apply holds the tenant's Tandem sync lease while it writes, so the sync neither reads rows
/// halfway re-dated nor writes over them. Once the lease cannot be renewed the apply writes nothing more.
/// </remarks>
internal static class TandemRedateCommand
{
    public const string Verb = "tandem-redate";

    public const int Succeeded = 0;
    public const int UsageError = 1;
    public const int SyncHeld = 2;
    public const int Unresolved = 3;
    public const int LeaseLost = 4;

    public const string Usage =
        "Usage: tandem-redate --tenant <slug> (--dry-run | --apply) [--rezone] [--pump <serial>] [--from yyyy-MM-dd] [--to yyyy-MM-dd]";

    private const string Actor = "service:tandem-redate";

    private static readonly TimeSpan LeaseLength = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LeaseRenewal = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LeaseWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LeasePoll = TimeSpan.FromSeconds(15);

    public static bool IsInvoked(IReadOnlyList<string> args) => args.Count > 0 && args[0] == Verb;

    /// <summary>Keeps the host's information logs out of the report the command prints.</summary>
    public static void QuietLogging(IServiceCollection services) =>
        services.PostConfigure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.Warning;
        });

    /// <summary>The tenant and what to do for it.</summary>
    internal sealed record Arguments(string Tenant, TandemRedateOptions Options);

    /// <summary>The arguments after the verb, or why they do not make a run.</summary>
    internal static (Arguments? Parsed, string? Error) Parse(IReadOnlyList<string> args)
    {
        string? tenant = null, pump = null;
        DateOnly? from = null, to = null;
        bool dryRun = false, apply = false, rezone = false;

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            switch (name)
            {
                case "--dry-run":
                    dryRun = true;
                    continue;
                case "--apply":
                    apply = true;
                    continue;
                case "--rezone":
                    rezone = true;
                    continue;
                case "--tenant" or "--pump" or "--from" or "--to":
                    break;
                default:
                    return (null, $"Unknown argument '{name}'.");
            }

            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return (null, $"{name} needs a value.");
            var value = args[++i];

            switch (name)
            {
                case "--tenant":
                    tenant = value;
                    break;
                case "--pump":
                    pump = value;
                    break;
                default:
                    if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        return (null, $"{name} needs a date as yyyy-MM-dd, not '{value}'.");
                    if (name == "--from")
                        from = date;
                    else
                        to = date;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(tenant))
            return (null, "--tenant is required.");
        if (dryRun == apply)
            return (null, "Give exactly one of --dry-run and --apply.");
        if (from > to)
            return (null, "--from is after --to.");

        return (new Arguments(tenant, new TandemRedateOptions(pump, from, to, apply, rezone)), null);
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
            return UsageError;
        }

        if (await services.GetRequiredService<ITenantRepository>().FindBySlugAsync(parsed.Tenant, ct) is not { } tenant)
        {
            output.WriteLine($"No tenant has the slug '{parsed.Tenant}'.");
            return Unresolved;
        }

        var time = services.GetRequiredService<TimeProvider>();
        var ledger = services.GetRequiredService<IJobLedger>();
        JobLease? lease = null;
        if (parsed.Options.Apply)
        {
            var (held, busy) = await HoldSyncAsync(ledger, tenant.Id, time, output, ct);
            if (busy)
            {
                output.WriteLine($"The Tandem sync of '{parsed.Tenant}' held its lease for {LeaseWait.TotalMinutes:0} minutes. Nothing was written.");
                return SyncHeld;
            }
            lease = held;
        }

        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var leaseLost = new CancellationTokenSource();
        var renewing = lease is null
            ? Task.CompletedTask
            : RenewAsync(ledger, lease, time, output, leaseLost, renewal.Token);
        try
        {
            await using var scope = TenantJobScope.Open(services, tenant.ToContext(), Actor);
            var outcome = await scope.ServiceProvider.GetRequiredService<TandemRedate>()
                .RunAsync(parsed.Options, window => output.WriteLine(
                    $"Read pump dates {Day(window.From)} to {Day(window.To)}: {Count(window.Events)} events"), leaseLost.Token, ct);
            if (outcome.Report is { } report)
                Write(report, parsed.Tenant, output);
            if (outcome.Problem is { } problem)
            {
                output.WriteLine(problem);
                return outcome.Refused ? UsageError : Unresolved;
            }

            if (outcome.Report!.Stopped)
            {
                output.WriteLine("The Tandem sync lease could not be renewed, so the apply stopped before its next write.");
                return LeaseLost;
            }

            return Succeeded;
        }
        finally
        {
            await renewal.CancelAsync();
            await renewing;
            if (lease is not null)
                await ledger.ReleaseAsync(lease, CancellationToken.None);
        }
    }

    /// <summary>
    /// The tenant's Tandem sync lease, waited for while a sync holds it. No lease and not busy when
    /// the tenant has no Tandem sync row: then no sync runs to keep off.
    /// </summary>
    private static async Task<(JobLease? Lease, bool Busy)> HoldSyncAsync(
        IJobLedger ledger, Guid tenantId, TimeProvider time, TextWriter output, CancellationToken ct)
    {
        var job = ConnectorBackgroundService<TandemConnectorConfiguration>.AuditEndpoint;
        var giveUpAt = time.GetUtcNow() + LeaseWait;
        while (true)
        {
            if (await ledger.TryHoldAsync(Actor, job, tenantId, time.GetUtcNow() + LeaseLength, ct) is { } lease)
                return (lease, false);
            if (await ledger.FindAsync(job, tenantId, ct) is null)
                return (null, false);
            if (time.GetUtcNow() >= giveUpAt)
                return (null, true);

            output.WriteLine("A Tandem sync is running for this tenant. Waiting for it to finish.");
            await Task.Delay(LeasePoll, time, ct);
        }
    }

    /// <summary>Renews <paramref name="lease"/> until <paramref name="ct"/>, cancelling <paramref name="lost"/> when a renewal fails.</summary>
    internal static async Task RenewAsync(
        IJobLedger ledger, JobLease lease, TimeProvider time, TextWriter output, CancellationTokenSource lost,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(LeaseRenewal, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                if (!await ledger.ExtendLeaseAsync(lease, time.GetUtcNow() + LeaseLength, ct))
                {
                    output.WriteLine("The Tandem sync lease was lost.");
                    await lost.CancelAsync();
                    return;
                }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (DbException ex)
        {
            await LoseAsync(ex.Message);
        }
        catch (TimeoutException ex)
        {
            await LoseAsync(ex.Message);
        }

        async Task LoseAsync(string reason)
        {
            output.WriteLine($"The Tandem sync lease could not be renewed: {reason}");
            await lost.CancelAsync();
        }
    }

    internal static void Write(TandemRedateReport report, string tenant, TextWriter output)
    {
        var mode = report.Applied ? "APPLIED" : "DRY RUN, nothing written";
        output.WriteLine($"Tandem re-date of tenant '{tenant}': {mode}{(report.Rezone ? ", zone moves included" : "")}");
        output.WriteLine($"Pump: serial {report.PumpSerial ?? "unknown"}, assignment {report.AssignmentId}");
        output.WriteLine($"Zone: {report.Zone}");
        foreach (var (from, to) in report.PumpDates)
            output.WriteLine($"Pump dates read: {Day(from)} to {Day(to)}");

        output.WriteLine($"Clock changes: {report.ClockChanges.Count}");
        foreach (var change in report.ClockChanges)
            output.WriteLine(
                $"  group {change.SequenceGroup} seq {change.SequenceNumber} {change.Name} at pump {Instant(change.PumpTime)}: "
                + $"{Set(change)}, shift {(change.Shift is { } shift ? Shift(shift) : "unreadable")}");
        foreach (var change in report.Unlisted)
            output.WriteLine(
                $"Warning: the clock change at seq {change.SequenceNumber}, pump {Instant(change.PumpTime)}, is in the events "
                + "but not in the pump's clock changes, so the clock is not read across it.");
        foreach (var change in report.AfterNewest)
            output.WriteLine(
                $"Warning: the clock change at seq {change.SequenceNumber}, pump {Instant(change.PumpTime)}, comes after the "
                + "newest event read, so the events before it are read as if it had not been made. An apply is refused.");

        output.WriteLine($"Clock stretches: {report.Stretches.Count}");
        foreach (var stretch in report.Stretches)
            output.WriteLine(
                $"  group {stretch.SequenceGroup} seq {stretch.First}..{stretch.Last}: {Count(stretch.Events)} events, "
                + $"pump {Instant(stretch.PumpFrom)} to {Instant(stretch.PumpTo)}, "
                + $"UTC {Instant(stretch.UtcFrom)} to {Instant(stretch.UtcTo)}, "
                + (stretch switch
                {
                    { Ahead: { } first, AheadAtLast: { } last } when first != last =>
                        $"pump clock ahead of the zone by {Ahead(first)} at its first event, {Ahead(last)} at its last "
                        + "(the zone changed its offset within it)",
                    { Ahead: { } ahead } => $"pump clock ahead of the zone by {Ahead(ahead)}",
                    _ => "read in the zone",
                }));

        output.WriteLine(
            $"Events read: {report.Readings.Values.Sum()} ("
            + string.Join(", ", report.Readings.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value}"))
            + ")");
        output.WriteLine($"CGM readings timed by the pump, their sensor time being ahead: {report.EgvRejected}");
        output.WriteLine();

        string[] header =
        [
            "table", "mapped", "stored", "clock", "zone", "restorable", "zone-restorable", "user-deleted", "unattributed",
            "not-stored",
            "unmatched", "ahead-before", "ahead-after", "written", "skipped",
        ];
        output.WriteLine(Row(header));
        foreach (var table in report.Tables)
            output.WriteLine(Row([
                table.Table,
                Count(table.Mapped), Count(table.Stored), Count(table.Clock.Count), Count(table.Zone.Count),
                Count(table.Restorable), Count(table.RestorableZone), Count(table.UserDeleted), Count(table.Unattributed), Count(table.NotStored),
                Optional(table.Unmatched), Optional(table.AheadBefore), Optional(table.AheadAfter),
                Count(table.Written), Count(table.Skipped),
            ]));

        output.WriteLine();
        output.WriteLine("Changed rows (UTC, stored -> re-dated):");
        foreach (var table in report.Tables)
            foreach (var (kind, moves) in new[] { ("clock", table.Clock), ("zone", table.Zone) })
                if (moves is { First: { } first, Last: { } last })
                    output.WriteLine($"  {table.Table,-20} {kind,-6} first {Move(first)}; last {Move(last)}");

        if (report.Applied)
            output.WriteLine($"Restored from a system deletion: {report.Restored} (left deleted, key held: {report.RestoreConflicts})");
        if (report.ZoneSkipped > 0 || report.ZoneLeftDeleted > 0)
            output.WriteLine(
                $"Zone moves not written: {Count(report.ZoneSkipped)}; rows left deleted that --rezone restores: {Count(report.ZoneLeftDeleted)}.");
    }

    private static string Row(IReadOnlyList<string> cells) =>
        $"{cells[0],-20}" + string.Concat(cells.Skip(1).Select(cell => $"{cell,16}"));

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Optional(int? value) => value is { } count ? Count(count) : "-";

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Shift(TimeSpan shift) =>
        (shift < TimeSpan.Zero ? "" : "+") + shift.ToString("c", CultureInfo.InvariantCulture);

    /// <summary>A clock offset as whole days and the rest, so a date set wrong reads as its days.</summary>
    private static string Ahead(TimeSpan ahead)
    {
        var days = Math.Round(ahead.TotalDays);
        var rest = ahead - TimeSpan.FromDays(days);
        return days == 0 ? Shift(rest) : $"{days:+0;-0}d {Shift(rest)}";
    }

    private static string Set(TandemClockChange change) => (change.DatePrior, change.DateAfter, change.TimePrior, change.TimeAfter) switch
    {
        ({ } from, { } to, _, _) => $"date {Day(from)} -> {Day(to)}",
        (_, _, { } from, { } to) => $"time {Time(from)} -> {Time(to)}",
        _ => "set unreadable",
    };

    private static string Time(TimeOnly time) => time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string Move(TandemRedateMove move) =>
        $"{Instant(move.Stored)} -> {Instant(move.Redated)}";

    private static string Instant(DateTime at) => at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
