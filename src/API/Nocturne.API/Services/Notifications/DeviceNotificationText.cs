using System.Globalization;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// The text of a notification mirrored to a registered device. The desktop app has no translations and
/// shows the title and subtitle it is sent, so a label built from <see cref="NotificationParameters"/> is
/// worded here, in English and on the tenant's clock. A label with no entry stays a key, which
/// <see cref="DeviceNotificationMirror.Qualifies"/> does not mirror.
/// </summary>
public sealed class DeviceNotificationText(TenantClockResolver tenantClock, TimeProvider time)
{
    private static readonly HashSet<string> TypesOfSendersOwnText =
        [InAppNotificationType.ExternalOperator.ToWireString(), InAppNotificationType.ExternalApp.ToWireString()];

    /// <summary><paramref name="notification"/> with each label it has a text for replaced by that text.</summary>
    public async Task<InAppNotificationDto> WordAsync(InAppNotificationDto notification, CancellationToken ct) =>
        TypesOfSendersOwnText.Contains(notification.Type) ? notification : notification.WithText(
            await WordAsync(notification.Title, notification.Metadata, ct) ?? notification.Title,
            await WordAsync(notification.Subtitle, notification.Metadata, ct) ?? notification.Subtitle);

    private async Task<string?> WordAsync(string? label, Dictionary<string, object>? metadata, CancellationToken ct)
    {
        switch (EnumWireNames<NotificationLabel>.Parse(label))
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

            case NotificationLabel.MealMatchSuggestedSubtitle:
                if (Text(metadata, NotificationParameters.MealName) is not { } meal)
                    return "Via MyFitnessPal";
                return Number(metadata, NotificationParameters.FoodEntryCarbs) is { } carbs
                    ? string.Create(CultureInfo.InvariantCulture, $"{meal} · {carbs:0}g carbs · via MyFitnessPal")
                    : $"{meal} · carbs unknown · via MyFitnessPal";

            default:
                return null;
        }
    }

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

    private static decimal? Number(Dictionary<string, object>? metadata, string key) =>
        decimal.TryParse(Text(metadata, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
}
