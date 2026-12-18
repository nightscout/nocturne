using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Pins what <see cref="NotificationsController.ExecuteAction"/> answers, through the dispatcher's
/// <see cref="NotificationActionAccess.Admit"/> with the real handlers' scope declarations. A caller
/// admitted only by <c>device.notify</c> reaches a handler for an <c>alert.firing</c> notification,
/// and on any other type of its own it may only <c>dismiss</c>, which is the plain archive and runs no
/// handler.
/// </summary>
[Trait("Category", "Unit")]
public class NotificationsControllerExecuteActionScopeTests
{
    private const string MealMatchType = NotificationActionHarness.MealMatchType;

    private readonly NotificationActionHarness _harness = new();

    /// <summary>
    /// The scopes a read-only member or the Companion's grant resolves to: <c>device.notify</c>
    /// admits it through the gate, and no alert write scope.
    /// </summary>
    private static readonly HashSet<string> DeviceNotifyOnly =
        [Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify];

    private static readonly HashSet<string> AlertsWriter = [Scope.AlertsReadWrite];

    private NotificationsController Controller(IReadOnlySet<string> scopes) => _harness.Controller(scopes);

    private void NothingRan()
    {
        _harness.Runs.Should().BeEmpty();
        _harness.Archives.Should().BeEmpty();
    }

    private void OnlyArchived(Guid id, NotificationArchiveReason reason)
    {
        _harness.Runs.Should().BeEmpty();
        _harness.Archives.Should().Equal((id, reason));
    }

    [Fact]
    public async Task AcceptingAMealMatchWithoutTheTreatmentsWriteScope_IsForbiddenNamingThatScopeWithoutDispatching()
    {
        var id = _harness.Store(MealMatchType);

        var result = await Controller(AlertsWriter).ExecuteAction(id, "accept");

        result.ShouldBeScopeRefusal(Scope.TreatmentsReadWrite);
        NothingRan();
    }

    [Fact]
    public async Task AcceptingAMealMatchWithTheTreatmentsWriteScope_Dispatches()
    {
        var id = _harness.Store(MealMatchType);

        var result = await Controller(new HashSet<string> { Scope.AlertsReadWrite, Scope.TreatmentsReadWrite })
            .ExecuteAction(id, "accept");

        result.Should().BeOfType<NoContentResult>();
        _harness.MealMatch.Runs.Should().Equal((id, "accept"));
    }

    [Fact]
    public async Task DismissingAMealMatchWithoutTheFoodWriteScope_ArchivesWithoutRunningTheHandlersFoodWrite()
    {
        var id = _harness.Store(MealMatchType);

        var result = await Controller(AlertsWriter).ExecuteAction(id, "dismiss");

        result.Should().BeOfType<NoContentResult>();
        OnlyArchived(id, NotificationArchiveReason.Dismissed);
    }

    [Fact]
    public async Task ANotificationOrActionNoOneHandles_IsNotFound()
    {
        var id = _harness.Store(MealMatchType);
        _harness.MealMatch.Result = NotificationActionResult.NotHandled;

        var result = await Controller(AlertsWriter).ExecuteAction(id, "review");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task ANotificationTheCallerDoesNotOwn_IsNotFoundWithoutDispatching()
    {
        var id = _harness.Store(MealMatchType, owner: Guid.CreateVersion7().ToString());

        var result = await Controller(new HashSet<string> { Scope.FullAccess }).ExecuteAction(id, "accept");

        result.Should().BeOfType<NotFoundResult>();
        NothingRan();
    }

    [Fact]
    public async Task AMissingNotification_IsNotFound()
    {
        var result = await Controller(DeviceNotifyOnly).ExecuteAction(Guid.CreateVersion7(), "accept");

        result.Should().BeOfType<NotFoundResult>();
        NothingRan();
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("review")]
    [InlineData("navigate")]
    public async Task DeviceNotifyOnly_AnyActionButDismissOnANonAlertNotification_IsForbiddenWithoutDispatching(
        string actionId)
    {
        var id = _harness.Store(MealMatchType);

        var result = await Controller(DeviceNotifyOnly).ExecuteAction(id, actionId);

        result.ShouldBeScopeRefusal(Scope.AlertsReadWrite);
        NothingRan();
    }

    [Theory]
    [InlineData("external.app")]
    [InlineData("system.release_installed")]
    [InlineData("system.update_available")]
    [InlineData("alert.firing")]
    [InlineData(MealMatchType)]
    public async Task DeviceNotifyOnly_DismissingItsOwnNotification_IsThePlainArchive(string type)
    {
        var id = _harness.Store(type);

        var result = await Controller(DeviceNotifyOnly).ExecuteAction(id, "DISMISS");

        result.Should().BeOfType<NoContentResult>();
        OnlyArchived(id, NotificationArchiveReason.Dismissed);
    }

    [Fact]
    public async Task DeviceNotifyOnly_DismissingANotificationTheArchiveCannotFind_IsNotFound()
    {
        var id = _harness.Store("external.app", archives: false);

        var result = await Controller(DeviceNotifyOnly).ExecuteAction(id, NotificationActionId.Dismiss.ToWireString());

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task DeviceNotifyOnly_OnAnAlertNotification_Dispatches()
    {
        var id = _harness.Store(InAppNotificationType.AlertFiring.ToWireString());

        var result = await Controller(DeviceNotifyOnly).ExecuteAction(id, NotificationActionId.Ack.ToWireString());

        result.Should().BeOfType<NoContentResult>();
        _harness.Alert.Runs.Should().Equal((id, NotificationActionId.Ack.ToWireString()));
    }

    [Theory]
    [InlineData(MealMatchType, "dismiss")]
    [InlineData("alert.firing", "ack")]
    public async Task AlertsReadWrite_DispatchesEveryNotificationType(string type, string actionId)
    {
        var id = _harness.Store(type);

        var result = await Controller(new HashSet<string> { Scope.AlertsReadWrite, Scope.FoodReadWrite })
            .ExecuteAction(id, actionId);

        result.Should().BeOfType<NoContentResult>();
        _harness.Runs.Should().Equal((id, actionId));
    }
}
