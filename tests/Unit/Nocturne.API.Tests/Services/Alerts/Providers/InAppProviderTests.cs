using Nocturne.Core.Models.V4;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Notifications;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

[Trait("Category", "Unit")]
public class InAppProviderTests
{
    private const string Recipient = "0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";

    private readonly Mock<IInAppNotificationService> _notification = new();
    private readonly InAppProvider _sut;

    public InAppProviderTests()
    {
        _sut = new InAppProvider(_notification.Object, NullLogger<InAppProvider>.Instance);
    }

    private static AlertPayload MakePayload(
        AlertRuleSeverity severity = AlertRuleSeverity.Warning,
        decimal? glucose = 65m,
        decimal? trendRate = -1.2m) =>
        new()
        {
            AlertType = AlertConditionType.Threshold,
            RuleName = "Low glucose",
            GlucoseValue = glucose,
            Trend = null,
            TrendRate = trendRate,
            ReadingTimestamp = DateTime.UtcNow,
            ExcursionId = Guid.NewGuid(),
            InstanceId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            SubjectName = "Test",
            ActiveExcursionCount = 1,
            Severity = severity,
        };

    [Fact]
    public async Task SendAsync_CreatesNotificationWithExpectedFields()
    {
        var payload = MakePayload();

        await _sut.SendAsync(Recipient, payload, CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            Recipient,
            InAppNotificationType.AlertFiring,
            "Low glucose",
            NotificationCategory.Alert,
            NotificationUrgency.Warn,
            null,
            null,
            It.IsAny<string>(),
            payload.ExcursionId.ToString(),
            It.Is<List<NotificationActionDto>>(a =>
                a.Count == 2
                && a.Any(x => x.ActionId == NotificationActionId.Ack.ToWireString())
                && a.Any(x => x.ActionId == NotificationActionId.Dismiss.ToWireString())),
            null,
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendAsync_CarriesWhatMetTheAlertForTheWebAppToWord()
    {
        Dictionary<string, object>? metadata = null;
        _notification
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback((IInvocation call) => metadata = (Dictionary<string, object>?)call.Arguments[11]);

        await _sut.SendAsync(
            Recipient,
            MakePayload() with
            {
                MetBy =
                [
                    new AlertMetPoint(0, AlertConditionType.Predicted, ForecastCurve.Cob, 25, 62.5m, 70m, AlertLimitFact.TargetLow),
                    new AlertMetPoint(1, AlertConditionType.CarbsRequired, null, null, 12m),
                ],
            },
            CancellationToken.None);

        var points = metadata.Should().ContainKey("metBy").WhoseValue.Should().BeOfType<System.Text.Json.JsonElement>().Subject;
        points.GetArrayLength().Should().Be(1, "a notification is read with no scope for treatments");
        var point = points[0];
        point.TryGetProperty("limit", out _).Should().BeFalse("nor for therapy");
        point.GetProperty("kind").GetString().Should().Be("predicted");
        point.GetProperty("curve").GetString().Should().Be("cob");
        point.GetProperty("offsetMinutes").GetInt32().Should().Be(25);
        point.GetProperty("value").GetDecimal().Should().Be(62.5m);
    }

    [Fact]
    public async Task SendAsync_TakesTheUrgencyFromTheSeverityMap()
    {
        var expected = NotificationUrgency.Urgent;
        var payload = MakePayload(AlertRuleSeverity.Critical);

        await _sut.SendAsync(Recipient, payload, CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(),
            It.IsAny<InAppNotificationType>(),
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            expected,
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData((double)GlucoseConstants.DoubleArrowMgdlPerMinute + 0.001, "65 ↑↑")]
    [InlineData((double)GlucoseConstants.DoubleArrowMgdlPerMinute, "65 ↑")]
    [InlineData((double)GlucoseConstants.SingleArrowMgdlPerMinute + 0.001, "65 ↑")]
    [InlineData((double)GlucoseConstants.SingleArrowMgdlPerMinute, "65 ↗")]
    [InlineData((double)GlucoseConstants.AngledArrowMgdlPerMinute + 0.001, "65 ↗")]
    [InlineData((double)GlucoseConstants.AngledArrowMgdlPerMinute, "65 →")]
    [InlineData(-(double)GlucoseConstants.AngledArrowMgdlPerMinute, "65 →")]
    [InlineData(-(double)GlucoseConstants.AngledArrowMgdlPerMinute - 0.001, "65 ↘")]
    [InlineData(-(double)GlucoseConstants.SingleArrowMgdlPerMinute, "65 ↘")]
    [InlineData(-(double)GlucoseConstants.SingleArrowMgdlPerMinute - 0.001, "65 ↓")]
    [InlineData(-(double)GlucoseConstants.DoubleArrowMgdlPerMinute, "65 ↓")]
    [InlineData(-(double)GlucoseConstants.DoubleArrowMgdlPerMinute - 0.001, "65 ↓↓")]
    public async Task SendAsync_ChangesTheArrowAtTheEdgesOfTheArrowRule(double rate, string expected)
    {
        await _sut.SendAsync(Recipient, MakePayload(trendRate: rate.ToDecimal()), CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(),
            It.IsAny<InAppNotificationType>(),
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            expected,
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(3.01, "65 ↑↑")]
    [InlineData(3.0, "65 ↑")]
    [InlineData(2.01, "65 ↑")]
    [InlineData(2.0, "65 ↗")]
    [InlineData(1.01, "65 ↗")]
    [InlineData(1.0, "65 →")]
    [InlineData(-1.0, "65 →")]
    [InlineData(-1.01, "65 ↘")]
    [InlineData(-2.0, "65 ↘")]
    [InlineData(-2.01, "65 ↓")]
    [InlineData(-3.0, "65 ↓")]
    [InlineData(-3.01, "65 ↓↓")]
    public async Task SendAsync_DrawsTheArrowACgmClientDrawsForTheRate(double rate, string expected)
    {
        await _sut.SendAsync(Recipient, MakePayload(trendRate: rate.ToDecimal()), CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(),
            It.IsAny<InAppNotificationType>(),
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            expected,
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendAsync_NoGlucoseValue_OmitsSubtitle()
    {
        var payload = MakePayload(glucose: null);

        await _sut.SendAsync(Recipient, payload, CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(),
            It.IsAny<InAppNotificationType>(),
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            (string?)null,
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendAsync_UnevaluableNotice_ReachesTheDesktopInWords()
    {
        string? type = null, title = null, subtitle = null;
        NotificationCategory? category = null;
        NotificationUrgency? urgency = null;
        _notification
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback<string, InAppNotificationType, string, NotificationCategory?, NotificationUrgency?, string?, string?, string?, string?,
                List<NotificationActionDto>?, ResolutionConditions?, Dictionary<string, object>?, CancellationToken>(
                (_, t, ti, c, u, _, _, s, _, _, _, _, _) =>
                {
                    (type, title, category, urgency, subtitle) = (t.ToWireString(), ti, c, u, s);
                })
            .ReturnsAsync(new InAppNotificationDto());

        await _sut.SendAsync(
            Recipient,
            MakePayload(AlertRuleSeverity.Critical) with { Kind = AlertPayloadKind.Unevaluable },
            CancellationToken.None);

        type.Should().Be(InAppNotificationType.AlertUnevaluable.ToWireString());
        var onDevice = await DeviceText.New().WordAsync(new InAppNotificationDto
        {
            Type = type!,
            Title = title!,
            Subtitle = subtitle,
            Category = category!.Value,
            Urgency = urgency!.Value,
        }, CancellationToken.None);
        DeviceNotificationMirror.Qualifies(onDevice, typeMirrored: true).Should().BeTrue();
        (onDevice.Title, onDevice.Subtitle).Should().Be(
            ("Low glucose", "This rule cannot run as set, so it sends no alerts. Open Nocturne."));
    }

    [Fact]
    public async Task SendAsync_PartlyUnevaluableNotice_IsTheUnevaluableTypeWithItsOwnSubtitle_AndIsArchivedAsOne()
    {
        string? type = null, title = null, subtitle = null;
        List<NotificationActionDto>? actions = null;
        _notification
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback<string, InAppNotificationType, string, NotificationCategory?, NotificationUrgency?, string?, string?, string?, string?,
                List<NotificationActionDto>?, ResolutionConditions?, Dictionary<string, object>?, CancellationToken>(
                (_, t, ti, _, _, _, _, s, _, a, _, _, _) =>
                {
                    (type, title, subtitle, actions) = (t.ToWireString(), ti, s, a);
                })
            .ReturnsAsync(new InAppNotificationDto());
        var payload = MakePayload(AlertRuleSeverity.Info) with { Kind = AlertPayloadKind.PartlyUnevaluable };

        await _sut.SendAsync(Recipient, payload, CancellationToken.None);

        (type, title, subtitle).Should().Be(
            (InAppNotificationType.AlertUnevaluable.ToWireString(), payload.RuleName, NotificationLabel.AlertPartlyUnevaluableSubtitle.ToWireString()));
        actions.Should().BeNullOrEmpty("there is no excursion to acknowledge");
        InAppProvider.NotificationTypeFor(new ExcursionRuleSnapshot(Guid.NewGuid(), payload.RuleName, IsUnevaluableNotice: true)).ToWireString()
            .Should().Be(type, "resolving the notice archives the notifications of the type it created");
    }

    [Fact]
    public async Task EveryStateThatCanBePastItsLongestRunHasAText()
    {
        foreach (var category in Enum.GetValues<StateSpanCategory>().Where(c => StateSpanLongestRun.Of(c) is not null))
            await _sut.SendAsync(
                Recipient,
                MakePayload(AlertRuleSeverity.Info) with
                {
                    Kind = AlertPayloadKind.OpenState,
                    OpenState = new AlertOpenState(category, RuleCannotAlert: true),
                },
                CancellationToken.None);

        _notification.Invocations.Select(i => i.Arguments[7]).Should().NotContainNulls().And.OnlyHaveUniqueItems();
    }

    /// <summary>A notice says what is wrong with the rule: without its subtitle it reads like the alert itself.</summary>
    [Theory]
    [InlineData(AlertPayloadKind.Unevaluable, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertUnevaluableSubtitle)]
    [InlineData(AlertPayloadKind.RepeatUnevaluable, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertRepeatUnevaluableSubtitle)]
    [InlineData(AlertPayloadKind.NoLevelZeroChannel, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertNoLevelZeroChannelSubtitle)]
    [InlineData(AlertPayloadKind.OpenState, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertOpenExerciseSubtitle, StateSpanCategory.Exercise)]
    [InlineData(AlertPayloadKind.OpenState, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertOpenExerciseSilentSubtitle, StateSpanCategory.Exercise, true)]
    [InlineData(AlertPayloadKind.OpenState, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertOpenPumpConnectionSubtitle, StateSpanCategory.PumpConnectivity)]
    [InlineData(AlertPayloadKind.OpenState, InAppNotificationType.AlertUnevaluable, NotificationLabel.AlertOpenPumpConnectionSilentSubtitle, StateSpanCategory.PumpConnectivity, true)]
    [InlineData(AlertPayloadKind.Held, InAppNotificationType.AlertHeld, NotificationLabel.AlertHeldSubtitle)]
    [InlineData(AlertPayloadKind.HeldClosed, InAppNotificationType.AlertHeld, NotificationLabel.AlertHeldClosedSubtitle)]
    public async Task SendAsync_ANotice_SaysWhatItIsAbout(
        AlertPayloadKind kind, InAppNotificationType type, NotificationLabel subtitle,
        StateSpanCategory? openState = null, bool ruleCannotAlert = false)
    {
        await _sut.SendAsync(
            Recipient,
            MakePayload(AlertRuleSeverity.Info) with
            {
                Kind = kind,
                OpenState = openState is { } category ? new AlertOpenState(category, ruleCannotAlert) : null,
            },
            CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(), type, It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), subtitle.ToWireString(), It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendAsync_ForecastOffNotice_NamesTheMissingSetting_AndReachesTheDesktopInWords()
    {
        string? type = null, title = null, subtitle = null;
        NotificationCategory? category = null;
        NotificationUrgency? urgency = null;
        Dictionary<string, object>? metadata = null;
        _notification
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback<string, InAppNotificationType, string, NotificationCategory?, NotificationUrgency?, string?, string?, string?, string?,
                List<NotificationActionDto>?, ResolutionConditions?, Dictionary<string, object>?, CancellationToken>(
                (_, t, ti, c, u, _, _, s, _, _, _, m, _) =>
                {
                    (type, title, category, urgency, subtitle, metadata) = (t.ToWireString(), ti, c, u, s, m);
                })
            .ReturnsAsync(new InAppNotificationDto());

        await _sut.SendAsync(
            Recipient,
            MakePayload(AlertRuleSeverity.Critical, glucose: null) with
            {
                Kind = AlertPayloadKind.ForecastOff,
                MissingSetting = MissingTherapySetting.InsulinActionTime,
            },
            CancellationToken.None);

        type.Should().Be(InAppNotificationType.AlertUnevaluable.ToWireString());
        subtitle.Should().Be(NotificationLabel.AlertForecastOffSubtitle.ToWireString());
        metadata.Should().Equal(new Dictionary<string, object> { ["missingSetting"] = "insulin_action_time" });
        var onDevice = await DeviceText.New().WordAsync(new InAppNotificationDto
        {
            Type = type!,
            Title = title!,
            Subtitle = subtitle,
            Category = category!.Value,
            Urgency = urgency!.Value,
            Metadata = metadata,
        }, CancellationToken.None);
        DeviceNotificationMirror.Qualifies(onDevice, typeMirrored: true).Should().BeTrue();
        (onDevice.Title, onDevice.Subtitle).Should().Be(
            ("Low glucose", "This rule has no glucose forecast, because the settings have no insulin action time. Open Nocturne."));
    }

    [Fact]
    public async Task SendAsync_AnExcursion_CarriesNoMetadata()
    {
        await _sut.SendAsync(Recipient, MakePayload() with { MissingSetting = MissingTherapySetting.Sensitivity }, CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
            null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendAsync_ReportsTheRecipientReached()
    {
        (await _sut.SendAsync(Recipient, MakePayload(), CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("user-123")]
    public async Task SendAsync_DestinationNamingNoSubject_CreatesNothingAndReportsNoRecipient(string destination)
    {
        var reached = await _sut.SendAsync(destination, MakePayload(), CancellationToken.None);

        reached.Should().BeFalse();
        _notification.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SendAsync_NotifiesTheSubjectInTheFormTheNotificationCentreReadsBy()
    {
        await _sut.SendAsync(Recipient.ToUpperInvariant(), MakePayload(), CancellationToken.None);

        _notification.Verify(n => n.CreateNotificationAsync(
            Recipient,
            It.IsAny<InAppNotificationType>(),
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private void CreationThrows(Exception failure) =>
        _notification.Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(),
                It.IsAny<InAppNotificationType>(),
                It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(),
                It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

    [Theory]
    [InlineData(typeof(NpgsqlException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    public async Task SendAsync_AFailureReachesTheCallerAndIsLoggedByNoOneHere(Type failureType)
    {
        var failure = (Exception)Activator.CreateInstance(failureType, "failed")!;
        CreationThrows(failure);
        var logger = new ListLogger<InAppProvider>();

        var send = () => new InAppProvider(_notification.Object, logger).SendAsync(Recipient, MakePayload(), CancellationToken.None);

        (await send.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        logger.Entries.Should().BeEmpty("the delivery service logs the failure once");
    }

    [Theory]
    [InlineData(SensorRangeSide.Above, 401, null, "HIGH")]
    [InlineData(SensorRangeSide.Below, 39, -2.5, "LOW ↓")]
    [InlineData(null, 401, null, "401")]
    public async Task The_subtitle_says_the_word_for_a_reading_past_the_sensors_range(
        SensorRangeSide? side, int mgdl, double? rate, string subtitle)
    {
        await _sut.SendAsync(
            Recipient, MakePayload(glucose: mgdl, trendRate: (decimal?)rate) with { OutsideSensorRange = side }, CancellationToken.None);

        _notification.Invocations.Single().Arguments.Should().Contain(subtitle);
    }
}
