using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// The list a credential is served and what <see cref="NotificationsController.ExecuteAction"/> answers
/// it are one rule: every served action the server runs succeeds, and every stored action left out is
/// refused.
/// </summary>
[Trait("Category", "Unit")]
public class NotificationsControllerServedActionsTests
{
    private static readonly Guid Subject = NotificationActionHarness.Subject;

    private static readonly string RuleId = Guid.CreateVersion7().ToString();

    private static readonly string TeamId = Guid.CreateVersion7().ToString();

    private readonly NotificationActionHarness _harness = new();

    private static readonly InAppNotificationDto[] Stored =
    [
        Notification("alert.firing", "ack", "dismiss"),
        Notification("meal_matching.suggested_match", "accept", "review", "dismiss"),
        Notification("external.app", "navigate", "dismiss"),
        Notification("glucose.compression_low_review", "review"),
        Notification("api-key-rotation", "manage-keys"),
        Notification("system.release_installed", "release_notes", "dismiss"),
        Notification("glucose.compression_low_review", "open_platform_settings", "dismiss"),
        Naming("alerts.channelNotSending", NotificationDestinations.AlertRuleIdKey, RuleId),
        Naming("team.staff_waiting", NotificationDestinations.TeamIdKey, TeamId),
    ];

    private static InAppNotificationDto Naming(string type, string key, string id)
    {
        var notification = Notification(type);
        notification.Metadata = new Dictionary<string, object> { [key] = id };
        return notification;
    }

