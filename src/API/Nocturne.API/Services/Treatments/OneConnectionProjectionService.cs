using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The projection the API reads treatments through: a page reads a dozen tables and what hangs off their rows, one query
/// after another, and runs them on one connection (<see cref="ScopeConnection"/>).
/// </summary>
/// <remarks>
/// A request's own scope may hold no connection, since its reader can still narrow, so the page is read in a scope opened
/// for the reader the request has now (<see cref="TenantReader"/>), by the projection of that scope. The reads of a single
/// treatment run in the request's scope as they are.
/// </remarks>
internal sealed class OneConnectionProjectionService(
    IServiceProvider scope,
    LegacyTreatmentRepositories repositories,
    ITreatmentFoodService treatmentFoodService,
    INocturneDbContextFactory contexts,
    ILogger<V4ToLegacyProjectionService> logger)
    : V4ToLegacyProjectionService(repositories, treatmentFoodService, contexts, logger)
{
    private const string AuditEndpoint = "service:treatment-page";

    /// <inheritdoc />
    public override Task<IEnumerable<Treatment>> GetProjectedTreatmentsAsync(
        LegacyTreatmentRange range, CancellationToken ct = default) =>
        ReadPageAsync(projection => projection.GetProjectedTreatmentsAsync(range, ct), ct);

    /// <inheritdoc />
    public override Task<IEnumerable<Treatment>> GetProjectedTreatmentsModifiedSinceAsync(
        long lastModifiedMills, int limit, CancellationToken ct = default) =>
        ReadPageAsync(projection => projection.GetProjectedTreatmentsModifiedSinceAsync(lastModifiedMills, limit, ct), ct);

    private async Task<IEnumerable<Treatment>> ReadPageAsync(
        Func<V4ToLegacyProjectionService, Task<IEnumerable<Treatment>>> read, CancellationToken ct)
    {
        await using var page = TenantJobScope.OpenFor(scope, TenantReader.Of(scope), AuditEndpoint);
        await using var held = await page.ServiceProvider.GetRequiredService<ScopeConnection>().HoldConnectionAsync(ct);
        return [.. await read(page.ServiceProvider.GetRequiredService<V4ToLegacyProjectionService>())];
    }
}
