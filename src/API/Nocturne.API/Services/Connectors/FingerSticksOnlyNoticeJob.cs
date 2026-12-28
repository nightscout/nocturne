using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Tells each owner of a site that gets finger sticks from Tidepool and has no sensor, once, that glucose alerts and
/// time in range need one.
/// </summary>
/// <remarks>
/// Finger sticks from Tidepool were once stored as sensor readings, so an alert could rest on them alone. It must not end
/// without a word.
/// </remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Writes only notifications and the ledger of who got one. The guard reads the sensor readings the job looks for as written, hence the declaration.")]
public sealed class FingerSticksOnlyNoticeJob(
    IServiceProvider serviceProvider,
    OwnerNotices notices,
    ActiveTenantSnapshot activeTenants,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<FingerSticksOnlyNoticeJob> logger)
    : ConnectorOwnerNoticeJob(serviceProvider, notices, activeTenants, configuration, logger)
{
    internal const string JobName = "finger-sticks-only-notice";

    public const string Source = "finger-sticks-only";

    internal const string ConnectorId = "tidepool";

    /// <summary>How long a site has no sensor reading before it counts as one without a sensor, a break between two included.</summary>
    internal static readonly TimeSpan Recent = TimeSpan.FromDays(30);

    internal static readonly OwnerNotice Notice = new(
        Source, "finger_sticks_only", InAppNotificationType.ConnectorFingerSticksOnly, ConnectorId,
        NotificationLabel.FingerSticksOnly, NotificationUrgency.Warn)
    {
        Subtitle = NotificationLabel.FingerSticksOnlySubtitle,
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

    public override string Name => JobName;

    protected override string ConnectorName => "Tidepool";

    protected override string StoredConnectorId => ConnectorId;

    protected override OwnerNotice OwnerNotice => Notice;

    protected override async Task<bool> AppliesAsync(IServiceProvider services, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var checks = await services.GetRequiredService<IBGCheckRepository>().GetAsync(
            now - Recent, null, null, DataSources.TidepoolConnector, limit: 1, ct: ct);
        return checks.Any()
            && !(await services.GetRequiredService<ISensorGlucoseRepository>().GetAsync(now - Recent, null, null, null, limit: 1, ct: ct)).Any();
    }
}