    private static InAppNotificationDto Notification(string type, params string[] actionIds) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = type,
        Actions = [.. actionIds.Select(id => new NotificationActionDto { ActionId = id, Label = id })],
    };

    /// <summary>Credentials the action endpoint's gate admits.</summary>
    public static TheoryData<string[]> Credentials => new()
    {
        new[] { Scope.GlucoseRead, Scope.FoodRead, Scope.AlertsRead, Scope.DeviceNotify },
        new[] { Scope.GlucoseRead, Scope.FoodRead, Scope.AlertsReadWrite },
        new[] { Scope.GlucoseRead, Scope.AlertsReadWrite, Scope.FoodReadWrite, Scope.TreatmentsReadWrite },
    };

    /// <summary><see cref="Credentials"/>, and one the gate refuses, such as an OAuth app reading alerts.</summary>
    public static TheoryData<string[]> EveryCredential
    {
        get
        {
            var all = Credentials;
            all.Add(GatedOut);
            return all;
        }
    }

    private static readonly string[] GatedOut = [Scope.GlucoseRead, Scope.FoodRead, Scope.AlertsRead];

    private NotificationsController CreateController(IReadOnlySet<string> grantedScopes)
    {
        _harness.Service
            .Setup(s => s.GetActiveNotificationsAsync(Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Stored.ToList());
        foreach (var notification in Stored)
            _harness.Store(notification.Type, id: notification.Id);

        return _harness.Controller(grantedScopes);
    }

    private static List<InAppNotificationDto> Listed(ActionResult<List<InAppNotificationDto>> result) =>
        (List<InAppNotificationDto>)result.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;

    [Theory]
    [MemberData(nameof(Credentials))]
    public async Task EveryServedActionTheServerRunsSucceeds(string[] scopes)
    {
        var controller = CreateController(scopes.ToHashSet());

        var served = Listed(await controller.GetNotifications());

        var runs = served
            .SelectMany(n => n.Actions.Where(a => a.Destination is null).Select(a => (n.Id, a.ActionId)))
            .ToList();
        runs.Should().NotBeEmpty();
        foreach (var (id, actionId) in runs)
        {
            var result = await controller.ExecuteAction(id, actionId);
            result.Should().BeOfType<NoContentResult>($"{actionId} was served for {string.Join(' ', scopes)}");
        }
    }

    [Fact]
    public async Task ACredentialTheGateRefusesIsServedOnlyThePagesItCanOpen()
    {
        var controller = CreateController(GatedOut.ToHashSet());

        var served = Listed(await controller.GetNotifications());

        served.SelectMany(n => n.Actions).Should().OnlyContain(a => a.Destination != null);
        served.SelectMany(n => n.Actions).Select(a => a.ActionId).Should().Equal(
            "review", "navigate", "review", "manage-keys", "release_notes", "open_rule", "open_team");
    }

    [Theory]
    [MemberData(nameof(EveryCredential))]
    public async Task EveryStoredActionLeftOutIsRefused(string[] scopes)
    {
        var controller = CreateController(scopes.ToHashSet());

        var served = Listed(await controller.GetNotifications())
            .SelectMany(n => n.Actions.Select(a => (n.Id, a.ActionId)))
            .ToHashSet();
        var leftOut = Stored
            .SelectMany(n => n.Actions.Select(a => (n.Id, a.ActionId)))
            .Where(run => !served.Contains(run))
            .ToList();

        foreach (var (id, actionId) in leftOut)
        {
            var result = await controller.ExecuteAction(id, actionId);
            result.Should().BeOfType<ScopeForbiddenResult>($"{actionId} was not served for {string.Join(' ', scopes)}");
        }
        _harness.Runs.Should().BeEmpty();
        _harness.Archives.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceNotifyCredentialIsServedOnlyWhatItCanRunAndThePagesItCanOpen()
    {
        _harness.Acknowledgements
            .Setup(a => a.AcknowledgesForEveryoneAsync(
                It.IsAny<Guid>(), It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var controller = CreateController(new HashSet<string> { Scope.GlucoseRead, Scope.FoodRead, Scope.AlertsRead, Scope.DeviceNotify });

        var served = Listed(await controller.GetNotifications());

        served.Select(n => string.Join(',', n.Actions.Select(a => $"{a.ActionId}:{a.Label}"))).Should().Equal(
            "ack:mute_for_me,dismiss:dismiss",
            "review:review,dismiss:dismiss",
            "navigate:navigate,dismiss:dismiss",
            "review:review",
            "manage-keys:manage-keys",
            "release_notes:release_notes,dismiss:dismiss",
            "dismiss:dismiss",
            "open_rule:edit_alert",
            "open_team:open_team");
        (await controller.ExecuteAction(Stored[1].Id, "accept")).ShouldBeScopeRefusal(Scope.AlertsReadWrite);
    }

    /// <summary>A page-only action on a type whose table names no page for it runs on the server, so only a caller the server admits is served it.</summary>
    [Fact]
    public async Task AnActionWithNoPageOnItsTypeIsServedOnlyToACallerWhoCanRunIt()
    {
        var stray = Stored.Single(n => n.Actions.Any(a => a.ActionId == "open_platform_settings"));

        var refused = Listed(await CreateController(new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify }).GetNotifications());
        var admitted = Listed(await CreateController(new HashSet<string> { Scope.GlucoseRead, Scope.AlertsReadWrite }).GetNotifications());

        refused.Single(n => n.Id == stray.Id).Actions.Select(a => a.ActionId).Should().Equal("dismiss");
        admitted.Single(n => n.Id == stray.Id).Actions.Should().Contain(
            a => a.ActionId == "open_platform_settings" && a.Destination == null);
    }

    [Fact]
    public async Task ACallerWhoCannotReadAlertsIsServedNoLinkToTheRule()
    {
        var served = Listed(await CreateController(new HashSet<string> { Scope.DeviceNotify }).GetNotifications());

        served.SelectMany(n => n.Actions).Select(a => a.ActionId).Should().Contain("open_team").And.NotContain("open_rule");
    }

    [Fact]
    public async Task ADestinationAStoredActionNamesIsNotTrusted()
    {
        var controller = CreateController(new HashSet<string> { Scope.AlertsReadWrite });
        var stored = Notification("alert.firing", "ack");
        stored.Actions[0].Destination = NotificationDestination.ExternalLink;
        _harness.Service
            .Setup(s => s.GetActiveNotificationsAsync(Subject.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);

        Listed(await controller.GetNotifications()).Single().Actions.Single().Destination.Should().BeNull();
    }

    [Theory]
    [InlineData(Scope.HeartRateRead, "api-key-rotation,system.release_installed,team.staff_waiting")]
    [InlineData(Scope.TreatmentsRead, "meal_matching.suggested_match,api-key-rotation,system.release_installed,team.staff_waiting")]
    [InlineData(Scope.GlucoseRead, "alert.firing,glucose.compression_low_review,api-key-rotation,system.release_installed,glucose.compression_low_review,team.staff_waiting")]
    [InlineData(Scope.DeviceNotify, "alert.firing,external.app,api-key-rotation,system.release_installed,alerts.channelNotSending,team.staff_waiting")]
    public async Task ACredentialIsServedTheNotificationsWhoseRecordsItReads(string scope, string types)
    {
        var controller = CreateController(new HashSet<string> { scope });

        var served = Listed(await controller.GetNotifications());

        served.Select(n => n.Type).Should().Equal(types.Split(','));
    }

    [Fact]
    public async Task ACreatedNotificationIsReturnedWithTheActionsTheCreatorCanRun()
    {
        var created = Notification("meal_matching.suggested_match", "accept", "review", "dismiss");
        _harness.Service
            .Setup(s => s.CreateNotificationAsync(
                Subject.ToString(), InAppNotificationType.MealMatchingSuggestedMatch, It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created);
        var controller = CreateController(new HashSet<string> { Scope.AlertsReadWrite });

        var result = await controller.CreateNotification(
            new CreateNotificationRequest { Type = created.Type, Title = "t" }, CancellationToken.None);

        var body = (InAppNotificationDto)result.Should().BeOfType<CreatedResult>().Subject.Value!;
        body.Actions.Select(a => a.ActionId).Should().Equal("review", "dismiss");
    }

    [Theory]
    [InlineData("integration_test")]
    [InlineData("MealMatchingSuggestedMatch")]
    [InlineData("Meal_Matching.Suggested_Match")]
    [InlineData("membership.requested")]
    public async Task ACreateOfATypeThatIsNotAWireNameOrNamesAPersonIsRefusedWithoutCreatingAnything(string type)
    {
        var controller = CreateController(new HashSet<string> { Scope.AlertsReadWrite });

        var result = await controller.CreateNotification(
            new CreateNotificationRequest { Type = type, Title = "t", Category = NotificationCategory.Informational },
            CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _harness.Service.Verify(
            s => s.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AFailureOfTheServiceThatIsNoRefusalReachesTheErrorHandler()
    {
        _harness.Service
            .Setup(s => s.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("a defect"));
        var controller = CreateController(new HashSet<string> { Scope.AlertsReadWrite });

        var act = () => controller.CreateNotification(
            new CreateNotificationRequest { Type = "alert.firing", Title = "t" }, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
