using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Sends a notice once to each owner of a site whose connector is on and to which the notice applies.
/// </summary>
/// <remarks>
/// It runs every <see cref="CheckInterval"/>, so an owner who joins later, or a site the notice applies to later, is
/// told too.
/// </remarks>
public abstract class ConnectorOwnerNoticeJob(
    IServiceProvider serviceProvider,
    OwnerNotices notices,
    ActiveTenantSnapshot activeTenants,
    IConfiguration configuration,
    ILogger logger) : IScheduledJob
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    public abstract string Name { get; }

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    /// <summary>The name of the connector in the server's configuration.</summary>
    protected abstract string ConnectorName { get; }

    /// <summary>The id the connector's configuration is stored under.</summary>
    protected abstract string StoredConnectorId { get; }

    protected abstract OwnerNotice OwnerNotice { get; }

    /// <summary>Whether the notice applies to the tenant of <paramref name="services"/>, whose connector is on.</summary>
    protected virtual Task<bool> AppliesAsync(IServiceProvider services, CancellationToken ct) => Task.FromResult(true);

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var turnedOffHere = configuration.ConnectorEnabled(ConnectorName) == false;
        foreach (var tenant in turnedOffHere ? [] : await activeTenants.GetAsync(ct))
        {
            try
            {
                await NotifyOwnersAsync(tenant, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not check whether the notice {Notice} applies to tenant {TenantId}", OwnerNotice.Kind, tenant.Id);
            }
        }

        return JobOutcome.Resume(null, run.StartedAt + CheckInterval);
    }

    private async Task NotifyOwnersAsync(ActiveTenant tenant, CancellationToken ct)
    {
        await using var scope = TenantJobScope.Open(
            serviceProvider,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
            $"service:{Name}");
        var services = scope.ServiceProvider;

        var stored = await services.GetRequiredService<IConnectorConfigurationRepository>().FindAsync(StoredConnectorId, ct);
        if (stored is null || !ConnectorEnabledKey.IsEnabled(stored.ConfigurationJson) || !await AppliesAsync(services, ct))
            return;

        foreach (var owner in await services.GetRequiredService<ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(tenant.Id, ct))
        {
            try
            {
                await notices.ReconcileAsync(services, tenant.Id, owner, OwnerNotice, clear: false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not send the notice {Notice} to an owner of tenant {TenantId}", OwnerNotice.Kind, tenant.Id);
            }
        }
    }
}
