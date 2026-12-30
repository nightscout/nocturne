using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Tests.Services.Notifications;

internal static class DeviceText
{
    /// <summary>The device text on the clock of a tenant in <paramref name="zoneId"/>.</summary>
    public static DeviceNotificationText New(string? zoneId = null, TimeProvider? time = null)
    {
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy
            .Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(zoneId);
        return new DeviceNotificationText(
            new TenantClockResolver(
                therapy.Object,
                Mock.Of<ICategoryReadContext>(),
                Mock.Of<IShareClockReader>(),
                NullLogger<TenantClockResolver>.Instance),
            time ?? TimeProvider.System);
    }
}

[Trait("Category", "Unit")]
public class DeviceNotificationTextTests
{
    /// <summary>Metadata as a stored row reads back: every value a <see cref="JsonElement"/>.</summary>
    private static InAppNotificationDto Notice(
        InAppNotificationType type, NotificationLabel title, string? subtitle, object? metadata) => new()
        {
            Type = type.ToWireString(),
            Category = NotificationCategory.ActionRequired,
            Title = title.ToWireString(),
            Subtitle = subtitle,
            Metadata = metadata is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(metadata)),
        };

    private static InAppNotificationDto Meal(object? metadata) => Notice(
        InAppNotificationType.MealMatchingSuggestedMatch,
        NotificationLabel.MealMatchSuggested,
        NotificationLabel.MealMatchSuggestedSubtitle.ToWireString(),
        metadata);

    /// <summary>
    /// At 00:10 on 21 July in Auckland it is still 20 July in UTC, so a host-zone or UTC comparison
    /// calls a meal eaten at 23:30 the evening before "today".
    /// </summary>
    [Theory]
    [InlineData("Pacific/Auckland", "2026-07-21T00:10:00+12:00", "2026-07-20T23:30:00+12:00", "yesterday at 11:30pm")]
    [InlineData("Pacific/Auckland", "2026-07-21T00:10:00+12:00", "2026-07-21T00:05:00+12:00", "at 12:05am")]
    [InlineData("Pacific/Auckland", "2026-07-21T15:00:00+12:00", "2026-07-21T07:30:00+12:00", "at 7:30am")]
    [InlineData("Pacific/Auckland", "2026-07-21T15:00:00+12:00", "2026-07-19T07:30:00+12:00", "on Jul 19 at 7:30am")]
    [InlineData(null, "2026-07-21T00:10:00+00:00", "2026-07-20T23:30:00+00:00", "yesterday at 11:30pm")]
    public async Task AMealIsWordedOnTheTenantsClock(string? zone, string now, string mealTime, string phrase)
    {
        var text = DeviceText.New(zone, new FakeTimeProvider(DateTimeOffset.Parse(now)));

        var worded = await text.WordAsync(
            Meal(new
            {
                foodName = "Toast",
                mealName = "Breakfast",
                foodEntryCarbs = 30.4m,
                carbIntakeMills = DateTimeOffset.Parse(mealTime).ToUnixTimeMilliseconds(),
            }),
            CancellationToken.None);

        worded.Title.Should().Be($"Confirm you ate \"Toast\" {phrase}");
        worded.Subtitle.Should().Be("Breakfast · 30g carbs · via MyFitnessPal");
    }

    [Fact]
    public async Task AMembershipRequestNamesTheRequesterAndKeepsTheirMessage()
    {
        var worded = await DeviceText.New().WordAsync(
            Notice(InAppNotificationType.MembershipRequested, NotificationLabel.MembershipRequested, "Hello", new { requesterName = "Ada" }),
            CancellationToken.None);

        worded.Title.Should().Be("Membership request from Ada");
        worded.Subtitle.Should().Be("Hello");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task AMembershipRequestWithoutAMessageDoesNotRepeatItsTitle(string? message)
    {
        var worded = await DeviceText.New().WordAsync(
            Notice(InAppNotificationType.MembershipRequested, NotificationLabel.MembershipRequested, message, new { requesterName = "Ada" }),
            CancellationToken.None);

        worded.Title.Should().Be("Membership request from Ada");
        worded.Subtitle.Should().Be("Open Nocturne.");
    }

    /// <summary>A person can write a word that is also a label.</summary>
    [Fact]
    public async Task APersonsWordsAreNotReadAsALabel()
    {
        var rule = await DeviceText.New().WordAsync(
            Notice(InAppNotificationType.AlertHeld, NotificationLabel.RelayDown, NotificationLabel.AlertHeldSubtitle.ToWireString(), null),
            CancellationToken.None);
        var request = await DeviceText.New().WordAsync(
            Notice(InAppNotificationType.MembershipRequested, NotificationLabel.MembershipRequested, "relay_down", null),
            CancellationToken.None);

        rule.Title.Should().Be("relay_down");
        request.Subtitle.Should().Be("relay_down");
    }

    [Fact]
    public async Task ANoticeWithoutItsValuesStillReachesTheDeviceInWords()
    {
        foreach (var notice in new[]
                 {
                     Meal(null),
                     Notice(InAppNotificationType.MembershipRequested, NotificationLabel.MembershipRequested, null, null),
                 })
        {
            var worded = await DeviceText.New().WordAsync(notice, CancellationToken.None);

            DeviceNotificationMirror.Qualifies(worded, typeMirrored: true).Should().BeTrue();
        }
    }

    [Theory]
    [MemberData(nameof(DeviceNotices.All), MemberType = typeof(DeviceNotices))]
    public async Task ANoticeIsWordedInOneSentenceAndWhereToGo(DeviceNotice notice)
    {
        var worded = await DeviceText.New().WordAsync(notice.AsStored(), CancellationToken.None);

        worded.Title.Should().Be(notice.WordedTitle);
        worded.Subtitle.Should().Be(notice.WordedBody);
    }

    [Fact]
    public async Task ANoticeAboutARuleThatNamesNoCauseDoesNotReadLikeTheAlert()
    {
        var notice = new DeviceNotice(InAppNotificationType.AlertUnevaluable, "Low", null, "Low", "Open Nocturne.");

        (await DeviceText.New().WordAsync(notice.AsStored(), CancellationToken.None)).Subtitle.Should().Be("Open Nocturne.");
    }

    /// <summary>The labels that need no desktop text, each with the reason a device is never sent it.</summary>
    private static readonly IReadOnlyDictionary<NotificationLabel, string> NeverOnTheDesktop =
        new Dictionary<NotificationLabel, string>
        {
            [NotificationLabel.Review] = Action,
            [NotificationLabel.ReleaseNotes] = Action,
            [NotificationLabel.OpenConnectors] = Action,
            [NotificationLabel.OpenConnector] = Action,
            [NotificationLabel.OpenAlerts] = Action,
            [NotificationLabel.OpenPlatformSettings] = Action,
            [NotificationLabel.Dismiss] = Action,
            [NotificationLabel.Acknowledge] = Action,
            [NotificationLabel.MuteForMe] = Action,
            [NotificationLabel.Accept] = Action,
            [NotificationLabel.ManageKeys] = Action,
            [NotificationLabel.EditAlert] = Action,
            [NotificationLabel.OpenTeam] = Action,
            [NotificationLabel.UpdateAvailable] = Informational,
            [NotificationLabel.ReleaseInstalled] = Informational,
            [NotificationLabel.TeamRenamed] = Informational,
            [NotificationLabel.TeamStaffJoined] = Informational,
            [NotificationLabel.TeamStaffWaiting] = Informational,
            [NotificationLabel.DeviceClockDeviation] = Informational,
            [NotificationLabel.DeviceClockDeviationSubtitle] = Informational,
            [NotificationLabel.DeclaredZoneChanged] = Informational,
            [NotificationLabel.DeclaredZoneChangedSubtitle] = Informational,
            [NotificationLabel.RejectedUploads] = Informational,
            [NotificationLabel.RejectedUploadsSubtitle] = Informational,
            [NotificationLabel.MembershipApproved] = Informational,
            [NotificationLabel.MembershipDenied] = Informational,
            [NotificationLabel.ConnectorSignInExpiring] = Informational,
            [NotificationLabel.ConnectorSignInExpiringSubtitle] = Informational,
            [NotificationLabel.ShareLinkReset] = "only rows filed before the key was renamed carry it",
            [NotificationLabel.ShareLinkResetSubtitle] = "only rows filed before the key was renamed carry it",
            [NotificationLabel.AlertResolvedAfterSubtitle] = "only the sample data files it, and alert.firing is not mirrored",
        };

    private const string Action = "an action label, and a mirrored notice has no actions";
    private const string Informational = "its notice is informational";

    /// <summary>
    /// A subtitle label needs a body, and a title label a title. A title label with no subtitle label of its
    /// own needs a body as well, except the membership request, whose subtitle is the requester's message.
    /// </summary>
    [Fact]
    public async Task EveryLabelHasADeviceTextOrAReasonToHaveNone()
    {
        const string subtitle = "Subtitle";
        var labels = Enum.GetValues<NotificationLabel>();
        var names = labels.Select(l => l.ToString()).ToHashSet();
        var withoutText = new List<NotificationLabel>();
        foreach (var label in labels)
        {
            var key = label.ToWireString();
            if (label.ToString().EndsWith(subtitle, StringComparison.Ordinal))
            {
                var body = (await DeviceText.New().WordAsync(
                    Notice(InAppNotificationType.AlertUnevaluable, label, key, null), CancellationToken.None)).Subtitle;
                if (body == key)
                    withoutText.Add(label);
                continue;
            }

            var worded = await DeviceText.New().WordAsync(
                Notice(InAppNotificationType.ApiKeyRotation, label, null, null), CancellationToken.None);
            var needsABody = label != NotificationLabel.MembershipRequested && !names.Contains(label + subtitle);
            if (worded.Title == key || (needsABody && worded.Subtitle == "Open Nocturne."))
                withoutText.Add(label);
        }

        withoutText.Should().BeEquivalentTo(
            NeverOnTheDesktop.Keys, "a notice whose label has no text in DeviceNotificationText never reaches the desktop");
    }

    [Theory]
    [InlineData(InAppNotificationType.ExternalApp)]
    [InlineData(InAppNotificationType.ExternalOperator)]
    public async Task ASendersOwnTextIsNotReadAsALabel(InAppNotificationType type)
    {
        var worded = await DeviceText.New().WordAsync(
            Notice(type, NotificationLabel.MembershipRequested, null, new { requesterName = "Ada" }), CancellationToken.None);

        worded.Title.Should().Be("membership_requested");
    }

    [Theory]
    [InlineData(30.4, "Lunch · 30g carbs · via MyFitnessPal")]
    [InlineData(0.0, "Lunch · 0g carbs · via MyFitnessPal")]
    [InlineData(null, "Lunch · carbs unknown · via MyFitnessPal")]
    public async Task AFoodWithNoCarbsAmountSaysThatTheCarbsAreUnknown(double? carbs, string subtitle)
    {
        var metadata = new Dictionary<string, object> { ["foodName"] = "Soup", ["mealName"] = "Lunch" };
        if (carbs is { } grams)
            metadata["foodEntryCarbs"] = grams;

        (await DeviceText.New().WordAsync(Meal(metadata), CancellationToken.None)).Subtitle.Should().Be(subtitle);
    }
}
