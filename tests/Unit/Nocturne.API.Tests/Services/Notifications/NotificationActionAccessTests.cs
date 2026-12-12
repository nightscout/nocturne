using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>
/// Which actions <see cref="NotificationActionAccess"/> lets each credential run, and how it serves and
/// labels them, with the registered handlers' own scope declarations.
/// </summary>
[Trait("Category", "Unit")]
public class NotificationActionAccessTests
{
    private const string AlertFiring = "alert.firing";
    private const string MealMatch = "meal_matching.suggested_match";
    private const string External = "external.app";

    private static readonly Guid Subject = Guid.CreateVersion7();
    private static readonly Guid Tenant = Guid.CreateVersion7();

    private readonly Mock<IAlertAcknowledgementService> _acknowledgements = new();

    private static readonly MealMatchActionHandler MealMatchHandler = new(
        Mock.Of<IConnectorFoodEntryRepository>(),
        Mock.Of<IMealMatchLinker>(),
        NullLogger<MealMatchActionHandler>.Instance);

    private NotificationActionAccess Access()
    {
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        return new NotificationActionAccess(
            [
                MealMatchHandler,
                new AlertActionHandler(
                    _acknowledgements.Object,
                    tenant.Object,
                    Mock.Of<IHttpContextAccessor>(),
                    NullLogger<AlertActionHandler>.Instance),
            ],
            _acknowledgements.Object,
            tenant.Object);
    }

    private static NotificationActionAdmission Admit(string credential, string type, string actionId) =>
        NotificationActionAccess.Admit(Caller(credential), type, actionId, type == MealMatch ? MealMatchHandler : null);

