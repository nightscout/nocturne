using System.Globalization;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// The text of a notification mirrored to a registered device. The desktop app has no translations and
/// shows the title and subtitle it is sent, so each label of a notice that is important enough to mirror is
/// worded here, in English and on the tenant's clock. This is the one exception to the rule that text lives
/// in the frontend: worded here, a new notice also reads on a desktop app that is already installed. Text
/// that a person wrote (<see cref="DeviceNotificationMirror.TitleIsAPersonsWords"/>) is never read as a label.
/// A label with no entry stays a key, which <see cref="DeviceNotificationMirror.Qualifies"/> does not mirror.
/// </summary>
/// <remarks>
/// The body is one sentence on what happened, then where to go. It is a second text beside the longer one of
/// the web app, <c>notification-labels.svelte.ts</c>, so a change of what a notice means changes both.
/// </remarks>
public sealed class DeviceNotificationText(TenantClockResolver tenantClock, TimeProvider time)
{
    private const string Open = "Open Nocturne.";

    /// <summary><paramref name="notification"/> with each label it has a text for replaced by that text.</summary>
    public async Task<InAppNotificationDto> WordAsync(InAppNotificationDto notification, CancellationToken ct)
    {
        var titleIsText = DeviceNotificationMirror.TitleIsAPersonsWords(notification.Type);
        var subtitleIsText = DeviceNotificationMirror.SubtitleIsAPersonsWords(notification.Type);
        if (titleIsText && subtitleIsText)
            return notification;

        var metadata = notification.Metadata;
        var titleLabel = titleIsText ? null : EnumWireNames<NotificationLabel>.Parse(notification.Title);
        var title = await TitleAsync(titleLabel, metadata, ct) ?? notification.Title;

        // A desktop app that gets no subtitle repeats the title.
        if (string.IsNullOrWhiteSpace(notification.Subtitle))
            return notification.WithText(title, Body(titleLabel, metadata) ?? Open);

        var subtitle = subtitleIsText ? null : Body(EnumWireNames<NotificationLabel>.Parse(notification.Subtitle), metadata);
        return notification.WithText(title, subtitle ?? notification.Subtitle);
    }

    private async Task<string?> TitleAsync(NotificationLabel? label, Dictionary<string, object>? metadata, CancellationToken ct)
    {
        switch (label)
        {
            case NotificationLabel.MembershipRequested:
                return Text(metadata, NotificationParameters.RequesterName) is { } requester
                    ? $"Membership request from {requester}"
                    : "You have a membership request";

            case NotificationLabel.MealMatchSuggested:
                if (Text(metadata, NotificationParameters.FoodName) is not { } food)
                    return "Confirm a meal";
                return Number(metadata, NotificationParameters.CarbIntakeMills) is { } mills
                    ? $"Confirm you ate \"{food}\" {await WordTimeAsync(DateTimeOffset.FromUnixTimeMilliseconds((long)mills), ct)}"
                    : $"Confirm you ate \"{food}\"";

            case NotificationLabel.ConnectorSignInNeeded:
                return $"{Text(metadata, NotificationParameters.ConnectorName) ?? "A connector"} needs your action to sign in";

            default:
                return label switch
                {
                    NotificationLabel.AlertChannelStopped => "An alert channel stopped",
                    NotificationLabel.AlertChannelNoRecipient => "An alert channel has no recipient",
                    NotificationLabel.DeviceClockAhead => "A device clock is ahead",
                    NotificationLabel.InstanceKeyChanged => "Enter some secrets again",
                    NotificationLabel.InstanceKeyChangedPlatform => "Enter the platform credentials again",
                    NotificationLabel.KeyRingUnencrypted => "Set DATA_PROTECTION_KEY on the server",
                    NotificationLabel.DatabaseDiskLow => "The disk of the database is almost full",
                    NotificationLabel.RelayEnding => "Nocturne Relay stops",
                    NotificationLabel.RelayDown => "Nocturne Relay does not send alerts",
                    NotificationLabel.RelayRestored => "Nocturne Relay sends alerts again",
                    NotificationLabel.FallbackFailed => "A fallback channel does not work",
                    NotificationLabel.RelayDiscordNotLinked => "Your Discord alerts do not arrive",
                    NotificationLabel.ShareLinkRotated => "Your sharing link was replaced",
                    NotificationLabel.RawMmolProfileValues => "Some profile values look like mmol/L",
                    NotificationLabel.CompressionLowDetected => "Compression low detected",
                    NotificationLabel.MyLifeCloudEnding => "mylife Cloud ends",
                    NotificationLabel.FingerSticksOnly => "Glucose alerts need a sensor",
                    NotificationLabel.DosesUnread => "Nocturne could not read a dose",
                    NotificationLabel.BasalProgramUnread => "Nocturne could not read your basal program",
                    NotificationLabel.RotateApiKey => "Rotate your API key",
                    NotificationLabel.ApiKeyInRecords => "Replace an API key",
                    NotificationLabel.KeyRefused => "Nocturne refused a key",
                    _ => null,
                };
        }
    }

