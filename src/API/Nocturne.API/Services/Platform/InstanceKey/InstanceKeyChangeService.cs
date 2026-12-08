using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Platform.InstanceKey;

/// <summary>
/// Tells the people who can re-enter them which stored secrets stopped decrypting when the
/// instance started with a different key, and clears the notices once they have.
/// </summary>
/// <remarks>
/// While <see cref="InstanceKeyCheck"/> reports an outstanding key change, each tenant owner is told
/// once about the connectors and alert channels of their tenant that no longer decrypt, and each
/// platform admin once about the platform settings, through <see cref="OwnerNotices"/> under the
/// change's generation. A notice for a newer generation supersedes the owner's older ones. The scan
/// repeats every <see cref="RescanInterval"/>, and a failed scan is tried again then: a tenant with
/// nothing left has its notices archived, and when nothing is left anywhere the change is cleared
/// and the scans stop. Nothing is re-encrypted here; the old key is gone, so only a person
/// re-entering a secret can repair it.
/// </remarks>
public class InstanceKeyChangeService(
    IServiceProvider serviceProvider,
    InstanceKeyCheck keyCheck,
    OwnerNotices notices,
    ActiveTenantSnapshot activeTenants,
    TimeProvider timeProvider,
    ILogger<InstanceKeyChangeService> logger) : BackgroundService
{
    internal const string AuditEndpoint = "service:instance-key-change";

    public const string Source = "instance-key";

    public const string TenantKind = "instance_key";

    public const string PlatformKind = "instance_key_platform";

    public const string OpenConnectorsActionId = "open_connectors";

    public const string OpenAlertsActionId = "open_alerts";

    public const string OpenPlatformSettingsActionId = "open_platform_settings";

    internal static readonly TimeSpan RescanInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!await PassAsync(stoppingToken))
                await Task.Delay(RescanInterval, timeProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One scan. True when there is nothing more to do.</summary>
    internal async Task<bool> PassAsync(CancellationToken cancellationToken)
    {
        try
        {
            var finding = await keyCheck.FindChangeAsync(cancellationToken);
            if (finding.State == InstanceKeyState.Superseded)
            {
                logger.LogError(
                    "The instance runs on two instance keys: another replica replaced this one's key. Give every replica the same INSTANCE_KEY");
                return false;
            }

            if (finding.Change is not { } generation)
                return true;

            logger.LogWarning(
                "Some stored secrets were encrypted with an earlier instance key; telling owners what to re-enter");

            if (!await ReconcileAsync(generation, cancellationToken))
                return false;

            await keyCheck.ClearAsync(generation, cancellationToken);
            logger.LogInformation("Every stored secret decrypts under the instance key");
            return true;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            logger.LogError(ex, "Error checking the stored secrets against the instance key");
            return false;
        }
    }

    /// <summary>
    /// Sends the notices not yet sent for <paramref name="generation"/> and archives those with
    /// nothing left to re-enter. True when no tenant and no platform setting has a secret left that
    /// does not decrypt.
    /// </summary>
    internal async Task<bool> ReconcileAsync(Guid generation, CancellationToken cancellationToken)
    {
        var clear = true;
        foreach (var tenant in await activeTenants.GetAsync(cancellationToken))
        {
            try
            {
                clear &= await ReconcileTenantAsync(tenant, generation, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                clear = false;
                logger.LogError(ex, "Could not check the secrets of tenant {TenantId} against the instance key", tenant.Id);
            }
        }

        try
        {
            clear &= await ReconcilePlatformAsync(generation, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            clear = false;
            logger.LogError(ex, "Could not check the platform settings against the instance key");
        }

        return clear;
    }

    private async Task<bool> ReconcileTenantAsync(ActiveTenant tenant, Guid generation, CancellationToken cancellationToken)
    {
        await using var scope = TenantJobScope.Open(
            serviceProvider,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
            AuditEndpoint);

        var found = await scope.ServiceProvider.GetRequiredService<UndecryptableSecretScanner>()
            .ScanTenantAsync(cancellationToken);
        var owners = await scope.ServiceProvider.GetRequiredService<ITenantOwnerResolver>()
            .GetOwnerSubjectIdsAsync(tenant.Id, cancellationToken);

        var actions = new List<NotificationActionDto>();
        if (found.Connectors.Count > 0)
            actions.Add(Action(OpenConnectorsActionId, NotificationLabel.OpenConnectors));
        if (found.AlertChannels.Count > 0)
            actions.Add(Action(OpenAlertsActionId, NotificationLabel.OpenAlerts));

        var metadata = new Dictionary<string, object>
        {
            ["Connectors"] = found.Connectors.Select(c => c.DisplayName).ToList(),
            ["AlertChannels"] = found.AlertChannels,
        };

        var notice = new OwnerNotice(
            Source, TenantKind, InAppNotificationType.SystemInstanceKeyChanged, generation.ToString(),
            NotificationLabel.InstanceKeyChanged,
            found.AlertChannels.Count > 0 ? NotificationUrgency.Urgent : NotificationUrgency.Warn)
        {
            Actions = actions,
            Metadata = metadata,
        };

        foreach (var owner in owners)
            await notices.ReconcileAsync(scope.ServiceProvider, tenant.Id, owner, notice, found.IsEmpty, cancellationToken);

        return found.IsEmpty;
    }

    private async Task<bool> ReconcilePlatformAsync(Guid generation, CancellationToken cancellationToken)
    {
        IReadOnlyList<UndecryptablePlatformSetting> found;
        await using (var scanScope = TenantJobScope.Open(serviceProvider, null, AuditEndpoint))
            found = await scanScope.ServiceProvider.GetRequiredService<UndecryptableSecretScanner>()
                .ScanPlatformAsync(cancellationToken);
        var metadata = new Dictionary<string, object>
        {
            ["PlatformSettings"] = found.Select(s => s.Category).ToList(),
        };
        // Bot and email credentials deliver alerts for every tenant.
        var urgency = found.Any(s => s.Enabled) ? NotificationUrgency.Urgent : NotificationUrgency.Warn;

        await notices.ReconcilePlatformAdminsAsync(
            new OwnerNotice(
                Source, PlatformKind, InAppNotificationType.SystemInstanceKeyChangedPlatform, generation.ToString(),
                NotificationLabel.InstanceKeyChangedPlatform, urgency)
            {
                Metadata = metadata,
            },
            found.Count == 0, AuditEndpoint, cancellationToken);

        return found.Count == 0;
    }

    private static NotificationActionDto Action(string actionId, NotificationLabel label) => new()
    {
        ActionId = actionId,
        Label = label.ToWireString(),
        Icon = "key-round",
        Variant = "default",
    };
}
