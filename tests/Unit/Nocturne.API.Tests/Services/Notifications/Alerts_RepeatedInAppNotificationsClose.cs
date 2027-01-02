// Target project: tests/Unit/Nocturne.API.Tests/Nocturne.API.Tests.csproj (drop in Services/Notifications/). Filter: FullyQualifiedName~RepeatedInAppNotificationsCloseTests
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>An alert that was sent again leaves one in-app notification for each send. Its close must archive them all.</summary>
public class RepeatedInAppNotificationsCloseTests
{
    [Fact]
    public async Task A_close_archives_every_notification_of_the_alert()
    {
        const string user = "user-1";
        const string excursion = "excursion-1";
        var type = InAppNotificationType.AlertFiring;
        using var db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"), "test");
        await using var context = db.CreateContext();
        var repository = new InAppNotificationRepository(context.AsFactory());
        for (var send = 0; send < 3; send++)
            await repository.CreateAsync(new InAppNotification
            {
                UserId = user, Type = type.ToWireString(), Title = $"Low {send}", SourceId = excursion,
            });
        var service = new InAppNotificationService(
            repository, Mock.Of<ISignalRBroadcastService>(), Mock.Of<INotificationTemplateRegistry>(), Mock.Of<INotificationBell>(),
            DeviceText.New(), new NotificationActionHandlerTable([]), NullLogger<InAppNotificationService>.Instance);

        await service.ArchiveBySourceAsync(user, type, excursion, NotificationArchiveReason.ConditionMet);

        (await repository.GetActiveAsync(user)).Should().BeEmpty("the alert has ended, so none of its notifications still says that it fires");
    }
}