    /// <summary>
    /// The body of a subtitle label, or of the title label of a notice that has no subtitle.
    /// </summary>
    private static string? Body(NotificationLabel? label, Dictionary<string, object>? metadata)
    {
        if (label is NotificationLabel.MealMatchSuggestedSubtitle)
        {
            if (Text(metadata, NotificationParameters.MealName) is not { } meal)
                return "Via MyFitnessPal";
            return Number(metadata, NotificationParameters.FoodEntryCarbs) is { } carbs
                ? string.Create(CultureInfo.InvariantCulture, $"{meal} · {carbs:0}g carbs · via MyFitnessPal")
                : $"{meal} · carbs unknown · via MyFitnessPal";
        }

        var happened = label switch
        {
            NotificationLabel.AlertUnevaluableSubtitle =>
                "This rule cannot run as set, so it sends no alerts.",
            NotificationLabel.AlertPartlyUnevaluableSubtitle =>
                "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set.",
            NotificationLabel.AlertRepeatUnevaluableSubtitle =>
                "This rule sends each alert one time only, because its repeat settings cannot run as set.",
            NotificationLabel.AlertNoLevelZeroChannelSubtitle =>
                "No level 0 channel of this rule sends, so the first alert goes to a later level.",
            NotificationLabel.AlertForecastOffSubtitle => MissingSetting(metadata) is { } setting
                ? $"This rule has no glucose forecast, because the settings have no {setting}."
                : "This rule has no glucose forecast, because a therapy setting is not set.",
            NotificationLabel.AlertOpenExerciseSubtitle =>
                "This rule uses an exercise with no recorded end, so it possibly does not work as set.",
            NotificationLabel.AlertOpenExerciseSilentSubtitle =>
                "This rule uses an exercise with no recorded end, so it cannot send alerts.",
            NotificationLabel.AlertOpenPumpConnectionSubtitle =>
                "This rule uses a pump connection problem with no recorded end, so it possibly does not work as set.",
            NotificationLabel.AlertOpenPumpConnectionSilentSubtitle =>
                "This rule uses a pump connection problem with no recorded end, so it cannot send alerts.",
            NotificationLabel.AlertHeldSubtitle =>
                "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back.",
            NotificationLabel.AlertHeldClosedSubtitle =>
                "Nocturne closed this alert after 24 hours without usable data, and the rule cannot send alerts until usable data comes back.",
            NotificationLabel.AlertChannelStoppedSubtitle =>
                "An alert channel stopped, so it sends no alerts.",
            NotificationLabel.AlertChannelNoRecipientSubtitle =>
                "An alert channel has no recipient, so it sends no alerts.",
            NotificationLabel.DeviceClockAheadSubtitle =>
                "A device sent data with a time in the future, so alerts do not use that data yet.",
            NotificationLabel.InstanceKeyChanged =>
                "The instance key changed, so Nocturne cannot read some saved secrets.",
            NotificationLabel.InstanceKeyChangedPlatform =>
                "The instance key changed, so Nocturne cannot read some saved platform credentials.",
            NotificationLabel.KeyRingUnencryptedSubtitle =>
                "The keys that protect saved secrets are not encrypted in the database.",
            NotificationLabel.DatabaseDiskLowSubtitle =>
                "Less than 2 GB is free, and Nocturne stores no readings and sends no alerts when the disk is full.",
            NotificationLabel.RelayEnding when Flag(metadata, RelayEndingNoticeJob.EndedMetadata) =>
                "The relay plan is not paid, so alerts through Nocturne Relay are not sent.",
            NotificationLabel.RelayEnding when Text(metadata, RelayEndingNoticeJob.GraceUntilMetadata) is not null =>
                "The relay plan is not paid, so alerts through Nocturne Relay stop soon.",
            NotificationLabel.RelayEnding =>
                "A payment for the relay plan failed, so alerts through Nocturne Relay can stop.",
            NotificationLabel.RelayDown =>
                "Alerts through Nocturne Relay are not sent now.",
            NotificationLabel.RelayRestored =>
                "Alerts go through Nocturne Relay again.",
            NotificationLabel.FallbackFailed =>
                "A fallback channel did not take a message about Nocturne Relay.",
            NotificationLabel.RelayDiscordNotLinked =>
                "Nocturne Relay has no link for your Discord account.",
            NotificationLabel.ShareLinkRotatedSubtitle =>
                "The previous link no longer opens your data.",
            NotificationLabel.RawMmolProfileValuesSubtitle =>
                "Some target or ISF values look like mmol/L values stored as mg/dL.",
            NotificationLabel.CompressionLowDetectedSubtitle =>
                "Possible overnight compression lows are ready to review.",
            NotificationLabel.MyLifeCloudEndingSubtitle =>
                "mylife Cloud ends on December 31, 2026 in Australia and Canada, and soon in other countries.",
            NotificationLabel.FingerSticksOnlySubtitle =>
                "Nocturne gets finger sticks but no sensor readings, so it sends no glucose alerts.",
            NotificationLabel.DosesUnreadSubtitle =>
                "The amount of insulin is missing from your data, so insulin on board is possibly too low.",
            NotificationLabel.BasalProgramUnreadSubtitle when Text(metadata, NotificationParameters.KeepsEarlierVersion) is null =>
                "A rate in the active basal program could not be read, so the basal rate in Nocturne is possibly wrong.",
            NotificationLabel.BasalProgramUnreadSubtitle when Flag(metadata, NotificationParameters.KeepsEarlierVersion) =>
                "A rate in the active basal program could not be read, so Nocturne uses an earlier version of it.",
            NotificationLabel.BasalProgramUnreadSubtitle =>
                "A rate in the active basal program could not be read, so Nocturne has no basal rate for it.",
            NotificationLabel.ConnectorSignInNeededSubtitle =>
                "Nocturne gets no data from the connector until you act.",
            NotificationLabel.RotateApiKeySubtitle =>
                "Your API key has full access, so a separate key for each device is safer.",
            NotificationLabel.ApiKeyInRecordsSubtitle =>
                "An API key was in old records, so others possibly read it.",
            NotificationLabel.ApiKeyInRecordsMemberSubtitle =>
                "The API key of a member was in old records, so others possibly read it.",
            NotificationLabel.ApiKeyInRecordsFullAccessSubtitle =>
                "An API key was in old records, so others possibly read it and got API tokens that work without it.",
            NotificationLabel.ApiKeyInRecordsMemberFullAccessSubtitle =>
                "The API key of a member was in old records, so others possibly read it and got API tokens that work without it.",
            NotificationLabel.KeyRefusedSubtitle when Flag(metadata, NotificationParameters.RefusedOnlyPausedMembers) =>
                "An app or a device sends the key of a paused member, so its data does not arrive.",
            NotificationLabel.KeyRefusedSubtitle =>
                "An app or a device sends a key that is wrong, revoked or expired, so its data does not arrive.",
            _ => null,
        };
        return happened is null ? null : $"{happened} {Open}";
    }

