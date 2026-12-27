using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Tells each owner of a site whose mylife connector is on, once, that mylife Cloud ends, so they can
/// copy the history it holds before then.
/// </summary>
/// <remarks>
/// It runs every <see cref="CheckInterval"/>, so an owner who joins later, or a site that turns the
/// connector on later, is told too.
/// </remarks>
public class MyLifeEndingNoticeJob(
    IServiceProvider serviceProvider,
    OwnerNotices notices,
    ActiveTenantSnapshot activeTenants,
    IConfiguration configuration,
    ILogger<MyLifeEndingNoticeJob> logger) : IScheduledJob
{
    internal const string JobName = "mylife-ending-notice";

    internal const string AuditEndpoint = "service:mylife-ending-notice";

    public const string Source = "mylife-ending";

    internal const string ConnectorId = "mylife";

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    internal static readonly OwnerNotice Notice = new(
        Source, "mylife_cloud_ending", InAppNotificationType.ConnectorSourceEnding, ConnectorId,
        NotificationLabel.MyLifeCloudEnding, NotificationUrgency.Warn)
    {
        Subtitle = NotificationLabel.MyLifeCloudEndingSubtitle,
        Actions =
        [
            new NotificationActionDto
            {
                ActionId = NotificationActionId.OpenConnectors.ToWireString(),
                Label = NotificationLabel.OpenConnector.ToWireString(),
                Icon = "link",
                Variant = "default"
            }
        ],
        Metadata = new() { [NotificationDestinations.ConnectorIdKey] = ConnectorId },
    };

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var turnedOffHere = configuration.ConnectorEnabled("MyLife") == false;
        foreach (var tenant in turnedOffHere ? [] : await activeTenants.GetAsync(ct))
        {
            try
            {
                await NotifyOwnersAsync(tenant, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not check whether tenant {TenantId} uses mylife", tenant.Id);
            }
        }

        return JobOutcome.Resume(null, run.StartedAt + CheckInterval);
    }

    private async Task NotifyOwnersAsync(ActiveTenant tenant, CancellationToken ct)
    {
        await using var scope = TenantJobScope.Open(
            serviceProvider,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
            AuditEndpoint);
        var services = scope.ServiceProvider;

        var stored = await services.GetRequiredService<IConnectorConfigurationRepository>().FindAsync(ConnectorId, ct);
        if (stored is null || !ConnectorEnabledKey.IsEnabled(stored.ConfigurationJson))
            return;

        foreach (var owner in await services.GetRequiredService<ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(tenant.Id, ct))
        {
            try
            {
                await notices.ReconcileAsync(services, tenant.Id, owner, Notice, clear: false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not tell an owner of tenant {TenantId} that mylife Cloud ends", tenant.Id);
            }
        }
    }
}
