using System.Globalization;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Platform.Releases;

/// <summary>
/// Tells each tenant owner about releases: once when a newer release is published, with when
/// Watchtower will install it, and once when a release first runs here, with its notes.
/// </summary>
/// <remarks>
/// Each notice is sent through <see cref="OwnerNotices"/>, so every owner gets it once. Each check
/// offers the current notices to every active tenant, so a tenant created later gets them on its first
/// check. An owner with no release notice recorded has run no earlier release here (a new tenant, or an
/// owner who joined on this release), so the installed notice is recorded for them without being sent:
/// telling them the site is now on a version it was always on would read as an upgrade they never had.
/// A newer notice archives the owner's older ones as <see cref="NotificationArchiveReason.Superseded"/>.
/// It is one platform job that fans out over the tenants itself because the release status it offers
/// them is one HTTP call shared by all of them.
/// With <see cref="ReleaseCheckOptions.Enabled"/> off a run checks nothing and still comes due
/// again, so its row is never overdue and turning the check back on needs no new row.
/// </remarks>
public class ReleaseNoticeJob(
    IServiceProvider serviceProvider,
    ReleaseStatusService releaseStatus,
    IOwnerNoticeLedger ledger,
    OwnerNotices ownerNotices,
    ActiveTenantSnapshot activeTenants,
    IOptions<ReleaseCheckOptions> options,
    ILogger<ReleaseNoticeJob> logger) : IScheduledJob
{
    internal const string JobName = "release-notices";

    internal const string AuditEndpoint = "service:release-notices";

    public const string Source = "release-check";

    public const string AvailableKind = "available";

    public const string InstalledKind = "installed";

    private static readonly string[] ReleaseKinds = [InstalledKind, AvailableKind];

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (options.Value.Enabled)
            await CheckAsync(ct);
        return JobOutcome.Resume(null, run.StartedAt + options.Value.CheckInterval);
    }

    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        var status = await releaseStatus.GetStatusAsync(cancellationToken);
        if (!status.IsReleaseBuild)
            return;

        var notices = new List<(string Kind, InAppNotificationType Type, string Version)>();
        if (status.Current is { } current)
            notices.Add((InstalledKind, InAppNotificationType.SystemReleaseInstalled, current.Version));
        if (status.Latest is { } latest)
            notices.Add((AvailableKind, InAppNotificationType.SystemUpdateAvailable, latest.Version));
        if (notices.Count == 0)
            return;

        foreach (var tenant in await activeTenants.GetAsync(cancellationToken))
        {
            try
            {
                await NotifyOwnersAsync(tenant, notices, status.AutoUpdate, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not send release notices to tenant {TenantId}", tenant.Id);
            }
        }
    }

    private async Task NotifyOwnersAsync(
        ActiveTenant tenant,
        IReadOnlyList<(string Kind, InAppNotificationType Type, string Version)> notices,
        AutoUpdateStatusDto autoUpdate,
        CancellationToken cancellationToken)
    {
        await using var scope = TenantJobScope.Open(
            serviceProvider,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
            AuditEndpoint);

        var owners = await scope.ServiceProvider.GetRequiredService<ITenantOwnerResolver>()
            .GetOwnerSubjectIdsAsync(tenant.Id, cancellationToken);

        foreach (var owner in owners)
        {
            if (!Guid.TryParse(owner, out var subjectId))
                continue;

            var arrivedOnThisRelease = !await ledger.HasAnyAsync(ReleaseKinds, tenant.Id, subjectId, cancellationToken);

            foreach (var (kind, type, version) in notices)
            {
                var notice = new OwnerNotice(
                    Source,
                    kind,
                    type,
                    version,
                    type == InAppNotificationType.SystemUpdateAvailable
                        ? NotificationLabel.UpdateAvailable
                        : NotificationLabel.ReleaseInstalled,
                    NotificationUrgency.Info)
                {
                    Metadata = MetadataOf(type, version, autoUpdate),
                    Supersedes = n => Supersedes(type, version, n.Type, n.SourceId),
                    RecordOnly = kind == InstalledKind && arrivedOnThisRelease,
                };
                await ownerNotices.ReconcileAsync(scope.ServiceProvider, tenant.Id, owner, notice, clear: false, cancellationToken);
            }
        }
    }

    private static Dictionary<string, object> MetadataOf(
        InAppNotificationType type, string version, AutoUpdateStatusDto autoUpdate)
    {
        var metadata = new Dictionary<string, object> { ["Version"] = version };
        if (type == InAppNotificationType.SystemUpdateAvailable)
        {
            metadata["AutoUpdateMode"] = autoUpdate.Mode.ToString();
            if (autoUpdate.NextCheckAt is { } next)
                metadata["NextCheckAt"] = next.ToString("O", CultureInfo.InvariantCulture);
            if (autoUpdate.CheckIntervalSeconds is { } interval)
                metadata["CheckIntervalSeconds"] = interval;
        }

        return metadata;
    }

    /// <summary>
    /// An available notice supersedes older available notices. An installed notice supersedes older
    /// installed notices and the available notices for versions it has reached, but not one for a
    /// newer release, which still applies.
    /// </summary>
    internal static bool Supersedes(InAppNotificationType type, string version, string olderType, string? olderVersion)
    {
        var updateAvailable = InAppNotificationType.SystemUpdateAvailable.ToWireString();
        if (type == InAppNotificationType.SystemUpdateAvailable)
            return olderType == updateAvailable;

        if (olderType != updateAvailable)
            return true;

        return !ReleaseVersion.TryParse(olderVersion, out var older)
            || !ReleaseVersion.TryParse(version, out var installed)
            || !(older > installed);
    }
}