    private static AlertAcknowledgementAuthority Caller(string credential) => new(Subject, credential switch
    {
        "alerts.read" => new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead },
        "none" => new HashSet<string>(),
        "device.notify" => new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify },
        "alerts" => new HashSet<string> { Scope.AlertsReadWrite },
        "alerts+food" => new HashSet<string> { Scope.AlertsReadWrite, Scope.FoodReadWrite },
        "alerts+food+treatments" =>
            new HashSet<string> { Scope.AlertsReadWrite, Scope.FoodReadWrite, Scope.TreatmentsReadWrite },
        "device.notify+food+treatments" =>
            new HashSet<string> { Scope.DeviceNotify, Scope.FoodReadWrite, Scope.TreatmentsReadWrite },
        "*" => new HashSet<string> { Scope.FullAccess },
        _ => throw new ArgumentOutOfRangeException(nameof(credential)),
    });

    private void AcknowledgesForEveryone(bool forEveryone) =>
        _acknowledgements
            .Setup(a => a.AcknowledgesForEveryoneAsync(Tenant, It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(forEveryone);

    [Theory]
    [InlineData("alerts.read", AlertFiring, "ack", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("alerts.read", AlertFiring, "dismiss", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("alerts.read", External, "dismiss", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("alerts.read", MealMatch, "dismiss", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("none", AlertFiring, "ack", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("none", MealMatch, "accept", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("device.notify", AlertFiring, "ack", NotificationActionGrant.Run, null)]
    [InlineData("device.notify", AlertFiring, "dismiss", NotificationActionGrant.Archive, null)]
    [InlineData("device.notify", AlertFiring, "navigate", NotificationActionGrant.Run, null)]
    [InlineData("device.notify", MealMatch, "accept", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("device.notify", MealMatch, "review", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("device.notify", MealMatch, "dismiss", NotificationActionGrant.Archive, null)]
    [InlineData("device.notify", MealMatch, "DISMISS", NotificationActionGrant.Archive, null)]
    [InlineData("device.notify", External, "navigate", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("device.notify", External, "dismiss", NotificationActionGrant.Archive, null)]
    [InlineData("device.notify+food+treatments", MealMatch, "accept", NotificationActionGrant.Refused, Scope.AlertsReadWrite)]
    [InlineData("device.notify+food+treatments", MealMatch, "dismiss", NotificationActionGrant.Archive, null)]
    [InlineData("alerts", AlertFiring, "ack", NotificationActionGrant.Run, null)]
    [InlineData("alerts", AlertFiring, "dismiss", NotificationActionGrant.Run, null)]
    [InlineData("alerts", MealMatch, "accept", NotificationActionGrant.Refused, Scope.TreatmentsReadWrite)]
    [InlineData("alerts", MealMatch, "review", NotificationActionGrant.Run, null)]
    [InlineData("alerts", MealMatch, "dismiss", NotificationActionGrant.Archive, null)]
    [InlineData("alerts", External, "navigate", NotificationActionGrant.Run, null)]
    [InlineData("alerts", "api_key.rotation", "manage-keys", NotificationActionGrant.Run, null)]
    [InlineData("alerts+food", MealMatch, "accept", NotificationActionGrant.Refused, Scope.TreatmentsReadWrite)]
    [InlineData("alerts+food", MealMatch, "dismiss", NotificationActionGrant.Run, null)]
    [InlineData("alerts+food+treatments", MealMatch, "accept", NotificationActionGrant.Run, null)]
    [InlineData("*", MealMatch, "accept", NotificationActionGrant.Run, null)]
    public void Admit_DecidesWhatTheCredentialsRunDoes(
        string credential, string type, string actionId, NotificationActionGrant grant, string? refusedScope)
    {
        var admission = Admit(credential, type, actionId);

        admission.Grant.Should().Be(grant);
        admission.RefusedScope.Should().Be(refusedScope);
    }

    [Theory]
    [InlineData("device.notify", MealMatch, "dismiss", NotificationArchiveReason.Dismissed)]
    [InlineData("alerts", MealMatch, "dismiss", NotificationArchiveReason.Dismissed)]
    public void Admit_AnArchiveIsADismissal(
        string credential, string type, string actionId, NotificationArchiveReason reason) =>
        Admit(credential, type, actionId).ArchiveReason.Should().Be(reason);

    private static InAppNotificationDto Notification(string type, params string[] actionIds) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = type,
        Actions = [.. actionIds.Select(id => new NotificationActionDto { ActionId = id, Label = $"stored {id}", Variant = "outline" })],
    };

    private async Task<InAppNotificationDto> Served(string credential, InAppNotificationDto notification) =>
        await Access().ServeAsync(Caller(credential), notification, CancellationToken.None);

    [Theory]
    [InlineData("device.notify", MealMatch, new[] { "review", "dismiss" })]
    [InlineData("alerts", MealMatch, new[] { "review", "dismiss" })]
    [InlineData("alerts+food+treatments", MealMatch, new[] { "accept", "review", "dismiss" })]
    [InlineData("device.notify", External, new[] { "dismiss" })]
    [InlineData("alerts", External, new[] { "navigate", "dismiss" })]
    [InlineData("device.notify", AlertFiring, new[] { "ack", "dismiss" })]
    [InlineData("alerts.read", AlertFiring, new string[0])]
    [InlineData("alerts.read", MealMatch, new[] { "review" })]
    [InlineData("alerts.read", External, new string[0])]
    public async Task ServeAsync_ServesTheActionsTheCredentialCanRunAndThoseThatOnlyOpenAPage(
        string credential, string type, string[] served)
    {
        AcknowledgesForEveryone(false);
        var stored = type switch
        {
            MealMatch => Notification(type, "accept", "review", "dismiss"),
            External => Notification(type, "navigate", "dismiss"),
            _ => Notification(type, "ack", "dismiss"),
        };

        var result = await Served(credential, stored);

        result.Actions.Select(a => a.ActionId).Should().Equal(served);
    }

    [Theory]
    [InlineData("review")]
    [InlineData("release_notes")]
    [InlineData("open_connectors")]
    [InlineData("open_alerts")]
    [InlineData("open_platform_settings")]
    [InlineData("open_rule")]
    [InlineData("open_team")]
    public async Task ServeAsync_AnActionThatOnlyOpensAPageIsServedWithItsStoredLabelThoughTheServerWouldRefuseIt(
        string actionId)
    {
        var stored = Notification("system.instance_key_changed", actionId);
        Admit("device.notify", stored.Type, actionId).Grant.Should().Be(NotificationActionGrant.Refused);

        var result = await Served("device.notify", stored);

        result.Actions.Should().ContainSingle().Which.Label.Should().Be($"stored {actionId}");
    }

    [Theory]
    [InlineData("manage-keys")]
    [InlineData("navigate")]
    [InlineData("something-else")]
    public async Task ServeAsync_AnActionTheServerRunsIsNotServedToACredentialItRefuses(string actionId)
    {
        var result = await Served("device.notify", Notification("api_key.rotation", actionId));

        result.Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "acknowledge")]
    [InlineData(false, "mute_for_me")]
    public async Task ServeAsync_LabelsAnAckForWhatTheAcknowledgementWillDo(bool forEveryone, string label)
    {
        AcknowledgesForEveryone(forEveryone);

        var result = await Served("device.notify", Notification(AlertFiring, "ack", "dismiss"));

        var ack = result.Actions.Single(a => a.ActionId == "ack");
        ack.Label.Should().Be(label);
        ack.Variant.Should().Be("outline");
        result.Actions.Single(a => a.ActionId == "dismiss").Label.Should().Be("stored dismiss");
    }

    [Fact]
    public async Task ServeAsync_AsksWhoTheAcknowledgementReachesWithTheCallersOwnAuthorityOncePerRead()
    {
        AcknowledgesForEveryone(true);
        var caller = Caller("device.notify");

        await Access().ServeAsync(
            caller,
            [Notification(AlertFiring, "ack"), Notification(AlertFiring, "ack"), Notification(MealMatch, "dismiss")],
            CancellationToken.None);

        _acknowledgements.Verify(
            a => a.AcknowledgesForEveryoneAsync(Tenant, caller, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ServeAsync_AReadWithNoAckDoesNotAskWhoTheAcknowledgementReaches()
    {
        await Served("device.notify", Notification(MealMatch, "accept", "dismiss"));

        _acknowledgements.Verify(
            a => a.AcknowledgesForEveryoneAsync(
                It.IsAny<Guid>(), It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ServeAsync_LeavesTheStoredNotificationsActionsAsTheyWere()
    {
        AcknowledgesForEveryone(false);
        var stored = Notification(AlertFiring, "ack", "dismiss");

        await Served("device.notify", stored);

        stored.Actions.Select(a => a.Label).Should().Equal("stored ack", "stored dismiss");
    }
}