    private static string? MissingSetting(Dictionary<string, object>? metadata) =>
        EnumWireNames<MissingTherapySetting>.Parse(Text(metadata, InAppProvider.MissingSettingMetadata)) switch
        {
            MissingTherapySetting.InsulinActionTime => "insulin action time",
            MissingTherapySetting.CarbRatio => "carb ratio",
            MissingTherapySetting.AbsorptionRate => "carbs absorbed per hour",
            MissingTherapySetting.Sensitivity => "insulin sensitivity",
            MissingTherapySetting.BasalSchedule => "basal rates",
            MissingTherapySetting.Targets => "target range",
            _ => null,
        };

    private async Task<string> WordTimeAsync(DateTimeOffset at, CancellationToken ct)
    {
        var zone = (await tenantClock.ResolveAsync(ct)).Zone ?? TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).Date;
        var clock = local.ToString("h:mmtt", CultureInfo.InvariantCulture).ToLowerInvariant();

        if (local.Date == today)
            return $"at {clock}";
        return local.Date == today.AddDays(-1)
            ? $"yesterday at {clock}"
            : string.Create(CultureInfo.InvariantCulture, $"on {local:MMM d} at {clock}");
    }

    private static string? Text(Dictionary<string, object>? metadata, string key) =>
        metadata?.GetValueOrDefault(key) is { } value && Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text
            ? text
            : null;

    private static bool Flag(Dictionary<string, object>? metadata, string key) =>
        bool.TryParse(Text(metadata, key), out var flag) && flag;

    private static decimal? Number(Dictionary<string, object>? metadata, string key) =>
        decimal.TryParse(Text(metadata, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
}
