using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Tells each owner of a site whose mylife connector is on, once, that mylife Cloud ends, so they can
/// copy the history it holds before then.
/// </summary>
public class MyLifeEndingNoticeJob(
    IServiceProvider serviceProvider,
    OwnerNotices notices,
    ActiveTenantSnapshot activeTenants,
    IConfiguration configuration,
    ILogger<MyLifeEndingNoticeJob> logger)
    : ConnectorOwnerNoticeJob(serviceProvider, notices, activeTenants, configuration, logger)
{
    internal const string JobName = "mylife-ending-notice";

    public const string Source = "mylife-ending";

    internal const string ConnectorId = "mylife";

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

    public override string Name => JobName;

    protected override string ConnectorName => "MyLife";

    protected override string StoredConnectorId => ConnectorId;

    protected override OwnerNotice OwnerNotice => Notice;
}
