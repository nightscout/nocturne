using System.Data.Common;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Database;

/// <summary>
/// <c>migrate</c>, the operator's verb on the API binary for <see cref="DatabaseStartup.ApplyAsync"/>:
/// it brings the database up to this build, checks the result as a start would, and exits. It runs
/// in place of the server: no hosted services, no requests served.
/// </summary>
/// <remarks>
/// It is the step an update runs before it starts instances that have
/// <c>PostgreSql:StartupMigrations=Verify</c>. Instances of the previous version may keep serving
/// while it runs. It exits <see cref="Succeeded"/> only when every part finished, for every tenant;
/// a part that did not is tried again by the next run, or by the next start.
/// </remarks>
internal static class MigrateCommand
{
    public const string Verb = "migrate";

    public const int Succeeded = 0;
    public const int Failed = 1;

    public static bool IsInvoked(IReadOnlyList<string> args) => args.Count > 0 && args[0] == Verb;

    /// <returns>The process's exit code.</returns>
    public static async Task<int> RunAsync(
        IServiceProvider services,
        string appConnectionString,
        string? migratorConnectionString,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MigrateCommand));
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

        try
        {
            DatabaseInitializationExtensions.ValidateRoleSeparation(appConnectionString, migratorConnectionString);
            services.GetRequiredService<AlertEngineNativeLibrary>();
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError("{Message}", ex.Message);
            return Failed;
        }

        return await ExecuteAsync(DatabaseStartup.Production(services, migratorConnectionString), logger, ct);
    }

    /// <returns>The process's exit code.</returns>
    internal static async Task<int> ExecuteAsync(DatabaseSteps steps, ILogger logger, CancellationToken ct)
    {
        IReadOnlyList<string> unfinished;
        try
        {
            unfinished = await DatabaseStartup.ApplyAsync(steps, logger, ct);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError("{Message}", ex.Message);
            return Failed;
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "The database refused or dropped a step: {Message}", ex.Message);
            return Failed;
        }
        catch (TimeoutException ex)
        {
            logger.LogError(ex, "A step timed out: {Message}", ex.Message);
            return Failed;
        }

        if (unfinished.Count > 0)
        {
            logger.LogError(
                "The migrations are applied, but these did not finish: {Unfinished}. The errors above give the cause. Run `migrate` again.",
                string.Join("; ", unfinished));
            return Failed;
        }

        logger.LogInformation("The database is up to date with this build.");
        return Succeeded;
    }
}
