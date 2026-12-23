using Nocturne.API.Services.Notifications;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// Tells every platform admin, once each, that the Data Protection key ring is stored unencrypted
/// because <see cref="ServiceNames.ConfigKeys.DataProtectionKey"/> is not set, and archives the
/// notice once it is set. <see cref="KeyRingProtection"/> logs the same at every start.
/// </summary>
/// <remarks>
/// It runs every <see cref="CheckInterval"/>, so an admin added later is told too.
/// </remarks>
public class KeyRingNoticeJob(KeyRingSecret secret, OwnerNotices notices) : IScheduledJob
{
    internal const string JobName = "key-ring-notice";

    internal const string AuditEndpoint = "service:key-ring-notice";

    public const string Source = "key-ring";

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    internal static readonly OwnerNotice Notice = new(
        Source, "key_ring_unencrypted", InAppNotificationType.SystemKeyRingUnencrypted, "unencrypted",
        NotificationLabel.KeyRingUnencrypted, NotificationUrgency.Warn)
    {
        Subtitle = NotificationLabel.KeyRingUnencryptedSubtitle,
    };

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        await notices.ReconcilePlatformAdminsAsync(Notice, clear: secret.IsConfigured, AuditEndpoint, ct);
        return JobOutcome.Resume(null, run.StartedAt + CheckInterval);
    }
}
