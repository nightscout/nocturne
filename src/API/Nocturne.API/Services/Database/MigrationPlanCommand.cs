using System.Text.Json;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.API.Services.Database;

/// <summary>
/// <c>migration-plan</c>, the operator's verb on the API binary for
/// <see cref="DatabaseInitializationExtensions.ReadMigrationPlanAsync"/>: it prints, as JSON, the
/// migrations the database lacks and whether applying them while the previous version serves is
/// safe. It applies nothing, and runs in place of the server.
/// </summary>
/// <remarks>
/// The JSON is the only thing on standard output: <see cref="TakeStandardOutput"/> sends everything
/// else the process writes there, its logs included, to standard error.
/// </remarks>
internal static class MigrationPlanCommand
{
    public const string Verb = "migration-plan";

    /// <summary>Nothing is pending, or every pending migration is declared safe.</summary>
    public const int OverlapSafe = 0;

    /// <summary>The plan could not be read; standard error says why. Nothing is printed.</summary>
    public const int Failed = 1;

    /// <summary>A pending migration is declared unsafe or not declared: stop the previous version first.</summary>
    public const int NotOverlapSafe = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static bool IsInvoked(IReadOnlyList<string> args) => args.Count > 0 && args[0] == Verb;

    /// <summary>
    /// Points <see cref="Console.Out"/> at standard error and returns the writer it had, for the
    /// plan. Called before the host is built, so no log reaches standard output.
    /// </summary>
    public static TextWriter TakeStandardOutput()
    {
        var output = Console.Out;
        Console.SetOut(Console.Error);
        return output;
    }

    /// <returns>The process's exit code.</returns>
    public static async Task<int> RunAsync(
        IServiceProvider services,
        string? migratorConnectionString,
        IReadOnlyList<string> args,
        TextWriter output,
        CancellationToken ct)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MigrationPlanCommand));
        if (args.Count > 1)
        {
            logger.LogError("{Verb} takes no arguments; '{Argument}' is not one.", Verb, args[1]);
            return Failed;
        }

        if (string.IsNullOrWhiteSpace(migratorConnectionString))
        {
            logger.LogError(
                "ConnectionStrings:{Name} is required. See docs/postgres/bootstrap-roles.sql.",
                $"{ServiceNames.PostgreSql}-migrator");
            return Failed;
        }

        MigrationPlan plan;
        try
        {
            plan = await DatabaseInitializationExtensions.ReadMigrationPlanAsync(
                migratorConnectionString, logger, services.GetRequiredService<TenantConnectionInterceptor>(), ct);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError("{Message}", ex.Message);
            return Failed;
        }

        await Write(plan, output);
        return plan.OverlapSafe ? OverlapSafe : NotOverlapSafe;
    }

    internal static async Task Write(MigrationPlan plan, TextWriter output)
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(
            new { plan.OverlapSafe, plan.LastApplied, plan.Pending }, Json));
        await output.FlushAsync();
    }
}
