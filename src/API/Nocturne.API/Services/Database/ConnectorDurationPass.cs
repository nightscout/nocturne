using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;

namespace Nocturne.API.Services.Database;

/// <summary>
/// Drops the uploaded duration (<see cref="StateSpanMetadataExtensions.UploadedDurationKey"/>) from every
/// treatment row the Nightscout connector stored, so it serves the duration of its span, whole, as an uploader's
/// never does: a connector copies another server's record and is not the uploader that sent it.
/// </summary>
/// <remarks>
/// The Nightscout connector is the one connector that publishes treatments to the decomposer, the only writer of
/// the key, and it stores them under <see cref="DataSources.NightscoutConnector"/>. A row it stored as an upstream
/// edit of another writer's record keeps that writer's source, and its duration.
/// <para>
/// Run on every start and <c>migrate</c>; a row without the key is not matched, so a later run writes nothing.
/// Each tenant's rows are written through a context pinned to it, which FORCE ROW LEVEL SECURITY requires.
/// </para>
/// </remarks>
internal static class ConnectorDurationPass
{
    /// <summary>What a run did, for its summary line.</summary>
    internal readonly record struct Summary(int TenantsChecked, int Rows, IReadOnlyList<Guid> FailedTenants);

    public static Task<Summary> RunAsync(IServiceProvider services, CancellationToken ct = default) =>
        RunAsync(
            services.GetRequiredService<ITenantRepository>(),
            services.GetRequiredService<INocturneDbContextFactory>(),
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ConnectorDurationPass)),
            ct);

    /// <remarks><paramref name="contexts"/> is a factory with no scope, whose contexts read as no reader.</remarks>
    internal static async Task<Summary> RunAsync(
        ITenantRepository tenantRepository, INocturneDbContextFactory contexts, ILogger logger, CancellationToken ct)
    {
        var tenants = await tenantRepository.ListIdsAsync(activeOnly: false, ct);

        var rows = 0;
        var failedTenants = new List<Guid>();
        foreach (var tenant in tenants)
        {
            try
            {
                rows += await RunForTenantAsync(contexts, tenant, ct);
            }
            catch (DbException ex)
            {
                failedTenants.Add(tenant);
                LogTenantFailed(logger, ex, tenant);
            }
            catch (RetryLimitExceededException ex)
            {
                failedTenants.Add(tenant);
                LogTenantFailed(logger, ex, tenant);
            }
        }

        logger.LogInformation(
            "Connector treatment durations: checked {Tenants} tenants, dropped the uploaded duration from {Rows} rows, failed on {TenantsFailed} tenants",
            tenants.Count, rows, failedTenants.Count);
        return new Summary(tenants.Count, rows, failedTenants);
    }

    /// <summary>Drops the key from <paramref name="tenant"/>'s rows, and returns how many it changed.</summary>
    internal static async Task<int> RunForTenantAsync(INocturneDbContextFactory contexts, Guid tenant, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenant, ct);
        return await db.Database.ExecuteSqlRawAsync(
            DropSql,
            [
                new NpgsqlParameter("source", DataSources.NightscoutConnector),
                new NpgsqlParameter("key", StateSpanMetadataExtensions.UploadedDurationKey),
            ],
            ct);
    }

    private static void LogTenantFailed(ILogger logger, Exception ex, Guid tenant) =>
        logger.LogError(ex,
            "Could not drop the uploaded duration from the connector treatments of tenant {TenantId}; they are rewritten on the next start or `migrate` run",
            tenant);

    private const string DropSql = """
        UPDATE temp_basals SET additional_properties = additional_properties - @key
        WHERE data_source = @source AND additional_properties ? @key;
        UPDATE state_spans SET metadata = metadata - @key
        WHERE source = @source AND metadata ? @key;
        UPDATE profile_activations SET additional_properties = additional_properties - @key
        WHERE data_source = @source AND additional_properties ? @key;
        """;
}
