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

    private readonly NotificationActionHarness _harness = new();

    private static readonly InAppNotificationDto[] Stored =
    [
        Notification("alert.firing", "ack", "dismiss"),
        Notification("meal_matching.suggested_match", "accept", "review", "dismiss"),
        Notification("external.app", "navigate", "dismiss"),
        Notification("glucose.compression_low_review", "review"),
        Notification("api_key.rotation", "manage-keys"),
        Notification("system.release_installed", "release_notes", "dismiss"),
    ];

    private static InAppNotificationDto Notification(string type, params string[] actionIds) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = type,
        Actions = [.. actionIds.Select(id => new NotificationActionDto { ActionId = id, Label = id })],
    };

    /// <summary>Credentials the action endpoint's gate admits.</summary>
    public static TheoryData<string[]> Credentials => new()
    {
        new[] { Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify },
        new[] { Scope.AlertsReadWrite },
        new[] { Scope.AlertsReadWrite, Scope.FoodReadWrite, Scope.TreatmentsReadWrite },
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

    private static readonly string[] GatedOut = [Scope.GlucoseRead, Scope.AlertsRead];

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

    private static bool OnlyOpensPage(string actionId) => actionId.ParseNotificationActionId()?.OnlyOpensPage() == true;

    [Theory]
    [MemberData(nameof(Credentials))]
    public async Task EveryServedActionTheServerRunsSucceeds(string[] scopes)
    {
        var controller = CreateController(scopes.ToHashSet());

        var served = Listed(await controller.GetNotifications());

        var runs = served
            .SelectMany(n => n.Actions.Where(a => !OnlyOpensPage(a.ActionId)).Select(a => (n.Id, a.ActionId)))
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

        served.SelectMany(n => n.Actions).Should().OnlyContain(a => OnlyOpensPage(a.ActionId));
        served.SelectMany(n => n.Actions).Select(a => a.ActionId).Should().Equal("review", "review", "release_notes");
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
        var controller = CreateController(new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify });

        var served = Listed(await controller.GetNotifications());

        served.Select(n => string.Join(',', n.Actions.Select(a => $"{a.ActionId}:{a.Label}"))).Should().Equal(
            "ack:mute_for_me,dismiss:dismiss",
            "review:review,dismiss:dismiss",
            "dismiss:dismiss",
            "review:review",
            "",
            "release_notes:release_notes,dismiss:dismiss");
        (await controller.ExecuteAction(Stored[1].Id, "accept")).ShouldBeScopeRefusal(Scope.AlertsReadWrite);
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
            new CreateNotificationRequest { Type = "alerts.firing", Title = "t" }, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
