using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The body the API posts to the web app's chat dispatch route for one chat delivery.
/// </summary>
public record ChatAlertDispatch
{
    /// <summary>The <c>alert_deliveries</c> row the bot records the outcome on.</summary>
    public required Guid DeliveryId { get; init; }

    public required ChannelType ChannelType { get; init; }

    /// <summary>The platform's id of the user or channel the alert is posted to.</summary>
    public required string Destination { get; init; }

    /// <summary>
    /// The slug of the tenant the alert belongs to. The route resolves the tenant from it and not
    /// from a forwarded host header, which the edge does not sanitise.
    /// </summary>
    public required string TenantSlug { get; init; }

    public required AlertPayload Payload { get; init; }

    /// <summary>
    /// On the dispatch and not the payload, which every channel of the alert shares.
    /// </summary>
    public required ChatAlertRecipient Recipient { get; init; }
}

/// <summary>
/// What the person a chat delivery goes to may change, so the card instructs only someone who can
/// follow the instruction, and how they read it.
/// </summary>
public record ChatAlertRecipient
{
    /// <summary>A group, or a destination no member of the tenant is linked to.</summary>
    public static readonly ChatAlertRecipient Unknown = new();

    /// <summary>Whether they hold <c>therapy.readwrite</c>.</summary>
    public bool CanSetTherapy { get; init; }

    /// <summary>Whether they hold <c>alerts.readwrite</c>, which every change to a rule needs.</summary>
    public bool CanChangeRule { get; init; }

    /// <summary>Whether they hold full access, which the guided setup pages need.</summary>
    public bool HasFullAccess { get; init; }

    /// <summary>
    /// On an <see cref="AlertPayloadKind.ForecastOff"/> notice for a setting only the therapy profile holds, to
    /// someone who can set therapy: where the profile in use comes from, and so where that setting is set. Null
    /// otherwise, and when it could not be read.
    /// </summary>
    public TherapySource? ProfileSource { get; init; }

    /// <summary>The app that sent the profile <see cref="ProfileSource"/> is about, when it says.</summary>
    public string? ProfileApp { get; init; }

    /// <summary>Null only when the sender did not resolve it.</summary>
    public ChatDisplay? Display { get; init; }
}

/// <summary>How a chat message writes glucose and times for the person who reads it.</summary>
public record ChatDisplay
{
    /// <summary>The reader's own units, or the site's for a group or a person who is not known.</summary>
    public required GlucoseUnit GlucoseUnits { get; init; }

    /// <summary>The site's time zone as an IANA id. Null when none is set or it could not be read; times are then in UTC.</summary>
    public string? TimeZone { get; init; }

    /// <summary>
    /// The reader's own clock, or the site owner's for a reader who chose none, a group or a person who is not known.
    /// Null when neither chose one or it could not be read; times are then in the format of the bot's locale.
    /// </summary>
    public TimeFormatPreference? TimeFormat { get; init; }
}

/// <summary>
/// The body of a relay notice (<see cref="RelayNoticeMessage"/>) as the bot takes it. It carries no cause:
/// the bot words it for people who may not know the server, and sends them to the app for it.
/// </summary>
public record ChatRelayNoticeDispatch
{
    /// <summary>The <c>relay_notice_deliveries</c> row the bot records the outcome on, as an alert's.</summary>
    public required Guid DeliveryId { get; init; }

    public required ChannelType ChannelType { get; init; }

    /// <inheritdoc cref="ChatAlertDispatch.Destination"/>
    public required string Destination { get; init; }

    /// <inheritdoc cref="ChatAlertDispatch.TenantSlug"/>
    public required string TenantSlug { get; init; }

    public required RelayNoticeKind Kind { get; init; }

    /// <summary>The name of the site.</summary>
    public required string Site { get; init; }

    /// <summary>When the relay stopped.</summary>
    public required DateTime Since { get; init; }

    /// <summary>The site's IANA time zone, for <see cref="Since"/>; null when it has none.</summary>
    public string? TimeZone { get; init; }

    /// <summary>As <see cref="ChatDisplay.TimeFormat"/> for a group.</summary>
    public TimeFormatPreference? TimeFormat { get; init; }
}
